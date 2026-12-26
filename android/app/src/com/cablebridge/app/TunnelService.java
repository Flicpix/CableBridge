package com.cablebridge.app;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothServerSocket;
import android.bluetooth.BluetoothSocket;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ServiceInfo;
import android.net.VpnService;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.ParcelFileDescriptor;
import android.os.SystemClock;
import android.util.Log;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStreamReader;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.UUID;

/**
 * VpnService that owns the tun device and drives the native hev-socks5-tunnel core.
 * The core forwards all TCP/UDP traffic to a local SOCKS5 server on 127.0.0.1:38271.
 * <p>
 * USB mode: that port is forwarded to the PC by "adb reverse tcp:38271 tcp:38271".
 * Bluetooth mode: the service runs the SOCKS5 listener itself and tunnels every
 * accepted connection through a multiplexed RFCOMM link (see BluetoothMux) to the
 * PC, where the bridge relays it to the PC's Socks5Server.
 */
public class TunnelService extends VpnService {
    public static final String ACTION_START = "com.cablebridge.app.action.START";
    public static final String ACTION_STOP = "com.cablebridge.app.action.STOP";
    public static final String EXTRA_TRANSPORT = "com.cablebridge.app.extra.TRANSPORT";

    private static final String TAG = "CableBridge";
    private static final String CHANNEL_ID = "cablebridge_vpn";
    private static final int NOTIFY_ID = 1001;

    /** Must match BluetoothBridge.ServiceUuid on the PC. */
    private static final UUID BT_SERVICE_UUID = UUID.fromString("43b1a7e2-5c2d-4f3e-9b8a-1e6d2c0b7f10");
    private static final String BT_SERVICE_NAME = "CableBridge";

    // Must match the PC side (Socks5Server.ProtocolPort) and MainActivity.SOCKS_PORT.
    private static final int SOCKS_PORT = 38271;
    private static final String VPN_ADDRESS = "10.10.0.2";
    private static final int VPN_PREFIX = 24;
    private static final String VPN_ADDRESS6 = "fd00:1::2";
    private static final int VPN_PREFIX6 = 64;
    private static final int MTU = 1500;
    private static final String LOG_LEVEL = "info";

    private Handler handler;
    private ParcelFileDescriptor tunFd;
    private File logFile;
    private long lastUp;
    private long lastDown;
    private long lastTick;

    // Bluetooth transport state.
    private volatile int transport = TunnelState.TRANSPORT_USB;
    private volatile boolean sessionActive;
    private volatile boolean stopped;
    private volatile BluetoothServerSocket btServer;
    private volatile BluetoothSocket btSocket;
    private volatile BluetoothMux btMux;
    private volatile ServerSocket localSocks;
    /** Port the native core dials for SOCKS5: SOCKS_PORT for USB, an ephemeral loopback port for Bluetooth. */
    private volatile int socksPort = SOCKS_PORT;
    private Thread btThread;

    private final Runnable statsTick = new Runnable() {
        @Override
        public void run() {
            if (TunnelState.state != TunnelState.CONNECTED) {
                return;
            }
            try {
                if (!TunnelCore.TProxyIsRunning()) {
                    shutdown("Туннель неожиданно остановился" + tailOfLog());
                    return;
                }
                long[] s = TunnelCore.TProxyGetStats();
                if (s != null && s.length >= 4) {
                    long up = s[1];
                    long down = s[3];
                    long now = SystemClock.elapsedRealtime();
                    long dtMs = now - lastTick;
                    if (dtMs >= 50) {
                        double dt = dtMs / 1000.0;
                        long upRate = (long) (Math.max(0, up - lastUp) / dt);
                        long downRate = (long) (Math.max(0, down - lastDown) / dt);
                        // Light smoothing so the numbers do not jump on every tick.
                        TunnelState.upSpeed = (long) (TunnelState.upSpeed * 0.4 + upRate * 0.6);
                        TunnelState.downSpeed = (long) (TunnelState.downSpeed * 0.4 + downRate * 0.6);
                        lastUp = up;
                        lastDown = down;
                        lastTick = now;
                    }
                    TunnelState.upBytes = up;
                    TunnelState.downBytes = down;
                }
            } catch (Throwable t) {
                Log.w(TAG, "stats tick failed", t);
            }
            handler.postDelayed(this, 500);
        }
    };

