# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Exercise the actual upgrade driver's guards and pre-build source statements.
# Fixtures never register packages, launch apps, build V1 or remove user data.
#requires -Version 7.4
param([Parameter(Mandatory)][string] $EvidenceRoot)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $repo 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
$EvidenceRoot = Resolve-OrdinaryFileSystemPath $EvidenceRoot
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $EvidenceRoot) -Force
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/Test-V1Upgrade.ps1'), [ref]$null, [ref]$errors)
if ($errors.Count) { throw 'Cannot parse the upgrade driver.' }
$main = @($ast.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.TryStatementAst] -and $_.Body.Extent.Text.Contains("'source-v1'")
})
if ($main.Count -ne 1) { throw 'Expected one upgrade driver body.' }
$checks = [Collections.Generic.List[string]]::new()
function Assert-UpgradeContract([string] $Name, [bool] $Condition) {
    if (!$Condition) { throw "Upgrade contract failed: $Name" }
    $checks.Add($Name)
}
function Expect-UpgradeFailure([string] $Name, [string] $Pattern, [scriptblock] $Action) {
    $failure = $null
    try { & $Action | Out-Null } catch { $failure = $_ }
    Assert-UpgradeContract $Name ($null -ne $failure -and $failure.Exception.Message -like $Pattern)
}
$wait = @($ast.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -eq 'Wait-File'
})
if ($wait.Count -ne 1) { throw 'Expected one actual Wait-File function.' }
. ([scriptblock]::Create($wait[0].Extent.Text))

