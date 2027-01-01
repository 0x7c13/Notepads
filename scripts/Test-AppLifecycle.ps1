# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 7.4
param(
    [ValidateSet('x64', 'ARM64')] [string] $Platform = 'ARM64',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [int] $TimeoutSeconds = 180,
    [ValidateRange(0, 20)] [int] $PerformanceRounds = 0,
    [switch] $WindowMoveOnly,
    [switch] $SnapshotSettingOnly,
    [string] $SourceLayout = ''
)
$ErrorActionPreference = 'Stop'
if ($WindowMoveOnly -and $SnapshotSettingOnly) { throw 'WindowMoveOnly and SnapshotSettingOnly cannot be combined.' }
. (Join-Path $PSScriptRoot 'IsolatedTestPackage.ps1')
if (!('PackagedAppDriver' -as [type])) { Add-Type -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'PackagedAppDriver.cs')) }
if ($PerformanceRounds -gt 0 -and !('ProcessorUtilitySampler' -as [type])) { Add-Type -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'ProcessorUtilitySampler.cs')) }
$session = $null
$driver = $null
$samples = [Collections.Generic.List[object]]::new()
$primaryFailure = $null

function Assert-NoLifecycleFailure($Identity) {
    foreach ($failed in Get-ChildItem -Force -LiteralPath ('FileSystem::' + $session.RunRoot) -Filter "lifecycle-$($Identity.Id)-failed-*.json") {
        $failure = Get-Content -LiteralPath ('FileSystem::' + $failed.FullName) -Raw | ConvertFrom-Json
        if ($failure.ProcessId -eq $Identity.Id -and $failure.StartTicks -eq $Identity.StartTicks) { throw $failure.Error }
    }
}

function Assert-FrameworkExitMarker($Identity, [switch] $PendingRetirement) {
    $ticks = $Identity.StartTicks.ToString([Globalization.CultureInfo]::InvariantCulture)
    $marker = Join-Path $session.RunRoot "framework-exiting-$($Identity.Id).txt"
    Check ((Test-Path -LiteralPath ('FileSystem::' + $marker)) -and
        (Get-Content -LiteralPath ('FileSystem::' + $marker) -Raw) -ceq $ticks) 'The retained process did not acknowledge framework shutdown with its exact start identity.'
    if ($PendingRetirement) {
        $retired = [IO.File]::ReadAllLines((Join-Path $session.RunRoot "retired-pending-$($Identity.Id).txt"))
        Check ($retired.Length -eq 2 -and $retired[0] -ceq $ticks -and $retired[1] -ceq 'True') 'The retained pending receiver did not acknowledge its unroutable framework retirement.'
    }
}

function Wait-Observation($Identity, [string] $Status, [int] $Activations = 1) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $receiptPattern = "lifecycle-$($Identity.Id)-$Status-*.json"
    $readReceipt = {
        foreach ($receipt in Get-ChildItem -Force -LiteralPath ('FileSystem::' + $session.RunRoot) -Filter $receiptPattern | Sort-Object Name -Descending) {
            $state = Get-Content -LiteralPath ('FileSystem::' + $receipt.FullName) -Raw | ConvertFrom-Json
            if ($state.ProcessId -eq $Identity.Id -and $state.StartTicks -eq $Identity.StartTicks -and
                $state.Status -ceq $Status -and $state.Activations -ge $Activations -and
                ($Status -in @('prelaunch', 'ready', 'seeded') -or $state.CommandId -eq $Identity.LastCommandId)) { return $state }
        }
    }
    do {
        Assert-NoLifecycleFailure $Identity
        $state = & $readReceipt
        if ($state) { return $state }
        if (!(Get-IsolatedTestProcess $Identity)) {
            # Terminal publication can race the first scan and the retained
            # process exiting. Failures win; only the explicit exit command may
            # acknowledge success after exit, with its real retained exit code.
            Assert-NoLifecycleFailure $Identity
            if ($Status -ceq 'exiting') {
                $state = & $readReceipt
                if ($state) {
                    Assert-IsolatedTestExit $Identity
                    if ($Identity.ExitCode -ne 0) { throw "The lifecycle exit command failed with code $($Identity.ExitCode)." }
                    return $state
                }
            }
            throw 'The lifecycle process exited before the expected observation.'
        }
        Start-Sleep -Milliseconds 25
    } while ($watch.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    throw "Timed out waiting for lifecycle status '$Status': $(Join-Path $session.RunRoot $receiptPattern)"
}

function Send-Command($Identity, [string] $Command, [hashtable] $PublicationState = $null) {
    if ($PublicationState) {
        $PublicationState.Published = $false
        $PublicationState.ProvenUnpublished = $true
    }
    Assert-IsolatedTestRunOwnership $session
    if (!(Get-IsolatedTestProcess $Identity)) { throw 'Cannot command an exited lifecycle process.' }
    $path = Join-Path $session.RunRoot "lifecycle-$($Identity.Id)-command.txt"
    $tmpPath = $path + '.tmp'
    $session.CommandSequence = 1 + [int]$session.CommandSequence
    $Identity.LastCommandId = $session.CommandSequence
    [IO.File]::WriteAllText($tmpPath, "$($Identity.LastCommandId):$Command")
    $watch = [Diagnostics.Stopwatch]::StartNew()
    if ($PublicationState) { $PublicationState.ProvenUnpublished = $false }
    try {
        while ($true) {
            try {
                # Replace an existing command with ReplaceFile: MoveFileEx(overwrite)
                # reports ACCESS_DENIED when the observer has the destination open.
                if ([IO.File]::Exists($path)) { [IO.File]::Replace($tmpPath, $path, [NullString]::Value) }
                else { [IO.File]::Move($tmpPath, $path) }
                if ($PublicationState) { $PublicationState.Published = $true }
                break
            }
            catch [IO.IOException] {
                # The observer may briefly hold the previous command for reading.
                # ReplaceFile can also report ERROR_UNABLE_TO_REMOVE_REPLACED
                # when the previous command is still open. Retry only while both
                # files remain in place in that case. Never retry access denied.
                $code = $_.Exception.GetBaseException().HResult -band 0xffff
                if ($watch.Elapsed.TotalSeconds -gt 5 -or ![IO.File]::Exists($tmpPath) -or
                    ($code -notin @(32, 33) -and !($code -eq 1175 -and [IO.File]::Exists($path)))) { throw }
                Start-Sleep -Milliseconds 25
            }
        }
    }
    finally {
        if ($PublicationState -and !$PublicationState.Published) {
            # Same-directory Replace/Move renames .tmp into $path; if .tmp still
            # exists on disk when publication throws, the command was never published.
            $PublicationState.ProvenUnpublished = [IO.File]::Exists($tmpPath)
        }
    }
}

