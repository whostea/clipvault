using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ClipVault;

internal sealed class Item
{
    public long Id;
    public int Kind;            // 0 text, 1 image, 2 files
    public string Preview = "";
    public long Ts;
    public bool Pinned;
    public long Size;
    public byte[]? Thumb;
    public Bitmap? ThumbBmp;
    public int H, TextH;      // layout, filled by the list
}

// History database. All calls happen on the UI thread; one connection, WAL.
internal sealed class Store : IDisposable
{
    public readonly string Dir, ImageDir;
    readonly SqliteConnection db;
    string[] terms = Array.Empty<string>();

    public Store(string dir)
    {
        Dir = dir;
        ImageDir = Path.Combine(dir, "images");
        Directory.CreateDirectory(ImageDir);
        db = new SqliteConnection($"Data Source={Path.Combine(dir, "history.db")}");
        db.Open();
        Exec("PRAGMA journal_mode=WAL");
        Exec("PRAGMA synchronous=NORMAL");
        Exec(@"CREATE TABLE IF NOT EXISTS items(
                 id INTEGER PRIMARY KEY AUTOINCREMENT,
                 kind INTEGER NOT NULL,
                 text TEXT NOT NULL,
                 preview TEXT NOT NULL,
                 hash TEXT NOT NULL UNIQUE,
                 ts INTEGER NOT NULL,
                 pinned INTEGER NOT NULL DEFAULT 0,
                 thumb BLOB,
                 file TEXT,
                 size INTEGER NOT NULL DEFAULT 0)");
        Exec("CREATE INDEX IF NOT EXISTS items_order ON items(pinned DESC, ts DESC, id DESC)");
        // Case-insensitive match for any script (SQLite LIKE only folds ASCII).
        using (var c = Cmd("SELECT coalesce(max(ts), 0) FROM items")) lastTs = (long)c.ExecuteScalar()!;
        db.CreateFunction("matches", (string? t) =>
        {
            if (t == null) return false;
            foreach (var w in terms)
                if (!t.Contains(w, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        });
    }

    SqliteCommand Cmd(string sql, params object?[] args)
    {
        var c = db.CreateCommand();
        c.CommandText = sql;
        for (int i = 0; i < args.Length; i++) c.Parameters.AddWithValue("$p" + i, args[i] ?? DBNull.Value);
        return c;
    }

    void Exec(string sql, params object?[] args) { using var c = Cmd(sql, args); c.ExecuteNonQuery(); }

    long lastTs;

    // Strictly increasing, so the latest copy always sorts first even within one millisecond.
    long Now() => lastTs = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), lastTs + 1);
    public static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    static string MakePreview(string s)
    {
        var sb = new StringBuilder(420);
        bool space = false;
        foreach (char ch in s)
        {
            if (char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
            if (sb.Length >= 400) break;
        }
        return sb.ToString();
    }

    void Insert(int kind, string text, string preview, string hash, byte[]? thumb, string? file, long size) =>
        Exec(@"INSERT INTO items(kind,text,preview,hash,ts,thumb,file,size) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)
               ON CONFLICT(hash) DO UPDATE SET ts=excluded.ts",
             kind, text, preview, hash, Now(), thumb, file, size);

    public void AddText(string s) =>
        Insert(0, s, MakePreview(s), "T" + Hash(Encoding.UTF8.GetBytes(s)), null, null, s.Length);

    public void AddFiles(string[] files)
    {
        string joined = string.Join("\n", files);
        string preview = files.Length == 1 ? files[0] : $"{files.Length} files: " + string.Join(", ", files.Select(Path.GetFileName));
        Insert(2, joined, MakePreview(preview), "F" + Hash(Encoding.UTF8.GetBytes(joined)), null, null, files.Length);
    }

    public void AddImage(string hash, string file, int w, int h, byte[] thumb, long bytes)
    {
        string dims = $"{w}×{h}";
        Insert(1, dims, dims, "I" + hash, thumb, file, bytes);
    }

    public List<Item> Query(string search, int offset, int limit)
    {
        terms = search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string where = terms.Length > 0 ? "WHERE matches(text)" : "";
        using var c = Cmd($"SELECT id,kind,preview,ts,pinned,size,thumb FROM items {where} ORDER BY pinned DESC, ts DESC, id DESC LIMIT $p0 OFFSET $p1", limit, offset);
        using var r = c.ExecuteReader();
        var list = new List<Item>();
        while (r.Read())
            list.Add(new Item
            {
                Id = r.GetInt64(0), Kind = r.GetInt32(1), Preview = r.GetString(2), Ts = r.GetInt64(3),
                Pinned = r.GetInt32(4) != 0, Size = r.GetInt64(5), Thumb = r.IsDBNull(6) ? null : (byte[])r[6]
            });
        return list;
    }

    public long Count() { using var c = Cmd("SELECT count(*) FROM items"); return (long)c.ExecuteScalar()!; }

    public string? GetText(long id) { using var c = Cmd("SELECT text FROM items WHERE id=$p0", id); return c.ExecuteScalar() as string; }

    public string? GetImagePath(long id)
    {
        using var c = Cmd("SELECT file FROM items WHERE id=$p0", id);
        return c.ExecuteScalar() is string f ? Path.Combine(ImageDir, f) : null;
    }

    public void Touch(long id) => Exec("UPDATE items SET ts=$p0 WHERE id=$p1", Now(), id);
    public void TogglePin(long id) => Exec("UPDATE items SET pinned=1-pinned WHERE id=$p0", id);

    public void Delete(long id)
    {
        var path = GetImagePath(id);
        Exec("DELETE FROM items WHERE id=$p0", id);
        try { if (path != null) File.Delete(path); } catch { }
    }

    public void Dispose() => db.Dispose();
}
