# Dev helper: capture a top-level window of a process (by title regex) to a PNG via PrintWindow.
#   .\screenshot.ps1 -ProcessId 1234 -Title 'Experimental' -Out shot.png
param([Parameter(Mandatory)][int]$ProcessId, [string]$Title = '.', [Parameter(Mandatory)][string]$Out)

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Text; using System.Runtime.InteropServices;
public static class Shot {
 public delegate bool P(IntPtr h, IntPtr l);
 [DllImport("user32.dll")] static extern bool EnumWindows(P p, IntPtr l);
 [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
 [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
 [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
 [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
 [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
 public static IntPtr Find(uint target, string pattern) {
  IntPtr found = IntPtr.Zero;
  EnumWindows((h,l)=>{ uint pid; GetWindowThreadProcessId(h, out pid);
   if (pid==target && IsWindowVisible(h)) { var t=new StringBuilder(512); GetWindowText(h,t,512);
    if (System.Text.RegularExpressions.Regex.IsMatch(t.ToString(), pattern)) { found = h; return false; } }
   return true; }, IntPtr.Zero);
  return found; }
}
"@
$h = [Shot]::Find($ProcessId, $Title)
if ($h -eq [IntPtr]::Zero) { throw "window not found" }
$r = New-Object Shot+RECT
[void][Shot]::GetWindowRect($h, [ref]$r)
$bmp = New-Object System.Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
[void][Shot]::PrintWindow($h, $hdc, 2)
$g.ReleaseHdc($hdc); $g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
"saved $Out"
