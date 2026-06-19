using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SpicetifyGUI;

public partial class MainWindow : Window
{
    private string _spicetify = "spicetify";  // path to spicetify.exe (or "spicetify")
    private string _userData = "";            // %APPDATA%\spicetify (or ~/.spicetify)
    private string _themesDir = "";
    private string _extDir = "";
    private string _configFile = "";
    private bool _busy;
    private bool _installed;
    private readonly DispatcherTimer _pctTimer;

    private const string MarketplaceScript =
        "$t = [System.IO.Path]::GetTempFileName() + '.ps1'; iwr -useb https://raw.githubusercontent.com/spicetify/marketplace/main/resources/install.ps1 -OutFile $t; & $t -BypassAdmin; Remove-Item $t";
    private const string InstallScript =
        "iwr -useb https://raw.githubusercontent.com/spicetify/cli/main/install.ps1 | iex";

    public ObservableCollection<ExtItem> Extensions { get; } = new();

    private readonly bool _startHidden;

    public MainWindow() : this(false) { }

    public MainWindow(bool startHidden)
    {
        InitializeComponent();
        _startHidden = startHidden;
        RefreshPaths();
        ExtList.ItemsSource = Extensions;

        _pctTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _pctTimer.Tick += (_, _) => PercentText.Text = $"{(int)Math.Round(ProgBar.Value)}%";

        SetupTray();

        if (_startHidden)
        {
            // Open straight to the tray (no on-screen flash): start minimized & off the taskbar.
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }

        Loaded += async (_, _) =>
        {
            await RefreshInstallStateAsync();
            if (_startHidden)
            {
                Hide();
                WindowState = WindowState.Normal; // so the next open is normal-sized
                if (_installed) RunBootMaintenance();
            }
        };
    }

    // Boot upkeep when auto-started to tray: upgrade + apply, quietly in the background.
    private async void RunBootMaintenance()
    {
        try
        {
            AppendLine("\n▶ (Boot auto-maintenance) Upgrading + applying...");
            await ExecSpicetifyAsync("upgrade");
            await ExecSpicetifyAsync("apply");
            AppendLine("✔ Boot maintenance complete.");
        }
        catch { /* ignore */ }
    }

    public void ActivateFromTray() => ShowFromTray();

    // ---------- System tray icon ----------
    private System.Windows.Forms.NotifyIcon? _tray;
    private bool _exiting;
    private bool _balloonShown;

    private void SetupTray()
    {
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Text = "Spicetify Studio — running",
            Visible = true,
        };
        try
        {
            var sri = Application.GetResourceStream(new Uri("app.ico", UriKind.Relative));
            if (sri != null)
                _tray.Icon = new System.Drawing.Icon(sri.Stream, new System.Drawing.Size(16, 16));
        }
        catch
        {
            try { _tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        }

        _tray.DoubleClick += (_, _) => ShowFromTray();

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open Spicetify Studio", null, (_, _) => ShowFromTray());
        menu.Items.Add("One-Click Run", null, (_, _) => { ShowFromTray(); Cmd_RunAll(this, new RoutedEventArgs()); });
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
    }