function Close-LifecycleProcess($Identity) {
    Send-Command $Identity exit
    $null = Wait-Observation $Identity exiting
    if (!$Identity.Process.WaitForExit(15000)) { throw 'The lifecycle process did not exit cleanly.' }
    Assert-IsolatedTestExit $Identity
    Close-IsolatedTestProcess $session $Identity
}

function Check([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}

function Get-WorkspaceHashes {
    $hashes = [ordered]@{}
    foreach ($file in Get-ChildItem -Force -LiteralPath ('FileSystem::' + $session.RunRoot) -Recurse -File) {
        if ($file.Name -like 'lifecycle-*.json*' -or $file.Name -like 'lifecycle-*-command.txt*' -or
            $file.Name -like 'retained-process-*.txt') { continue }
        $hashes[[IO.Path]::GetRelativePath($session.RunRoot, $file.FullName)] = (Get-FileHash -LiteralPath ('FileSystem::' + $file.FullName)).Hash
    }
    return $hashes | ConvertTo-Json -Compress
}

function Wait-Suspended {
    Assert-IsolatedTestRunOwnership $session
    $driver.Suspend()
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($driver.State -ne 3) {
        if ($watch.Elapsed.TotalSeconds -gt 15) { throw 'The owned package did not enter PES_SUSPENDED.' }
        Start-Sleep -Milliseconds 25
    }
}

function Wait-IdleCpu {
    $history = [Collections.Generic.List[double]]::new()
    $consecutive = 0
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $sampler = $null
    try {
        try { $sampler = [ProcessorUtilitySampler]::new() }
        catch { throw "Cannot sample total processor utility through PDH: $($_.Exception.Message)" }
        do {
            Start-Sleep -Seconds 1
            try {
                $load = $sampler.Read()
                if (![double]::IsFinite($load) -or $load -lt 0) { throw 'The provider returned an invalid processor utility value.' }
            }
            catch { throw "Cannot sample total processor utility through PDH: $($_.Exception.Message)" }
            $history.Add($load)
            $consecutive = if ($load -le 25) { $consecutive + 1 } else { 0 }
            if ($watch.Elapsed.TotalSeconds -gt 120) { throw 'CPU did not settle; no performance sample was launched.' }
        } while ($consecutive -lt 3)
        return ,$history.ToArray()
    }
    finally { if ($sampler) { $sampler.Dispose() } }
}

function Measure-Activation([bool] $Prepared, [string] $ExpectedHash, [bool] $Measurement = $false) {
    $warm = $null
    $current = $null
    $preparation = $null
    $load = @()
    if ($Measurement) { $load = Wait-IdleCpu }
    if ($Prepared) {
        $before = Get-WorkspaceHashes
        $warm = Start-IsolatedTestProcess $session '--lifecycle-open' -Prelaunch
        $state = Wait-Observation $warm prelaunch
        $preparation = $state
        $state | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.Root "prelaunch-$($warm.Id).json"))
        Check (!$state.HasWorkspace -and !$state.Primary -and !$state.Visible -and $state.Tabs -eq 0 -and
            $state.ClipboardFlushes -eq 0) 'Prelaunch displayed/owned a workspace or touched the clipboard.'
        Check ($state.ActiveInstance -eq $session.LastActiveInstance) 'Prelaunch changed last-active instance routing.'
        Check ($state.SettingsBefore -ceq $state.SettingsAfter) 'Prelaunch changed application preferences or instance settings.'
        Check ([PackagedAppDriver]::Window($warm.Id) -eq [IntPtr]::Zero) 'Prelaunch created a visible native window.'
        Check ((Get-WorkspaceHashes) -ceq $before) 'Prelaunch changed persisted workspace data.'
        Wait-Suspended
        Check ((Get-WorkspaceHashes) -ceq $before) 'Suspending prelaunch changed persisted workspace data.'
        if ($Measurement) { $load = Wait-IdleCpu }
    }
    $start = [Diagnostics.Stopwatch]::GetTimestamp()
    $current = Start-IsolatedTestProcess $session '--lifecycle-open'
    $state = Wait-Observation $current ready $(if ($Prepared) { 2 } else { 1 })
    Check ($state.HasWorkspace -and $state.Primary -and $state.Visible -and $state.Tabs -eq 1 -and
        $state.TextHash -ceq $ExpectedHash -and $state.FirstVisibleLine -eq 80) 'Activation did not restore the exact selected editable document/viewport.'
    Check ($state.ActiveInstance -eq $state.Instance) 'Activation did not publish the actual active instance.'
    Check ($state.ClipboardFlushes -eq 0) 'Suspending a prepared process flushed the clipboard.'
    $session.LastActiveInstance = $state.Instance
    if ($Prepared) { Check ($current.Id -eq $warm.Id) 'Real activation did not reuse the prelaunched process.' }
    $samples.Add([pscustomobject]@{
        Prepared = $Prepared; ProcessId = $current.Id; Measurement = $Measurement; CpuBefore = $load
        ReadyMilliseconds = 1000.0 * ($state.ReadyTicks - $start) / [Diagnostics.Stopwatch]::Frequency
        PaintMilliseconds = 1000.0 * ($state.FirstPaintTicks - $start) / [Diagnostics.Stopwatch]::Frequency
        PrivateBytes = $state.PrivateBytes; CpuMilliseconds = $state.CpuMilliseconds
        Width = $state.Width; Height = $state.Height; FontSize = $state.FontSize
        IsolationMilliseconds = 1000.0 * ($state.IsolationReadyTicks - $state.EntryTicks) / [Diagnostics.Stopwatch]::Frequency
        Preparation = $preparation
    })
    $samples | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.Root 'lifecycle-samples.json')) -Encoding utf8
    Close-LifecycleProcess $current
    $current = $null
    if ($warm) { Assert-IsolatedTestExit $warm; Close-IsolatedTestProcess $session $warm; $warm = $null }
}

