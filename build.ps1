<#
    Builds BoplUnbound and assembles the one-click install bundle in dist/.

    Usage:
        ./build.ps1
        ./build.ps1 -GameDir "C:\Program Files (x86)\Steam\steamapps\common\Bopl Battle"

    Requires the .NET SDK and dist\BoplFix.dll of a BoplFix checkout next to this one. 7-Zip is used for the bundle if present; otherwise it falls back
    to Compress-Archive (which may omit the .doorstop_version dotfile - prefer 7-Zip).
#>
param(
    [string]$GameDir = "D:\SteamLibrary\steamapps\common\Bopl Battle",
    [string]$Configuration = "Release",
    # The zip and the installer bring BoplFix along. Build that repository first, so that it is the current one.
    [string]$BoplFixDll = (Join-Path $PSScriptRoot "..\BoplFix\dist\BoplFix.dll")
)

$ErrorActionPreference = "Stop"
$repo  = $PSScriptRoot
$proj  = Join-Path $repo "src\BoplUnbound\BoplUnbound.csproj"
$dist  = Join-Path $repo "dist"
$dll   = Join-Path $repo "src\BoplUnbound\bin\$Configuration\BoplUnbound.dll"

# Derive the version from the csproj so the bundle/installer names always match the built DLL.
$ver = ([xml](Get-Content $proj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $ver) { throw "Could not read <Version> from $proj" }
if (-not (Test-Path $BoplFixDll)) { throw "BoplFix.dll not found at $BoplFixDll : run build.ps1 of BoplFix first, or pass -BoplFixDll." }

Write-Host "Building BoplUnbound ($Configuration) against: $GameDir"
dotnet build $proj -c $Configuration -p:GameDir="$GameDir"
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

New-Item -ItemType Directory -Force -Path $dist | Out-Null
Copy-Item $dll (Join-Path $dist "BoplUnbound.dll") -Force
Write-Host "Copied standalone plugin -> dist\BoplUnbound.dll"

# Assemble the one-click bundle (BepInEx loader + plugin). Provide a BepInEx zip to include it.
$bepZip = Get-ChildItem $repo -Filter "BepInEx_win_x64_*.zip" -ErrorAction SilentlyContinue | Select-Object -First 1
if ($bepZip) {
    # Stage outside the repo: a synced folder (Dropbox/OneDrive) holds fresh files open, and deleting them then fails.
    $stage = Join-Path ([System.IO.Path]::GetTempPath()) "boplunbound_stage"
    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Expand-Archive $bepZip.FullName -DestinationPath $stage -Force
    Remove-Item (Join-Path $stage "changelog.txt") -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path (Join-Path $stage "BepInEx\plugins") | Out-Null
    Copy-Item $dll (Join-Path $stage "BepInEx\plugins\BoplUnbound.dll") -Force
    Copy-Item $BoplFixDll (Join-Path $stage "BepInEx\plugins\BoplFix.dll") -Force
    Write-Host ("Bundling BoplFix " + (Get-Item $BoplFixDll).VersionInfo.FileVersion)

    $bundle = Join-Path $dist "BoplUnbound-v$ver.zip"
    Remove-Item $bundle -ErrorAction SilentlyContinue
    $sevenZip = "C:\Program Files\7-Zip\7z.exe"
    if (Test-Path $sevenZip) {
        & $sevenZip a -tzip $bundle (Join-Path $stage "*") | Out-Null
    } else {
        Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $bundle -Force
    }
    Remove-Item $stage -Recurse -Force
    Write-Host "Assembled one-click bundle -> dist\BoplUnbound-v$ver.zip"
} else {
    Write-Host "No BepInEx_win_x64_*.zip found in repo root; skipped bundle. Place one there to build it."
}

# Tiny single-file installer .exe via IExpress (built into Windows). ~0.8 MB.
# It runs installer/install.ps1, which auto-detects the game, prompts, auto-elevates, and extracts the bundle.
$bundle   = Join-Path $dist "BoplUnbound-v$ver.zip"
$iexpress = Join-Path $env:WINDIR "System32\iexpress.exe"
if ((Test-Path $bundle) -and (Test-Path $iexpress)) {
    Write-Host "Building installer with IExpress..."
    $isrc = Join-Path $repo "installer\_iexpress_src"
    Remove-Item $isrc -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $isrc | Out-Null
    Copy-Item (Join-Path $repo "installer\install.ps1") (Join-Path $isrc "install.ps1") -Force
    Copy-Item $bundle (Join-Path $isrc "BoplUnbound-v$ver.zip") -Force

    $exeOut = Join-Path $dist "BoplUnbound-Installer.exe"
    Remove-Item $exeOut -Force -ErrorAction SilentlyContinue
    # IExpress refuses to run, without saying so, if an interrupted build left its ~*.CAB behind.
    Get-ChildItem $dist -Filter "~*.CAB" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    $sed = Join-Path $isrc "boplunbound.sed"
    $sedLines = @(
        '[Version]', 'Class=IEXPRESS', 'SEDVersion=3',
        '[Options]', 'PackagePurpose=InstallApp', 'ShowInstallProgramWindow=0', 'HideExtractAnimation=1',
        'UseLongFileName=1', 'InsideCompressed=0', 'CAB_FixedSize=0', 'CAB_ResvCodeSigning=0', 'RebootMode=N',
        'InstallPrompt=%InstallPrompt%', 'DisplayLicense=%DisplayLicense%', 'FinishMessage=%FinishMessage%',
        'TargetName=%TargetName%', 'FriendlyName=%FriendlyName%', 'AppLaunched=%AppLaunched%',
        'PostInstallCmd=%PostInstallCmd%', 'AdminQuietInstCmd=', 'UserQuietInstCmd=', 'SourceFiles=SourceFiles',
        '[Strings]', 'InstallPrompt=', 'DisplayLicense=', 'FinishMessage=',
        "TargetName=$exeOut", 'FriendlyName=Bopl Unbound Installer',
        'AppLaunched=powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File install.ps1',
        'PostInstallCmd=<None>',
        '[SourceFiles]', "SourceFiles0=$isrc\", '[SourceFiles0]', 'install.ps1=', "BoplUnbound-v$ver.zip="
    )
    $sedLines | Set-Content -Path $sed -Encoding ascii   # Set-Content writes CRLF (required by IExpress)
    Start-Process $iexpress -ArgumentList "/N", "/Q", $sed -Wait
    Remove-Item $isrc -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path $exeOut) { Write-Host ("Built installer -> dist\BoplUnbound-Installer.exe ({0} KB)" -f [math]::Round((Get-Item $exeOut).Length/1KB)) }
    else { Write-Host "IExpress did not produce the installer." }
} else {
    Write-Host "Skipped installer (need the bundle zip in dist and IExpress on Windows)."
}

# Your own last step, if you want one (copying the installer somewhere...): build.local.ps1, which git ignores.
$localStep = Join-Path $repo "build.local.ps1"
if (Test-Path $localStep) { & $localStep -Dist $dist }

Write-Host "Done. Release artifacts are in dist\ : BoplUnbound-Installer.exe, BoplUnbound-v$ver.zip, BoplUnbound.dll"
