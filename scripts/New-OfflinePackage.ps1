# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('x86', 'x64', 'ARM64')][string[]] $Platform = @('x64', 'ARM64'),
    [string] $OutputDirectory = [Environment]::GetFolderPath('Desktop'),
    [string[]] $PackageRoot = @(),
    [switch] $AsDirectory,
    [switch] $NoInstall
)
$ErrorActionPreference = 'Stop'
# A known-folder default is native; explicit arguments retain PSDrive semantics.
if (!$PSBoundParameters.ContainsKey('OutputDirectory')) { $OutputDirectory = 'FileSystem::' + $OutputDirectory }
. (Join-Path $PSScriptRoot 'DevBuildTools.ps1')
. (Join-Path $PSScriptRoot 'TestBuildIdentity.ps1')
$OutputDirectory = Resolve-DevFileSystemPath $OutputDirectory
if ($PackageRoot.Count) { $PackageRoot = @($PackageRoot | ForEach-Object { Resolve-DevFileSystemPath $_ }) }
$repo = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..'))
Push-Location -LiteralPath ('FileSystem::' + $repo)
try {
$sourceHashes = Get-TestSourceHashes Product
if (@($Platform | Select-Object -Unique).Count -ne $Platform.Count -or
    ($PackageRoot.Count -and $PackageRoot.Count -ne $Platform.Count)) {
    throw 'Supply unique platforms and, when reusing CI builds, one package root per platform in the same order.'
}
function Assert-OfflinePackageSources([string] $Root) {
    if (!(Test-Path -LiteralPath ('FileSystem::' + $Root) -PathType Container)) {
        throw 'Reused CI package root is missing or not a directory.'
    }
    $receipt = Join-Path (Split-Path $Root -Parent) 'sources.json'
    if (!(Test-Path -LiteralPath ('FileSystem::' + $receipt) -PathType Leaf)) { throw 'Reused CI packages require their source fingerprint receipt.' }
    $recorded = Get-Content -LiteralPath ('FileSystem::' + $receipt) -Raw -Force | ConvertFrom-Json
    $properties = @($recorded.PSObject.Properties)
    if ($properties.Count -ne $sourceHashes.Count -or @($properties | Where-Object { !$sourceHashes.Contains($_.Name) -or $sourceHashes[$_.Name] -cne $_.Value }).Count) {
        throw 'Reused CI packages do not match the current product sources.'
    }
}
foreach ($packages in $PackageRoot) { Assert-OfflinePackageSources $packages }

$commit = (& git -C $repo rev-parse --short HEAD)
if ($LASTEXITCODE) { throw 'Cannot identify the source commit.' }
$buildId = [Guid]::NewGuid().ToString('N')
$run = Join-Path $repo "artifacts/offline/$buildId"
$bundle = if ($AsDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $run 'Notepads-V2-Offline' }
if (Test-Path -LiteralPath ('FileSystem::' + $bundle)) { throw 'Offline output already exists. Choose a new directory to avoid mixing builds.' }
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $bundle) -Force
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $run) -Force

function Get-ProductionPayload([string] $Root, [string] $Architecture) {
    $uploads = @(Get-ChildItem -LiteralPath ('FileSystem::' + $Root) -Recurse -File -Force | Where-Object Extension -in '.msixupload', '.appxupload')
    if ($uploads.Count -ne 1) { throw 'Expected exactly one fresh Production upload package.' }
    $archive = [IO.Compression.ZipFile]::OpenRead($uploads[0].FullName)
    try {
        $bundles = @($archive.Entries | Where-Object Name -Match '\.(msixbundle|appxbundle)$')
        if ($bundles.Count -ne 1) { throw 'Expected exactly one bundle in the upload package.' }
        $bundlePath = Join-Path $run "production-$Architecture.msixbundle"
        [IO.Compression.ZipFileExtensions]::ExtractToFile($bundles[0], $bundlePath)
    } finally { $archive.Dispose() }
    $archive = [IO.Compression.ZipFile]::OpenRead($bundlePath)
    try {
        $entry = $archive.GetEntry('AppxMetadata/AppxBundleManifest.xml')
        if (!$entry) { throw 'Missing bundle manifest.' }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $payloads = @($manifest.Bundle.Packages.Package)
        # A loose layout must contain all resources. Never silently discard a
        # language/scale resource pack while extracting an application payload.
        if ($payloads.Count -ne 1 -or $payloads[0].Type -ne 'application' -or $payloads[0].Architecture -ine $Architecture) {
            throw 'Offline output requires one architecture with all resources in its main package; disable auto resource splitting.'
        }
        $payload = Join-Path $run "production-$Architecture.msix"
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($payloads[0].FileName), $payload)
        return $payload
    } finally { $archive.Dispose() }
}

