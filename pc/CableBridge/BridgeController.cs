using System.Net.Sockets;

namespace CableBridge;

/// <summary>Glues the local SOCKS5 server, the ADB reverse (USB) tunnel and the Bluetooth tunnel together.</summary>
public sealed class BridgeController : IDisposable
{
    public Socks5Server Socks { get; } = new();
    public AdbManager Adb { get; } = new();
    public BluetoothBridge Bt { get; } = new();

    public bool Running { get; private set; }
    public bool BluetoothEnabled { get; private set; } = true;
    public string? StartError { get; private set; }

    public event Action? Changed;

    public bool Start(bool bluetoothEnabled = true)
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
        BluetoothEnabled = bluetoothEnabled;
        AppLog.Info("Мост запущен");
        Adb.Start();
        if (bluetoothEnabled) Bt.Start();
        Changed?.Invoke();
        return true;
    }

    /// <summary>Starts or stops the Bluetooth listener while the bridge is running.</summary>
    public void SetBluetoothEnabled(bool enabled)
    {
        BluetoothEnabled = enabled;
        if (!Running) return;
        if (enabled)
        {
            AppLog.Info("Bluetooth-режим включён");
            Bt.Start();
        }
        else
        {
            Bt.Stop();
            AppLog.Info("Bluetooth-режим выключен");
        }
        Changed?.Invoke();
    }

    public void Stop()
    {
        if (!Running)
        {
            Bt.Stop();
            Adb.Stop();
            return;
        }
        Bt.Stop();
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
        Bt.Dispose();
    }
}
