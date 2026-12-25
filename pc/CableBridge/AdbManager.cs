using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CableBridge;

public enum BridgeState
{
    Stopped,
    Starting,
    WaitingForDevice,
    Unauthorized,
    Connecting,
    Connected,
    Error,
}

public sealed record AdbStatus(
    BridgeState State,
    string Title,
    string Detail,
    string? Model,
    string? Serial);

/// <summary>
/// Keeps the USB bridge alive: watches connected Android devices via ADB and
/// maintains `adb reverse tcp:38271 tcp:38271` for the active device.
/// </summary>
public sealed class AdbManager : IDisposable
{
    public const int Port = Socks5Server.ProtocolPort;

    private readonly object _gate = new();
    private readonly string? _adbPath;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _startedServer;
    private string? _lastSerial;
    private string _model = "";
    private DateTime _lastReverseCheck = DateTime.MinValue;
    private bool _reverseReady;
    private volatile AdbStatus _status = new(BridgeState.Stopped, "Мост остановлен", "Нажмите «Подключить мост», чтобы начать", null, null);

    public AdbManager()
    {
        _adbPath = FindAdb();
    }

    public string? AdbPath => _adbPath;
    public AdbStatus Status => _status;

    public void Start()
    {
        lock (_gate)
        {
            if (_loop != null) return;
            if (_adbPath == null)
            {
                SetStatus(BridgeState.Error, "adb.exe не найден",
                    "Положите platform-tools рядом с CableBridge.exe или установите Android SDK Platform-Tools", null, null);
                return;
            }
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => LoopAsync(ct), CancellationToken.None);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? loop;
        string? serial;
        bool killServer;
        lock (_gate)
        {
            cts = _cts;
            loop = _loop;
            serial = _lastSerial;
            killServer = _startedServer;
            _cts = null;
            _loop = null;
            _startedServer = false;
            _lastSerial = null;
            _reverseReady = false;
        }
        try { cts?.Cancel(); } catch { }
        try { loop?.Wait(1500); } catch { }

        string? adb = _adbPath;
        if (adb != null)
        {
            Task.Run(() =>
            {
                try
                {
                    if (serial != null)
                    {
                        RunAdbAsync($"-s {serial} reverse --remove tcp:{Port} tcp:{Port}", 1500, CancellationToken.None)
                            .ConfigureAwait(false).GetAwaiter().GetResult();
                    }
                    if (killServer)
                    {
                        RunAdbAsync("kill-server", 2000, CancellationToken.None).ConfigureAwait(false).GetAwaiter().GetResult();
                    }
                }
                catch { }
            }).Wait(4000);
        }

        cts?.Dispose();
        SetStatus(BridgeState.Stopped, "Мост остановлен", "Нажмите «Подключить мост», чтобы начать", null, null);
    }

    public void Dispose() => Stop();

