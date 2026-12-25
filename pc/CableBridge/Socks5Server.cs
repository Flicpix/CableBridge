using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CableBridge;

/// <summary>
/// SOCKS5 server for loopback (127.0.0.1). Supports CONNECT and the "UDP in TCP"
/// command (CMD=5, framing used by hev-socks5-tunnel), which lets UDP and DNS
/// travel through the ADB reverse TCP tunnel.
/// </summary>
public sealed class Socks5Server : IDisposable
{
    public const int ProtocolPort = 38271;

    private readonly object _gate = new();
    private readonly int _port;
    private CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private volatile bool _running;

    private long _bytesUp, _bytesDown, _totalConnections, _activeConnections, _udpSessions;

    public Socks5Server(int port = ProtocolPort)
    {
        _port = port;
    }

    public bool Running => _running;
    public int Port => _port;
    public long BytesUp => Interlocked.Read(ref _bytesUp);
    public long BytesDown => Interlocked.Read(ref _bytesDown);
    public long UdpSessions => Interlocked.Read(ref _udpSessions);
    public int ActiveConnections => (int)Interlocked.Read(ref _activeConnections);
    public long TotalConnections => Interlocked.Read(ref _totalConnections);

    /// <summary>Throws SocketException if the port cannot be bound.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            var listener = new TcpListener(IPAddress.Loopback, _port);
            listener.Start(512);
            _listener = listener;
            _cts = new CancellationTokenSource();
            Volatile.Write(ref _bytesUp, 0);
            Volatile.Write(ref _bytesDown, 0);
            Volatile.Write(ref _totalConnections, 0);
            Volatile.Write(ref _activeConnections, 0);
            Volatile.Write(ref _udpSessions, 0);
            _running = true;
            _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
            AppLog.Info($"SOCKS5-сервер запущен на 127.0.0.1:{_port}");
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            try { _cts.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _listener = null;
            AppLog.Info("SOCKS5-сервер остановлен");
        }
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptSocketAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(30, CancellationToken.None).ConfigureAwait(false);
                continue;
            }
            client.NoDelay = true;
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken serverToken)
    {
        using (client)
        {
            try
            {
                using var hs = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                hs.CancelAfter(TimeSpan.FromSeconds(20));
                var ct = hs.Token;

                // --- greeting ---
                byte[] head = new byte[2];
                if (!await ReadExactAsync(client, head, ct).ConfigureAwait(false)) return;
                if (head[0] != 5) return;
                int nMethods = head[1];
                if (nMethods > 0)
                {
                    byte[] methods = new byte[nMethods];
                    if (!await ReadExactAsync(client, methods, ct).ConfigureAwait(false)) return;
                }
                await SendAllAsync(client, new byte[] { 5, 0 }, ct).ConfigureAwait(false);

                // --- request ---
                byte[] req = new byte[4];
                if (!await ReadExactAsync(client, req, ct).ConfigureAwait(false)) return;
                if (req[0] != 5) return;
                int cmd = req[1];
                int atyp = req[3];

                string? host;
                IPAddress? ip;
                try
                {
                    (host, ip) = await ReadAddressAsync(client, atyp, ct).ConfigureAwait(false);
                }
                catch (NotSupportedException)
                {
                    await SendReplyAsync(client, 8, ct).ConfigureAwait(false);
                    return;
                }
                byte[] portBuf = new byte[2];
                if (!await ReadExactAsync(client, portBuf, ct).ConfigureAwait(false)) return;
                int port = (portBuf[0] << 8) | portBuf[1];

                if (cmd == 1)
                {
                    await HandleConnectAsync(client, host, ip, port, serverToken).ConfigureAwait(false);
                }
                else if (cmd == 5)
                {
                    await HandleUdpInTcpAsync(client, serverToken).ConfigureAwait(false);
                }
                else
                {
                    await SendReplyAsync(client, 7, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
            {
                // Client disconnected / server stopping: normal.
            }
            catch (Exception ex)
            {
                AppLog.Warn("SOCKS5: " + ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ TCP

    private async Task HandleConnectAsync(Socket client, string? host, IPAddress? ip, int port, CancellationToken serverToken)
    {
        Socket? remote = null;
        Interlocked.Increment(ref _totalConnections);
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            connectCts.CancelAfter(TimeSpan.FromSeconds(12));

            IPAddress[] targets;
            if (ip != null)
            {
                targets = new[] { ip };
            }
            else
            {
                try
                {
                    targets = await Dns.GetHostAddressesAsync(host!, connectCts.Token).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    targets = Array.Empty<IPAddress>();
                }
                if (targets.Length == 0)
                {
                    await SendReplyAsync(client, 4, connectCts.Token).ConfigureAwait(false);
                    return;
                }
            }

            byte rep = 0;
            Exception? lastError = null;
            foreach (var addr in targets.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            {
                var candidate = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await candidate.ConnectAsync(new IPEndPoint(addr, port), connectCts.Token).ConfigureAwait(false);
                    remote = candidate;
                    break;
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    candidate.Dispose();
                    lastError = ex;
                    if (connectCts.IsCancellationRequested) break;
                }
            }

            if (remote == null)
            {
                rep = MapError(lastError);
                await SendReplyAsync(client, rep, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (!await SendReplyAsync(client, 0, CancellationToken.None).ConfigureAwait(false))
            {
                remote.Dispose();
                return;
            }

            Interlocked.Increment(ref _activeConnections);
            try
            {
                await RelayAsync(client, remote, serverToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _activeConnections);
            }
        }
        finally
        {
            remote?.Dispose();
        }
    }

    private async Task RelayAsync(Socket client, Socket remote, CancellationToken serverToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        var up = PumpAsync(client, remote, n => Interlocked.Add(ref _bytesUp, n), cts);
        var down = PumpAsync(remote, client, n => Interlocked.Add(ref _bytesDown, n), cts);
        try
        {
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private static async Task PumpAsync(Socket from, Socket to, Action<int> account, CancellationTokenSource cts)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (true)
            {
                int n = await from.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, cts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                account(n);
                int offset = 0;
                while (offset < n)
                {
                    int sent = await to.SendAsync(buffer.AsMemory(offset, n - offset), SocketFlags.None, cts.Token).ConfigureAwait(false);
                    if (sent <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                    offset += sent;
                }
            }
            // Graceful half-close: let the other direction finish.
            try { to.Shutdown(SocketShutdown.Send); } catch { }
        }
        catch
        {
            try { cts.Cancel(); } catch { }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---------------------------------------------------- UDP in TCP (CMD=5)

    /// <summary>
    /// Datagram framing used by hev-socks5-tunnel for "udp: tcp":
    /// [datlen: uint16 BE][hdrlen: uint8 = 3 + addrlen][ATYP][ADDR][PORT BE][DATA].
    /// </summary>
    private async Task HandleUdpInTcpAsync(Socket client, CancellationToken serverToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        using var udp = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            udp.DualMode = true;
            udp.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        }
        catch (Exception ex)
        {
            AppLog.Warn("UDP-сокет недоступен: " + ex.Message);
            try { await SendReplyAsync(client, 1, CancellationToken.None).ConfigureAwait(false); } catch { }
            return;
        }

        if (!await SendReplyAsync(client, 0, CancellationToken.None).ConfigureAwait(false)) return;

        Interlocked.Increment(ref _udpSessions);
        try
        {
            using var writeLock = new SemaphoreSlim(1, 1);

            Task forward = Task.Run(async () =>
            {
                try
                {
                    byte[] prefix = new byte[3];
                    while (!cts.IsCancellationRequested)
                    {
                        if (!await ReadExactAsync(client, prefix, cts.Token).ConfigureAwait(false)) break;
                        int dataLen = (prefix[0] << 8) | prefix[1];
                        int hdrLen = prefix[2];
                        int addrLen = hdrLen - 3;
                        if (addrLen < 4 || addrLen > 262) break;
                        byte[] addrBuf = new byte[addrLen];
                        if (!await ReadExactAsync(client, addrBuf, cts.Token).ConfigureAwait(false)) break;
                        byte[] data = new byte[dataLen];
                        if (dataLen > 0 && !await ReadExactAsync(client, data, cts.Token).ConfigureAwait(false)) break;

                        IPAddress? targetIp;
                        string? targetHost = null;
                        int atyp = addrBuf[0];
                        if (atyp == 1 && addrLen == 7)
                        {
                            targetIp = new IPAddress(addrBuf.AsSpan(1, 4));
                        }
                        else if (atyp == 4 && addrLen == 19)
                        {
                            targetIp = new IPAddress(addrBuf.AsSpan(1, 16));
                        }
                        else if (atyp == 3)
                        {
                            int nameLen = addrBuf[1];
                            if (nameLen + 4 != addrLen) break;
                            targetHost = Encoding.ASCII.GetString(addrBuf, 2, nameLen);
                            targetIp = null;
                        }
                        else break;

                        int port = (addrBuf[addrLen - 2] << 8) | addrBuf[addrLen - 1];
                        if (port == 0) continue;

                        if (targetIp == null)
                        {
                            try
                            {
                                var resolved = await Dns.GetHostAddressesAsync(targetHost!, cts.Token).ConfigureAwait(false);
                                targetIp = resolved.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                                           ?? resolved.FirstOrDefault();
                            }
                            catch (SocketException) { }
                            if (targetIp == null) continue;
                        }

                        try
                        {
                            await udp.SendToAsync(data, SocketFlags.None, new IPEndPoint(targetIp, port), cts.Token).ConfigureAwait(false);
                            Interlocked.Add(ref _bytesUp, dataLen);
                        }
                        catch (SocketException) { }
                    }
                }
                catch { }
                finally { try { cts.Cancel(); } catch { } }
            }, CancellationToken.None);

            Task backward = Task.Run(async () =>
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65535);
                try
                {
                    var any = new IPEndPoint(IPAddress.IPv6Any, 0);
                    while (!cts.IsCancellationRequested)
                    {
                        SocketReceiveFromResult result;
                        try
                        {
                            result = await udp.ReceiveFromAsync(buffer.AsMemory(0, 65535), SocketFlags.None, any, cts.Token).ConfigureAwait(false);
                        }
                        catch { break; }
                        if (result.ReceivedBytes <= 0) continue;

                        var remote = Normalize((IPEndPoint)result.RemoteEndPoint);
                        byte[] frame = BuildUdpFrame(remote, buffer.AsSpan(0, result.ReceivedBytes));
                        Interlocked.Add(ref _bytesDown, result.ReceivedBytes);

                        await writeLock.WaitAsync(cts.Token).ConfigureAwait(false);
                        try
                        {
                            await SendAllAsync(client, frame, cts.Token).ConfigureAwait(false);
                        }
                        catch { break; }
                        finally { writeLock.Release(); }
                    }
                }
                catch { }
                finally { try { cts.Cancel(); } catch { } }
            }, CancellationToken.None);

            await Task.WhenAny(forward, backward).ConfigureAwait(false);
            try { cts.Cancel(); } catch { }
            try { udp.Close(); } catch { }
            try { await Task.WhenAll(forward, backward).ConfigureAwait(false); } catch { }
        }
        finally
        {
            Interlocked.Decrement(ref _udpSessions);
        }
    }

    private static IPEndPoint Normalize(IPEndPoint ep)
    {
        if (ep.Address.IsIPv4MappedToIPv6)
        {
            return new IPEndPoint(ep.Address.MapToIPv4(), ep.Port);
        }
        return ep;
    }

    private static byte[] BuildUdpFrame(IPEndPoint remote, ReadOnlySpan<byte> payload)
    {
        bool v4 = remote.AddressFamily == AddressFamily.InterNetwork;
        int addrFieldLen = 1 + (v4 ? 4 : 16) + 2;
        int hdrLen = 3 + addrFieldLen;
        byte[] frame = new byte[hdrLen + payload.Length];

        frame[0] = (byte)(payload.Length >> 8);
        frame[1] = (byte)payload.Length;
        frame[2] = (byte)hdrLen;

        int o = 3;
        byte[] addrBytes = remote.Address.GetAddressBytes();
        frame[o++] = v4 ? (byte)1 : (byte)4;
        addrBytes.CopyTo(frame, o);
        o += addrBytes.Length;
        frame[o++] = (byte)(remote.Port >> 8);
        frame[o++] = (byte)remote.Port;
        payload.CopyTo(frame.AsSpan(o));

        return frame;
    }

    // ------------------------------------------------------------- helpers

    private static async Task<(string? host, IPAddress? ip)> ReadAddressAsync(Socket s, int atyp, CancellationToken ct)
    {
        switch (atyp)
        {
            case 1:
            {
                byte[] a = new byte[4];
                if (!await ReadExactAsync(s, a, ct).ConfigureAwait(false)) throw new IOException("EOF");
                return (null, new IPAddress(a));
            }
            case 4:
            {
                byte[] a = new byte[16];
                if (!await ReadExactAsync(s, a, ct).ConfigureAwait(false)) throw new IOException("EOF");
                return (null, new IPAddress(a));
            }
            case 3:
            {
                byte[] len = new byte[1];
                if (!await ReadExactAsync(s, len, ct).ConfigureAwait(false)) throw new IOException("EOF");
                byte[] domain = new byte[len[0]];
                if (len[0] > 0 && !await ReadExactAsync(s, domain, ct).ConfigureAwait(false)) throw new IOException("EOF");
                return (Encoding.ASCII.GetString(domain), null);
            }
            default:
                throw new NotSupportedException();
        }
    }

    private static byte MapError(Exception? ex) => ex switch
    {
        SocketException se => se.SocketErrorCode switch
        {
            SocketError.ConnectionRefused => 5,
            SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostNotFound => 4,
            SocketError.TimedOut => 6,
            SocketError.AccessDenied => 2,
            _ => 1,
        },
        OperationCanceledException => 6,
        _ => 1,
    };

    private static Task<bool> SendReplyAsync(Socket s, byte code, CancellationToken ct)
    {
        byte[] reply = { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 };
        return SendAllAsync(s, reply, ct);
    }

    private static async Task<bool> SendAllAsync(Socket s, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        try
        {
            int sent = 0;
            while (sent < data.Length)
            {
                int n = await s.SendAsync(data[sent..], SocketFlags.None, ct).ConfigureAwait(false);
                if (n <= 0) return false;
                sent += n;
            }
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            return false;
        }
    }

    private static async Task<bool> ReadExactAsync(Socket s, Memory<byte> buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await s.ReceiveAsync(buffer[read..], SocketFlags.None, ct).ConfigureAwait(false);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }
}