function Check-MultiWindowRouting {
    $first = Start-IsolatedTestProcess $session '--lifecycle-open'
    $firstState = Wait-Observation $first ready
    Check-DeclinedPrelaunch
    $repeat = Start-IsolatedTestProcess $session '--lifecycle-open'
    Check ($repeat.Id -eq $first.Id) 'A repeated user launch created another process with window reuse enabled.'
    $null = Wait-Observation $first ready 2
    Close-IsolatedTestProcess $session $repeat
    $activation = Start-IsolatedTestActivation $session -ReceiptPattern 'lifecycle-*-ready-*.json' -Protocol
    $protocol = Wait-IsolatedTestActivation $session
    $protocolState = Get-Content -LiteralPath ('FileSystem::' + $activation.Receipt) -Raw | ConvertFrom-Json
    Check ($protocol.Id -ne $first.Id) 'Explicit new-window protocol activation was redirected to the existing window.'
    Check (!$protocolState.Primary -and $protocolState.Visible -and $protocolState.Tabs -eq 1) 'The protocol window did not create an independent secondary workspace.'
    Close-LifecycleProcess $protocol
    Write-Output 'PASS: real new-window protocol activation creates a separate editable window with reuse enabled.'
    Send-Command $first new-window
    $null = Wait-Observation $first new-window
    $second = Start-IsolatedTestProcess $session '--lifecycle-secondary'
    Check ($second.Id -ne $first.Id) 'The new-window preference was ignored without an application restart.'
    $secondState = Wait-Observation $second ready
    Check (!$secondState.Primary -and $secondState.Tabs -eq 1) 'The second window stole the primary workspace.'
    Send-Command $second reuse-window
    $null = Wait-Observation $second reuse-window
    $activationCounts = @{}
    $activationCounts[$first.Id] = 2
    $activationCounts[$second.Id] = 1
    Check ($session.ClosedInstance -notin @($firstState.Instance, $secondState.Instance)) 'The stale-ID fixture still identifies an open window.'
    foreach ($command in @('clear-active', "stale-active-$($session.ClosedInstance)")) {
        Send-Command $second $command
        $setting = Wait-Observation $second $command
        if ($command -ne 'clear-active') {
            Check ($setting.ActiveInstance -ceq $session.ClosedInstance) 'The stale-ID fixture did not publish the closed process identity.'
        }
        $fallback = Start-IsolatedTestProcess $session '--lifecycle-open'
        Check ($fallback.Id -in @($first.Id, $second.Id)) 'Missing/stale last-active metadata created a spurious third window.'
        $activationCounts[$fallback.Id]++
        $fallbackState = Wait-Observation $fallback ready $activationCounts[$fallback.Id]
        Check ($fallbackState.ActiveInstance -eq $fallbackState.Instance) 'A real activation did not repair last-active metadata.'
        Close-IsolatedTestProcess $session $fallback
    }
    Close-LifecycleProcess $second
    Send-Command $first new-window
    $null = Wait-Observation $first new-window
    Close-LifecycleProcess $first
    Check-DeclinedPrelaunch
    $reset = Start-IsolatedTestProcess $session '--lifecycle-open'
    $resetState = Wait-Observation $reset ready
    Send-Command $reset reuse-window
    $null = Wait-Observation $reset reuse-window
    Close-LifecycleProcess $reset
    $session.LastActiveInstance = $resetState.Instance
    Write-Output 'PASS: repeated launches reuse, preferences apply immediately, secondary ownership and missing/stale last-active fallback.'
}