    @Override
    public void onCreate() {
        super.onCreate();
        handler = new Handler(Looper.getMainLooper());
        logFile = new File(getFilesDir(), "hev.log");
        createNotificationChannel();
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        String action = intent != null ? intent.getAction() : null;
        if (ACTION_STOP.equals(action)) {
            if (TunnelState.state == TunnelState.CONNECTED || TunnelState.state == TunnelState.CONNECTING) {
                TunnelState.state = TunnelState.STOPPING;
            }
            shutdown(null);
            return START_NOT_STICKY;
        }
        if (ACTION_START.equals(action)) {
            // sessionActive is per service instance: a stale static TunnelState after a
            // killed service must not block a fresh start.
            if (!sessionActive) {
                int requested = intent.getIntExtra(EXTRA_TRANSPORT, TunnelState.TRANSPORT_USB);
                if (requested != TunnelState.TRANSPORT_BLUETOOTH) {
                    requested = TunnelState.TRANSPORT_USB;
                }
                transport = requested;
                TunnelState.transport = requested;
                startTunnel();
            }
            return START_NOT_STICKY;
        }
        // Restarted by the system without an explicit action: the VPN consent and
        // tun descriptor are gone, so just stop.
        shutdown(null);
        return START_NOT_STICKY;
    }

    @Override
    public void onRevoke() {
        Log.i(TAG, "VPN permission revoked by the system");
        shutdown(null);
        super.onRevoke();
    }

    @Override
    public void onDestroy() {
        sessionActive = false;
        stopped = true;
        if (handler != null) {
            handler.removeCallbacks(statsTick);
        }
        try {
            if (tunFd != null || TunnelCore.TProxyIsRunning()) {
                TunnelCore.TProxyStopService();
            }
        } catch (Throwable t) {
            Log.w(TAG, "native stop on destroy", t);
        }
        closeTun();
        stopBluetoothTransport();
        if (TunnelState.state != TunnelState.IDLE) {
            TunnelState.state = TunnelState.IDLE;
            TunnelState.upSpeed = 0;
            TunnelState.downSpeed = 0;
        }
        super.onDestroy();
    }

    // ------------------------------------------------------------ start / stop

    private void startTunnel() {
        sessionActive = true;
        stopped = false;
        TunnelState.error = null;
        TunnelState.state = TunnelState.CONNECTING;
        TunnelState.upBytes = 0;
        TunnelState.downBytes = 0;
        TunnelState.upSpeed = 0;
        TunnelState.downSpeed = 0;
        TunnelState.btWaiting = false;
        TunnelState.btConnected = false;

        boolean bluetooth = transport == TunnelState.TRANSPORT_BLUETOOTH;
        try {
            startForegroundCompat(buildNotification(bluetooth ? "Ожидание подключения ПК по Bluetooth…" : "Подключение…"));
        } catch (Throwable t) {
            Log.e(TAG, "startForeground failed", t);
            shutdown("Не удалось запустить службу VPN: " + t.getMessage());
            return;
        }

        try {
            // Make sure no native instance from an earlier run is lingering.
            if (TunnelCore.TProxyIsRunning()) {
                TunnelCore.TProxyStopService();
            }
            // Start every session with a fresh native log.
            if (logFile != null && logFile.exists()) {
                //noinspection ResultOfMethodCallIgnored
                logFile.delete();
            }
        } catch (Throwable t) {
            Log.w(TAG, "pre-start cleanup failed", t);
        }

        socksPort = SOCKS_PORT;
        if (bluetooth) {
            startBluetoothTransport();
        } else {
            startCore();
        }
    }

    /** Creates the tun device and starts hev-socks5-tunnel against 127.0.0.1:38271. */
    private void startCore() {
        if (stopped) {
            return;
        }
        try {
            Builder builder = new Builder();
            builder.setSession("CableBridge");
            builder.setMtu(MTU);
            builder.addAddress(VPN_ADDRESS, VPN_PREFIX);
            builder.addAddress(VPN_ADDRESS6, VPN_PREFIX6);
            builder.addRoute("0.0.0.0", 0);
            builder.addRoute("::", 0);
            builder.addDnsServer("1.1.1.1");
            builder.addDnsServer("8.8.8.8");
            try {
                // Our own sockets (the PC probe, the Bluetooth SOCKS listener) must not loop into the tunnel.
                builder.addDisallowedApplication(getPackageName());
            } catch (PackageManager.NameNotFoundException ignored) {
            }
            try {
                Intent cfg = new Intent(this, MainActivity.class);
                cfg.addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
                builder.setConfigureIntent(PendingIntent.getActivity(this, 0, cfg,
                        PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE));
            } catch (Throwable ignored) {
            }

            ParcelFileDescriptor fd = builder.establish();
            if (fd == null) {
                shutdown("Система не разрешила создать VPN-подключение");
                return;
            }
            tunFd = fd;

            File conf = writeConfig();
            boolean ok = TunnelCore.TProxyStartService(conf.getAbsolutePath(), fd.getFd());
            if (!ok) {
                shutdown("Не удалось запустить ядро туннеля" + tailOfLog());
                return;
            }

            if (stopped) {
                return;
            }
            TunnelState.state = TunnelState.CONNECTED;
            TunnelState.startedAt = System.currentTimeMillis();
            lastUp = 0;
            lastDown = 0;
            lastTick = SystemClock.elapsedRealtime();
            handler.removeCallbacks(statsTick);
            handler.postDelayed(statsTick, 500);
            updateNotification(transport == TunnelState.TRANSPORT_BLUETOOTH
                    ? "Подключено — трафик идёт через ПК по Bluetooth"
                    : "Подключено — трафик идёт через ПК");
            Log.i(TAG, "Tunnel started (" + (transport == TunnelState.TRANSPORT_BLUETOOTH ? "bluetooth" : "usb") + ")");
        } catch (Throwable t) {
            Log.e(TAG, "startCore failed", t);
            shutdown("Ошибка запуска VPN: " + t.getMessage());
        }
    }

