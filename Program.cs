using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace ClipVault;

internal static class Program
{
    public static string DataDir = "";
    /// <summary>Test mode: no tray icon and no keyboard hooks, so a second copy never fights the real one.</summary>
    public static readonly bool Headless = Environment.GetEnvironmentVariable("CLIPVAULT_HEADLESS") == "1";
    // A copy with its own data folder (tests) is its own instance.
    static string Suffix => string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLIPVAULT_DATA")) ? ""
        : "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(DataDir.ToLowerInvariant())))[..12];
    static string MutexName => "ClipVault.SingleInstance" + Suffix;
    static string QuitEventName => "ClipVault.Quit" + Suffix;

    public static void Log(string msg)
    {
        try
        {
            string path = Path.Combine(DataDir, "log.txt");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Move(path, Path.Combine(DataDir, "log.old.txt"), true);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}\r\n");
        }
        catch { }
    }

    /// <summary>
    /// History lives in %LOCALAPPDATA%\ClipVault (CLIPVAULT_DATA overrides), outside the install folder, so
    /// updates and reinstalls never touch it. Builds before 0.2 kept it in "data" next to the exe.
    /// </summary>
    static string ResolveDataDir(bool migrate)
    {
        var env = Environment.GetEnvironmentVariable("CLIPVAULT_DATA");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipVault");
        string legacy = Path.Combine(AppContext.BaseDirectory, "data");
        if (migrate && !File.Exists(Path.Combine(dir, "history.db")) && File.Exists(Path.Combine(legacy, "history.db")))
        {
            try
            {
                Directory.CreateDirectory(dir);
                foreach (var f in Directory.GetFiles(legacy)) File.Move(f, Path.Combine(dir, Path.GetFileName(f)), true);
                foreach (var d in Directory.GetDirectories(legacy)) Directory.Move(d, Path.Combine(dir, Path.GetFileName(d)));
                Directory.Delete(legacy, false);
            }
            catch (Exception e) { DataDir = dir; Log("migration from " + legacy + " incomplete: " + e.Message); }
        }
        return dir;
    }

    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string a0 = args.Length > 0 ? args[0] : "";
        bool tool = a0 is "--dump" or "--shot" or "--demo" or "--selftest" or "--updatetest";
        DataDir = ResolveDataDir(false);
        Directory.CreateDirectory(DataDir);

        switch (a0)
        {
            case "--dump" when args.Length == 2:
            {
                // Newest rows, for checking capture. Holds clipboard contents: never share the output.
                using var s = new Store(DataDir);
                var sb = new StringBuilder($"count={s.Count()}\n");
                foreach (var it in s.Query("", 0, 30)) sb.Append($"{it.Id}\t{it.Kind}\t{it.Size}\t{it.Preview}\n");
                File.WriteAllText(args[1], sb.ToString());
                return 0;
            }
            case "--shot" when args.Length >= 2:
            {
                if (args.Length >= 3) Theme.Force = args[2];
                using var s = new Store(DataDir);
                using var p = new Popup(s) { Location = new Point(-30000, -30000) };
                p.Show(); p.Prepare(); p.Opacity = 1; Application.DoEvents();
                using var bmp = new Bitmap(p.Width, p.Height);
                p.DrawToBitmap(bmp, new Rectangle(Point.Empty, p.Size));
                bmp.Save(args[1], ImageFormat.Png);
                return 0;
            }
            case "--demo":
                Demo.Fill(DataDir);
                return 0;
            case "--selftest" when args.Length == 2:
                return SelfTest.Run(args[1]);
            case "--updatetest" when args.Length == 2:
                return UpdateTest(args[1]);
            case "--quit":
                SignalQuit();
                return 0;
            case "--register":
                Shell.SetAutostart(true);
                return 0;
            case "--uninstall":
                Shell.Uninstall();
                return 0;
        }

        // Updated or restarted: the previous process may still hold the lock for a moment.
        bool restarted = a0 == "--restarted";
        DataDir = ResolveDataDir(false);
        using var mutex = new Mutex(false, MutexName);
        bool owned = false;
        try { owned = mutex.WaitOne(restarted ? 15000 : 0); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) return 0;

        DataDir = ResolveDataDir(true);
        Directory.CreateDirectory(DataDir);
        Application.ThreadException += (_, e) => Log("ui: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("fatal: " + e.ExceptionObject);

        Host host;
        try { host = new Host(); }
        catch (Exception e) when (restarted && args.Length >= 2 && args[1] == "update")
        {
            mutex.ReleaseMutex();
            Updater.RollBack(e);
            return 1;
        }
        try
        {
            if (restarted && args.Length >= 3 && args[1] == "update") host.AnnounceUpdate(args[2]);
            if (a0 == "--rolledback") host.Notify("ClipVault", "An update failed to start, so the previous version was restored.");
            using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
            var watcher = new Thread(() => { quit.WaitOne(); try { host.BeginInvoke(Application.Exit); } catch { } }) { IsBackground = true };
            watcher.Start();
            Application.Run();
        }
        finally
        {
            // Whatever happens on the way out, the next copy (an update) must get the lock at once.
            try { host.Dispose(); } catch (Exception e) { Log("shutdown: " + e.Message); }
            try { mutex.ReleaseMutex(); } catch { }
        }
        return 0;
    }

    /// <summary>Asks a running ClipVault (from any folder) to exit; used by the installer and uninstaller.</summary>
    public static void SignalQuit()
    {
        try { if (EventWaitHandle.TryOpenExisting(QuitEventName, out var e)) { e.Set(); e.Dispose(); } } catch { }
    }

    /// <summary>
    /// Checks the update path end to end against the real GitHub release without touching this exe:
    /// pretends to be version 0.0.1, downloads into a temp copy and verifies it.
    /// </summary>
    static int UpdateTest(string report)
    {
        var sb = new StringBuilder();
        try
        {
            var sw = Stopwatch.StartNew();
            var info = Updater.Check(new Version(0, 0, 1)).GetAwaiter().GetResult();
            sb.AppendLine($"latest: {info?.Version} url={info?.Url != null} gz={info?.GzUrl != null} sha={info?.Sha256 != null} ({sw.ElapsedMilliseconds} ms)");
            if (info?.Url == null) { File.WriteAllText(report, sb + "FAIL: no ClipVault.exe in the latest release\n"); return 1; }
            string dir = Path.Combine(Path.GetTempPath(), "clipvault-updatetest-" + Environment.ProcessId);
            Directory.CreateDirectory(dir);
            string copy = Path.Combine(dir, "ClipVault.exe");
            File.Copy(Environment.ProcessPath!, copy, true);
            sw.Restart();
            Updater.ApplyTo(copy, info).GetAwaiter().GetResult();
            var v = FileVersionInfo.GetVersionInfo(copy);
            sb.AppendLine($"downloaded and swapped in {sw.ElapsedMilliseconds} ms: {new FileInfo(copy).Length:N0} bytes, version {v.FileVersion}, old kept: {File.Exists(copy + ".old")}");
            try { Directory.Delete(dir, true); } catch { }
            sb.AppendLine("OK");
            File.WriteAllText(report, sb.ToString());
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(report, sb + "FAIL: " + e);
            return 1;
        }
    }
}