function Check-SnapshotSettingABA {
    if ($null -eq $session.FrameworkExitCode) { Check-DeclinedPrelaunch -FrameworkControl }
    $first = Start-IsolatedTestProcess $session '--lifecycle-open'
    $original = Wait-Observation $first ready
    Send-Command $first new-window
    $null = Wait-Observation $first new-window
    $second = Start-IsolatedTestProcess $session '--lifecycle-secondary'
    $null = Wait-Observation $second ready
    Check ($first.Id -ne $second.Id) 'The snapshot ABA fixture requires two real processes.'
    Send-Command $second reuse-window
    $null = Wait-Observation $second reuse-window
    $gate = Join-Path $session.RunRoot 'snapshot-reset-failure-gate.txt'
    [IO.File]::WriteAllText($gate, 'held')
    $gateFailed = $false
    try {
        Send-Command $first begin-snapshot-off-failure
        $older = Wait-Observation $first begin-snapshot-off-failure
        Check (!$older.SnapshotEnabled) 'The first process did not enter its held OFF reset.'
        Send-Command $second snapshot-aba
        $latest = Wait-Observation $second snapshot-aba
        Check (!$latest.SnapshotEnabled -and !$latest.SnapshotBackupEnabled -and
            $latest.SnapshotRevision -cne $older.SnapshotRevision) 'The second process did not publish a newer ON/OFF intent.'
        Remove-Item -Force -LiteralPath ('FileSystem::' + $gate)
        Send-Command $first finish-snapshot-off-failure
        $settled = Wait-Observation $first finish-snapshot-off-failure
        Check (!$settled.SnapshotEnabled -and !$settled.SnapshotBackupEnabled -and
            $settled.SnapshotRevision -ceq $latest.SnapshotRevision) 'The older failed OFF overwrote the newer process intent or failed to converge.'
        Send-Command $second snapshot-read-latest
        $shared = Wait-Observation $second snapshot-read-latest
        Check (!$shared.SnapshotEnabled -and $shared.SnapshotRevision -ceq $latest.SnapshotRevision) 'The conditional rollback changed the shared setting.'
        $exitGate = Join-Path $session.RunRoot 'snapshot-last-tab-exit-gate.txt'
        [IO.File]::WriteAllText($exitGate, 'held')
        $exitGateFailed = $false
        try {
            Send-Command $second begin-snapshot-off-last-tab-exit
            $exiting = Wait-Observation $second begin-snapshot-off-last-tab-exit
            Check (!$exiting.SnapshotEnabled -and $exiting.Tabs -eq 0) 'The secondary did not hold its OFF last-tab exit.'
            Remove-Item -Force -LiteralPath ('FileSystem::' + $exitGate)
            if (!$second.Process.WaitForExit(15000)) { throw 'The OFF last-tab process did not exit naturally.' }
            $exitReceipt = Join-Path $session.RunRoot "snapshot-last-tab-off-exit-$($second.Id).txt"
            Check (Test-Path -LiteralPath ('FileSystem::' + $exitReceipt)) 'The OFF last-tab exit did not publish reset/legacy evidence.'
            $proof = @(Get-Content -LiteralPath ('FileSystem::' + $exitReceipt))
            Check ($proof.Count -eq 4 -and $proof[0] -ceq 'PASS' -and [long]$proof[1] -eq $second.StartTicks -and
                $second.Process.ExitCode -eq $session.FrameworkExitCode) 'The OFF last-tab exit did not durably reset its epoch/legacy source or complete framework shutdown.'
            Close-IsolatedTestProcess $session $second
        }
        catch { $exitGateFailed = $true; throw }
        finally {
            if (Test-Path -LiteralPath ('FileSystem::' + $exitGate)) {
                try { Remove-Item -Force -LiteralPath ('FileSystem::' + $exitGate) }
                catch { if (!$exitGateFailed) { throw }; Write-Warning "Could not remove snapshot exit gate: $_" }
            }
        }
        Send-Command $first snapshot-on
        $restored = Wait-Observation $first snapshot-on
        Check ($restored.SnapshotEnabled -and $restored.SnapshotBackupEnabled -and
            $restored.TextHash -ceq $original.TextHash) 'The snapshot fixture did not restore ON with the original draft intact.'
    }
    catch { $gateFailed = $true; throw }
    finally {
        if (Test-Path -LiteralPath ('FileSystem::' + $gate)) {
            try { Remove-Item -Force -LiteralPath ('FileSystem::' + $gate) }
            catch { if (!$gateFailed) { throw }; Write-Warning "Could not remove snapshot reset gate: $_" }
        }
    }
    Close-LifecycleProcess $first
    Write-Output 'PASS: two real processes retain the latest OFF through an older held-reset failure and ON/OFF ABA; last-tab framework exit completes its OFF Reset and legacy-source acceptance.'
}

function Check-DeclinedPrelaunch([switch] $FrameworkControl) {
    $status = if ($FrameworkControl) { 'exit-control' } else { 'declined' }
    $phase = if ($FrameworkControl) { '--lifecycle-exit-control' } else { '--lifecycle-declined' }
    # The test observer holds the callback after App has requested Exit. Launch
    # asynchronously under the session's ownership, including failure cleanup.
    $activation = Start-IsolatedTestActivation $session $phase -ReceiptPattern "lifecycle-*-$status-*.json" -Prelaunch
    $identity = Wait-IsolatedTestActivation $session
    $state = Get-Content -LiteralPath ('FileSystem::' + $activation.Receipt) -Raw | ConvertFrom-Json
    Check (!$state.HasWorkspace -and !$state.Primary -and !$state.Visible -and $state.ClipboardFlushes -eq 0 -and
        $state.SettingsBefore -ceq $state.SettingsAfter) 'A declined prelaunch changed workspace/window, clipboard or settings.'
    if (!$identity.Process.WaitForExit(15000)) { throw 'The declined prelaunch process did not exit naturally.' }
    Assert-FrameworkExitMarker $identity
    $identity.ExitCode = $identity.Process.get_ExitCode()
    if ($FrameworkControl) {
        # UWP framework Exit has no documented zero-exit-code contract.
        # Measure it independently; never accept crash NTSTATUS values.
        Check ($identity.ExitCode -in @(0, 1)) 'The framework exit control failed.'
        $session.FrameworkExitCode = $identity.ExitCode
    }
    Check ($null -ne $session.FrameworkExitCode -and $identity.ExitCode -eq $session.FrameworkExitCode) 'The declined process exit code differs from the framework control.'
    $receipt = Get-Item -Force -LiteralPath ('FileSystem::' + $activation.Receipt)
    [pscustomobject]@{ ProcessId = $identity.Id; StartTicks = $identity.StartTicks; ExitCode = $identity.ExitCode; Marker = $receipt.Name } |
        ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.Root ($receipt.BaseName + '.json')))
    Close-IsolatedTestProcess $session $identity
}

