# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

param(
    [ValidateSet('x86', 'x64', 'ARM64')] [string] $Platform = 'ARM64',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [string[]] $TestArguments = @('--workspace-seed', '--workspace', '--workspace-window-close', '--workspace-restart'),
    [int] $TimeoutSeconds = 180,
    [switch] $WaitForUserExit,
    [switch] $LeaseProbe,
    [string] $SourceLayout = '',
    [string] $ExpectedRegistration = '',
    [string] $LongLineInputPath = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'IsolatedTestPackage.ps1')

if ($LeaseProbe -and $WaitForUserExit) { throw 'LeaseProbe cannot run as an interactive preview.' }
if (!$LeaseProbe -and $TestArguments.Count -eq 0) { throw 'No integration phases were selected.' }
if ('--long-line-scroll-external' -in $TestArguments) { throw 'Use --long-line-scroll with -LongLineInputPath for an external input.' }
if ($LongLineInputPath) {
    if ($LeaseProbe -or '--long-line-scroll' -notin $TestArguments) { throw '-LongLineInputPath requires the --long-line-scroll phase.' }
    $LongLineInputPath = Resolve-FileSystemLeafPath $LongLineInputPath ("Long-line input file is missing: $LongLineInputPath")
}
$session = $null
$primaryFailure = $null
$cleanupError = $null
try {
    $session = Start-IsolatedTestPackage -Platform $Platform -Configuration $Configuration `
        -SourceLayout $SourceLayout -ExpectedRegistration $ExpectedRegistration
    if ($LongLineInputPath) {
        $sourceHash = (Get-FileHash -LiteralPath ('FileSystem::' + $LongLineInputPath) -Algorithm SHA256).Hash
        $stagedInput = Join-Path $session.RunRoot 'long-line-input.html'
        Copy-Item -LiteralPath ('FileSystem::' + $LongLineInputPath) -Destination ('FileSystem::' + $stagedInput)
        $stagedHash = (Get-FileHash -LiteralPath ('FileSystem::' + $stagedInput) -Algorithm SHA256).Hash
        if ($stagedHash -cne $sourceHash) { throw 'Long-line input changed while staging.' }
        @{ Source = $LongLineInputPath; Staged = $stagedInput; Sha256 = $stagedHash } | ConvertTo-Json |
            Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.Root 'long-line-input.json')) -Encoding utf8
    }
    if ($LeaseProbe) { Invoke-LeaseProbe $session -TimeoutSeconds $TimeoutSeconds }
    else {
        foreach ($argument in $TestArguments) {
            if (!$argument) { throw 'An empty integration phase is not a valid selection.' }
            $phase = if ($argument -eq '--long-line-scroll' -and $LongLineInputPath) { '--long-line-scroll-external' } else { $argument }
            Invoke-IsolatedTestPhase $session $phase -TimeoutSeconds $TimeoutSeconds -WaitForUserExit:$WaitForUserExit
        }
    }
}
catch { $primaryFailure = $_ }
finally {
    if ($session) {
        try { Complete-IsolatedTestPackage $session }
        catch { $cleanupError = $_ }
    }
}
if ($primaryFailure) {
    if ($cleanupError) { Write-Warning "Additional isolated package cleanup failure: $cleanupError" }
    throw $primaryFailure
}
if ($cleanupError) { throw $cleanupError }
