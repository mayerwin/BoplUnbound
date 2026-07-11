<#
    Launch Bopl Battle with BoplUnbound, headlessly lay out N lobby slots, and screenshot the game
    window - works even when the desktop is locked (PrintWindow with PW_RENDERFULLCONTENT), and is
    DPI-aware so it captures the full frame (the dev display is 175% DPI).

    Usage:
        ./scripts/capture.ps1 -Slots 8 -Out lobby-8.png
        ./scripts/capture.ps1 -Slots 6 -SpacingCut 20 -Out lobby-6.png

    Requires BoplUnbound.dll already installed in the game's BepInEx/plugins (build.ps1 does that).
#>
param(
    [int]$Slots = 8,
    [int]$SpacingCut = 20,
    [string]$Out = "capture.png",
    [string]$GameDir = "D:\SteamLibrary\steamapps\common\Bopl Battle"
)
$ErrorActionPreference = "SilentlyContinue"
$log  = Join-Path $GameDir "BepInEx\LogOutput.log"
$cfg  = Join-Path $GameDir "BepInEx\config\com.boplunbound.cfg"
$outDir = Join-Path $PSScriptRoot "..\docs\screenshots"
New-Item -ItemType Directory -Force $outDir | Out-Null
$outPath = Join-Path $outDir $Out

Get-Process -Name BoplBattle -EA SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800

@"
[Multiplayer]
TargetPlayers = 8
LobbySpacingCutPercent = $SpacingCut
DevLayoutPreview = true
DevAutoDumpCharSelect = true
DevAutoDumpSlots = $Slots
"@ | Set-Content -Path $cfg -Encoding ascii
Set-Content -Path $log -Value "" -Force

Start-Process (Join-Path $GameDir "BoplBattle.exe") -WorkingDirectory $GameDir | Out-Null
$deadline = (Get-Date).AddSeconds(55)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 2000
    if ((Get-Content $log -Raw -EA SilentlyContinue) -match 'slot geometry dump') { break }
}
Start-Sleep -Milliseconds 1500

Add-Type @"
using System;using System.Runtime.InteropServices;
public class Cap {
 [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
 [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint f);
 [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
 [StructLayout(LayoutKind.Sequential)] public struct RECT{public int L,T,R,B;} }
"@
[void][Cap]::SetProcessDPIAware()
Add-Type -AssemblyName System.Drawing
$p = Get-Process -Name BoplBattle -EA SilentlyContinue | Select-Object -First 1
$h = $p.MainWindowHandle
$r = New-Object Cap+RECT; [void][Cap]::GetClientRect($h,[ref]$r)
$bmp = New-Object System.Drawing.Bitmap $r.R, $r.B
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc(); [void][Cap]::PrintWindow($h,$hdc,2); $g.ReleaseHdc($hdc); $g.Dispose()
$bmp.Save($outPath); $bmp.Dispose()
Write-Host "saved $outPath ($($r.R)x$($r.B))"
