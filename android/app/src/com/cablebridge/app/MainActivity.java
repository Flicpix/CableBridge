package com.cablebridge.app;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.DialogInterface;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.net.VpnService;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Log;
import android.view.Window;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * Single-screen UI: shows whether the PC bridge is reachable, starts/stops
 * TunnelService (with the system VPN consent) and polls traffic statistics.
 */
public class MainActivity extends Activity implements MainView.Listener {
    private static final String TAG = "CableBridge";
    private static final int REQ_VPN = 100;
    private static final int REQ_NOTIF = 101;

    /** Must match Socks5Server.ProtocolPort on the PC and TunnelService.SOCKS_PORT. */
    public static final int SOCKS_PORT = 38271;

    private static final int PROBE_TIMEOUT_MS = 1200;
    private static final long PROBE_INTERVAL_IDLE_MS = 1500;
    private static final long PROBE_INTERVAL_CONNECTED_MS = 4000;

    private static final String HELP_TEXT =
            "1. На ПК запустите CableBridge.exe и нажмите «Подключить мост». Дождитесь статуса «Подключено».\n\n"
            + "2. Включите на телефоне «Отладку по USB»: Настройки → О телефоне → 7 раз нажмите «Номер сборки», "
            + "затем Настройки → Для разработчиков → «Отладка по USB». На Xiaomi/Redmi также включите "
            + "«Установка через USB» и «Отладка по USB (настройки безопасности)».\n\n"
            + "3. Подключите телефон к ПК кабелем USB и подтвердите на телефоне запрос "
            + "«Разрешить отладку по USB?» (отметьте «Всегда разрешать»).\n\n"
            + "4. Нажмите «Подключить» в этом приложении и разрешите создание VPN-подключения.\n\n"
            + "Готово: весь трафик телефона пойдёт через ПК. Wi-Fi и мобильные данные на телефоне можно выключить.\n\n"
            + "Если подключиться не удаётся, проверьте, что на ПК в CableBridge статус «Подключено», "
            + "а телефон не занят программой Tetrd или другой программой для USB-модема.";

    private static final String PC_NOT_FOUND_TEXT =
            "Не удалось подключиться к мосту на ПК (127.0.0.1:38271).\n\n"
            + "1. Запустите CableBridge на ПК и нажмите «Подключить мост» — дождитесь статуса «Подключено».\n"
            + "2. Подключите телефон к ПК кабелем USB.\n"
            + "3. На телефоне включите «Отладка по USB» и подтвердите запрос «Разрешить отладку по USB?».\n"
            + "4. Закройте на ПК Tetrd и другие программы, которые занимают телефон.\n\n"
            + "Затем нажмите «Повторить».";

    private MainView view;
    private final Handler handler = new Handler(Looper.getMainLooper());
    private final ExecutorService io = Executors.newSingleThreadExecutor();

    private volatile boolean resumed;
    private volatile boolean pcOnline;
    private volatile boolean pcChecking;
    private volatile boolean probing;
    private boolean pendingConnect;
    private long lastProbeAt;

    private final Runnable ticker = new Runnable() {
        @Override
        public void run() {
            if (!resumed) {
                return;
            }
            refreshUi();
            maybeProbe();
            handler.postDelayed(this, 500);
        }
    };

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        Window w = getWindow();
        w.setStatusBarColor(0xFF0B1220);
        w.setNavigationBarColor(0xFF0C1527);

        view = new MainView(this, this);
        setContentView(view);

