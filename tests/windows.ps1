# Dev helper: list the visible top-level windows of a process, optionally WM_CLOSE one.
#   .\windows.ps1 -ProcessId 1234
#   .\windows.ps1 -ProcessId 1234 -Close 0x1A2B3C
param([Parameter(Mandatory)][int]$ProcessId, [long]$Close = 0)

Add-Type @"
using System; using System.Text; using System.Runtime.InteropServices; using System.Collections.Generic;
public static class WinList {
 public delegate bool P(IntPtr h, IntPtr l);
 [DllImport("user32.dll")] static extern bool EnumWindows(P p, IntPtr l);
 [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
 [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
 [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
 [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
 [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
 public static List<string> List(uint target) {
  var r = new List<string>();
  EnumWindows((h,l)=>{ uint pid; GetWindowThreadProcessId(h, out pid);
   if (pid==target && IsWindowVisible(h)) { var t=new StringBuilder(512); GetWindowText(h,t,512); var c=new StringBuilder(256); GetClassName(h,c,256);
    r.Add("0x"+h.ToInt64().ToString("X")+" | "+c+" | "+t+" | enabled="+IsWindowEnabled(h)); }
   return true; }, IntPtr.Zero);
  return r; }
}
"@

if ($Close -ne 0) { [void][WinList]::PostMessage([IntPtr]$Close, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero); Start-Sleep -Milliseconds 500 }
[WinList]::List($ProcessId)
