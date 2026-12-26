using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Threading.Channels;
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
/// <para>
/// Scheduling: RFCOMM is a slow half-duplex pipe (~0.1-0.3 MB/s), so a deep FIFO makes
/// game packets and keepalive frames wait behind bulk data (seconds of latency, false
/// watchdog timeouts). Instead, the writer sends tiny batches and picks frames by class:
/// control frames first (PING/PONG/WINDOW/OPEN), then small interactive DATA frames from
/// every stream in turn, and only then bulk DATA in round-robin order, at most one chunk
/// per stream per turn. Latency for interactive traffic is therefore bounded by one small
/// write, not by the backlog of a download.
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

    private const int FrameHeaderSize = 9;
    private const int MaxPayload = 64 * 1024;
    /// <summary>Payload per DATA frame. Smaller chunks bound how long interactive frames wait for the link.</summary>
    private const int DataChunk = 2 * 1024;
    /// <summary>DATA frames up to this size are treated as interactive and scheduled ahead of bulk data.</summary>
    private const int SmallFrameBytes = 1024;
    /// <summary>Initial per-stream, per-direction send allowance; kept in sync with BluetoothMux.java.</summary>
    private const int StreamWindowBytes = 64 * 1024;
    /// <summary>Aggregate credit before a WINDOW frame is sent; kept in sync with BluetoothMux.java.</summary>
    private const int WindowUpdateThreshold = 8 * 1024;
    private const int StreamQueueCapacity = 128;
    /// <summary>
    /// Upper bound of one RFCOMM write (unless a single frame is larger). Kept as small as one
    /// DATA chunk, so an interactive packet waits at most one chunk transmission on the link.
    /// </summary>
    private const int TxBatchBytes = 2 * 1024;
    private const int ControlQueueSoftLimit = 256;
    private const int ControlQueueHardLimit = 8192;
    private const long PingIntervalMs = 1000;
    private const long RxTimeoutMs = 15000;

    private readonly IDisposable? _owner;
    private readonly Stream _rx;
    private readonly Stream _tx;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<uint, StreamSession> _sessions = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastRxTicks;
    private int _closeOnce;

    // Scheduler state, guarded by _schedLock.
    private readonly object _schedLock = new();
    private readonly Queue<Frame> _control = new();
    private readonly Queue<StreamSession> _ready = new();
    private bool _completed;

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
        lock (_schedLock)
        {
            _completed = true;
            _control.Clear();
            _ready.Clear();
            Monitor.PulseAll(_schedLock);
        }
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

    /// <summary>Adds a control frame (never blocks the link reader).</summary>
    private void EnqueueControl(Frame frame, bool droppable)
    {
        lock (_schedLock)
        {
            if (_completed) return;
            if (droppable && _control.Count >= ControlQueueSoftLimit) return;
            if (_control.Count >= ControlQueueHardLimit) return;
            _control.Enqueue(frame);
            Monitor.PulseAll(_schedLock);
        }
    }

    /// <summary>Adds a flow-control frame from a stream thread, waiting only if the control queue is huge.</summary>
    private void EnqueueControlReliable(Frame frame)
    {
        lock (_schedLock)
        {
            while (_control.Count >= ControlQueueHardLimit && !_completed && !_cts.IsCancellationRequested)
            {
                Monitor.Wait(_schedLock, 50);
            }
            if (_completed || _cts.IsCancellationRequested) return;
            _control.Enqueue(frame);
            Monitor.PulseAll(_schedLock);
        }
    }

    private void EnqueueCloseControl(uint id) => EnqueueControl(new Frame(FrameClose, id, null), droppable: false);

    /// <summary>Queues CLOSE on the stream's own queue, after the DATA already queued for it.</summary>
    private void QueueClose(StreamSession session, bool discardQueue) => session.QueueClose(discardQueue);

    /// <summary>Returns stream credit to the phone after the bytes were written to the local TCP connection.</summary>
    private void EnqueueWindow(uint id, int credit)
    {
        if (credit <= 0) return;
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)credit);
        EnqueueControlReliable(new Frame(FrameWindow, id, payload));
    }

    /// <summary>
    /// Builds the next outgoing batch. Priority: control frames, then small interactive DATA
    /// from all streams (one frame each, round-robin), then bulk DATA (one frame per stream
    /// per turn). Never waits to fill a batch, so a lone game packet is sent immediately.
    /// </summary>
    private bool TakeBatch(List<Frame> batch, CancellationToken ct)
    {
        batch.Clear();
        lock (_schedLock)
        {
            while (true)
            {
                while (_control.Count == 0 && _ready.Count == 0)
                {
                    if (_completed || ct.IsCancellationRequested) return false;
                    Monitor.Wait(_schedLock, 100);
                }
                if (_completed || ct.IsCancellationRequested) return false;

                int total = 0;
                int count = 0;

                // 1. Control frames: keepalive, window updates, OPEN/CLOSE control.
                while (_control.Count > 0)
                {
                    var next = _control.Peek();
                    int need = FrameHeaderSize + (next.Data?.Length ?? 0);
                    if (count > 0 && total + need > TxBatchBytes) break;
                    _control.Dequeue();
                    batch.Add(next);
                    total += need;
                    count++;
                    if (total >= TxBatchBytes) { Monitor.PulseAll(_schedLock); return true; }
                }

                // 2. Small interactive DATA: bypass the bulk backlog. Each stream is visited
                // at most once here; streams with a bulk head are rotated to the tail.
                int scan = _ready.Count;
                for (int i = 0; i < scan && _ready.Count > 0 && total < TxBatchBytes; i++)
                {
                    var session = _ready.Dequeue();
                    session.InReady = false;
                    if (session.SendQueue.Count == 0) continue;
                    var head = session.SendQueue.Peek();
                    bool small = IsInteractive(head);
                    if (!small)
                    {
                        session.InReady = true;
                        _ready.Enqueue(session);
                        continue;
                    }
                    int need = FrameHeaderSize + (head.Data?.Length ?? 0);
                    if (count > 0 && total + need > TxBatchBytes)
                    {
                        session.InReady = true;
                        _ready.Enqueue(session);
                        break;
                    }
                    session.SendQueue.Dequeue();
                    session.NotifySpaceLocked();
                    batch.Add(head);
                    total += need;
                    count++;
                    if (session.SendQueue.Count > 0)
                    {
                        session.InReady = true;
                        _ready.Enqueue(session);
                    }
                }

                // 3. Bulk DATA: round-robin, one frame per stream per turn.
                while (total < TxBatchBytes && _ready.Count > 0)
                {
                    var session = _ready.Dequeue();
                    session.InReady = false;
                    if (session.SendQueue.Count == 0) continue;
                    var head = session.SendQueue.Peek();
                    int need = FrameHeaderSize + (head.Data?.Length ?? 0);
                    if (count > 0 && total + need > TxBatchBytes)
                    {
                        session.InReady = true;
                        _ready.Enqueue(session);
                        break;
                    }
                    session.SendQueue.Dequeue();
                    session.NotifySpaceLocked();
                    batch.Add(head);
                    total += need;
                    count++;
                    if (session.SendQueue.Count > 0)
                    {
                        session.InReady = true;
                        _ready.Enqueue(session);
                    }
                }

                // Space was freed in per-stream queues: wake senders waiting for room.
                Monitor.PulseAll(_schedLock);
                if (count > 0) return true;
                // The ready list only had streams whose queues were just cleared; wait again.
            }
        }
    }

    private static bool IsInteractive(Frame frame)
        => frame.Type != FrameData || (frame.Data?.Length ?? 0) <= SmallFrameBytes;

    private async Task WriterLoopAsync()
    {
        var buffer = new byte[Math.Max(TxBatchBytes, FrameHeaderSize + MaxPayload)];
        var frames = new List<Frame>(128);
        try
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                if (!TakeBatch(frames, ct)) break;
                int pos = 0;
                foreach (var frame in frames) WriteFrame(buffer, ref pos, frame);
                await _tx.WriteAsync(buffer.AsMemory(0, pos), ct).ConfigureAwait(false);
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
        pos += FrameHeaderSize;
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
        var header = new byte[FrameHeaderSize];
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
                            if (_sessions.TryRemove(id, out var broken))
                            {
                                broken.Abort(announce: true);
                            }
                            else
                            {
                                EnqueueCloseControl(id);
                            }
                        }
                    }
                    else
                    {
                        // Unknown stream (closed a moment ago): tell the phone to drop it too.
                        EnqueueCloseControl(id);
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
                    // The phone sends CLOSE after its last DATA: let the local TCP connection
                    // receive the remaining bytes, then close.
                    closed.PeerClosed();
                }
                break;
            case FramePing:
                EnqueueControl(new Frame(FramePong, id, data), droppable: true);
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

    /// <summary>Relays one phone-side TCP stream to the local SOCKS5 server (and back).</summary>
    private sealed class StreamSession
    {
        private readonly BluetoothLink _link;
        private readonly uint _id;
        // Phone -> local TCP. Bounded so a peer that ignores the flow-control window is caught.
        private readonly Channel<byte[]> _toTcp = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(StreamQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        private readonly object _sendLock = new();
        private TaskCompletionSource? _allowanceWait;
        private readonly CancellationTokenSource _readCts;
        private readonly TaskCompletionSource<bool> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Guarded by _link._schedLock:
        internal readonly Queue<Frame> SendQueue = new();
        internal bool InReady;
        internal TaskCompletionSource? SpaceWait;
        private volatile bool _sendClosed;
        private volatile bool _peerClosed;
        private int _sendAllowance = StreamWindowBytes;
        private TcpClient? _tcp;
        private NetworkStream? _stream;
        private int _disposeOnce;

        public StreamSession(BluetoothLink link, uint id)
        {
            _link = link;
            _id = id;
            _readCts = CancellationTokenSource.CreateLinkedTokenSource(link._cts.Token);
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
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_link._cts.Token))
                {
                    timeout.CancelAfter(4000);
                    await tcp.ConnectAsync(IPAddress.Loopback, Socks5Server.ProtocolPort, timeout.Token).ConfigureAwait(false);
                }
                tcp.NoDelay = true;
                var stream = tcp.GetStream();
                if (_link._cts.IsCancellationRequested)
                {
                    tcp.Dispose();
                    _connected.TrySetResult(false);
                    return;
                }
                _tcp = tcp;
                _stream = stream;
                _connected.TrySetResult(true);
                int pendingCredit = 0;
                var reader = _toTcp.Reader;
                // Fully asynchronous drain: never blocks a thread-pool thread (that used to starve
                // the pool when many streams were active and delayed new connections by seconds).
                while (await reader.WaitToReadAsync(_link._cts.Token).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var data))
                    {
                        await stream.WriteAsync(data, _link._cts.Token).ConfigureAwait(false);
                        if (_sendClosed) continue; // peer closed the stream: just drain the tail
                        pendingCredit += data.Length;
                        // The bytes are consumed: let the phone send more on this stream.
                        // Small packets (games, DNS) flush their credit at once; bulk transfers
                        // aggregate credit to avoid a WINDOW frame per chunk.
                        if (pendingCredit >= WindowUpdateThreshold || !reader.TryPeek(out _))
                        {
                            _link.EnqueueWindow(_id, pendingCredit);
                            pendingCredit = 0;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_peerClosed && !_sendClosed && !_link._cts.IsCancellationRequested)
                {
                    AppLog.Warn($"Поток {_id}: ошибка ретрансляции: {ex.Message}");
                }
                try { tcp.Dispose(); } catch { }
                _connected.TrySetResult(false);
                // Connection failed, or the local TCP connection is gone: release the stream and tell the phone.
                if (!_peerClosed && !_link._cts.IsCancellationRequested)
                {
                    _link.RemoveSession(_id, this);
                    _link.QueueClose(this, discardQueue: true);
                }
                DisposeCore();
                return;
            }
            // Normal end: either the peer closed (we drained its tail) or the link stopped.
            if (!_peerClosed)
            {
                _link.RemoveSession(_id, this);
            }
            DisposeCore();
        }

        /// <summary>Relays bytes from the local SOCKS5 server back to the phone.</summary>
        private async Task ReadLoopAsync()
        {
            bool ok;
            try { ok = await _connected.Task.ConfigureAwait(false); } catch { ok = false; }
            if (!ok) return;
            var stream = _stream;
            if (stream == null) return;
            var buf = new byte[DataChunk];
            try
            {
                while (!_readCts.IsCancellationRequested && !_link._cts.IsCancellationRequested)
                {
                    int allowed = await WaitForAllowanceAsync().ConfigureAwait(false);
                    if (allowed <= 0) break;
                    int want = Math.Min(buf.Length, allowed);
                    int n = await stream.ReadAsync(buf.AsMemory(0, want), _readCts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    ConsumeAllowance(n);
                    var data = new byte[n];
                    Buffer.BlockCopy(buf, 0, data, 0, n);
                    if (!await EnqueueSendAsync(data).ConfigureAwait(false)) break;
                }
            }
            catch { }
            if (_link._cts.IsCancellationRequested || _peerClosed) return;
            // Local TCP connection finished: send CLOSE after the DATA already queued for the phone.
            _link.RemoveSession(_id, this);
            _link.QueueClose(this, discardQueue: false);
            DisposeCore();
        }

        /// <summary>Queues phone data for the local TCP connection without ever blocking the link reader.</summary>
        public bool EnqueueFromLink(byte[] data)
        {
            if (_peerClosed) return true;
            if (_toTcp.Writer.TryWrite(data)) return true;
            // The channel is either full (flow-control violation) or already completed because
            // the stream is finishing; the latter is not an error.
            return _peerClosed || Volatile.Read(ref _disposeOnce) != 0;
        }

        /// <summary>Appends DATA to this stream's outgoing queue (called by the TCP reader).</summary>
        private async ValueTask<bool> EnqueueSendAsync(byte[] data)
        {
            while (true)
            {
                Task wait;
                lock (_link._schedLock)
                {
                    if (_sendClosed || _peerClosed || _link._cts.IsCancellationRequested) return false;
                    if (SendQueue.Count < StreamQueueCapacity)
                    {
                        SendQueue.Enqueue(new Frame(FrameData, _id, data));
                        MarkReadyLocked();
                        return true;
                    }
                    SpaceWait ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = SpaceWait.Task;
                }
                try
                {
                    await wait.WaitAsync(_readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
        }

        /// <summary>Wakes a sender that waits for room in this stream's queue (call under _link._schedLock).</summary>
        internal void NotifySpaceLocked()
        {
            var wait = SpaceWait;
            SpaceWait = null;
            wait?.TrySetResult();
        }

        private void MarkReadyLocked()
        {
            if (!InReady)
            {
                InReady = true;
                _link._ready.Enqueue(this);
            }
            Monitor.PulseAll(_link._schedLock);
        }

        /// <summary>
        /// Queues CLOSE behind all already queued DATA so the phone receives the tail before
        /// the stream is closed. After this call no new DATA is accepted for the stream.
        /// </summary>
        public void QueueClose(bool discardQueue)
        {
            lock (_link._schedLock)
            {
                if (_sendClosed) return;
                _sendClosed = true;
                if (discardQueue) SendQueue.Clear();
                NotifySpaceLocked();
                if (_link._cts.IsCancellationRequested)
                {
                    SendQueue.Clear();
                    return;
                }
                SendQueue.Enqueue(new Frame(FrameClose, _id, null));
                MarkReadyLocked();
            }
        }

        /// <summary>Handles CLOSE from the phone: stop sending, flush the remaining local TCP bytes, then close.</summary>
        public void PeerClosed()
        {
            _peerClosed = true;
            lock (_link._schedLock)
            {
                _sendClosed = true;
                SendQueue.Clear();
                NotifySpaceLocked();
            }
            try { _readCts.Cancel(); } catch { }
            _toTcp.Writer.TryComplete();
        }

        /// <summary>Aborts the stream and optionally tells the phone to close it too.</summary>
        public void Abort(bool announce)
        {
            _peerClosed = true;
            if (announce) QueueClose(discardQueue: true);
            try { _readCts.Cancel(); } catch { }
            _toTcp.Writer.TryComplete();
            DisposeCore();
        }

        /// <summary>Adds the credit the phone returned for bytes received from it.</summary>
        public void AddAllowance(int credit)
        {
            if (credit <= 0) return;
            TaskCompletionSource? wake;
            lock (_sendLock)
            {
                if (Volatile.Read(ref _disposeOnce) != 0) return;
                long next = (long)_sendAllowance + credit;
                _sendAllowance = next > StreamWindowBytes ? StreamWindowBytes : (int)next;
                wake = _allowanceWait;
                _allowanceWait = null;
            }
            wake?.TrySetResult();
        }

        /// <summary>Waits asynchronously until the phone has granted window for at least one byte; 0 means the stream is closed.</summary>
        private async ValueTask<int> WaitForAllowanceAsync()
        {
            while (true)
            {
                Task wait;
                lock (_sendLock)
                {
                    if (Volatile.Read(ref _disposeOnce) != 0 || _readCts.IsCancellationRequested) return 0;
                    if (_sendAllowance > 0) return _sendAllowance;
                    _allowanceWait ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _allowanceWait.Task;
                }
                try
                {
                    await wait.WaitAsync(_readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }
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
            _peerClosed = true;
            lock (_link._schedLock)
            {
                _sendClosed = true;
                SendQueue.Clear();
                NotifySpaceLocked();
            }
            try { _readCts.Cancel(); } catch { }
            _toTcp.Writer.TryComplete();
            DisposeCore();
        }

        private void DisposeCore()
        {
            if (Interlocked.Exchange(ref _disposeOnce, 1) != 0) return;
            try { _readCts.Cancel(); } catch { }
            TaskCompletionSource? wake;
            lock (_sendLock)
            {
                wake = _allowanceWait;
                _allowanceWait = null;
            }
            wake?.TrySetResult();
            _toTcp.Writer.TryComplete();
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
                // A 1 s keepalive keeps the Bluetooth link out of low-power sniff mode and
                // doubles as an early dead-link detector.
                EnqueueControl(new Frame(FramePing, 0, null), droppable: true);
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
