# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 7.4
. (Join-Path $PSScriptRoot '../src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
# One registration/desktop owner shared by ordinary, UIA and drag integration runs.
if (!('IsolatedTestProcess' -as [type])) { Add-Type -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'IsolatedTestProcess.cs')) }
# ACTIVATEOPTIONS::AO_PRELAUNCH from ShObjIdl_core.h. Ordinary activation is zero.
$script:IsolatedPrelaunchActivationOption = [uint32] 0x02000000

function Assert-IsolatedTestPreservation {
    param([hashtable] $Session)
    foreach ($path in $Session.PriorDirectories) {
        if (!(Test-Path -LiteralPath ('FileSystem::' + $path) -PathType Container)) { throw "Pre-existing test directory disappeared: $path" }
    }
    foreach ($path in $Session.Before.Keys) {
        if (!(Test-Path -LiteralPath ('FileSystem::' + $path) -PathType Leaf) -or
            (Get-FileHash -LiteralPath ('FileSystem::' + $path) -Algorithm SHA256).Hash -ne $Session.Before[$path]) {
            throw "Pre-existing test data changed: $path"
        }
    }
}

function Assert-IsolatedTestRunOwnership {
    param([hashtable] $Session)
    if ($Session.Completed) { throw 'The isolated test session has already completed.' }
    $registered = Get-AppxPackage -Name Notepads.Editor.Tests
    if (!$registered -or $registered.PackageFullName -ne $Session.Package.PackageFullName -or
        [IO.Path]::GetFullPath($registered.InstallLocation) -ne $Session.Layout) {
        throw 'The isolated test registration changed. No further process may be launched.'
    }
    if ((Get-Content -LiteralPath ('FileSystem::' + (Join-Path $Session.RunRoot 'runner-sentinel.txt')) -Raw) -ne $Session.RunId) {
        throw 'The owned test sentinel changed.'
    }
}

function Get-IsolatedTestProcess {
    param([hashtable] $Identity)
    if ($Identity.Verified -and $Identity.Process -and $Identity.Process.HasExited) { return $null }
    $process = Get-Process -Id $Identity.Id -ErrorAction SilentlyContinue
    if ($process) {
        try {
            if (!$Identity.Verified -or !$Identity.Process -or $process.Path -ne $Identity.Path -or
                $process.StartTime.ToUniversalTime().Ticks -ne $Identity.StartTicks) {
                throw 'The activated PID no longer has the verified executable and creation time; it was left untouched.'
            }
            return $Identity.Process
        }
        catch {
            # The process can exit between the retained-handle check above and
            # this PID lookup. Its exact handle still owns exit-code validation;
            # a live mismatch must continue to fail without touching the process.
            if ($Identity.Verified -and $Identity.Process -and $Identity.Process.HasExited) { return $null }
            throw
        }
        finally { $process.Dispose() }
    }
    return $null
}

function Assert-IsolatedTestExit {
    param([hashtable] $Identity)
    if (!$Identity.Verified -or !$Identity.Process -or !$Identity.Process.HasExited) {
        throw 'The verified test process has not exited.'
    }
    $Identity.ExitCode = $Identity.Process.get_ExitCode()
    if (!$Identity.ExpectedTermination -and $Identity.ExitCode -ne 0) {
        throw "The test process exited with code $($Identity.ExitCode); a published PASS cannot override a process failure."
    }
}

function Close-IsolatedTestProcess {
    param([hashtable] $Session, [hashtable] $Identity)
    if ($Identity.Process) { $Identity.Process.Dispose(); $Identity.Process = $null }
    $null = $Session.Processes.Remove($Identity)
}

function Start-IsolatedTestProcess {
    param([hashtable] $Session, [string] $Argument, [switch] $ExpectedTermination,
        [switch] $Prelaunch)
    Assert-IsolatedTestRunOwnership $Session
    if ($Session.PendingActivation) { throw 'An unfinished activation still owns the isolated registration.' }
    $options = if ($Prelaunch) { $script:IsolatedPrelaunchActivationOption } else { [uint32] 0 }
    $id = [PreservingUwpTestLauncher]::Launch("$($Session.Package.PackageFamilyName)!App", "--test-run $($Session.RunId) $Argument", $options)
    return Register-IsolatedTestProcess $Session $id -ExpectedTermination:$ExpectedTermination
}

function Start-IsolatedTestActivation {
    param([hashtable] $Session, [string] $Argument, [string] $ReceiptPattern,
        [switch] $Prelaunch, [switch] $Protocol)
    if ($Protocol -and $Prelaunch) { throw 'Protocol activation cannot be prelaunch.' }
    Assert-IsolatedTestRunOwnership $Session
    $marker = Join-Path $Session.Layout 'PendingTestActivation.txt'
    if ($Session.PendingActivation -or (Test-Path -LiteralPath ('FileSystem::' + $marker))) {
        throw 'An unfinished activation still owns the isolated registration.'
    }
    $activation = @{ Task = $null; QueueFailed = $false; Identity = $null; BrokerIdentity = $null; Receipt = $null; Marker = $marker; ReceiptPattern = $ReceiptPattern
        PriorReceipts = @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $Session.RunRoot) -Filter $ReceiptPattern | ForEach-Object FullName) }
    # Persist the fence before queuing work. If the broker never returns, a later
    # runner must not replace the registration underneath that outstanding call.
    [IO.File]::WriteAllText($marker, $Session.RunId)
    $Session.PendingActivation = $activation
    try {
        $options = if ($Prelaunch) { $script:IsolatedPrelaunchActivationOption } else { [uint32] 0 }
        if ($Protocol) {
            [IO.File]::WriteAllText((Join-Path $Session.Layout 'ProtocolTestRun.txt'), $Session.RunId)
            $activation.Task = [PreservingUwpTestLauncher]::LaunchProtocolAsync("$($Session.Package.PackageFamilyName)!App", 'notepads://newinstance')
        }
        else {
            $activation.Task = [PreservingUwpTestLauncher]::LaunchAsync("$($Session.Package.PackageFamilyName)!App",
                "--test-run $($Session.RunId) $Argument", $options)
        }
    }
    catch {
        $failure = $_
        # Both LaunchAsync and LaunchProtocolAsync run COM activation strictly
        # inside Task.Run; failing before Task assignment proves no broker call
        # was queued. Retain the fence if marker removal itself fails.
        if (!$activation.Task) {
            $activation.QueueFailed = $true
            try {
                [IO.File]::Delete($marker)
                $Session.PendingActivation = $null
            }
            catch { Write-Warning "Could not remove pending activation marker after launch failure: $_" }
        }
        throw $failure
    }
    return $activation
}