// Hidden window: listens to the clipboard, owns the tray icon, the popup and the updater.
internal sealed class Host : Form
{
    static readonly int[] RetryDelays = { 40, 80, 160, 320, 640, 1200, 2000 };

    readonly Store store = new(Program.DataDir);
    readonly Popup popup;
    readonly Hooks? hooks = Program.Headless ? null : new();
    readonly NotifyIcon tray = new();
    readonly System.Windows.Forms.Timer debounce = new() { Interval = 30 };
    readonly System.Windows.Forms.Timer retryTimer = new();
    readonly System.Windows.Forms.Timer pasteTimer = new() { Interval = 45 };
    readonly System.Windows.Forms.Timer updateTimer = new() { Interval = 60_000 };
    readonly ToolStripMenuItem updateItem, autostartItem;
    IntPtr prevWindow;
    uint ownSeq, retrySeq;
    int retries;
    bool paused, updateReady, updating;
    long lastClipboard = Environment.TickCount64;
    string? updateVersion;

    public Host()
    {
        // Lets the rollback path be tested: a "new version" that cannot start.
        if (Environment.GetEnvironmentVariable("CLIPVAULT_TEST_FAILSTART") == Updater.CurrentText) throw new Exception("test: start failure");
        popup = new Popup(store);
        popup.Chosen += Paste;
        CreateHandle();
        if (!Native.AddClipboardFormatListener(Handle)) Program.Log("AddClipboardFormatListener failed " + Marshal.GetLastWin32Error());

        if (hooks != null)
        {
            hooks.WinV += () => BeginInvoke(TogglePopup);
            hooks.Escape += () => BeginInvoke(popup.BeginClose);
            hooks.ClickOutside += () => BeginInvoke(popup.BeginClose);
            popup.VisibleChanged += (_, _) => { hooks.PopupOpen = popup.Visible; hooks.WatchMouse(popup.Visible); };
            popup.Activated += (_, _) => hooks.PopupForeground = true;
            popup.Deactivate += (_, _) => hooks.PopupForeground = false;
            popup.LocationChanged += (_, _) => hooks.PopupBounds = popup.Bounds;
            popup.SizeChanged += (_, _) => hooks.PopupBounds = popup.Bounds;
        }

        debounce.Tick += (_, _) => { debounce.Stop(); retries = 0; CaptureClipboard(); };
        retryTimer.Tick += (_, _) =>
        {
            retryTimer.Stop();
            if (Native.GetClipboardSequenceNumber() == retrySeq) CaptureClipboard();
        };
        pasteTimer.Tick += (_, _) => { pasteTimer.Stop(); Native.Tap(Native.VK_CONTROL, Native.VK_V); };

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem($"ClipVault {Updater.CurrentText}") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open history (Win+V)", null, (_, _) => ShowPopup());
        var pause = new ToolStripMenuItem("Pause capture") { CheckOnClick = true };
        pause.CheckedChanged += (_, _) => { paused = pause.Checked; tray.Text = paused ? "ClipVault (paused)" : "ClipVault"; };
        menu.Items.Add(pause);
        autostartItem = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = Shell.Autostart };
        autostartItem.CheckedChanged += (_, _) => Shell.SetAutostart(autostartItem.Checked);
        menu.Items.Add(autostartItem);
        updateItem = new ToolStripMenuItem("Check for updates", null, (_, _) => _ = CheckForUpdate(true)) { Enabled = Updater.CanSelfUpdate };
        menu.Items.Add(updateItem);
        menu.Items.Add("Open data folder", null, (_, _) => Process.Start("explorer.exe", Program.DataDir));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => { tray.Visible = false; Application.Exit(); });
        menu.Opening += (_, _) => autostartItem.Checked = Shell.Autostart;
        tray.Icon = MakeIcon();
        tray.Text = "ClipVault";
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowPopup(); };
        tray.BalloonTipClicked += (_, _) => { if (updateVersion != null) Process.Start(new ProcessStartInfo(Updater.ReleasesPage) { UseShellExecute = true }); };
        tray.Visible = !Program.Headless;

        // First check soon after start (CLIPVAULT_CHECK_SECONDS for tests), then every minute is cheap:
        // GitHub is only asked when the last check is older than three hours.
        if (int.TryParse(Environment.GetEnvironmentVariable("CLIPVAULT_CHECK_SECONDS"), out int first) && first > 0) updateTimer.Interval = first * 1000;
        updateTimer.Tick += (_, _) => UpdateTick();
        updateTimer.Start();
        store.Query("warmup", 0, 1); // JIT the database path before the first copy arrives
        popup.Prepare();
        Program.Log($"started {Updater.CurrentText} from {Environment.ProcessPath}");
        // The previous exe is kept until this version has run fine for a minute.
        var cleanup = new System.Windows.Forms.Timer { Interval = 60_000 };
        cleanup.Tick += (_, _) => { cleanup.Stop(); Updater.Cleanup(); };
        cleanup.Start();
    }

    public void Notify(string title, string text) => tray.ShowBalloonTip(5000, title, text, ToolTipIcon.None);

    public void AnnounceUpdate(string from)
    {
        updateVersion = Updater.CurrentText;
        Notify($"ClipVault updated to {Updater.CurrentText}", $"Was {from}. Click to see what changed.");
    }

    static Icon MakeIcon()
    {
        try
        {
            var ico = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            if (ico != null && !File.Exists(Path.ChangeExtension(Environment.ProcessPath!, ".dll"))) return new Icon(ico, SystemInformation.SmallIconSize);
        }
        catch { }
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var body = Theme.Round(new Rectangle(5, 4, 22, 26), 4);
            using var fill = new SolidBrush(Color.FromArgb(96, 150, 255));
            g.FillPath(fill, body);
            g.FillRectangle(Brushes.White, 11, 1, 10, 6);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    void TogglePopup() { if (popup.IsOpen) popup.BeginClose(); else ShowPopup(); }

    void ShowPopup()
    {
        var fg = Native.GetForegroundWindow();
        if (fg != popup.Handle) prevWindow = fg;
        popup.Footer = updateReady ? $"v{Updater.CurrentText} · update {updateVersion} on next idle" : $"v{Updater.CurrentText}";
        popup.ShowAt(Native.CaretPoint() ?? Cursor.Position);
        if (hooks != null) hooks.PopupBounds = popup.Bounds;
    }

    protected override void WndProc(ref Message m)
    {
        // Sources that publish through OLE (delayed rendering + flush) need the clipboard free for a
        // moment after the notification; reading at once blocks both sides for ~100 ms. Wait briefly.
        if (m.Msg == Native.WM_CLIPBOARDUPDATE)
        {
            lastClipboard = Environment.TickCount64;
            retryTimer.Stop();
            debounce.Stop(); debounce.Start();
        }
        base.WndProc(ref m);
    }

    void CaptureClipboard()
    {
        uint seq = Native.GetClipboardSequenceNumber();
        if (paused || seq == ownSeq) return;
        Captured c;
        try { c = ClipReader.Read(Handle); }
        catch (Exception e) { Program.Log("capture: " + e); return; }
        if (c.Skip) return;

        bool changed = false;
        try
        {
            if (c.Files != null) { store.AddFiles(c.Files); changed = true; }
            if (c.Text != null) { store.AddText(c.Text); changed = true; }
            if (c.Png != null || c.Image != null) { AddImage(c.Png, c.Image); }
        }
        catch (Exception e) { Program.Log("store: " + e); }

        // An advertised image that could not be read yet (large screenshots render late), or a
        // clipboard another program kept locked: look again a few times while it is still current.
        bool imageMissing = c.ImageOffered && c.Png == null && c.Image == null;
        if ((imageMissing || c.Note == "clipboard stayed locked by another program") && retries < RetryDelays.Length)
        {
            retrySeq = seq;
            retryTimer.Interval = RetryDelays[retries++];
            retryTimer.Start();
        }
        else if (c.Note != null && (imageMissing || c.Text == null && c.Files == null))
            Program.Log($"capture seq={seq}: {c.Note} (after {retries} retries)");
        if (changed && popup.Visible) popup.Refill();
    }

    // Encoding and thumbnailing run off the UI thread; only the insert comes back.
    void AddImage(byte[]? png, Bitmap? bmp)
    {
        Task.Run(() =>
        {
            try
            {
                if (png == null)
                {
                    using var ms = new MemoryStream();
                    bmp!.Save(ms, ImageFormat.Png);
                    png = ms.ToArray();
                }
                else
                {
                    using var ms = new MemoryStream(png);
                    using var img = Image.FromStream(ms);
                    bmp = new Bitmap(img);
                }
                string hash = Store.Hash(png);
                string file = hash[..24] + ".png";
                string path = Path.Combine(store.ImageDir, file);
                if (!File.Exists(path))
                {
                    File.WriteAllBytes(path + ".tmp", png);
                    File.Move(path + ".tmp", path, true);
                }

                int w = bmp.Width, h = bmp.Height;
                double k = Math.Min(1.0, Math.Min(640.0 / w, 180.0 / h));
                using var thumb = new Bitmap(Math.Max(1, (int)(w * k)), Math.Max(1, (int)(h * k)));
                using (var g = Graphics.FromImage(thumb))
                {
                    // Checkerboard under transparent pixels, like image editors.
                    using var light = new SolidBrush(Color.FromArgb(70, 70, 70));
                    g.Clear(Color.FromArgb(52, 52, 52));
                    for (int y = 0; y < thumb.Height; y += 8)
                        for (int x = (y / 8 % 2) * 8; x < thumb.Width; x += 16) g.FillRectangle(light, x, y, 8, 8);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, 0, 0, thumb.Width, thumb.Height);
                }
                bmp.Dispose();
                using var ts = new MemoryStream();
                thumb.Save(ts, ImageFormat.Jpeg);
                byte[] thumbBytes = ts.ToArray();
                long size = png.Length;
                BeginInvoke(() =>
                {
                    try { store.AddImage(hash, file, w, h, thumbBytes, size); }
                    catch (Exception e) { Program.Log("store image: " + e); }
                    if (popup.Visible) popup.Refill();
                });
            }
            catch (Exception e) { Program.Log("image: " + e); }
        });
    }

    void Paste(Item it)
    {
        try
        {
            if (it.Kind == 1)
            {
                var path = store.GetImagePath(it.Id);
                if (path == null || !File.Exists(path)) { Program.Log($"paste: image file missing for item {it.Id}"); return; }
                byte[] png = File.ReadAllBytes(path);
                using var ms = new MemoryStream(png);
                using var img = Image.FromStream(ms);
                var data = new DataObject();
                data.SetData(DataFormats.Bitmap, true, new Bitmap(img));
                data.SetData("PNG", false, new MemoryStream(png));
                Retry(() => Clipboard.SetDataObject(data, true));
            }
            else
            {
                string? text = store.GetText(it.Id);
                if (string.IsNullOrEmpty(text)) return;
                if (it.Kind == 2)
                {
                    var files = new System.Collections.Specialized.StringCollection();
                    files.AddRange(text.Split('\n'));
                    Retry(() => Clipboard.SetFileDropList(files));
                }
                else Retry(() => Clipboard.SetText(text, TextDataFormat.UnicodeText));
            }
            ownSeq = Native.GetClipboardSequenceNumber();
            store.Touch(it.Id);
            popup.BeginClose();
            if (prevWindow != IntPtr.Zero && Native.IsWindow(prevWindow)) Native.SetForegroundWindow(prevWindow);
            pasteTimer.Start();
        }
        catch (Exception e) { Program.Log("paste: " + e); }
    }

    static void Retry(Action f)
    {
        for (int i = 0; ; i++)
        {
            try { f(); return; }
            catch (ExternalException) when (i < 10) { Thread.Sleep(20); }
        }
    }

    // ---- updates ----

    void UpdateTick()
    {
        if (updateReady)
        {
            // Restart only when nobody is using it: popup closed, no copy and no input for a few seconds.
            if (!popup.Visible && Environment.TickCount64 - lastClipboard > 5000 && (Native.IdleMs() > 3000 || Program.Headless)) RestartForUpdate();
            else updateTimer.Interval = 2000;
            return;
        }
        updateTimer.Interval = 60_000;
        if (Updater.DueForCheck(TimeSpan.FromHours(3))) _ = CheckForUpdate(false);
    }

    async Task CheckForUpdate(bool manual)
    {
        if (updating) return;
        if (!Updater.CanSelfUpdate) { if (manual) Notify("ClipVault", "This copy cannot update itself (development build)."); return; }
        updating = true;
        updateItem.Text = "Checking for updates…";
        try
        {
            var info = await Updater.Check();
            if (info == null || info.Version.ToString() == Shell.SkippedVersion)
            {
                Updater.MarkChecked("up to date");
                if (manual) Notify("ClipVault", $"You have the latest version ({Updater.CurrentText}).");
                return;
            }
            updateItem.Text = $"Downloading {info.Version}…";
            await Updater.Apply(info);
            Updater.MarkChecked("installed " + info.Version);
            Program.Log($"update: {info.Version} downloaded, restarting when idle");
            updateVersion = info.Version.ToString();
            updateReady = true;
            updateTimer.Interval = 2000; // start watching for an idle moment right away
            if (manual) RestartForUpdate();
        }
        catch (Exception e)
        {
            Updater.MarkChecked("failed");
            Program.Log("update: " + e.Message);
            if (manual) Notify("ClipVault", "Update failed: " + e.Message);
        }
        finally
        {
            updating = false;
            updateItem.Text = updateReady ? $"Restart to update to {updateVersion}" : "Check for updates";
        }
    }

    void RestartForUpdate()
    {
        Program.Log("update: restarting into the new version");
        tray.Visible = false;
        Updater.Restart("update");
        Application.Exit();
    }

    protected override void Dispose(bool disposing)
    {
        hooks?.Dispose();
        if (IsHandleCreated) Native.RemoveClipboardFormatListener(Handle);
        tray.Dispose();
        store.Dispose();
        base.Dispose(disposing);
    }
}
