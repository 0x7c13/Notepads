# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Call only with retained, identity-verified IsolatedTestProcess handles. A PID
# alone cannot identify a process after exit/reuse. Completed holds handle objects.
function Stop-PackagedAppProcesses {
    param([object[]] $Processes, [Collections.Generic.HashSet[object]] $Completed,
        [string] $EvidencePath, [string] $Reason,
        [Collections.Generic.HashSet[object]] $CloseRequested)
    foreach ($process in $Processes) {
        if ($Completed.Contains($process)) { continue }
        $record = [ordered]@{
            ProcessId = $process.Id; Path = $process.Path; StartTime = $process.StartTime
            Reason = $Reason; CloseRequested = $null -ne $CloseRequested -and $CloseRequested.Contains($process)
            TerminationRequested = $false; ExitCode = $null
            ExitCodeHex = $null; Status = 'FAIL'; Error = $null
        }
        $primaryFailure = $null
        $evidenceError = $null
        try {
            $record.TerminationRequested = !$process.HasExited
            # IsolatedTestProcess.Kill uses TerminateProcess(handle, -1). Check
            # the final code even if the process exits between this check and Kill.
            $terminationDenied = $null
            if ($record.TerminationRequested) {
                try { $process.Kill() }
                catch {
                    # A normal window close can enter process teardown before the
                    # retained handle signals. Only accept a verified normal exit.
                    $cause = $_.Exception.GetBaseException()
                    if (!$record.CloseRequested -or $cause -isnot [ComponentModel.Win32Exception] -or
                        $cause.NativeErrorCode -ne 5) { throw }
                    $terminationDenied = $_
                }
            }
            if (!$process.WaitForExit(10000)) {
                if ($terminationDenied) { throw $terminationDenied }
                throw "Owned process $($process.Id) did not terminate."
            }
            $record.ExitCode = $process.ExitCode
            $record.ExitCodeHex = '0x{0:X8}' -f $record.ExitCode
            # UWP's window-close path can terminate with 1. Accept it only for a
            # live window to which this driver actually sent a close request.
            $normalClose = $record.CloseRequested -and $record.ExitCode -eq 1
            $forcedExit = $record.TerminationRequested -and !$terminationDenied -and $record.ExitCode -eq -1
            if ($record.ExitCode -ne 0 -and !$normalClose -and !$forcedExit) {
                throw "Owned process $($process.Id) exited unexpectedly with $($record.ExitCodeHex)."
            }
            $null = $Completed.Add($process)
            $record.Status = 'PASS'
        }
        catch {
            $primaryFailure = $_
            $record.Error = $primaryFailure.ToString()
        }
        finally {
            try { $record | ConvertTo-Json -Compress | Add-Content -LiteralPath ('FileSystem::' + $EvidencePath) }
            catch { $evidenceError = $_ }
        }
        if ($primaryFailure) {
            if ($evidenceError) { Write-Warning "Could not append packaged process exit evidence: $evidenceError" }
            throw $primaryFailure
        }
        if ($evidenceError) { throw $evidenceError }
    }
}
