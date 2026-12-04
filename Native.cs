using System.Runtime.InteropServices;

namespace ClipVault;

internal static class Native
{
    public const int WM_CLIPBOARDUPDATE = 0x031D;
    public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    public const int WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207, VK_ESCAPE = 0x1B;

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT { public int x, y; public uint mouseData, flags, time; public UIntPtr dwExtraInfo; }
    public const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
    public const int VK_V = 0x56, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_SHIFT = 0x10;
    public const uint KEYEVENTF_KEYUP = 2;

    public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public UIntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public UIntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public UIntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public int cbSize, flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll", SetLastError = true)] public static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] public static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClipboardFormatName(uint format, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] static extern uint EnumClipboardFormats(uint format);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr h);

    public const uint CF_BITMAP = 2, CF_DIB = 8, CF_UNICODETEXT = 13, CF_HDROP = 15, CF_DIBV5 = 17;

    public static bool Has(string format) => IsClipboardFormatAvailable(RegisterClipboardFormat(format));

    /// <summary>Clipboard contents copied out as raw bytes, plus the list of formats on offer.</summary>
    public sealed class Snapshot
    {
        public readonly Dictionary<uint, byte[]> Data = new();
        public readonly List<uint> Offered = new();
        public bool Opened;
        public byte[]? Get(uint f) => Data.TryGetValue(f, out var b) ? b : null;
        public bool Offers(uint f) => Offered.Contains(f);
    }

    /// <summary>
    /// Opens the clipboard once and copies out the requested formats. Plain Win32, no OLE: a source that
    /// renders on demand gets WM_RENDERFORMAT synchronously while we wait. Another listener can hold the
    /// clipboard for a moment, so opening is retried for up to ~300 ms.
    /// </summary>
    public static Snapshot Read(IntPtr owner, params uint[] formats)
    {
        var snap = new Snapshot();
        for (int i = 0; i < 150 && !snap.Opened; i++)
        {
            if (OpenClipboard(owner)) snap.Opened = true;
            else Thread.Sleep(2);
        }
        if (!snap.Opened) return snap;
        try
        {
            for (uint f = EnumClipboardFormats(0); f != 0; f = EnumClipboardFormats(f)) snap.Offered.Add(f);
            foreach (uint f in formats)
            {
                if (!snap.Offered.Contains(f)) continue;
                var h = GetClipboardData(f);
                if (h == IntPtr.Zero) continue;
                var p = GlobalLock(h);
                if (p == IntPtr.Zero) continue;
                try
                {
                    long n = (long)GlobalSize(h);
                    if (n <= 0 || n > int.MaxValue) continue;
                    var buf = new byte[n];
                    Marshal.Copy(p, buf, 0, (int)n);
                    snap.Data[f] = buf;
                }
                finally { GlobalUnlock(h); }
            }
        }
        finally { CloseClipboard(); }
        return snap;
    }

    static readonly Dictionary<uint, string> StdNames = new()
    {
        [1] = "CF_TEXT", [2] = "CF_BITMAP", [3] = "CF_METAFILEPICT", [7] = "CF_OEMTEXT", [8] = "CF_DIB", [13] = "CF_UNICODETEXT",
        [14] = "CF_ENHMETAFILE", [15] = "CF_HDROP", [16] = "CF_LOCALE", [17] = "CF_DIBV5",
    };

    /// <summary>Format names for the log (never contents).</summary>
    public static string Names(IEnumerable<uint> formats) => string.Join(", ", formats.Select(f =>
    {
        if (StdNames.TryGetValue(f, out var s)) return s;
        var sb = new System.Text.StringBuilder(128);
        return GetClipboardFormatName(f, sb, sb.Capacity) > 0 ? sb.ToString() : "#" + f;
    }));

    [DllImport("dwmapi.dll")] public static extern int DwmFlush();

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    /// <summary>Milliseconds since the last keyboard or mouse input anywhere in the session.</summary>
    public static long IdleMs()
    {
        var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref li) ? (uint)Environment.TickCount - li.dwTime : 0;
    }

    public static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    static INPUT Key(ushort vk, bool up) => new()
    {
        type = 1,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0 } }
    };

    public static void Tap(params ushort[] chord)
    {
        var list = new List<INPUT>();
        foreach (var k in chord) list.Add(Key(k, false));
        for (int i = chord.Length - 1; i >= 0; i--) list.Add(Key(chord[i], true));
        SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf<INPUT>());
    }

    // Takes the foreground even though another process owns it. Windows only lets the process that
    // produced the last input event do this, so first send an empty input event of our own; if that
    // is not enough, borrow the foreground thread's input queue.
    public static bool ForceForeground(IntPtr hwnd)
    {
        if (GetForegroundWindow() == hwnd) return true;
        SendInput(1, new[] { new INPUT { type = 0 } }, Marshal.SizeOf<INPUT>());
        SetForegroundWindow(hwnd);
        if (GetForegroundWindow() == hwnd) return true;

        var fg = GetForegroundWindow();
        uint other = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
        uint me = GetCurrentThreadId();
        bool attached = other != 0 && other != me && AttachThreadInput(me, other, true);
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        if (attached) AttachThreadInput(me, other, false);
        return GetForegroundWindow() == hwnd;
    }

    // Screen point just below the text caret of the focused window, if it exposes one.
    public static Point? CaretPoint()
    {
        var gi = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(0, ref gi) || gi.hwndCaret == IntPtr.Zero) return null;
        if (gi.rcCaret.bottom - gi.rcCaret.top <= 0) return null;
        var p = new POINT { x = gi.rcCaret.left, y = gi.rcCaret.bottom };
        return ClientToScreen(gi.hwndCaret, ref p) ? new Point(p.x, p.y) : null;
    }
}