$builds = @()
foreach ($architecture in $Platform | Select-Object -Unique) {
    if ($PackageRoot) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $packages = $PackageRoot[[array]::IndexOf($Platform, $architecture)]
        # Revalidate immediately before consuming reused artifacts as well.
        Assert-OfflinePackageSources $packages
        $payload = Get-ProductionPayload $packages $architecture
        $layout = Join-Path $run "app-$architecture"
        Expand-DevPackageLayout $payload $layout
        $build = [pscustomobject]@{ Platform = $architecture; Configuration = 'Production'; Layout = $layout; Package = $payload; PackageRoot = $packages }
    }
    else {
        $build = & (Join-Path $PSScriptRoot 'Run-Dev.ps1') -Platform $architecture -Configuration Production -BuildOnly -PassThru -NoInstall:$NoInstall
    }
    if (!$build.Layout -or $build.Platform -ne $architecture) { throw 'The development build did not return a matching layout.' }
    & (Join-Path $PSScriptRoot 'Test-AppPackage.ps1') -Path ('FileSystem::' + $build.Package) -ExpectedArchitectures @($architecture) | Write-Host
    $app = Join-Path $bundle "App/$architecture"
    $frameworks = Join-Path $bundle "Dependencies/$architecture"
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $frameworks) -Force
    Copy-Item -LiteralPath ('FileSystem::' + $build.Layout) -Destination ('FileSystem::' + $app) -Recurse
    if ($PackageRoot) {
        Add-DevDocumentAssetBroker $app (Join-Path $packages 'DocumentAssets/Notepads.DocumentAssets.exe')
    }
    [xml]$manifest = [IO.File]::ReadAllText((Join-Path $app 'AppxManifest.xml'))
    Assert-DevManifest $manifest $architecture '19282JackieLiu.Notepads-Beta'
    if ($builds.Count -and $manifest.Package.Identity.Version -ne $version) { throw 'Offline architectures must have the same version.' }
    $version = $manifest.Package.Identity.Version
    $number = 0
    foreach ($framework in Get-OfflineFrameworks $manifest $build.PackageRoot $architecture) {
        $path = $framework.Path
        Copy-Item -LiteralPath ('FileSystem::' + $path) -Destination ('FileSystem::' + (Join-Path $frameworks ("$number-" + [IO.Path]::GetFileName($path))))
        $number++
    }
    $builds += $build
}
$after = Get-TestSourceHashes Product
if ($sourceHashes.Count -ne $after.Count -or @($sourceHashes.Keys | Where-Object { $sourceHashes[$_] -ne $after[$_] }).Count) {
    throw 'Product sources changed during packaging; do not distribute mixed builds.'
}
Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'DevBuildTools.ps1')) -Destination ('FileSystem::' + $bundle)
Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'Install-Offline.ps1')) -Destination ('FileSystem::' + (Join-Path $bundle 'Install.ps1'))
Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'OfflineDeployment.ps1')) -Destination ('FileSystem::' + $bundle)
Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'LICENSE.txt')) -Destination ('FileSystem::' + $bundle)
$launcher = @'
@echo off
setlocal DisableDelayedExpansion
set "shell=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "shell=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
"%shell%" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1" -Interactive
set "result=%errorlevel%"
echo.
if not "%result%"=="0" echo Installation failed. See the error above.
pause
exit /b %result%
'@
[IO.File]::WriteAllText((Join-Path $bundle 'Start.cmd'), $launcher.Replace("`r`n", "`n").Replace("`n", "`r`n"), [Text.Encoding]::ASCII)
$instructions = @"
Notepads V2 offline build for testing
Version: $($manifest.Package.Identity.Version) | Source: $commit
Architectures: $($builds.Platform -join ', ')

