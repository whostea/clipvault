using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ClipVaultSetup;

/// <summary>
/// Per-user installer (no admin rights): copies ClipVault.exe into %LOCALAPPDATA%\Programs\ClipVault,
/// starts it with Windows, adds a Start menu shortcut and an uninstall entry. The app updates itself
/// afterwards. Silent mode: ClipVaultSetup.exe /S [/D=dir] [/noautostart] [/noshortcuts] [/noreg] [/norun]
/// </summary>
static class Program
{
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClipVault";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly Color Bg = Color.FromArgb(32, 32, 32), Text = Color.FromArgb(240, 240, 240), Dim = Color.FromArgb(150, 150, 150), Accent = Color.FromArgb(96, 160, 255);

    static string Version
    {
        get { var v = Assembly.GetExecutingAssembly().GetName().Version; return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}"; }
    }

    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ClipVault");
        bool silent = false, shortcuts = true, reg = true, autostart = true, run = true;
        foreach (string a in args)
        {
            if (a.Equals("/S", StringComparison.OrdinalIgnoreCase)) silent = true;
            else if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase)) dir = a[3..].Trim('"');
            else if (a.Equals("/noshortcuts", StringComparison.OrdinalIgnoreCase)) shortcuts = false;
            else if (a.Equals("/noreg", StringComparison.OrdinalIgnoreCase)) reg = false;
            else if (a.Equals("/noautostart", StringComparison.OrdinalIgnoreCase)) autostart = false;
            else if (a.Equals("/norun", StringComparison.OrdinalIgnoreCase)) run = false;
        }
        if (silent)
        {
            try { Install(dir, shortcuts, reg, autostart); if (run) Launch(dir); return 0; }
            catch (Exception e) { File.WriteAllText(Path.Combine(Path.GetTempPath(), "ClipVaultSetup.log"), e.ToString()); return 1; }
        }
        string shot = args.FirstOrDefault(a => a.StartsWith("/shot=", StringComparison.OrdinalIgnoreCase));
        if (shot != null)
        {
            using var f = new SetupForm(dir) { StartPosition = FormStartPosition.Manual, Location = new Point(-5000, -5000), ShowInTaskbar = false };
            f.Show(); Application.DoEvents();
            using var bmp = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(bmp, new Rectangle(Point.Empty, f.Size));
            bmp.Save(shot[6..].Trim('"'));
            return 0;
        }
        Application.Run(new SetupForm(dir));
        return 0;
    }

    /// <summary>Asks every running ClipVault to exit (it listens for a named event), then makes sure.</summary>
    static void StopRunning()
    {
        try { if (EventWaitHandle.TryOpenExisting("ClipVault.Quit", out var e)) { e.Set(); e.Dispose(); } } catch { }
        var deadline = DateTime.UtcNow.AddSeconds(6);
        foreach (var p in Process.GetProcessesByName("ClipVault"))
        {
            try
            {
                int left = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (!p.WaitForExit(left)) { p.Kill(); p.WaitForExit(3000); }
            }
            catch { }
        }
    }

    public static void Install(string dir, bool startMenu, bool reg, bool autostart)
    {
        StopRunning();
        Directory.CreateDirectory(dir);
        string exe = Path.Combine(dir, "ClipVault.exe");
        if (File.Exists(exe)) File.Move(exe, exe + ".old", true);
        using (var src = Assembly.GetExecutingAssembly().GetManifestResourceStream("ClipVault.exe"))
        using (var dst = File.Create(exe))
            src.CopyTo(dst);

        MigrateLegacy();
        if (autostart)
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.SetValue("ClipVault", $"\"{exe}\"");
        if (startMenu) Shortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ClipVault.lnk"), exe);
        if (!reg) return;
        using var u = Registry.CurrentUser.CreateSubKey(UninstallKey);
        u.SetValue("DisplayName", "ClipVault");
        u.SetValue("DisplayVersion", Version);
        u.SetValue("Publisher", "whostea");
        u.SetValue("DisplayIcon", exe);
        u.SetValue("InstallLocation", dir);
        u.SetValue("UninstallString", $"\"{exe}\" --uninstall");
        u.SetValue("URLInfoAbout", "https://github.com/whostea/clipvault");
        u.SetValue("NoModify", 1, RegistryValueKind.DWord);
        u.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        u.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
    }

    /// <summary>
    /// Early builds ran from any folder, kept history in "data" next to the exe and started from a shortcut
    /// in the Startup folder. Move that history to %LOCALAPPDATA%\ClipVault and drop the old shortcut.
    /// </summary>
    static void MigrateLegacy()
    {
        string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "ClipVault.lnk");
        if (!File.Exists(lnk)) return;
        try
        {
            dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            string target = sh.CreateShortcut(lnk).TargetPath;
            string legacy = Path.Combine(Path.GetDirectoryName(target) ?? "", "data");
            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipVault");
            if (File.Exists(Path.Combine(legacy, "history.db")) && !File.Exists(Path.Combine(data, "history.db")))
            {
                Directory.CreateDirectory(data);
                foreach (var f in Directory.GetFiles(legacy)) File.Move(f, Path.Combine(data, Path.GetFileName(f)), true);
                foreach (var d in Directory.GetDirectories(legacy)) Directory.Move(d, Path.Combine(data, Path.GetFileName(d)));
            }
            File.Delete(lnk);
        }
        catch { }
    }

    static void Shortcut(string lnk, string target)
    {
        dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic s = sh.CreateShortcut(lnk);
        s.TargetPath = target;
        s.WorkingDirectory = Path.GetDirectoryName(target);
        s.Description = "Unlimited clipboard history (Win+V)";
        s.Save();
    }

    public static void Launch(string dir) => Process.Start(new ProcessStartInfo(Path.Combine(dir, "ClipVault.exe")) { UseShellExecute = true });

    sealed class SetupForm : Form
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        public SetupForm(string dir)
        {
            float s = DeviceDpi / 96f;
            base.Text = "ClipVault Setup"; BackColor = Bg; ForeColor = Program.Text; Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen; AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size((int)(460 * s), (int)(270 * s));
            try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
            int x = (int)(24 * s);
            Controls.Add(new Label { Text = "ClipVault " + Version, Font = new Font("Segoe UI Semibold", 16f), AutoSize = true, Location = new Point(x, (int)(20 * s)) });
            Controls.Add(new Label
            {
                Text = "Unlimited clipboard history on Win+V. Installs for the current user into\n" + dir,
                ForeColor = Dim, AutoSize = true, Location = new Point(x, (int)(62 * s)),
            });
            var auto = new CheckBox { Text = "Start with Windows", Checked = true, AutoSize = true, Location = new Point(x, (int)(118 * s)) };
            var menu = new CheckBox { Text = "Start menu shortcut", Checked = true, AutoSize = true, Location = new Point(x, (int)(144 * s)) };
            var run = new CheckBox { Text = "Run ClipVault when done", Checked = true, AutoSize = true, Location = new Point(x, (int)(170 * s)) };
            Controls.Add(auto); Controls.Add(menu); Controls.Add(run);
            var go = new Button { Text = "Install", FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.FromArgb(12, 14, 18), Size = new Size((int)(120 * s), (int)(34 * s)) };
            go.FlatAppearance.BorderSize = 0;
            go.Location = new Point(ClientSize.Width - go.Width - x, ClientSize.Height - go.Height - (int)(20 * s));
            Controls.Add(go);
            AcceptButton = go;
            go.Click += (_, _) =>
            {
                try
                {
                    UseWaitCursor = true;
                    Install(dir, menu.Checked, true, auto.Checked);
                    if (run.Checked) Launch(dir);
                    Close();
                }
                catch (Exception ex) { UseWaitCursor = false; MessageBox.Show(this, "Installation failed: " + ex.Message, "ClipVault Setup"); }
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int on = 1;
            DwmSetWindowAttribute(Handle, 20, ref on, 4);
        }
    }
}
