param([string]$Out = "D:\CoopAnything\Granny\runs\trio", [int]$Seconds = 150,
      [string[]]$HostArgs = @("--coop-lighttest"), [string[]]$G1Args = @(), [string[]]$G2Args = @("--coop-testmove"), [switch]$Normal, [int]$KillG2At = 0, [int[]]$ShotAt = @(60, 75, 90, 110, 130), [string[]]$G3Args = $null)
$ErrorActionPreference = "Stop"
$A = "D:\CoopAnything\Granny\test\A"; $B = "D:\CoopAnything\Granny\test\B"; $C = "D:\CoopAnything\Granny\test\C"; $D = "D:\CoopAnything\Granny\test\D"
$dll = "D:\CoopAnything\Granny\src\bin\Release\GrannyCoop.dll"
if (Get-Process -Name Granny -ErrorAction SilentlyContinue) { "REFUSING: Granny already running"; exit 2 }
New-Item -ItemType Directory -Force $Out | Out-Null
Get-ChildItem $Out -Filter *.png -ErrorAction SilentlyContinue | Remove-Item -Force
foreach ($d in @($A, $B, $C, $D)) { if (-not (Test-Path $d)) { continue }; Copy-Item $dll (Join-Path $d "Mods\GrannyCoop.dll") -Force }

# The test copies share the owner's PlayerPrefs: back them up, put them back after.
$prefs = Join-Path $Out "prefs-before.reg"
& reg export "HKCU\Software\DVloper\Granny" $prefs /y | Out-Null
if ($Normal) {
    # Practice (DiffData=4, the owner's choice) has no hunting Granny; catch tests need Normal.
    & reg add "HKCU\Software\DVloper\Granny" /v DiffData_h4283658136 /t REG_DWORD /d 0 /f | Out-Null
    Add-Content "D:\CoopAnything\Granny\local\identity.md" ("- " + (Get-Date -Format s) + ": DiffData 4 -> 0 for a 3-player catch test (v0.18.0); restored from the backup afterwards.")
}

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W {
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
function Shot($proc, [string]$file) {
    $h = [W]::GameWindow([uint32]$proc.Id)
    if ($h -eq [IntPtr]::Zero) { "no window for $file"; return }
    # PrintWindow renders only this window's own content, without focusing it.
    $r = New-Object W+RECT; [W]::GetWindowRect($h, [ref]$r) | Out-Null
    $w = $r.R - $r.L; $hh = $r.B - $r.T
    $bmp = New-Object System.Drawing.Bitmap $w, $hh
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $dc = $g.GetHdc(); $ok = [W]::PrintWindow($h, $dc, 2); $g.ReleaseHdc($dc)
    if ($ok) { $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png) }
    $g.Dispose(); $bmp.Dispose()
}

$win = @("-screen-fullscreen", "0", "-screen-width", "800", "-screen-height", "450")
$common = @("--coop-autoplay", "--coop-port=47777")
$h = Start-Process (Join-Path $A "Granny.exe") -WorkingDirectory $A -PassThru `
  -ArgumentList (@("--coop-host", "--coop-name=Host") + $common + $HostArgs + $win + @("-logFile", (Join-Path $A "unity-host.log")))
Start-Sleep -Seconds 12
$g1 = Start-Process (Join-Path $B "Granny.exe") -WorkingDirectory $B -PassThru `
  -ArgumentList (@("--coop-join=127.0.0.1", "--coop-name=Anna") + $common + $G1Args + $win + @("-logFile", (Join-Path $B "unity-g1.log")))
Start-Sleep -Seconds 6
$g2 = Start-Process (Join-Path $C "Granny.exe") -WorkingDirectory $C -PassThru `
  -ArgumentList (@("--coop-join=127.0.0.1", "--coop-name=Bela") + $common + $G2Args + $win + @("-logFile", (Join-Path $C "unity-g2.log")))
$g3 = $null
if ($G3Args -ne $null) {
    Start-Sleep -Seconds 6
    $g3 = Start-Process (Join-Path $D "Granny.exe") -WorkingDirectory $D -PassThru `
      -ArgumentList (@("--coop-join=127.0.0.1", "--coop-name=Cili") + $common + $G3Args + $win + @("-logFile", (Join-Path $D "unity-g3.log")))
}
"host $($h.Id) g1 $($g1.Id) g2 $($g2.Id)" + $(if ($g3) { " g3 $($g3.Id)" } else { "" })
try {
    $t0 = Get-Date
    $shotAt = $ShotAt
    $i = 0
    while (((Get-Date) - $t0).TotalSeconds -lt $Seconds) {
        Start-Sleep -Seconds 1
        $el = ((Get-Date) - $t0).TotalSeconds
        if ($i -lt $shotAt.Count -and $el -ge $shotAt[$i]) {
            $n = $shotAt[$i]
            Shot $h (Join-Path $Out "host-$n.png"); Shot $g1 (Join-Path $Out "anna-$n.png"); if (-not $g2.HasExited) { Shot $g2 (Join-Path $Out "bela-$n.png") }
            $i++
        }
        if ($KillG2At -gt 0 -and $el -ge $KillG2At -and -not $g2.HasExited) { Stop-Process -Id $g2.Id -Force; "killed g2 at $([int]$el) s"; $KillG2At = 0; continue }
        if ($h.HasExited -or $g1.HasExited) { "a game exited early"; break }
    }
} finally {
    foreach ($p in @($h, $g1, $g2, $g3)) { if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force } }
    Start-Sleep -Seconds 2
    & reg delete "HKCU\Software\DVloper\Granny" /f | Out-Null
    cmd /c "reg import `"$prefs`" >nul 2>nul"
    "prefs restored"
}
Copy-Item (Join-Path $A "MelonLoader\Latest.log") (Join-Path $Out "host.log") -Force
Copy-Item (Join-Path $B "MelonLoader\Latest.log") (Join-Path $Out "anna.log") -Force
Copy-Item (Join-Path $C "MelonLoader\Latest.log") (Join-Path $Out "bela.log") -Force
"logs in $Out"
if ($g3) { Copy-Item (Join-Path $D "MelonLoader\Latest.log") (Join-Path $Out "cili.log") -Force }
