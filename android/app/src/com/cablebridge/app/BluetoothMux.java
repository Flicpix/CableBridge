package com.cablebridge.app;

import android.bluetooth.BluetoothSocket;
import android.os.SystemClock;
import android.util.Log;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.Socket;
import java.util.ArrayList;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.BlockingQueue;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.LinkedBlockingDeque;
import java.util.concurrent.TimeUnit;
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
 */
final class BluetoothMux {
    static final byte FRAME_OPEN = 1;
    static final byte FRAME_DATA = 2;
    static final byte FRAME_CLOSE = 3;
    static final byte FRAME_PING = 4;
    static final byte FRAME_PONG = 5;
    static final byte FRAME_WINDOW = 6;

    private static final String TAG = "CableBridge";
    private static final int MAX_PAYLOAD = 64 * 1024;
    private static final int CHUNK = 8 * 1024;
    /** Initial per-stream, per-direction send allowance; kept in sync with BluetoothLink.cs. */
    private static final int STREAM_WINDOW = 512 * 1024;
    // A sender can have at most STREAM_WINDOW / CHUNK chunks in flight, so the queue never fills.
    private static final int STREAM_QUEUE = 128;
    private static final int LINK_QUEUE = 1024;
    private static final int TX_BATCH = 128 * 1024;
    private static final long PING_INTERVAL_MS = 5000;
    private static final long RX_TIMEOUT_MS = 15000;

    private final BluetoothSocket socket;
    private final InputStream in;
    private final OutputStream out;
    private final AtomicInteger nextId = new AtomicInteger(1);
    private final ConcurrentHashMap<Integer, Stream> streams = new ConcurrentHashMap<Integer, Stream>();
    private final LinkedBlockingDeque<Frame> outgoing = new LinkedBlockingDeque<Frame>(LINK_QUEUE);
    private final CountDownLatch closedLatch = new CountDownLatch(1);
    private final Thread reader;
    private final Thread writer;
    private final Thread pinger;
    private final Thread watchdog;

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
                readerLoop();
            }
        }, "cb-bt-rx");
        writer = new Thread(new Runnable() {
            @Override
            public void run() {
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
        try {
            socket.close();
        } catch (Throwable ignored) {
        }
        for (Stream s : new ArrayList<Stream>(streams.values())) {
            s.closeLocal();
        }
        streams.clear();
        outgoing.clear();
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
            previous.closeLocal();
        }
        if (closed) {
            streams.remove(id, stream);
            stream.closeLocal();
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
     * Queues a frame, waiting for room in the outgoing link queue (backpressure), and
     * returns false only when the link has been closed.
     */
    private boolean enqueueBlocking(Frame frame) {
        while (!closed) {
            try {
                if (outgoing.offer(frame, 200, TimeUnit.MILLISECONDS)) {
                    return true;
                }
            } catch (InterruptedException e) {
                return false;
            }
        }
        return false;
    }

    /** Stream data: waits for room instead of dropping bytes when Bluetooth is busy. */
    private boolean sendData(int id, byte[] data) {
        return enqueueBlocking(new Frame(FRAME_DATA, id, data));
    }

    /** Returns stream credit to the PC after the bytes were written to the local socket. */
    private boolean sendWindowUpdate(int id, int credit) {
        byte[] payload = new byte[4];
        putInt(payload, 0, credit);
        return enqueueBlocking(new Frame(FRAME_WINDOW, id, payload));
    }

    private void enqueueControl(byte type, int id, byte[] data) {
        if (closed) {
            return;
        }
        // Keepalive/close frames are best-effort and must never block the caller
        // (reader thread or accept thread).
        outgoing.offer(new Frame(type, id, data));
    }

    private void writerLoop() {
        byte[] batch = new byte[TX_BATCH];
        try {
            while (!closed) {
                Frame first = outgoing.take();
                if (closed) {
                    break;
                }
                int pos = writeFrame(batch, 0, first);
                int count = 1;
                while (count < 128 && pos + 9 < batch.length) {
                    Frame next = outgoing.poll();
                    if (next == null) {
                        break;
                    }
                    int len = next.data == null ? 0 : next.data.length;
                    if (pos + 9 + len > batch.length) {
                        outgoing.offerFirst(next);
                        break;
                    }
                    pos = writeFrame(batch, pos, next);
                    count++;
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
            System.arraycopy(f.data, 0, batch, pos + 9, len);
        }
        return pos + 9 + len;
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
        DataInputStream dis = new DataInputStream(new BufferedInputStream(in, TX_BATCH));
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
                    s.closeLocal();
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
        final BlockingQueue<byte[]> toLocal = new ArrayBlockingQueue<byte[]>(STREAM_QUEUE);
        final Object sendLock = new Object();
        int sendAllowance = STREAM_WINDOW;
        volatile boolean streamClosed;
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
                    readLocal();
                }
            }, "cb-bt-s" + id + "rx");
            txThread = new Thread(new Runnable() {
                @Override
                public void run() {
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
                if (streamClosed || closed) {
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
                while (sendAllowance <= 0 && !streamClosed && !closed) {
                    try {
                        sendLock.wait(200);
                    } catch (InterruptedException e) {
                        return 0;
                    }
                }
                if (streamClosed || closed) {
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

        /** Local socket -> link. */
        private void readLocal() {
            byte[] buf = new byte[CHUNK];
            try {
                while (!streamClosed && !closed) {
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
                    if (!sendData(id, data)) {
                        break;
                    }
                }
            } catch (IOException ignored) {
            }
            boolean announce = !streamClosed && !closed;
            if (streams.remove(id, this)) {
                streamClosed = true;
                if (announce) {
                    enqueueControl(FRAME_CLOSE, id, null);
                }
                closeLocal();
                // The writer thread was blocked on take(): wake it up after closeLocal()
                // so it can observe streamClosed and exit.
                txThread.interrupt();
            }
        }

        /** Link -> local socket. */
        private void writeLocal() {
            try {
                while (!streamClosed && !closed) {
                    byte[] data = toLocal.take();
                    if (streamClosed || closed) {
                        break;
                    }
                    localOut.write(data);
                    localOut.flush();
                    // The bytes are consumed: let the PC send more on this stream.
                    if (!sendWindowUpdate(id, data.length)) {
                        break;
                    }
                }
            } catch (InterruptedException ignored) {
            } catch (IOException e) {
                // Local socket is gone: tell the PC to drop the stream.
                if (!streamClosed && !closed && streams.remove(id, this)) {
                    streamClosed = true;
                    enqueueControl(FRAME_CLOSE, id, null);
                    closeLocal();
                }
            }
        }

        void enqueue(byte[] data) {
            if (streamClosed || closed) {
                return;
            }
            if (!toLocal.offer(data)) {
                // The PC ignored the flow-control window. Drop this stream, keep the link.
                if (streams.remove(id, this)) {
                    streamClosed = true;
                    enqueueControl(FRAME_CLOSE, id, null);
                    closeLocal();
                }
            }
        }

        void closeLocal() {
            streamClosed = true;
            toLocal.clear();
            synchronized (sendLock) {
                sendLock.notifyAll();
            }
            try {
                local.close();
            } catch (Throwable ignored) {
            }
            if (rxThread != null) {
                rxThread.interrupt();
            }
            if (txThread != null) {
                txThread.interrupt();
            }
        }
    }
}
