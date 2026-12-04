using System.Drawing.Imaging;
using System.Text;

namespace ClipVault;

/// <summary>
/// Checks the capture decoders on synthetic data without touching the real clipboard or history:
/// "ClipVault.exe --selftest report.txt".
/// </summary>
internal static class SelfTest
{
    public static int Run(string report)
    {
        var sb = new StringBuilder();
        int fails = 0;
        void Check(string name, bool ok, string detail = "")
        {
            sb.AppendLine($"{(ok ? "ok  " : "FAIL")}  {name} {detail}");
            if (!ok) fails++;
        }

        // 32-bit bottom-up DIB with real alpha: alpha must survive.
        var dib = Dib32(4, 3, bottomUp: true, (x, y) => (byte)(y == 0 ? 0x10 : 0xFF), x => 0x80);
        using (var b = ClipReader.DecodeDib(dib))
        {
            Check("dib32 alpha", b != null && b.Width == 4 && b.Height == 3 && b.GetPixel(0, 0).A == 0x10 && b.GetPixel(0, 2).A == 0xFF,
                b == null ? "null" : $"{b.GetPixel(0, 0)} {b.GetPixel(0, 2)}");
        }
        // 32-bit DIB whose alpha is all zero (most apps): must come out opaque, not invisible.
        dib = Dib32(5, 2, bottomUp: false, (x, y) => 0, x => (byte)(x * 40));
        using (var b = ClipReader.DecodeDib(dib))
            Check("dib32 no alpha -> opaque", b != null && b.GetPixel(2, 1).A == 255 && b.GetPixel(2, 1).B == 80, b == null ? "null" : b.GetPixel(2, 1).ToString());
        // 24-bit DIB goes through GDI+.
        using (var src = new Bitmap(7, 5, PixelFormat.Format24bppRgb))
        {
            src.SetPixel(3, 2, Color.FromArgb(10, 200, 30));
            using var ms = new MemoryStream();
            src.Save(ms, ImageFormat.Bmp);
            var bytes = ms.ToArray()[14..]; // strip BITMAPFILEHEADER -> CF_DIB
            using var b = ClipReader.DecodeDib(bytes);
            Check("dib24", b != null && b.Width == 7 && b.GetPixel(3, 2).G == 200, b == null ? "null" : b.GetPixel(3, 2).ToString());
        }
        Check("garbage dib -> null", ClipReader.DecodeDib(new byte[64]) == null);

        // History store round trip in a temp folder.
        string dir = Path.Combine(Path.GetTempPath(), "clipvault-selftest-" + Environment.ProcessId);
        try
        {
            using (var s = new Store(dir))
            {
                s.AddText("hello Привет");
                s.AddText("second");
                s.AddText("hello Привет"); // duplicate moves to the top, no new row
                var rows = s.Query("", 0, 10);
                Check("store dedupe", rows.Count == 2 && rows[0].Preview == "hello Привет", string.Join("|", rows.Select(r => r.Preview)));
                Check("search cyrillic case-insensitive", s.Query("привет", 0, 10).Count == 1);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }

        sb.AppendLine(fails == 0 ? "ALL OK" : $"{fails} FAILED");
        File.WriteAllText(report, sb.ToString());
        return fails == 0 ? 0 : 1;
    }

    static byte[] Dib32(int w, int h, bool bottomUp, Func<int, int, byte> alpha, Func<int, byte> blue)
    {
        var d = new byte[40 + w * h * 4];
        BitConverter.GetBytes(40).CopyTo(d, 0);
        BitConverter.GetBytes(w).CopyTo(d, 4);
        BitConverter.GetBytes(bottomUp ? h : -h).CopyTo(d, 8);
        BitConverter.GetBytes((ushort)1).CopyTo(d, 12);
        BitConverter.GetBytes((ushort)32).CopyTo(d, 14);
        for (int row = 0; row < h; row++)
        {
            int y = bottomUp ? h - 1 - row : row; // image row stored at this position
            for (int x = 0; x < w; x++)
            {
                int o = 40 + (row * w + x) * 4;
                d[o] = blue(x); d[o + 1] = 0; d[o + 2] = 0; d[o + 3] = alpha(x, y);
            }
        }
        return d;
    }
}
