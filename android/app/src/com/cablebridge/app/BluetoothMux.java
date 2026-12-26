package com.cablebridge.app;

import android.bluetooth.BluetoothSocket;
import android.os.Process;
import android.os.SystemClock;
import android.util.Log;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.Socket;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.BlockingQueue;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Multiplexes many logical TCP streams over a single Bluetooth RFCOMM socket.
 * <p>
 * The phone is the initiator: every TCP connection accepted on the local SOCKS5
 * listener becomes a logical stream (OPEN + DATA frames) that the PC relays to
 * its own Socks5Server on 127.0.0.1:38271.
 * <p>
 * Wire format (same as BluetoothLink.cs on the PC):
 * [type:u8][streamId:u32 BE][length:u32 BE][payload:length bytes].
 * <p>
 * Flow control: every stream starts with a STREAM_WINDOW byte send allowance in each
 * direction. A peer returns credit with a WINDOW_UPDATE frame (payload: u32 BE bytes)
 * after it has written the received bytes to its local socket. The link reader therefore
 * never blocks on a slow stream, so one stalled connection cannot trip the keepalive
 * watchdog or hold up other streams.
 * <p>
 * Scheduling: RFCOMM is a slow half-duplex pipe, so a deep FIFO would make game packets
 * and keepalive frames wait behind bulk data (freezes, false watchdog timeouts). The
 * writer sends tiny batches and picks frames by class: control frames first (PING/PONG/
 * WINDOW/OPEN), then small interactive DATA frames from every stream in turn, and only
 * then bulk DATA in round-robin order, at most one chunk per stream per turn.
 */
final class BluetoothMux {
    static final byte FRAME_OPEN = 1;
    static final byte FRAME_DATA = 2;
    static final byte FRAME_CLOSE = 3;
    static final byte FRAME_PING = 4;
    static final byte FRAME_PONG = 5;
    static final byte FRAME_WINDOW = 6;

    private static final String TAG = "CableBridge";
    private static final int FRAME_HEADER = 9;
    private static final int MAX_PAYLOAD = 64 * 1024;
    /** Payload per DATA frame. Smaller chunks bound how long interactive frames wait. */
    private static final int CHUNK = 2 * 1024;
    /** DATA frames up to this size are interactive and bypass the bulk backlog. */
    private static final int SMALL_FRAME_BYTES = 1024;
    /** Initial per-stream, per-direction send allowance; kept in sync with BluetoothLink.cs. */
    private static final int STREAM_WINDOW = 64 * 1024;
    /** Aggregate credit before a WINDOW frame is sent; kept in sync with BluetoothLink.cs. */
    private static final int WINDOW_UPDATE_THRESHOLD = 8 * 1024;
    // Bounds the per-stream queues; with the 64 KB window and 2 KB chunks only ~32 data
    // frames can be in flight, so a full queue means the peer ignored the window.
    private static final int STREAM_QUEUE = 128;
    /**
     * Upper bound of one RFCOMM write (unless a single frame is larger). Kept as small as
     * one DATA chunk, so an interactive packet waits at most one chunk transmission.
     */
    private static final int TX_BATCH = 2 * 1024;
    private static final int CONTROL_SOFT_LIMIT = 256;
    private static final int CONTROL_HARD_LIMIT = 8192;
    private static final long PING_INTERVAL_MS = 1000;
    private static final long RX_TIMEOUT_MS = 15000;

    /** Distinct reference queued into Stream.toLocal after all DATA to signal a peer CLOSE. */
    private static final byte[] EOF_MARKER = new byte[0];

    private final BluetoothSocket socket;
    private final InputStream in;
    private final OutputStream out;
    private final AtomicInteger nextId = new AtomicInteger(1);
    private final ConcurrentHashMap<Integer, Stream> streams = new ConcurrentHashMap<Integer, Stream>();
    private final CountDownLatch closedLatch = new CountDownLatch(1);
    private final Thread reader;
    private final Thread writer;
    private final Thread pinger;
    private final Thread watchdog;

    // Scheduler state, guarded by schedLock.
    private final Object schedLock = new Object();
    private final ArrayDeque<Frame> control = new ArrayDeque<Frame>();
    private final ArrayDeque<Stream> ready = new ArrayDeque<Stream>();

