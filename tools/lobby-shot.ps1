param([string]$Out = "D:\CoopAnything\Granny\runs\lobby", [int]$Wait = 35, [int]$Width = 1280, [int]$Height = 720)
# One test copy opens the co-op lobby as host (--coop-lobby-host) and the
# window is captured with PrintWindow (only that window, nothing else).
$ErrorActionPreference = "Stop"
$A = "D:\CoopAnything\Granny\test\A"
if (Get-Process -Name Granny -ErrorAction SilentlyContinue) { "REFUSING: Granny already running"; exit 2 }
New-Item -ItemType Directory -Force $Out | Out-Null
Copy-Item "D:\CoopAnything\Granny\src\bin\Release\GrannyCoop.dll" (Join-Path $A "Mods\GrannyCoop.dll") -Force
$prefs = Join-Path $Out "prefs-before.reg"
& reg export "HKCU\Software\DVloper\Granny" $prefs /y | Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W2 {
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  public delegate bool EnumProc(IntPtr h, IntPtr p);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  public static IntPtr GameWindow(uint want) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, p) => { uint pid; GetWindowThreadProcessId(h, out pid);
      if (pid != want || !IsWindowVisible(h)) return true;
      var sb = new System.Text.StringBuilder(256); GetWindowText(h, sb, 256);
      if (sb.ToString() == "Granny") { found = h; return false; } return true; }, IntPtr.Zero);
    return found;
  }
}
"@
$p = Start-Process (Join-Path $A "Granny.exe") -WorkingDirectory $A -PassThru `
  -ArgumentList @("--coop-lobby-host", "--coop-name=Host", "-screen-fullscreen", "0", "-screen-width", "$Width", "-screen-height", "$Height")
try {
    Start-Sleep -Seconds $Wait
    $h = [W2]::GameWindow([uint32]$p.Id)
    if ($h -ne [IntPtr]::Zero) {
        $r = New-Object W2+RECT; [W2]::GetWindowRect($h, [ref]$r) | Out-Null
        $bmp = New-Object System.Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
        $g = [System.Drawing.Graphics]::FromImage($bmp); $dc = $g.GetHdc()
        [W2]::PrintWindow($h, $dc, 2) | Out-Null; $g.ReleaseHdc($dc)
        $bmp.Save((Join-Path $Out "lobby.png"), [System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()
        "saved lobby.png"
    } else { "no window" }
} finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
    Start-Sleep -Seconds 2
    & reg delete "HKCU\Software\DVloper\Granny" /f | Out-Null
    cmd /c "reg import `"$prefs`" >nul 2>nul"
}