        if (Build.VERSION.SDK_INT >= 33
                && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            try {
                requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, REQ_NOTIF);
            } catch (Throwable ignored) {
            }
        }
    }

    @Override
    protected void onResume() {
        super.onResume();
        resumed = true;
        lastProbeAt = 0;
        handler.removeCallbacks(ticker);
        handler.post(ticker);
    }

    @Override
    protected void onPause() {
        resumed = false;
        handler.removeCallbacks(ticker);
        super.onPause();
    }

    @Override
    protected void onDestroy() {
        resumed = false;
        handler.removeCallbacks(ticker);
        io.shutdownNow();
        super.onDestroy();
    }

    // ------------------------------------------------------------- UI snapshot

    private void refreshUi() {
        if (view == null) {
            return;
        }
        view.setState(TunnelState.state, pcOnline, pcChecking, TunnelState.error,
                TunnelState.upBytes, TunnelState.downBytes, TunnelState.upSpeed, TunnelState.downSpeed);
    }

    // ------------------------------------------------------------ PC availability

    private void maybeProbe() {
        if (probing) {
            return;
        }
        long interval = TunnelState.state == TunnelState.CONNECTED
                ? PROBE_INTERVAL_CONNECTED_MS : PROBE_INTERVAL_IDLE_MS;
        if (SystemClock.uptimeMillis() - lastProbeAt < interval) {
            return;
        }
        startProbe();
    }

    private void startProbe() {
        if (probing) {
            return;
        }
        probing = true;
        pcChecking = true;
        refreshUi();
        io.execute(new Runnable() {
            @Override
            public void run() {
                final boolean ok = probePc();
                handler.post(new Runnable() {
                    @Override
                    public void run() {
                        probing = false;
                        pcChecking = false;
                        pcOnline = ok;
                        lastProbeAt = SystemClock.uptimeMillis();
                        if (pendingConnect) {
                            pendingConnect = false;
                            if (isFinishing() || isDestroyed()) {
                                return;
                            }
                            if (ok) {
                                requestVpnAndStart();
                            } else {
                                showPcNotFoundDialog();
                            }
                        }
                        refreshUi();
                    }
                });
            }
        });
    }

    /** SOCKS5 no-auth greeting against the PC bridge on 127.0.0.1:38271. */
    private static boolean probePc() {
        Socket s = new Socket();
        try {
            s.connect(new InetSocketAddress(InetAddress.getByAddress(new byte[]{127, 0, 0, 1}), SOCKS_PORT),
                    PROBE_TIMEOUT_MS);
            s.setSoTimeout(PROBE_TIMEOUT_MS);
            s.setTcpNoDelay(true);
            OutputStream out = s.getOutputStream();
            out.write(new byte[]{5, 1, 0});
            out.flush();
            InputStream in = s.getInputStream();
            byte[] r = new byte[2];
            int n = 0;
            while (n < 2) {
                int k = in.read(r, n, 2 - n);
                if (k < 0) {
                    break;
                }
                n += k;
            }
            return n == 2 && r[0] == 5 && r[1] == 0;
        } catch (Throwable t) {
            return false;
        } finally {
            try {
                s.close();
            } catch (IOException ignored) {
            }
        }
    }

    // -------------------------------------------------------------- interactions

    @Override
    public void onPowerPressed() {
        int st = TunnelState.state;
        if (st == TunnelState.CONNECTED || st == TunnelState.CONNECTING) {
            try {
                startService(new Intent(this, TunnelService.class).setAction(TunnelService.ACTION_STOP));
            } catch (Throwable t) {
                Log.w(TAG, "stop service", t);
            }
            return;
        }
        if (st == TunnelState.STOPPING || pendingConnect) {
            return;
        }
        // Idle (or an error is displayed): make sure the PC bridge is reachable first.
        TunnelState.error = null;
        pendingConnect = true;
        lastProbeAt = 0;
        if (!probing) {
            startProbe();
        }
        refreshUi();
    }

    @Override
    public void onHelpPressed() {
        new AlertDialog.Builder(this)
                .setTitle("Как подключить")
                .setMessage(HELP_TEXT)
                .setPositiveButton("Понятно", null)
                .show();
    }

    private void requestVpnAndStart() {
        try {
            Intent consent = VpnService.prepare(this);
            if (consent != null) {
                startActivityForResult(consent, REQ_VPN);
            } else {
                startVpnService();
            }
        } catch (Throwable t) {
            Log.e(TAG, "prepare VPN", t);
            showDialog("Не удалось запросить VPN-разрешение", String.valueOf(t.getMessage()));
        }
    }

    private void startVpnService() {
        try {
            Intent i = new Intent(this, TunnelService.class).setAction(TunnelService.ACTION_START);
            if (Build.VERSION.SDK_INT >= 26) {
                startForegroundService(i);
            } else {
                startService(i);
            }
        } catch (Throwable t) {
            Log.e(TAG, "start service", t);
            showDialog("Не удалось запустить VPN", String.valueOf(t.getMessage()));
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode != REQ_VPN) {
            return;
        }
        if (resultCode == RESULT_OK) {
            startVpnService();
        } else {
            showDialog("VPN не разрешён",
                    "Без разрешения на VPN-подключение CableBridge не может передавать трафик.\n\n"
                            + "Нажмите «Подключить» ещё раз и выберите «ОК» в системном окне.");
        }
        refreshUi();
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        // A denied notification permission does not block the VPN: the tunnel keeps
        // running and stays visible in the system's active-apps (foreground service) UI.
    }

    private void showPcNotFoundDialog() {
        new AlertDialog.Builder(this)
                .setTitle("CableBridge на ПК не найден")
                .setMessage(PC_NOT_FOUND_TEXT)
                .setPositiveButton("Повторить", new DialogInterface.OnClickListener() {
                    @Override
                    public void onClick(DialogInterface dialog, int which) {
                        if (TunnelState.state == TunnelState.CONNECTED || pendingConnect) {
                            return;
                        }
                        TunnelState.error = null;
                        pendingConnect = true;
                        lastProbeAt = 0;
                        if (!probing) {
                            startProbe();
                        }
                        refreshUi();
                    }
                })
                .setNegativeButton("Закрыть", null)
                .show();
    }

    private void showDialog(String title, String message) {
        if (isFinishing() || isDestroyed()) {
            return;
        }
        new AlertDialog.Builder(this)
                .setTitle(title)
                .setMessage(message)
                .setPositiveButton("Понятно", null)
                .show();
    }
}
