# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

param([switch] $InstallMissing)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'DevBuildTools.ps1')
$hostPlatform = Get-DevHostPlatform
# vswhere -all intentionally retains incomplete instances for in-place repair.
# Prefer a complete installation, without letting malformed optional metadata
# prevent an otherwise usable instance from reaching actual tool validation.
$instance = Get-DevVSInstances | Sort-Object -Property @(
    @{ Expression = { $_.isComplete -eq $true }; Descending = $true },
    @{ Expression = {
        $parsedVersion = $null
        if ([version]::TryParse([string]$_.installationVersion, [ref]$parsedVersion)) { $parsedVersion }
        else { [version]'0.0' }
    }; Descending = $true },
    @{ Expression = {
        $date = $_.installDate
        # PS7 may deserialize an ISO JSON date into DateTime; PS5 retains text.
        # Never round-trip typed dates through a culture-dependent display string.
        if ($date -is [DateTimeOffset]) { $date.ToUniversalTime() }
        elseif ($date -is [DateTime]) {
            if ($date.Kind -eq [DateTimeKind]::Unspecified) { $date = [DateTime]::SpecifyKind($date, [DateTimeKind]::Utc) }
            [DateTimeOffset]::new($date).ToUniversalTime()
        }
        else {
            $parsedDate = [DateTimeOffset]::MinValue
            $styles = [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal
            if ([DateTimeOffset]::TryParse([string]$date, [Globalization.CultureInfo]::InvariantCulture, $styles, [ref]$parsedDate)) { $parsedDate }
            else { [DateTimeOffset]::MinValue }
        }
    }; Descending = $true }
) | Select-Object -First 1
$installation = $instance.installationPath
if (!$installation) { throw 'Visual Studio 2026 18.0 or later is required by .NET SDK 10.0.404.' }
$msbuild = Join-Path $installation 'MSBuild\Current\Bin\MSBuild.exe'
if ($hostPlatform -eq 'ARM64') {
    $nativeMSBuild = Join-Path $installation 'MSBuild\Current\Bin\arm64\MSBuild.exe'
    if (Test-Path -LiteralPath ('FileSystem::' + $nativeMSBuild) -PathType Leaf) { $msbuild = $nativeMSBuild }
}
$project = Join-Path $PSScriptRoot '..\src\Notepads.Editor\WinUIEditor\Notepads.Editor.vcxproj'
$solutionDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src\'))

function Test-UwpCppTools {
    $complete = $true
    foreach ($platform in @('Win32', 'x64', 'arm64')) {
        $architecture = if ($platform -eq 'Win32') { 'x86' } else { $platform }
        $result = $null
        try {
            $result = Invoke-DevNativeCapture $msbuild @($project, '/nologo', '/verbosity:quiet', '/p:Configuration=Release',
                "/p:Platform=$platform", "/p:SolutionDir=$solutionDirectory",
                '/getProperty:PlatformToolset,VCToolsInstallDir,VCTargetsPath,VCToolsVersion,VCToolArchitecture') (Split-Path $PSScriptRoot -Parent)
            if ($result.ExitCode -ne 0) { throw "MSBuild exited with $($result.ExitCode)." }
            $properties = ($result.Stdout | ConvertFrom-Json).Properties
            $installationRoot = [IO.Path]::GetFullPath($installation).TrimEnd('\') + '\'
            foreach ($directory in @($properties.VCToolsInstallDir, $properties.VCTargetsPath)) {
                if (!$directory -or ![IO.Path]::GetFullPath($directory).StartsWith($installationRoot, [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'The selected compiler and targets must come from Visual Studio 2026.'
                }
            }
            if ($properties.PlatformToolset -ne 'v145' -or !$properties.VCToolsVersion) {
                throw 'The native project requires the v145 toolset.'
            }
            # Match the evaluated project; another host's installed compiler
            # cannot fill a missing target in the host MSBuild actually chose.
            $compilerHost = Resolve-DevCppCompilerHost $properties.VCToolArchitecture
            $requiredFiles = @(
                (Join-Path $properties.VCToolsInstallDir "bin\Host$compilerHost\$architecture\cl.exe"),
                (Join-Path $properties.VCToolsInstallDir "lib\$architecture\libcpmt.lib"),
                (Join-Path $properties.VCToolsInstallDir "lib\$architecture\uwp\vccorlib.lib"),
                (Join-Path $properties.VCTargetsPath "Platforms\$platform\PlatformToolsets\v145\Toolset.props"),
                (Join-Path $properties.VCTargetsPath "Platforms\$platform\PlatformToolsets\v145\Toolset.targets")
            )
            foreach ($file in $requiredFiles) {
                if (!(Test-Path -LiteralPath ('FileSystem::' + $file) -PathType Leaf)) { throw "Missing build tool: $file" }
            }
            Write-Host "$architecture uses Host$compilerHost v145 $($properties.VCToolsVersion) from $($properties.VCToolsInstallDir)."
        } catch {
            Write-Host "$platform tool validation failed: $_"
            if ($result) { Write-Host "$($result.Stdout) $($result.Stderr)" }
            $complete = $false
        }
    }
    return $complete
}

if (!(Test-UwpCppTools)) {
    if (!$InstallMissing) { throw 'Install the latest x86, x64 and ARM64 C++ tools and UWP libraries, or use -InstallMissing.' }
    if ($instance.isRebootRequired) { throw 'Setup requires a Windows restart. Restart, then run Initialize-BuildTools.ps1 again.' }
    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\setup.exe'
    $arguments = @('modify', '--installPath', $installation, '--quiet', '--norestart',
        '--add', 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64',
        '--add', 'Microsoft.VisualStudio.Component.VC.Tools.ARM64',
        '--add', (Get-DevUwpCppComponentGroup $instance.productId),
        '--add', 'Microsoft.VisualStudio.Component.UWP.VC.ARM64')
    $setupExitCode = Invoke-DevElevatedProcess $installer $arguments -AllowRebootRequired -RestartScript 'Initialize-BuildTools.ps1'
    if (!(Test-UwpCppTools)) {
        if ($setupExitCode -eq 3010) { throw 'Setup requires a Windows restart before the tools are usable. Restart, then run Initialize-BuildTools.ps1 again.' }
        throw 'Matching v145 compilers, targets and UWP libraries are required for every architecture.'
    }
}
Write-Output 'C++ compilers and UWP libraries are available for x86, x64 and ARM64.'
