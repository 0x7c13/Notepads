# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Copied to the root of the offline distribution by New-OfflinePackage.ps1.
#requires -Version 5.1
[CmdletBinding()]
param(
    [switch] $CheckOnly, [switch] $NoLaunch, [switch] $Interactive, [switch] $MigrateLegacy, [switch] $CleanPrevious,
    [ValidateSet('Auto', 'x86', 'x64', 'ARM64')][string] $Platform = 'Auto'
)
$ErrorActionPreference = 'Stop'
# PS7 parents can pass their module search paths to a Windows PowerShell child.
# Resolve verification commands from this engine before reading untrusted bundles.
if ($PSVersionTable.PSVersion.Major -lt 6) {
    Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1') -replace '([`*?\[\]])', '`$1')) -Force
    Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Security/Microsoft.PowerShell.Security.psd1') -replace '([`*?\[\]])', '`$1')) -Force
}
if ([Environment]::OSVersion.Platform -ne 'Win32NT') { throw 'This package requires Windows.' }
$root = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') + '\'
function Assert-OfflinePath([string] $Path) {
    for ($part = [IO.Path]::GetFullPath($Path); $part; $part = [IO.Path]::GetDirectoryName($part)) {
        try { $attributes = [IO.File]::GetAttributes($part) }
        catch [IO.FileNotFoundException] { continue }
        catch [IO.DirectoryNotFoundException] { continue }
        if ($attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Offline path contains a reparse point: $part. Extract to a local folder outside synced or linked directories." }
    }
}
function Get-OfflineFiles([string] $Directory) {
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($Directory)) {
        $attr = [IO.File]::GetAttributes($entry)
        if ($attr -band [IO.FileAttributes]::ReparsePoint) { throw "Offline path contains a reparse point: $entry" }
        if ($attr -band [IO.FileAttributes]::Directory) { Get-OfflineFiles $entry }
        else { $entry }
    }
}
function Test-OfflinePlatforms($Platforms) {
    if ($Platforms -isnot [array] -or !$Platforms.Count) { return $false }
    $seen = @{}
    foreach ($name in $Platforms) {
        if ($name -isnot [string] -or $name -notin @('x86', 'x64', 'ARM64') -or $seen[$name]) { return $false }
        $seen[$name] = $true
    }
    return $true
}
Assert-OfflinePath ([IO.Path]::Combine($root, 'bundle.json'))
Push-Location -LiteralPath ('FileSystem::' + $root)
try {
# CI writes UTF-8 without a BOM. Windows PowerShell otherwise uses the system code page.
$info = [IO.File]::ReadAllText((Join-Path $root 'bundle.json')) | ConvertFrom-Json
if (($info.Format -isnot [int] -and $info.Format -isnot [long]) -or $info.Format -ne 1 -or
    $info.Version -isnot [string] -or !$info.Files -or !(Test-OfflinePlatforms $info.Platforms)) {
    throw 'Invalid offline bundle metadata.'
}
$listed = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

# These hashes detect damaged/incomplete extraction; they are not a signature.
# Validate every bundled file before loading helpers or changing system settings.
foreach ($file in $info.Files) {
    if ($file.Path -isnot [string] -or $file.Sha256 -isnot [string] -or
        !$file.Path -or [IO.Path]::IsPathRooted($file.Path) -or $file.Path.Contains(':') -or $file.Sha256 -notmatch '^[0-9A-Fa-f]{64}$') {
        throw 'Invalid offline bundle file entry.'
    }
    $path = [IO.Path]::GetFullPath([IO.Path]::Combine($root, $file.Path))
    Assert-OfflinePath $path
    if (!$path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -or !$listed.Add($path) -or
        !(Test-Path -LiteralPath ('FileSystem::' + $path) -PathType Leaf) -or (Get-FileHash -LiteralPath ('FileSystem::' + $path) -Algorithm SHA256).Hash -ine $file.Sha256) {
        throw "Offline bundle is incomplete or damaged: $($file.Path). Extract the entire ZIP again."
    }
}
foreach ($file in Get-OfflineFiles $root) {
    if ($file -ine (Join-Path $root 'bundle.json') -and !$listed.Contains($file)) {
        throw "Offline bundle contains an unlisted file: $file. Extract to a new folder."
    }
}
$helper = Join-Path $root 'DevBuildTools.ps1'
if (!$listed.Contains($helper)) { throw 'Offline bundle does not list its required verified helper.' }
# The current directory was entered literally. Keep user-supplied directory
# names out of Windows PowerShell 5.1's wildcard command resolution.
. .\DevBuildTools.ps1
$deployment = Join-Path $root 'OfflineDeployment.ps1'
if (!$listed.Contains($deployment)) { throw 'Offline bundle does not list its deployment helper.' }
. .\OfflineDeployment.ps1
$hostPlatform = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
if ($Platform -eq 'Auto') {
    # CheckOnly is deliberately independent of installed applications.
    $registered = $null
    if (!$CheckOnly) {
        $existing = Get-OfflineRegistration '' 'CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804'
        if ($existing) { $registered = [string]$existing.Architecture }
    }
    $Platform = Select-OfflinePlatform $hostPlatform ([Environment]::OSVersion.Version.Build) $info.Platforms $registered
}
if ($Platform -notin $info.Platforms) { throw "This ZIP does not include $Platform. Included: $($info.Platforms -join ', ')." }
if (!$CheckOnly -and $Platform -ine $hostPlatform -and $Platform -ne 'x86' -and
    !($Platform -eq 'x64' -and $hostPlatform -eq 'Arm64' -and [Environment]::OSVersion.Version.Build -ge 22000)) {
    throw "The $Platform application cannot run on $hostPlatform Windows."
}
$layout = Join-Path $root "App/$platform"
$dependencies = Join-Path $root "Dependencies/$platform"
[xml]$manifest = [IO.File]::ReadAllText((Join-Path $layout 'AppxManifest.xml'))
Assert-DevManifest $manifest $platform '19282JackieLiu.Notepads-Beta'
if (!$listed.Contains((Join-Path $layout 'Notepads.exe'))) { throw 'Missing required offline application file: Notepads.exe' }
$bridge = $manifest.Package.Applications.Application.Extensions.ChildNodes |
    Where-Object Category -eq 'windows.fullTrustProcess'
if ($bridge) {
    $bridgeName = 'Notepads.DocumentAssets.exe'
    $bridgePath = Join-Path $layout $bridgeName
    if (@($bridge).Count -ne 1 -or $bridge.Executable -ne $bridgeName -or !$listed.Contains($bridgePath)) {
        throw 'Invalid offline desktop bridge declaration or missing executable.'
    }
    Assert-DevNativeImage ([IO.File]::OpenRead($bridgePath)) $bridgeName $platform
}
if ($manifest.Package.Identity.Version -ne $info.Version -or
    $manifest.Package.Applications.Application.VisualElements.DisplayName -ne 'Notepads') { throw 'Offline version or display name does not match Production.' }
$minimum = [version]$manifest.Package.Dependencies.TargetDeviceFamily.MinVersion
if ([Environment]::OSVersion.Version -lt $minimum) { throw "This package requires Windows 11 (minimum OS version $minimum) or later." }
$null = Get-OfflineFrameworks $manifest $dependencies $platform
Write-Host "Verified offline Notepads $($info.Version) / $platform / source $($info.Commit)."
if (Test-DevRegistrationEnabled) { Write-Host 'Windows Developer Mode: enabled.' }
else { Write-Host 'Windows Developer Mode: disabled; installation will request administrator approval to enable it.' }
if ($CheckOnly) { Write-Output 'PASS: Offline files, architecture and dependencies verified; no installation or launch performed.'; return }

$package = Install-OfflineLayout -Layout $layout -Dependencies $dependencies -Platform $Platform -Info $info -Manifest $manifest -Interactive:$Interactive -MigrateLegacy:$MigrateLegacy -CleanPrevious:$CleanPrevious
Write-Host "Installed Notepads $($package.Version) in $($package.InstallLocation). Keep the ZIP for maintenance. After closing the installer you may delete this extraction: $root"
if (!$NoLaunch) {
    $appId = $package.PackageFamilyName + '!App'
    Start-Process -FilePath (Join-Path $env:SystemRoot 'explorer.exe') -ArgumentList (ConvertTo-DevProcessArgument "shell:AppsFolder\$appId") -WindowStyle Hidden
    Write-Host 'Launch requested. You can also open Notepads from the Start menu.'
}
} finally { Pop-Location }