function Complete-IsolatedTestActivation {
    param([hashtable] $Session)
    $activation = $Session.PendingActivation
    if (!$activation) { return }
    if ($activation.QueueFailed -and (!$activation.Task -or ($activation.Indirect -and !$activation.Task.IsCompleted))) {
        [IO.File]::Delete($activation.Marker)
        $Session.PendingActivation = $null
        return
    }
    if (!$activation.Task -or !$activation.Task.IsCompleted) { return }
    $failed = $false
    try {
        $id = $activation.Task.GetAwaiter().GetResult()
        if (!$activation.Identity) {
            if ($activation.IdentityRegistrationError) { throw $activation.IdentityRegistrationError }
            try { $activation.Identity = Register-IsolatedTestProcess $Session $id }
            catch { $activation.IdentityRegistrationError = $_; throw }
        }
        if ($id -ne $activation.Identity.Id) {
            # Retain both identities for guarded cleanup before rejecting a
            # broker result that disagrees with the callback receipt.
            if (!$activation.BrokerIdentity) {
                if ($activation.BrokerRegistrationError) { throw $activation.BrokerRegistrationError }
                try { $activation.BrokerIdentity = Register-IsolatedTestProcess $Session $id }
                catch { $activation.BrokerRegistrationError = $_; throw }
            }
            throw 'The activation result and callback process differ.'
        }
    }
    catch { $failed = $true; throw }
    finally {
        # A settled call cannot launch later. Retain its result even if receipt
        # parsing/validation failed, then release the registration fence only
        # after physical marker removal succeeds.
        try {
            [IO.File]::Delete($activation.Marker)
            $Session.PendingActivation = $null
        }
        catch {
            if (!$failed) { throw }
            Write-Warning "Could not remove pending activation marker: $_"
        }
    }
}

function Wait-IsolatedTestActivation {
    param([hashtable] $Session, [ValidateRange(0, 60000)] [int] $TimeoutMilliseconds = 15000)
    $activation = $Session.PendingActivation
    if (!$activation) { throw 'There is no pending isolated activation.' }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $waitFailed = $false
    try {
        if ($activation.Indirect) {
            if ($activation.QueueFailed) { throw 'The pending indirect activation failed before queuing a broker command.' }
            throw 'The pending indirect activation cannot be awaited by the direct activation waiter.'
        }
        if (!$activation.Task) {
            if ($activation.QueueFailed) { throw 'The pending isolated activation failed before queuing a launch task.' }
            throw 'The pending isolated activation has no launch task; its registration remains fenced.'
        }
        do {
            # The activation callback can hold the broker until its exact process
            # is retained. Cleanup must continue this handshake after a timeout.
            if (!$activation.Receipt) {
                $receipts = @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $Session.RunRoot) -Filter $activation.ReceiptPattern |
                    Where-Object FullName -NotIn $activation.PriorReceipts)
                if ($receipts.Count -gt 1) { throw 'More than one process acknowledged the same isolated activation.' }
                if ($receipts.Count) {
                    $receipt = Get-Content -LiteralPath ('FileSystem::' + $receipts[0].FullName) -Raw | ConvertFrom-Json
                    if (!$activation.Identity) {
                        $activation.Identity = Register-IsolatedTestProcess $Session $receipt.ProcessId -ExpectedStartTicks $receipt.StartTicks
                    }
                    if ($activation.Identity.Id -ne $receipt.ProcessId -or $activation.Identity.StartTicks -ne $receipt.StartTicks) {
                        throw 'The activation receipt does not identify the retained process.'
                    }
                    $activation.Receipt = $receipts[0].FullName
                }
            }
            if ($activation.Task.IsCompleted) {
                Complete-IsolatedTestActivation $Session
                if ($activation.Receipt) { return $activation.Identity }
            }
            if ($watch.Elapsed.TotalMilliseconds -ge $TimeoutMilliseconds) {
                throw 'The isolated activation did not finish its broker/receipt handshake.'
            }
            Start-Sleep -Milliseconds 25
        } while ($true)
    }
    catch { $waitFailed = $true; throw }
    finally {
        try { Complete-IsolatedTestActivation $Session }
        catch {
            if (!$waitFailed) { throw }
            Write-Warning "Could not complete isolated activation after failure: $_"
        }
    }
}

function Register-IsolatedTestProcess {
    param([hashtable] $Session, [uint32] $ProcessId, [long] $ExpectedStartTicks = 0, [switch] $ExpectedTermination)
    # The caller verifies run ownership before activation. Retain the returned
    # process before further package queries or I/O can race a short-lived host.
    $identity = @{ Id = $ProcessId; Path = $Session.Executable; StartTicks = 0L; Verified = $false; ExpectedTermination = [bool]$ExpectedTermination; Process = $null }
    $Session.Processes.Add($identity)
    $process = [IsolatedTestProcess]::new($ProcessId)
    $identity.Process = $process
    # The wrapper retains an exact handle with limited rights. Metadata, waiting,
    # exit-code reads and termination all refer to that same process instance.
    if ($process.Path -ne $Session.Executable) { throw 'Activation returned an unowned executable.' }
    $identity.StartTicks = $process.StartTime.ToUniversalTime().Ticks
    if ($ExpectedStartTicks -and $identity.StartTicks -ne $ExpectedStartTicks) { throw 'Activation process creation time does not match its receipt.' }
    $identity.Verified = $true
    [IO.File]::WriteAllText((Join-Path $Session.RunRoot "retained-process-$ProcessId.txt"),
        $identity.StartTicks.ToString([Globalization.CultureInfo]::InvariantCulture))
    return $identity
}

function Stop-IsolatedTestProcess {
    param([hashtable] $Session, [hashtable] $Identity, [switch] $CleanupAfterFailure, [switch] $RecordExitCode)
    $process = Get-IsolatedTestProcess $Identity
    if ($process) {
        if (!$Identity.ExpectedTermination -and !$CleanupAfterFailure) {
            throw 'An ordinary test did not exit cleanly; forced termination cannot count as PASS.'
        }
        $process.Kill()
        if (!$process.WaitForExit(5000)) { throw 'The exact owned test process did not exit.' }
    }
    if ($RecordExitCode -and $Identity.Verified -and $Identity.Process -and $Identity.Process.HasExited) {
        $Identity.ExitCode = $Identity.Process.get_ExitCode()
    }
    Close-IsolatedTestProcess $Session $Identity
}

function Invoke-IsolatedTestCleanup {
    param([Collections.Generic.List[string]] $Failures, [string] $Description, [scriptblock] $Action)
    try { & $Action }
    catch { $Failures.Add("${Description}: $_") }
}