function Check-ActivationPresentation {
    $first = Start-IsolatedTestProcess $session '--lifecycle-open'
    $firstState = Wait-Observation $first ready
    $requests = $firstState.PresentationRequests
    $observations = [Collections.Generic.List[object]]::new()
    Send-Command $first new-window
    $null = Wait-Observation $first new-window
    $second = Start-IsolatedTestProcess $session '--lifecycle-secondary'
    $secondState = Wait-Observation $second ready
    Arrange-LifecycleProcesses $first $second
    foreach ($case in @(
        @{ Begin = 'begin-late-activation'; End = 'complete-activation'; Negative = $true },
        @{ Begin = 'begin-activation'; End = 'complete-activation'; Negative = $false },
        @{ Begin = 'begin-activation'; End = 'dispose-activation'; Negative = $false }
    )) {
        Focus-LifecycleProcess $first
        Send-Command $first $case.Begin
        $begin = Wait-Observation $first $case.Begin
        $expectedBegin = $requests + $(if ($case.Negative) { 0 } else { 1 })
        Check ($begin.PresentationRequests -eq $expectedBegin) 'Presentation was not requested at the expected point before pending activation.'
        Check ([PackagedAppDriver]::IsForeground($first.Id)) 'The pending-activation fixture did not start in the requesting window.'
        Focus-LifecycleProcess $second
        Check ([PackagedAppDriver]::IsForeground($second.Id)) 'The peer window did not acquire the foreground.'
        Send-Command $first $case.End
        $end = Wait-Observation $first $case.End
        Check ($end.PresentationRequests -eq $requests + 1) 'The activation did not issue exactly one presentation request.'
        $peerForeground = [PackagedAppDriver]::IsForeground($second.Id)
        if (!$case.Negative) { Check $peerForeground 'Activation completion unexpectedly changed foreground.' }
        $observations.Add([pscustomobject]@{ Begin = $case.Begin; End = $case.End; Before = $requests;
            Pending = $begin.PresentationRequests; Completed = $end.PresentationRequests; PeerRemainedForeground = $peerForeground })
        $requests = $end.PresentationRequests
    }
    Close-LifecycleProcess $first
    Send-Command $second reuse-window
    $null = Wait-Observation $second reuse-window
    Close-LifecycleProcess $second
    $session.LastActiveInstance = $secondState.Instance
    $observations | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.Root 'activation-presentation.json'))
    Write-Output 'PASS: presentation occurs before pending work, with no late request or foreground change on completion/shutdown; old-order control requests presentation late.'
}

function Focus-LifecycleProcess($Identity) {
    Assert-IsolatedTestRunOwnership $session
    if (!(Get-IsolatedTestProcess $Identity)) { throw 'Cannot present an exited lifecycle process.' }
    if (!('OwnedWindowActivation' -as [type])) { Add-Type -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'OwnedWindowActivation.cs')) }
    [OwnedWindowActivation]::RequireIdle()
    # Ask the owned UWP view on its dispatcher before using desktop activation.
    # This is fixture preparation only, never a repair after the behavior under test.
    Send-Command $Identity focus
    $null = Wait-Observation $Identity focus
    if ([PackagedAppDriver]::IsForeground($Identity.Id)) { return }
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $root = [Windows.Automation.AutomationElement]::FromHandle([PackagedAppDriver]::Window($Identity.Id))
    $editor = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ClassNameProperty, 'WinUIEditor.EditorBaseControl'),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$Identity.Id)))
    if (!$editor -or $editor.Current.IsOffscreen -or !$editor.Current.IsEnabled) { throw 'No visible owned editor for lifecycle setup.' }
    [OwnedWindowActivation]::RequireIdle()
    $editor.SetFocus()
    $null = [OwnedWindowActivation]::Acquire([uint32]$Identity.Id, [PackagedAppDriver]::Window($Identity.Id))
}

function Arrange-LifecycleProcesses($First, $Second) {
    Assert-IsolatedTestRunOwnership $session
    if (!(Get-IsolatedTestProcess $First) -or !(Get-IsolatedTestProcess $Second)) { throw 'Cannot arrange an exited lifecycle process.' }
    if (!('EditorDragInput' -as [type])) { Add-Type -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'EditorDragInput.cs')) }
    # Keep both exact owned captions visible. The existing arrangement helper
    # validates HWND ancestry/idle input and never makes either window topmost.
    $placement = [EditorDragInput]::new([uint32]$First.Id, [uint32]$Second.Id)
    try { $placement.Arrange() }
    finally { $placement.Dispose() }
}

