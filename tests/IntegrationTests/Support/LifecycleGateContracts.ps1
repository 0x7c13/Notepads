# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Exercise actual lifecycle waits/finalization against private receipt files.
# Process liveness, retained handles and poll delays are inert; no package launches.
param([Parameter(Mandatory)] [string] $EvidenceRoot)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $repo 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
$EvidenceRoot = Resolve-OrdinaryFileSystemPath $EvidenceRoot
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $EvidenceRoot) -Force
$checks = [Collections.Generic.List[string]]::new()
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/Test-AppLifecycle.ps1'), [ref]$null, [ref]$null)
foreach ($name in @('Check', 'Get-MoveProcessStem', 'Assert-NoLifecycleFailure', 'Assert-FrameworkExitMarker', 'Wait-PendingMoveImport', 'Wait-Observation', 'Start-IndirectMoveActivation', 'Wait-IndirectMoveActivation', 'Send-Command')) {
    $definition = $ast.Find({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false)
    if (!$definition) { throw "Missing actual lifecycle gate helper: $name" }
    . ([scriptblock]::Create($definition.Extent.Text))
}

function Get-IsolatedTestProcess($Identity) {
    $probe.LivenessChecks++
    if ($probe.OnLiveness) { & $probe.OnLiveness }
    return $probe.Alive
}
function Start-Sleep([int] $Milliseconds) {
    if ($Milliseconds -ne 25 -or ++$probe.Sleeps -gt 2) { throw 'The pending-import wait did not respect its polling boundary.' }
    if ($probe.OnSleep) { & $probe.OnSleep }
}
function Write-CurrentReceipts([long] $EntryTicks = $receiver.StartTicks) {
    $stem = Get-MoveProcessStem $receiver
    [IO.File]::WriteAllText((Join-Path $session.RunRoot "pending-move-import-$stem.txt"), 'eligible-source')
    @{ ProcessId = $receiver.Id; StartTicks = $EntryTicks; TransferId = $transferId } | ConvertTo-Json |
        Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.RunRoot "move-entry-$stem.json"))
}
function Write-Failure([long] $StartTicks, [int] $ProcessId = $receiver.Id) {
    @{ ProcessId = $ProcessId; StartTicks = $StartTicks; Error = 'MATCHING_RECEIVER_FAILURE' } | ConvertTo-Json |
        Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.RunRoot "lifecycle-$($receiver.Id)-failed-$StartTicks.json"))
}

