using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;

namespace SpicetifyGUI;

public partial class App : Application
{
    public const string SilentFlag = "--silent"; // headless maintenance (no window, no tray)
    public const string TrayFlag = "--tray";      // start minimized to tray + boot maintenance

    private const string MutexName = @"Local\SpicetifyStudio_Singleton";
    private const string ShowEventName = @"Local\SpicetifyStudio_Show";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private MainWindow? _mainWin;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 1) Silent background maintenance: never touches the UI/tray, runs and exits.
        if (e.Args.Any(a => string.Equals(a, SilentFlag, StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunSilentAsync();
            return;
        }

        bool tray = e.Args.Any(a => string.Equals(a, TrayFlag, StringComparison.OrdinalIgnoreCase));

        // 2) Single-instance guard for the interactive app.
        _mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another instance is already running — ask it to surface, then exit.
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { /* ignore */ }
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        StartShowListener();

        _mainWin = new MainWindow(startHidden: tray);
        MainWindow = _mainWin;
        _mainWin.Show(); // needed so Loaded fires even when starting to tray
    }

    // Listens for "show" requests from secondary launches and surfaces the window.
    private void StartShowListener()
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                try { _showEvent!.WaitOne(); }
                catch { break; }
                Dispatcher.BeginInvoke(new Action(() => _mainWin?.ActivateFromTray()));
            }
        })
        { IsBackground = true, Name = "ShowListener" };
        t.Start();
    }

    // Invisible upkeep: upgrade the CLI then re-apply. Neither opens a window
    // nor launches Spotify, so the user never notices it ran.
    private async Task RunSilentAsync()
    {
        try
        {
            var exe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "spicetify", "spicetify.exe");
            if (!File.Exists(exe)) exe = "spicetify";

            await ExecHidden(exe, "upgrade --bypass-admin");
            await ExecHidden(exe, "apply --bypass-admin");
        }
        catch { /* stay silent no matter what */ }
        finally { Dispatcher.Invoke(Shutdown); }
    }

    private static async Task ExecHidden(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file, Arguments = args,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
        }
        catch { /* ignore */ }
    }
}
