using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace ClipVault;

/// <summary>What one clipboard change turned into. Several parts can come from one copy.</summary>
internal sealed class Captured
{
    public string? Text;
    public string[]? Files;
    public byte[]? Png;          // ready-made PNG from the source
    public Bitmap? Image;        // decoded DIB, encoded to PNG off the UI thread
    public bool ImageOffered;    // the source advertised an image format
    public bool Skip;            // the source asked not to be recorded
    public string? Note;         // why something was dropped, for the log
}

/// <summary>Turns the raw clipboard into history parts. Never touches OLE.</summary>
internal static class ClipReader
{
    static readonly uint FmtPng = Native.RegisterClipboardFormat("PNG");
    static readonly uint FmtImagePng = Native.RegisterClipboardFormat("image/png");
    static readonly uint FmtExclude = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    static readonly uint FmtCanInclude = Native.RegisterClipboardFormat("CanIncludeInClipboardHistory");
    static readonly uint FmtSpreadsheet = Native.RegisterClipboardFormat("XML Spreadsheet");
    static readonly uint FmtCsv = Native.RegisterClipboardFormat("Csv");

    public static Captured Read(IntPtr owner)
    {
        var c = new Captured();
        var snap = Native.Read(owner, FmtExclude, FmtCanInclude, Native.CF_UNICODETEXT, Native.CF_HDROP, FmtPng, FmtImagePng, Native.CF_DIBV5, Native.CF_DIB);
        if (!snap.Opened) { c.Note = "clipboard stayed locked by another program"; return c; }

        // Password managers and private browser windows mark secrets; the stock history honors this too.
        if (snap.Offers(FmtExclude)) { c.Skip = true; c.Note = "source asked to be excluded"; return c; }
        if (snap.Get(FmtCanInclude) is { Length: >= 4 } flag && BitConverter.ToInt32(flag, 0) == 0)
        { c.Skip = true; c.Note = "source set CanIncludeInClipboardHistory=0"; return c; }

        if (snap.Get(Native.CF_UNICODETEXT) is { } t)
        {
            string s = Encoding.Unicode.GetString(t);
            int z = s.IndexOf('\0');
            if (z >= 0) s = s[..z];
            if (!string.IsNullOrWhiteSpace(s)) c.Text = s;
        }
        if (snap.Get(Native.CF_HDROP) is { } drop) c.Files = ParseDrop(drop);

        // A copied spreadsheet range also offers a picture of the cells; the text is the useful part.
        bool table = snap.Offers(FmtSpreadsheet) || snap.Offers(FmtCsv);
        c.ImageOffered = !table && (snap.Offers(FmtPng) || snap.Offers(FmtImagePng) || snap.Offers(Native.CF_DIBV5)
                                    || snap.Offers(Native.CF_DIB) || snap.Offers(Native.CF_BITMAP));
        if (c.ImageOffered)
        {
            var png = snap.Get(FmtPng) ?? snap.Get(FmtImagePng);
            if (png != null && IsPng(png)) c.Png = png;
            else
            {
                c.Image = DecodeDib(snap.Get(Native.CF_DIBV5)) ?? DecodeDib(snap.Get(Native.CF_DIB));
                if (c.Image == null) c.Note = "image offered but not readable yet; formats: " + Native.Names(snap.Offered);
            }
        }
        if (c.Text == null && c.Files == null && !c.ImageOffered && snap.Offered.Count > 0)
            c.Note = "nothing storable; formats: " + Native.Names(snap.Offered);
        return c;
    }

    static bool IsPng(byte[] b) => b.Length > 8 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G';

    static string[]? ParseDrop(byte[] b)
    {
        // DROPFILES: DWORD pFiles; POINT pt; BOOL fNC; BOOL fWide; then a double-NUL-terminated list.
        if (b.Length < 20) return null;
        int off = BitConverter.ToInt32(b, 0);
        bool wide = BitConverter.ToInt32(b, 16) != 0;
        if (off < 20 || off >= b.Length) return null;
        string all = wide ? Encoding.Unicode.GetString(b, off, b.Length - off) : Encoding.Default.GetString(b, off, b.Length - off);
        int end = all.IndexOf("\0\0", StringComparison.Ordinal);
        if (end >= 0) all = all[..end];
        var files = all.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return files.Length > 0 ? files : null;
    }

    /// <summary>
    /// CF_DIB / CF_DIBV5 to a bitmap. 32-bit images keep their alpha channel when it is actually used
    /// (GDI+ would drop it); everything else goes through GDI+ as a .bmp file.
    /// </summary>
    public static Bitmap? DecodeDib(byte[]? dib)
    {
        if (dib == null || dib.Length < 40) return null;
        try
        {
            int hdr = BitConverter.ToInt32(dib, 0);
            int w = BitConverter.ToInt32(dib, 4), h = BitConverter.ToInt32(dib, 8);
            int bpp = BitConverter.ToUInt16(dib, 14), comp = BitConverter.ToInt32(dib, 16);
            int used = BitConverter.ToInt32(dib, 32);
            if (hdr < 40 || hdr > dib.Length || w <= 0 || h == 0 || w > 65535 || Math.Abs(h) > 65535) return null;
            int masks = hdr == 40 && (comp == 3 || comp == 6) ? (comp == 3 ? 12 : 16) : 0;
            int palette = bpp <= 8 ? (used > 0 ? used : 1 << bpp) * 4 : used * 4;
            int bits = hdr + masks + palette;

            if (bpp == 32 && (comp == 0 || comp == 3))
            {
                int ah = Math.Abs(h), stride = w * 4;
                if (bits + (long)stride * ah > dib.Length) return null;
                var bmp = new Bitmap(w, ah, PixelFormat.Format32bppArgb);
                var bd = bmp.LockBits(new Rectangle(0, 0, w, ah), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                bool anyAlpha = false;
                for (int y = 0; y < ah && !anyAlpha; y++)
                    for (int x = 3; x < stride; x += 4)
                        if (dib[bits + y * stride + x] != 0) { anyAlpha = true; break; }
                var row = new byte[stride];
                for (int y = 0; y < ah; y++)
                {
                    int src = bits + (h > 0 ? ah - 1 - y : y) * stride; // positive height = bottom-up
                    Buffer.BlockCopy(dib, src, row, 0, stride);
                    if (!anyAlpha) for (int x = 3; x < stride; x += 4) row[x] = 255;
                    Marshal.Copy(row, 0, bd.Scan0 + y * bd.Stride, stride);
                }
                bmp.UnlockBits(bd);
                return bmp;
            }

            // Wrap in a BITMAPFILEHEADER and let GDI+ handle 1/4/8/16/24-bit and RLE.
            var file = new byte[14 + dib.Length];
            file[0] = (byte)'B'; file[1] = (byte)'M';
            BitConverter.GetBytes(file.Length).CopyTo(file, 2);
            BitConverter.GetBytes(14 + bits).CopyTo(file, 10);
            Buffer.BlockCopy(dib, 0, file, 14, dib.Length);
            using var ms = new MemoryStream(file);
            using var img = System.Drawing.Image.FromStream(ms);
            return new Bitmap(img);
        }
        catch { return null; }
    }
}