& {
    $guards = @($main[0].Finally.FindAll({ param($node)
        $node -is [Management.Automation.Language.IfStatementAst] -and
        $node.Clauses[0].Item1.Extent.Text.Contains('$current.InstallLocation.StartsWith')
    }, $true))
    if ($guards.Count -ne 1) { throw 'Expected the actual cleanup ownership guard.' }
    $guard = [scriptblock]::Create($guards[0].Clauses[0].Item1.Extent.Text)
    $base = Join-Path $EvidenceRoot 'cleanup-owned'
    $installed = [pscustomobject]@{ PackageFamilyName = 'Notepads.Upgrade.Tests.Inert' }
    $current = [pscustomobject]@{ PackageFamilyName = $installed.PackageFamilyName; InstallLocation = Join-Path $base 'layouts/attempt/v2' }
    foreach ($suffix in @('', '\', '/')) {
        $root = $base + $suffix
        Assert-UpgradeContract "Cleanup accepts the owned layout with root suffix '$suffix'" (& $guard)
    }
    $root = $base
    $current.InstallLocation = Join-Path ($base + '-other') 'layouts/attempt/v2'
    Assert-UpgradeContract 'Cleanup rejects a sibling path sharing the root prefix' (!(& $guard))
    $current.InstallLocation = Join-Path $base 'layouts/attempt/v2'
    $current.PackageFamilyName = 'Other.Family'
    Assert-UpgradeContract 'Cleanup rejects another package family' (!(& $guard))
}

& {
    $observations = @{ ResultChecks = 0 }
    function Test-Path([string] $LiteralPath) {
        if ($LiteralPath.EndsWith('results.txt')) { $observations.ResultChecks++; return $observations.ResultChecks -ge 2 }
        return $false
    }
    # Simulate publication between the first file observation and observing exit.
    Wait-File (Join-Path $EvidenceRoot 'results.txt') ([pscustomobject]@{ HasExited = $true })
    Assert-UpgradeContract 'Exit observation rechecks and accepts a newly published result' ($observations.ResultChecks -eq 2)
}
& {
    function Test-Path([string] $LiteralPath) { return $false }
    Expect-UpgradeFailure 'Exit without a result still fails' '*exited before publishing*' {
        Wait-File (Join-Path $EvidenceRoot 'results.txt') ([pscustomobject]@{ HasExited = $true })
    }
    Expect-UpgradeFailure 'A live process without a result still times out' '*Timed out waiting*' {
        Wait-File (Join-Path $EvidenceRoot 'results.txt') ([pscustomobject]@{ HasExited = $false }) -Seconds -1
    }
}
& {
    function Test-Path([string] $LiteralPath) { return $LiteralPath.EndsWith('v1-upgrade.failed') }
    function Get-Content([string] $LiteralPath, [switch] $Raw) { return 'inert producer failure' }
    Expect-UpgradeFailure 'V1 producer failure remains visible' '*inert producer failure*' {
        $fake = [pscustomobject]@{ HasExited = $false }
        $fake | Add-Member ScriptMethod WaitForExit { param([int] $Milliseconds) return $true }
        Wait-File (Join-Path $EvidenceRoot 'v1-upgrade.ready') $fake
    }
}
& {
    $publication = @{ Text = '' }
    function Test-Path([string] $LiteralPath) { return $LiteralPath.EndsWith('v1-upgrade.failed') }
    function Get-Content([string] $LiteralPath, [switch] $Raw) { return $publication.Text }
    $fake = [pscustomobject]@{ HasExited = $false; Publication = $publication }
    $fake | Add-Member ScriptMethod WaitForExit {
        param([int] $Milliseconds)
        $this.Publication.Text = 'stage: complete producer error'
        return $true
    }
    Expect-UpgradeFailure 'Producer failure is read after its writer exits' '*stage: complete producer error*' {
        Wait-File (Join-Path $EvidenceRoot 'v1-upgrade.ready') $fake
    }
    $fake | Add-Member ScriptMethod WaitForExit { param([int] $Milliseconds) return $false } -Force
    Expect-UpgradeFailure 'A failed producer that does not exit is rejected within a bounded wait' '*published a failure but failed to exit cleanly*' {
        Wait-File (Join-Path $EvidenceRoot 'v1-upgrade.ready') $fake
    }
}
& {
    $publication = @{ Failed = $false }
    function Test-Path([string] $LiteralPath) { return $LiteralPath.EndsWith('v1-upgrade.failed') -and $publication.Failed }
    function Get-Content([string] $LiteralPath, [switch] $Raw) { return 'stage: failure published just before exit' }
    $fake = [pscustomobject]@{ Publication = $publication }
    $fake | Add-Member ScriptProperty HasExited { $this.Publication.Failed = $true; return $true }
    Expect-UpgradeFailure 'Exit observation rechecks the newly published producer failure' '*stage: failure published just before exit*' {
        Wait-File (Join-Path $EvidenceRoot 'v1-upgrade.ready') $fake
    }
}

$phaseLoops = @($main[0].Body.Statements | Where-Object {
    $_ -is [Management.Automation.Language.ForEachStatementAst] -and $_.Variable.VariablePath.UserPath -eq 'phase'
})
if ($phaseLoops.Count -ne 1) { throw 'Expected the actual V2 phase loop.' }
$phaseLoop = [scriptblock]::Create($phaseLoops[0].Extent.Text)
foreach ($mode in @('success', 'timeout', 'nonzero', 'failed-result')) {
    & {
        $root = Join-Path $EvidenceRoot ('phase-' + $mode)
        $runRoot = Join-Path $root 'run'
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + $runRoot) -Force
        $report = @{ Phases = @() }
        $hashes = @{}
        function Start-Owned([string] $Argument, [string] $RunRoot) {
            # A visible result is still incomplete until the writer exits.
            [IO.File]::WriteAllText((Join-Path $RunRoot 'results.txt'), 'partial writer buffer')
            $fake = [pscustomobject]@{ Mode = $mode; ResultPath = Join-Path $RunRoot 'results.txt' }
            $fake | Add-Member ScriptMethod WaitForExit {
                param([int] $Milliseconds)
                if ($this.Mode -eq 'timeout') { return $false }
                $text = if ($this.Mode -eq 'failed-result') { 'FAIL: inert phase failure' } else { 'PASS: complete writer output' }
                [IO.File]::WriteAllText($this.ResultPath, $text)
                return $true
            }
            $fake | Add-Member ScriptMethod get_ExitCode { if ($this.Mode -eq 'nonzero') { return 1 }; return 0 }
            return $fake
        }
        if ($mode -eq 'success') {
            & $phaseLoop
            Assert-UpgradeContract 'All four phases read only completed writer output' ($report.Phases.Count -eq 4)
            foreach ($index in 1..4) {
                Assert-UpgradeContract "Phase $index evidence contains the complete result" (
                    [IO.File]::ReadAllText((Join-Path $root "phase-$index.txt")) -ceq 'PASS: complete writer output')
            }
        }
        else {
            $pattern = if ($mode -eq 'failed-result') { '*V2 phase failed:*' } else { '*V2 phase failed to exit cleanly:*' }
            Expect-UpgradeFailure "Phase rejects $mode" $pattern { & $phaseLoop }
            Assert-UpgradeContract "Rejected $mode phase is not recorded as passed" ($report.Phases.Count -eq 0)
        }
    }
}

# Execute all actual pre-build statements. A sentinel blocks the first native
# build; only source-v1 fixture files are touched. Existing-marker resumes must
# revalidate real hashes and repair missing/truncated receipts before building.
$preBuild = [Collections.Generic.List[string]]::new()
foreach ($statement in $main[0].Body.Statements) {
    if ($statement -is [Management.Automation.Language.CommandAst] -and $statement.GetCommandName() -eq 'Build-Step') { break }
    if ($statement.Extent.Text.StartsWith("Build-Step 'v1-restore'")) { break }
    $preBuild.Add($statement.Extent.Text)
}
$prefix = [scriptblock]::Create(($preBuild -join "`r`n") + "`r`nBuild-Step 'inert-sentinel'")
$receiptStatements = [Collections.Generic.List[string]]::new()
$collect = $false
foreach ($statement in $main[0].Body.Statements) {
    if ($statement.Extent.Text.StartsWith('$productionSources =')) { $collect = $true }
    if ($statement.Extent.Text.StartsWith('$hostSource =')) { break }
    if ($collect) { $receiptStatements.Add($statement.Extent.Text) }
}
if (!$receiptStatements.Count) { throw 'Expected actual source receipt statements.' }
$receiptPrefix = [scriptblock]::Create(($receiptStatements -join "`r`n") + "`r`nBuild-Step 'inert-sentinel'")
$aliases = @($ast.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -eq 'Set-InnerAlias'
})
if ($aliases.Count -ne 1) { throw 'Expected the actual alias helper.' }
. ([scriptblock]::Create($aliases[0].Extent.Text))
$critical = @('Core/SessionManager.cs', 'Core/SessionDataModels/NotepadsSessionData.cs', 'Core/SessionDataModels/TextEditorSessionData.cs',
    'Controls/TextEditor/TextEditorStateMetaData.cs', 'Utilities/EncodingUtility.cs', 'Utilities/LineEndingUtility.cs')
