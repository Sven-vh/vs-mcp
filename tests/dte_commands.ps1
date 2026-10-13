# Dev helper: list DTE command names matching a pattern in a specific VS instance (via the ROT).
#   .\dte_commands.ps1 -ProcessId 1234 -Pattern 'Build\.'
param([Parameter(Mandatory)][int]$ProcessId, [string]$Pattern = '.')

Add-Type @"
using System; using System.Runtime.InteropServices; using System.Runtime.InteropServices.ComTypes;
public static class Rot {
 [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int r, out IRunningObjectTable t);
 [DllImport("ole32.dll")] static extern int CreateBindCtx(int r, out IBindCtx c);
 public static object Get(string name) {
  IRunningObjectTable rot; GetRunningObjectTable(0, out rot); IEnumMoniker e; rot.EnumRunning(out e);
  var m = new IMoniker[1];
  while (e.Next(1, m, IntPtr.Zero) == 0) { IBindCtx c; CreateBindCtx(0, out c); string n; m[0].GetDisplayName(c, null, out n);
   if (n == name) { object o; rot.GetObject(m[0], out o); return o; } }
  return null; }
}
"@

$dte = [Rot]::Get("!VisualStudio.DTE.17.0:$ProcessId")
if (-not $dte) { throw "No DTE in the ROT for pid $ProcessId" }
foreach ($c in $dte.Commands) { if ($c.Name -and $c.Name -match $Pattern) { $c.Name } }