    /** Stops the native core, releases the tun descriptor and the foreground notification. */
    private void shutdown(String error) {
        sessionActive = false;
        stopped = true;
        if (handler != null) {
            handler.removeCallbacks(statsTick);
        }
        try {
            if (tunFd != null || TunnelCore.TProxyIsRunning()) {
                TunnelCore.TProxyStopService();
            }
        } catch (Throwable t) {
            Log.w(TAG, "native stop", t);
        }
        closeTun();
        stopBluetoothTransport();
        TunnelState.btWaiting = false;
        TunnelState.btConnected = false;
        TunnelState.error = error;
        TunnelState.state = TunnelState.IDLE;
        TunnelState.upSpeed = 0;
        TunnelState.downSpeed = 0;
        try {
            stopForeground(STOP_FOREGROUND_REMOVE);
        } catch (Throwable ignored) {
        }
        stopSelf();
    }

    private void closeTun() {
        if (tunFd != null) {
            try {
                tunFd.close();
            } catch (Throwable ignored) {
            }
            tunFd = null;
        }
    }

    // ------------------------------------------------------ bluetooth transport

    /**
     * Starts the RFCOMM server in a background thread: listen -> accept the PC ->
     * start the local SOCKS5 listener and the multiplexer -> start the VPN core.
     */
    private void startBluetoothTransport() {
        BluetoothAdapter adapter;
        try {
            adapter = BluetoothAdapter.getDefaultAdapter();
        } catch (Throwable t) {
            adapter = null;
        }
        if (adapter == null) {
            shutdown("Bluetooth не поддерживается на этом телефоне");
            return;
        }
        try {
            if (!adapter.isEnabled()) {
                shutdown("Bluetooth выключен — включите его и нажмите «Подключить»");
                return;
            }
        } catch (SecurityException e) {
            shutdown("Нет разрешения на использование Bluetooth");
            return;
        }

        TunnelState.btWaiting = true;
        final BluetoothAdapter btAdapter = adapter;
        btThread = new Thread(new Runnable() {
            @Override
            public void run() {
                bluetoothLoop(btAdapter);
            }
        }, "cb-bt");
        btThread.setDaemon(true);
        btThread.start();
    }