function Start-IndirectMoveActivation($Source, [string] $Command, $Existing = $null) {
    Assert-IsolatedTestRunOwnership $session
    $marker = Join-Path $session.Layout 'PendingTestActivation.txt'
    if ($session.PendingActivation -or (Test-Path -LiteralPath ('FileSystem::' + $marker))) { throw 'An activation still owns this registration.' }
    $session.MoveBrokerSequence = 1 + [int]$session.MoveBrokerSequence
    $completion = [Threading.Tasks.TaskCompletionSource[uint32]]::new([Threading.Tasks.TaskCreationOptions]::RunContinuationsAsynchronously)
    $activation = @{ Task = $completion.Task; CompletionSource = $completion; QueueFailed = $false; Identity = $Existing; Receipt = $null
        Marker = $marker; ReceiptPattern = 'move-entry-*.json'; Indirect = $true; Source = $Source; Existing = $Existing
        BrokerPath = (Join-Path $session.RunRoot "move-broker-$($Source.Id)-$($session.MoveBrokerSequence).txt")
        PriorReceipts = @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $session.RunRoot) -Filter 'move-entry-*.json' | ForEach-Object FullName) }
    if ($Existing) { $activation.Receipt = Join-Path $session.RunRoot ("move-entry-" + (Get-MoveProcessStem $Existing) + '.json') }
    $activation.PriorReadyReceipts = if ($Existing) {
        @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $session.RunRoot) -Filter "lifecycle-$($Existing.Id)-ready-*.json" | ForEach-Object FullName)
    } else { @() }
    [IO.File]::WriteAllText($marker, $session.RunId)
    $session.PendingActivation = $activation
    # Persist before commanding the process: a timeout must not unregister a
    # package while its in-package broker call can still create a receiver.
    $publication = @{ Published = $false; ProvenUnpublished = $false }
    try { Send-Command $Source $Command $publication }
    catch {
        $failure = $_
        # Roll back only when Send-Command proved the command was never published.
        # Retain an ambiguous fence as unresolved; retain an unqueued fence as
        # QueueFailed if marker removal itself fails so teardown can retry it.
        if ($publication.ProvenUnpublished) {
            $activation.QueueFailed = $true
            try {
                [IO.File]::Delete($marker)
                $session.PendingActivation = $null
            }
            catch { Write-Warning "Could not remove pending activation marker after indirect command failure: $_" }
        }
        throw $failure
    }
}

function Wait-IndirectMoveActivation([int] $BudgetSeconds = $TimeoutSeconds) {
    $activation = $session.PendingActivation
    if (!$activation -or !$activation.Indirect) { throw 'No indirect move activation is pending.' }
    if ($activation.QueueFailed) { throw 'The pending indirect move activation failed before queuing a broker command.' }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $entries = @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $session.RunRoot) -Filter $activation.ReceiptPattern |
            Where-Object FullName -NotIn $activation.PriorReceipts)
        foreach ($entry in $entries) {
            $receipt = Get-Content -LiteralPath ('FileSystem::' + $entry.FullName) -Raw | ConvertFrom-Json
            $receiptStem = '{0}-{1:D19}' -f $receipt.ProcessId, [long]$receipt.StartTicks
            Check ($entry.Name -ceq "move-entry-$receiptStem.json") 'The move entry filename does not match its process identity.'
            if (!$activation.Identity -or $activation.Identity.Id -ne $receipt.ProcessId -or $activation.Identity.StartTicks -ne $receipt.StartTicks) {
                if ($activation.Identity) { $activation.UnexpectedReceiver = $true }
                # A duplicate can race the old receiver exiting. Retain the actual
                # replacement before rejecting it; never clear against a stale PID.
                $activation.Identity = Register-IsolatedTestProcess $session $receipt.ProcessId -ExpectedStartTicks $receipt.StartTicks
                $activation.Receipt = $entry.FullName
            }
        }
        if ($entries.Count -gt 1) { throw 'Multiple receivers acknowledged one move activation.' }
        $currentDelivery = !$activation.Existing -or $entries.Count -gt 0
        if (!$currentDelivery) {
            foreach ($ready in Get-ChildItem -Force -LiteralPath ('FileSystem::' + $session.RunRoot) -Filter "lifecycle-$($activation.Existing.Id)-ready-*.json" |
                Where-Object FullName -NotIn $activation.PriorReadyReceipts) {
                $observed = Get-Content -LiteralPath ('FileSystem::' + $ready.FullName) -Raw | ConvertFrom-Json
                if ($observed.ProcessId -eq $activation.Existing.Id -and $observed.StartTicks -eq $activation.Existing.StartTicks) {
                    $currentDelivery = $true
                }
            }
        }
        if ((Test-Path -LiteralPath ('FileSystem::' + $activation.BrokerPath)) -and $activation.Identity -and $currentDelivery) {
            $broker = [IO.File]::ReadAllLines($activation.BrokerPath)
            $receiver = Get-Content -LiteralPath ('FileSystem::' + $activation.Receipt) -Raw | ConvertFrom-Json
            Check ($broker.Length -eq 3 -and [long]$broker[0] -eq $activation.Source.StartTicks -and
                $broker[1] -ceq $receiver.TransferId -and $broker[2] -ceq 'True') 'The completed broker call does not match its receiving process.'
            $null = $activation.CompletionSource.TrySetResult([uint32]$activation.Identity.Id)
            Complete-IsolatedTestActivation $session
            if ($activation.UnexpectedReceiver) { throw 'Duplicate activation unexpectedly replaced its retained receiver.' }
            return $activation.Identity
        }
        Start-Sleep -Milliseconds 25
    } while ($watch.Elapsed.TotalSeconds -lt $BudgetSeconds)
    throw 'The move broker/receiver handshake is unresolved; the pending fence retains its isolated registration.'
}

function Get-MoveProcessStem($Identity) {
    return '{0}-{1:D19}' -f $Identity.Id, [long]$Identity.StartTicks
}