foreach ($mode in @('missing', 'truncated', 'stale', 'changed-source', 'unmarked', 'unmarked-changed', 'unmarked-receipt-failure')) {
    & {
        $root = Join-Path $EvidenceRoot ('resume-' + $mode)
        $source = Join-Path $root 'source-v1'
        $V1SourceRoot = Join-Path $root 'original-v1'
        $app = Join-Path $source 'src/Notepads'
        foreach ($relative in $critical + @('Utilities/SessionUtility.cs', 'Utilities/FileSystemUtility.cs')) {
            foreach ($base in @($source, $V1SourceRoot)) {
                $path = Join-Path $base ('src/Notepads/' + $relative)
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
                [IO.File]::WriteAllText($path, "// inert unchanged source: $relative`r`nnamespace Notepads { }")
            }
        }
        $marker = Join-Path $source 'UpgradeFixture.targets'
        if (!$mode.StartsWith('unmarked')) { [IO.File]::WriteAllText($marker, '<Project />') }
        [IO.File]::WriteAllText((Join-Path $app 'Package.appxmanifest'), '<Package><Identity Name="Notepads.Upgrade.Tests.Inert" /></Package>')
        [IO.File]::Copy((Join-Path $repo 'tests/IntegrationTests/Support/V1UpgradeHost.cs'), (Join-Path $app 'UpgradeFixture.cs'))
        $receipt = Join-Path $root 'v1-production-sources.json'
        if ($mode -notin @('missing', 'unmarked', 'unmarked-receipt-failure')) { [IO.File]::WriteAllText($receipt, $(if ($mode -eq 'truncated') { '{' } else { '[{"Path":"stale","Sha256":"wrong"}]' })) }
        if ($mode -in @('changed-source', 'unmarked-changed')) { [IO.File]::AppendAllText((Join-Path $app $critical[-1]), '// changed') }
        $sourceProbe = if ($mode.StartsWith('unmarked')) { $receiptPrefix } else { $prefix }
        $name = 'Notepads.Upgrade.Tests.Inert'
        $report = @{}
        $msbuild = 'never-invoked'
        function Build-Step { throw 'INERT_BUILD_REACHED' }
        if ($mode -eq 'unmarked-receipt-failure') {
            # A directory at the receipt's destination forces publication failure.
            [void][IO.Directory]::CreateDirectory($receipt)
            $failure = $null
            try { & $sourceProbe } catch { $failure = $_ }
            Assert-UpgradeContract 'Receipt publication failure prevents reaching the build' ($null -ne $failure -and $failure.Exception.Message -notlike '*INERT_BUILD_REACHED*')
            Assert-UpgradeContract 'Receipt publication failure does not create a completion marker' (![IO.File]::Exists($marker))
        }
        elseif ($mode -in @('changed-source', 'unmarked-changed')) {
            $before = [IO.File]::ReadAllText($receipt)
            Expect-UpgradeFailure "$mode rejects changed compatibility source before building" '*V1 production compatibility source changed:*' { & $sourceProbe }
            Assert-UpgradeContract 'Rejected source does not replace the previous receipt' ([IO.File]::ReadAllText($receipt) -ceq $before)
            if ($mode -eq 'unmarked-changed') { Assert-UpgradeContract 'Rejected source does not create a completion marker' (![IO.File]::Exists($marker)) }
        }
        else {
            Expect-UpgradeFailure "Repairs $mode receipt before reaching the build sentinel" '*INERT_BUILD_REACHED*' { & $sourceProbe }
            $rows = @(Get-Content -LiteralPath ('FileSystem::' + $receipt) -Raw | ConvertFrom-Json)
            Assert-UpgradeContract "Repaired $mode receipt contains all six sources" ($rows.Count -eq $critical.Count)
            foreach ($relative in $critical) {
                $row = @($rows | Where-Object Path -CEQ $relative)
                $expected = (Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $app $relative))).Hash
                Assert-UpgradeContract "Repaired $mode receipt binds $relative" ($row.Count -eq 1 -and $row[0].Sha256 -ceq $expected)
            }
            Assert-UpgradeContract "$mode has a completion marker only after receipt publication" ([IO.File]::Exists($marker))
        }
    }
}
$checks | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'checks.json')) -Encoding utf8NoBOM
Write-Output "PASS: $($checks.Count) V1 upgrade driver contracts (no build, registration, activation or cleanup)."
