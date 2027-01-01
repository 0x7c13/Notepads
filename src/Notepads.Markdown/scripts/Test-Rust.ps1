# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE file in the project root for license information.
# ---------------------------------------------------------------------------------------------

[CmdletBinding()]
param(
    [ValidateSet('All', 'Core', 'Interop', 'Svg', 'Math', 'Diagrams')]
    [string] $Layer = 'All',
    [ValidateSet('i686-pc-windows-msvc', 'x86_64-pc-windows-msvc', 'aarch64-pc-windows-msvc')]
    [string] $Target = 'x86_64-pc-windows-msvc',
    [string] $TargetDirectory
)

$ErrorActionPreference = 'Stop'
$moduleRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'RustToolchain.ps1')
$previousTarget = $env:CARGO_TARGET_DIR
if ($TargetDirectory) {
    $TargetDirectory = Resolve-OrdinaryFileSystemPath $TargetDirectory 'TargetDirectory requires a filesystem path.'
}
elseif ($previousTarget) {
    $targetFailure = 'CARGO_TARGET_DIR requires a native filesystem path.'
    if ([string]::IsNullOrWhiteSpace($previousTarget)) { throw $targetFailure }
    # Cargo's inherited environment uses native process-relative path semantics.
    # Admit raw absolute, UNC, and extended spellings before ordinary normalization;
    # anchor only native process-relative, root-relative, and drive-relative inputs.
    $nativeTarget = $previousTarget
    $isAbsoluteDos = $nativeTarget -cmatch '^[A-Za-z]:[\\/]'
    $isUncOrDevice = $nativeTarget -match '^[\\/]{2}'
    $isDriveRelative = !$isAbsoluteDos -and ($nativeTarget -cmatch '^[A-Za-z]:')
    $isRootRelative = !$isUncOrDevice -and ($nativeTarget -match '^[\\/]')
    $isProviderOrNamed = !$isAbsoluteDos -and !$isUncOrDevice -and !$isDriveRelative -and
        ($nativeTarget.Contains('::') -or $nativeTarget -match '^[^\\/:]+:')
    if ($isProviderOrNamed -or $nativeTarget -match '^\s+[\\/]{2}') {
        throw $targetFailure
    }
    if (!$isAbsoluteDos -and !$isUncOrDevice) {
        $candidateTarget = if ($isDriveRelative -or $isRootRelative) {
            $nativeTarget
        }
        else {
            [IO.Path]::Combine([Environment]::CurrentDirectory, $nativeTarget)
        }
        try { $nativeTarget = [IO.Path]::GetFullPath($candidateTarget) }
        catch { throw $targetFailure }
    }
    $TargetDirectory = Resolve-OrdinaryFileSystemPath ('FileSystem::' + $nativeTarget) $targetFailure
}
if (!$TargetDirectory)
{
    $sha = [Security.Cryptography.SHA256]::Create()
    try
    {
        $fingerprint = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($moduleRoot)))).Replace('-', '').Substring(0, 16)
    }
    finally { $sha.Dispose() }
    $TargetDirectory = Join-Path $env:USERPROFILE ".notepads-build/MarkdownTests/$fingerprint"
}

$rustPolicy = Read-MarkdownRustPolicy ('FileSystem::' + $moduleRoot)
$channel = $rustPolicy.Channel
$cargoPath = Find-MarkdownCargo
$previousToolchain = $env:RUSTUP_TOOLCHAIN
Push-Location -LiteralPath ('FileSystem::' + $moduleRoot)
try
{
    # Keep compiler selection consistent with the verified checked-in policy.
    $env:RUSTUP_TOOLCHAIN = $channel
    if ($Layer -in @('Core', 'All'))
    {
        & (Join-Path $PSScriptRoot 'Test-FixedAssets.ps1') -Check All
    }
    $env:CARGO_TARGET_DIR = $TargetDirectory
    $common = @('test', '--locked', '--release', '--target', $Target)
    switch ($Layer)
    {
        'Core' { $arguments = @('-p', 'markdown-core') }
        'Interop' { $arguments = @('-p', 'markdown-ffi', '--lib', '--features', 'diagnostics') }
        'Svg' { $arguments = @('-p', 'markdown-svg', '-p', 'markdown-svg-budget', '--lib') }
        'Math' { $arguments = @('--manifest-path', 'crates/markdown-math/Cargo.toml', '--lib') }
        'Diagrams' { $arguments = @('-p', 'markdown-mermaid', '-p', 'markdown-diagram-platform', '--lib') }
        'All' { $arguments = @('--workspace', '--no-fail-fast', '--features', 'markdown-ffi/diagnostics') }
    }
    & $cargoPath @common @arguments
    $layerExitCode = $LASTEXITCODE
    if ($Layer -eq 'All')
    {
        & $cargoPath @common --manifest-path crates/markdown-math/Cargo.toml --lib
        if ($LASTEXITCODE -ne 0) { throw "Markdown math tests failed with exit code $LASTEXITCODE; workspace exit code: $layerExitCode." }
    }
    if ($layerExitCode -ne 0) { throw "Markdown $Layer tests failed with exit code $layerExitCode." }
    if ($Layer -in @('Core', 'All'))
    {
        & $cargoPath @common --manifest-path tests/regex-source/Cargo.toml --lib
        if ($LASTEXITCODE -ne 0) { throw "Markdown regex adapter tests failed with exit code $LASTEXITCODE." }
    }
}
finally
{
    $env:CARGO_TARGET_DIR = $previousTarget
    $env:RUSTUP_TOOLCHAIN = $previousToolchain
    Pop-Location
}