    private void bluetoothLoop(BluetoothAdapter adapter) {
        while (!stopped && TunnelState.state == TunnelState.CONNECTING) {
            BluetoothServerSocket server = null;
            BluetoothSocket socket = null;
            try {
                server = adapter.listenUsingRfcommWithServiceRecord(BT_SERVICE_NAME, BT_SERVICE_UUID);
                btServer = server;
                TunnelState.btWaiting = true;
                Log.i(TAG, "Bluetooth: listening for PC");
                try {
                    socket = server.accept();
                } finally {
                    try {
                        server.close();
                    } catch (IOException ignored) {
                    }
                    if (btServer == server) {
                        btServer = null;
                    }
                }
                if (socket == null) {
                    continue;
                }
                if (stopped || TunnelState.state != TunnelState.CONNECTING) {
                    try {
                        socket.close();
                    } catch (IOException ignored) {
                    }
                    return;
                }

                btSocket = socket;
                TunnelState.btWaiting = false;
                TunnelState.btConnected = true;
                updateNotification("Подключение к ПК по Bluetooth установлено");
                Log.i(TAG, "Bluetooth: PC connected (" + socket.getRemoteDevice().getAddress() + ")");

                BluetoothMux mux = new BluetoothMux(socket);
                btMux = mux;
                if (!startLocalSocks(mux)) {
                    mux.close("ошибка");
                    handler.post(new Runnable() {
                        @Override
                        public void run() {
                            if (!stopped) {
                                shutdown("Не удалось открыть локальный SOCKS5-порт " + SOCKS_PORT);
                            }
                        }
                    });
                    return;
                }

                handler.post(new Runnable() {
                    @Override
                    public void run() {
                        if (!stopped) {
                            startCore();
                        }
                    }
                });

                mux.awaitClosed();
                if (stopped) {
                    return;
                }
                final String reason = friendlyLinkReason(mux.getCloseReason());
                Log.i(TAG, "Bluetooth: link closed (" + mux.getCloseReason() + ")");
                handler.post(new Runnable() {
                    @Override
                    public void run() {
                        if (!stopped) {
                            shutdown("Соединение с ПК по Bluetooth потеряно"
                                    + (reason.isEmpty() ? "" : " (" + reason + ")"));
                        }
                    }
                });
                return;
            } catch (IOException e) {
                try {
                    if (server != null) {
                        server.close();
                    }
                } catch (IOException ignored) {
                }
                if (btServer == server) {
                    btServer = null;
                }
                if (stopped) {
                    return;
                }
                boolean enabled;
                try {
                    enabled = adapter.isEnabled();
                } catch (SecurityException se) {
                    enabled = false;
                }
                if (!enabled) {
                    handler.post(new Runnable() {
                        @Override
                        public void run() {
                            if (!stopped) {
                                shutdown("Bluetooth выключен — включите его и нажмите «Подключить»");
                            }
                        }
                    });
                    return;
                }
                Log.w(TAG, "Bluetooth: listen/accept failed", e);
                try {
                    Thread.sleep(1000);
                } catch (InterruptedException ie) {
                    return;
                }
            } catch (SecurityException e) {
                Log.e(TAG, "Bluetooth: permission denied", e);
                handler.post(new Runnable() {
                    @Override
                    public void run() {
                        if (!stopped) {
                            shutdown("Нет разрешения на использование Bluetooth");
                        }
                    }
                });
                return;
            }
        }
    }

    /** Shorts a multiplexer close reason for the UI, hiding raw Java exception texts. */
    private static String friendlyLinkReason(String reason) {
        if (reason == null || reason.isEmpty()) {
            return "";
        }
        if (reason.contains("таймаут")) {
            return "нет связи";
        }
        if (reason.contains("socket closed") || reason.contains("закрыл") || reason.contains("остановлено")) {
            return "связь прервана";
        }
        if (reason.contains("ошибка")) {
            return "ошибка связи";
        }
        return reason;
    }

    /** Binds the local SOCKS5 port that the VPN core connects to and relays it over the mux. */
    private boolean startLocalSocks(final BluetoothMux mux) {
        try {
            ServerSocket ss = new ServerSocket();
            ss.setReuseAddress(true);
            // Port 0: the ephemeral loopback port never collides with "adb reverse tcp:38271"
            // (which keeps 127.0.0.1:38271 busy on the phone while USB is connected).
            ss.bind(new InetSocketAddress(InetAddress.getByAddress(new byte[]{127, 0, 0, 1}), 0), 64);
            socksPort = ss.getLocalPort();
            localSocks = ss;
            Log.i(TAG, "Bluetooth: local SOCKS5 listener on 127.0.0.1:" + socksPort);
            Thread t = new Thread(new Runnable() {
                @Override
                public void run() {
                    while (!stopped && !mux.isClosed()) {
                        Socket client;
                        try {
                            client = ss.accept();
                        } catch (IOException e) {
                            break;
                        }
                        if (stopped || mux.isClosed()) {
                            try {
                                client.close();
                            } catch (IOException ignored) {
                            }
                            break;
                        }
                        mux.openLocal(client);
                    }
                }
            }, "cb-bt-socks");
            t.setDaemon(true);
            t.start();
            return true;
        } catch (IOException e) {
            Log.e(TAG, "Bluetooth: local SOCKS bind failed", e);
            return false;
        }
    }

