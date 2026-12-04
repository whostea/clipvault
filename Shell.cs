using System.Diagnostics;
using Microsoft.Win32;

namespace ClipVault;

/// <summary>Autostart, the skipped-update marker and uninstall. Everything is per user (HKCU).</summary>
internal static class Shell
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClipVault";
    static string Exe => Environment.ProcessPath!;

    public static bool Autostart
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue("ClipVault") is string v && v.Contains(Exe, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void SetAutostart(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue("ClipVault", $"\"{Exe}\"");
            else k.DeleteValue("ClipVault", false);
        }
        catch (Exception e) { Program.Log("autostart: " + e.Message); }
    }

    static string SkipFile => Path.Combine(Program.DataDir, "update-skip.txt");

    /// <summary>A release that failed to start here; the updater does not install it again.</summary>
    public static string? SkippedVersion
    {
        get { try { return File.Exists(SkipFile) ? File.ReadAllText(SkipFile).Trim() : null; } catch { return null; } }
        set { try { File.WriteAllText(SkipFile, value ?? ""); } catch { } }
    }

    public static bool IsInstalled => Path.GetDirectoryName(Exe)!.EndsWith(@"\Programs\ClipVault", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// "ClipVault.exe --uninstall", registered by the installer: stops the running copy, removes autostart,
    /// shortcuts, the uninstall entry and the install folder. The history is removed only if the user says so.
    /// </summary>
    public static void Uninstall()
    {
        Program.SignalQuit();
        bool wipe = MessageBox.Show("Also delete your clipboard history?\n\n" + Program.DataDir,
            "Uninstall ClipVault", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k?.GetValue("ClipVault") is string v && v.Contains(@"\Programs\ClipVault", StringComparison.OrdinalIgnoreCase)) k.DeleteValue("ClipVault", false);
        }
        catch { }
        try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ClipVault.lnk")); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        Thread.Sleep(1500); // let the running copy close its database
        if (wipe) try { Directory.Delete(Program.DataDir, true); } catch { }
        // Only ever remove the folder the installer creates, never an arbitrary one a portable copy sits in.
        if (!IsInstalled) return;
        string dir = Path.GetDirectoryName(Exe)!;
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{dir}\"")
        { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
    }
}