function Invoke-IsolatedTestPhase {
    param([hashtable] $Session, [string] $Argument, [int] $TimeoutSeconds = 180, [switch] $WaitForUserExit)
    $Session.Phase++
    $resultPath = Join-Path $Session.RunRoot 'results.txt'
    $reportPath = Join-Path $Session.RunRoot 'report.json'
    foreach ($path in @($resultPath, $reportPath)) { if (Test-Path -LiteralPath ('FileSystem::' + $path)) { Remove-Item -Force -LiteralPath ('FileSystem::' + $path) } }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $identity = $null
    $documentAliases = [Collections.Generic.List[string]]::new()
    $folder = $null
    $brokerRoot = $null
    $protocol = Join-Path $Session.RunRoot 'document-grants.json'
    $grantHost = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $grantScript = Join-Path $PSScriptRoot 'IsolatedDocumentGrants.ps1'
    $phaseFailed = $false
    $primaryFailure = $null
    $phaseResult = $null
    $phaseSummary = $null
    $evidenceFailures = [Collections.Generic.List[string]]::new()
    $cleanupFailures = [Collections.Generic.List[string]]::new()
    try {
        if ($Argument -eq '--documents') {
            # Keep ordinary user ACLs. Only these named files get a WinRT grant.
            $newRoot = Join-Path ([IO.Path]::GetTempPath()) ('NotepadsBrokered-' + [Guid]::NewGuid().ToString('N'))
            $brokerRoot = (New-Item -ItemType Directory -Path ('FileSystem::' + $newRoot) -ErrorAction Stop).FullName
            $real = (New-Item -ItemType Directory -Path ('FileSystem::' + (Join-Path $brokerRoot 'real')) -ErrorAction Stop).FullName
            foreach ($name in @('canonical.txt', 'Case-Entry.txt', 'leaf-source.txt', 'ungranted.txt', 'real\junction.txt', 'real\ungranted.txt')) {
                [IO.File]::WriteAllText((Join-Path $brokerRoot $name), 'brokered original')
            }
            $null = New-Item -ItemType Junction -Path ('FileSystem::' + (Join-Path $brokerRoot 'alias')) -Target $real -ErrorAction Stop
            try {
                $null = [IO.File]::CreateSymbolicLink((Join-Path $brokerRoot 'leaf-link.txt'), (Join-Path $brokerRoot 'leaf-source.txt'))
            }
            catch {
                $cause = $_.Exception.GetBaseException()
                if ($cause -isnot [PlatformNotSupportedException] -and $cause -isnot [UnauthorizedAccessException] -and
                    ($cause.HResult -band 0xffff) -notin @(5, 50, 1314)) { throw }
            }
            & $grantHost -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $grantScript -FixtureRoot $brokerRoot -Protocol $protocol
            if ($LASTEXITCODE -ne 0) { throw 'The desktop host could not publish the isolated document grants.' }
            $folder = New-Item -ItemType Directory -Path ('FileSystem::' + (Join-Path $Session.RunRoot 'document-targets')) -Force
            $other = New-Item -ItemType Directory -Path ('FileSystem::' + (Join-Path $Session.RunRoot 'document-other-targets')) -Force
            $linkTargets = [ordered]@{ 'document-alias' = $folder; 'document-retarget' = $folder; 'document-standby' = $other }
            foreach ($entry in $linkTargets.GetEnumerator()) {
                $alias = New-Item -ItemType Junction -Path ('FileSystem::' + (Join-Path $Session.RunRoot $entry.Key)) -Target $entry.Value.FullName -ErrorAction Stop
                $documentAliases.Add($alias.FullName)
            }
            # The retarget test can exit with the original junction parked between two moves.
            $documentAliases.Add((Join-Path $Session.RunRoot 'document-parked'))
            $parentCaseRoot = Join-Path $Session.RunRoot 'document-parent-case'
            $parentCaseOther = New-Item -ItemType Directory -Path ('FileSystem::' + (Join-Path $parentCaseRoot 'PARENT')) -Force
            $parentCaseRedirect = New-Item -ItemType Junction -Path ('FileSystem::' + (Join-Path $parentCaseRoot 'redirect')) -Target $parentCaseOther.FullName -ErrorAction Stop
            $documentAliases.Add($parentCaseRedirect.FullName)
            $documentAliases.Add((Join-Path $Session.RunRoot 'document-parent-case-setup\redirect'))
            # A dangling UNC target exercises local link protection without any SMB permissions.
            $uncUnavailable = Join-Path $Session.RunRoot 'document-unc-symlink-unavailable.txt'
            [IO.File]::Delete($uncUnavailable)
            try {
                $uncLink = [IO.Directory]::CreateSymbolicLink((Join-Path $Session.RunRoot 'document-unc-link'),
                    ('\\localhost\Notepads-Unavailable-' + $Session.RunId + '\documents'))
                $documentAliases.Add($uncLink.FullName)
                # The app can open an existing file link even when its package cannot create one.
                $leafTarget = Join-Path $folder.FullName 'leaf-source.txt'
                [IO.File]::WriteAllText($leafTarget, 'leaf original')
                $null = [IO.File]::CreateSymbolicLink((Join-Path $folder.FullName 'leaf-link.txt'), $leafTarget)
                $documentAliases.Add((Join-Path $Session.RunRoot 'document-unc-parked'))
            }
            catch {
                $cause = $_.Exception.GetBaseException()
                $code = $cause.HResult -band 0xffff
                if ($cause -isnot [PlatformNotSupportedException] -and $cause -isnot [UnauthorizedAccessException] -and
                    $code -notin @(5, 50, 1314)) { throw }
                [IO.File]::WriteAllText($uncUnavailable, "$($cause.GetType().Name) (0x$($cause.HResult.ToString('X8')))")
            }
        }
        $identity = Start-IsolatedTestProcess $Session $Argument
        while (!(Test-Path -LiteralPath ('FileSystem::' + $resultPath))) {
            if (!(Get-IsolatedTestProcess $identity)) {
                # Atomic publication can complete after the first file check
                # but before process exit is observed. Validate the published
                # result, report and retained exit code through the normal path.
                if (Test-Path -LiteralPath ('FileSystem::' + $resultPath)) { break }
                throw "Test exited without a result: $Argument; $($Session.RunRoot)"
            }
            if ($watch.Elapsed.TotalSeconds -ge $TimeoutSeconds) { throw "Test phase timed out: $Argument; $($Session.RunRoot)" }
            Start-Sleep -Milliseconds 100
        }
        $process = $identity.Process
        if ($WaitForUserExit -and $process) {
            Write-Output 'Preview is ready. Close its window to finish and restore the previous test registration.'
            while (!$process.WaitForExit(1000)) { $null = Get-IsolatedTestProcess $identity }
        }
        elseif ($process -and !$process.WaitForExit(10000)) {
            throw "Test published a result but failed to exit cleanly: $Argument"
        }
        Assert-IsolatedTestExit $identity
        Close-IsolatedTestProcess $Session $identity
        $result = Get-Content -LiteralPath ('FileSystem::' + $resultPath) -Raw
        if (!(Test-Path -LiteralPath ('FileSystem::' + $reportPath))) { throw "Test phase omitted its structured completion report: $Argument" }
        $report = Get-Content -LiteralPath ('FileSystem::' + $reportPath) -Raw | ConvertFrom-Json
        if ($report.Status -ne 'PASS' -or $report.Phase -ne $Argument -or $result -match 'FAIL:' -or $result -notmatch '(?m)^PASS(?::| )') {
            throw "Isolated phase failed: $Argument`n$result"
        }
        # Hash prior data once when taking the baseline and once after restoration.
        # Rehashing a large retained test history for every phase adds seconds per
        # process without strengthening the final preservation contract.
        Assert-IsolatedTestRunOwnership $Session
        $phaseResult = $result
        $phaseSummary = ("PASS phase {0}: {1:N0} ms" -f $Argument, $watch.Elapsed.TotalMilliseconds)
    }
    catch {
        $phaseFailed = $true
        $primaryFailure = $_
    }
    finally {
        try {
            # A timed-out document test may still have a no-delete handle on a
            # fixture link at its active or parked name. Release it before cleanup.
            if ($phaseFailed -and $documentAliases.Count -and $identity -and $identity.Process) {
                try { Stop-IsolatedTestProcess $Session $identity -CleanupAfterFailure -RecordExitCode }
                catch { $cleanupFailures.Add("Could not stop the failed document test: $_") }
            }
            # Preserve this phase before cleanup starts another process and replaces
            # the shared protocol files, including PASS followed by a native crash.
            foreach ($name in @('results.txt', 'report.json', 'progress.txt')) {
                try {
                    $source = Join-Path $Session.RunRoot $name
                    if (Test-Path -LiteralPath ('FileSystem::' + $source)) {
                        Copy-Item -LiteralPath ('FileSystem::' + $source) -Destination ('FileSystem::' + (Join-Path $Session.Root "phase-$($Session.Phase)-$name"))
                    }
                }
                catch { $evidenceFailures.Add("Preserving $name failed: $_") }
            }
            try {
                $workspaceLog = Join-Path $Session.RunRoot 'workspace.log'
                if ($phaseFailed -and (Test-Path -LiteralPath ('FileSystem::' + $workspaceLog) -PathType Leaf)) {
                    Copy-Item -LiteralPath ('FileSystem::' + $workspaceLog) -Destination ('FileSystem::' + (Join-Path $Session.Root "phase-$($Session.Phase)-workspace-log.txt"))
                }
            }
            catch { $evidenceFailures.Add("Preserving workspace.log failed: $_") }
            try {
                if ($identity -and $identity.Process -and $identity.Process.HasExited) { $identity.ExitCode = $identity.Process.get_ExitCode() }
                if ($identity -and $identity.ContainsKey('ExitCode')) {
                    @{ ProcessId = $identity.Id; ExitCode = $identity.ExitCode } |
                        ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $Session.Root "phase-$($Session.Phase)-process.json")) -Encoding utf8
                }
            }
            catch { $evidenceFailures.Add("Preserving process exit metadata failed: $_") }
        }
        finally {
            if ($brokerRoot) {
                Invoke-IsolatedTestCleanup $cleanupFailures 'Revoke document grants' {
                    & $grantHost -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $grantScript -FixtureRoot $brokerRoot -Protocol $protocol -Release
                    if ($LASTEXITCODE -ne 0) { throw 'The desktop host could not revoke the isolated document grants.' }
                }
                Invoke-IsolatedTestCleanup $cleanupFailures 'Remove document grant protocol' { [IO.File]::Delete($protocol) }
                Invoke-IsolatedTestCleanup $cleanupFailures 'Remove brokered document fixtures' {
                    $normalizedRoot = [IO.Path]::GetFullPath($brokerRoot).TrimEnd('\', '/')
                    $tempParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
                    if ($normalizedRoot -ine $brokerRoot.TrimEnd('\', '/') -or
                        [IO.Path]::GetDirectoryName($normalizedRoot).TrimEnd('\', '/') -ine $tempParent -or
                        [IO.Path]::GetFileName($normalizedRoot) -notmatch '^NotepadsBrokered-[a-f0-9]{32}$' -or
                        ([IO.File]::GetAttributes($normalizedRoot) -band [IO.FileAttributes]::ReparsePoint)) {
                        throw 'Unexpected brokered document fixture during cleanup.'
                    }
                    # Unlink first and never recurse through an alias or the fixture.
                    $alias = Join-Path $normalizedRoot 'alias'
                    Invoke-IsolatedTestCleanup $cleanupFailures 'Remove brokered document alias' {
                        if ([IO.Directory]::Exists($alias)) { [IO.Directory]::Delete($alias) }
                    }
                    foreach ($dir in @((Join-Path $normalizedRoot 'real'), $normalizedRoot)) {
                        Invoke-IsolatedTestCleanup $cleanupFailures "Remove brokered document directory $dir" {
                            if ([IO.Directory]::Exists($dir)) {
                                if ([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected linked fixture directory.' }
                                foreach ($file in [IO.Directory]::EnumerateFiles($dir)) {
                                    Invoke-IsolatedTestCleanup $cleanupFailures "Remove brokered document file $file" { [IO.File]::Delete($file) }
                                }
                                [IO.Directory]::Delete($dir)
                            }
                        }
                    }
                }
            }
            if ($Argument -eq '--documents' -and $folder) {
                foreach ($name in @('leaf-link.txt', 'leaf-renamed.txt')) {
                    Invoke-IsolatedTestCleanup $cleanupFailures "Remove document target link $name" {
                        [IO.File]::Delete((Join-Path $folder.FullName $name))
                    }
                }
            }
            if ($Argument -eq '--documents') {
                # A failed case-sensitive parent test may leave its junction at the old parent name.
                # Never remove a normal source directory or recurse through the junction target.
                Invoke-IsolatedTestCleanup $cleanupFailures 'Find moved document parent junction' {
                    $caseAlias = [IO.Path]::GetFullPath((Join-Path $Session.RunRoot 'document-parent-case\parent'))
                    $ownedRoot = [IO.Path]::GetFullPath($Session.RunRoot).TrimEnd('\') + '\'
                    if (!$caseAlias.StartsWith($ownedRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Document junction cleanup escaped its owned run root.' }
                    try {
                        if (([IO.File]::GetAttributes($caseAlias) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                            $documentAliases.Add($caseAlias)
                        }
                    }
                    catch [IO.FileNotFoundException] { }
                    catch [IO.DirectoryNotFoundException] { }
                }
            }
            foreach ($aliasPath in $documentAliases) {
                Invoke-IsolatedTestCleanup $cleanupFailures "Remove document test junction $aliasPath" {
                    try { [IO.Directory]::Delete($aliasPath) }
                    catch [IO.DirectoryNotFoundException] { }
                }
            }
        }
    }
    if ($primaryFailure) {
        foreach ($evidenceFailure in $evidenceFailures) {
            Write-Warning "Could not preserve all evidence for the failed test phase: $evidenceFailure"
        }
        foreach ($cleanupFailure in $cleanupFailures) {
            Write-Warning "Could not clean up all document test fixtures: $cleanupFailure"
        }
        throw $primaryFailure
    }
    if ($evidenceFailures.Count -or $cleanupFailures.Count) {
        $allFailures = [Collections.Generic.List[string]]::new()
        foreach ($evidenceFailure in $evidenceFailures) { $allFailures.Add("Could not preserve all evidence for the test phase: $evidenceFailure") }
        foreach ($cleanupFailure in $cleanupFailures) { $allFailures.Add("Could not clean up all document test fixtures: $cleanupFailure") }
        throw ($allFailures -join "`n")
    }
    Write-Output $phaseResult
    Write-Output $phaseSummary
}

function Wait-LeaseMarker([hashtable] $Session, [string] $State, [string] $Name, [DateTime] $Deadline) {
    $marker = Join-Path $State $Name
    while (!(Test-Path -LiteralPath ('FileSystem::' + $marker))) {
        $failure = Join-Path $State 'result.txt'
        if ($Name -cne 'result.txt' -and (Test-Path -LiteralPath ('FileSystem::' + $failure))) { throw (Get-Content -LiteralPath ('FileSystem::' + $failure) -Raw) }
        foreach ($identity in $Session.Processes) {
            if (!(Get-IsolatedTestProcess $identity)) {
                # Only the final result may accompany process exit. Readiness
                # markers still require the participant to remain alive.
                if ($Name -ceq 'result.txt' -and (Test-Path -LiteralPath ('FileSystem::' + $marker))) { return }
                throw "Lease process $($identity.Id) exited before $Name."
            }
        }
        if ([DateTime]::UtcNow -ge $Deadline) { throw "Lease test timed out awaiting $Name; data: $State" }
        Start-Sleep -Milliseconds 100
    }
}

function Invoke-LeaseProbe([hashtable] $Session, [int] $TimeoutSeconds = 60) {
    $scope = [Guid]::NewGuid().ToString('N')
    $state = Join-Path $Session.RunRoot "LeaseTests\$scope"
    $junction = $null
    $primaryFailure = $null
    $leaseResult = $null
    $cleanupErrors = [Collections.Generic.List[string]]::new()
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    try {
        $holder = Start-IsolatedTestProcess $Session "--lease-holder=$scope" -ExpectedTermination
        Wait-LeaseMarker $Session $state 'holder-ready' $deadline
        if ([uint](Get-Content -LiteralPath ('FileSystem::' + (Join-Path $state 'holder-ready')) -Raw) -ne $holder.Id) {
            throw 'The lease marker does not belong to the exact activated holder.'
        }
        $aliasPath = Join-Path $state 'alias'
        $junction = New-Item -ItemType Junction -Path ('FileSystem::' + $aliasPath) -Target (Join-Path $state 'documents') -ErrorAction Stop
        $probe = Start-IsolatedTestProcess $Session "--lease-probe=$scope"
        if ($probe.Id -eq $holder.Id) { throw 'Lease activation did not create two separate processes.' }
        @($holder, $probe) | ForEach-Object {
            @{ Id = $_.Id; Path = $_.Path; StartTicks = $_.StartTicks; Verified = $_.Verified; ExpectedTermination = $_.ExpectedTermination }
        } | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $Session.Root 'lease-processes.json')) -Encoding utf8
        Wait-LeaseMarker $Session $state 'terminate-holder' $deadline
        Stop-IsolatedTestProcess $Session $holder
        Wait-LeaseMarker $Session $state 'result.txt' $deadline
        $process = $probe.Process
        if ($process -and !$process.WaitForExit(10000)) { throw 'The successful lease probe did not exit cleanly.' }
        Assert-IsolatedTestExit $probe
        Close-IsolatedTestProcess $Session $probe
        $result = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $state 'result.txt')) -Raw
        Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $state 'result.txt')) -Destination ('FileSystem::' + (Join-Path $Session.Root 'lease-results.txt'))
        if (!$result.StartsWith('PASS:', [StringComparison]::Ordinal) -or $result.Contains('FAIL:')) { throw 'Packaged multi-process lease test failed.' }
        Assert-IsolatedTestRunOwnership $Session
        $leaseResult = $result
    }
    catch { $primaryFailure = $_ }
    finally {
        if ($junction) {
            try { [IO.Directory]::Delete($junction.FullName) }
            catch { $cleanupErrors.Add("Could not remove the test junction: $_") }
        }
        if (Test-Path -LiteralPath ('FileSystem::' + $state)) {
            try {
                $evidence = Join-Path $Session.Root 'lease-protocol'
                New-Item -ItemType Directory -Path ('FileSystem::' + $evidence) -Force | Out-Null
                Get-ChildItem -Force -LiteralPath ('FileSystem::' + $state) -File | Copy-Item -Destination ('FileSystem::' + $evidence)
            }
            catch { $cleanupErrors.Add("Could not preserve lease protocol evidence: $_") }
        }
    }
    if ($primaryFailure) {
        foreach ($cleanupError in $cleanupErrors) { Write-Warning $cleanupError }
        throw $primaryFailure
    }
    if ($cleanupErrors.Count) { throw ($cleanupErrors -join "`n") }
    Write-Output $leaseResult
}

function Assert-IsolatedTestManifest {
    param([xml] $Manifest, [string] $Platform, [ValidateSet('App', 'Lifecycle')] [string] $IntegrationHost)
    $foundation = 'http://schemas.microsoft.com/appx/manifest/foundation/windows10'
    $uap = 'http://schemas.microsoft.com/appx/manifest/uap/windows10'
    $app = @($Manifest.Package.Applications.Application)
    $identity = $Manifest.Package.Identity
    $failure = 'Only the integration test identity, executable, entry point and exact private activation contracts may be registered.'
    if ($Manifest.DocumentElement.NamespaceURI -cne $foundation -or $identity.NamespaceURI -cne $foundation -or
        $identity.Name -cne 'Notepads.Editor.Tests' -or $identity.ProcessorArchitecture -ine $Platform -or
        $identity.Publisher -cne 'CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804' -or
        $app.Count -ne 1 -or $app[0].NamespaceURI -cne $foundation -or $app[0].Id -cne 'App' -or
        $app[0].Executable -cne 'NotepadsIntegrationTests.exe' -or $app[0].EntryPoint -cne 'Notepads.App') { throw $failure }

    # Only these exact private contracts are permitted. Public associations,
    # extra entry points/attributes and duplicate contracts remain rejected.
    $container = @($app[0].SelectNodes("*[local-name()='Extensions']"))
    if ($container.Count -ne 1 -or $container[0].NamespaceURI -cne $foundation -or
        $container[0].Attributes.Count -ne 0) { throw $failure }
    $extensions = @($container[0].ChildNodes)
    if ($extensions.Count -ne 1 -and !($IntegrationHost -ceq 'Lifecycle' -and $extensions.Count -eq 2)) { throw $failure }
    $protocol = $extensions[0]
    if ($protocol.LocalName -cne 'Extension' -or $protocol.NamespaceURI -cne $uap -or
        $protocol.Attributes.Count -ne 1 -or $protocol.GetAttribute('Category') -cne 'windows.protocol' -or
        $protocol.ChildNodes.Count -ne 1) { throw $failure }
    $protocolName = $protocol.ChildNodes[0]
    if ($protocolName.LocalName -cne 'Protocol' -or $protocolName.NamespaceURI -cne $uap -or
        $protocolName.Attributes.Count -ne 1 -or $protocolName.GetAttribute('Name') -cne 'notepads-integration-tests' -or
        $protocolName.ChildNodes.Count -ne 0) { throw $failure }
    if ($extensions.Count -eq 1) { return }

    $file = $extensions[1]
    if ($file.LocalName -cne 'Extension' -or $file.NamespaceURI -cne $uap -or
        $file.Attributes.Count -ne 1 -or $file.GetAttribute('Category') -cne 'windows.fileTypeAssociation' -or
        $file.ChildNodes.Count -ne 1) { throw $failure }
    $association = $file.ChildNodes[0]
    if ($association.LocalName -cne 'FileTypeAssociation' -or $association.NamespaceURI -cne $uap -or
        $association.Attributes.Count -ne 1 -or $association.GetAttribute('Name') -cne 'notepads-integration-fixture' -or
        $association.ChildNodes.Count -ne 1) { throw $failure }
    $types = $association.ChildNodes[0]
    if ($types.LocalName -cne 'SupportedFileTypes' -or $types.NamespaceURI -cne $uap -or
        $types.Attributes.Count -ne 0 -or $types.ChildNodes.Count -ne 1) { throw $failure }
    $type = $types.ChildNodes[0]
    if ($type.LocalName -cne 'FileType' -or $type.NamespaceURI -cne $uap -or $type.Attributes.Count -ne 0 -or
        $type.ChildNodes.Count -ne 1 -or $type.ChildNodes[0].NodeType -ne [Xml.XmlNodeType]::Text -or
        $type.InnerText -cne '.npdtest') { throw $failure }
}

function Initialize-IsolatedTestManifest {
    param([xml] $Manifest, [string] $Platform, [ValidateSet('App', 'Lifecycle')] [string] $IntegrationHost)
    Assert-IsolatedTestManifest $Manifest $Platform $IntegrationHost
    if ($IntegrationHost -ceq 'Lifecycle' -and $Manifest.Package.Applications.Application.Extensions.ChildNodes.Count -eq 1) {
        # Augment the owned copy only, after validating its original contracts.
        # SourceLayout round trips may already contain this exact private pair.
        $uap = 'http://schemas.microsoft.com/appx/manifest/uap/windows10'
        $extension = $Manifest.CreateElement('uap', 'Extension', $uap)
        $extension.SetAttribute('Category', 'windows.fileTypeAssociation')
        $association = $Manifest.CreateElement('uap', 'FileTypeAssociation', $uap)
        $association.SetAttribute('Name', 'notepads-integration-fixture')
        $types = $Manifest.CreateElement('uap', 'SupportedFileTypes', $uap)
        $type = $Manifest.CreateElement('uap', 'FileType', $uap)
        $type.InnerText = '.npdtest'
        $null = $types.AppendChild($type)
        $null = $association.AppendChild($types)
        $null = $extension.AppendChild($association)
        $null = $Manifest.Package.Applications.Application.Extensions.AppendChild($extension)
        Assert-IsolatedTestManifest $Manifest $Platform $IntegrationHost
    }
}

function Start-IsolatedTestPackage {
    param(
        [ValidateSet('x86', 'x64', 'ARM64')] [string] $Platform = 'ARM64',
        [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
        [ValidateSet('App', 'Lifecycle')] [string] $IntegrationHost = 'App',
        [string] $SourceLayout = '', [string] $ExpectedRegistration = ''
    )
    # Resolve user path syntax before any registration or output mutation.
    if ($SourceLayout) {
        $SourceLayout = Resolve-FileSystemDirectoryPath $SourceLayout 'SourceLayout requires a filesystem directory.'
    }
    if ($ExpectedRegistration) {
        $ExpectedRegistration = Resolve-FileSystemLeafPath $ExpectedRegistration 'ExpectedRegistration requires a filesystem file.'
    }
    # Session paths remain native for .NET and activation. Filesystem cmdlets
    # are physically qualified; Appx receives qualified literal paths.
    $repo = Split-Path $PSScriptRoot -Parent
    $runId = [Guid]::NewGuid().ToString('N')
    $root = [IO.Path]::GetFullPath((Join-Path $repo "artifacts\isolated-uwp\$runId"))
    $layout = Join-Path $root 'layout'
    $family = 'Notepads.Editor.Tests_echhpq9pdbte8'
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $mutex = [Threading.Mutex]::new($false, "Global\Notepads.IntegrationTests.$sid")
    $acquired = $false
    try { $acquired = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $acquired = $true }
    if (!$acquired) { $mutex.Dispose(); throw 'Another integration run owns the test registration or desktop. Nothing was changed.' }
    $session = @{
        RunId = $runId; Root = $root; Layout = $layout; Mutex = $mutex; MutexHeld = $true
        Processes = [Collections.Generic.List[object]]::new(); PendingActivation = $null; Phase = 0
        # Case-sensitive directories can retain distinct entries whose names only differ by case.
        Before = [Collections.Hashtable]::new([StringComparer]::Ordinal); PriorDirectories = @()
        Prior = $null; Package = $null; RegisteredOwned = $false; UnregisteredPrior = $false
        RunRoot = $null; Executable = $null; CleanupStarted = $false; Completed = $false
    }
    try {
        if (Get-Process -Name NotepadsEditorTests, NotepadsWorkspaceTests, NotepadsIntegrationTests -ErrorAction SilentlyContinue) {
            throw 'A test process is already running. Its registration and process were left untouched.'
        }
        $prior = Get-AppxPackage -Name Notepads.Editor.Tests
        $session.Prior = $prior
        if ($prior -and (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $prior.InstallLocation 'PendingTestActivation.txt')))) {
            throw "An unfinished activation owns the existing test registration: $($prior.InstallLocation). Nothing was replaced."
        }
        if ($prior -and (!$prior.IsDevelopmentMode -or $prior.PackageFamilyName -ne $family -or
            !(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $prior.InstallLocation 'AppxManifest.xml'))))) {
            throw 'The existing test package is not a restorable loose registration.'
        }
        if ($ExpectedRegistration) {
            $expected = Get-Content -LiteralPath ('FileSystem::' + $ExpectedRegistration) -Raw | ConvertFrom-Json
            if (!$prior -or $prior.PackageFullName -ne $expected.PackageFullName -or $prior.InstallLocation -ne $expected.InstallLocation) {
                throw 'The exact expected test registration is not present. Nothing was changed.'
            }
        }
        New-Item -ItemType Directory -Path ('FileSystem::' + $layout) -Force | Out-Null
        $localState = Join-Path $env:LOCALAPPDATA "Packages\$family\LocalState"
        # Data can survive Remove-AppxPackage -PreserveApplicationData even when
        # Get-AppxPackage returns nothing. Snapshot it in either state.
        if (Test-Path -LiteralPath ('FileSystem::' + $localState)) {
            $session.PriorDirectories = @($localState) + @(Get-ChildItem -LiteralPath ('FileSystem::' + $localState) -Directory -Recurse -Force | ForEach-Object FullName)
            foreach ($file in Get-ChildItem -LiteralPath ('FileSystem::' + $localState) -File -Recurse -Force) {
                $session.Before[$file.FullName] = (Get-FileHash -LiteralPath ('FileSystem::' + $file.FullName) -Algorithm SHA256).Hash
            }
        }
        $session.Before | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'prior-data-hashes.json')) -Encoding utf8
        if ($prior) {
            $prior | Select-Object Name, PackageFullName, PackageFamilyName, InstallLocation, Architecture, IsDevelopmentMode |
                ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'prior-registration.json')) -Encoding utf8
        }
        if ($SourceLayout) {
            Get-ChildItem -LiteralPath ('FileSystem::' + $SourceLayout) -Force | Copy-Item -Destination ('FileSystem::' + $layout) -Recurse -Force
        }
        else {
            $runtime = 'win-' + $Platform.ToLowerInvariant()
            $recipePath = Join-Path $repo "tests\IntegrationTests\bin\$IntegrationHost\$Platform\$Configuration\net10.0-windows10.0.26100.0\$runtime\IntegrationTests.build.appxrecipe"
            if (!(Test-Path -LiteralPath ('FileSystem::' + $recipePath))) { throw "Build the $IntegrationHost integration profile first: $recipePath" }
            [xml] $recipe = Get-Content -LiteralPath ('FileSystem::' + $recipePath)
            foreach ($group in $recipe.Project.ItemGroup) {
                foreach ($file in $group.ChildNodes) {
                    if (!$file.PackagePath -or !$file.Include) { continue }
                    $target = [IO.Path]::GetFullPath((Join-Path $layout $file.PackagePath))
                    if (!$target.StartsWith($layout + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Recipe entry escapes the owned layout.' }
                    New-Item -ItemType Directory -Path ('FileSystem::' + (Split-Path $target)) -Force | Out-Null
                    Copy-Item -LiteralPath ('FileSystem::' + ([Uri]::UnescapeDataString($file.Include))) -Destination ('FileSystem::' + $target)
                }
            }
        }
        $manifestPath = Join-Path $layout 'AppxManifest.xml'
        $marker = Join-Path $layout 'TestIsolation.txt'
        if (!(Test-Path -LiteralPath ('FileSystem::' + $marker)) -or (Get-Content -LiteralPath ('FileSystem::' + $marker) -First 1) -ne 'Notepads.TestStorage/1') {
            throw 'The package lacks the isolated-storage contract.'
        }
        [xml] $manifest = Get-Content -LiteralPath ('FileSystem::' + $manifestPath)
        Initialize-IsolatedTestManifest $manifest $Platform $IntegrationHost
        if ($IntegrationHost -ceq 'Lifecycle') { $manifest.Save($manifestPath) }
        $session.Executable = Join-Path $layout 'NotepadsIntegrationTests.exe'
        if (!(Test-Path -LiteralPath ('FileSystem::' + $session.Executable) -PathType Leaf)) { throw 'The isolated executable is missing.' }
        if (!('PreservingUwpTestLauncher' -as [type])) {
            Add-Type @'
using System;
using System.Runtime.InteropServices;
[ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPreservingTestActivationManager {
    [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId, [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint processId);
    [PreserveSig] int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appId, IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string verb, out uint processId);
    [PreserveSig] int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string appId, IntPtr items, out uint processId);
}
public static class PreservingUwpTestLauncher {
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IntPtr item);
    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHCreateShellItemArrayFromShellItem(IntPtr item, ref Guid iid, out IntPtr array);
    public static System.Threading.Tasks.Task<uint> LaunchProtocolAsync(string appId, string uri) => System.Threading.Tasks.Task.Run(() => {
        var manager = (IPreservingTestActivationManager)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("45ba127d-10a8-46ea-8ab7-56ea9078943c")));
        IntPtr item = IntPtr.Zero, array = IntPtr.Zero;
        try {
            var itemId = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
            var arrayId = new Guid("B63EA76D-1F85-456F-A19C-48159EFA858B");
            SHCreateItemFromParsingName(uri, IntPtr.Zero, ref itemId, out item);
            SHCreateShellItemArrayFromShellItem(item, ref arrayId, out array);
            uint processId;
            Marshal.ThrowExceptionForHR(manager.ActivateForProtocol(appId, array, out processId));
            return processId;
        } finally {
            if (array != IntPtr.Zero) Marshal.Release(array);
            if (item != IntPtr.Zero) Marshal.Release(item);
            Marshal.ReleaseComObject(manager);
        }
    });
    public static System.Threading.Tasks.Task<uint> LaunchAsync(string appId, string arguments, uint options) =>
        System.Threading.Tasks.Task.Run(() => Launch(appId, arguments, options));
    public static uint Launch(string appId, string arguments, uint options = 0) {
        var manager = (IPreservingTestActivationManager)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("45ba127d-10a8-46ea-8ab7-56ea9078943c")));
        try {
            uint processId;
            Marshal.ThrowExceptionForHR(manager.ActivateApplication(appId, arguments, options, out processId));
            return processId;
        } finally { Marshal.ReleaseComObject(manager); }
    }
}
'@
        }
        $current = Get-AppxPackage -Name Notepads.Editor.Tests
        if (($prior -and (!$current -or $current.PackageFullName -ne $prior.PackageFullName -or $current.InstallLocation -ne $prior.InstallLocation)) -or
            (!$prior -and $current)) { throw 'Test registration changed while staging. Nothing was unregistered.' }
        if (Get-Process -Name NotepadsEditorTests, NotepadsWorkspaceTests, NotepadsIntegrationTests -ErrorAction SilentlyContinue) {
            throw 'A test process started while staging; it was left untouched.'
        }
        if ($prior) {
            Remove-AppxPackage -Package $prior.PackageFullName -PreserveApplicationData
            $session.UnregisteredPrior = $true
        }
        Add-AppxPackage -Register (ConvertTo-FileSystemAppxPath $manifestPath)
        $session.Package = Get-AppxPackage -Name Notepads.Editor.Tests
        if (!$session.Package -or [IO.Path]::GetFullPath($session.Package.InstallLocation) -ne $layout -or $session.Package.PackageFamilyName -ne $family) {
            throw 'Registration does not match the owned layout and expected package family.'
        }
        $session.RegisteredOwned = $true
        $session.RunRoot = [IO.Path]::GetFullPath((Join-Path $localState "WorkspaceTests\$runId"))
        New-Item -ItemType Directory -Path ('FileSystem::' + $session.RunRoot) -Force | Out-Null
        [IO.File]::WriteAllText((Join-Path $session.RunRoot 'runner-sentinel.txt'), $runId)
        Assert-IsolatedTestRunOwnership $session
        return $session
    }
    catch {
        $failure = $_
        try { Complete-IsolatedTestPackage $session -SkipHostCleanup }
        catch { Write-Warning "Additional isolated package startup cleanup failure: $_" }
        throw $failure
    }
}

