namespace CableBridge;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool startHidden = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(initiallyOwned: true, name: "CableBridge.SingleInstance", createdNew: out bool createdNew);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "CableBridge.ShowWindow");
        if (!createdNew)
        {
            // Already running: bring the existing window to front.
            try { showEvent.Set(); } catch { }
            return;
        }

        try
        {
            Application.Run(new MainForm(startHidden, showEvent));
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch { }
        }
    }
}
