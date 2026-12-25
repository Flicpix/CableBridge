package com.cablebridge.app;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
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
import java.io.InputStreamReader;
import java.nio.charset.StandardCharsets;

/**
 * VpnService that owns the tun device and drives the native hev-socks5-tunnel core.
 * The core forwards all TCP/UDP traffic to the SOCKS5 server on the PC, which is
 * reachable at 127.0.0.1:38271 through "adb reverse tcp:38271 tcp:38271".
 */
public class TunnelService extends VpnService {
    public static final String ACTION_START = "com.cablebridge.app.action.START";
    public static final String ACTION_STOP = "com.cablebridge.app.action.STOP";

    private static final String TAG = "CableBridge";
    private static final String CHANNEL_ID = "cablebridge_vpn";
    private static final int NOTIFY_ID = 1001;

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
            if (tunFd == null && TunnelState.state != TunnelState.CONNECTED
                    && TunnelState.state != TunnelState.CONNECTING && TunnelState.state != TunnelState.STOPPING) {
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
        if (TunnelState.state != TunnelState.IDLE) {
            TunnelState.state = TunnelState.IDLE;
            TunnelState.upSpeed = 0;
            TunnelState.downSpeed = 0;
        }
        super.onDestroy();
    }

    // ------------------------------------------------------------ start / stop

    private void startTunnel() {
        TunnelState.error = null;
        TunnelState.state = TunnelState.CONNECTING;
        TunnelState.upBytes = 0;
        TunnelState.downBytes = 0;
        TunnelState.upSpeed = 0;
        TunnelState.downSpeed = 0;

        try {
            startForegroundCompat(buildNotification("Подключение…"));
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
                // Our own sockets (the PC availability probe) must not loop into the tunnel.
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

            TunnelState.state = TunnelState.CONNECTED;
            TunnelState.startedAt = System.currentTimeMillis();
            lastUp = 0;
            lastDown = 0;
            lastTick = SystemClock.elapsedRealtime();
            handler.removeCallbacks(statsTick);
            handler.postDelayed(statsTick, 500);
            updateNotification("Подключено — трафик идёт через ПК");
            Log.i(TAG, "Tunnel started");
        } catch (Throwable t) {
            Log.e(TAG, "startTunnel failed", t);
            shutdown("Ошибка запуска VPN: " + t.getMessage());
        }
    }

    /** Stops the native core, releases the tun descriptor and the foreground notification. */
    private void shutdown(String error) {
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
        sb.append("  port: ").append(SOCKS_PORT).append('\n');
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