foreach ($case in @('stale-ack', 'stale-failure', 'foreign-failure', 'current-failure', 'exited', 'mismatched-entry',
    'exit-failure-race', 'exit-stale-failure-race', 'exit-foreign-failure-race')) {
    $caseRoot = Join-Path $EvidenceRoot $case
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $caseRoot) -Force
    $session = @{ RunRoot = $caseRoot }
    $receiver = @{ Id = 42; StartTicks = 123L }
    $transferId = [Guid]::NewGuid().ToString('N')
    $probe = @{ Alive = $true; Sleeps = 0; OnSleep = $null; OnLiveness = $null; LivenessChecks = 0 }
    if ($case -eq 'stale-ack') {
        [IO.File]::WriteAllText((Join-Path $caseRoot 'pending-move-import-42.txt'), 'stale-pid-only')
        [IO.File]::WriteAllText((Join-Path $caseRoot 'pending-move-import-42-0000000000000000122.txt'), 'stale-start-ticks')
        @{ ProcessId = 42; StartTicks = 122L; TransferId = 'stale' } | ConvertTo-Json |
            Set-Content -LiteralPath ('FileSystem::' + (Join-Path $caseRoot 'move-entry-42.json'))
        $probe.OnSleep = { Write-CurrentReceipts }
    }
    else { Write-CurrentReceipts }
    if ($case -eq 'stale-failure') { Write-Failure 122L }
    if ($case -eq 'foreign-failure') { Write-Failure 123L 43 }
    if ($case -eq 'current-failure') { Write-Failure 123L }
    if ($case -eq 'exited') { $probe.Alive = $false }
    if ($case -eq 'mismatched-entry') { Write-CurrentReceipts 122L }
    if ($case -like 'exit-*') {
        $probe.Alive = $false
        $probe.OnLiveness = switch ($case) {
            'exit-failure-race' { { Write-Failure 123L } }
            'exit-stale-failure-race' { { Write-Failure 122L } }
            'exit-foreign-failure-race' { { Write-Failure 123L 43 } }
        }
    }
    $failure = $null
    $pending = $null
    try { $pending = Wait-PendingMoveImport $receiver } catch { $failure = $_ }
    $expected = switch ($case) {
        'current-failure' { '*MATCHING_RECEIVER_FAILURE*' }
        'exit-failure-race' { '*MATCHING_RECEIVER_FAILURE*' }
        { $_ -like 'exit-*-failure-race' } { '*receiver exited before acknowledging readiness*' }
        'exited' { '*receiver exited before acknowledging readiness*' }
        'mismatched-entry' { '*entry does not match its retained receiver*' }
        default { '' }
    }
    if ($expected) {
        Check ($failure -and $failure.ToString() -like $expected -and $probe.Sleeps -eq 0) "Pending-import identity fails promptly: $case ($failure)"
    }
    else {
        Check (!$failure -and $pending.TransferId -ceq $transferId -and $pending.ActiveInstance -ceq 'eligible-source' -and
            $probe.Sleeps -eq [int]($case -eq 'stale-ack')) "Pending import uses only the retained process identity: $case ($failure)"
    }
    $checks.Add("Pending-import process identity: $case")
}
# Exercise the actual package-finalizer branch without a package, live process,
# registration operation, or a poll delay. An indirect TCS is owned by the
# lifecycle broker handshake and cannot be completed by the direct waiter.
& {
    $packageAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/IsolatedTestPackage.ps1'), [ref]$null, [ref]$null)
    foreach ($name in @('Complete-IsolatedTestActivation', 'Complete-IsolatedTestPackage')) {
        $definition = $packageAst.Find({ param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
        }, $false)
        if (!$definition) { throw "Missing actual isolated package finalizer helper: $name" }
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    function Wait-IsolatedTestActivation($Session) {
        $cleanupProbe.DirectWaits++
        if ($Session.PendingActivation.Indirect) { throw 'UNEXPECTED impossible direct wait for indirect activation' }
        $Session.PendingActivation = $null
    }
    function Get-AppxPackage { $cleanupProbe.RegistrationReads++; return $null }
    function Remove-AppxPackage { throw 'UNEXPECTED registration mutation' }
    function Add-AppxPackage { throw 'UNEXPECTED registration mutation' }
    function Assert-IsolatedTestPreservation($Session) { }
    function Start-Sleep { throw 'UNEXPECTED polling during finalizer contracts' }
    foreach ($case in @(
        @{ Name = 'indirect-unresolved'; Indirect = $true; QueueFailed = $false; BlockRetry = $false },
        @{ Name = 'indirect-queue-failed-retry-cleared'; Indirect = $true; QueueFailed = $true; BlockRetry = $false },
        @{ Name = 'indirect-queue-failed-retry-blocked'; Indirect = $true; QueueFailed = $true; BlockRetry = $true },
        @{ Name = 'direct-unresolved'; Indirect = $false; QueueFailed = $false; BlockRetry = $false }
    )) {
        $caseRoot = Join-Path $EvidenceRoot ('finalizer-' + $case.Name)
        $layout = Join-Path $caseRoot 'registration'
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + $layout) -Force
        $marker = Join-Path $layout 'PendingTestActivation.txt'
        $runId = [Guid]::NewGuid().ToString('N')
        if ($case.BlockRetry) { $null = New-Item -ItemType Directory -Path ('FileSystem::' + $marker) }
        else { [IO.File]::WriteAllText($marker, $runId) }
        $cleanupProbe = @{ DirectWaits = 0; RegistrationReads = 0; Disposals = 0 }
        $mutex = [pscustomobject]@{}
        $mutex | Add-Member ScriptMethod Dispose { $cleanupProbe.Disposals++ }
        $pending = @{ Indirect = $case.Indirect; QueueFailed = $case.QueueFailed; Marker = $marker;
            Task = [Threading.Tasks.TaskCompletionSource[uint32]]::new().Task }
        [IO.File]::WriteAllText((Join-Path $caseRoot 'runner-sentinel.txt'), $runId)
        $owned = @{ PendingActivation = $pending; Processes = [Collections.Generic.List[object]]::new(); Root = $caseRoot;
            RunRoot = $caseRoot; Layout = $layout; RunId = $runId; Before = @{};
            RegisteredOwned = $false; UnregisteredPrior = $false; MutexHeld = $false; Mutex = $mutex }
        $failure = $null
        try { Complete-IsolatedTestPackage $owned -SkipHostCleanup | Out-Null } catch { $failure = $_ }
        switch ($case.Name) {
            'indirect-unresolved' {
                Check ($failure -and $failure.ToString() -like '*indirect move activation remains unresolved*' -and
                    $cleanupProbe.DirectWaits -eq 0 -and $cleanupProbe.RegistrationReads -eq 0 -and
                    [object]::ReferenceEquals($pending, $owned.PendingActivation) -and !$pending.Task.IsCompleted -and
                    (Test-Path -LiteralPath ('FileSystem::' + $marker) -PathType Leaf)) 'Unresolved indirect cleanup fails immediately and retains the exact pending registration fence.'
            }
            'indirect-queue-failed-retry-cleared' {
                Check (!$failure -and $cleanupProbe.DirectWaits -eq 0 -and $cleanupProbe.RegistrationReads -eq 1 -and
                    !$owned.PendingActivation -and !(Test-Path -LiteralPath ('FileSystem::' + $marker))) 'Unqueued indirect cleanup retries marker deletion and restores registration without direct waiting.'
            }
            'indirect-queue-failed-retry-blocked' {
                Check ($failure -and $failure.ToString() -like '*An unfinished activation remains*' -and
                    $cleanupProbe.DirectWaits -eq 0 -and $cleanupProbe.RegistrationReads -eq 0 -and
                    [object]::ReferenceEquals($pending, $owned.PendingActivation) -and
                    (Test-Path -LiteralPath ('FileSystem::' + $marker) -PathType Container)) 'Failed marker retry during unqueued indirect cleanup retains the pending registration fence.'
            }
            'direct-unresolved' {
                Check (!$failure -and $cleanupProbe.DirectWaits -eq 1 -and $cleanupProbe.RegistrationReads -eq 1 -and !$owned.PendingActivation) 'Direct cleanup retains its real activation-handshake wait.'
            }
        }
        Check ($owned.Completed -and $cleanupProbe.Disposals -eq 1) "Finalizer contracts release only the inert ownership handle ($($case.Name))."
        $checks.Add("Isolated finalizer activation routing: $($case.Name)")
    }
}
# Publish between the actual observation scan and its retained-process liveness
# check. No child process is started; the real exit assertion reads an inert handle.
& {
    $packageAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/IsolatedTestPackage.ps1'), [ref]$null, [ref]$null)
    $definition = $packageAst.Find({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Assert-IsolatedTestExit'
    }, $false)
    if (!$definition) { throw 'Missing actual retained-process exit assertion.' }
    . ([scriptblock]::Create($definition.Extent.Text))
    $actualExitAssertion = (Get-Item Function:\Assert-IsolatedTestExit).ScriptBlock
    function Assert-IsolatedTestExit($Identity) {
        $observationProbe.ExitAssertions++
        & $actualExitAssertion $Identity
    }
    function Write-ObservationReceipt([string] $FileStatus = $wantedStatus, [string] $DataStatus = $FileStatus,
        [int] $DataProcess = $identity.Id, [long] $Ticks = $identity.StartTicks,
        [int] $CommandId = $identity.LastCommandId, [int] $ActivationCount = 2) {
        @{ Status = $DataStatus; ProcessId = $DataProcess; StartTicks = $Ticks;
            CommandId = $CommandId; Activations = $ActivationCount; Error = 'MATCHING_TERMINAL_FAILURE' } | ConvertTo-Json |
            Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.RunRoot "lifecycle-$($identity.Id)-$FileStatus-$DataProcess-$Ticks-$CommandId.json"))
    }
    function Get-IsolatedTestProcess($Identity) {
        $observationProbe.LivenessChecks++
        if ($observationProbe.OnLiveness) {
            $action = $observationProbe.OnLiveness
            $observationProbe.OnLiveness = $null
            & $action
        }
        if ($observationProbe.Alive) { return $Identity.Process }
        return $null
    }
    function Start-Sleep([int] $Milliseconds) {
        if ($Milliseconds -ne 25 -or ++$observationProbe.Sleeps -gt 1) { throw 'UNEXPECTED observation polling.' }
        & $observationProbe.OnSleep
    }
    foreach ($case in @('terminal-race', 'terminal-failure-wins', 'terminal-stale-failures', 'terminal-missing',
        'wrong-command', 'wrong-pid', 'wrong-start', 'wrong-status', 'insufficient-activations', 'nonterminal-race',
        'failed-exit-code', 'expected-failed-exit-code', 'unverified-exit', 'live-command', 'live-startup')) {
        $caseRoot = Join-Path $EvidenceRoot ('observation-' + $case)
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + $caseRoot) -Force
        $session = @{ RunRoot = $caseRoot }
        $TimeoutSeconds = 5
        $wantedStatus = if ($case -eq 'nonterminal-race' -or $case -eq 'live-startup') { 'ready' }
            elseif ($case -eq 'live-command') { 'focus' } else { 'exiting' }
        $observationProbe = @{ Alive = $case -like 'live-*'; LivenessChecks = 0; Sleeps = 0; ExitAssertions = 0;
            ExitCode = 0; OnLiveness = $null; OnSleep = $null }
        $process = [pscustomobject]@{ HasExited = !$observationProbe.Alive }
        $process | Add-Member ScriptMethod get_ExitCode { return $observationProbe.ExitCode }
        $identity = @{ Id = 42; StartTicks = 123L; LastCommandId = 9; Verified = $true;
            ExpectedTermination = $false; Process = $process }
        $expectedFailure = ''
        switch ($case) {
            'terminal-race' { $observationProbe.OnLiveness = { Write-ObservationReceipt } }
            'terminal-failure-wins' {
                $observationProbe.OnLiveness = { Write-ObservationReceipt; Write-ObservationReceipt failed failed }
                $expectedFailure = '*MATCHING_TERMINAL_FAILURE*'
            }
            'terminal-stale-failures' {
                $observationProbe.OnLiveness = {
                    Write-ObservationReceipt failed failed -Ticks 122L
                    Write-ObservationReceipt failed failed -DataProcess 43
                    Write-ObservationReceipt
                }
            }
            'terminal-missing' { $expectedFailure = '*process exited before the expected observation*' }
            'wrong-command' { $observationProbe.OnLiveness = { Write-ObservationReceipt -CommandId 8 }; $expectedFailure = '*process exited before the expected observation*' }
            'wrong-pid' { $observationProbe.OnLiveness = { Write-ObservationReceipt -DataProcess 43 }; $expectedFailure = '*process exited before the expected observation*' }
            'wrong-start' { $observationProbe.OnLiveness = { Write-ObservationReceipt -Ticks 122L }; $expectedFailure = '*process exited before the expected observation*' }
            'wrong-status' { $observationProbe.OnLiveness = { Write-ObservationReceipt -DataStatus ready }; $expectedFailure = '*process exited before the expected observation*' }
            'insufficient-activations' { $observationProbe.OnLiveness = { Write-ObservationReceipt -ActivationCount 1 }; $expectedFailure = '*process exited before the expected observation*' }
            'nonterminal-race' { $observationProbe.OnLiveness = { Write-ObservationReceipt }; $expectedFailure = '*process exited before the expected observation*' }
            'failed-exit-code' { $observationProbe.ExitCode = 7; $observationProbe.OnLiveness = { Write-ObservationReceipt }; $expectedFailure = '*code 7*' }
            'expected-failed-exit-code' {
                $identity.ExpectedTermination = $true
                $observationProbe.ExitCode = 7
                $observationProbe.OnLiveness = { Write-ObservationReceipt }
                $expectedFailure = '*code 7*'
            }
            'unverified-exit' { $identity.Verified = $false; $observationProbe.OnLiveness = { Write-ObservationReceipt }; $expectedFailure = '*verified test process has not exited*' }
            'live-command' {
                Write-ObservationReceipt -CommandId 8
                $observationProbe.OnSleep = { Write-ObservationReceipt }
            }
            'live-startup' { $observationProbe.OnSleep = { Write-ObservationReceipt -CommandId 0 } }
        }
        $failure = $null
        $state = $null
        try { $state = Wait-Observation $identity $wantedStatus 2 } catch { $failure = $_ }
        if ($expectedFailure) { Check ($failure -and $failure.ToString() -like $expectedFailure) "Observation fails with precise terminal evidence: $case ($failure)" }
        else {
            Check (!$failure -and $state.ProcessId -eq $identity.Id -and $state.StartTicks -eq $identity.StartTicks -and
                $state.Status -ceq $wantedStatus -and ($case -eq 'live-startup' -or $state.CommandId -eq $identity.LastCommandId)) "Observation accepts only matching publication: $case ($failure)"
        }
        Check ($observationProbe.LivenessChecks -eq 1 -and $observationProbe.Sleeps -eq [int]($case -like 'live-*')) "Observation preserves live polling and promptly resolves exit races: $case"
        $assertions = if ($case -in @('terminal-race', 'terminal-stale-failures', 'failed-exit-code', 'expected-failed-exit-code', 'unverified-exit')) { 1 } else { 0 }
        Check ($observationProbe.ExitAssertions -eq $assertions) "Observation never replaces retained exit validation with a terminal receipt: $case"
        $checks.Add("Lifecycle terminal publication/liveness race: $case")
    }
}
# Exercise command publication and rollback through the actual two functions.
# Registration/liveness are inert; the command and fences use private real files.
& {
    $packageAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/IsolatedTestPackage.ps1'), [ref]$null, [ref]$null)
    $definition = $packageAst.Find({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Assert-IsolatedTestRunOwnership'
    }, $false)
    if (!$definition) { throw 'Missing actual activation ownership guard.' }
    . ([scriptblock]::Create($definition.Extent.Text))
    $actualSendCommand = (Get-Item Function:\Send-Command).ScriptBlock
    function Send-Command($Identity, [string] $Command, [hashtable] $PublicationState = $null) {
        & $actualSendCommand $Identity $Command $PublicationState
        if ($publicationProbe.FailAfterPublish) {
            throw $publicationProbe.AmbiguousException
        }
    }
    function Write-Warning([string] $Message) { $publicationProbe.Warnings.Add($Message) }
    function Get-AppxPackage([string] $Name) {
        Check ($Name -ceq 'Notepads.Editor.Tests') 'Publication checks only its inert test registration.'
        return [pscustomobject]@{ PackageFullName = $session.Package.PackageFullName; InstallLocation = $session.Layout }
    }
    function Get-IsolatedTestProcess($Identity) {
        $publicationProbe.LivenessChecks++
        Check ((Test-Path -LiteralPath ('FileSystem::' + $marker) -PathType Leaf) -and $session.PendingActivation.Indirect -and
            [object]::ReferenceEquals($session.PendingActivation.Source, $source)) 'The exact activation fence is present before the actual command publication.'
        if ($publicationProbe.BlockCleanup) {
            [IO.File]::Delete($marker)
            $null = New-Item -ItemType Directory -Path ('FileSystem::' + $marker)
        }
        return $publicationProbe.Alive
    }
    function Start-Sleep { throw 'UNEXPECTED wait for an unpublished activation.' }
    foreach ($case in @('published', 'source-exited', 'write-failed', 'replace-failed', 'ambiguous-publication', 'already-pending', 'existing-marker', 'cleanup-failed')) {
        $caseRoot = Join-Path $EvidenceRoot ('publication-' + $case)
        $layout = [IO.Path]::GetFullPath((Join-Path $caseRoot 'registration'))
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + $layout) -Force
        $runId = [Guid]::NewGuid().ToString('N')
        [IO.File]::WriteAllText((Join-Path $caseRoot 'runner-sentinel.txt'), $runId)
        $session = @{ RunRoot = $caseRoot; Layout = $layout; RunId = $runId; CommandSequence = 0;
            Package = @{ PackageFullName = 'Inert.Owned.Test.Registration' }; PendingActivation = $null }
        $marker = Join-Path $layout 'PendingTestActivation.txt'
        $commandPath = Join-Path $caseRoot 'lifecycle-42-command.txt'
        $source = @{ Id = 42; StartTicks = 123L }
        $ambiguousException = [IO.IOException]::new('POST_PUBLISH_AMBIGUOUS_SENTINEL')
        $publicationProbe = @{ Alive = $case -notin @('source-exited', 'cleanup-failed'); LivenessChecks = 0;
            BlockCleanup = $case -eq 'cleanup-failed'; FailAfterPublish = $case -eq 'ambiguous-publication';
            AmbiguousException = $ambiguousException; Warnings = [Collections.Generic.List[string]]::new() }
        if ($case -eq 'already-pending') { $session.PendingActivation = @{ ExistingOwner = $true } }
        if ($case -eq 'existing-marker') { [IO.File]::WriteAllText($marker, 'retained-prior-owner') }
        if ($case -eq 'write-failed') { $null = New-Item -ItemType Directory -Path ('FileSystem::' + $commandPath + '.tmp') }
        if ($case -eq 'replace-failed') {
            [IO.File]::WriteAllText($commandPath, '0:prior')
            [IO.File]::SetAttributes($commandPath, [IO.FileAttributes]::ReadOnly)
        }
        $priorPending = $session.PendingActivation
        $failure = $null
        try { Start-IndirectMoveActivation $source 'move' } catch { $failure = $_ }
        if ($case -eq 'replace-failed' -and [IO.File]::Exists($commandPath)) { [IO.File]::SetAttributes($commandPath, [IO.FileAttributes]::Normal) }
        if ($case -eq 'published') {
            Check (!$failure -and $session.PendingActivation -and !$session.PendingActivation.QueueFailed -and
                (Test-Path -LiteralPath ('FileSystem::' + $marker) -PathType Leaf) -and $publicationProbe.Warnings.Count -eq 0 -and
                [IO.File]::ReadAllText($commandPath) -ceq '1:move') 'A published command retains its exact unresolved broker fence.'
        }
        elseif ($case -in @('source-exited', 'write-failed', 'replace-failed')) {
            $commandUnchanged = if ($case -eq 'replace-failed') {
                (Test-Path -LiteralPath ('FileSystem::' + $commandPath + '.tmp') -PathType Leaf) -and
                    [IO.File]::ReadAllText($commandPath) -ceq '0:prior'
            } else { !(Test-Path -LiteralPath ('FileSystem::' + $commandPath)) }
            Check ($failure -and !$session.PendingActivation -and !(Test-Path -LiteralPath ('FileSystem::' + $marker)) -and
                $commandUnchanged -and $publicationProbe.Warnings.Count -eq 0 -and
                ($case -ne 'source-exited' -or $failure.Exception.Message -like '*Cannot command an exited lifecycle process.*')) "A failed command publication rolls back only its unlaunched activation: $case ($failure)"
        }
        elseif ($case -eq 'ambiguous-publication') {
            Check ($failure -and [object]::ReferenceEquals($failure.Exception, $ambiguousException) -and
                $session.PendingActivation -and $session.PendingActivation.Indirect -and !$session.PendingActivation.QueueFailed -and
                (Test-Path -LiteralPath ('FileSystem::' + $marker) -PathType Leaf) -and $publicationProbe.Warnings.Count -eq 0 -and
                [IO.File]::ReadAllText($commandPath) -ceq '1:move') 'An ambiguous post-publication failure preserves its primary exception and retains the unresolved broker fence.'
        }
        elseif ($case -eq 'cleanup-failed') {
            Check ($failure -is [Management.Automation.ErrorRecord] -and
                $failure.Exception.Message -ceq 'Cannot command an exited lifecycle process.' -and
                $publicationProbe.Warnings.Count -eq 1 -and
                $publicationProbe.Warnings[0] -like '*Could not remove pending activation marker after indirect command failure:*' -and
                $session.PendingActivation -and $session.PendingActivation.Indirect -and $session.PendingActivation.QueueFailed -eq $true -and
                (Test-Path -LiteralPath ('FileSystem::' + $marker) -PathType Container) -and
                !(Test-Path -LiteralPath ('FileSystem::' + $commandPath))) "Failed marker cleanup preserves the primary error, logs a warning, marks QueueFailed, and retains the pending registration fence: $failure"
            $waitFailure = $null
            try { Wait-IndirectMoveActivation -BudgetSeconds 1 | Out-Null } catch { $waitFailure = $_ }
            Check ($waitFailure -and $waitFailure.Exception.Message -like '*failed before queuing a broker command*') "Wait-IndirectMoveActivation fails immediately for an unqueued indirect activation: $waitFailure"
        }
        else {
            Check ($failure -and [object]::ReferenceEquals($priorPending, $session.PendingActivation) -and
                $publicationProbe.LivenessChecks -eq 0 -and $publicationProbe.Warnings.Count -eq 0 -and ($case -ne 'existing-marker' -or
                    [IO.File]::ReadAllText($marker) -ceq 'retained-prior-owner')) 'A prior activation owner is never cleared or commanded by a rejected admission.'
        }
        $checks.Add("Indirect command publication/fence rollback: $case")
    }
}
# A PID-only filename is insufficient: every framework and pending-retirement
# consumer runs this same actual identity guard after retaining process exit.
& {
    foreach ($case in @('current', 'wrong-framework-start', 'foreign-framework-pid', 'missing-framework',
        'pending-current', 'pending-old-format', 'pending-wrong-start', 'pending-wrong-state')) {
        $caseRoot = Join-Path $EvidenceRoot ('framework-' + $case)
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + $caseRoot) -Force
        $session = @{ RunRoot = $caseRoot }
        $identity = @{ Id = 42; StartTicks = 123L }
        $marker = Join-Path $caseRoot ('framework-exiting-' + $(if ($case -eq 'foreign-framework-pid') { 43 } else { 42 }) + '.txt')
        if ($case -ne 'missing-framework') { [IO.File]::WriteAllText($marker, $(if ($case -eq 'wrong-framework-start') { '122' } else { '123' })) }
        if ($case -like 'pending-*') {
            $retired = Join-Path $caseRoot 'retired-pending-42.txt'
            if ($case -eq 'pending-old-format') { [IO.File]::WriteAllText($retired, 'True') }
            else { [IO.File]::WriteAllLines($retired, @($(if ($case -eq 'pending-wrong-start') { '122' } else { '123' }),
                $(if ($case -eq 'pending-wrong-state') { 'False' } else { 'True' }))) }
        }
        $failure = $null
        try { Assert-FrameworkExitMarker $identity -PendingRetirement:($case -like 'pending-*') } catch { $failure = $_ }
        Check (($case -in @('current', 'pending-current') -and !$failure) -or
            ($case -notin @('current', 'pending-current') -and $failure)) "Framework/retirement markers use exact retained identity: $case ($failure)"
        $checks.Add("Framework and pending retirement process identity: $case")
    }
}
& {
    # A conflicting selector must fail before a real isolated package is opened.
    . (Join-Path $repo 'scripts/DevBuildTools.ps1')
    $modernShell = if ($PSVersionTable.PSVersion.Major -ge 7) { Join-Path $PSHOME 'pwsh.exe' }
        else { (Get-Command pwsh.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source }
    $result = Invoke-DevNativeCapture $modernShell @('-NoProfile', '-ExecutionPolicy', 'Bypass',
        '-File', (Join-Path $repo 'scripts/Test-AppLifecycle.ps1'), '-WindowMoveOnly', '-SnapshotSettingOnly',
        '-SourceLayout', (Join-Path $EvidenceRoot 'deliberately-missing-layout')) $repo
    [IO.File]::WriteAllText((Join-Path $EvidenceRoot 'conflicting-lifecycle-selectors.log'), $result.Stdout + $result.Stderr)
    Check ($result.ExitCode -ne 0 -and $result.Stderr -match 'WindowMoveOnly and SnapshotSettingOnly cannot be combined') 'Conflicting lifecycle selectors fail before registration or activation'
    $checks.Add('Conflicting lifecycle selectors fail before registration or activation')
}
# Compile only the exact startup wrapper with inert activation/storage facades.
# The fixture checks exception identity before storage init and when logging fails;
# it does not start an application, initialize storage or use WinRT.
& {
    $programPath = Join-Path $repo 'tests/IntegrationTests/Lifecycle/LifecycleProgram.cs'
    $program = [IO.File]::ReadAllText($programPath)
    $start = $program.IndexOf('    public static void Main(string[] args)',[StringComparison]::Ordinal)
    $end = $program.IndexOf('    private static void Run(string[] args)',[StringComparison]::Ordinal)
    if ($start -lt 0 -or $end -le $start) { throw 'Missing exact lifecycle startup wrapper.' }
    $main = $program.Substring($start,$end-$start)
    $name = 'StartupDiagnostic' + [Guid]::NewGuid().ToString('N')
    $source = @'
using System;
using System.IO;
public static class FIXTURE_NAME {
    public static readonly Exception Original = new InvalidDataException("PRIVATE ORIGINAL STARTUP FAILURE");
    public static int Mode;
    public static string Folder;
    private static void Run(string[] args) { throw Original; }
    private static class ApplicationData {
        public static Storage Current { get {
            if (Mode == 0) throw new InvalidOperationException("PRIVATE UNINITIALIZED STORAGE");
            return new Storage();
        } }
    }
    private class Storage { public StorageFolder LocalFolder { get { return new StorageFolder(); } } }
    private class StorageFolder { public string Path { get { return Folder; } } }
EXACT_MAIN
}
'@
    $source = $source.Replace('FIXTURE_NAME',$name).Replace('EXACT_MAIN',$main)
    $type = Add-Type -TypeDefinition $source -PassThru | Where-Object Name -CEQ $name
    $root = [IO.Path]::Combine([IO.Path]::GetFullPath($EvidenceRoot),'startup-diagnostic')
    [void][IO.Directory]::CreateDirectory($root)
    $blockingFile = [IO.Path]::Combine($root,'not-a-directory')
    [IO.File]::WriteAllText($blockingFile,'PRIVATE BLOCKING FILE')
    foreach ($mode in @(0,1,2)) {
        $type::Mode = $mode
        $type::Folder = if ($mode -eq 2) { $blockingFile } else { $root }
        $failure = $null
        $arguments = [object[]]::new(1); $arguments[0] = [string[]]@()
        try { $type.GetMethod('Main').Invoke($null,$arguments) | Out-Null } catch { $failure = $_.Exception.GetBaseException() }
        Check ([object]::ReferenceEquals($failure,$type::Original)) "Lifecycle startup retains the original exception through diagnostic state $mode"
        $checks.Add("Startup diagnostics preserve original exception identity: mode=$mode")
    }
    $diagnostic = [IO.Path]::Combine($root,"lifecycle-start-error-$PID.txt")
    Check ([IO.File]::ReadAllText($diagnostic).Contains('PRIVATE ORIGINAL STARTUP FAILURE')) 'Writable initialized storage still receives the original startup diagnostic'
    $checks.Add('Initialized writable storage retains the exact startup error diagnostic')
}
# Exercise actual Test-AppLifecycle.ps1 top-level try/catch/finally cleanup isolation
# with inert stubs (no OS input, process kill, SDK, or package registration).
& {
    $lifecycleStatements = @($ast.EndBlock.Statements)
    $startIndex = -1
    for ($i = 0; $i -lt $lifecycleStatements.Count; $i++) {
        if ($lifecycleStatements[$i] -is [Management.Automation.Language.AssignmentStatementAst] -and
            $lifecycleStatements[$i].Left.Extent.Text -ceq '$cleanupErrors') {
            $startIndex = $i
            break
        }
    }
    if ($startIndex -lt 0) { throw 'Missing actual Test-AppLifecycle top-level cleanup block.' }
    $driverFixtureName = 'LifecycleDriverCleanupFixture' + [Guid]::NewGuid().ToString('N')
    $driverFixtureCode = @'
using System;
public sealed class FIXTURE_DRIVER : IDisposable {
    public static int DisposeCalls;
    public static bool ThrowOnDispose;
    public FIXTURE_DRIVER(string a, string b) {}
    public void Dispose() {
        DisposeCalls++;
        if (ThrowOnDispose) throw new InvalidOperationException("DRIVER_DISPOSE_SENTINEL");
    }
}
'@
    $driverType = Add-Type -TypeDefinition $driverFixtureCode.Replace('FIXTURE_DRIVER', $driverFixtureName) -PassThru | Where-Object Name -CEQ $driverFixtureName
    $tail = (($lifecycleStatements[$startIndex..($lifecycleStatements.Count - 1)] | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine).Replace('[PackagedAppDriver]', "[$driverFixtureName]")
    $lifecycleBlock = [scriptblock]::Create("param([string] `$Platform = 'ARM64', [string] `$Configuration = 'Release', [string] `$SourceLayout = '', [switch] `$SnapshotSettingOnly, [switch] `$WindowMoveOnly, [int] `$PerformanceRounds = 0)`n`$session = `$null`n`$driver = `$null`n`$primaryFailure = `$null`n" + $tail)

    foreach ($case in @(
        @{ Name = 'primary-plus-log-driver-package-faults'; FailBody = $true; BlockLog = $true; FailDriver = $true; FailPackage = $true; PendingIndirect = $true; QueueFailed = $false },
        @{ Name = 'primary-plus-queue-failed-indirect'; FailBody = $true; BlockLog = $false; FailDriver = $false; FailPackage = $false; PendingIndirect = $true; QueueFailed = $true },
        @{ Name = 'pass-snapshot-only-plus-driver-fault'; FailBody = $false; BlockLog = $false; FailDriver = $true; FailPackage = $false; PendingIndirect = $false; QueueFailed = $false },
        @{ Name = 'pass-snapshot-only-plus-package-fault'; FailBody = $false; BlockLog = $false; FailDriver = $false; FailPackage = $true; PendingIndirect = $false; QueueFailed = $false },
        @{ Name = 'primary-plus-clean-teardown'; FailBody = $true; BlockLog = $false; FailDriver = $false; FailPackage = $false; PendingIndirect = $false; QueueFailed = $false }
    )) {
        $caseRoot = [IO.Path]::Combine($EvidenceRoot, 'lifecycle-finally-' + $case.Name)
        [void][IO.Directory]::CreateDirectory($caseRoot)
        [IO.File]::WriteAllText([IO.Path]::Combine($caseRoot, 'lifecycle-fixture.txt'), 'EXPECTED_FIXTURE_HASH')
        if ($case.BlockLog) {
            [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($caseRoot, 'lifecycle-failure.txt'))
        }
        $driverType::DisposeCalls = 0
        $driverType::ThrowOnDispose = $case.FailDriver
        $primaryException = [InvalidOperationException]::new('PRIMARY_LIFECYCLE_SENTINEL')
        $probe = @{ IndirectWaits = 0; CompleteCalls = 0; Warnings = [Collections.Generic.List[string]]::new() }
        function Start-IsolatedTestPackage {
            param($Platform, $Configuration, $IntegrationHost, $SourceLayout)
            return @{ Root = $caseRoot; RunRoot = $caseRoot; Package = @{ PackageFamilyName = 'Inert.Family'; PackageFullName = 'Inert.Full' }; PendingActivation = $null }
        }
        function Start-IsolatedTestProcess { param($Session, $Argument); return @{ Id = 77; StartTicks = 999L } }
        function Wait-Observation { param($Identity, $Status); return @{ TextHash = 'EXPECTED_FIXTURE_HASH'; Instance = 'inst-1' } }
        function Close-LifecycleProcess { param($Identity) }
        function Check-SnapshotSettingABA {
            if ($case.PendingIndirect) { $session.PendingActivation = @{ Indirect = $true; QueueFailed = [bool]$case.QueueFailed } }
            if ($case.FailBody) { throw $primaryException }
        }
        function Wait-IndirectMoveActivation { param([int] $BudgetSeconds = 15); $probe.IndirectWaits++; return $null }
        function Complete-IsolatedTestPackage {
            param($Session)
            $probe.CompleteCalls++
            if ($case.FailPackage) { throw 'PACKAGE_CLEANUP_SENTINEL' }
        }
        function Write-Warning { param([string] $Message); $probe.Warnings.Add($Message) }

        $caught = $null
        try { & $lifecycleBlock -SnapshotSettingOnly -PerformanceRounds 0 | Out-Null } catch { $caught = $_ }
        Check ($driverType::DisposeCalls -eq 1 -and $probe.CompleteCalls -eq 1) "Test-AppLifecycle ran both driver disposal and package cleanup ($($case.Name))."
        $expectedIndirectWaits = [int]($case.PendingIndirect -and !$case.QueueFailed)
        Check ($probe.IndirectWaits -eq $expectedIndirectWaits) "Test-AppLifecycle ran indirect activation wait only for queued indirect activations ($($case.Name))."
        if ($case.FailBody) {
            Check ($caught -and [object]::ReferenceEquals($caught.Exception, $primaryException) -and
                $caught.Exception.Message -ceq 'PRIMARY_LIFECYCLE_SENTINEL') "Test-AppLifecycle preserved original primary ErrorRecord ($($case.Name)): $caught"
            if ($case.BlockLog) {
                $joined = $probe.Warnings -join "`n"
                Check ($probe.Warnings.Count -eq 3 -and $joined -like '*Recording lifecycle failure failed*' -and $joined -like '*DRIVER_DISPOSE_SENTINEL*' -and $joined -like '*PACKAGE_CLEANUP_SENTINEL*') "Test-AppLifecycle reported all secondary cleanup faults separately ($($case.Name)): $joined"
            }
            else {
                Check ($probe.Warnings.Count -eq 0 -and [IO.File]::ReadAllText([IO.Path]::Combine($caseRoot, 'lifecycle-failure.txt')).Contains('PRIMARY_LIFECYCLE_SENTINEL')) "Test-AppLifecycle recorded primary failure without spurious warnings ($($case.Name))."
            }
        }
        elseif ($case.FailDriver) {
            Check ($caught -and $caught.Exception.Message -like '*DRIVER_DISPOSE_SENTINEL*') "Test-AppLifecycle propagated driver cleanup fault on passing SnapshotSettingOnly ($($case.Name)): $caught"
        }
        elseif ($case.FailPackage) {
            Check ($caught -and $caught.Exception.Message -like '*PACKAGE_CLEANUP_SENTINEL*') "Test-AppLifecycle propagated package cleanup fault on passing SnapshotSettingOnly ($($case.Name)): $caught"
        }
        $checks.Add("Actual Test-AppLifecycle finally cleanup isolation: $($case.Name)")
    }
}
$checks | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'checks.json'))
Write-Output "PASS: lifecycle gate identity/finalizer/terminal contracts ($($checks.Count) checks)."