    private void SetStatus(BridgeState state, string title, string detail, string? model, string? serial)
    {
        _status = new AdbStatus(state, title, detail, model, serial);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        SetStatus(BridgeState.Starting, "Запуск…", "Проверяю подключение к ADB", null, null);

        bool serverWasRunning = await IsAdbServerRunningAsync(ct).ConfigureAwait(false);
        var (code, output) = await RunAdbAsync("start-server", 10000, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return;
        if (code != 0)
        {
            AppLog.Error("adb start-server: " + FirstLine(output));
            SetStatus(BridgeState.Error, "ADB не запускается", FirstLine(output) is { Length: > 0 } msg ? msg : "Проверьте, что adb.exe на месте и не блокируется антивирусом", null, null);
            return;
        }
        _startedServer = !serverWasRunning;
        AppLog.Info($"ADB готов ({(serverWasRunning ? "сервер уже работал" : "сервер запущен нами")}), adb: {_adbPath}");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                AppLog.Warn("ADB poll: " + ex.Message);
            }
            try { await Task.Delay(1000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var (code, output) = await RunAdbAsync("devices -l", 5000, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return;
        if (code != 0)
        {
            SetStatus(BridgeState.Connecting, "Ожидание ADB…", "ADB временно не отвечает, повторяю попытку", null, null);
            return;
        }

        string? serial = null;
        bool unauthorized = false;
        bool any = false;
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) || raw.StartsWith('*')) continue;
            var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            any = true;
            if (parts[1] == "device") { serial ??= parts[0]; }
            else if (parts[1] == "unauthorized") unauthorized = true;
        }

        if (serial == null)
        {
            _reverseReady = false;
            _lastSerial = null;
            if (unauthorized)
            {
                SetStatus(BridgeState.Unauthorized, "Нужно разрешение",
                    "Разблокируйте телефон и нажмите «Разрешить» в запросе «Отладка по USB»", null, null);
            }
            else if (!any)
            {
                SetStatus(BridgeState.WaitingForDevice, "Ожидание телефона",
                    "Подключите телефон к ПК по USB-кабелю", null, null);
            }
            else
            {
                SetStatus(BridgeState.Connecting, "Подключение…", "Телефон найден, жду готовности ADB", null, null);
            }
            return;
        }

        if (serial != _lastSerial)
        {
            _lastSerial = serial;
            _reverseReady = false;
            _lastReverseCheck = DateTime.MinValue;
            _model = await GetModelAsync(serial, ct).ConfigureAwait(false);
            AppLog.Info($"Найдено устройство: {_model} ({serial})");
        }

        bool needCheck = !_reverseReady || (DateTime.UtcNow - _lastReverseCheck) > TimeSpan.FromSeconds(3);
        if (needCheck)
        {
            _lastReverseCheck = DateTime.UtcNow;
            var list = await RunAdbAsync($"-s {serial} reverse --list", 4000, ct).ConfigureAwait(false);
            bool present = list.code == 0 && list.output.Contains($"tcp:{Port}", StringComparison.Ordinal);
            if (!present)
            {
                _reverseReady = false;
                var res = await RunAdbAsync($"-s {serial} reverse tcp:{Port} tcp:{Port}", 5000, ct).ConfigureAwait(false);
                if (res.code != 0)
                {
                    AppLog.Warn("adb reverse не установлен: " + FirstLine(res.output));
                    SetStatus(BridgeState.Connecting, "Настройка туннеля…", "Не удалось пробросить порт, повторяю попытку", _model, serial);
                    return;
                }
                AppLog.Info($"ADB reverse tcp:{Port} установлен для {serial}");
                _reverseReady = true;
            }
            else
            {
                _reverseReady = true;
            }
        }

        SetStatus(BridgeState.Connected, "Подключено", "Телефон выходит в интернет через этот ПК", _model, serial);
    }

    private async Task<string> GetModelAsync(string serial, CancellationToken ct)
    {
        var res = await RunAdbAsync($"-s {serial} shell getprop ro.product.model", 4000, ct).ConfigureAwait(false);
        if (res.code == 0)
        {
            string model = res.output.Trim();
            if (model.Length > 0 && model.Length < 64 && !model.Contains('\n'))
            {
                return model;
            }
        }
        return "Android-устройство";
    }

    private static string FirstLine(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('*')) return line;
        }
        return "";
    }

    private static async Task<bool> IsAdbServerRunningAsync(CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(400);
            await client.ConnectAsync(IPAddress.Loopback, 5037, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
    }

    private async Task<(int code, string output)> RunAdbAsync(string args, int timeoutMs, CancellationToken ct)
    {
        string? adb = _adbPath;
        if (adb == null) return (-1, "adb.exe не найден");
        try
        {
            var psi = new ProcessStartInfo(adb, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using var process = new Process { StartInfo = psi };
            if (!process.Start()) return (-1, "не удалось запустить adb");
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                return (-1, "timeout");
            }
            string outText = await stdout.ConfigureAwait(false);
            string errText = await stderr.ConfigureAwait(false);
            return (process.ExitCode, outText + errText);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static string? FindAdb()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe"),
            Path.Combine(AppContext.BaseDirectory, "adb.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "adb.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe"),
        };
        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string c = Path.Combine(dir.Trim().Trim('"'), "adb.exe");
                    if (File.Exists(c)) return c;
                }
                catch { }
            }
        }
        return null;
    }
}
