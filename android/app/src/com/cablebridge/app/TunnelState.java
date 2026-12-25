package com.cablebridge.app;

/** Process-wide state shared between TunnelService and MainActivity. */
public final class TunnelState {
    public static final int IDLE = 0;
    public static final int CONNECTING = 1;
    public static final int CONNECTED = 2;
    public static final int STOPPING = 3;

    public static volatile int state = IDLE;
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