function Wait-PendingMoveImport($Receiver, [int] $BudgetSeconds = 30) {
    $stem = Get-MoveProcessStem $Receiver
    $ack = Join-Path $session.RunRoot "pending-move-import-$stem.txt"
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        Assert-NoLifecycleFailure $Receiver
        if (!(Get-IsolatedTestProcess $Receiver)) {
            # A failure can publish between the first scan and process exit.
            Assert-NoLifecycleFailure $Receiver
            throw 'The pending import receiver exited before acknowledging readiness.'
        }
        if (Test-Path -LiteralPath ('FileSystem::' + $ack)) { break }
        if ($watch.Elapsed.TotalSeconds -gt $BudgetSeconds) { throw 'The AOT receiver did not reach pending import.' }
        Start-Sleep -Milliseconds 25
    }
    $entry = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $session.RunRoot "move-entry-$stem.json")) -Raw | ConvertFrom-Json
    Check ($entry.ProcessId -eq $Receiver.Id -and $entry.StartTicks -eq $Receiver.StartTicks) 'The pending move entry does not match its retained receiver.'
    return @{ TransferId = $entry.TransferId; ActiveInstance = [IO.File]::ReadAllText($ack) }
}

function Start-GatedMoveActivation($Source, [string] $Command, [int] $SourceActivations) {
    $gate = Join-Path $session.RunRoot 'pending-move-import-gate.txt'
    [IO.File]::WriteAllText($gate, $session.RunId)
    $gateFailed = $false
    try {
        Start-IndirectMoveActivation $Source $Command
        $receiver = Wait-IndirectMoveActivation
        $pending = Wait-PendingMoveImport $receiver
        $receiverKey = ([guid]$pending.TransferId).ToString()
        Check ($pending.ActiveInstance -cne $receiverKey) "A pending receiver published itself as active during $Command."
        $file = Join-Path $session.RunRoot 'pending-routing-file.npdtest'
        [IO.File]::WriteAllText($file, 'ordinary activation while a receiver is pending')
        $activated = Register-IsolatedTestProcess $session ($driver.OpenFile($file))
        Check ($activated.Id -eq $Source.Id) 'An ordinary file activation selected the pending receiver.'
        Close-IsolatedTestProcess $session $activated
        $state = Wait-Observation $Source ready $SourceActivations
        $expected = (Get-FileHash -LiteralPath ('FileSystem::' + $file) -Algorithm SHA256).Hash
        Check ($state.TextHash -ceq $expected -and $state.ActiveInstance -eq $state.Instance) 'The ordinary file was not opened exactly in the eligible source.'
        return $receiver
    }
    catch { $gateFailed = $true; throw }
    finally {
        try { [IO.File]::Delete($gate) }
        catch { if (!$gateFailed) { throw }; Write-Warning "Could not remove move import gate: $_" }
    }
}

function Check-WindowMove {
    [IO.File]::WriteAllText((Join-Path $session.Layout 'ProtocolTestRun.txt'), $session.RunId)
    $source = Start-IsolatedTestProcess $session '--lifecycle-open'
    $before = Wait-Observation $source ready
    Send-Command $source verify-ready-selection
    $null = Wait-Observation $source verify-ready-selection
    if ($PerformanceRounds -gt 0) {
        $null = Wait-IdleCpu
        Send-Command $source measure-move-state
        $null = Wait-Observation $source measure-move-state
        Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $session.RunRoot 'window-move-capture.json')) -Destination ('FileSystem::' + $session.Root)
        Start-IndirectMoveActivation $source move-large-tab
        $largeTarget = Wait-IndirectMoveActivation
        $largeReady = Wait-Observation $largeTarget ready
        $largeMove = Wait-Observation $source move-large-tab
        Send-Command $largeTarget verify-large-move
        $largeVerified = Wait-Observation $largeTarget verify-large-move
        Check ($largeMove.MoveVerified -and $largeVerified.MoveVerified -and !$largeReady.Primary) 'The large move did not preserve its document and native history.'
        Close-LifecycleProcess $largeTarget
        Send-Command $source after-large-move
        $largeClosed = Wait-Observation $source after-large-move
        @($largeReady, $largeMove, $largeVerified, $largeClosed) | ConvertTo-Json -Depth 5 |
            Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.Root 'window-move-large.json'))
    }
    $target = Start-GatedMoveActivation $source move-tab 2
    Check ($source.Id -ne $target.Id) 'The move did not create a different process.'
    $received = Wait-Observation $target ready
    $null = Wait-Observation $source move-tab
    Send-Command $source close-routing-file
    $moved = Wait-Observation $source close-routing-file
    Check ($received.RoutingReady -and !$received.PendingWindowMove) 'The imported receiver did not become available for ordinary routing.'
    Check ($moved.MoveVerified -and $moved.Tabs -eq $before.Tabs -and $moved.TextHash -ceq $before.TextHash) 'The background move changed the remaining source workspace.'
    Check (!$received.Primary -and $received.Tabs -eq 1) 'The receiver restored the wrong workspace.'
    Send-Command $target verify-moved-tab
    $verified = Wait-Observation $target verify-moved-tab
    Check $verified.MoveVerified 'The receiving process did not verify live document state.'
    Arrange-LifecycleProcesses $source $target
    Focus-LifecycleProcess $target
    Send-Command $target focus-moved-input
    $null = Wait-Observation $target focus-moved-input
    [OwnedWindowActivation]::RequireIdle()
    [PackagedAppDriver]::KeyThenCharacter($target.Id, 0x23, [char]'Q', $true)
    Send-Command $target verify-move-input
    $null = Wait-Observation $target verify-move-input
    $ordinary = Start-IsolatedTestProcess $session '--lifecycle-open'
    Check ($ordinary.Id -eq $target.Id) 'A ready receiver was not available to ordinary activation.'
    $null = Wait-Observation $target ready 2
    Close-IsolatedTestProcess $session $ordinary
    Start-IndirectMoveActivation $source repeat-move $target
    $null = Wait-IndirectMoveActivation
    $null = Wait-Observation $source repeat-move
    $repeated = Wait-Observation $target ready 3
    Check ($repeated.Tabs -eq 1 -and $repeated.TextHash -ceq $received.TextHash) 'Duplicate activation reimported or changed the document.'
    Close-LifecycleProcess $target
    # Replay reuses the closed receiver's instance key. Its last-active hint
    # can outlive the process, so establish a distinct baseline before testing
    # whether the pending receiver advertises itself.
    Send-Command $source clear-active
    $baseline = Wait-Observation $source clear-active
    Check ($baseline.ActiveInstance -cne $received.Instance) 'The closed receiver still owns the last-active hint before replay.'
    $rejected = Start-GatedMoveActivation $source repeat-move 3
    $null = Wait-Observation $source repeat-move
    Send-Command $source close-routing-file
    $null = Wait-Observation $source close-routing-file
    if (!$rejected.Process.WaitForExit(15000)) { throw 'A replay receiver remained registered after failing import.' }
    Assert-FrameworkExitMarker $rejected -PendingRetirement
    Check ($rejected.Process.ExitCode -eq $session.FrameworkExitCode) 'The rejected receiver did not complete framework shutdown.'
    Close-IsolatedTestProcess $session $rejected
    # Arrangement may legitimately clamp the source viewport on a taller screen.
    # Compare the move with its current source, not with its pre-resize position.
    Send-Command $source before-last-move
    $beforeLastMove = Wait-Observation $source before-last-move
    Start-IndirectMoveActivation $source move-last-tab
    $lastTarget = Wait-IndirectMoveActivation
    $lastState = Wait-Observation $lastTarget ready
    Check (!$lastState.Primary -and $lastState.Tabs -eq 1 -and $lastState.TextHash -ceq $before.TextHash -and
        $lastState.FirstVisibleLine -eq $beforeLastMove.FirstVisibleLine) 'Last-tab move changed the document or viewport.'
    if (!$source.Process.WaitForExit(15000)) { throw 'Moving the last tab did not retire the source process.' }
    Assert-FrameworkExitMarker $source
    Check ($source.Process.ExitCode -eq $session.FrameworkExitCode) 'Last-tab source did not complete framework shutdown.'
    Close-IsolatedTestProcess $session $source
    Close-LifecycleProcess $lastTarget
    @($before, $received, $moved, $verified, $repeated, $beforeLastMove, $lastState) | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.Root 'window-move-broker.json'))
    Write-Output 'PASS: real ValueSet broker/AOT move, background and last-tab source, RTL/selection/undo/redo, duplicate activation and closed-receiver replay refusal.'
}

