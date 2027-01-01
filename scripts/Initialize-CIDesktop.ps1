# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Configures only an ephemeral hosted runner; local desktops use their own setup.
#requires -Version 7.4
param([ValidateSet('x64', 'ARM64')][string] $Platform = 'x64', [switch] $Production, [switch] $WideDisplay)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Desktop CI setup requires a disposable GitHub-hosted runner.' }
. (Join-Path $PSScriptRoot '../src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
$repo = Split-Path $PSScriptRoot -Parent
$evidence = Join-Path $repo 'artifacts/ci-desktop'
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $evidence) -Force
Add-Type -AssemblyName System.Windows.Forms
$session = (Get-Process -Id $PID).SessionId
$interactive = [Environment]::UserInteractive
# The E2E geometry fixtures resize real windows beyond the default 1024x768 desktop.
if ($WideDisplay -and $interactive -and $session -ne 0) {
    Set-DisplayResolution -Width 1920 -Height 1080 -Force
}
$screens = @([Windows.Forms.Screen]::AllScreens)
[ordered]@{
    OS = [Environment]::OSVersion.VersionString
    Architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    Interactive = $interactive
    SessionId = $session
    Elevated = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    Screens = @($screens | ForEach-Object { $_.Bounds.ToString() })
} | ConvertTo-Json | Tee-Object -LiteralPath ('FileSystem::' + (Join-Path $evidence 'environment.json'))
if (!$interactive -or $session -eq 0) { throw 'UI tests require an interactive desktop session.' }
if ($WideDisplay -and !($screens | Where-Object { $_.Primary -and $_.Bounds.Width -eq 1920 -and $_.Bounds.Height -eq 1080 })) {
    throw 'The hosted E2E desktop must report a 1920x1080 primary display for the geometry fixtures.'
}

# This disposable desktop belongs to the input tests. Let their driver switch
# between its two verified windows without the user's foreground-lock delay.
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class CiDesktopSettings {
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    public static extern bool Get(uint action, uint parameter, out uint value, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    public static extern bool Set(uint action, uint parameter, IntPtr value, uint flags);
}
'@
$before = 0u
$after = 0u
if (![CiDesktopSettings]::Get(0x2000, 0, [ref]$before, 0) -or
    ![CiDesktopSettings]::Set(0x2001, 0, [IntPtr]::Zero, 0) -or
    ![CiDesktopSettings]::Get(0x2000, 0, [ref]$after, 0) -or $after -ne 0) {
    throw 'Cannot configure the hosted desktop foreground-lock timeout for input tests.'
}
@{ ForegroundLockMillisecondsBefore = $before; ForegroundLockMillisecondsAfter = $after } |
    ConvertTo-Json | Tee-Object -LiteralPath ('FileSystem::' + (Join-Path $evidence 'foreground.json'))

$policy = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock'
if (!(Test-Path -LiteralPath $policy)) { $null = New-Item -Path $policy -Force }
$null = New-ItemProperty -Path $policy -Name AllowDevelopmentWithoutDevLicense -Value 1 -PropertyType DWord -Force
[xml] $versions = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'Directory.Packages.props'))
$xamlVersion = @($versions.Project.ItemGroup.PackageVersion | Where-Object Include -eq 'Microsoft.UI.Xaml').Version
if (!$xamlVersion) { throw 'The central Microsoft.UI.Xaml package version is missing.' }
# NuGet environment paths use the native process namespace; relative values
# follow the process working directory, never a caller-owned PowerShell drive.
$packages = if ($env:NUGET_PACKAGES) { [IO.Path]::GetFullPath($env:NUGET_PACKAGES) } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$xaml = Join-Path $packages "microsoft.ui.xaml/$xamlVersion/tools/AppX/$Platform/Release/Microsoft.UI.Xaml.2.8.appx"
$sdk = Join-Path ${env:ProgramFiles(x86)} 'Microsoft SDKs/Windows Kits/10/ExtensionSDKs/Microsoft.VCLibs/14.0/Appx'
$frameworks = @(
    (Join-Path $sdk "Retail/$Platform/Microsoft.VCLibs.$Platform.14.00.appx"),
    (Join-Path $sdk "Debug/$Platform/Microsoft.VCLibs.$Platform.Debug.14.00.appx"), $xaml)
if ($Production) {
    $storeVersion = @($versions.Project.ItemGroup.PackageVersion | Where-Object Include -eq 'Microsoft.Services.Store.Engagement').Version
    if (!$storeVersion) { throw 'The central Store Engagement package version is missing.' }
    $frameworks += Join-Path $packages "microsoft.services.store.engagement/$storeVersion/SDK/Windows Kits/10/ExtensionSDKs/Microsoft.Services.Store.Engagement/10.0/Appx/$Platform/Microsoft.Services.Store.Engagement.$Platform.10.0.appx"
}
foreach ($package in $frameworks) {
    if (!(Test-Path -LiteralPath ('FileSystem::' + $package) -PathType Leaf)) { throw "Missing test framework: $package" }
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
        try { [xml] $manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    }
    finally { $archive.Dispose() }
    $identity = $manifest.Package.Identity
    $installed = @(Get-AppxPackage -Name $identity.Name | Where-Object {
        $_.Architecture -ieq $Platform -and $_.Publisher -eq $identity.Publisher -and
        [version]$_.Version -ge [version]$identity.Version
    })
    if (!$installed.Count) { Add-AppxPackage -Path (ConvertTo-FileSystemAppxPath $package) }
}
Write-Output 'UI test desktop and framework packages are ready.'
