# Opens the popup with a synthetic Win+V, samples its state, presses Down, then closes with Esc.
# Checks the live window without taking screen captures.
Add-Type @'
using System; using System.Runtime.InteropServices; using System.Collections.Generic;
public static class Poke {
  [StructLayout(LayoutKind.Sequential)] public struct KI { public ushort vk, scan; public uint flags, time; public UIntPtr extra; public uint pad1, pad2; }
  [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public KI ki; }
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int l, t, r, b; }
  [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] i, int size);
  public delegate bool EP(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EP p, IntPtr l);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool GetLayeredWindowAttributes(IntPtr h, out uint key, out byte alpha, out uint flags);
  [DllImport("user32.dll")] public static extern long GetWindowLongPtr(IntPtr h, int idx);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [StructLayout(LayoutKind.Sequential)] public struct PT { public int x, y; }
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out PT p);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, uint d, UIntPtr e);
  public static void Keys(params int[] seq) { var l = new List<INPUT>(); foreach (int k in seq) { var i = new INPUT(); i.type = 1; i.ki.vk = (ushort)Math.Abs(k); i.ki.flags = k < 0 ? 2u : 0u; l.Add(i); } SendInput((uint)l.Count, l.ToArray(), Marshal.SizeOf(typeof(INPUT))); }
  public static string State(uint pid) { string s = "hidden"; EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h)) { RECT r; GetWindowRect(h, out r); uint k, f; byte a; bool ok = GetLayeredWindowAttributes(h, out k, out a, out f); s = "layered=" + ok + " alpha=" + a + " top=" + r.t + " exstyle=0x" + GetWindowLongPtr(h, -20).ToString("X") + " foreground=" + (GetForegroundWindow() == h); } return true; }, IntPtr.Zero); return s; }
}
'@
$cv = [uint32](Get-Process ClipVault).Id
function Fg { $p = 0; [void][Poke]::GetWindowThreadProcessId([Poke]::GetForegroundWindow(), [ref]$p); (Get-Process -Id $p).Name }
"before: foreground process = $(Fg)"
# Like a real press: Win stays held while the popup opens, then is released.
[Poke]::Keys(0x5B, 0x56, -0x56); Start-Sleep -Milliseconds 250; "held:  $([Poke]::State($cv))"
[Poke]::Keys(-0x5B); Start-Sleep -Milliseconds 300; "open:  $([Poke]::State($cv))  fg=$(Fg)"
[Poke]::Keys(0x28, -0x28); Start-Sleep -Milliseconds 250; "down:  $([Poke]::State($cv))"
[Poke]::Keys(0x1B, -0x1B); Start-Sleep -Milliseconds 300; "close: $([Poke]::State($cv))  fg=$(Fg)"
