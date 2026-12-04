using System.Runtime.InteropServices;

namespace ClipVault;

/// <summary>
/// Low-level keyboard and mouse hooks on a thread of their own. Windows silently removes a low-level
/// hook whose callback is late (LowLevelHooksTimeout), so the hooks must never wait for the UI thread,
/// which may be busy decoding a large image. Callbacks only read a few volatile fields and post work.
/// </summary>
internal sealed class Hooks
{
    readonly Native.HookProc keyProc, mouseProc;
    IntPtr keyHook, mouseHook;
    Control? pump;
    bool vHeld;

    // Mirrored from the UI thread so the callbacks never touch WinForms objects.
    public volatile bool PopupOpen, PopupForeground;
    Rectangle popupBounds;
    readonly object boundsLock = new();

    public event Action? WinV, Escape, ClickOutside;

    public Hooks()
    {
        keyProc = KeyHook;
        mouseProc = MouseHook;
        var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            pump = new Control();
            pump.CreateControl();
            _ = pump.Handle;
            keyHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, keyProc, Native.GetModuleHandle(null), 0);
            if (keyHook == IntPtr.Zero) Program.Log("keyboard hook failed " + Marshal.GetLastWin32Error());
            ready.Set();
            Application.Run();
        })
        { IsBackground = true, Name = "hooks" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        ready.Wait(5000);
    }

    public Rectangle PopupBounds { set { lock (boundsLock) popupBounds = value; } }

    /// <summary>The mouse hook only exists while the popup is on screen.</summary>
    public void WatchMouse(bool on)
    {
        if (pump is not { IsDisposed: false, IsHandleCreated: true }) return;
        try
        {
            pump.BeginInvoke(() =>
            {
                if (on && mouseHook == IntPtr.Zero)
                    mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, Native.GetModuleHandle(null), 0);
                else if (!on && mouseHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
            });
        }
        catch (InvalidOperationException) { } // shutting down
    }

    /// <summary>
    /// Application.Exit already ends this thread's message loop, and Windows removes a thread's hooks when
    /// the thread goes away, so there may be nothing left to talk to: never throw on the way out.
    /// </summary>
    public void Dispose()
    {
        try
        {
            if (pump is { IsDisposed: false, IsHandleCreated: true })
                pump.Invoke(() =>
                {
                    if (keyHook != IntPtr.Zero) Native.UnhookWindowsHookEx(keyHook);
                    if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
                    keyHook = mouseHook = IntPtr.Zero;
                    Application.ExitThread();
                });
        }
        catch (InvalidOperationException) { }
    }

    IntPtr KeyHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var kb = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            int msg = (int)wParam;
            // Esc must close the popup even if another window kept the keyboard focus.
            if (kb.vkCode == Native.VK_ESCAPE && msg == Native.WM_KEYDOWN && PopupOpen && !PopupForeground)
            {
                Escape?.Invoke();
                return 1;
            }
            if (kb.vkCode == Native.VK_V)
            {
                if (msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP) vHeld = false;
                else if ((Native.Down(Native.VK_LWIN) || Native.Down(Native.VK_RWIN))
                         && !Native.Down(Native.VK_CONTROL) && !Native.Down(Native.VK_MENU) && !Native.Down(Native.VK_SHIFT))
                {
                    if (!vHeld)
                    {
                        vHeld = true;
                        Native.Tap(0xE8); // unassigned key: keeps the Start menu from opening on Win release
                        WinV?.Invoke();
                    }
                    return 1; // swallow: the stock clipboard panel never sees Win+V
                }
            }
        }
        return Native.CallNextHookEx(keyHook, code, wParam, lParam);
    }

    IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        int msg = (int)wParam;
        if (code >= 0 && PopupOpen && (msg == Native.WM_LBUTTONDOWN || msg == Native.WM_RBUTTONDOWN || msg == Native.WM_MBUTTONDOWN))
        {
            var m = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
            bool inside;
            lock (boundsLock) inside = popupBounds.Contains(m.x, m.y);
            if (!inside) ClickOutside?.Invoke();
        }
        return Native.CallNextHookEx(mouseHook, code, wParam, lParam);
    }
}