function Complete-IsolatedTestPackage {
    param([hashtable] $Session, [switch] $SkipHostCleanup)
    if (!$Session -or $Session.Completed) { return }
    $errors = [Collections.Generic.List[string]]::new()
    try {
        if ($Session.PendingActivation) {
            if ($Session.PendingActivation.QueueFailed -and (!$Session.PendingActivation.Task -or ($Session.PendingActivation.Indirect -and !$Session.PendingActivation.Task.IsCompleted))) {
                try { Complete-IsolatedTestActivation $Session }
                catch { $errors.Add($_.ToString()) }
            }
            elseif ($Session.PendingActivation.Indirect) {
                # Its in-package broker/receipt handshake belongs to the lifecycle
                # runner. The direct activation waiter cannot complete its TCS.
                $errors.Add('The indirect move activation remains unresolved; its isolated registration stays fenced.')
            }
            else {
                try { $null = Wait-IsolatedTestActivation $Session }
                catch { $errors.Add($_.ToString()) }
            }
        }
        foreach ($identity in $Session.Processes.ToArray()) {
            try {
                if ((Get-IsolatedTestProcess $identity) -and !$identity.ExpectedTermination) {
                    $errors.Add('An ordinary owned process required forced termination during cleanup.')
                }
                Stop-IsolatedTestProcess $Session $identity -CleanupAfterFailure
            }
            catch { $errors.Add($_.ToString()) }
        }
        if ($Session.Processes.Count -eq 0 -and !$Session.PendingActivation -and $Session.RegisteredOwned -and !$SkipHostCleanup) {
            try {
                $Session.CleanupStarted = $true
                Invoke-IsolatedTestPhase $Session '--test-cleanup' -TimeoutSeconds 60
                $beforePath = Join-Path $Session.RunRoot 'grants-before.json'
                $afterPath = Join-Path $Session.RunRoot 'grants-after.json'
                if (!(Test-Path -LiteralPath ('FileSystem::' + $beforePath)) -or !(Test-Path -LiteralPath ('FileSystem::' + $afterPath))) { throw 'Missing file-grant preservation reports.' }
                $beforeMap = Get-Content -LiteralPath ('FileSystem::' + $beforePath) -Raw | ConvertFrom-Json
                $afterMap = Get-Content -LiteralPath ('FileSystem::' + $afterPath) -Raw | ConvertFrom-Json
                $beforeEntries = @($beforeMap.PSObject.Properties | Sort-Object Name | ForEach-Object { @($_.Name, $_.Value) | ConvertTo-Json -Compress })
                $afterEntries = @($afterMap.PSObject.Properties | Sort-Object Name | ForEach-Object { @($_.Name, $_.Value) | ConvertTo-Json -Compress })
                if (($beforeEntries -join "`n") -cne ($afterEntries -join "`n")) { throw 'Pre-existing file-grant token/metadata map was not restored.' }
            }
            catch { $errors.Add($_.ToString()) }
        }
        foreach ($identity in $Session.Processes.ToArray()) {
            try { Stop-IsolatedTestProcess $Session $identity -CleanupAfterFailure }
            catch { $errors.Add($_.ToString()) }
        }
        if ($Session.PendingActivation) {
            $errors.Add("An unfinished activation remains. The isolated registration was retained at $($Session.Layout); its pending marker blocks later runs.")
        }
        elseif ($Session.Processes.Count -eq 0) {
            try {
                $current = Get-AppxPackage -Name Notepads.Editor.Tests
                if ($current -and [IO.Path]::GetFullPath($current.InstallLocation) -eq $Session.Layout) {
                    Remove-AppxPackage -Package $current.PackageFullName -PreserveApplicationData
                }
                elseif ($Session.RegisteredOwned -and $current) { throw 'An unexpected registration appeared; it was left untouched.' }
                if ($Session.UnregisteredPrior) {
                    if (Get-AppxPackage -Name Notepads.Editor.Tests) { throw 'Cannot restore the prior registration over an unexpected package.' }
                    Add-AppxPackage -Register (ConvertTo-FileSystemAppxPath ([IO.Path]::Combine($Session.Prior.InstallLocation, 'AppxManifest.xml')))
                    $restored = Get-AppxPackage -Name Notepads.Editor.Tests
                    if (!$restored -or $restored.PackageFullName -ne $Session.Prior.PackageFullName -or
                        $restored.InstallLocation -ne $Session.Prior.InstallLocation -or $restored.Architecture -ne $Session.Prior.Architecture) {
                        throw 'The exact prior test registration was not restored.'
                    }
                }
                elseif ($Session.RegisteredOwned -and !$Session.Prior -and (Get-AppxPackage -Name Notepads.Editor.Tests)) {
                    throw 'The original absence of a test registration was not restored.'
                }
                Assert-IsolatedTestPreservation $Session
                if ($Session.RunRoot -and (Get-Content -LiteralPath ('FileSystem::' + (Join-Path $Session.RunRoot 'runner-sentinel.txt')) -Raw) -ne $Session.RunId) {
                    throw 'The owned sentinel did not survive registration restoration.'
                }
            }
            catch { $errors.Add($_.ToString()) }
        }
        else { $errors.Add('An unverified process remains. Registration was left untouched rather than terminating an unowned process.') }
        if (Test-Path -LiteralPath ('FileSystem::' + $Session.Root)) {
            try {
                @{ Run = $Session.RunId; Data = $Session.RunRoot; PriorFileCount = $Session.Before.Count;
                   GrantCheck = 'token-and-metadata-only'; Status = $(if ($errors.Count) { 'failed' } else { 'passed' }); Errors = @($errors) } |
                    ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $Session.Root 'preservation.json')) -Encoding utf8
            }
            catch { $errors.Add("Writing preservation.json failed: $_") }
        }
    }
    finally {
        $Session.Completed = $true
        foreach ($identity in $Session.Processes) {
            if ($identity.Process) {
                try { $identity.Process.Dispose() }
                catch { $errors.Add("Disposing retained process handle failed: $_") }
                $identity.Process = $null
            }
        }
        if ($Session.MutexHeld) {
            try { $Session.Mutex.ReleaseMutex() }
            catch { $errors.Add("Releasing isolated test mutex failed: $_") }
            $Session.MutexHeld = $false
        }
        if ($Session.Mutex) {
            try { $Session.Mutex.Dispose() }
            catch { $errors.Add("Disposing isolated test mutex failed: $_") }
        }
    }
    Write-Output "Isolated evidence: $($Session.Root); data: $($Session.RunRoot)"
    if ($errors.Count) { throw ($errors -join "`n") }
}