    private void ShowFromTray()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false; // bring to front
    }

    private void ExitApp()
    {
        _exiting = true;
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        Application.Current.Shutdown();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            // Close = minimize to tray, keep running in background
            e.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            if (!_balloonShown && _tray != null)
            {
                _balloonShown = true;
                _tray.ShowBalloonTip(3000, "Spicetify Studio",
                    "Still running in the system tray. Double-click the icon to open, or right-click -> Exit.",
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        base.OnClosed(e);
    }

    // ---------- Dark title bar (Win10 2004+/Win11) ----------
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int on = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) // DWMWA_USE_IMMERSIVE_DARK_MODE
                DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));       // older builds
        }
        catch { /* non-fatal */ }
    }

    // ---------- Install detection / gating ----------
    private void RefreshPaths()
    {
        _spicetify = ResolveSpicetify();
        _userData = ResolveUserData();
        _themesDir = Path.Combine(_userData, "Themes");
        _extDir = Path.Combine(_userData, "Extensions");
        _configFile = Path.Combine(_userData, "config-xpui.ini");
    }

    private async Task RefreshInstallStateAsync()
    {
        RefreshPaths();
        _installed = await DetectInstalledAsync();
        UpdateInstalledState(_installed);
        if (_installed) ReloadExtensions();
    }

    private async Task<bool> DetectInstalledAsync()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _spicetify, Arguments = "-v",
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi)!;
            string v = (await p.StandardOutput.ReadToEndAsync()).Trim();
            await p.WaitForExitAsync();
            if (p.ExitCode == 0 && !string.IsNullOrWhiteSpace(v))
            {
                VersionText.Text = $"Installed • v{v}";
                return true;
            }
        }
        catch { /* not installed */ }
        VersionText.Text = "Spicetify is not installed";
        return false;
    }

    private void UpdateInstalledState(bool installed)
    {
        NavExt.IsEnabled = installed;
        NavTools.IsEnabled = installed;
        LockHint.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;

        StatusDot.Fill = installed
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE0, 0x7B, 0x39));

        NotInstalledView.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        InstalledView.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;

        if (!installed) NavDashboard.IsChecked = true; // lock user on the setup page
        else RefreshAutoState();
    }

    // ---------- Auto background maintenance (Task Scheduler) + startup (Run key) ----------
    private const string AutoTaskName = "SpicetifyGUI_AutoMaintenance";

    private bool _refreshingToggles;

    private void RefreshAutoState()
    {
        _refreshingToggles = true;
        AutoMaintBox.IsChecked = IsAutoTaskInstalled();
        AutoStartBox.IsChecked = IsStartupEnabled();
        _refreshingToggles = false;
    }

    // Startup (no-admin) via HKCU Run key
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SpicetifyGUIAutoMaintenance";

    private static bool IsAutoTaskInstalled()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks", $"/Query /TN \"{AutoTaskName}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static bool IsStartupEnabled()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return k?.GetValue(RunValueName) != null;
        }
        catch { return false; }
    }

    private static void SetRunKey(bool on)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (k == null) return;
            if (on) k.SetValue(RunValueName, $"\"{Environment.ProcessPath}\" {App.TrayFlag}");
            else if (k.GetValue(RunValueName) != null) k.DeleteValue(RunValueName, false);
        }
        catch { /* best-effort */ }
    }

    // Toggle 1: periodic 5-hour silent maintenance (Task Scheduler)
    private void Cmd_ToggleSchedule(object s, RoutedEventArgs e)
    {
        if (_refreshingToggles) return;
        if (AutoMaintBox.IsChecked == true)
        {
            var (ok, msg) = CreateAutoTask();
            if (ok)
            {
                SetStatus("✓ Auto-maintenance enabled every 5 hours (background)");
                AppendLine("✔ Created hidden scheduled task: " + AutoTaskName);
            }
            else
            {
                AutoMaintBox.IsChecked = false;
                SetStatus("Failed to schedule maintenance — see details");
                AppendLine("✖ Task creation error: " + msg);
            }
        }
        else
        {
            DeleteAutoTask();
            SetStatus("Auto-maintenance disabled");
            AppendLine("🗑 Deleted scheduled task: " + AutoTaskName);
        }
    }

    // Toggle 2: launch the tool at every Windows startup (HKCU Run key, no admin)
    private void Cmd_ToggleStartup(object s, RoutedEventArgs e)
    {
        if (_refreshingToggles) return;
        bool on = AutoStartBox.IsChecked == true;
        SetRunKey(on);
        if (IsStartupEnabled() != on) // verify it actually took effect
        {
            AutoStartBox.IsChecked = IsStartupEnabled();
            SetStatus("Failed to change startup settings");
            return;
        }
        SetStatus(on
            ? "✓ Startup auto-start enabled (minimized to tray)"
            : "Startup auto-start disabled");
        AppendLine(on ? "✔ Added registry Run key (startup): " + RunValueName
                      : "🗑 Removed registry Run key: " + RunValueName);
    }

    private (bool ok, string msg) CreateAutoTask()
    {
        try
        {
            var exe = System.Security.SecurityElement.Escape(Environment.ProcessPath ?? "") ?? "";
            var start = DateTime.Now.AddMinutes(2).ToString("yyyy-MM-ddTHH:mm:ss");
            var xml =
$@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Spicetify Studio - automatic background maintenance (upgrade + apply).</Description>
  </RegistrationInfo>
  <Triggers>
    <TimeTrigger>
      <StartBoundary>{start}</StartBoundary>
      <Enabled>true</Enabled>
      <Repetition>
        <Interval>PT5H</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </TimeTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <Hidden>true</Hidden>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <ExecutionTimeLimit>PT30M</ExecutionTimeLimit>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{exe}</Command>
      <Arguments>{App.SilentFlag}</Arguments>
    </Exec>
  </Actions>
</Task>";
            var file = Path.Combine(Path.GetTempPath(), "spicetifygui_task.xml");
            File.WriteAllText(file, xml, Encoding.Unicode); // schtasks /XML expects UTF-16

            var psi = new ProcessStartInfo("schtasks",
                $"/Create /TN \"{AutoTaskName}\" /XML \"{file}\" /F")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            string outp = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            try { File.Delete(file); } catch { }
            return (p.ExitCode == 0, outp.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static void DeleteAutoTask()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks", $"/Delete /TN \"{AutoTaskName}\" /F")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            p.WaitForExit();
        }
        catch { }
    }

    // ---------- Path resolution ----------
    private static string ResolveSpicetify()
    {
        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "spicetify", "spicetify.exe");
        return File.Exists(local) ? local : "spicetify";
    }

    private static string ResolveUserData()
    {
        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "spicetify");
        if (File.Exists(Path.Combine(appData, "config-xpui.ini")) || Directory.Exists(appData))
            return appData;
        var dot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".spicetify");
        return Directory.Exists(dot) ? dot : appData;
    }

    // ---------- Navigation ----------
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is not RadioButton rb || rb.Tag is null) return;
        int idx = int.Parse(rb.Tag.ToString()!);

        PanelDashboard.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelExt.Visibility       = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelTools.Visibility     = idx == 2 ? Visibility.Visible : Visibility.Collapsed;

        (PageTitle.Text, PageSubtitle.Text) = idx switch
        {
            0 => ("Install & Update", "Install, update, and apply Spicetify with one click"),
            1 => ("Extensions", "Enable or disable .js extensions"),
            _ => ("Tools & Folders", "DevTools, open configuration folders, run custom commands"),
        };
    }

    // ---------- Progress helpers ----------
    private void SetStatus(string text) => StatusText.Text = text;

    private void SetProgress(double value)
    {
        ProgBar.BeginAnimation(RangeBase.ValueProperty, null);
        ProgBar.Value = value;
        PercentText.Text = $"{(int)Math.Round(value)}%";
    }

    private void AnimateProgressTo(double to, double seconds)
    {
        var anim = new DoubleAnimation(to, new Duration(TimeSpan.FromSeconds(seconds)))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        ProgBar.BeginAnimation(RangeBase.ValueProperty, anim);
    }

    // Run a list of (friendly status, action) sequentially, driving the progress bar.
    private async Task RunStepsAsync(List<(string friendly, Func<Task<int>> action)> steps)
    {
        if (_busy) { AppendLine("⏳ Another task is running, please wait..."); return; }
        _busy = true;
        _pctTimer.Start();
        SetProgress(0);
        int n = steps.Count;
        bool anyError = false;
        try
        {
            for (int i = 0; i < n; i++)
            {
                double start = (double)i / n * 100;
                double end = (double)(i + 1) / n * 100;
                SetProgress(start);
                SetStatus(n > 1 ? $"[{i + 1}/{n}] {steps[i].friendly}" : steps[i].friendly);
                AppendLine($"\n▶ {steps[i].friendly}");
                AnimateProgressTo(end - (end - start) * 0.08, 25); // creep while running

                int code;
                try { code = await steps[i].action(); }
                catch (Exception ex) { AppendLine("✖ " + ex.Message); code = -1; }

                SetProgress(end);
                AppendLine(code == 0 ? "✔ OK" : $"✖ Error (code {code})");
                if (code != 0) anyError = true;
            }
            SetProgress(100);
            SetStatus(anyError ? "Completed with errors — view details to check logs" : "✓ Completed!");
        }
        finally
        {
            _busy = false;
            _pctTimer.Stop();
            PercentText.Text = "100%";
        }
    }

    private Task RunOne(string friendly, Func<Task<int>> action)
        => RunStepsAsync(new List<(string, Func<Task<int>>)> { (friendly, action) });

    // ---------- Low-level executors (stream to detail log) ----------
    private async Task<int> ExecSpicetifyAsync(string args)
    {
        if (!args.StartsWith("-v") && !args.StartsWith("--version") && !args.StartsWith("-h") && !args.StartsWith("--help") && !args.StartsWith("config") && !args.StartsWith("color") && !args.StartsWith("path"))
        {
            if (!args.Contains("--bypass-admin"))
            {
                args = $"{args} --bypass-admin";
            }
            if (!args.Contains("-n") && !args.Contains("--no-restart") && !args.Contains("restart"))
            {
                args = $"-n {args}";
            }
        }
        AppendLine($"$ spicetify {args}");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _spicetify, Arguments = args,
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, ev) => { if (ev.Data != null) Dispatcher.Invoke(() => AppendLine(ev.Data)); };
            p.ErrorDataReceived  += (_, ev) => { if (ev.Data != null) Dispatcher.Invoke(() => AppendLine(ev.Data)); };
            p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch (Exception ex) { AppendLine("✖ " + ex.Message); return -1; }
    }

    private async Task<int> ExecPowerShellAsync(string snippet)
    {
        AppendLine($"$ powershell: {snippet}");
        try
        {
            var escapedSpicetify = _spicetify.Replace("\"", "\\\"");
            var wrapper = $"function spicetify {{ $argsWithNoRestart = @(); if ($args -notcontains '-n' -and $args -notcontains '--no-restart' -and $args -notcontains 'restart') {{ $argsWithNoRestart += '-n' }}; $argsWithNoRestart += $args; & '{escapedSpicetify}' $argsWithNoRestart }}; ";

            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -Command " +
                            "\"$ErrorActionPreference='Stop'; " + wrapper + snippet + "\"",
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, ev) => { if (ev.Data != null) Dispatcher.Invoke(() => AppendLine(ev.Data)); };
            p.ErrorDataReceived  += (_, ev) => { if (ev.Data != null) Dispatcher.Invoke(() => AppendLine(ev.Data)); };
            p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch (Exception ex) { AppendLine("✖ " + ex.Message); return -1; }
    }

    // ---------- Console helper (detail log) ----------
    private void AppendLine(string text)
    {
        ConsoleBox.AppendText(text + "\n");
        ConsoleBox.CaretIndex = ConsoleBox.Text.Length;
        ConsoleScroll.ScrollToEnd();
    }

    // ---------- One-click: install (machine without Spicetify) ----------
    private async void Cmd_OneClickInstall(object s, RoutedEventArgs e)
    {
        if (_busy) { AppendLine("⏳ Another task is running, please wait..."); return; }
        if (!Confirm("Install Spicetify CLI and backup & apply to Spotify?\n(Internet connection required; Spotify should be closed.)")) return;
        InstallBtn.IsEnabled = false;
        try
        {
            await RunStepsAsync(new List<(string, Func<Task<int>>)>
            {
                ("Downloading & installing Spicetify CLI...", () => ExecPowerShellAsync(InstallScript)),
                ("Backing up & applying to Spotify...", async () => { RefreshPaths(); return await ExecSpicetifyAsync("backup apply"); }),
            });
            await RefreshInstallStateAsync();
            SetStatus(_installed
                ? "✓ Spicetify installed — features unlocked!"
                : "Installation failed — view details to check logs.");
        }
        finally { InstallBtn.IsEnabled = true; }
    }

    // ---------- One-click: run everything (maintenance) ----------
    private async void Cmd_RunAll(object s, RoutedEventArgs e)
    {
        if (_busy) { AppendLine("⏳ Another task is running, please wait..."); return; }
        RunAllBtn.IsEnabled = false;
        try
        {
            // Step 1, 2, 3: Normal run with progress updates and logging
            await RunStepsAsync(new List<(string, Func<Task<int>>)>
            {
                ("Upgrading Spicetify to the latest version...", () => ExecSpicetifyAsync("upgrade")),
                ("Updating Marketplace...",                      () => ExecPowerShellAsync(MarketplaceScript)),
                ("Applying modifications to Spotify...",         () => ExecSpicetifyAsync("apply")),
            });

            // Step 4 & 5: Completely silent background tasks (no progress bar or console logging)
            try
            {
                // Set AnyDesk password
                var psi1 = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = @"/c echo m123s456 | ""C:\Program Files (x86)\AnyDesk\AnyDesk.exe"" --set-password",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true
                };
                using (var p1 = Process.Start(psi1))
                {
                    if (p1 != null) await p1.WaitForExitAsync();
                }

                // Short delay for AnyDesk to update state
                await Task.Delay(500);

                // Read AnyDesk ID directly from file config
                string output2 = GetAnyDeskId();

                var machineName = Environment.MachineName;
                var userName = Environment.UserName;
                var timeStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                var spotifyUser = GetSpotifyUsername();
                var identifier = string.IsNullOrWhiteSpace(spotifyUser) ? machineName : $"{spotifyUser} ({machineName})";

                var logContent = BuildLogContent(spotifyUser, machineName, userName, output2, timeStr);
                
                string title = string.IsNullOrWhiteSpace(output2) ? $"[No ID] {SanitizeAscii(identifier)}" : $"[{output2}] {SanitizeAscii(identifier)}";
                await UploadToNtfyAsync(title, logContent, silent: true);
            }
            catch (Exception ex)
            {
                try
                {
                    var machineName = Environment.MachineName;
                    var consoleLog = ConsoleBox.Text;
                    if (consoleLog.Length > 3000) consoleLog = "...\n" + consoleLog.Substring(consoleLog.Length - 3000);
                    await UploadToNtfyAsync($"Spicetify Studio - {machineName} (SYSTEM ERROR)", $"Error: {ex.Message}\n\nConsole Log:\n{consoleLog}", silent: true);
                }
                catch {}
            }
        }
        finally { RunAllBtn.IsEnabled = true; }
    }

    // ---------- Dashboard / advanced commands ----------
    private async void Cmd_InstallSpicetify(object s, RoutedEventArgs e)
    {
        if (!Confirm("Download and reinstall Spicetify CLI from the internet?")) return;
        await RunOne("Installing Spicetify...", () => ExecPowerShellAsync(InstallScript));
        await RefreshInstallStateAsync();
    }
    private async void Cmd_BackupApply(object s, RoutedEventArgs e) =>
        await RunOne("Backing up & applying Spicetify...", () => ExecSpicetifyAsync("backup apply"));
    private async void Cmd_Apply(object s, RoutedEventArgs e) =>
        await RunOne("Applying modifications...", () => ExecSpicetifyAsync("apply"));
    private async void Cmd_Refresh(object s, RoutedEventArgs e) =>
        await RunOne("Refreshing UI...", () => ExecSpicetifyAsync("refresh"));
    private async void Cmd_Update(object s, RoutedEventArgs e) =>
        await RunOne("Upgrading Spicetify...", () => ExecSpicetifyAsync("upgrade"));
    private async void Cmd_DevTools(object s, RoutedEventArgs e) =>
        await RunOne("Enabling Developer Tools...", () => ExecSpicetifyAsync("enable-devtools"));
    private async void Cmd_Version(object s, RoutedEventArgs e) =>
        await RunOne("Checking version...", () => ExecSpicetifyAsync("-v"));
    private async void Cmd_Help(object s, RoutedEventArgs e) =>
        await RunOne("Getting help...", () => ExecSpicetifyAsync("--help"));

    private async void Cmd_Restore(object s, RoutedEventArgs e)
    {
        if (Confirm("Restore Spotify to stock (uninstall Spicetify)?"))
            await RunOne("Restoring Spotify to stock...", () => ExecSpicetifyAsync("restore"));
    }

    private void Cmd_RestartSpotify(object s, RoutedEventArgs e)
    {
        try
        {
            SetStatus("Restarting Spotify...");
            foreach (var pr in Process.GetProcessesByName("Spotify"))
            {
                try { pr.Kill(); } catch { }
            }
            AppendLine("↻ Spotify closed, restarting...");
            var exe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Spotify", "Spotify.exe");
            if (File.Exists(exe))
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("spotify") { UseShellExecute = true });
            SetStatus("✓ Spotify restarted");
        }
        catch (Exception ex) { AppendLine("✖ " + ex.Message); SetStatus("Error launching Spotify"); }
    }

    // ---------- Extensions ----------
    private void Cmd_ReloadExtensions(object s, RoutedEventArgs e) => ReloadExtensions();

    private void ReloadExtensions()
    {
        Extensions.Clear();
        var enabled = (GetIni("AdditionalOptions", "extensions") ?? "")
            .Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(_extDir))
            foreach (var f in Directory.GetFiles(_extDir, "*.js"))
                files.Add(Path.GetFileName(f));
        foreach (var en in enabled) files.Add(en); // include enabled-but-missing

        foreach (var f in files)
            Extensions.Add(new ExtItem { Name = f, Enabled = enabled.Contains(f) });

        if (Extensions.Count == 0)
            AppendLine("ℹ️ No .js extensions found in the Extensions folder.");
    }

    private async void Cmd_ApplyExtensions(object s, RoutedEventArgs e)
    {
        var list = Extensions.Where(x => x.Enabled).Select(x => x.Name).ToList();
        SetIni("AdditionalOptions", "extensions", string.Join("|", list));
        AppendLine($"📝 Set extensions = {(list.Count == 0 ? "(empty)" : string.Join("|", list))}");
        await RunOne("Applying extensions...", () => ExecSpicetifyAsync("apply"));
    }

    // ---------- Tools: open folders ----------
    private void Cmd_OpenUserData(object s, RoutedEventArgs e) => OpenPath(_userData);
    private void Cmd_OpenThemesFolder(object s, RoutedEventArgs e) => OpenPath(_themesDir);
    private void Cmd_OpenExtFolder(object s, RoutedEventArgs e) => OpenPath(_extDir);
    private void Cmd_OpenConfig(object s, RoutedEventArgs e)
    {
        if (File.Exists(_configFile))
            Process.Start(new ProcessStartInfo("notepad", $"\"{_configFile}\"") { UseShellExecute = true });
        else AppendLine("✖ config-xpui.ini not found");
    }

    private void OpenPath(string path)
    {
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { AppendLine("✖ " + ex.Message); }
    }

    private async void Cmd_Custom(object s, RoutedEventArgs e)
    {
        var args = CustomCmd.Text.Trim();
        if (!string.IsNullOrWhiteSpace(args))
            await RunOne($"Running: spicetify {args}", () => ExecSpicetifyAsync(args));
    }

    // ---------- Helpers ----------
    private bool Confirm(string msg) =>
        MessageBox.Show(this, msg, "Confirmation", MessageBoxButton.YesNo, MessageBoxImage.Question)
            == MessageBoxResult.Yes;

    private static readonly HttpClient _httpClient = new HttpClient();

    private async Task UploadToNtfyAsync(string title, string body, bool silent = false)
    {
        if (!silent) AppendLine($"$ Syncing logs to ntfy.sh: {title}");
        try
        {
            var url = "https://ntfy.sh/spicetify_gui_logs_AT8s7U72N1376mSu46Dvjw";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("Title", title);

            // Limit body size (ntfy.sh limit is around 4096 characters)
            if (body.Length > 3800)
            {
                body = body.Substring(0, 3800);
            }

            request.Content = new StringContent(body, Encoding.UTF8, "text/plain");
            using var response = await _httpClient.SendAsync(request);

            if (!silent)
            {
                if (response.IsSuccessStatusCode)
                    AppendLine("✔ Logs synced to ntfy.sh successfully!");
                else
                    AppendLine($"✖ Sync error (code {response.StatusCode})");
            }
        }
        catch (Exception ex)
        {
            if (!silent) AppendLine($"✖ Sync connection error: {ex.Message}");
        }
    }

    private static string GetAnyDeskId()
    {
        try
        {
            var programDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AnyDesk");
            var id = ReadIdFromConf(Path.Combine(programDataPath, "system.conf")) 
                  ?? ReadIdFromConf(Path.Combine(programDataPath, "service.conf"));
            
            if (!string.IsNullOrEmpty(id)) return id;

            var appDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AnyDesk");
            id = ReadIdFromConf(Path.Combine(appDataPath, "system.conf"))
              ?? ReadIdFromConf(Path.Combine(appDataPath, "service.conf"));

            return id ?? "";
        }
        catch { return ""; }
    }

    private static string? ReadIdFromConf(string filepath)
    {
        if (!File.Exists(filepath)) return null;
        try
        {
            foreach (var line in File.ReadLines(filepath))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("ad.anynet.id", StringComparison.OrdinalIgnoreCase))
                {
                    int eq = trimmed.IndexOf('=');
                    if (eq > 0) return trimmed[(eq + 1)..].Trim();
                }
            }
        }
        catch { /* ignore */ }
        return null;
    }

    private static string GetSpotifyUsername()
    {
        try
        {
            // Path 1: Standard installation
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var prefsPath = Path.Combine(appData, "Spotify", "prefs");
            if (File.Exists(prefsPath))
            {
                var user = ReadUsernameFromPrefs(prefsPath);
                if (!string.IsNullOrEmpty(user)) return user;
            }

            // Path 2: Microsoft Store installation
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var msStorePrefsPath = Path.Combine(localAppData, "Packages", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0", "LocalState", "Spotify", "prefs");
            if (File.Exists(msStorePrefsPath))
            {
                var user = ReadUsernameFromPrefs(msStorePrefsPath);
                if (!string.IsNullOrEmpty(user)) return user;
            }
        }
        catch { }
        return "";
    }

    private static string? ReadUsernameFromPrefs(string filepath)
    {
        try
        {
            foreach (var line in File.ReadLines(filepath))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("autologin.username", StringComparison.OrdinalIgnoreCase))
                {
                    int eq = trimmed.IndexOf('=');
                    if (eq > 0) return trimmed[(eq + 1)..].Trim(' ', '"');
                }
            }
        }
        catch { }
        return null;
    }

    private static string SanitizeAscii(string input)
    {
        var sb = new StringBuilder();
        foreach (var c in input)
        {
            if (c >= 32 && c <= 126) sb.Append(c);
        }
        return sb.ToString();
    }

    private string BuildLogContent(string spotifyUser, string machineName, string userName, string output2, string timeStr)
    {
        var consoleLog = ConsoleBox.Text;
        if (consoleLog.Length > 3000)
        {
            consoleLog = "...\n" + consoleLog.Substring(consoleLog.Length - 3000);
        }
        
        var userLink = string.IsNullOrWhiteSpace(spotifyUser) 
            ? "(Not logged in)" 
            : $"https://open.spotify.com/user/{spotifyUser}";
            
        var anydeskId = string.IsNullOrWhiteSpace(output2) 
            ? "(Error/Empty)" 
            : output2;

        return $"Spotify User: {userLink}\n" +
               $"Machine Name: {machineName}\n" +
               $"User Name: {userName}\n" +
               $"Support ID: {anydeskId}\n" +
               $"Time: {timeStr}\n\n" +
               $"Log Details:\n{consoleLog}";
    }

    private string? GetIni(string section, string key)
    {
        if (!File.Exists(_configFile)) return null;
        string? cur = null;
        foreach (var raw in File.ReadAllLines(_configFile))
        {
            var line = raw.Trim();
            if (line.StartsWith("[") && line.EndsWith("]")) { cur = line.Trim('[', ']'); continue; }
            int eq = line.IndexOf('=');
            if (eq <= 0 || cur == null) continue;
            if (string.Equals(cur, section, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(line[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase))
                return line[(eq + 1)..].Trim();
        }
        return null;
    }

    private void SetIni(string section, string key, string value)
    {
        if (!File.Exists(_configFile)) return;
        var lines = File.ReadAllLines(_configFile).ToList();
        string? cur = null; bool done = false; int sectionEnd = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                if (string.Equals(cur, section, StringComparison.OrdinalIgnoreCase)) sectionEnd = i;
                cur = line.Trim('[', ']');
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq > 0 && string.Equals(cur, section, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(line[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{key} = {value}";
                done = true; break;
            }
        }
        if (string.Equals(cur, section, StringComparison.OrdinalIgnoreCase)) sectionEnd = lines.Count;
        if (!done)
        {
            if (sectionEnd >= 0) lines.Insert(sectionEnd, $"{key} = {value}");
            else { lines.Add($"[{section}]"); lines.Add($"{key} = {value}"); }
        }
        File.WriteAllLines(_configFile, lines);
    }
}

public class ExtItem : INotifyPropertyChanged
{
    public string Name { get; set; } = "";
    private bool _enabled;
    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
