package com.cablebridge.app;

/**
 * JNI bridge to libhev-socks5-tunnel.so (hev-socks5-tunnel by hev, MIT license).
 * Native methods are registered in JNI_OnLoad for the class named
 * "com/cablebridge/app/TunnelCore".
 */
public final class TunnelCore {
    static {
        System.loadLibrary("hev-socks5-tunnel");
    }

    private TunnelCore() {
    }

    /** Starts the tun2socks core: configPath points to the YAML config, fd is the VPN tun descriptor. */
    public static native boolean TProxyStartService(String configPath, int fd);

    /** Stops the core and waits for its thread to finish. */
    public static native boolean TProxyStopService();

    /** True while the native tunnel thread is alive. */
    public static native boolean TProxyIsRunning();

    /** Returns {tx_packets, tx_bytes, rx_packets, rx_bytes}; tx = upload from the phone, rx = download to the phone. */
    public static native long[] TProxyGetStats();
}
