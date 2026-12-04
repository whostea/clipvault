using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace ClipVault;

/// <summary>
/// Self-update from GitHub releases. ClipVault lives in the tray for days, so it checks on its own every
/// few hours, downloads in the background, swaps the exe (a running exe can be renamed) and restarts
/// quietly the next time nobody is using it. The new version proves it can start; if it cannot, the
/// previous exe is put back.
/// </summary>
internal static class Updater
{
    public const string Repo = "whostea/clipvault";
    public static string ReleasesPage => $"https://github.com/{Repo}/releases";
    public sealed record Info(Version Version, string? Url, string? Sha256, string? GzUrl, string? Notes);

    public static Version Current
    {
        get { var v = Assembly.GetExecutingAssembly().GetName().Version!; return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }
    }
    public static string CurrentText => $"{Current.Major}.{Current.Minor}.{Current.Build}";

    static string Exe => Environment.ProcessPath!;
    public static string OldExe => Exe + ".old";
    /// <summary>Only a published single-file exe replaces itself; a dev build (ClipVault.dll next to it) must not.</summary>
    public static bool CanSelfUpdate => !File.Exists(Path.ChangeExtension(Exe, ".dll")) && Environment.GetEnvironmentVariable("CLIPVAULT_NOUPDATE") != "1";

