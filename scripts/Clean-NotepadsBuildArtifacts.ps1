# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 7.4
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param([switch] $Apply)

$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent)).TrimEnd('\', '/')
$artifacts = [IO.Path]::Combine($repo, 'artifacts')
$candidates = [Collections.Generic.List[object]]::new()
$cleanupErrors = [Collections.Generic.List[string]]::new()

function Assert-CleanupPath([string] $Full) {
    if (!$Full.StartsWith($repo + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Cleanup target escaped this checkout: $Full"
    }
    $cursor = $Full
    while (!$cursor.Equals($repo, [StringComparison]::OrdinalIgnoreCase)) {
        $item = Get-Item -LiteralPath ('FileSystem::' + $cursor) -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Refusing a linked cleanup path: $cursor"
        }
        $cursor = [IO.Path]::GetDirectoryName($cursor)
    }
}

function Add-Candidate([string] $Path, [string] $Reason) {
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    if (!$full.StartsWith($repo + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing a cleanup path outside this checkout: $full"
    }
    if (Test-Path -LiteralPath ('FileSystem::' + $full) -PathType Container) {
        Assert-CleanupPath $full
        $script:candidates.Add([pscustomobject]@{ Path = $full; Reason = $Reason })
    }
}

# Select only known generated outputs in this checkout. External build caches
# and source/review worktrees have separate lifecycles. Preserve offline
# deliverables and V1 upgrade evidence.
foreach ($name in @('isolated-uwp','review-build','ci','dev','test-runs','markdown-print-smoke','test-builds')) {
    Add-Candidate ([IO.Path]::Combine($artifacts, $name)) 'Generated test, CI or development output'
}
if (Test-Path -LiteralPath ('FileSystem::' + $artifacts) -PathType Container) {
    foreach ($item in Get-ChildItem -LiteralPath ('FileSystem::' + $artifacts) -Directory -Filter 'ci-run-*') {
        Add-Candidate $item.FullName 'Downloaded CI evidence'
    }
}
foreach ($relative in @('src/Notepads.App/bin','src/Notepads.App/obj',
    'tests/IntegrationTests/bin','tests/IntegrationTests/obj','tests/IntegrationTests/AppPackages',
    'src/Notepads.Editor/WinUIEditor/bin','src/Notepads.Editor/WinUIEditor/obj')) {
    Add-Candidate ([IO.Path]::Combine($repo, $relative)) 'Rebuildable compiler or package output'
}

# A selected parent covers its descendants, both for byte accounting and removal.
$selected = [Collections.Generic.List[object]]::new()
foreach ($candidate in $candidates | Sort-Object { $_.Path.Length }, Path) {
    if (@($selected | Where-Object {
        $candidate.Path.Equals($_.Path, [StringComparison]::OrdinalIgnoreCase) -or
        $candidate.Path.StartsWith($_.Path + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
    }).Count) { continue }
    $sum = (Get-ChildItem -LiteralPath ('FileSystem::' + $candidate.Path) -Recurse -File -ErrorAction SilentlyContinue |
        Measure-Object -Property Length -Sum).Sum
    $candidate | Add-Member -NotePropertyName Bytes -NotePropertyValue ([long]$sum)
    $selected.Add($candidate)
}
$total = ($selected | Measure-Object -Property Bytes -Sum).Sum
Write-Host ("Candidates: {0}; estimated reclaim: {1:N2} GiB" -f $selected.Count, ($total / 1GB))
$selected | Sort-Object Bytes -Descending | Select-Object Path, @{n='GiB';e={[math]::Round($_.Bytes / 1GB, 2)}}, Reason | Format-Table -AutoSize
if (!$Apply) { Write-Host 'Preview only. Re-run with -Apply to remove the listed generated outputs.'; return }

foreach ($candidate in $selected) {
    $full = [IO.Path]::GetFullPath($candidate.Path).TrimEnd('\', '/')
    if (!$full.StartsWith($repo + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Cleanup target escaped this checkout: $full"
    }
    if (!(Test-Path -LiteralPath ('FileSystem::' + $full))) { continue }
    Assert-CleanupPath $full
    if (!$PSCmdlet.ShouldProcess($full, 'Remove generated Notepads artifacts')) { continue }
    try { Remove-Item -LiteralPath ('FileSystem::' + $full) -Recurse -Force }
    catch { $cleanupErrors.Add("$full : $_"); Write-Warning "Could not fully remove this tree; continuing: $full" }
}
Write-Host 'Cleanup finished.'
if ($cleanupErrors.Count) { Write-Warning ("{0} target(s) were partly inaccessible; see warnings above." -f $cleanupErrors.Count) }
