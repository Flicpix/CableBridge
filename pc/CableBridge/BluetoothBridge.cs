using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace CableBridge;

public enum BtState
{
    Stopped,
    Unsupported,
    Waiting,     // adapter is available, no phone is listening yet
    Connecting,  // phone found, opening the RFCOMM connection
    Connected,
}

/// <summary>
/// PC side of the Bluetooth transport. Looks for a paired phone that advertises the
/// CableBridge RFCOMM service, connects to it and keeps the link alive (reconnecting
/// when it drops). The phone is the RFCOMM server, so nothing has to be configured
/// on the PC besides pairing the phone in Windows.
/// </summary>
public sealed class BluetoothBridge : IDisposable
{
    public static readonly Guid ServiceUuid = new("43b1a7e2-5c2d-4f3e-9b8a-1e6d2c0b7f10");

    private const int ConnectTimeoutMs = 8000;
    private const int DiscoveryIntervalMs = 3000;
    private const int ServiceQueryTimeoutMs = 5000;

    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private BluetoothLink? _link;
    private volatile BtState _state = BtState.Stopped;
    private volatile string? _deviceName;

    public BtState State => _state;
    public string? DeviceName => _deviceName;
    public bool Connected => _state == BtState.Connected;

    public event Action? Changed;

    public void Start()
    {
        lock (_gate)
        {
            if (_loop != null) return;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => LoopAsync(ct), CancellationToken.None);
            Changed?.Invoke();
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? loop;
        BluetoothLink? link;
        lock (_gate)
        {
            cts = _cts;
            loop = _loop;
            link = _link;
            _cts = null;
            _loop = null;
            _link = null;
        }
        try { cts?.Cancel(); } catch { }
        try { link?.Close("мост остановлен"); } catch { }
        try { loop?.Wait(2500); } catch { }
        cts?.Dispose();
        SetState(BtState.Stopped, null);
    }

    public void Dispose() => Stop();

    private void SetState(BtState state, string? name)
    {
        bool changed = _state != state || !string.Equals(_deviceName, name, StringComparison.Ordinal);
        _state = state;
        _deviceName = name;
        if (changed) Changed?.Invoke();
    }

    /// <summary>Asks one paired device (via SDP) whether it advertises the CableBridge RFCOMM service.</summary>
    private static async Task<(DeviceInformation Info, RfcommDeviceService? Service)> FindServiceOnDeviceAsync(
        DeviceInformation info, CancellationToken ct)
    {
        RfcommDeviceService? svc = null;
        try
        {
            BluetoothDevice? dev = await BluetoothDevice.FromIdAsync(info.Id);
            if (dev != null)
            {
                Task<RfcommDeviceServicesResult> query = dev.GetRfcommServicesForIdAsync(
                    RfcommServiceId.FromUuid(ServiceUuid), BluetoothCacheMode.Uncached).AsTask();
                Task finished = await Task.WhenAny(query, Task.Delay(ServiceQueryTimeoutMs, ct)).ConfigureAwait(false);
                if (finished == query)
                {
                    RfcommDeviceServicesResult result = await query.ConfigureAwait(false);
                    if (result.Error == BluetoothError.Success && result.Services.Count > 0)
                    {
                        svc = result.Services[0];
                        for (int i = 1; i < result.Services.Count; i++)
                        {
                            try { result.Services[i].Dispose(); } catch { }
                        }
                    }
                    else
                    {
                        foreach (var s in result.Services)
                        {
                            try { s.Dispose(); } catch { }
                        }
                    }
                }
                else
                {
                    // Timed out (device is off or out of range): dispose the result if it comes later.
                    _ = query.ContinueWith(t =>
                    {
                        try
                        {
                            if (t.Status == TaskStatus.RanToCompletion)
                            {
                                foreach (var s in t.Result.Services) s.Dispose();
                            }
                            else
                            {
                                _ = t.Exception;
                            }
                        }
                        catch { }
                    }, TaskContinuationOptions.ExecuteSynchronously);
                }
            }
        }
        catch
        {
            // Device is unreachable or does not speak RFCOMM: it simply is not our phone.
            svc = null;
        }
        return (info, svc);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        bool unsupportedLogged = false;
        bool waitingLogged = false;
        string? lastTargetId = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                BluetoothAdapter? adapter;
                try
                {
                    adapter = await BluetoothAdapter.GetDefaultAsync();
                }
                catch
                {
                    adapter = null;
                }
                if (adapter == null)
                {
                    if (!unsupportedLogged)
                    {
                        unsupportedLogged = true;
                        AppLog.Warn("Bluetooth: адаптер не найден или выключен — Bluetooth-режим недоступен");
                    }
                    SetState(BtState.Unsupported, null);
                    await Task.Delay(15000, ct).ConfigureAwait(false);
                    continue;
                }
                unsupportedLogged = false;

                // Find a paired phone that currently advertises our RFCOMM service. Every
                // paired device is queried in parallel with a short timeout, so one unreachable
                // gadget (headphones, watch) cannot delay the phone by seconds.
                string? targetId = null;
                string targetName = "";
                RfcommDeviceService? service = null;
                try
                {
                    var found = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true));
                    var infos = new List<DeviceInformation>(found.Count);
                    if (lastTargetId != null)
                    {
                        // Try the phone that worked last time first.
                        foreach (var di in found)
                        {
                            if (di.Id == lastTargetId) infos.Insert(0, di);
                            else infos.Add(di);
                        }
                    }
                    else
                    {
                        foreach (var di in found) infos.Add(di);
                    }