    static HttpClient Http()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("ClipVault-Updater");
        return h;
    }

    /// <summary>Returns the newer release, or null when up to date.</summary>
    public static async Task<Info?> Check(Version? current = null)
    {
        using var h = Http();
        using var doc = JsonDocument.Parse(await h.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
        var root = doc.RootElement;
        if (!Version.TryParse(root.GetProperty("tag_name").GetString()!.TrimStart('v'), out var ver) || ver <= (current ?? Current)) return null;
        string? url = null, sha = null, gz = null;
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            string name = a.GetProperty("name").GetString() ?? "";
            if (name == "ClipVault.exe.gz") { gz = a.GetProperty("browser_download_url").GetString(); continue; }
            if (name != "ClipVault.exe") continue;
            url = a.GetProperty("browser_download_url").GetString();
            if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String && d.GetString()!.StartsWith("sha256:")) sha = d.GetString()![7..];
        }
        string? notes = root.TryGetProperty("body", out var b) ? b.GetString() : null;
        return new Info(ver, url, sha, gz, notes);
    }

    const int Piece = 512 * 1024, Workers = 8;

    /// <summary>
    /// GitHub's download servers can be very slow on a single connection while another connection to the
    /// same file is fast, so the file is fetched in small ranges by several connections at once. A range
    /// that stalls is abandoned and fetched again, so one slow server never holds it up.
    /// </summary>
    static async Task<byte[]> Fetch(string url, CancellationToken ct)
    {
        using var h = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = Workers * 2, PooledConnectionLifetime = TimeSpan.FromSeconds(20) }) { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("ClipVault-Updater");
        long len; string real;
        using (var head = new HttpRequestMessage(HttpMethod.Get, url))
        {
            head.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var r = await h.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            r.EnsureSuccessStatusCode();
            len = r.Content.Headers.ContentRange?.Length ?? r.Content.Headers.ContentLength ?? 0;
            real = r.RequestMessage?.RequestUri?.ToString() ?? url;
        }
        if (len <= 0) throw new Exception("server did not report the file size");
        var data = new byte[len];
        int pieces = (int)((len + Piece - 1) / Piece), next = 0, finished = 0;
        var done = new int[pieces];
        using var all = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task<bool> One(int i)
        {
            long a = (long)i * Piece, b = Math.Min(len, a + Piece) - 1;
            using var req = new HttpRequestMessage(HttpMethod.Get, real);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(a, b);
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(all.Token);
            stall.CancelAfter(TimeSpan.FromSeconds(12));
            long got = 0;
            try
            {
                using var r = await h.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                if ((int)r.StatusCode != 206) return false;
                using var s = await r.Content.ReadAsStreamAsync(stall.Token);
                var buf = new byte[64 * 1024];
                while (a + got <= b)
                {
                    int n = await s.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, b - a - got + 1)), stall.Token);
                    if (n <= 0) break;
                    Buffer.BlockCopy(buf, 0, data, (int)(a + got), n);
                    got += n;
                    stall.CancelAfter(TimeSpan.FromSeconds(8)); // fine while bytes keep coming
                }
                if (a + got == b + 1)
                {
                    if (Interlocked.Exchange(ref done[i], 1) == 0 && Interlocked.Increment(ref finished) == pieces) all.Cancel();
                    return true;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            catch (IOException) { }
            return false;
        }

        async Task Worker()
        {
            while (true)
            {
                int i = Interlocked.Increment(ref next) - 1;
                if (i >= pieces)
                {
                    // Nothing new left: help with a piece another worker is still stuck on.
                    int open = Array.FindIndex(done, d => Volatile.Read(ref d) == 0);
                    if (open < 0) return;
                    i = open;
                }
                for (int tries = 0; Volatile.Read(ref done[i]) == 0; tries++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (all.IsCancellationRequested) return;
                    if (await One(i)) break;
                    if (tries > 20) throw new Exception("download keeps failing");
                    await Task.Delay(Math.Min(4000, 250 << Math.Min(tries, 4)), ct);
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Task.Run(Worker, ct)));
        if (finished != pieces) throw new Exception("download incomplete");
        return data;
    }

    /// <summary>Downloads the new exe (compressed when the release has it), verifies it and swaps it in.</summary>
    public static Task Apply(Info info, CancellationToken ct = default)
    {
        if (!CanSelfUpdate) throw new Exception("this build cannot update itself");
        return ApplyTo(Exe, info, ct);
    }

    /// <summary>Replaces <paramref name="exe"/> with the release; the old file stays as .old.</summary>
    public static async Task ApplyTo(string exe, Info info, CancellationToken ct = default)
    {
        if (info.Url == null) throw new Exception("the release has no ClipVault.exe");
        string tmp = exe + ".new", old = exe + ".old";
        byte[] data;
        if (info.GzUrl != null)
        {
            try
            {
                var packed = await Fetch(info.GzUrl, ct);
                using var gz = new System.IO.Compression.GZipStream(new MemoryStream(packed), System.IO.Compression.CompressionMode.Decompress);
                using var ms = new MemoryStream();
                await gz.CopyToAsync(ms, ct);
                data = ms.ToArray();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Program.Log("update: .gz failed, falling back to the plain exe: " + e.Message);
                data = await Fetch(info.Url, ct);
            }
        }
        else data = await Fetch(info.Url, ct);
        if (data.Length < 1024 || data[0] != 'M' || data[1] != 'Z') throw new Exception("downloaded file is not an executable");
        if (info.Sha256 != null && !Convert.ToHexString(SHA256.HashData(data)).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new Exception("checksum mismatch");
        await File.WriteAllBytesAsync(tmp, data, ct);
        File.Move(exe, old, true);
        try { File.Move(tmp, exe); }
        catch { File.Move(old, exe); throw; }
    }

    /// <summary>Start the (new) exe and leave. It waits for this process to release the single-instance lock.</summary>
    public static void Restart(string reason)
    {
        var psi = new ProcessStartInfo(Exe) { UseShellExecute = false };
        psi.ArgumentList.Add("--restarted");
        psi.ArgumentList.Add(reason);
        psi.ArgumentList.Add(CurrentText);
        Process.Start(psi);
    }

    /// <summary>
    /// Called by a freshly updated exe that failed to start: put the previous exe back and run it.
    /// </summary>
    public static void RollBack(Exception why)
    {
        Program.Log("update: new version failed to start, rolling back: " + why);
        Shell.SkippedVersion = CurrentText; // do not fetch the same broken release again
        try
        {
            if (!File.Exists(OldExe)) return;
            File.Move(Exe, Exe + ".bad", true);
            File.Move(OldExe, Exe);
            Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = false, ArgumentList = { "--rolledback" } });
        }
        catch (Exception e) { Program.Log("update: rollback failed: " + e); }
    }

    /// <summary>Remove leftovers of an update once the new version has run fine for a while.</summary>
    public static void Cleanup()
    {
        foreach (var f in new[] { OldExe, Exe + ".new", Exe + ".bad" })
            try { File.Delete(f); } catch { }
    }

    static string Stamp => Path.Combine(Program.DataDir, "update-check.txt");

    public static bool DueForCheck(TimeSpan every)
    {
        if (!CanSelfUpdate) return false;
        try { return !File.Exists(Stamp) || DateTime.UtcNow - File.GetLastWriteTimeUtc(Stamp) > every; }
        catch { return true; }
    }

    public static void MarkChecked(string result)
    {
        try { File.WriteAllText(Stamp, $"{DateTime.UtcNow:o} {result}"); } catch { }
    }
}