1. Extract the ENTIRE ZIP to a new short local path to avoid Windows PowerShell
   path length limits. Avoid linked and cloud-synced folders.
   Do not overwrite an old extraction. Keep the exact ZIP until cleanup is done.
2. Save your work and close Notepads, then double-click Start.cmd.
3. If Windows Developer Mode is disabled, Windows asks for administrator approval.
   An organization policy may block this setting; the installer then stops.
4. If Notepads does not open automatically, open it from the Start menu.
   Windows uses a copy in %LOCALAPPDATA%\Programs\Notepads\versions.
   You can now delete this new extraction. Keep older folders until you verify your work.
5. To update, close Notepads and use a higher four-part version of the same
   architecture. A newer CI run may still have the same version. Do not uninstall.
   After an interrupted install, retry with the exact ZIP or a higher version.
   For DependencyIssue, close Notepads and rerun this same ZIP to repair missing frameworks.
   For a legacy extraction, confirm the migration only after saving and backing up your work.

No internet, Visual Studio, Build Tools, .NET installation or signing certificate
is needed on the test machine. All framework dependencies are included.
Windows 11 version 21H2 (build 22000) or later. A compatible architecture is selected automatically.
The script makes no download requests. Windows certificate/security policy can
still prevent deployment on a particular offline or managed machine.

This is the Production Native AOT build, displayed as Notepads (no -Dev label).
Package identity: 19282JackieLiu.Notepads-Beta. This test installer refuses to
replace Store installations. Other Notepads identities have separate data.
Back up important documents before installing. If Windows reports a package identity
or version conflict, stop. This script leaves the existing app in place.
It does not uninstall apps, reset data or forcibly close running applications.

Validation only (no changes):
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -CheckOnly
Install without launching: add -NoLaunch instead.
Optional cleanup after you have verified your drafts:
Keep or re-extract the CURRENT ZIP and run this from its folder:
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -NoLaunch -CleanPrevious
Your original legacy extraction and app data remain untouched.

Normal removal: Windows Settings > Apps > Installed apps > Notepads > Uninstall.
Back up your work first. Uninstalling can remove app data but leave managed files.
Use -CleanPrevious before uninstalling if desired. After uninstalling, confirm
the app is no longer registered or running before removing any remaining managed
version folders. Never delete the whole Programs or Notepads tree.
Send the source ID, Windows version, architecture and exact error when reporting bugs.
"@
[IO.File]::WriteAllText((Join-Path $bundle 'README.txt'), $instructions, [Text.UTF8Encoding]::new($true))
$bundleRoot = $bundle.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$files = @(Get-ChildItem -LiteralPath ('FileSystem::' + $bundle) -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
    [ordered]@{ Path = $_.FullName.Substring($bundleRoot.Length).Replace('\', '/'); Sha256 = (Get-FileHash -LiteralPath ('FileSystem::' + $_.FullName) -Algorithm SHA256).Hash }
})
$info = [ordered]@{ Format = 1; Version = $manifest.Package.Identity.Version; Commit = $commit; Platforms = @($builds.Platform); Files = $files }
$info | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $bundle 'bundle.json')) -Encoding utf8
$sourceHashes | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $run 'sources.json')) -Encoding utf8
$builds | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $run 'builds.json')) -Encoding utf8

# CI validates all three architectures on its x64 runner without deploying them.
Push-Location -LiteralPath ('FileSystem::' + $bundle)
try {
    foreach ($architecture in $Platform | Select-Object -Unique) {
        & .\Install.ps1 -CheckOnly -Platform $architecture | Write-Host
    }
} finally { Pop-Location }
if ($AsDirectory) { Write-Output $bundle; return }

$null = New-Item -ItemType Directory -Path ('FileSystem::' + $OutputDirectory) -Force
$name = 'Notepads-V2-Offline-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + $commit + '.zip'
$zip = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) $name
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($bundle, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
$hash = (Get-FileHash -LiteralPath ('FileSystem::' + $zip) -Algorithm SHA256).Hash
[IO.File]::WriteAllText(($zip + '.sha256'), "$hash  $name`r`n", [Text.Encoding]::ASCII)
Write-Output "Offline package: $zip"
Write-Output "SHA-256: $hash"
} finally { Pop-Location }
