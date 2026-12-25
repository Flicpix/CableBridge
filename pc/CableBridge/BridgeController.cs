using System.Net.Sockets;

namespace CableBridge;

/// <summary>Glues the local SOCKS5 server and the ADB reverse tunnel together.</summary>
public sealed class BridgeController : IDisposable
{
    public Socks5Server Socks { get; } = new();
    public AdbManager Adb { get; } = new();

    public bool Running { get; private set; }
    public string? StartError { get; private set; }

    public event Action? Changed;

    public bool Start()
    {
        if (Running) return true;
        StartError = null;
        try
        {
            Socks.Start();
        }
        catch (SocketException ex)
        {
            Running = false;
            StartError = $"Не удалось занять порт 127.0.0.1:{Socks5Server.ProtocolPort}: {ex.Message}";
            AppLog.Error(StartError);
            Changed?.Invoke();
            return false;
        }
        Running = true;
        AppLog.Info("Мост запущен");
        Adb.Start();
        Changed?.Invoke();
        return true;
    }

    public void Stop()
    {
        if (!Running)
        {
            Adb.Stop();
            return;
        }
        Adb.Stop();
        Socks.Stop();
        Running = false;
        AppLog.Info("Мост остановлен");
        Changed?.Invoke();
    }

    public void Dispose()
    {
        try { Stop(); } catch { }
        Socks.Dispose();
    }
}
