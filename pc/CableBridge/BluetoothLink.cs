using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using Windows.Networking.Sockets;

namespace CableBridge;

/// <summary>
/// Multiplexed byte-stream tunnel over one Bluetooth RFCOMM socket.
/// <para>
/// The phone is the RFCOMM server. When an app on the phone connects to the local SOCKS5
/// listener, the phone opens a logical stream (OPEN) and sends its bytes (DATA). For every
/// stream the PC opens a TCP connection to its own Socks5Server on 127.0.0.1:38271 and relays
/// the bytes in both directions, so SOCKS5 (TCP and UDP-in-TCP) works unchanged over Bluetooth.
/// </para>
/// Frame on the wire: [type:u8][streamId:u32 BE][length:u32 BE][payload:length bytes].
/// <para>
/// Flow control: every stream starts with a StreamWindowBytes send allowance in each
/// direction. A peer returns credit with a WINDOW_UPDATE frame (payload: u32 BE bytes)
/// after it has written the received bytes to its local TCP connection. The link reader
/// therefore never blocks on a slow stream, so one stalled connection cannot trip the
/// keepalive watchdog or hold up other streams.
/// </para>
/// </summary>
internal sealed class BluetoothLink : IDisposable
{
    public const byte FrameOpen = 1;
    public const byte FrameData = 2;
    public const byte FrameClose = 3;
    public const byte FramePing = 4;
    public const byte FramePong = 5;
    public const byte FrameWindow = 6;

    private const int MaxPayload = 64 * 1024;
    private const int TcpChunk = 8 * 1024;
    /// <summary>Initial per-stream, per-direction send allowance; kept in sync with BluetoothMux.java.</summary>
    private const int StreamWindowBytes = 512 * 1024;
    private const int StreamQueueCapacity = 128;
    private const int LinkQueueCapacity = 1024;
    // At least two maximum-size frames always fit into one batch, so frames are never split.
    private const int TxBatchSize = 256 * 1024;
    private const long PingIntervalMs = 5000;
    private const long RxTimeoutMs = 15000;

    private readonly IDisposable? _owner;
    private readonly Stream _rx;
    private readonly Stream _tx;
    private readonly CancellationTokenSource _cts = new();
    private readonly FrameQueue _outgoing = new(LinkQueueCapacity);
    private readonly ConcurrentDictionary<uint, StreamSession> _sessions = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastRxTicks;
    private int _closeOnce;

    public BluetoothLink(StreamSocket socket)
        : this(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(), socket)
    {
    }

    /// <summary>Transport-agnostic constructor (also used by the loopback protocol tests).</summary>
    internal BluetoothLink(Stream rx, Stream tx, IDisposable? owner = null)
    {
        _owner = owner;
        _rx = rx;
        _tx = tx;
    }

    public string CloseReason { get; private set; } = "";
    public Task Completion => _closed.Task;

