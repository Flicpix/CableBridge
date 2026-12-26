using System.Globalization;
using System.Runtime.InteropServices;

namespace CableBridge;

public sealed class MainForm : Form
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020;

    private const string HelpText =
        "1. Включите «Отладку по USB» на телефоне\n" +
        "   • Настройки → О телефоне → 7 раз нажмите «Номер сборки».\n" +
        "   • Настройки → Для разработчиков → включите «Отладка по USB».\n" +
        "   На Xiaomi/Redmi дополнительно включите «Установка через USB»\n" +
        "   и «Отладка по USB (настройки безопасности)».\n\n" +
        "2. Подключите телефон к ПК кабелем и подтвердите запрос\n" +
        "   «Разрешить отладку по USB?» — отметьте «Всегда разрешать»\n" +
        "   и нажмите «Разрешить».\n\n" +
        "3. Установите на телефон CableBridge.apk и откройте приложение.\n\n" +
        "4. На ПК нажмите «Подключить мост» и дождитесь статуса «Подключено»\n" +
        "   (в карточке появится название телефона).\n\n" +
        "5. В приложении на телефоне нажмите «Подключить» и разрешите\n" +
        "   создание VPN-подключения. Готово — трафик телефона идёт через ПК.\n\n" +
        "Режим Bluetooth (без кабеля):\n" +
        "• Сопрягите телефон с ПК в параметрах Bluetooth Windows (один раз).\n" +
        "• На ПК оставьте включённым флажок «Bluetooth-режим (без кабеля)»\n" +
        "  (после переключения флажка мост перезапускать не нужно).\n" +
        "• В приложении на телефоне выберите «Bluetooth» и нажмите «Подключить»,\n" +
        "  разрешите Bluetooth и VPN. ПК сам подключится к телефону.\n" +
        "• Скорость Bluetooth ниже, чем по USB (около 1–2 Мбит/с).\n\n" +
        "Если телефон не найден:\n" +
        "• проверьте, что кабель поддерживает передачу данных, и попробуйте\n" +
        "  другой USB-порт;\n" +
        "• закройте Tetrd и другие программы, которые занимают ADB-интерфейс;\n" +
        "• нажмите «Остановить мост», затем «Подключить мост» ещё раз;\n" +
        "• откройте «Журнал» в главном окне — там видно, где произошла ошибка.";

    private readonly BridgeController _bridge = new();
    private readonly AppSettings _settings;
    private readonly MainCanvas _canvas = new();
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _miOpen = new("Открыть CableBridge");
    private readonly ToolStripMenuItem _miStatus = new("Статус") { Enabled = false };
    private readonly ToolStripMenuItem _miToggle = new("Подключить мост");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly EventWaitHandle _showEvent;
    private readonly Thread _showThread;
    private readonly Dictionary<BridgeState, Icon> _icons = new();
    private readonly bool _startHidden;

    private bool _reallyExit;
    private bool _balloonShown;
    private bool _closingDone;
    private long _prevUp;
    private long _prevDown;
    private DateTime _prevSample = DateTime.UtcNow;
    private double _upSpeed;
    private double _downSpeed;
    private BridgeState _lastTrayState = (BridgeState)(-1);
    private string _lastTrayText = "";
    private string _shortStatus = "мост остановлен";

    public MainForm(bool startHidden, EventWaitHandle showEvent)
    {
        _startHidden = startHidden;
        _showEvent = showEvent;
        _settings = AppSettings.Load();
        _settings.ApplyWindowsAutostart();

        Text = "CableBridge";
        ClientSize = new Size(500, 692);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(11, 18, 32);
        ForeColor = Color.FromArgb(241, 245, 249);
        Font = new Font("Segoe UI", 9F);
        DoubleBuffered = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        _canvas.Dock = DockStyle.Fill;
        _canvas.ButtonClicked += OnButtonClicked;
        _canvas.OptionToggled += OnOptionToggled;
        _canvas.LinkClicked += OnLinkClicked;
        Controls.Add(_canvas);

        // ---- tray ----
        foreach (BridgeState st in Enum.GetValues<BridgeState>())
        {
            try { _icons[st] = Glyphs.CreateTrayIcon(st, 32); } catch { }
        }

        _miOpen.Font = new Font(_menu.Font, FontStyle.Bold);
        _miOpen.Click += (_, _) => ShowFromTray();
        _miToggle.Click += (_, _) => { if (_bridge.Running) StopBridge(); else StartBridge(); };
        var miExit = new ToolStripMenuItem("Выход");
        miExit.Click += (_, _) => ExitApp();
        _menu.Items.Add(_miOpen);
        _menu.Items.Add(_miStatus);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_miToggle);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(miExit);
        _menu.Opening += (_, _) => UpdateTrayMenu();

        _tray = new NotifyIcon
        {
            Icon = _icons.TryGetValue(BridgeState.Stopped, out var stoppedIcon) ? stoppedIcon : SystemIcons.Application,
            Text = "CableBridge",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
        _tray.BalloonTipClicked += (_, _) => ShowFromTray();

        _timer.Tick += (_, _) => UpdateUi();
        _settings.ApplyWindowsAutostart();

        _showThread = new Thread(ShowListenerLoop) { IsBackground = true, Name = "CableBridge.ShowListener" };
        _showThread.Start();
    }

    // ------------------------------------------------------------ lifecycle

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int one = 1;
            DwmSetWindowAttribute(Handle, 20, ref one, sizeof(int));
            DwmSetWindowAttribute(Handle, 19, ref one, sizeof(int));
        }
        catch { }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_startHidden)
        {
            ShowInTaskbar = false;
            Hide();
        }
        UpdateUi();
        _timer.Start();
        if (_settings.AutoStartBridge)
        {
            StartBridge();
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_SYSCOMMAND && ((int)m.WParam & 0xFFF0) == SC_MINIMIZE)
        {
            HideToTray(balloon: true);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_reallyExit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray(balloon: true);
            return;
        }
        if (!_closingDone)
        {
            _closingDone = true;
            _timer.Stop();
            try { _tray.Visible = false; } catch { }
            try { _bridge.Dispose(); } catch { }
            try { _showEvent.Set(); } catch { }
            try { _tray.Dispose(); } catch { }
            foreach (var icon in _icons.Values)
            {
                try { icon.Dispose(); } catch { }
            }
            _icons.Clear();
        }
        base.OnFormClosing(e);
    }

    private void ShowListenerLoop()
    {
        while (true)
        {
            try
            {
                if (!_showEvent.WaitOne()) break;
            }
            catch { break; }
            if (_reallyExit || _closingDone || IsDisposed) break;
            try { BeginInvoke(new Action(ShowFromTray)); } catch { break; }
        }
    }

    private void ShowFromTray()
    {
        if (_reallyExit || _closingDone) return;
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private void HideToTray(bool balloon)
    {
        ShowInTaskbar = false;
        Hide();
        if (balloon && !_balloonShown)
        {
            _balloonShown = true;
            try
            {
                _tray.ShowBalloonTip(2500, "CableBridge свёрнут в трей",
                    "Мост продолжает работать. Нажмите на значок, чтобы открыть окно.", ToolTipIcon.Info);
            }
            catch { }
        }
    }

    private void ExitApp()
    {
        _reallyExit = true;
        Close();
    }

    // -------------------------------------------------------------- actions

    private void OnButtonClicked()
    {
        if (_bridge.Running) StopBridge();
        else StartBridge();
    }

    private void StartBridge()
    {
        if (_bridge.Running) return;
        Cursor = Cursors.WaitCursor;
        try
        {
            _bridge.Start(_settings.BluetoothEnabled);
        }
        finally
        {
            Cursor = Cursors.Default;
        }
        _prevUp = _bridge.Socks.BytesUp;
        _prevDown = _bridge.Socks.BytesDown;
        _prevSample = DateTime.UtcNow;
        _upSpeed = 0;
        _downSpeed = 0;
        UpdateUi();
    }

    private void StopBridge()
    {
        if (!_bridge.Running)
        {
            _bridge.Stop();
            UpdateUi();
            return;
        }
        Cursor = Cursors.WaitCursor;
        try
        {
            _bridge.Stop();
        }
        finally
        {
            Cursor = Cursors.Default;
        }
        _prevUp = 0;
        _prevDown = 0;
        _prevSample = DateTime.UtcNow;
        _upSpeed = 0;
        _downSpeed = 0;
        UpdateUi();
    }

    private void OnOptionToggled(int index)
    {
        switch (index)
        {
            case 0: _settings.AutoStartBridge = !_settings.AutoStartBridge; break;
            case 1: _settings.StartWithWindows = !_settings.StartWithWindows; break;
            case 2: _settings.StartMinimized = !_settings.StartMinimized; break;
            case 3: _settings.BluetoothEnabled = !_settings.BluetoothEnabled; break;
        }
        _settings.Save();
        if (index == 1 || index == 2) _settings.ApplyWindowsAutostart();
        if (index == 3) _bridge.SetBluetoothEnabled(_settings.BluetoothEnabled);
        UpdateUi();
    }

    private void OnLinkClicked(string link)
    {
        switch (link)
        {
            case "help":
                using (var dlg = new InfoDialog("Как подключить телефон", HelpText, monospace: false, width: 620, height: 660))
                {
                    dlg.ShowDialog(this);
                }
                break;
            case "log":
            {
                string[] lines = AppLog.GetRecent();
                string text = lines.Length > 0 ? string.Join("\r\n", lines) : "Журнал пока пуст.";
                using var dlg = new InfoDialog("Журнал CableBridge — " + AppLog.LogPath, text + "\r\n\r\nФайл журнала:\r\n" + AppLog.LogPath,
                    monospace: true, width: 700, height: 500);
                dlg.ShowDialog(this);
                break;
            }
            case "hide":
                HideToTray(balloon: true);
                break;
        }
    }

    // ------------------------------------------------------------------- UI

    private void UpdateUi()
    {
        if (_closingDone) return;

        var status = _bridge.Adb.Status;
        bool running = _bridge.Running;
        BtState btState = running ? _bridge.Bt.State : BtState.Stopped;
        string btName = _bridge.Bt.DeviceName is { Length: > 0 } n ? n : "телефон";
        bool btConnected = running && btState == BtState.Connected;

        var model = new UiModel
        {
            BridgeRunning = running,
            AutoStart = _settings.AutoStartBridge,
            StartWithWindows = _settings.StartWithWindows,
            StartMinimized = _settings.StartMinimized,
            BluetoothEnabled = _settings.BluetoothEnabled,
        };

        // speed sampling with light smoothing
        long up = running ? _bridge.Socks.BytesUp : 0;
        long down = running ? _bridge.Socks.BytesDown : 0;
        DateTime now = DateTime.UtcNow;
        double dt = (now - _prevSample).TotalSeconds;
        if (dt >= 0.4)
        {
            if (running)
            {
                double u = Math.Max(0, (up - _prevUp) / dt);
                double d = Math.Max(0, (down - _prevDown) / dt);
                _upSpeed = _upSpeed * 0.4 + u * 0.6;
                _downSpeed = _downSpeed * 0.4 + d * 0.6;
            }
            else
            {
                _upSpeed = 0;
                _downSpeed = 0;
            }
            _prevUp = up;
            _prevDown = down;
            _prevSample = now;
        }

        model.UpValue = FormatBytes(up);
        model.DownValue = FormatBytes(down);
        model.UpSpeed = FormatSpeed(_upSpeed);
        model.DownSpeed = FormatSpeed(_downSpeed);
        model.Connections = running ? _bridge.Socks.ActiveConnections.ToString(CultureInfo.InvariantCulture) : "0";

        if (!running)
        {
            model.State = BridgeState.Stopped;
            model.StatusTitle = "Мост остановлен";
            model.StatusDetail = "Нажмите «Подключить мост», чтобы начать";
            model.Device = "—";
            model.Hint = _bridge.StartError ?? "USB-туннель для Android";
            model.HintIsError = _bridge.StartError != null;
            _shortStatus = "мост остановлен";
        }
        else if (status.State == BridgeState.Connected)
        {
            model.State = BridgeState.Connected;
            model.StatusTitle = "Подключено";
            model.StatusDetail = "Телефон выходит в интернет через этот ПК (USB)";
            model.Device = status.Model ?? "—";
            model.Hint = "Запустите CableBridge на телефоне и нажмите «Подключить»";
            _shortStatus = status.Model is { Length: > 0 } ? "подключено: " + status.Model : "подключено";
        }
        else if (btConnected)
        {
            model.State = BridgeState.Connected;
            model.StatusTitle = "Подключено";
            model.StatusDetail = "Телефон на связи с ПК по Bluetooth";
            model.Device = btName + " · Bluetooth";
            model.Hint = "В приложении на телефоне выбран режим «Bluetooth»";
            _shortStatus = "подключено по Bluetooth: " + btName;
        }
        else
        {
            model.State = status.State;
            model.StatusTitle = status.Title;
            model.StatusDetail = status.Detail;
            model.Device = status.Model ?? "—";
            switch (status.State)
            {
                case BridgeState.Unauthorized:
                    model.Hint = "Подтвердите запрос «Разрешить отладку по USB» на телефоне";
                    _shortStatus = "нужно разрешение на телефоне";
                    break;
                case BridgeState.WaitingForDevice:
                    if (_bridge.BluetoothEnabled)
                    {
                        model.StatusDetail = "Подключите телефон по USB или включите режим «Bluetooth» в приложении";
                    }
                    model.Hint = BtHint(btState);
                    _shortStatus = btState switch
                    {
                        BtState.Connecting => "подключение по Bluetooth…",
                        _ => _bridge.BluetoothEnabled ? "ожидание телефона (USB / Bluetooth)" : "ожидание телефона",
                    };
                    break;
                case BridgeState.Error:
                    if (_bridge.BluetoothEnabled && btState is BtState.Waiting or BtState.Connecting)
                    {
                        // USB is not usable (for example, adb.exe is missing), but Bluetooth still works.
                        model.State = BridgeState.WaitingForDevice;
                        model.StatusTitle = "Ожидание телефона";
                        model.StatusDetail = "USB недоступен — можно подключиться по Bluetooth";
                        model.Hint = BtHint(btState);
                        _shortStatus = "ожидание телефона (Bluetooth)";
                    }
                    else
                    {
                        model.Hint = "Проверьте журнал и перезапустите мост";
                        model.HintIsError = true;
                        _shortStatus = "ошибка";
                    }
                    break;
                default:
                    model.Hint = "Настраиваю соединение…";
                    _shortStatus = "подключение…";
                    break;
            }
        }

        _canvas.Model = model;

        // tray icon + tooltip
        if (_lastTrayState != model.State && _icons.TryGetValue(model.State, out var icon))
        {
            _lastTrayState = model.State;
            try { _tray.Icon = icon; } catch { }
        }
        string trayText = "CableBridge — " + _shortStatus;
        if (trayText.Length > 62) trayText = trayText[..62];
        if (trayText != _lastTrayText)
        {
            _lastTrayText = trayText;
            try { _tray.Text = trayText; } catch { }
        }
    }

    private void UpdateTrayMenu()
    {
        _miToggle.Text = _bridge.Running ? "Остановить мост" : "Подключить мост";
        _miStatus.Text = "Статус: " + _shortStatus;
    }

    private string BtHint(BtState bt)
    {
        if (!_settings.BluetoothEnabled) return "Подключите телефон кабелем USB";
        return bt switch
        {
            BtState.Unsupported => "Bluetooth на ПК недоступен — используйте USB-кабель",
            BtState.Connecting => "Bluetooth: подключаюсь к телефону…",
            BtState.Connected => "Bluetooth: телефон на связи",
            _ => "USB: подключите кабель · Bluetooth: жду телефон в приложении",
        };
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes.ToString(CultureInfo.CurrentCulture) + " Б";
        double v = bytes / 1024.0;
        if (v < 1024) return v.ToString(v >= 100 ? "0" : "0.#", CultureInfo.CurrentCulture) + " КБ";
        v /= 1024.0;
        if (v < 1024) return v.ToString(v >= 100 ? "0" : "0.##", CultureInfo.CurrentCulture) + " МБ";
        v /= 1024.0;
        return v.ToString("0.##", CultureInfo.CurrentCulture) + " ГБ";
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond < 1024) return Math.Round(bytesPerSecond).ToString(CultureInfo.CurrentCulture) + " Б/с";
        double v = bytesPerSecond / 1024.0;
        if (v < 1024) return v.ToString(v >= 100 ? "0" : "0.#", CultureInfo.CurrentCulture) + " КБ/с";
        v /= 1024.0;
        return v.ToString("0.##", CultureInfo.CurrentCulture) + " МБ/с";
    }
}
