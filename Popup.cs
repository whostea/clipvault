using System.Diagnostics;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace ClipVault;

// Colors follow the system: light/dark app theme and the accent color.
internal static class Theme
{
    public static bool Dark = true;
    public static string? Force; // "light" / "dark" for screenshots
    public static Color Bg, Card, CardHover, Stroke, Text, Dim, Accent;

    static Theme() => Refresh();

    public static void Refresh()
    {
        try
        {
            Dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int v ? v == 0 : false;
        }
        catch { Dark = true; }
        if (Force != null) Dark = Force == "dark";
        Color accent = Color.FromArgb(0, 120, 212);
        try
        {
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null) is int a)
                accent = Color.FromArgb(a & 0xFF, (a >> 8) & 0xFF, (a >> 16) & 0xFF); // stored as ABGR
        }
        catch { }
        if (Dark)
        {
            Bg = Color.FromArgb(32, 32, 32); Card = Color.FromArgb(44, 44, 44); CardHover = Color.FromArgb(56, 56, 56);
            Stroke = Color.FromArgb(58, 58, 58); Text = Color.FromArgb(255, 255, 255); Dim = Color.FromArgb(160, 160, 160);
            Accent = Mix(accent, Color.White, 0.4f);
        }
        else
        {
            Bg = Color.FromArgb(243, 243, 243); Card = Color.FromArgb(252, 252, 252); CardHover = Color.FromArgb(234, 234, 234);
            Stroke = Color.FromArgb(225, 225, 225); Text = Color.FromArgb(26, 26, 26); Dim = Color.FromArgb(96, 96, 96);
            Accent = accent;
        }
    }

    public static Color Mix(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    public static GraphicsPath Round(RectangleF r, float rad)
    {
        float d = rad * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

// Drives animations at the monitor refresh rate: a worker waits for each DWM frame and posts one
// step to the UI thread. It sleeps when nothing is moving.
internal sealed class Animator
{
    readonly Control target;
    readonly Func<double, bool> tick;
    readonly AutoResetEvent wake = new(false);
    volatile bool active;
    int pending;
    long last;

    public Animator(Control target, Func<double, bool> tick)
    {
        this.target = target;
        this.tick = tick;
        new Thread(Loop) { IsBackground = true, Name = "anim" }.Start();
    }

    public void Start()
    {
        if (active) return;
        last = Stopwatch.GetTimestamp();
        active = true;
        wake.Set();
    }

    void Loop()
    {
        while (true)
        {
            wake.WaitOne();
            while (active)
            {
                if (Native.DwmFlush() != 0) Thread.Sleep(4);
                if (Interlocked.Exchange(ref pending, 1) != 0) continue;
                try { target.BeginInvoke(Step); }
                catch { pending = 0; active = false; }
            }
        }
    }

    void Step()
    {
        pending = 0;
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Min(0.05, (now - last) / (double)Stopwatch.Frequency);
        last = now;
        if (!tick(dt)) active = false;
    }
}

// Virtualized history list: rows are pulled from the database page by page while scrolling.
// Kind -1 rows are group headers ("Pinned", "Today", ...).
internal sealed class ItemList : Control
{
    const int PageSize = 60;
    const string GlyphPin = "", GlyphPinned = "", GlyphDelete = "", GlyphEmpty = "";

    readonly Store store;
    readonly List<Item> rows = new();
    readonly List<int> tops = new();
    readonly Dictionary<long, float> glow = new(); // hover amount per item id, 0..1
    readonly Font textFont = new("Segoe UI Variable Text", 10f);
    readonly Font metaFont = new("Segoe UI Variable Text", 8.25f);
    readonly Font headFont = new("Segoe UI Variable Text Semibold", 9f);
    readonly Font iconFont = new("Segoe Fluent Icons", 10.5f);
    readonly Font bigIconFont = new("Segoe Fluent Icons", 30f);

    int totalH, loaded, sel = -1, hover = -1, hoverIcon = -1, headerId = -1;
    double scroll, scrollTarget, ringY, ringH;
    bool exhausted, ringSet;
    string query = "";
    string? lastGroup;
    Point mouse = new(-1, -1);

    public event Action<Item>? Chosen, PinRequested, DeleteRequested;
    public event Action? Animate;
    public Item? Selected => sel >= 0 && sel < rows.Count ? rows[sel] : null;

    public ItemList(Store store)
    {
        this.store = store;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    int S(int v) => (int)Math.Round(v * DeviceDpi / 96.0);
    int Gap => S(6);
    int Side => S(12);
    int MaxScroll => Math.Max(0, totalH - Height);

    static string Group(Item it)
    {
        if (it.Pinned) return "Pinned";
        int days = (DateTime.Today - DateTimeOffset.FromUnixTimeMilliseconds(it.Ts).LocalDateTime.Date).Days;
        return days <= 0 ? "Today" : days == 1 ? "Yesterday" : days < 7 ? "Last 7 days" : "Older";
    }

    public void Reload(string q, bool keepPosition = false)
    {
        long keepId = keepPosition && Selected != null ? Selected.Id : long.MinValue;
        int oldSel = keepPosition ? sel : 0;
        double oldScroll = keepPosition ? scrollTarget : 0;
        foreach (var it in rows) it.ThumbBmp?.Dispose();
        rows.Clear(); tops.Clear();
        totalH = S(2); loaded = 0; exhausted = false; query = q; hover = -1; hoverIcon = -1; lastGroup = null; headerId = -1;
        LoadMore();
        while (!exhausted && (rows.Count <= oldSel + 1 || totalH < oldScroll + Height)) LoadMore();

        sel = rows.FindIndex(r => r.Id == keepId);
        if (sel < 0)
        {
            sel = Math.Min(oldSel, rows.Count - 1);
            while (sel >= 0 && sel < rows.Count && rows[sel].Kind == -1) sel++;
            if (sel >= rows.Count) sel = rows.FindLastIndex(r => r.Kind != -1);
        }
        scrollTarget = Math.Min(oldScroll, MaxScroll);
        if (!keepPosition) { scroll = scrollTarget; ringSet = false; glow.Clear(); }
        Animate?.Invoke();
        Invalidate();
    }

    void Add(Item it)
    {
        tops.Add(totalH);
        rows.Add(it);
        totalH += it.H + (it.Kind == -1 ? 0 : Gap);
    }

    void LoadMore()
    {
        if (exhausted) return;
        var page = store.Query(query, loaded, PageSize);
        loaded += page.Count;
        if (page.Count < PageSize) exhausted = true;
        int textW = Width - Side * 2 - S(14) - S(40);
        int line = TextRenderer.MeasureText("Ag", textFont).Height;
        foreach (var it in page)
        {
            string group = Group(it);
            if (group != lastGroup)
            {
                lastGroup = group;
                Add(new Item { Id = headerId--, Kind = -1, Preview = group, H = S(30) });
            }
            if (it.Kind == 1) it.TextH = S(96);
            else
            {
                var size = TextRenderer.MeasureText(it.Preview, textFont, new Size(textW, 0),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
                it.TextH = Math.Clamp(size.Height / line, 1, 3) * line;
            }
            it.H = Math.Max(S(62), S(10) + it.TextH + S(4) + S(16) + S(8));
            Add(it);
        }
    }

    void EnsureLoaded() { while (!exhausted && totalH < scrollTarget + Height * 3) LoadMore(); }

    int FirstVisible()
    {
        int i = tops.BinarySearch((int)scroll);
        if (i < 0) i = ~i - 1;
        return Math.Max(0, i);
    }

    Rectangle RowRect(int i) => new(Side, tops[i] - (int)Math.Round(scroll), Width - Side * 2 - S(4), rows[i].H);
    Rectangle IconRect(Rectangle r, int n) => new(r.Right - S(32), r.Y + S(5) + n * S(27), S(27), S(25));

    int HitTest(Point p, out int icon)
    {
        icon = -1;
        if (p.X < 0) return -1;
        for (int i = FirstVisible(); i < rows.Count; i++)
        {
            var r = RowRect(i);
            if (r.Y > p.Y) break;
            if (rows[i].Kind == -1 || !r.Contains(p)) continue;
            for (int n = 0; n < 2; n++) if (IconRect(r, n).Contains(p)) icon = n;
            return i;
        }
        return -1;
    }

    void SetSel(int i, bool reveal)
    {
        sel = i;
        if (reveal)
        {
            int top = (i > 0 && rows[i - 1].Kind == -1 ? tops[i - 1] : tops[i]) - Gap;
            int bottom = tops[i] + rows[i].H + Gap;
            if (top < scrollTarget) scrollTarget = Math.Max(0, top);
            else if (bottom > scrollTarget + Height) scrollTarget = bottom - Height;
        }
        Animate?.Invoke();
        Invalidate();
    }

    public void MoveSel(int delta)
    {
        if (rows.Count == 0) return;
        int dir = Math.Sign(delta), i = sel;
        for (int n = Math.Abs(delta); n > 0; n--)
        {
            int j = i + dir;
            if (dir > 0 && j >= rows.Count - 3) LoadMore();
            while (j >= 0 && j < rows.Count && rows[j].Kind == -1) j += dir;
            if (j < 0 || j >= rows.Count) break;
            i = j;
        }
        if (i >= 0) SetSel(i, true);
        if (delta < 0 && i <= 1) scrollTarget = 0;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        scrollTarget -= e.Delta * S(120) / 120.0;
        EnsureLoaded();
        scrollTarget = Math.Clamp(scrollTarget, 0, MaxScroll);
        Animate?.Invoke();
    }

    void UpdateHover()
    {
        int h = HitTest(mouse, out int icon);
        if (h == hover && icon == hoverIcon) return;
        hover = h; hoverIcon = icon;
        Animate?.Invoke();
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e) { mouse = e.Location; UpdateHover(); }
    protected override void OnMouseLeave(EventArgs e) { mouse = new Point(-1, -1); UpdateHover(); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        int i = HitTest(e.Location, out int icon);
        if (i < 0 || e.Button != MouseButtons.Left) return;
        SetSel(i, false);
        if (icon == 0) PinRequested?.Invoke(rows[i]);
        else if (icon == 1) DeleteRequested?.Invoke(rows[i]);
        else Chosen?.Invoke(rows[i]);
    }

    // One animation step. Returns true while something is still moving.
    public bool Tick(double dt)
    {
        bool moving = false;
        if (Math.Abs(scrollTarget - scroll) > 0.5)
        {
            scroll += (scrollTarget - scroll) * (1 - Math.Exp(-dt * 22));
            moving = true;
            UpdateHover();
        }
        else scroll = scrollTarget;

        if (sel >= 0 && sel < rows.Count)
        {
            double ty = tops[sel], th = rows[sel].H;
            if (!ringSet) { ringY = ty; ringH = th; ringSet = true; }
            if (Math.Abs(ty - ringY) > 0.5 || Math.Abs(th - ringH) > 0.5)
            {
                double k = 1 - Math.Exp(-dt * 30);
                ringY += (ty - ringY) * k; ringH += (th - ringH) * k;
                moving = true;
            }
            else { ringY = ty; ringH = th; }
        }

        long hot = hover >= 0 && hover < rows.Count ? rows[hover].Id : long.MinValue;
        if (hot != long.MinValue && !glow.ContainsKey(hot)) glow[hot] = 0;
        foreach (var id in glow.Keys.ToArray())
        {
            float v = glow[id], goal = id == hot ? 1 : 0;
            v += (float)(dt * (goal > v ? 12 : 7)) * Math.Sign(goal - v);
            v = goal > 0.5f ? Math.Min(v, 1) : Math.Max(v, 0);
            if (v <= 0) glow.Remove(id); else glow[id] = v;
            if (v != goal) moving = true;
        }
        Invalidate();
        return moving;
    }

    static string When(long ts)
    {
        var t = DateTimeOffset.FromUnixTimeMilliseconds(ts).LocalDateTime;
        return t.Date == DateTime.Today ? t.ToString("HH:mm") : t.ToString("d MMM, HH:mm");
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Bg);
        EnsureLoaded();
        if (rows.Count == 0)
        {
            var mid = new Rectangle(0, Height / 2 - S(60), Width, S(60));
            TextRenderer.DrawText(g, GlyphEmpty, bigIconFont, mid, Theme.Stroke, TextFormatFlags.HorizontalCenter | TextFormatFlags.Bottom | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, query.Length > 0 ? "No matches" : "Nothing here yet. Copy something and it will show up.", textFont,
                new Rectangle(0, mid.Bottom + S(10), Width, S(24)), Theme.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix);
            return;
        }
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        if (!ringSet && sel >= 0) { ringY = tops[sel]; ringH = rows[sel].H; ringSet = true; }

        for (int i = FirstVisible(); i < rows.Count; i++)
        {
            var r = RowRect(i);
            if (r.Y > Height) break;
            DrawRow(g, i, r);
        }

        if (sel >= 0)
        {
            var ring = new RectangleF(Side, (float)(ringY - Math.Round(scroll)), Width - Side * 2 - S(4), (float)ringH);
            using var path = Theme.Round(ring, S(6));
            using var pen = new Pen(Theme.Accent, S(2));
            g.DrawPath(pen, path);
        }

        if (totalH > Height)
        {
            int th = Math.Max(S(28), (int)((long)Height * Height / totalH));
            int ty = (int)((Height - th) * scroll / Math.Max(1, MaxScroll));
            using var b = new SolidBrush(Theme.Mix(Theme.Bg, Theme.Dim, 0.55f));
            using var path = Theme.Round(new RectangleF(Width - S(6), ty, S(3), th), S(1));
            g.FillPath(b, path);
        }
    }

    void DrawRow(Graphics g, int i, Rectangle r)
    {
        var it = rows[i];
        if (it.Kind == -1)
        {
            TextRenderer.DrawText(g, it.Preview, headFont, new Rectangle(r.X + S(2), r.Y, r.Width, r.Height - S(4)), Theme.Dim,
                TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.NoPrefix);
            return;
        }
        float hot = glow.GetValueOrDefault(it.Id);
        Color fill = Theme.Mix(Theme.Card, Theme.CardHover, hot);
        using (var path = Theme.Round(r, S(6)))
        {
            using var b = new SolidBrush(fill);
            using var pen = new Pen(Theme.Stroke, 1);
            g.FillPath(b, path);
            g.DrawPath(pen, path);
        }

        var body = new Rectangle(r.X + S(14), r.Y + S(10), r.Width - S(14) - S(40), it.TextH);
        string meta = When(it.Ts);
        if (it.Kind == 1)
        {
            if (it.ThumbBmp == null && it.Thumb != null)
                try { using var ms = new MemoryStream(it.Thumb); using var img = Image.FromStream(ms); it.ThumbBmp = new Bitmap(img); } catch { }
            if (it.ThumbBmp != null)
            {
                double k = Math.Min((double)body.Height / it.ThumbBmp.Height, (double)body.Width / it.ThumbBmp.Width);
                var dst = new RectangleF(body.X, body.Y, (float)(it.ThumbBmp.Width * k), (float)(it.ThumbBmp.Height * k));
                using var clip = Theme.Round(dst, S(4));
                var state = g.Save();
                g.SetClip(clip, CombineMode.Intersect);
                g.DrawImage(it.ThumbBmp, dst);
                g.Restore(state);
            }
            meta = $"Image {it.Preview}  ·  {meta}";
        }
        else
        {
            TextRenderer.DrawText(g, it.Preview, textFont, body, Theme.Text,
                TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
            if (it.Kind == 0 && it.Size > 400) meta = $"{it.Size:N0} characters  ·  {meta}";
            if (it.Kind == 2) meta = $"{(it.Size == 1 ? "File" : it.Size + " files")}  ·  {meta}";
        }
        TextRenderer.DrawText(g, meta, metaFont, new Rectangle(body.X, r.Bottom - S(8) - S(16), body.Width, S(16)), Theme.Dim,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);

        // Pin and delete: fade in with hover or selection; a pinned item always shows its pin.
        float show = Math.Max(hot, i == sel ? 1f : 0f);
        for (int n = 0; n < 2; n++)
        {
            bool pinIcon = n == 0;
            float a = pinIcon && it.Pinned ? 1f : show;
            if (a <= 0.02f) continue;
            var ir = IconRect(r, n);
            if (i == hover && hoverIcon == n)
            {
                using var hb = new SolidBrush(Theme.Mix(fill, Theme.Text, 0.14f));
                using var hp = Theme.Round(ir, S(4));
                g.FillPath(hb, hp);
            }
            Color c = pinIcon && it.Pinned ? Theme.Accent : Theme.Mix(fill, Theme.Text, a * 0.8f);
            TextRenderer.DrawText(g, pinIcon ? (it.Pinned ? GlyphPinned : GlyphPin) : GlyphDelete, iconFont, ir, c,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }
    }
}

internal sealed class Popup : Form
{
    const string GlyphSearch = "";
    readonly Store store;
    readonly TextBox search = new();
    readonly ItemList list;
    readonly Animator animator;
    readonly Font titleFont = new("Segoe UI Variable Display Semibold", 13f);
    readonly Font smallFont = new("Segoe UI Variable Text", 8.25f);
    readonly Font iconFont = new("Segoe Fluent Icons", 10.5f);
    Rectangle searchBox;
    Point rest;
    double openT;
    int phase; // 0 idle, 1 opening, 2 closing
    readonly System.Windows.Forms.Timer focusTimer = new() { Interval = 40 };
    int focusTries;

    public event Action<Item>? Chosen;
    public bool IsOpen => Visible && phase != 2;
    public string Footer = "";

    public Popup(Store store)
    {
        this.store = store;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        AllowTransparency = true; // stay layered so fading never restyles the window
        DoubleBuffered = true;
        KeyPreview = true;

        search.BorderStyle = BorderStyle.None;
        search.Font = new Font("Segoe UI Variable Text", 10.5f);
        search.PlaceholderText = "Search clipboard history";
        search.TextChanged += (_, _) => list!.Reload(search.Text.Trim());

        list = new ItemList(store);
        animator = new Animator(this, Tick);
        list.Animate += () => { if (Visible) animator.Start(); };
        list.Chosen += it => Chosen?.Invoke(it);
        list.PinRequested += it => { store.TogglePin(it.Id); Refill(); };
        list.DeleteRequested += it => { store.Delete(it.Id); Refill(); };

        Controls.Add(list);
        Controls.Add(search);
        Deactivate += (_, _) => BeginClose();
        focusTimer.Tick += (_, _) => TakeFocus();
        ApplyTheme();
        DoLayout();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80;        // WS_EX_TOOLWINDOW: keep out of Alt+Tab
            cp.ClassStyle |= 0x20000;  // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTheme();
    }

    void ApplyTheme()
    {
        BackColor = Theme.Bg;
        list.BackColor = Theme.Bg;
        search.BackColor = Theme.Card;
        search.ForeColor = Theme.Text;
        if (!IsHandleCreated) return;
        int round = 2, dark = Theme.Dark ? 1 : 0, border = Theme.Stroke.R | (Theme.Stroke.G << 8) | (Theme.Stroke.B << 16);
        Native.DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));  // rounded corners
        Native.DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));   // immersive dark mode
        Native.DwmSetWindowAttribute(Handle, 34, ref border, sizeof(int)); // border color
    }

    int S(int v) => (int)Math.Round(v * DeviceDpi / 96.0);

    void DoLayout()
    {
        Size = new Size(S(420), S(620));
        int side = S(12);
        searchBox = new Rectangle(side, S(50), ClientSize.Width - side * 2 - S(4), S(34));
        int th = search.PreferredHeight;
        search.SetBounds(searchBox.X + S(36), searchBox.Y + (searchBox.Height - th) / 2, searchBox.Width - S(46), th);
        int listTop = searchBox.Bottom + S(6);
        list.SetBounds(0, listTop, ClientSize.Width, ClientSize.Height - listTop - S(34));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        int w = ClientSize.Width;
        TextRenderer.DrawText(g, "Clipboard", titleFont, new Rectangle(S(14), S(10), w / 2, S(34)), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, $"{store.Count():N0} items" + (Footer.Length > 0 ? "  ·  " + Footer : ""), smallFont, new Rectangle(w / 2, S(10), w / 2 - S(18), S(34)), Theme.Dim,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        using (var path = Theme.Round(searchBox, S(5)))
        {
            using var b = new SolidBrush(Theme.Card);
            using var pen = new Pen(Theme.Stroke, 1);
            g.FillPath(b, path);
            g.DrawPath(pen, path);
            // Accent underline, clipped to the rounded box like the stock text field.
            var state = g.Save();
            g.SetClip(path, CombineMode.Intersect);
            using var accent = new SolidBrush(Theme.Accent);
            g.FillRectangle(accent, searchBox.X, searchBox.Bottom - S(2), searchBox.Width, S(2));
            g.Restore(state);
        }
        TextRenderer.DrawText(g, GlyphSearch, iconFont, new Rectangle(searchBox.X, searchBox.Y, S(36), searchBox.Height), Theme.Dim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        TextRenderer.DrawText(g, "↑↓ select     Enter paste     Ctrl+P pin     Shift+Del delete     Esc close", smallFont,
            new Rectangle(0, ClientSize.Height - S(32), w, S(28)), Theme.Dim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    public void Refill() { list.Reload(search.Text.Trim(), true); Invalidate(); }

    public void Prepare()
    {
        Theme.Refresh();
        ApplyTheme();
        DoLayout();
        if (search.Text.Length > 0) search.Text = ""; else list.Reload("");
        Invalidate();
    }

    public void ShowAt(Point anchor)
    {
        Prepare();
        var area = Screen.FromPoint(anchor).WorkingArea;
        int x = Math.Max(area.Left + S(8), Math.Min(anchor.X, area.Right - Width - S(8)));
        int y = anchor.Y + S(12);
        if (y + Height > area.Bottom - S(8)) y = Math.Max(area.Top + S(8), Math.Min(anchor.Y - Height - S(12), area.Bottom - Height - S(8)));
        rest = new Point(x, y);
        phase = 1; openT = 0;
        Opacity = 0;
        Location = new Point(rest.X, rest.Y + S(16));
        Show();
        focusTries = 0;
        TakeFocus();
        focusTimer.Start();
        animator.Start();
    }

    // The first attempt can lose to the foreground lock; retry briefly until the window really has focus.
    void TakeFocus()
    {
        if (!IsOpen || focusTries++ > 12) { focusTimer.Stop(); return; }
        if (Native.GetForegroundWindow() == Handle && search.Focused) { focusTimer.Stop(); return; }
        Native.ForceForeground(Handle);
        Activate();
        search.Focus();
    }

    public void BeginClose()
    {
        if (!Visible || phase == 2) return;
        phase = 2;
        openT = Math.Min(openT, 1);
        animator.Start();
    }

    // One animation frame for the window (slide + fade) and the list.
    bool Tick(double dt)
    {
        if (!Visible) { phase = 0; return false; }
        if (phase == 1)
        {
            openT = Math.Min(1, openT + dt / 0.17);
            double ease = 1 - Math.Pow(1 - openT, 3);
            Opacity = Math.Min(ease, 0.996); // never exactly 1: WinForms would drop the layered style and flicker
            Location = new Point(rest.X, rest.Y + (int)Math.Round((1 - ease) * S(16)));
            if (openT >= 1) phase = 0;
        }
        else if (phase == 2)
        {
            openT -= dt / 0.09;
            if (openT <= 0) { phase = 0; Hide(); Opacity = 1; return false; }
            Opacity = openT * openT;
            Location = new Point(rest.X, rest.Y + (int)Math.Round((1 - openT) * S(8)));
        }
        else if (openT < 1) { openT = 1; Opacity = 0.996; Location = rest; }
        bool listMoving = list.Tick(dt);
        return phase != 0 || listMoving;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        switch (key)
        {
            case Keys.Escape: BeginClose(); return true;
            case Keys.Down: list.MoveSel(1); return true;
            case Keys.Up: list.MoveSel(-1); return true;
            case Keys.PageDown: list.MoveSel(6); return true;
            case Keys.PageUp: list.MoveSel(-6); return true;
            case Keys.Control | Keys.Home: list.MoveSel(-100000); return true;
            case Keys.Control | Keys.End: list.MoveSel(400); return true;
            case Keys.Enter:
                if (list.Selected is { } it) Chosen?.Invoke(it);
                return true;
            case Keys.Control | Keys.P:
                if (list.Selected is { } p) { store.TogglePin(p.Id); Refill(); }
                return true;
            case Keys.Shift | Keys.Delete:
                if (list.Selected is { } d) { store.Delete(d.Id); Refill(); }
                return true;
        }
        return base.ProcessCmdKey(ref msg, key);
    }
}