    private volatile boolean closed;
    private volatile long lastRx;
    private volatile String closeReason = "";

    BluetoothMux(BluetoothSocket socket) throws IOException {
        this.socket = socket;
        this.in = socket.getInputStream();
        this.out = socket.getOutputStream();
        this.lastRx = SystemClock.elapsedRealtime();

        reader = new Thread(new Runnable() {
            @Override
            public void run() {
                boostThread();
                readerLoop();
            }
        }, "cb-bt-rx");
        writer = new Thread(new Runnable() {
            @Override
            public void run() {
                boostThread();
                writerLoop();
            }
        }, "cb-bt-tx");
        pinger = new Thread(new Runnable() {
            @Override
            public void run() {
                pingLoop();
            }
        }, "cb-bt-ping");
        watchdog = new Thread(new Runnable() {
            @Override
            public void run() {
                watchdogLoop();
            }
        }, "cb-bt-watchdog");
        reader.setDaemon(true);
        writer.setDaemon(true);
        pinger.setDaemon(true);
        watchdog.setDaemon(true);
        reader.start();
        writer.start();
        pinger.start();
        watchdog.start();
    }

    /**
     * Raises the priority of the link threads so a busy phone (game, background app,
     * GC) does not add scheduling jitter to game packets. THREAD_PRIORITY_URGENT_DISPLAY
     * is -8: well above normal apps, below audio.
     */
    private static void boostThread() {
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_DISPLAY);
        } catch (Throwable ignored) {
        }
    }

    boolean isClosed() {
        return closed;
    }

    String getCloseReason() {
        return closeReason;
    }

    /** Blocks until the link is closed (for any reason). */
    void awaitClosed() {
        try {
            closedLatch.await();
        } catch (InterruptedException ignored) {
        }
    }

    /** Closes the link and every logical stream on it. */
    void close(String reason) {
        synchronized (this) {
            if (closed) {
                return;
            }
            closed = true;
            closeReason = reason == null ? "" : reason;
        }
        synchronized (schedLock) {
            control.clear();
            ready.clear();
            schedLock.notifyAll();
        }
        try {
            socket.close();
        } catch (Throwable ignored) {
        }
        for (Stream s : new ArrayList<Stream>(streams.values())) {
            s.abortNow();
        }
        streams.clear();
        reader.interrupt();
        writer.interrupt();
        pinger.interrupt();
        watchdog.interrupt();
        closedLatch.countDown();
    }

    /**
     * Registers a freshly accepted local TCP connection (from the VPN core) as a new
     * logical stream and starts relaying its bytes to the PC.
     */
    void openLocal(Socket local) {
        int id = nextId.getAndIncrement();
        if (id == 0) {
            id = nextId.getAndIncrement();
        }
        if (closed) {
            closeQuietly(local);
            return;
        }
        Stream stream;
        try {
            stream = new Stream(id, local);
        } catch (IOException e) {
            closeQuietly(local);
            enqueueControl(FRAME_CLOSE, id, null);
            return;
        }
        Stream previous = streams.put(id, stream);
        if (previous != null) {
            previous.abortNow();
        }
        if (closed) {
            streams.remove(id, stream);
            stream.abortNow();
            return;
        }
        enqueueControl(FRAME_OPEN, id, null);
        stream.start();
    }

    // ------------------------------------------------------------------ frames

    private static final class Frame {
        final byte type;
        final int id;
        final byte[] data;

        Frame(byte type, int id, byte[] data) {
            this.type = type;
            this.id = id;
            this.data = data;
        }
    }

    /**
     * Adds a control frame without ever blocking the caller (link reader or accept
     * thread). PING/PONG are droppable under extreme backlog; OPEN/CLOSE are not, but
     * are capped so a stalled link cannot grow the queue without bound.
     */
    private boolean sendControl(Frame frame, boolean droppable) {
        synchronized (schedLock) {
            if (closed) {
                return false;
            }
            if (droppable && control.size() >= CONTROL_SOFT_LIMIT) {
                return false;
            }
            if (control.size() >= CONTROL_HARD_LIMIT) {
                return false;
            }
            control.addLast(frame);
            schedLock.notifyAll();
            return true;
        }
    }

    /** Control frame from a stream thread that must not be lost (WINDOW credit). */
    private boolean sendControlReliable(Frame frame) {
        synchronized (schedLock) {
            while (!closed && control.size() >= CONTROL_HARD_LIMIT) {
                try {
                    schedLock.wait(50);
                } catch (InterruptedException e) {
                    return false;
                }
            }
            if (closed) {
                return false;
            }
            control.addLast(frame);
            schedLock.notifyAll();
            return true;
        }
    }

    private void enqueueControl(byte type, int id, byte[] data) {
        boolean droppable = (type == FRAME_PING || type == FRAME_PONG);
        sendControl(new Frame(type, id, data), droppable);
    }

    /** Returns stream credit to the PC after the bytes were written to the local socket. */
    private boolean sendWindowUpdate(int id, int credit) {
        if (credit <= 0) {
            return true;
        }
        byte[] payload = new byte[4];
        putInt(payload, 0, credit);
        return sendControlReliable(new Frame(FRAME_WINDOW, id, payload));
    }

    /**
     * Builds the next outgoing batch into {@code batch} and returns its length.
     * Priority: control frames, then small interactive DATA from all streams (one frame
     * each, round-robin), then bulk DATA (one frame per stream per turn). Never waits to
     * fill a batch, so a lone game packet is written immediately.
     */
    private int takeBatch(byte[] batch) throws InterruptedException {
        int total = 0;
        int count = 0;
        synchronized (schedLock) {
            while (!closed && control.isEmpty() && ready.isEmpty()) {
                schedLock.wait(100);
            }
            if (closed) {
                return 0;
            }

            // 1. Control frames: keepalive, window updates, OPEN/CLOSE control.
            while (!control.isEmpty()) {
                Frame f = control.peekFirst();
                int need = FRAME_HEADER + (f.data == null ? 0 : f.data.length);
                if (count > 0 && total + need > TX_BATCH) {
                    break;
                }
                control.pollFirst();
                total = writeFrame(batch, total, f);
                count++;
                if (total >= TX_BATCH) {
                    return total;
                }
            }

            // 2. Small interactive DATA: bypass the bulk backlog. Each stream is visited
            // at most once here; streams with a bulk head are rotated to the tail.
            int scan = ready.size();
            for (int i = 0; i < scan && !ready.isEmpty() && total < TX_BATCH; i++) {
                Stream s = ready.pollFirst();
                s.inReady = false;
                Frame head = s.sendQueue.peekFirst();
                if (head == null) {
                    continue;
                }
                int need = FRAME_HEADER + (head.data == null ? 0 : head.data.length);
                boolean small = head.type != FRAME_DATA
                        || head.data == null || head.data.length <= SMALL_FRAME_BYTES;
                if (!small) {
                    s.inReady = true;
                    ready.addLast(s);
                    continue;
                }
                if (count > 0 && total + need > TX_BATCH) {
                    s.inReady = true;
                    ready.addLast(s);
                    break;
                }
                s.sendQueue.pollFirst();
                total = writeFrame(batch, total, head);
                count++;
                if (!s.sendQueue.isEmpty()) {
                    s.inReady = true;
                    ready.addLast(s);
                }
            }

            // 3. Bulk DATA: round-robin, one frame per stream per turn.
            while (total < TX_BATCH && !ready.isEmpty()) {
                Stream s = ready.pollFirst();
                s.inReady = false;
                Frame head = s.sendQueue.peekFirst();
                if (head == null) {
                    continue;
                }
                int need = FRAME_HEADER + (head.data == null ? 0 : head.data.length);
                if (count > 0 && total + need > TX_BATCH) {
                    s.inReady = true;
                    ready.addLast(s);
                    break;
                }
                s.sendQueue.pollFirst();
                total = writeFrame(batch, total, head);
                count++;
                if (!s.sendQueue.isEmpty()) {
                    s.inReady = true;
                    ready.addLast(s);
                }
            }

            // Space was freed in per-stream queues: wake senders waiting for room.
            schedLock.notifyAll();
            return total;
        }
    }

    private void writerLoop() {
        byte[] batch = new byte[Math.max(TX_BATCH, FRAME_HEADER + MAX_PAYLOAD)];
        try {
            while (!closed) {
                int pos = takeBatch(batch);
                if (closed) {
                    break;
                }
                if (pos == 0) {
                    continue;
                }
                out.write(batch, 0, pos);
                out.flush();
            }
        } catch (InterruptedException ignored) {
        } catch (IOException e) {
            if (!closed) {
                close("ошибка записи: " + e.getMessage());
            }
        } catch (Throwable t) {
            if (!closed) {
                close("ошибка записи: " + t.getClass().getSimpleName());
            }
        }
    }

    private static int writeFrame(byte[] batch, int pos, Frame f) {
        int len = f.data == null ? 0 : f.data.length;
        batch[pos] = f.type;
        putInt(batch, pos + 1, f.id);
        putInt(batch, pos + 5, len);
        if (len > 0) {
            System.arraycopy(f.data, 0, batch, pos + FRAME_HEADER, len);
        }
        return pos + FRAME_HEADER + len;
    }

    private static void putInt(byte[] b, int off, int v) {
        b[off] = (byte) (v >>> 24);
        b[off + 1] = (byte) (v >>> 16);
        b[off + 2] = (byte) (v >>> 8);
        b[off + 3] = (byte) v;
    }

    private static int getInt(byte[] b, int off) {
        return ((b[off] & 0xFF) << 24) | ((b[off + 1] & 0xFF) << 16)
                | ((b[off + 2] & 0xFF) << 8) | (b[off + 3] & 0xFF);
    }

    private void readerLoop() {
        DataInputStream dis = new DataInputStream(new BufferedInputStream(in, 16 * 1024));
        try {
            while (!closed) {
                int type = dis.read();
                if (type < 0) {
                    break;
                }
                int id = dis.readInt();
                int len = dis.readInt();
                if (len < 0 || len > MAX_PAYLOAD) {
                    close("некорректный кадр");
                    return;
                }
                byte[] data = null;
                if (len > 0) {
                    data = new byte[len];
                    dis.readFully(data);
                }
                lastRx = SystemClock.elapsedRealtime();
                handleFrame((byte) type, id, data);
            }
            if (!closed) {
                close("ПК закрыл соединение");
            }
        } catch (IOException e) {
            if (!closed) {
                close("ошибка чтения: " + e.getMessage());
            }
        } catch (Throwable t) {
            if (!closed) {
                close("ошибка чтения: " + t.getClass().getSimpleName());
            }
        }
    }

    private void handleFrame(byte type, int id, byte[] data) {
        switch (type) {
            case FRAME_DATA: {
                Stream s = streams.get(id);
                if (s != null && data != null) {
                    // Never blocks the reader thread: the PC cannot exceed the window we granted.
                    s.enqueue(data);
                } else {
                    enqueueControl(FRAME_CLOSE, id, null);
                }
                break;
            }
            case FRAME_WINDOW: {
                Stream s = streams.get(id);
                if (s != null && data != null && data.length >= 4) {
                    s.addAllowance(getInt(data, 0));
                }
                break;
            }
            case FRAME_CLOSE: {
                Stream s = streams.remove(id);
                if (s != null) {
                    // The PC sends CLOSE after its last DATA: drain what is queued, then close.
                    s.peerClosed();
                }
                break;
            }
            case FRAME_PING:
                enqueueControl(FRAME_PONG, id, data);
                break;
            case FRAME_PONG:
            case FRAME_OPEN:
            default:
                break;
        }
    }

    private void pingLoop() {
        try {
            while (!closed) {
                Thread.sleep(PING_INTERVAL_MS);
                // A 1 s keepalive keeps the Bluetooth link out of low-power sniff mode and
                // doubles as an early dead-link detector.
                enqueueControl(FRAME_PING, 0, null);
            }
        } catch (InterruptedException ignored) {
        }
    }

    private void watchdogLoop() {
        try {
            while (!closed) {
                Thread.sleep(1000);
                if (SystemClock.elapsedRealtime() - lastRx > RX_TIMEOUT_MS) {
                    close("таймаут связи");
                    return;
                }
            }
        } catch (InterruptedException ignored) {
        }
    }

    private static void closeQuietly(Socket s) {
        try {
            s.close();
        } catch (Throwable ignored) {
        }
    }

    // ----------------------------------------------------------------- streams

    /** One logical stream: a local TCP socket (VPN core side) bridged to the RFCOMM link. */
    private final class Stream {
        final int id;
        final Socket local;
        final OutputStream localOut;
        final InputStream localIn;
        // Incoming frames -> local socket. EOF_MARKER is queued after the last DATA on a peer CLOSE.
        final BlockingQueue<byte[]> toLocal = new ArrayBlockingQueue<byte[]>(STREAM_QUEUE);
        // Outgoing local socket -> link, guarded by schedLock. CLOSE is appended after DATA.
        final ArrayDeque<Frame> sendQueue = new ArrayDeque<Frame>();
        boolean inReady;
        final Object sendLock = new Object();
        int sendAllowance = STREAM_WINDOW;
        /** No more local -> link data is accepted (local EOF/error, peer CLOSE or abort). */
        volatile boolean sendingClosed;
        /** Stream is torn down now: writer thread drops toLocal and closes the local socket. */
        volatile boolean aborted;
        Thread rxThread;
        Thread txThread;

        Stream(int id, Socket local) throws IOException {
            this.id = id;
            this.local = local;
            local.setTcpNoDelay(true);
            this.localOut = local.getOutputStream();
            this.localIn = local.getInputStream();
        }

        void start() {
            rxThread = new Thread(new Runnable() {
                @Override
                public void run() {
                    boostThread();
                    readLocal();
                }
            }, "cb-bt-s" + id + "rx");
            txThread = new Thread(new Runnable() {
                @Override
                public void run() {
                    boostThread();
                    writeLocal();
                }
            }, "cb-bt-s" + id + "tx");
            rxThread.setDaemon(true);
            txThread.setDaemon(true);
            rxThread.start();
            txThread.start();
        }

        /** Adds flow-control credit returned by the PC for this stream's direction. */
        void addAllowance(int credit) {
            if (credit <= 0) {
                return;
            }
            synchronized (sendLock) {
                if (sendingClosed || closed) {
                    return;
                }
                long next = (long) sendAllowance + credit;
                sendAllowance = next > STREAM_WINDOW ? STREAM_WINDOW : (int) next;
                sendLock.notifyAll();
            }
        }

        /** Waits until the PC has granted window for at least one byte; 0 means the stream is closed. */
        private int awaitAllowance() {
            synchronized (sendLock) {
                while (sendAllowance <= 0 && !sendingClosed && !closed) {
                    try {
                        sendLock.wait(200);
                    } catch (InterruptedException e) {
                        return 0;
                    }
                }
                if (sendingClosed || closed) {
                    return 0;
                }
                return sendAllowance;
            }
        }

        private void consumeAllowance(int n) {
            synchronized (sendLock) {
                sendAllowance -= n;
            }
        }

        private void markReadyLocked() {
            if (!inReady) {
                inReady = true;
                ready.addLast(this);
            }
            schedLock.notifyAll();
        }

        /** Appends a DATA frame to this stream's outgoing queue; waits only if the queue is full. */
        boolean send(byte[] data) {
            synchronized (schedLock) {
                while (sendQueue.size() >= STREAM_QUEUE && !sendingClosed && !aborted && !closed) {
                    try {
                        schedLock.wait(200);
                    } catch (InterruptedException e) {
                        return false;
                    }
                }
                if (sendingClosed || aborted || closed) {
                    return false;
                }
                sendQueue.addLast(new Frame(FRAME_DATA, id, data));
                markReadyLocked();
                return true;
            }
        }

        /** Local socket -> link. */
        private void readLocal() {
            byte[] buf = new byte[CHUNK];
            try {
                while (!sendingClosed && !aborted && !closed) {
                    int allowed = awaitAllowance();
                    if (allowed <= 0) {
                        break;
                    }
                    int n = localIn.read(buf, 0, Math.min(buf.length, allowed));
                    if (n < 0) {
                        break;
                    }
                    consumeAllowance(n);
                    byte[] data = new byte[n];
                    System.arraycopy(buf, 0, data, 0, n);
                    if (!send(data)) {
                        break;
                    }
                }
            } catch (IOException ignored) {
            }
            if (!sendingClosed && !closed) {
                // Local side closed its direction: deliver queued DATA first, then CLOSE.
                terminate(true, false);
            }
        }

        /** Link -> local socket. */
        private void writeLocal() {
            int pendingCredit = 0;
            try {
                while (!aborted && !closed) {
                    byte[] data = toLocal.take();
                    if (aborted || closed) {
                        break;
                    }
                    if (data == EOF_MARKER) {
                        break;
                    }
                    localOut.write(data);
                    localOut.flush();
                    if (!sendingClosed) {
                        // The bytes are consumed: let the PC send more on this stream.
                        // Small packets (games, DNS) flush their credit at once; bulk
                        // transfers aggregate credit to avoid a WINDOW frame per chunk.
                        pendingCredit += data.length;
                        if (pendingCredit >= WINDOW_UPDATE_THRESHOLD || toLocal.isEmpty()) {
                            if (!sendWindowUpdate(id, pendingCredit)) {
                                break;
                            }
                            pendingCredit = 0;
                        }
                    }
                }
            } catch (InterruptedException ignored) {
            } catch (IOException e) {
                // Local socket is gone: tell the PC to drop the stream.
                terminate(true, true);
                return;
            }
            // Either the PC closed the stream after its last DATA (EOF_MARKER) or the link is stopping.
            if (!closed) {
                aborted = true;
                toLocal.clear();
                closeLocalSocket();
            }
        }

        /** Called on the link reader thread when CLOSE arrives from the PC. */
        void peerClosed() {
            synchronized (schedLock) {
                if (sendingClosed) {
                    return;
                }
                sendingClosed = true;
                sendQueue.clear();
                schedLock.notifyAll();
            }
            streams.remove(id, this);
            if (!toLocal.offer(EOF_MARKER)) {
                // Extreme backlog: drop the stream rather than stalling the reader.
                aborted = true;
                toLocal.clear();
                closeLocalSocket();
            }
        }

        /**
         * Local EOF or error: queue CLOSE (optionally after the DATA already queued), then
         * tear the local socket down. If the peer already closed the stream, this is a no-op.
         */
        void terminate(boolean announce, boolean discardQueue) {
            synchronized (schedLock) {
                if (sendingClosed) {
                    return;
                }
                sendingClosed = true;
                if (discardQueue) {
                    sendQueue.clear();
                }
                if (announce && !closed) {
                    sendQueue.addLast(new Frame(FRAME_CLOSE, id, null));
                    markReadyLocked();
                }
                schedLock.notifyAll();
            }
            aborted = true;
            streams.remove(id, this);
            toLocal.clear();
            synchronized (sendLock) {
                sendLock.notifyAll();
            }
            closeLocalSocket();
        }

        /** Unconditional teardown (link closing or overflow): no CLOSE is sent. */
        void abortNow() {
            synchronized (schedLock) {
                sendingClosed = true;
                sendQueue.clear();
                schedLock.notifyAll();
            }
            aborted = true;
            streams.remove(id, this);
            toLocal.clear();
            synchronized (sendLock) {
                sendLock.notifyAll();
            }
            closeLocalSocket();
        }

        /** Called on the link reader thread when DATA arrives from the PC. */
        void enqueue(byte[] data) {
            if (sendingClosed || aborted || closed) {
                return;
            }
            if (!toLocal.offer(data)) {
                // The PC ignored the flow-control window. Drop this stream, keep the link.
                terminate(true, true);
            }
        }

        void closeLocalSocket() {
            try {
                local.close();
            } catch (Throwable ignored) {
            }
            if (rxThread != null) {
                rxThread.interrupt();
            }
            if (txThread != null && txThread != Thread.currentThread()) {
                txThread.interrupt();
            }
        }
    }
}