                    var pending = new List<Task<(DeviceInformation Info, RfcommDeviceService? Service)>>(infos.Count);
                    foreach (var info in infos)
                    {
                        pending.Add(FindServiceOnDeviceAsync(info, ct));
                    }
                    while (pending.Count > 0)
                    {
                        Task<(DeviceInformation Info, RfcommDeviceService? Service)> done =
                            await Task.WhenAny(pending).ConfigureAwait(false);
                        pending.Remove(done);
                        ct.ThrowIfCancellationRequested();
                        var (info, svc) = await done.ConfigureAwait(false);
                        if (svc != null)
                        {
                            targetId = info.Id;
                            targetName = string.IsNullOrWhiteSpace(info.Name) ? "Телефон" : info.Name;
                            service = svc;
                            break;
                        }
                    }
                    // Queries still in flight for other devices: dispose whatever they return.
                    foreach (var leftover in pending)
                    {
                        _ = leftover.ContinueWith(t =>
                        {
                            if (t.Status == TaskStatus.RanToCompletion)
                            {
                                try { t.Result.Service?.Dispose(); } catch { }
                            }
                            else
                            {
                                _ = t.Exception;
                            }
                        }, TaskContinuationOptions.ExecuteSynchronously);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Warn("Bluetooth: поиск телефона: " + ex.Message);
                    await Task.Delay(DiscoveryIntervalMs, ct).ConfigureAwait(false);
                    continue;
                }

                if (service == null)
                {
                    if (!waitingLogged)
                    {
                        waitingLogged = true;
                        AppLog.Info("Bluetooth: ожидание телефона (включите режим «Bluetooth» в приложении CableBridge)");
                    }
                    SetState(BtState.Waiting, null);
                    await Task.Delay(DiscoveryIntervalMs, ct).ConfigureAwait(false);
                    continue;
                }
                waitingLogged = false;
                lastTargetId = targetId;

                StreamSocket? socket = null;
                try
                {
                    SetState(BtState.Connecting, targetName);
                    socket = new StreamSocket();
                    Task connectTask = socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName).AsTask();
                    Task finished = await Task.WhenAny(connectTask, Task.Delay(ConnectTimeoutMs, ct)).ConfigureAwait(false);
                    if (finished != connectTask)
                    {
                        _ = connectTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        ct.ThrowIfCancellationRequested();
                        socket.Dispose();
                        continue;
                    }
                    await connectTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { socket?.Dispose(); } catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    try { socket?.Dispose(); } catch { }
                    AppLog.Warn("Bluetooth: не удалось подключиться к " + targetName + ": " + ex.Message);
                    SetState(BtState.Waiting, null);
                    await Task.Delay(DiscoveryIntervalMs, ct).ConfigureAwait(false);
                    continue;
                }
                finally
                {
                    try { service.Dispose(); } catch { }
                }

                var link = new BluetoothLink(socket);
                lock (_gate)
                {
                    if (ct.IsCancellationRequested)
                    {
                        link.Close("остановлено");
                        return;
                    }
                    _link = link;
                }
                link.Start();
                AppLog.Info($"Bluetooth: подключён телефон {targetName}");
                SetState(BtState.Connected, targetName);
                await link.Completion.ConfigureAwait(false);
                lock (_gate)
                {
                    if (ReferenceEquals(_link, link)) _link = null;
                }
                string reason = link.CloseReason;
                link.Dispose();
                SetState(BtState.Waiting, null);
                AppLog.Info("Bluetooth: соединение закрыто" + (string.IsNullOrEmpty(reason) ? "" : " (" + reason + ")"));
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Bluetooth: " + ex.Message);
        }
        finally
        {
            SetState(BtState.Stopped, null);
        }
    }
}
