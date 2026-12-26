package com.cablebridge.app;

/** Process-wide state shared between TunnelService and MainActivity. */
public final class TunnelState {
    public static final int IDLE = 0;
    public static final int CONNECTING = 1;
    public static final int CONNECTED = 2;
    public static final int STOPPING = 3;

    /** Transport used for the current (or last) session. */
    public static final int TRANSPORT_USB = 0;
    public static final int TRANSPORT_BLUETOOTH = 1;

    public static volatile int state = IDLE;
    /** Transport of the current (or last) session. */
    public static volatile int transport = TRANSPORT_USB;
    /** Bluetooth mode: RFCOMM server is listening for the PC, link is not up yet. */
    public static volatile boolean btWaiting;
    /** Bluetooth mode: the PC has connected over RFCOMM and the multiplexer is running. */
    public static volatile boolean btConnected;
    /** Last error text (null when there is no error). */
    public static volatile String error;
    /** Bytes uploaded from the phone to the PC. */
    public static volatile long upBytes;
    /** Bytes downloaded from the PC to the phone. */
    public static volatile long downBytes;
    public static volatile long upSpeed;
    public static volatile long downSpeed;
    public static volatile long startedAt;

    private TunnelState() {
    }
}