    public void Start()
    {
        Interlocked.Exchange(ref _lastRxTicks, Environment.TickCount64);
        _ = Task.Run(ReaderLoopAsync);
        _ = Task.Run(WriterLoopAsync);
        _ = Task.Run(PingLoopAsync);
        _ = Task.Run(WatchdogLoopAsync);
    }

    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closeOnce, 1) != 0) return;
        CloseReason = reason;
        try { _cts.Cancel(); } catch { }
        try { _outgoing.Complete(); } catch { }
        try { _owner?.Dispose(); } catch { }
        try { _rx.Dispose(); } catch { }
        try { _tx.Dispose(); } catch { }
        foreach (var kv in _sessions)
        {
            try { kv.Value.ShutdownFromLink(); } catch { }
        }
        _sessions.Clear();
        _closed.TrySetResult();
    }

    public void Dispose() => Close("остановлено");

    // ---------------------------------------------------------------- outgoing

    private bool Enqueue(Frame frame) => _outgoing.Add(frame, _cts.Token);

    private bool EnqueueData(uint id, byte[] data) => Enqueue(new Frame(FrameData, id, data));

    private void EnqueueClose(uint id) => Enqueue(new Frame(FrameClose, id, null));

    /// <summary>Returns stream credit to the phone after the bytes were written to the local TCP connection.</summary>
    private void EnqueueWindow(uint id, int credit)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)credit);
        Enqueue(new Frame(FrameWindow, id, payload));
    }

    private async Task WriterLoopAsync()
    {
        var batch = new byte[TxBatchSize];
        var frames = new List<Frame>(128);
        try
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                frames.Clear();
                if (!_outgoing.WaitAndTakeBatch(frames, 128, TxBatchSize, ct)) break;
                int pos = 0;
                foreach (var frame in frames) WriteFrame(batch, ref pos, frame);
                await _tx.WriteAsync(batch.AsMemory(0, pos), ct).ConfigureAwait(false);
                // WinRT RFCOMM output keeps small writes buffered until flushed; without this
                // the phone never sees keepalive frames or replies and drops the link by timeout.
                await _tx.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Close("ошибка записи: " + ex.Message);
        }
    }

    private static void WriteFrame(byte[] batch, ref int pos, Frame frame)
    {
        int len = frame.Data?.Length ?? 0;
        batch[pos] = frame.Type;
        BinaryPrimitives.WriteUInt32BigEndian(batch.AsSpan(pos + 1, 4), frame.Id);
        BinaryPrimitives.WriteUInt32BigEndian(batch.AsSpan(pos + 5, 4), (uint)len);
        pos += 9;
        if (len > 0)
        {
            Buffer.BlockCopy(frame.Data!, 0, batch, pos, len);
            pos += len;
        }
    }

    // ----------------------------------------------------------------- reading

    private async Task ReaderLoopAsync()
    {
        var ct = _cts.Token;
        var header = new byte[9];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(_rx, header, ct).ConfigureAwait(false)) break;
                byte type = header[0];
                uint id = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1, 4));
                uint rawLen = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5, 4));
                if (rawLen > MaxPayload) { Close("некорректный кадр"); return; }
                int len = (int)rawLen;
                byte[]? data = null;
                if (len > 0)
                {
                    data = new byte[len];
                    if (!await ReadExactAsync(_rx, data, ct).ConfigureAwait(false)) break;
                }
                Interlocked.Exchange(ref _lastRxTicks, Environment.TickCount64);
                HandleFrame(type, id, data);
            }
            if (!_cts.IsCancellationRequested) Close("телефон закрыл соединение");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested) Close("ошибка чтения: " + ex.Message);
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private void HandleFrame(byte type, uint id, byte[]? data)
    {
        switch (type)
        {
            case FrameOpen:
                // Registered synchronously, so DATA frames that follow immediately are queued
                // for the session until its local SOCKS5 connection is ready.
                OpenSession(id);
                break;
            case FrameData:
                if (data != null)
                {
                    if (_sessions.TryGetValue(id, out var session))
                    {
                        // Never blocks the reader thread: the phone cannot exceed the window we granted.
                        if (!session.EnqueueFromLink(data))
                        {
                            // Flow-control violation: drop this stream, keep the link.
                            if (_sessions.TryRemove(id, out var broken)) broken.CloseFromPeer();
                            EnqueueClose(id);
                        }
                    }
                    else
                    {
                        // Unknown stream (closed a moment ago): tell the phone to drop it too.
                        EnqueueClose(id);
                    }
                }
                break;
            case FrameWindow:
                if (data != null && data.Length >= 4)
                {
                    int credit = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0, 4));
                    if (_sessions.TryGetValue(id, out var target)) target.AddAllowance(credit);
                }
                break;
            case FrameClose:
                if (_sessions.TryRemove(id, out var closed))
                {
                    closed.CloseFromPeer();
                }
                break;
            case FramePing:
                Enqueue(new Frame(FramePong, id, data));
                break;
            case FramePong:
                break;
        }
    }

    // ------------------------------------------------------------------ streams

    private void OpenSession(uint id)
    {
        if (_cts.IsCancellationRequested) return;
        var session = new StreamSession(this, id);
        if (_sessions.TryAdd(id, session))
        {
            session.Start();
            return;
        }
        // Duplicate stream id: the phone restarted its counter, drop the old stream first.
        if (_sessions.TryRemove(id, out var old)) old.ShutdownFromLink();
        _sessions[id] = session;
        session.Start();
    }

    private void RemoveSession(uint id, StreamSession session)
    {
        if (_sessions.TryGetValue(id, out var current) && ReferenceEquals(current, session))
        {
            _sessions.TryRemove(id, out _);
        }
    }

    private readonly record struct Frame(byte Type, uint Id, byte[]? Data);

    /// <summary>
    /// Bounded FIFO with blocking add/take. Frames are taken strictly in order and only
    /// when they fit into the current batch, so per-stream byte order is never broken.
    /// </summary>
    private sealed class FrameQueue
    {
        private readonly Queue<Frame> _queue = new();
        private readonly int _capacity;
        private bool _completed;

        public FrameQueue(int capacity) => _capacity = capacity;

        public bool Add(Frame frame, CancellationToken ct)
        {
            lock (_queue)
            {
                while (_queue.Count >= _capacity && !_completed && !ct.IsCancellationRequested)
                {
                    Monitor.Wait(_queue, 100);
                }
                if (_completed || ct.IsCancellationRequested) return false;
                _queue.Enqueue(frame);
                Monitor.PulseAll(_queue);
                return true;
            }
        }

        public bool WaitAndTakeBatch(List<Frame> batch, int maxCount, int maxBytes, CancellationToken ct)
        {
            lock (_queue)
            {
                while (_queue.Count == 0)
                {
                    if (_completed || ct.IsCancellationRequested) return false;
                    Monitor.Wait(_queue, 100);
                }
                int bytes = 0;
                while (batch.Count < maxCount && _queue.Count > 0)
                {
                    var next = _queue.Peek();
                    int need = 9 + (next.Data?.Length ?? 0);
                    if (batch.Count > 0 && bytes + need > maxBytes) break;
                    _queue.Dequeue();
                    batch.Add(next);
                    bytes += need;
                }
                Monitor.PulseAll(_queue);
                return batch.Count > 0;
            }
        }

        public void Complete()
        {
            lock (_queue)
            {
                _completed = true;
                Monitor.PulseAll(_queue);
            }
        }
    }

    /// <summary>Relays one phone-side TCP stream to the local SOCKS5 server (and back).</summary>
    private sealed class StreamSession
    {
        private readonly BluetoothLink _link;
        private readonly uint _id;
        private readonly BlockingCollection<byte[]> _toTcp = new(new ConcurrentQueue<byte[]>(), StreamQueueCapacity);
        private readonly object _sendLock = new();
        private readonly CancellationTokenSource _cts;
        private readonly TaskCompletionSource<bool> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sendAllowance = StreamWindowBytes;
        private TcpClient? _tcp;
        private NetworkStream? _stream;
        private int _disposed;

        public StreamSession(BluetoothLink link, uint id)
        {
            _link = link;
            _id = id;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(link._cts.Token);
        }

        public void Start()
        {
            _ = Task.Run(WriteLoopAsync);
            _ = Task.Run(ReadLoopAsync);
        }

        /// <summary>Connects to the local SOCKS5 server, then drains queued phone data into it.</summary>
        private async Task WriteLoopAsync()
        {
            var tcp = new TcpClient();
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                {
                    timeout.CancelAfter(4000);
                    await tcp.ConnectAsync(IPAddress.Loopback, Socks5Server.ProtocolPort, timeout.Token).ConfigureAwait(false);
                }
                tcp.NoDelay = true;
                var stream = tcp.GetStream();
                if (_cts.IsCancellationRequested)
                {
                    tcp.Dispose();
                    _connected.TrySetResult(false);
                    return;
                }
                _tcp = tcp;
                _stream = stream;
                _connected.TrySetResult(true);
                foreach (var data in _toTcp.GetConsumingEnumerable(_cts.Token))
                {
                    await stream.WriteAsync(data, _cts.Token).ConfigureAwait(false);
                    // The bytes are consumed: let the phone send more on this stream.
                    _link.EnqueueWindow(_id, data.Length);
                }
            }
            catch
            {
                try { tcp.Dispose(); } catch { }
                _connected.TrySetResult(false);
                // Connection failed, or the local TCP connection is gone: release the stream and tell the phone.
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _link.RemoveSession(_id, this);
                    _link.EnqueueClose(_id);
                    DisposeCore();
                }
            }
        }

        /// <summary>Relays bytes from the local SOCKS5 server back to the phone.</summary>
        private async Task ReadLoopAsync()
        {
            bool ok;
            try { ok = await _connected.Task.ConfigureAwait(false); } catch { ok = false; }
            if (!ok) return;
            var stream = _stream;
            if (stream == null) return;
            var buf = new byte[TcpChunk];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    int allowed = WaitForAllowance();
                    if (allowed <= 0) break;
                    int want = Math.Min(buf.Length, allowed);
                    int n = await stream.ReadAsync(buf.AsMemory(0, want), _cts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    ConsumeAllowance(n);
                    var data = new byte[n];
                    Buffer.BlockCopy(buf, 0, data, 0, n);
                    if (!_link.EnqueueData(_id, data)) break;
                }
            }
            catch { }
            // Local TCP connection finished (or the link is gone): tell the phone to close its socket.
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _link.RemoveSession(_id, this);
                _link.EnqueueClose(_id);
                DisposeCore();
            }
        }

        /// <summary>Queues phone data for the local TCP connection without ever blocking the link reader.</summary>
        public bool EnqueueFromLink(byte[] data)
        {
            if (Volatile.Read(ref _disposed) != 0) return true;
            try
            {
                return _toTcp.TryAdd(data);
            }
            catch (InvalidOperationException)
            {
                // Stream finished (CompleteAdding/Dispose raced with this frame): nothing to do.
                return true;
            }
        }

        /// <summary>Adds the credit the phone returned for bytes received from it.</summary>
        public void AddAllowance(int credit)
        {
            if (credit <= 0) return;
            lock (_sendLock)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                long next = (long)_sendAllowance + credit;
                _sendAllowance = next > StreamWindowBytes ? StreamWindowBytes : (int)next;
                Monitor.PulseAll(_sendLock);
            }
        }

        /// <summary>Waits until the phone has granted window for at least one byte; 0 means the stream is closed.</summary>
        private int WaitForAllowance()
        {
            lock (_sendLock)
            {
                while (_sendAllowance <= 0 && Volatile.Read(ref _disposed) == 0 && !_cts.IsCancellationRequested)
                {
                    Monitor.Wait(_sendLock, 100);
                }
                if (Volatile.Read(ref _disposed) != 0 || _cts.IsCancellationRequested) return 0;
                return _sendAllowance;
            }
        }

        private void ConsumeAllowance(int n)
        {
            lock (_sendLock)
            {
                _sendAllowance -= n;
            }
        }

        public void ShutdownFromLink()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                DisposeCore();
            }
        }

        public void CloseFromPeer()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _link.RemoveSession(_id, this);
                DisposeCore();
            }
        }

        private void DisposeCore()
        {
            try { _cts.Cancel(); } catch { }
            lock (_sendLock) { Monitor.PulseAll(_sendLock); }
            try { _toTcp.CompleteAdding(); } catch { }
            try { _tcp?.Dispose(); } catch { }
            try { _stream?.Dispose(); } catch { }
        }
    }

    // --------------------------------------------------------------- keepalive

    private async Task PingLoopAsync()
    {
        try
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(PingIntervalMs), ct).ConfigureAwait(false);
                Enqueue(new Frame(FramePing, 0, null));
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task WatchdogLoopAsync()
    {
        try
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                long last = Interlocked.Read(ref _lastRxTicks);
                if (Environment.TickCount64 - last > RxTimeoutMs)
                {
                    Close("таймаут связи");
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
