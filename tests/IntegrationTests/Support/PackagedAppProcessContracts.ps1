# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Private console children and inert race fixtures exercise the same retained
# handles and exit validation as the installed-app tests. No app/UI is launched.
param([Parameter(Mandatory)][string] $EvidenceRoot)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $repo 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
$EvidenceRoot = Resolve-OrdinaryFileSystemPath $EvidenceRoot
. (Join-Path $repo 'scripts/PackagedAppProcess.ps1')
Add-Type -LiteralPath ('FileSystem::' + (Join-Path $repo 'scripts/IsolatedTestProcess.cs'))
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $EvidenceRoot) -Force
$checks = [Collections.Generic.List[string]]::new()

function Verify-Exit([string] $Name, $Process, [string] $ExpectedError, [bool] $Requested, [bool] $Closed = $false) {
    $path = Join-Path $EvidenceRoot "$Name.jsonl"
    $completed = [Collections.Generic.HashSet[object]]::new()
    $closeRequested = [Collections.Generic.HashSet[object]]::new()
    if ($Closed) { $null = $closeRequested.Add($Process) }
    $failure = $null
    try { Stop-PackagedAppProcesses @($Process) $completed $path $Name $closeRequested }
    catch { $failure = $_ }
    if (($ExpectedError -and (!$failure -or $failure.ToString() -notlike $ExpectedError)) -or
        (!$ExpectedError -and $failure)) { throw "Incorrect exit outcome for ${Name}: $failure" }
    $records = @(Get-Content -LiteralPath ('FileSystem::' + $path) | ConvertFrom-Json)
    $status = if ($ExpectedError) { 'FAIL' } else { 'PASS' }
    if ($records.Count -ne 1 -or $records[0].Status -ne $status -or
        $records[0].TerminationRequested -ne $Requested -or $records[0].CloseRequested -ne $Closed -or
        $records[0].ProcessId -ne $Process.Id -or
        $completed.Contains($Process) -ne (!$ExpectedError)) { throw "Incorrect exit evidence for $Name." }
    if ($ExpectedError -notlike '*did not terminate*' -and $records[0].ExitCode -ne $Process.ExitCode) {
        throw "Exit evidence omitted or changed the actual code for $Name."
    }
    if (!$ExpectedError) {
        # Later closes still enumerate retained handles from earlier launches.
        Stop-PackagedAppProcesses @($Process) $completed $path 'repeated close'
        if (@(Get-Content -LiteralPath ('FileSystem::' + $path)).Count -ne 1) { throw 'An already validated exit was processed twice.' }
    }
    $checks.Add($Name)
}

foreach ($case in @(
    @{ Name = 'normal-exit'; Code = 0; Error = ''; Terminate = $false },
    @{ Name = 'native-crash'; Code = -1073741819; Error = '*0xC0000005*'; Terminate = $false },
    @{ Name = 'application-failure'; Code = 7; Error = '*0x00000007*'; Terminate = $false },
    @{ Name = 'unrequested-uwp-exit'; Code = 1; Error = '*0x00000001*'; Terminate = $false },
    @{ Name = 'requested-uwp-close'; Code = 1; Error = ''; Terminate = $false; Closed = $true },
    @{ Name = 'crash-after-close-request'; Code = -1073741819; Error = '*0xC0000005*'; Terminate = $false; Closed = $true },
    @{ Name = 'unrequested-minus-one'; Code = -1; Error = '*0xFFFFFFFF*'; Terminate = $false },
    @{ Name = 'intentional-termination'; Code = 0; Error = ''; Terminate = $true }
)) {
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    foreach ($argument in @('-NoProfile', '-NonInteractive', '-Command',
        "[Console]::ReadLine() | Out-Null; [Environment]::Exit($($case.Code))")) { $start.ArgumentList.Add($argument) }
    $child = [Diagnostics.Process]::Start($start)
    $retained = $null
    try {
        $retained = [IsolatedTestProcess]::new($child.Id)
        if (!$case.Terminate) {
            $child.StandardInput.WriteLine('exit')
            $child.StandardInput.Flush()
            if (!$retained.WaitForExit(10000)) { throw 'Private exit fixture timed out.' }
        }
        Verify-Exit $case.Name $retained $case.Error $case.Terminate ([bool]$case.Closed)
    }
    finally {
        if (!$child.HasExited) { $child.Kill(); $child.WaitForExit() }
        if ($retained) { $retained.Dispose() }
        $child.Dispose()
    }
}

foreach ($case in @(
    @{ Name = 'crash-during-termination'; Code = -1073741819; Exits = $true; Error = '*0xC0000005*' },
    @{ Name = 'normal-exit-during-termination'; Code = 0; Exits = $true; Error = '' },
    @{ Name = 'denied-during-close'; Code = 1; Exits = $true; Closed = $true; Win32 = 5; Error = '' },
    @{ Name = 'denied-during-crash'; Code = -1073741819; Exits = $true; Closed = $true; Win32 = 5; Error = '*0xC0000005*' },
    @{ Name = 'denied-minus-one'; Code = -1; Exits = $true; Closed = $true; Win32 = 5; Error = '*0xFFFFFFFF*' },
    @{ Name = 'denied-still-live'; Code = $null; Exits = $false; Closed = $true; Win32 = 5; Error = '*fixture error 5*' },
    @{ Name = 'denied-without-close'; Code = $null; Exits = $true; Win32 = 5; Error = '*fixture error 5*' },
    @{ Name = 'other-error-during-close'; Code = $null; Exits = $true; Closed = $true; Win32 = 6; Error = '*fixture error 6*' },
    @{ Name = 'termination-timeout'; Code = 259; Exits = $false; Error = '*did not terminate*' }
)) {
    # Simulate teardown racing termination, including a handle that signals only during the wait.
    $fixture = [pscustomobject]@{
        Id = 123; Path = 'inert-race-fixture'; StartTime = [DateTime]::UtcNow
        HasExited = $false; ExitCode = $case.Code; Exits = $case.Exits; Win32 = $case.Win32
    }
    $fixture | Add-Member -MemberType ScriptMethod -Name Kill -Value {
        if ($this.Win32) { throw [ComponentModel.Win32Exception]::new($this.Win32, "fixture error $($this.Win32)") }
        $this.HasExited = $this.Exits
    }
    $fixture | Add-Member -MemberType ScriptMethod -Name WaitForExit -Value {
        param($milliseconds)
        if ($milliseconds -gt 0) { $this.HasExited = $this.Exits }
        return $this.HasExited
    }
    Verify-Exit $case.Name $fixture $case.Error $true ([bool]$case.Closed)
}

$checks | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'checks.json'))
Write-Output "PASS: packaged process exit contracts ($($checks.Count) checks)."
