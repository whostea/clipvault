using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace ClipVault;

/// <summary>
/// Fills a data folder with made-up history for screenshots, so no real clipboard content is ever shown.
/// Usage: set CLIPVAULT_DATA to an empty folder, run "ClipVault.exe --demo", then "--shot out.png".
/// </summary>
internal static class Demo
{
    public static void Fill(string dir)
    {
        using var s = new Store(dir);
        void Img(int w, int h, Color a, Color b, string label)
        {
            using var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var br = new LinearGradientBrush(new Rectangle(0, 0, w, h), a, b, 35f);
                g.FillRectangle(br, 0, 0, w, h);
                using var f = new Font("Segoe UI Semibold", h / 9f);
                g.DrawString(label, f, Brushes.White, w / 14f, h / 2.6f);
            }
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            byte[] png = ms.ToArray();
            string hash = Store.Hash(png), file = hash[..24] + ".png";
            File.WriteAllBytes(Path.Combine(s.ImageDir, file), png);
            using var thumb = new Bitmap(bmp, (int)(w * Math.Min(1.0, 180.0 / h)), Math.Min(h, 180));
            using var ts = new MemoryStream();
            thumb.Save(ts, ImageFormat.Jpeg);
            s.AddImage(hash, file, w, h, ts.ToArray(), png.Length);
            Thread.Sleep(5);
        }
        void Txt(string t) { s.AddText(t); Thread.Sleep(5); }

        Txt("git commit -m \"Fix image capture when the source offers text too\"");
        Img(1600, 900, Color.FromArgb(40, 70, 160), Color.FromArgb(150, 60, 170), "Screenshot");
        Txt("SELECT id, title FROM posts WHERE published = 1 ORDER BY created_at DESC LIMIT 20;");
        s.AddFiles(new[] { @"C:\Projects\demo\assets\logo.svg", @"C:\Projects\demo\assets\banner.png" });
        Txt("https://github.com/whostea/clipvault/releases");
        Img(1200, 800, Color.FromArgb(20, 120, 110), Color.FromArgb(30, 60, 90), "Diagram");
        Txt("Meeting notes\n- ship 0.2 on Friday\n- check the installer on a clean machine\n- write the changelog");
        Txt("The quick brown fox jumps over the lazy dog. Pack my box with five dozen liquor jugs.");
        var pin = s.Query("ship 0.2", 0, 1);
        if (pin.Count > 0) s.TogglePin(pin[0].Id);
    }
}