$cleanupErrors = [Collections.Generic.List[string]]::new()
try {
    $session = Start-IsolatedTestPackage -Platform $Platform -Configuration $Configuration -IntegrationHost Lifecycle -SourceLayout $SourceLayout
    $driver = [PackagedAppDriver]::new("$($session.Package.PackageFamilyName)!App", $session.Package.PackageFullName)
    $seed = Start-IsolatedTestProcess $session '--lifecycle-seed'
    $seedState = Wait-Observation $seed seeded
    $expected = (Get-Content -LiteralPath ('FileSystem::' + (Join-Path $session.RunRoot 'lifecycle-fixture.txt')) -Raw)
    Check ($seedState.TextHash -ceq $expected) 'The real-editor fixture did not publish its expected text.'
    $session.LastActiveInstance = $seedState.Instance
    $session.ClosedInstance = $seedState.Instance
    Close-LifecycleProcess $seed
    if ($SnapshotSettingOnly) {
        Check-SnapshotSettingABA
        Write-Output "Snapshot setting report: $($session.Root)"
    }
    elseif ($WindowMoveOnly) {
        Check-DeclinedPrelaunch -FrameworkControl
        Check-WindowMove
        Write-Output "Window move report: $($session.Root)"
    }
    else {
        Measure-Activation $false $expected
        Measure-Activation $true $expected
        Write-Output 'PASS: real cold launch and prelaunch/suspend/user activation restore exact text and first-paint viewport.'
        Check-DeclinedPrelaunch -FrameworkControl
        Check-MultiWindowRouting
        Check-SnapshotSettingABA
        Check-ActivationPresentation
        for ($round = 0; $round -lt $PerformanceRounds; $round++) {
            foreach ($prepared in $(if ($round % 2 -eq 0) { @($false, $true) } else { @($true, $false) })) {
                Measure-Activation $prepared $expected $true
            }
        }
        Write-Output "Lifecycle report: $($session.Root)"
    }
}
catch {
    $primaryFailure = $_
    if ($session) {
        try { $_ | Out-String | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.Root 'lifecycle-failure.txt')) }
        catch { $cleanupErrors.Add("Recording lifecycle failure failed: $_") }
    }
}
finally {
    if ($driver) {
        try { $driver.Dispose() }
        catch { $cleanupErrors.Add("Disposing lifecycle driver failed: $_") }
    }
    if ($session) {
        if ($session.PendingActivation -and $session.PendingActivation.Indirect -and !$session.PendingActivation.QueueFailed) {
            try { $null = Wait-IndirectMoveActivation -BudgetSeconds 15 }
            catch { Write-Warning "Indirect activation remains fenced: $_" }
        }
        try { Complete-IsolatedTestPackage $session }
        catch { $cleanupErrors.Add($_.ToString()) }
    }
}
if ($primaryFailure) {
    foreach ($cleanupError in $cleanupErrors) {
        Write-Warning "Additional lifecycle cleanup failure: $cleanupError"
    }
    throw $primaryFailure
}
if ($cleanupErrors.Count) { throw ($cleanupErrors -join "`n") }