    /** Closes the RFCOMM server/socket, the multiplexer and the local SOCKS listener. */
    private void stopBluetoothTransport() {
        try {
            BluetoothServerSocket server = btServer;
            btServer = null;
            if (server != null) {
                server.close();
            }
        } catch (Throwable ignored) {
        }
        try {
            BluetoothMux mux = btMux;
            btMux = null;
            if (mux != null) {
                mux.close("остановлено");
            }
        } catch (Throwable ignored) {
        }
        try {
            BluetoothSocket socket = btSocket;
            btSocket = null;
            if (socket != null) {
                socket.close();
            }
        } catch (Throwable ignored) {
        }
        try {
            ServerSocket ss = localSocks;
            localSocks = null;
            if (ss != null) {
                ss.close();
            }
        } catch (Throwable ignored) {
        }
        Thread t = btThread;
        btThread = null;
        if (t != null && t != Thread.currentThread()) {
            t.interrupt();
        }
        TunnelState.btWaiting = false;
        TunnelState.btConnected = false;
    }

    // ------------------------------------------------------------------ config

    private File writeConfig() throws Exception {
        File conf = new File(getFilesDir(), "tunnel.conf");
        StringBuilder sb = new StringBuilder();
        sb.append("tunnel:\n");
        sb.append("  mtu: ").append(MTU).append('\n');
        sb.append("  ipv4: '").append(VPN_ADDRESS).append("'\n");
        sb.append("  ipv6: '").append(VPN_ADDRESS6).append("'\n");
        sb.append("  icmp: reply\n\n");
        sb.append("socks5:\n");
        sb.append("  port: ").append(socksPort).append('\n');
        sb.append("  address: 127.0.0.1\n");
        sb.append("  udp: 'tcp'\n\n");
        sb.append("misc:\n");
        sb.append("  task-stack-size: 65536\n");
        sb.append("  connect-timeout: 10000\n");
        sb.append("  log-level: ").append(LOG_LEVEL).append('\n');
        sb.append("  log-file: '").append(logFile.getAbsolutePath()).append("'\n");

        byte[] data = sb.toString().getBytes(StandardCharsets.UTF_8);
        FileOutputStream fos = new FileOutputStream(conf);
        try {
            fos.write(data);
        } finally {
            fos.close();
        }
        return conf;
    }

    /** Returns the last non-empty line of the native log, formatted for an error hint. */
    private String tailOfLog() {
        if (logFile == null || !logFile.exists()) {
            return "";
        }
        String last = "";
        BufferedReader r = null;
        try {
            r = new BufferedReader(new InputStreamReader(new FileInputStream(logFile), StandardCharsets.UTF_8));
            String line;
            while ((line = r.readLine()) != null) {
                line = line.trim();
                if (!line.isEmpty()) {
                    last = line;
                }
            }
        } catch (Throwable ignored) {
        } finally {
            if (r != null) {
                try {
                    r.close();
                } catch (Throwable ignored) {
                }
            }
        }
        if (last.isEmpty()) {
            return "";
        }
        if (last.length() > 140) {
            last = last.substring(last.length() - 140);
        }
        return " (" + last + ")";
    }

    // ------------------------------------------------------------ notification

    private void createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= 26) {
            NotificationManager nm = getSystemService(NotificationManager.class);
            if (nm == null) {
                return;
            }
            NotificationChannel ch = new NotificationChannel(CHANNEL_ID, "VPN-подключение",
                    NotificationManager.IMPORTANCE_LOW);
            ch.setDescription("Постоянное уведомление, пока CableBridge передаёт трафик через ПК");
            ch.setShowBadge(false);
            ch.enableLights(false);
            ch.enableVibration(false);
            nm.createNotificationChannel(ch);
        }
    }

    private Notification buildNotification(String text) {
        Intent open = new Intent(this, MainActivity.class);
        open.addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        PendingIntent pi = PendingIntent.getActivity(this, 0, open,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);

        Notification.Builder b;
        if (Build.VERSION.SDK_INT >= 26) {
            b = new Notification.Builder(this, CHANNEL_ID);
        } else {
            b = new Notification.Builder(this);
            b.setPriority(Notification.PRIORITY_LOW);
        }
        return b.setSmallIcon(R.drawable.ic_stat_cablebridge)
                .setColor(0xFF0EA5E9)
                .setContentTitle("CableBridge")
                .setContentText(text)
                .setContentIntent(pi)
                .setOngoing(true)
                .setShowWhen(false)
                .setCategory(Notification.CATEGORY_SERVICE)
                .build();
    }

    private void updateNotification(String text) {
        try {
            NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
            if (nm != null) {
                nm.notify(NOTIFY_ID, buildNotification(text));
            }
        } catch (Throwable ignored) {
        }
    }

    private void startForegroundCompat(Notification n) {
        if (Build.VERSION.SDK_INT >= 34) {
            startForeground(NOTIFY_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE);
        } else {
            startForeground(NOTIFY_ID, n);
        }
    }
}
