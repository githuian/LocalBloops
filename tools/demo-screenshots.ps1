# Runs Telementor in demo mode on the build machine and photographs the THROTTLE and BRAKE signs: when they show, how they
# look, and whether nothing at all is left of them afterwards, both with the overlay locked and unlocked.
# Only for the build machine: it replaces Telementor's settings.
param(
    [string]$Exe = 'artifacts/publish/Telementor.exe',
    [string]$Out = 'artifacts/screenshots'
)
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'This replaces the Telementor settings, so it only runs on the build machine.' }

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Namespace Demo -Name Keys -MemberDefinition '[DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, System.UIntPtr extra);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);'

New-Item -ItemType Directory -Force $Out | Out-Null
$data = Join-Path $env:LOCALAPPDATA 'Telementor'
New-Item -ItemType Directory -Force $data | Out-Null
# The overlay starts bottom centre, which on this small screen can reach the sign.
'{ "ShowLineRadar": true, "CarBounds": { "telementor_demo": { "Left": 40, "Top": 40, "Width": 520, "Height": 240 } } }' |
    Set-Content (Join-Path $data 'settings.json')
$log = Join-Path $data 'log.txt'
if (Test-Path $log) { Remove-Item $log }

$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$strip = [System.Drawing.Rectangle]::new([int]($screen.Width / 2 - 250), [int]($screen.Height / 2 - 74), 500, 148) # the line radar starts right below
Write-Host "Screen $($screen.Width)x$($screen.Height), watching $strip"

function Get-Picture([System.Drawing.Rectangle]$area) {
    $bmp = [System.Drawing.Bitmap]::new($area.Width, $area.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($area.Location, [System.Drawing.Point]::Empty, $area.Size)
    $g.Dispose()
    $bmp
}

function Get-Print([System.Drawing.Bitmap]$bmp) {
    $bits = $bmp.LockBits([System.Drawing.Rectangle]::new(0, 0, $bmp.Width, $bmp.Height), 'ReadOnly', 'Format32bppRgb')
    $bytes = [byte[]]::new($bits.Stride * $bits.Height)
    [System.Runtime.InteropServices.Marshal]::Copy($bits.Scan0, $bytes, 0, $bytes.Length)
    $bmp.UnlockBits($bits)
    [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes))
}

# A plain dark background, so that any change in the strip is the sign.
$back = [System.Windows.Forms.Form]::new()
$back.FormBorderStyle = 'None'
$back.StartPosition = 'Manual'
$back.Bounds = $screen
$back.BackColor = [System.Drawing.Color]::FromArgb(60, 64, 70)
$back.Show()
$back.Activate()
[System.Windows.Forms.Application]::DoEvents()

$app = Start-Process $Exe -ArgumentList '--demo' -PassThru
$signs = [System.Collections.Generic.List[object]]::new()
try {
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Seconds 5
    [System.Windows.Forms.Application]::DoEvents()
    $empty = Get-Print (Get-Picture $strip)
    $lit = $null
    $unlocked = $false
    # The demo has a reference lap after its first full lap, about 90 s in.
    while ($clock.Elapsed.TotalSeconds -lt 190 -and $signs.Count -lt 12) {
        [System.Windows.Forms.Application]::DoEvents()
        if ($app.HasExited) { throw "Telementor closed by itself (exit code $($app.ExitCode))" }
        $now = $clock.Elapsed.TotalSeconds
        $bmp = Get-Picture $strip
        if ((Get-Print $bmp) -ne $empty) {
            if ($null -eq $lit) { $lit = @{ Start = $now; Frames = 0; Full = $false; Kind = '' } }
            $n = $signs.Count + 1
            $age = $now - $lit.Start
            $middle = $bmp.GetPixel(40, 74)
            $bmp.Save((Join-Path $Out ('sign{0}-{1:000}-{2:0000}ms.png' -f $n, $lit.Frames, ($age * 1000))))
            Write-Host ('sign {0} +{1:0.000}s middle {2},{3},{4}' -f $n, $age, $middle.R, $middle.G, $middle.B)
            $lit.Frames++
            if (-not $lit.Full -and $age -gt 0.25) {
                (Get-Picture $screen).Save((Join-Path $Out "sign$n-screen.png"))
                $lit.Full = $true
                $lit.Kind = if ($middle.R -gt $middle.G) { 'Brake' } else { 'Throttle' }
            }
            if ($age -gt 3) { throw 'The sign is still on after 3 s' }
        }
        elseif ($null -ne $lit) {
            $signs.Add([pscustomobject]@{ Sign = $signs.Count + 1; Kind = $lit.Kind; At = [Math]::Round($lit.Start, 1); Seconds = [Math]::Round($now - $lit.Start, 2); Frames = $lit.Frames; Unlocked = $unlocked })
            (Get-Picture $screen).Save((Join-Path $Out "sign$($signs.Count)-gone.png"))
            $lit = $null
            if ($signs.Count -eq 7) {
                # Ctrl+Shift+L: from here on the overlay is unlocked while the car drives.
                foreach ($key in 0x11, 0x10, 0x4C) { [Demo.Keys]::keybd_event($key, 0, 0, [UIntPtr]::Zero) }
                foreach ($key in 0x4C, 0x10, 0x11) { [Demo.Keys]::keybd_event($key, 0, 2, [UIntPtr]::Zero) }
                $unlocked = $true
                Start-Sleep -Milliseconds 800
                # Drag the line radar from its default place to the right, and check that the new one is kept.
                $x = [int]($screen.Width / 2); $y = [int]($screen.Height / 2 + 76 + 40)
                [Demo.Keys]::SetCursorPos($x, $y) | Out-Null
                Start-Sleep -Milliseconds 100
                [Demo.Keys]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
                foreach ($step in 1..10) {
                    [Demo.Keys]::SetCursorPos($x + 30 * $step, $y + 5 * $step) | Out-Null
                    Start-Sleep -Milliseconds 30
                }
                [Demo.Keys]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
                Start-Sleep -Milliseconds 1500
                (Get-Picture $screen).Save((Join-Path $Out 'radar-dragged.png'))
            }
        }
        $bmp.Dispose()
        Start-Sleep -Milliseconds 15
    }
}
finally {
    if (-not $app.HasExited) { Stop-Process -Id $app.Id; $app.WaitForExit() }
    $back.Close()
    Get-Content $log
    $signs | Format-Table | Out-String | Write-Host
}
if (Select-String -Path $log -SimpleMatch '[ERROR]') { throw 'Telementor logged an error' }
if (-not (Select-String -Path $log -SimpleMatch "Saved the line radar's place")) { throw 'Dragging the line radar was not saved' }
foreach ($kind in 'Throttle', 'Brake') {
    $seen = @($signs | Where-Object Kind -eq $kind).Count
    if ($seen -lt 4) { throw "Saw only $seen $kind signs" }
}
