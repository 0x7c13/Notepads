# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 7.4
# Exercises the real runner guards against private fixtures. No package is
# registered; only private headless child processes exercise exit-code handling.
param([string] $EvidenceRoot = '')
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $repo 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
if (!$EvidenceRoot) { $EvidenceRoot = 'FileSystem::' + (Join-Path $repo ('artifacts/runner-contracts/' + [Guid]::NewGuid().ToString('N'))) }
$EvidenceRoot = Resolve-OrdinaryFileSystemPath $EvidenceRoot
. (Join-Path $repo 'scripts/IsolatedTestPackage.ps1')
. (Join-Path $repo 'scripts/TestBuildIdentity.ps1')
$fixtureRoot = [IO.Path]::GetFullPath($EvidenceRoot)
New-Item -ItemType Directory -Path ('FileSystem::' + $fixtureRoot) -Force | Out-Null
$checks = [Collections.Generic.List[string]]::new()

# Standalone contract scripts own their native evidence roots. A fresh engine
# prevents caller-local provider drives/functions from changing their filesystem
# namespace; checked native exits preserve the existing failure contract.
function Invoke-RunnerFixture([string] $ScriptPath, [string] $Directory) {
    $engine = (Get-Process -Id $PID).Path
    $result = $null
    $receipt = [ordered]@{ Script = $ScriptPath; Evidence = $Directory; Status = 'RUNNING'; ExitCode = $null; Error = $null }
    try {
        $result = Invoke-DevNativeCapture $engine @('-NoProfile', '-ExecutionPolicy', 'Bypass',
            '-File', $ScriptPath, '-EvidenceRoot', $Directory) $repo
        $receipt.ExitCode = $result.ExitCode
        if ($result.Stdout) { Write-Output $result.Stdout.TrimEnd() }
        if ($result.ExitCode -ne 0) {
            throw "Contract script failed ($ScriptPath / exit=$($result.ExitCode)). STDERR: $($result.Stderr)"
        }
        $receipt.Status = 'PASS'
    }
    catch { $receipt.Status = 'FAIL'; $receipt.Error = $_.ToString(); throw }
    finally {
        [IO.File]::WriteAllText($Directory + '.stdout.txt', $(if ($result) { $result.Stdout } else { '' }))
        [IO.File]::WriteAllText($Directory + '.stderr.txt', $(if ($result) { $result.Stderr } else { '' }))
        [IO.File]::WriteAllText($Directory + '.result.json', ($receipt | ConvertTo-Json))
    }
}

function Expect-Rejection([string] $Name, [string] $Message, [scriptblock] $Action) {
    $failure = $null
    try { & $Action | Out-Null } catch { $failure = $_ }
    if (!$failure -or $failure.Exception.Message -notlike $Message) {
        throw "$Name did not fail with the expected guard ($Message): $failure"
    }
    $checks.Add($Name)
}

& {
    # Exercise the exact pre-registration XML guard without reading registration
    # or registering any extension. The product/source manifest stays unchanged.
    function New-PrivateContractManifest {
        [xml]$manifest = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'tests/IntegrationTests/Package.appxmanifest')) -Raw
        $manifest.Package.Identity.SetAttribute('ProcessorArchitecture', 'arm64')
        $manifest.Package.Applications.Application.SetAttribute('Executable', 'NotepadsIntegrationTests.exe')
        return ,$manifest
    }
    $sourceBefore = (Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $repo 'tests/IntegrationTests/Package.appxmanifest'))).Hash
    $appManifest = New-PrivateContractManifest
    $appBefore = $appManifest.OuterXml
    Initialize-IsolatedTestManifest $appManifest ARM64 App
    if ($appManifest.OuterXml -cne $appBefore -or $appManifest.Package.Applications.Application.Extensions.ChildNodes.Count -ne 1) {
        throw 'The App profile acquired or changed an activation contract.'
    }
    $checks.Add('App profile preserves the exact private protocol and acquires no file association')
    $lifecycleManifest = New-PrivateContractManifest
    Initialize-IsolatedTestManifest $lifecycleManifest ARM64 Lifecycle
    Assert-IsolatedTestManifest $lifecycleManifest ARM64 Lifecycle
    $extensions = $lifecycleManifest.Package.Applications.Application.Extensions
    if ($extensions.ChildNodes.Count -ne 2 -or
        $extensions.ChildNodes[1].FileTypeAssociation.SupportedFileTypes.FileType -cne '.npdtest') {
        throw 'Lifecycle did not acquire exactly its private file activation contract.'
    }
    $pairXml = $lifecycleManifest.OuterXml
    [xml]$roundTrip = $pairXml
    Initialize-IsolatedTestManifest $roundTrip ARM64 Lifecycle
    if ($roundTrip.OuterXml -cne $pairXml) { throw 'A Lifecycle SourceLayout round trip duplicated or changed its private contract.' }
    $null = $extensions.RemoveChild($extensions.ChildNodes[1])
    if ($lifecycleManifest.OuterXml -cne $appBefore -or
        (Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $repo 'tests/IntegrationTests/Package.appxmanifest'))).Hash -cne $sourceBefore) {
        throw 'Lifecycle augmentation changed content outside its owned private extension.'
    }
    $checks.Add('Lifecycle adds only the unique .npdtest contract; the exact private pair round-trips without changing source, identity or capabilities')
    Expect-Rejection 'App profile rejects the Lifecycle private file contract' '*exact private activation contracts*' {
        Initialize-IsolatedTestManifest $roundTrip ARM64 App
    }
    $mutations = @(
        @{ Name = 'public file type'; Change = { param($m) $m.Package.Applications.Application.Extensions.ChildNodes[1].FileTypeAssociation.SupportedFileTypes.FileType = '.txt' } },
        @{ Name = 'other private file type'; Change = { param($m) $m.Package.Applications.Application.Extensions.ChildNodes[1].FileTypeAssociation.SupportedFileTypes.FileType = '.other-npdtest' } },
        @{ Name = 'extra supported file type'; Change = { param($m) $types = $m.Package.Applications.Application.Extensions.ChildNodes[1].FileTypeAssociation.SupportedFileTypes; $null = $types.AppendChild($types.FirstChild.CloneNode($true)) } },
        @{ Name = 'duplicate file contract'; Change = { param($m) $e = $m.Package.Applications.Application.Extensions; $null = $e.AppendChild($e.ChildNodes[1].CloneNode($true)) } },
        @{ Name = 'duplicate protocol contract'; Change = { param($m) $e = $m.Package.Applications.Application.Extensions; $null = $e.AppendChild($e.ChildNodes[0].CloneNode($true)) } },
        @{ Name = 'arbitrary protocol'; Change = { param($m) $m.Package.Applications.Application.Extensions.ChildNodes[0].Protocol.SetAttribute('Name', 'notepads') } },
        @{ Name = 'extra extension attribute'; Change = { param($m) $m.Package.Applications.Application.Extensions.ChildNodes[1].SetAttribute('Executable', 'other.exe') } },
        @{ Name = 'extra association attribute'; Change = { param($m) $m.Package.Applications.Application.Extensions.ChildNodes[1].FileTypeAssociation.SetAttribute('EntryPoint', 'Other.App') } },
        @{ Name = 'extra supported-types attribute'; Change = { param($m) $m.Package.Applications.Application.Extensions.ChildNodes[1].FileTypeAssociation.SupportedFileTypes.SetAttribute('Unexpected', 'true') } },
        @{ Name = 'extra file-type attribute'; Change = { param($m) $m.Package.Applications.Application.Extensions.ChildNodes[1].FileTypeAssociation.SupportedFileTypes.FirstChild.SetAttribute('ContentType', 'text/plain') } },
        @{ Name = 'extra protocol attribute'; Change = { param($m) $m.Package.Applications.Application.Extensions.ChildNodes[0].Protocol.SetAttribute('ReturnResults', 'always') } },
        @{ Name = 'extra container attribute'; Change = { param($m) $m.Package.Applications.Application.Extensions.SetAttribute('Unexpected', 'true') } },
        @{ Name = 'wrong extension namespace'; Change = { param($m) $e = $m.Package.Applications.Application.Extensions; $wrong = $m.CreateElement('Extension', 'urn:unexpected'); $wrong.SetAttribute('Category', 'windows.fileTypeAssociation'); $null = $e.ReplaceChild($wrong, $e.ChildNodes[1]) } },
        @{ Name = 'wrong test identity'; Change = { param($m) $m.Package.Identity.SetAttribute('Name', 'Notepads') } },
        @{ Name = 'wrong test publisher'; Change = { param($m) $m.Package.Identity.SetAttribute('Publisher', 'CN=Other') } },
        @{ Name = 'wrong test architecture'; Change = { param($m) $m.Package.Identity.SetAttribute('ProcessorArchitecture', 'x64') } },
        @{ Name = 'wrong executable'; Change = { param($m) $m.Package.Applications.Application.SetAttribute('Executable', 'Notepads.exe') } },
        @{ Name = 'wrong entry point'; Change = { param($m) $m.Package.Applications.Application.SetAttribute('EntryPoint', 'Other.App') } }
    )
    foreach ($mutation in $mutations) {
        [xml]$invalid = $pairXml
        & $mutation.Change $invalid
        Expect-Rejection "Lifecycle rejects $($mutation.Name)" '*exact private activation contracts*' {
            Initialize-IsolatedTestManifest $invalid ARM64 Lifecycle
        }
    }
    [xml]$invalidOriginal = $appBefore
    $invalidOriginal.Package.Applications.Application.Extensions.FirstChild.Protocol.SetAttribute('Name', 'notepads')
    $invalidBefore = $invalidOriginal.OuterXml
    Expect-Rejection 'An invalid original protocol rejects before private file augmentation' '*exact private activation contracts*' {
        Initialize-IsolatedTestManifest $invalidOriginal ARM64 Lifecycle
    }
    if ($invalidOriginal.OuterXml -cne $invalidBefore) { throw 'A rejected original manifest was augmented.' }
}

& {
    # Execute actual file consumer expressions under bracketed paths. No App
    # registration, native editor, desktop input or user files are involved.
    $literalRoot = Join-Path $fixtureRoot 'files-[literal]'
    [void][IO.Directory]::CreateDirectory($literalRoot)
    function Get-LiteralConsumer([string]$Relative, [string]$Name, [string]$Leaf) {
        $errors = $null
        $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $Relative), [ref]$null, [ref]$errors)
        if ($errors.Count) { throw "Cannot parse owned file consumer: $Relative" }
        $commands = @($ast.FindAll({ param($node)
            $node -is [Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -eq $Name -and $node.Extent.Text.Contains($Leaf)
        }, $true))
        if ($commands.Count -ne 1) { throw "Expected one actual file consumer: $Relative $Name $Leaf" }
        return $commands[0].Extent.Text
    }
    $import = Get-LiteralConsumer 'scripts/Test-Localization.ps1' 'Import-PowerShellDataFile' 'Localization.SharedValues.psd1'
    [IO.File]::Copy((Join-Path $repo 'scripts/Localization.SharedValues.psd1'), (Join-Path $literalRoot 'Localization.SharedValues.psd1'))
    $importScript = Join-Path $literalRoot 'Import-[exact].ps1'
    [IO.File]::WriteAllText($importScript, $import)
    $imported = & $importScript
    if ($imported -isnot [hashtable] -or $imported['Resources.resw/FontWeight_Normal'].Value -cne 'Normal') {
        throw 'The actual localization import lost the exact bracketed script root.'
    }
    $checks.Add('Actual localization import reads its shared values from the bracketed script root')

    $session = [pscustomobject]@{ Root = $literalRoot }
    $write = Get-LiteralConsumer 'scripts/Test-EditorAutomation.ps1' 'Set-Content' 'bidi-selection-samples.json'
    $expected = '{"owned":"exact bracketed evidence 日本語"}'
    & ([scriptblock]::Create('$expected | ' + $write))
    $published = Join-Path $literalRoot 'bidi-selection-samples.json'
    if (![IO.File]::Exists($published) -or [IO.File]::ReadAllText($published).TrimEnd() -cne $expected) {
        throw 'The actual editor evidence command did not write the exact bracketed filename.'
    }
    $checks.Add('Actual editor evidence command writes its exact bracketed evidence path')

    $read = Get-LiteralConsumer 'tests/IntegrationTests/Support/NativeAotContracts.ps1' 'Get-Content' 'obj/project.assets.json'
    $EvidenceRoot = $literalRoot
    [void][IO.Directory]::CreateDirectory((Join-Path $literalRoot 'obj'))
    [IO.File]::WriteAllText((Join-Path $literalRoot 'obj/project.assets.json'), $expected)
    if ((& ([scriptblock]::Create($read))) -cne $expected) { throw 'The actual AOT evidence reader lost its exact bracketed path.' }
    $checks.Add('Actual AOT evidence reader reads its exact bracketed assets filename')

    $destination = Join-Path $literalRoot 'destination-[exact]'
    [void][IO.Directory]::CreateDirectory($destination)
    [IO.File]::WriteAllText((Join-Path $destination 'Start.cmd'), 'owned inert fixture')
    $test = Get-LiteralConsumer 'tests/IntegrationTests/Support/OfflinePackageContracts.ps1' 'Test-Path' "'Start.cmd'"
    if (!(& ([scriptblock]::Create($test)))) { throw 'The actual offline assertion lost its exact bracketed installer path.' }
    $checks.Add('Actual offline installer assertion finds its exact bracketed artifact path')
}


& {
    # Execute only the real IME driver's evidence finally block against owned
    # bracketed paths. No editor process, keyboard, capture or registration runs.
    $parseErrors = $null
    $ime = [Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $repo 'scripts/Test-ImeComposition.ps1'), [ref]$null, [ref]$parseErrors)
    if ($parseErrors.Count) { throw 'IME evidence cleanup did not parse.' }
    $finally = @($ime.FindAll({ param($node)
        $node -is [Management.Automation.Language.TryStatementAst] -and
        $node.Finally -and $node.Finally.Extent.Text.Contains("'ime-result.json'")
    }, $true))
    if ($finally.Count -ne 1) { throw 'Expected exactly one owned IME evidence finally block.' }
    $writes = @($finally[0].Finally.FindAll({ param($node)
        $node -is [Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -in @('Set-Content', 'Get-FileHash')
    }, $true))
    if ($writes.Count -ne 4) { throw 'IME evidence publication no longer contains the three writes and native hash.' }
    foreach ($write in $writes) {
        if (!@($write.CommandElements | Where-Object {
            $_ -is [Management.Automation.Language.CommandParameterAst] -and $_.ParameterName -ceq 'LiteralPath'
        }).Count) { throw "IME evidence path lost its LiteralPath binding at line $($write.Extent.StartLineNumber)." }
    }
    $checks.Add('Every IME evidence write and native hash uses LiteralPath')
    $imeRoot = Join-Path $fixtureRoot 'ime-[literal]'
    $layout = Join-Path $imeRoot 'layout-[native]'
    [void][IO.Directory]::CreateDirectory($layout)
    $native = Join-Path $layout 'WinUIEditor.dll'
    [IO.File]::WriteAllText($native, 'owned inert native hash fixture')
    $session = [pscustomobject]@{ Root = $imeRoot; Layout = $layout }
    $ObserveOnly = $false
    $Workspace = $true
    $completedAll = $false
    $observations = @([pscustomobject]@{ label = 'owned'; text = 'fixture' })
    $imeStopped = [Collections.Generic.List[object]]::new()
    function Stop-EditorTestSession { param($Session); $imeStopped.Add($Session) }
    $body = ($finally[0].Finally.Statements | ForEach-Object { $_.Extent.Text }) -join "`n"
    $caught = $null
    try { try { throw 'owned primary IME failure' } finally { & ([scriptblock]::Create($body)) } }
    catch { $caught = $_ }
    if (!$caught -or $caught.Exception.Message -cne 'owned primary IME failure' -or $imeStopped.Count -ne 1) {
        throw 'IME evidence cleanup masked its primary failure or skipped owned session disposal.'
    }
    foreach ($leaf in @('ime-result.json','ime-probe.json','ime-native-hash.json')) {
        if (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $imeRoot $leaf)) -PathType Leaf)) { throw "IME evidence missing under a bracketed checkout: $leaf" }
    }
    $record = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $imeRoot 'ime-native-hash.json')) -Raw | ConvertFrom-Json
    if ($record.Hash -cne (Get-FileHash -LiteralPath ('FileSystem::' + $native)).Hash) { throw 'IME evidence hashed a different native image.' }
    $checks.Add('Real IME evidence finally preserves bracketed paths, native hash, primary failure and owned session cleanup')
}

& {
    param([Collections.Generic.List[string]] $contractChecks)
    # Exercise the actual error-preserving catch/finally/post-finally control flow
    # of Test-TabDragging.ps1, Test-Markdown.ps1, and Test-PackagedApp.ps1 with
    # inert boundaries. No SDK, real desktop input, screenshot, package, or process
    # termination runs.
    function Assert-NoUnguardedFinallyThrow([Management.Automation.Language.StatementBlockAst] $FinallyBlock, [string] $ScriptName) {
        foreach ($throwNode in $FinallyBlock.FindAll({ param($n) $n -is [Management.Automation.Language.ThrowStatementAst] }, $true)) {
            $parent = $throwNode.Parent
            $guarded = $false
            while ($null -ne $parent -and $parent -ne $FinallyBlock) {
                if ($parent -is [Management.Automation.Language.TryStatementAst] -and $parent.CatchClauses.Count -gt 0) {
                    $guarded = $true
                    break
                }
                $parent = $parent.Parent
            }
            if (!$guarded) {
                throw "$ScriptName contains an unguarded throw in finally at line $($throwNode.Extent.StartLineNumber)."
            }
        }
    }

    function Get-DriverCleanupHarness([string] $RelativePath) {
        $parseErrors = $null
        $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $RelativePath), [ref]$null, [ref]$parseErrors)
        if ($parseErrors.Count) { throw "Cannot parse driver script: $RelativePath" }
        $topTry = @($ast.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })
        if ($topTry.Count -ne 1 -or $topTry[0].CatchClauses.Count -ne 1 -or $null -eq $topTry[0].Finally) {
            throw "Expected one outer try/catch/finally boundary in $RelativePath."
        }
        $tryStmt = $topTry[0]
        $catchThrows = @($tryStmt.CatchClauses[0].Body.FindAll({ param($n) $n -is [Management.Automation.Language.ThrowStatementAst] }, $true))
        if ($catchThrows.Count -ne 0) {
            throw "$RelativePath catch block rethrows before finally instead of capturing the primary error."
        }
        Assert-NoUnguardedFinallyThrow $tryStmt.Finally $RelativePath
        $tryIndex = [Array]::IndexOf($ast.EndBlock.Statements, $tryStmt)
        $postStatements = @()
        if ($tryIndex -ge 0 -and ($tryIndex + 1) -lt $ast.EndBlock.Statements.Count) {
            $postStatements = @($ast.EndBlock.Statements[($tryIndex + 1)..($ast.EndBlock.Statements.Count - 1)])
        }
        if ($postStatements.Count -lt 2) {
            throw "$RelativePath is missing post-finally error propagation statements."
        }
        $source = "try { . `$bodyAction }`n" +
            $tryStmt.CatchClauses[0].Extent.Text + "`nfinally " +
            $tryStmt.Finally.Extent.Text + "`n" +
            (($postStatements | ForEach-Object { $_.Extent.Text }) -join "`n")
        return [ordered]@{
            Ast = $ast
            Try = $tryStmt
            Post = $postStatements
            Harness = [scriptblock]::Create($source)
        }
    }

    # 1. Test-TabDragging.ps1
    & {
        $td = Get-DriverCleanupHarness 'scripts/Test-TabDragging.ps1'
        $tdReturns = @($td.Try.Body.FindAll({ param($n) $n -is [Management.Automation.Language.ReturnStatementAst] }, $true))
        if ($tdReturns.Count -ne 0) {
            throw 'Test-TabDragging.ps1 contains a return inside try that would bypass post-finally cleanup error checks.'
        }
        $tdBase = Join-Path $fixtureRoot 'tabdrag-[literal]'
        [void][IO.Directory]::CreateDirectory($tdBase)
        foreach ($case in @(
            @{ Name = 'PrimaryAndCascadingCleanup'; Primary = 'PRIMARY_TABDRAG_SENTINEL'; FailRaster = 'CLEANUP_RASTER_SENTINEL'; FailDriver = 'CLEANUP_DRIVER_SENTINEL'; FailScale = 'CLEANUP_SCALE_SENTINEL'; FailSettings = 'CLEANUP_SETTINGS_SENTINEL'; FailResults = 'CLEANUP_TD_RESULTS_SENTINEL'; FailPeer = 'CLEANUP_PEER_SENTINEL'; FailSession = 'CLEANUP_SESSION_SENTINEL'; FailHandle = 'CLEANUP_HANDLE_SENTINEL' },
            @{ Name = 'PrimaryOnlyCleanTeardown'; Primary = 'PRIMARY_TABDRAG_ONLY' },
            @{ Name = 'PassWithSessionCleanupFault'; FailSession = 'CLEANUP_ONLY_TABDRAG_SENTINEL' },
            @{ Name = 'PassWithResultsWriteFault'; FailResults = 'RESULTS_ONLY_TABDRAG_SENTINEL' },
            @{ Name = 'PassCleanTeardown' }
        )) {
            $caseDir = Join-Path $tdBase $case.Name
            $runDir = Join-Path $caseDir 'run'
            [void][IO.Directory]::CreateDirectory($runDir)
            $events = [Collections.Generic.List[string]]::new()
            $primaryFailure = $null
            $cleanupErrors = [Collections.Generic.List[string]]::new()
            $checks = 3
            $results = [Collections.Generic.List[object]]::new()
            $results.Add(@{ name = 'InertCase' })
            $session = @{ Root = $caseDir; RunRoot = $runDir; ProcessId = 101 }
            $fakePeerProc = [pscustomobject]@{ Events = $events }
            $fakePeerProc | Add-Member ScriptMethod WaitForExit { param([int]$Ms); $this.Events.Add('peer-wait'); return $true }
            $peer = @{ ProcessId = 202; ProcessIdentity = @{ Process = $fakePeerProc } }
            $fakeHandle = [pscustomobject]@{ HasExited = $false; Events = $events; FailHandle = $case.FailHandle }
            $fakeHandle | Add-Member ScriptMethod Kill { $this.HasExited = $true; $this.Events.Add('source-kill') }
            $fakeHandle | Add-Member ScriptMethod WaitForExit { param([int]$Ms); return $true }
            $fakeHandle | Add-Member ScriptMethod Dispose {
                $this.Events.Add('handle-dispose')
                if ($this.FailHandle) { throw $this.FailHandle }
            }
            $handles = @{ [uint32]101 = $fakeHandle }
            $driver = [pscustomobject]@{ HasPressedInput = $true; SourceProcessId = 101; Events = $events; FailDriver = $case.FailDriver }
            $driver | Add-Member ScriptMethod ReleaseOwnedInput { param($Source); $this.Events.Add('driver-release') }
            $driver | Add-Member ScriptMethod Dispose {
                $this.Events.Add('driver-dispose')
                if ($this.FailDriver) { throw $this.FailDriver }
            }
            $raster = [pscustomobject]@{ Events = $events; FailRaster = $case.FailRaster }
            $raster | Add-Member ScriptMethod Finish {
                $this.Events.Add('raster-finish')
                if ($this.FailRaster) { throw $this.FailRaster }
            }
            $settings = @{ Original = 125 }
            $restoreScale = $true
            $warnings = [Collections.Generic.List[string]]::new()
            $failScale = $case.FailScale
            $failSettings = $case.FailSettings
            $failResults = $case.FailResults
            $failPeer = $case.FailPeer
            $failSession = $case.FailSession
            function State { param($Owner); return @{ tabOrder = '0,1,2' } }
            function Check { param([bool]$Condition, [string]$Message); if (!$Condition) { throw $Message } }
            function Set-DisplayScalePercent { param($Settings, $Percent); $events.Add('scale-restore'); if ($failScale) { throw $failScale } }
            function Get-DisplayScalePercent { param($Settings); return 125 }
            function Close-DisplayScaleSettings { param($Settings); $events.Add('settings-close'); if ($failSettings) { throw $failSettings } }
            function Invoke-EditorTestCommand { param($Owner, [string]$Command); $events.Add('peer-exit'); if ($failPeer) { throw $failPeer } }
            function Assert-IsolatedTestExit { param($Identity); $events.Add('peer-assert-exit') }
            function Close-IsolatedTestProcess { param($Session, $Identity); $events.Add('peer-close') }
            function Stop-EditorTestSession { param($Session); $events.Add('session-stop'); if ($failSession) { throw $failSession } }
            function Write-Host { param($Object) }
            function Write-Warning { param([string]$Message); $warnings.Add($Message) }
            function Set-Content {
                param([string]$LiteralPath, [string]$Encoding, [Parameter(ValueFromPipeline)]$Value)
                begin { $items = [Collections.Generic.List[object]]::new() }
                process { $items.Add($Value) }
                end {
                    if ($LiteralPath -like '*tab-dragging.json') {
                        $events.Add('results-write')
                        if ($failResults) { throw $failResults }
                    }
                    Microsoft.PowerShell.Management\Set-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                }
            }
            $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
            $bodyAction = if ($primaryException) { { throw $primaryException } } else { { } }
            $caught = $null
            try { . $td.Harness } catch { $caught = $_ }
            foreach ($requiredStep in @('raster-finish', 'source-kill', 'driver-release', 'driver-dispose', 'scale-restore', 'settings-close', 'results-write', 'peer-exit', 'session-stop', 'handle-dispose')) {
                if ($events -notcontains $requiredStep) {
                    throw "Test-TabDragging $($case.Name) skipped cleanup step '$requiredStep' (observed: $($events -join ','))."
                }
            }
            if ($case.Name -ceq 'PrimaryAndCascadingCleanup') {
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $caught.Exception.Message -cne 'PRIMARY_TABDRAG_SENTINEL') {
                    throw "Test-TabDragging lost original primary ErrorRecord identity: $caught"
                }
                if ($warnings.Count -ne 8) {
                    throw "Test-TabDragging did not report every secondary cleanup fault separately (count=$($warnings.Count)): $($warnings -join '; ')"
                }
                foreach ($sentinel in @('CLEANUP_RASTER_SENTINEL', 'CLEANUP_DRIVER_SENTINEL', 'CLEANUP_SCALE_SENTINEL', 'CLEANUP_SETTINGS_SENTINEL', 'CLEANUP_TD_RESULTS_SENTINEL', 'CLEANUP_PEER_SENTINEL', 'CLEANUP_SESSION_SENTINEL', 'CLEANUP_HANDLE_SENTINEL')) {
                    if (@($warnings | Where-Object { $_ -like "*$sentinel*" }).Count -ne 1) {
                        throw "Test-TabDragging dropped secondary cleanup warning '$sentinel': $($warnings -join '; ')"
                    }
                }
            }
            elseif ($case.Name -ceq 'PrimaryOnlyCleanTeardown') {
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $caught.Exception.Message -cne 'PRIMARY_TABDRAG_ONLY' -or $warnings.Count -ne 0) {
                    throw "Test-TabDragging did not preserve exact primary ErrorRecord on clean teardown: $caught | warnings=$($warnings -join '; ')"
                }
            }
            elseif ($case.Name -ceq 'PassWithSessionCleanupFault') {
                if (!$caught -or $caught.ToString() -notlike '*CLEANUP_ONLY_TABDRAG_SENTINEL*') {
                    throw "Test-TabDragging did not fail when body passed and session cleanup faulted: $caught"
                }
            }
            elseif ($case.Name -ceq 'PassWithResultsWriteFault') {
                if (!$caught -or $caught.ToString() -notlike '*RESULTS_ONLY_TABDRAG_SENTINEL*') {
                    throw "Test-TabDragging did not fail when body passed and results write faulted: $caught"
                }
            }
            else {
                if ($caught -or ![IO.File]::Exists((Join-Path $caseDir 'tab-dragging.json'))) {
                    throw "Test-TabDragging clean pass failed or missed tab-dragging.json: $caught"
                }
            }
        }
        $contractChecks.Add('Actual Test-TabDragging catch/finally preserves primary failures, runs every cleanup step independently, and fails on cleanup faults')
        # Verify both inner input-release finally blocks ($driver.End and $driver.ReleaseEscape)
        # preserve primary ErrorRecord identity without suppressing pass-mode cleanup faults.
        foreach ($innerSpec in @(
            @{ Name = 'End'; Match = '$driver.End('; Flag = '$arrowFailed = $false' },
            @{ Name = 'ReleaseEscape'; Match = '$driver.ReleaseEscape()'; Flag = '$escapeFailed = $false' }
        )) {
            $innerTries = @($td.Ast.FindAll({
                param($n)
                $n -is [Management.Automation.Language.TryStatementAst] -and
                $n.Finally -and $n.Finally.Extent.Text.Contains($innerSpec.Match)
            }, $true))
            if ($innerTries.Count -ne 1 -or $innerTries[0].CatchClauses.Count -ne 1) {
                throw "Expected 1 guarded inner $($innerSpec.Name) try/catch/finally block in Test-TabDragging.ps1; found $($innerTries.Count)."
            }
            $innerTry = $innerTries[0]
            $innerSource = "$($innerSpec.Flag)`ntry { . `$innerAction }`n" + $innerTry.CatchClauses[0].Extent.Text + "`nfinally " + $innerTry.Finally.Extent.Text
            $innerBlock = [scriptblock]::Create($innerSource)
            $innerWarnings = [Collections.Generic.List[string]]::new()
            $innerPrimary = [InvalidOperationException]::new("INNER_TD_$($innerSpec.Name)_PRIMARY")
            $session = @{ ProcessId = [uint32]101 }
            $arrow = @{ X = 10; Y = 20 }
            $driver = [pscustomobject]@{ CleanupError = "INNER_TD_$($innerSpec.Name)_CLEANUP" }
            $driver | Add-Member ScriptMethod End { param($ProcId, $X, $Y); throw [InvalidOperationException]::new($this.CleanupError) }
            $driver | Add-Member ScriptMethod ReleaseEscape { throw [InvalidOperationException]::new($this.CleanupError) }
            function Write-Warning { param([string]$Message); $innerWarnings.Add($Message) }
            $innerAction = { throw $innerPrimary }
            $innerCaught = $null
            try { . $innerBlock } catch { $innerCaught = $_ }
            if (!$innerCaught -or ![object]::ReferenceEquals($innerCaught.Exception, $innerPrimary) -or
                $innerWarnings.Count -ne 1 -or $innerWarnings[0] -notlike "*INNER_TD_$($innerSpec.Name)_CLEANUP*") {
                throw "Test-TabDragging inner $($innerSpec.Name) masked primary failure: $innerCaught | warnings=$($innerWarnings -join '; ')"
            }
            $innerWarnings.Clear()
            $innerAction = { }
            $innerPassCaught = $null
            try { . $innerBlock } catch { $innerPassCaught = $_ }
            if (!$innerPassCaught -or $innerPassCaught.Exception.GetBaseException().Message -cne "INNER_TD_$($innerSpec.Name)_CLEANUP" -or $innerWarnings.Count -ne 0) {
                throw "Test-TabDragging inner $($innerSpec.Name) suppressed pass-mode cleanup failure: $innerPassCaught"
            }
        }
        $contractChecks.Add('Actual Test-TabDragging inner End/ReleaseEscape finally blocks preserve primary ErrorRecord and propagate pass-mode cleanup faults')
    }

    # 2. Test-Markdown.ps1
    & {
        $md = Get-DriverCleanupHarness 'scripts/Test-Markdown.ps1'
        if ($md.Try.Body.Extent.Text.Contains('PASS Markdown physical input')) {
            throw 'Test-Markdown.ps1 still emits PASS inside try before finally host/process cleanup completes.'
        }
        if (!(($md.Post | ForEach-Object { $_.Extent.Text }) -join "`n").Contains('PASS Markdown physical input')) {
            throw 'Test-Markdown.ps1 is missing its post-finally PASS output statement.'
        }
        $mdBase = Join-Path $fixtureRoot 'markdown-[literal]'
        [void][IO.Directory]::CreateDirectory($mdBase)
        foreach ($case in @(
            @{ Name = 'PrimaryAndCascadingCleanup'; Primary = 'PRIMARY_MARKDOWN_SENTINEL'; FailRecover = 'CLEANUP_MD_RECOVER_SENTINEL'; FailDispose = 'CLEANUP_MD_DISPOSE_SENTINEL'; FailHost = 'CLEANUP_MD_HOST_SENTINEL'; FailResults = 'CLEANUP_MD_RESULTS_SENTINEL' },
            @{ Name = 'PrimaryOnlyCleanTeardown'; Primary = 'PRIMARY_MARKDOWN_ONLY' },
            @{ Name = 'PassWithHostProcessFailure'; PassBody = $true; FailHost = 'HOST_PROCESS_FAILURE_SENTINEL' },
            @{ Name = 'PassWithResultsWriteFailure'; PassBody = $true; FailResults = 'RESULTS_ONLY_MD_SENTINEL' },
            @{ Name = 'PassCleanTeardown'; PassBody = $true }
        )) {
            $caseDir = Join-Path $mdBase $case.Name
            [void][IO.Directory]::CreateDirectory($caseDir)
            $events = [Collections.Generic.List[string]]::new()
            $primaryFailure = $null
            $cleanupErrors = [Collections.Generic.List[string]]::new()
            $checks = 7
            $copyAttempted = $true
            $ownedClipboardText = 'owned-inert-text'
            $report = [ordered]@{ Status = 'RUNNING'; Platform = 'x64'; Cases = [Collections.Generic.List[string]]::new(); Error = $null; ClipboardRestored = $false }
            $report.Cases.Add('InertCase')
            $session = @{ Root = $caseDir; ProcessIdentity = @{ Process = [pscustomobject]@{ Id = [uint32]77; HasExited = $false } } }
            $clipboard = [pscustomobject]@{ Restored = $true; Events = $events; FailRecover = $case.FailRecover; FailDispose = $case.FailDispose }
            $clipboard | Add-Member ScriptMethod RestoreAfterTestCopy {
                param([string]$Text, [uint32]$ProcessId, [bool]$Alive)
                $this.Events.Add('clipboard-recover')
                if ($this.FailRecover) { throw $this.FailRecover }
            }
            $clipboard | Add-Member ScriptMethod Dispose {
                $this.Events.Add('clipboard-dispose')
                if ($this.FailDispose) { throw $this.FailDispose }
            }
            $warnings = [Collections.Generic.List[string]]::new()
            $failHost = $case.FailHost
            $failResults = $case.FailResults
            function Stop-EditorTestSession { param($Session); $events.Add('host-stop'); if ($failHost) { throw $failHost } }
            function Write-Warning { param([string]$Message); $warnings.Add($Message) }
            function Set-Content {
                param([string]$LiteralPath, [string]$Encoding, [Parameter(ValueFromPipeline)]$Value)
                begin { $items = [Collections.Generic.List[object]]::new() }
                process { $items.Add($Value) }
                end {
                    $events.Add('results-write')
                    if ($failResults) { throw $failResults }
                    Microsoft.PowerShell.Management\Set-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                }
            }
            $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
            $bodyAction = if ($primaryException) { { throw $primaryException } } else { { $report.Status = 'PASS' } }
            $emitted = [Collections.Generic.List[object]]::new()
            $caught = $null
            try { . $md.Harness | ForEach-Object { $emitted.Add($_) } } catch { $caught = $_ }
            foreach ($requiredStep in @('clipboard-recover', 'clipboard-dispose', 'host-stop', 'results-write')) {
                if ($events -notcontains $requiredStep) {
                    throw "Test-Markdown $($case.Name) skipped cleanup step '$requiredStep' (observed: $($events -join ','))."
                }
            }
            $resultsFile = Join-Path $caseDir 'markdown-keyboard-results.json'
            if ($case.Name -ceq 'PrimaryAndCascadingCleanup') {
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $caught.Exception.Message -cne 'PRIMARY_MARKDOWN_SENTINEL') {
                    throw "Test-Markdown lost original primary ErrorRecord identity: $caught"
                }
                if ($warnings.Count -ne 4) {
                    throw "Test-Markdown did not report every secondary cleanup fault separately (count=$($warnings.Count)): $($warnings -join '; ')"
                }
                foreach ($sentinel in @('CLEANUP_MD_RECOVER_SENTINEL', 'CLEANUP_MD_DISPOSE_SENTINEL', 'CLEANUP_MD_HOST_SENTINEL', 'CLEANUP_MD_RESULTS_SENTINEL')) {
                    if (@($warnings | Where-Object { $_ -like "*$sentinel*" }).Count -ne 1) { throw "Test-Markdown dropped secondary cleanup warning '$sentinel': $($warnings -join '; ')" }
                }
                if ($emitted.Count -ne 0) { throw "Test-Markdown emitted PASS output on primary+cleanup failure: $($emitted -join '|')" }
            }
            elseif ($case.Name -ceq 'PrimaryOnlyCleanTeardown') {
                $written = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw | ConvertFrom-Json
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $caught.Exception.Message -cne 'PRIMARY_MARKDOWN_ONLY' -or $warnings.Count -ne 0 -or
                    $written.Status -cne 'FAIL' -or $emitted.Count -ne 0) {
                    throw "Test-Markdown did not preserve primary ErrorRecord or FAIL report: $caught | warnings=$($warnings -join '; ')"
                }
            }
            elseif ($case.Name -ceq 'PassWithHostProcessFailure') {
                $written = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw | ConvertFrom-Json
                if (!$caught -or $caught.ToString() -notlike '*HOST_PROCESS_FAILURE_SENTINEL*' -or $written.Status -cne 'FAIL' -or $emitted.Count -ne 0) {
                    throw "Test-Markdown published PASS or failed to propagate host process failure: $caught | status=$($written.Status) | out=$($emitted -join '|')"
                }
            }
            elseif ($case.Name -ceq 'PassWithResultsWriteFailure') {
                if (!$caught -or $caught.ToString() -notlike '*RESULTS_ONLY_MD_SENTINEL*' -or $emitted.Count -ne 0) {
                    throw "Test-Markdown published PASS or swallowed results-file write failure: $caught"
                }
            }
            else {
                $written = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw | ConvertFrom-Json
                if ($caught -or $written.Status -cne 'PASS' -or $emitted.Count -ne 1 -or $emitted[0] -notlike 'PASS Markdown physical input:*') {
                    throw "Test-Markdown clean pass did not emit expected PASS report: $caught | $($emitted -join '|')"
                }
            }
        }
        $contractChecks.Add('Actual Test-Markdown catch/finally preserves primary failures, runs every cleanup step, and never publishes PASS over process/cleanup failures')
    }

    # 3. Test-PackagedApp.ps1
    & {
        $pkg = Get-DriverCleanupHarness 'scripts/Test-PackagedApp.ps1'
        $pkgBase = Join-Path $fixtureRoot 'packaged-[literal]'
        [void][IO.Directory]::CreateDirectory($pkgBase)
        foreach ($case in @(
            @{ Name = 'PrimaryAndCascadingCleanup'; Primary = 'PRIMARY_PACKAGED_SENTINEL'; FailTerminate = 'CLEANUP_TERM_SENTINEL'; FailDispose = 'CLEANUP_DISP_SENTINEL'; FailUninstall = 'CLEANUP_UNINST_SENTINEL'; FailCert = 'CLEANUP_CERT_SENTINEL'; FailResults = 'CLEANUP_PKG_RESULTS_SENTINEL'; FailTranscript = 'CLEANUP_TRANSCRIPT_SENTINEL' },
            @{ Name = 'PrimaryOnlyCleanTeardown'; Primary = 'PRIMARY_PACKAGED_ONLY' },
            @{ Name = 'PassWithResultsWriteFaultStopsTranscript'; PassBody = $true; FailResults = 'RESULTS_ONLY_PKG_SENTINEL' },
            @{ Name = 'PassWithProcessTerminateFault'; PassBody = $true; FailTerminate = 'PROCESS_TERM_ONLY_SENTINEL' },
            @{ Name = 'PassCleanTeardown'; PassBody = $true }
        )) {
            $caseDir = Join-Path $pkgBase $case.Name
            [void][IO.Directory]::CreateDirectory($caseDir)
            $events = [Collections.Generic.List[string]]::new()
            $root = $caseDir
            $primaryFailure = $null
            $registeredByTest = $true
            $identity = [pscustomobject]@{ Name = 'Inert.Notepads.Test' }
            $trusted = [pscustomobject]@{ PSPath = 'InertCert:\LocalMachine\TrustedPeople\INERT' }
            $certificate = [pscustomobject]@{ PSPath = 'InertCert:\CurrentUser\My\INERT' }
            $report = [ordered]@{ Status = 'RUNNING'; Source = 'inert.msixupload'; SourceSha256 = '00'; Package = 'Inert.Pkg'; Cases = [Collections.Generic.List[object]]::new(); Error = $null; CleanupErrors = [Collections.Generic.List[string]]::new() }
            $driver = [pscustomobject]@{ Events = $events; FailTerminate = $case.FailTerminate; FailDispose = $case.FailDispose }
            $driver | Add-Member ScriptMethod Terminate {
                $this.Events.Add('driver-terminate')
                if ($this.FailTerminate) { throw $this.FailTerminate }
            }
            $driver | Add-Member ScriptMethod Dispose {
                $this.Events.Add('driver-dispose')
                if ($this.FailDispose) { throw $this.FailDispose }
            }
            $failUninstall = $case.FailUninstall
            $failCert = $case.FailCert
            $failResults = $case.FailResults
            $failTranscript = $case.FailTranscript
            $pkgState = @{ Removed = $false }
            function Add-Type { param([string[]]$AssemblyName); throw 'INERT-NO-SCREENSHOT' }
            function Get-AppxPackage {
                param([string]$Name)
                if (!$pkgState.Removed) { return @([pscustomobject]@{ PackageFullName = 'Inert.Pkg_1.0.0.0_x64__inert' }) }
                return @()
            }
            function Remove-AppxPackage {
                param([string]$Package)
                $events.Add('uninstall')
                if ($failUninstall) { throw $failUninstall }
                $pkgState.Removed = $true
            }
            function Remove-Item {
                param([string]$LiteralPath, [switch]$Force)
                $events.Add('cert:' + $LiteralPath)
                if ($failCert) { throw $failCert }
            }
            function Stop-Transcript {
                $events.Add('stop-transcript')
                if ($failTranscript) { throw $failTranscript }
            }
            $warnings = [Collections.Generic.List[string]]::new()
            function Write-Host { param($Object) }
            function Write-Warning { param([string]$Message); $warnings.Add($Message) }
            function Set-Content {
                param([string]$LiteralPath, [string]$Encoding, [Parameter(ValueFromPipeline)]$Value)
                begin { $items = [Collections.Generic.List[object]]::new() }
                process { $items.Add($Value) }
                end {
                    $events.Add('results-write')
                    if ($failResults) { throw $failResults }
                    Microsoft.PowerShell.Management\Set-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                }
            }
            $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
            $bodyAction = if ($primaryException) { { throw $primaryException } } else { { $report.Status = 'PASS' } }
            $caught = $null
            try { . $pkg.Harness } catch { $caught = $_ }
            foreach ($requiredStep in @('driver-terminate', 'driver-dispose', 'uninstall', ('cert:' + $trusted.PSPath), ('cert:' + $certificate.PSPath), 'results-write', 'stop-transcript')) {
                if ($events -notcontains $requiredStep) {
                    throw "Test-PackagedApp $($case.Name) skipped cleanup step '$requiredStep' (observed: $($events -join ','))."
                }
            }
            $cleanupWarnings = @($warnings | Where-Object { $_ -like 'Additional packaged-app cleanup failure:*' })
            $resultsFile = Join-Path $caseDir 'results.json'
            if ($case.Name -ceq 'PrimaryAndCascadingCleanup') {
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $caught.Exception.Message -cne 'PRIMARY_PACKAGED_SENTINEL') {
                    throw "Test-PackagedApp lost original primary ErrorRecord identity: $caught"
                }
                if ($cleanupWarnings.Count -ne 7) {
                    throw "Test-PackagedApp did not report every secondary cleanup fault separately (count=$($cleanupWarnings.Count)): $($cleanupWarnings -join '; ')"
                }
                foreach ($sentinel in @('CLEANUP_TERM_SENTINEL', 'CLEANUP_DISP_SENTINEL', 'CLEANUP_UNINST_SENTINEL', 'CLEANUP_PKG_RESULTS_SENTINEL', 'CLEANUP_TRANSCRIPT_SENTINEL')) {
                    if (@($cleanupWarnings | Where-Object { $_ -like "*$sentinel*" }).Count -ne 1) { throw "Test-PackagedApp dropped secondary cleanup warning '$sentinel': $($cleanupWarnings -join '; ')" }
                }
                if (@($cleanupWarnings | Where-Object { $_ -like '*CLEANUP_CERT_SENTINEL*' }).Count -ne 2) {
                    throw "Test-PackagedApp did not report both certificate cleanup warnings separately: $($cleanupWarnings -join '; ')"
                }
            }
            elseif ($case.Name -ceq 'PrimaryOnlyCleanTeardown') {
                $written = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw | ConvertFrom-Json
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $caught.Exception.Message -cne 'PRIMARY_PACKAGED_ONLY' -or $cleanupWarnings.Count -ne 0 -or
                    $written.Status -cne 'FAIL') {
                    throw "Test-PackagedApp did not preserve primary ErrorRecord or FAIL report: $caught | warnings=$($cleanupWarnings -join '; ')"
                }
            }
            elseif ($case.Name -ceq 'PassWithResultsWriteFaultStopsTranscript') {
                if (!$caught -or $caught.ToString() -notlike '*RESULTS_ONLY_PKG_SENTINEL*') {
                    throw "Test-PackagedApp swallowed results-file write failure: $caught"
                }
            }
            elseif ($case.Name -ceq 'PassWithProcessTerminateFault') {
                $written = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw | ConvertFrom-Json
                if (!$caught -or $caught.ToString() -notlike '*PROCESS_TERM_ONLY_SENTINEL*' -or $written.Status -cne 'FAIL') {
                    throw "Test-PackagedApp published PASS or dropped terminate cleanup failure: $caught | status=$($written.Status)"
                }
            }
            else {
                $written = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw | ConvertFrom-Json
                if ($caught -or $written.Status -cne 'PASS') {
                    throw "Test-PackagedApp clean pass did not write PASS report: $caught"
                }
            }
        }
        $contractChecks.Add('Actual Test-PackagedApp catch/finally preserves primary failures, runs Stop-Transcript even after results write failure, and never publishes PASS over cleanup faults')
    }

    # 4. Test-ImeComposition.ps1 (changed sibling driver)
    & {
        $imeHarness = Get-DriverCleanupHarness 'scripts/Test-ImeComposition.ps1'
        if ($imeHarness.Try.Body.Extent.Text.Contains('PASS:')) {
            throw 'Test-ImeComposition.ps1 still emits PASS inside try before finally session cleanup completes.'
        }
        if (!(($imeHarness.Post | ForEach-Object { $_.Extent.Text }) -join "`n").Contains('PASS:')) {
            throw 'Test-ImeComposition.ps1 is missing its post-finally PASS output statement.'
        }
        $imeBase = Join-Path $fixtureRoot 'ime-cleanup-[literal]'
        [void][IO.Directory]::CreateDirectory($imeBase)
        foreach ($case in @(
            @{ Name = 'PrimaryAndCascadingCleanup'; Primary = 'PRIMARY_IME_SENTINEL'; Regression = $true; FailResult = 'CLEANUP_IME_RESULT_SENTINEL'; FailProbe = 'CLEANUP_IME_PROBE_SENTINEL'; FailHash = 'CLEANUP_IME_HASH_SENTINEL'; FailHost = 'CLEANUP_IME_HOST_SENTINEL' },
            @{ Name = 'PrimaryOnlyCleanTeardown'; Primary = 'PRIMARY_IME_ONLY'; Regression = $true },
            @{ Name = 'PassRegressionWithHostFault'; Regression = $true; FailHost = 'IME_HOST_ONLY_SENTINEL' },
            @{ Name = 'PassRegressionClean'; Regression = $true },
            @{ Name = 'PassObserveOnlyClean'; ObserveOnly = $true; Regression = $false }
        )) {
            $caseDir = Join-Path $imeBase $case.Name
            $layoutDir = Join-Path $caseDir 'layout'
            [void][IO.Directory]::CreateDirectory($layoutDir)
            [IO.File]::WriteAllText((Join-Path $layoutDir 'WinUIEditor.dll'), 'inert-ime-native-bytes')
            $events = [Collections.Generic.List[string]]::new()
            $warnings = [Collections.Generic.List[string]]::new()
            $hostLines = [Collections.Generic.List[string]]::new()
            $primaryFailure = $null
            $cleanupErrors = [Collections.Generic.List[string]]::new()
            $ObserveOnly = [bool]$case.ObserveOnly
            $Workspace = $true
            $Regression = [bool]$case.Regression
            $checks = 5
            $completedAll = !$case.Primary
            $observations = [Collections.Generic.List[object]]::new()
            $observations.Add(@{ label = 'inert'; text = 'ok' })
            $session = @{ Root = $caseDir; Layout = $layoutDir }
            $failResult = $case.FailResult
            $failProbe = $case.FailProbe
            $failHash = $case.FailHash
            $failHost = $case.FailHost
            function Stop-EditorTestSession { param($Session); $events.Add('host-stop'); if ($failHost) { throw $failHost } }
            function Write-Warning { param([string]$Message); $warnings.Add($Message) }
            function Write-Host { param($Object); $hostLines.Add([string]$Object) }
            function Set-Content {
                param([string]$LiteralPath, [Parameter(ValueFromPipeline)]$Value)
                begin { $items = [Collections.Generic.List[object]]::new() }
                process { $items.Add($Value) }
                end {
                    if ($LiteralPath -like '*ime-result.json') { $events.Add('ime-result'); if ($failResult) { throw $failResult } }
                    elseif ($LiteralPath -like '*ime-probe.json') { $events.Add('ime-probe'); if ($failProbe) { throw $failProbe } }
                    elseif ($LiteralPath -like '*ime-native-hash.json') { $events.Add('ime-hash'); if ($failHash) { throw $failHash } }
                    Microsoft.PowerShell.Management\Set-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                }
            }
            $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
            $bodyAction = if ($primaryException) { { throw $primaryException } } else { { $completedAll = $true } }
            $caught = $null
            try { . $imeHarness.Harness } catch { $caught = $_ }
            foreach ($requiredStep in @('ime-result', 'ime-probe', 'ime-hash', 'host-stop')) {
                if ($events -notcontains $requiredStep) {
                    throw "Test-ImeComposition $($case.Name) skipped cleanup step '$requiredStep' (observed: $($events -join ','))."
                }
            }
            $passLines = @($hostLines | Where-Object { $_ -like 'PASS:*' })
            if ($case.Name -ceq 'PrimaryAndCascadingCleanup') {
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $caught.Exception.Message -cne 'PRIMARY_IME_SENTINEL' -or $passLines.Count -ne 0) {
                    throw "Test-ImeComposition lost primary ErrorRecord identity or emitted PASS: $caught"
                }
                if ($warnings.Count -ne 4) {
                    throw "Test-ImeComposition did not report all 4 secondary cleanup faults separately (count=$($warnings.Count)): $($warnings -join '; ')"
                }
                foreach ($sentinel in @('CLEANUP_IME_RESULT_SENTINEL', 'CLEANUP_IME_PROBE_SENTINEL', 'CLEANUP_IME_HASH_SENTINEL', 'CLEANUP_IME_HOST_SENTINEL')) {
                    if (@($warnings | Where-Object { $_ -like "*$sentinel*" }).Count -ne 1) { throw "Test-ImeComposition dropped cleanup warning '$sentinel': $($warnings -join '; ')" }
                }
            }
            elseif ($case.Name -ceq 'PrimaryOnlyCleanTeardown') {
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $warnings.Count -ne 0 -or $passLines.Count -ne 0) {
                    throw "Test-ImeComposition failed primary-only preservation: $caught | warnings=$($warnings -join '; ')"
                }
            }
            elseif ($case.Name -ceq 'PassRegressionWithHostFault') {
                if (!$caught -or $caught.ToString() -notlike '*IME_HOST_ONLY_SENTINEL*' -or $passLines.Count -ne 0) {
                    throw "Test-ImeComposition published PASS or dropped host cleanup fault: $caught | pass=$($passLines -join '|')"
                }
            }
            elseif ($case.Name -ceq 'PassRegressionClean') {
                if ($caught -or $passLines.Count -ne 1) {
                    throw "Test-ImeComposition clean regression pass did not emit PASS: $caught | pass=$($passLines -join '|')"
                }
            }
            else {
                if ($caught -or $passLines.Count -ne 0) {
                    throw "Test-ImeComposition ObserveOnly pass failed or emitted unexpected PASS: $caught | pass=$($passLines -join '|')"
                }
            }
        }
        $contractChecks.Add('Actual Test-ImeComposition catch/finally preserves primary ErrorRecord, runs all evidence/session steps independently, and never publishes PASS over cleanup faults')
    }

    # 5. Test-EditorAutomation.ps1 (changed sibling driver: outer + inner editor-tools-stop finally)
    & {
        $eaHarness = Get-DriverCleanupHarness 'scripts/Test-EditorAutomation.ps1'
        if ($eaHarness.Try.Body.Extent.Text.Contains('Write-Output $summary')) {
            throw 'Test-EditorAutomation.ps1 still emits PASS summary inside try before finally UIA/host cleanup completes.'
        }
        if (!(($eaHarness.Post | ForEach-Object { $_.Extent.Text }) -join "`n").Contains('Write-Output $summary')) {
            throw 'Test-EditorAutomation.ps1 is missing its post-finally PASS output statement.'
        }
        $eaBase = Join-Path $fixtureRoot 'editor-automation-[literal]'
        [void][IO.Directory]::CreateDirectory($eaBase)
        foreach ($case in @(
            @{ Name = 'PrimaryAndCascadingCleanup'; Primary = 'PRIMARY_EA_SENTINEL'; FailEvents = 'CLEANUP_EA_EVENTS_SENTINEL'; FailHost = 'CLEANUP_EA_HOST_SENTINEL'; FailResults = 'CLEANUP_EA_RESULTS_SENTINEL' },
            @{ Name = 'PrimaryOnlyCleanTeardown'; Primary = 'PRIMARY_EA_ONLY' },
            @{ Name = 'PassWithEventsDisposeFault'; FailEvents = 'EVENTS_ONLY_EA_SENTINEL' },
            @{ Name = 'PassWithHostCleanupFault'; FailHost = 'HOST_ONLY_EA_SENTINEL' },
            @{ Name = 'PassCleanTeardown' }
        )) {
            $caseDir = Join-Path $eaBase $case.Name
            [void][IO.Directory]::CreateDirectory($caseDir)
            $cleanupEvents = [Collections.Generic.List[string]]::new()
            $warnings = [Collections.Generic.List[string]]::new()
            $primaryFailure = $null
            $cleanupErrors = [Collections.Generic.List[string]]::new()
            $script:report = [Collections.Generic.List[string]]::new()
            $script:report.Add('PASS: inert case')
            $summary = $null
            $session = @{ Root = $caseDir }
            $events = [pscustomobject]@{ CleanupEvents = $cleanupEvents; FailEvents = $case.FailEvents }
            $events | Add-Member ScriptMethod Dispose {
                $this.CleanupEvents.Add('events-dispose')
                if ($this.FailEvents) { throw [InvalidOperationException]::new($this.FailEvents) }
            }
            $failHost = $case.FailHost
            $failResults = $case.FailResults
            function Stop-EditorTestSession { param($Session); $cleanupEvents.Add('host-stop'); if ($failHost) { throw $failHost } }
            function Write-Warning { param([string]$Message); $warnings.Add($Message) }
            function Set-Content {
                param([string]$LiteralPath, [string]$Encoding, [Parameter(ValueFromPipeline)]$Value)
                begin { $items = [Collections.Generic.List[object]]::new() }
                process { $items.Add($Value) }
                end {
                    $cleanupEvents.Add('results-write')
                    if ($failResults) { throw $failResults }
                    Microsoft.PowerShell.Management\Set-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                }
            }
            $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
            $bodyAction = if ($primaryException) { { throw $primaryException } } else { { $summary = 'PASS: external UIA, inert summary' } }
            $emitted = [Collections.Generic.List[object]]::new()
            $caught = $null
            try { . $eaHarness.Harness | ForEach-Object { $emitted.Add($_) } } catch { $caught = $_ }
            foreach ($requiredStep in @('events-dispose', 'host-stop', 'results-write')) {
                if ($cleanupEvents -notcontains $requiredStep) {
                    throw "Test-EditorAutomation $($case.Name) skipped cleanup step '$requiredStep' (observed: $($cleanupEvents -join ','))."
                }
            }
            $resultsFile = Join-Path $caseDir 'automation-results.txt'
            if ($case.Name -ceq 'PrimaryAndCascadingCleanup') {
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $caught.Exception.Message -cne 'PRIMARY_EA_SENTINEL' -or $emitted.Count -ne 0) {
                    throw "Test-EditorAutomation lost primary ErrorRecord identity or emitted PASS: $caught"
                }
                if ($warnings.Count -ne 3) {
                    throw "Test-EditorAutomation did not report all 3 secondary cleanup faults separately (count=$($warnings.Count)): $($warnings -join '; ')"
                }
                foreach ($sentinel in @('CLEANUP_EA_EVENTS_SENTINEL', 'CLEANUP_EA_HOST_SENTINEL', 'CLEANUP_EA_RESULTS_SENTINEL')) {
                    if (@($warnings | Where-Object { $_ -like "*$sentinel*" }).Count -ne 1) { throw "Test-EditorAutomation dropped cleanup warning '$sentinel': $($warnings -join '; ')" }
                }
            }
            elseif ($case.Name -ceq 'PrimaryOnlyCleanTeardown') {
                $reportText = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $warnings.Count -ne 0 -or $emitted.Count -ne 0 -or $reportText -notlike '*FAIL:*PRIMARY_EA_ONLY*') {
                    throw "Test-EditorAutomation failed primary-only preservation: $caught"
                }
            }
            elseif ($case.Name -ceq 'PassWithEventsDisposeFault') {
                $reportText = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw
                if (!$caught -or $caught.ToString() -notlike '*EVENTS_ONLY_EA_SENTINEL*' -or
                    $emitted.Count -ne 0 -or $reportText -like '*PASS: external UIA*') {
                    throw "Test-EditorAutomation published PASS over UIA event observer dispose failure: $caught"
                }
            }
            elseif ($case.Name -ceq 'PassWithHostCleanupFault') {
                $reportText = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw
                if (!$caught -or $caught.ToString() -notlike '*HOST_ONLY_EA_SENTINEL*' -or
                    $emitted.Count -ne 0 -or $reportText -like '*PASS: external UIA*') {
                    throw "Test-EditorAutomation published PASS over host cleanup failure: $caught"
                }
            }
            else {
                $reportText = Get-Content -LiteralPath ('FileSystem::' + $resultsFile) -Raw
                if ($caught -or $emitted.Count -ne 1 -or $emitted[0] -cne 'PASS: external UIA, inert summary' -or
                    $reportText -notlike '*PASS: external UIA, inert summary*') {
                    throw "Test-EditorAutomation clean pass did not publish summary: $caught | $($emitted -join '|')"
                }
            }
        }
        # Verify inner editor-tools-stop finally preserves primary failure without suppressing pass-mode cleanup faults.
        $toolsTries = @($eaHarness.Ast.FindAll({
            param($n)
            $n -is [Management.Automation.Language.TryStatementAst] -and
            $n.Finally -and $n.Finally.Extent.Text.Contains("'editor-tools-stop'")
        }, $true))
        if ($toolsTries.Count -ne 2) { throw "Expected 2 editor-tools-stop try/finally blocks in Test-EditorAutomation.ps1; found $($toolsTries.Count)." }
        $innerTry = $toolsTries[0]
        $innerSource = "`$toolsFailed = `$false`ntry { . `$innerAction }`n" + $innerTry.CatchClauses[0].Extent.Text + "`nfinally " + $innerTry.Finally.Extent.Text
        $innerBlock = [scriptblock]::Create($innerSource)
        $innerWarnings = [Collections.Generic.List[string]]::new()
        $innerPrimary = [InvalidOperationException]::new('INNER_TOOLS_PRIMARY_SENTINEL')
        $session = @{ Id = 1 }
        function Invoke-EditorTestCommand { param($Session, [string]$Command); throw 'INNER_TOOLS_STOP_SENTINEL' }
        function Write-Warning { param([string]$Message); $innerWarnings.Add($Message) }
        $innerAction = { throw $innerPrimary }
        $innerCaught = $null
        try { . $innerBlock } catch { $innerCaught = $_ }
        if (!$innerCaught -or ![object]::ReferenceEquals($innerCaught.Exception, $innerPrimary) -or
            $innerWarnings.Count -ne 1 -or $innerWarnings[0] -notlike '*INNER_TOOLS_STOP_SENTINEL*') {
            throw "Test-EditorAutomation inner editor-tools-stop masked primary failure: $innerCaught"
        }
        $innerWarnings.Clear()
        $innerAction = { }
        $innerPassCaught = $null
        try { . $innerBlock } catch { $innerPassCaught = $_ }
        if (!$innerPassCaught -or $innerPassCaught.ToString() -notlike '*INNER_TOOLS_STOP_SENTINEL*' -or $innerWarnings.Count -ne 0) {
            throw "Test-EditorAutomation inner editor-tools-stop suppressed pass-mode cleanup failure: $innerPassCaught"
        }
        $contractChecks.Add('Actual Test-EditorAutomation outer and inner finally blocks preserve primary ErrorRecord, isolate UIA/host/results cleanup, and never publish PASS over cleanup faults')
    }

    # 6. Test-InternationalKeyboard.ps1 (changed sibling driver; preserves InternationalKeyboardContracts standalone finally)
    & {
        $kbErrors = $null
        $kbAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/Test-InternationalKeyboard.ps1'), [ref]$null, [ref]$kbErrors)
        if ($kbErrors.Count) { throw 'Test-InternationalKeyboard.ps1 did not parse.' }
        $kbTries = @($kbAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })
        if ($kbTries.Count -ne 1 -or $kbTries[0].CatchClauses.Count -ne 1 -or $null -eq $kbTries[0].Finally) {
            throw 'Expected one outer try/catch/finally in Test-InternationalKeyboard.ps1.'
        }
        if (@($kbTries[0].CatchClauses[0].Body.FindAll({ param($n) $n -is [Management.Automation.Language.ThrowStatementAst] }, $true)).Count -ne 0) {
            throw 'Test-InternationalKeyboard.ps1 catch block rethrows before finally.'
        }
        if ($kbTries[0].Body.Extent.Text.Contains('PASS:')) {
            throw 'Test-InternationalKeyboard.ps1 still emits PASS inside try before layout restore and session cleanup complete.'
        }
        $kbIdx = [Array]::IndexOf($kbAst.EndBlock.Statements, $kbTries[0])
        $kbPost = @($kbAst.EndBlock.Statements[($kbIdx + 1)..($kbAst.EndBlock.Statements.Count - 1)])
        if (!(($kbPost | ForEach-Object { $_.Extent.Text }) -join "`n").Contains('PASS:')) {
            throw 'Test-InternationalKeyboard.ps1 is missing its post-finally PASS statement.'
        }
        $kbHarness = [scriptblock]::Create("try { . `$bodyAction }`n" + $kbTries[0].CatchClauses[0].Extent.Text + "`nfinally " + $kbTries[0].Finally.Extent.Text + "`n" + (($kbPost | ForEach-Object { $_.Extent.Text }) -join "`n"))
        $kbBase = Join-Path $fixtureRoot 'intl-kbd-[literal]'
        [void][IO.Directory]::CreateDirectory($kbBase)
        foreach ($case in @(
            @{ Name = 'PrimaryAndCascadingCleanup'; Primary = 'PRIMARY_KB_SENTINEL'; FailRestore = 'CLEANUP_KB_RESTORE_SENTINEL'; FailReceipt = 'CLEANUP_KB_RECEIPT_SENTINEL'; FailStop = 'CLEANUP_KB_STOP_SENTINEL' },
            @{ Name = 'PrimaryOnlyCleanTeardown'; Primary = 'PRIMARY_KB_ONLY' },
            @{ Name = 'PassWithRestoreAndStopFaults'; FailRestore = 'KB_RESTORE_BOTH_SENTINEL'; FailStop = 'KB_STOP_BOTH_SENTINEL' },
            @{ Name = 'PassWithSingleRestoreFault'; FailRestore = 'KB_RESTORE_SINGLE_SENTINEL' },
            @{ Name = 'PassCleanTeardown' }
        )) {
            $caseDir = Join-Path $kbBase $case.Name
            [void][IO.Directory]::CreateDirectory($caseDir)
            $events = [Collections.Generic.List[string]]::new()
            $warnings = [Collections.Generic.List[string]]::new()
            $hostLines = [Collections.Generic.List[string]]::new()
            $primaryFailure = $null
            $session = @{ Root = $caseDir }
            $restored = $false
            $checks = 4
            $observations = [Collections.Generic.List[object]]::new()
            $failRestore = $case.FailRestore
            $failReceipt = $case.FailReceipt
            $failStop = $case.FailStop
            function Invoke-EditorTestCommand { param($Session, [string]$Command); $events.Add('restore'); if ($failRestore) { throw $failRestore }; return @{ keyboardLayoutRestored = 'True' } }
            function Stop-EditorTestSession { param($Session); $events.Add('stop'); if ($failStop) { throw $failStop } }
            function Write-Warning { param([string]$Message); $warnings.Add($Message) }
            function Write-Host { param($Object); $hostLines.Add([string]$Object) }
            function Set-Content {
                param([string]$LiteralPath, [Parameter(ValueFromPipeline)]$Value)
                begin { $items = [Collections.Generic.List[object]]::new() }
                process { $items.Add($Value) }
                end {
                    $events.Add('receipt')
                    if ($failReceipt) { throw $failReceipt }
                    Microsoft.PowerShell.Management\Set-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                }
            }
            $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
            $bodyAction = if ($primaryException) { { throw $primaryException } } else { { } }
            $caught = $null
            try { . $kbHarness } catch { $caught = $_ }
            if (($events -join ',') -cne 'restore,receipt,stop') {
                throw "Test-InternationalKeyboard $($case.Name) did not run restore,receipt,stop in order: $($events -join ',')"
            }
            $passLines = @($hostLines | Where-Object { $_ -like 'PASS:*' })
            if ($case.Name -ceq 'PrimaryAndCascadingCleanup') {
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $caught.Exception.Message -cne 'PRIMARY_KB_SENTINEL' -or $passLines.Count -ne 0) {
                    throw "Test-InternationalKeyboard lost primary ErrorRecord identity or emitted PASS: $caught"
                }
                if ($warnings.Count -ne 3) {
                    throw "Test-InternationalKeyboard did not report all 3 secondary cleanup faults separately (count=$($warnings.Count)): $($warnings -join '; ')"
                }
                foreach ($sentinel in @('CLEANUP_KB_RESTORE_SENTINEL', 'CLEANUP_KB_RECEIPT_SENTINEL', 'CLEANUP_KB_STOP_SENTINEL')) {
                    if (@($warnings | Where-Object { $_ -like "*$sentinel*" }).Count -ne 1) { throw "Test-InternationalKeyboard dropped cleanup warning '$sentinel': $($warnings -join '; ')" }
                }
            }
            elseif ($case.Name -ceq 'PrimaryOnlyCleanTeardown') {
                if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                    $warnings.Count -ne 0 -or $passLines.Count -ne 0) {
                    throw "Test-InternationalKeyboard failed primary-only preservation: $caught"
                }
            }
            elseif ($case.Name -ceq 'PassWithRestoreAndStopFaults') {
                if (!$caught -or $caught.ToString() -notlike '*KB_RESTORE_BOTH_SENTINEL*' -or
                    $caught.ToString() -notlike '*KB_STOP_BOTH_SENTINEL*' -or $passLines.Count -ne 0) {
                    throw "Test-InternationalKeyboard masked restore fault with stop fault or emitted PASS: $caught"
                }
            }
            elseif ($case.Name -ceq 'PassWithSingleRestoreFault') {
                if (!$caught -or $caught.Exception.Message -cne 'KB_RESTORE_SINGLE_SENTINEL' -or $passLines.Count -ne 0) {
                    throw "Test-InternationalKeyboard lost single restore cleanup fault or emitted PASS: $caught"
                }
            }
            else {
                if ($caught -or $passLines.Count -ne 1) {
                    throw "Test-InternationalKeyboard clean pass did not emit PASS: $caught"
                }
            }
        }
        $contractChecks.Add('Actual Test-InternationalKeyboard catch/finally preserves primary ErrorRecord, reports all cleanup faults without masking, and never publishes PASS before cleanup')
    }

    # 7. Test-EditorDragDrop.ps1 (outer cleanup/data writes/handles + inner ReleaseEscape)
    & {
        $dd = Get-DriverCleanupHarness 'scripts/Test-EditorDragDrop.ps1'
        if (@($dd.Try.Body.FindAll({ param($n) $n -is [Management.Automation.Language.ReturnStatementAst] }, $true)).Count -ne 0) {
            throw 'Test-EditorDragDrop.ps1 contains a return inside outer try that would bypass post-finally cleanup checks.'
        }
        if ($dd.Try.Body.Extent.Text.Contains('Write-Output "PASS: $($selected.Count)')) {
            throw 'Test-EditorDragDrop.ps1 still emits summary PASS inside try before finally cleanup completes.'
        }
        if (!(($dd.Post | ForEach-Object { $_.Extent.Text }) -join "`n").Contains('Write-Output $summary')) {
            throw 'Test-EditorDragDrop.ps1 is missing its post-finally PASS summary statement.'
        }
        $ddBase = Join-Path $fixtureRoot 'dragdrop-[literal]'
        [void][IO.Directory]::CreateDirectory($ddBase)
        $savedScriptVars = @{}
        foreach ($vName in @('session', 'peer', 'peerProcess', 'editorProcess', 'inputDriver', 'checks', 'reports', 'caseIds', 'utf8', 'activeCase')) {
            $existingVar = Get-Variable -Name $vName -Scope Script -ErrorAction Ignore
            $savedScriptVars[$vName] = if ($existingVar) { @{ Exists = $true; Value = $existingVar.Value } } else { @{ Exists = $false; Value = $null } }
        }
        try {
            foreach ($case in @(
                @{ Name = 'PrimaryAndCascadingCleanup'; Primary = 'PRIMARY_DRAG_SENTINEL'; FailFailureTrace = 'TRACE_DRAG_FAILURE_SENTINEL'; FailEscTrace = 'CLEANUP_DRAG_TRACE_ESC'; FailReleaseInput = 'CLEANUP_DRAG_RELEASE_INPUT'; FailReleaseKeys = 'CLEANUP_DRAG_RELEASE_KEYS'; FailGate = 'CLEANUP_DRAG_GATE'; FailStopPeer = 'CLEANUP_DRAG_STOP_PEER'; FailPeerDispose = 'CLEANUP_DRAG_PEER_DISPOSE'; FailDriverDispose = 'CLEANUP_DRAG_DRIVER_DISPOSE'; FailResults = 'CLEANUP_DRAG_RESULTS'; FailSession = 'CLEANUP_DRAG_SESSION'; BlockCleanupFile = $true; FailEditorDispose = 'CLEANUP_DRAG_EDITOR_DISPOSE' },
                @{ Name = 'PrimaryOnlyCleanTeardown'; Primary = 'PRIMARY_DRAG_ONLY' },
                @{ Name = 'PassWithResultsWriteFault'; FailResults = 'RESULTS_ONLY_DRAG_SENTINEL' },
                @{ Name = 'PassWithCleanupErrorsFileFault'; BlockCleanupFile = $true },
                @{ Name = 'PassWithPeerAndEditorDisposeFaults'; FailPeerDispose = 'PEER_DISPOSE_ONLY_DRAG_SENTINEL'; FailEditorDispose = 'EDITOR_DISPOSE_ONLY_DRAG_SENTINEL' },
                @{ Name = 'PassCleanTeardown' }
            )) {
                & {
                    $caseDir = Join-Path $ddBase $case.Name
                    $peerDir = Join-Path $caseDir 'peer'
                    [void][IO.Directory]::CreateDirectory($peerDir)
                    if ($case.BlockCleanupFile) {
                        [void][IO.Directory]::CreateDirectory((Join-Path $caseDir 'drag-cleanup-errors.txt'))
                    }
                    $events = [Collections.Generic.List[string]]::new()
                    $warnings = [Collections.Generic.List[string]]::new()
                    $emitted = [Collections.Generic.List[object]]::new()
                    $failure = $null
                    $summary = $null
                    $cleanupErrors = [Collections.Generic.List[string]]::new()
                    $Platform = 'ARM64'
                    $matrix = @(@{ Name = 'case-1' })
                    $selected = @(@{ Name = 'case-1' })
                    $script:checks = 4
                    $script:reports = [Collections.Generic.List[object]]::new()
                    $script:reports.Add([ordered]@{ name = 'case-1'; status = 'PASS' })
                    $script:caseIds = [Collections.Generic.List[string]]::new()
                    $script:caseIds.Add('case-a')
                    $script:utf8 = [Text.UTF8Encoding]::new($false)
                    $script:session = @{ Root = $caseDir; ProcessId = 101 }
                    $script:peer = @{ Channel = $peerDir; ProcessId = 202 }
                    $script:peerProcess = [pscustomobject]@{ Events = $events; Fail = $case.FailPeerDispose }
                    $script:peerProcess | Add-Member ScriptMethod Dispose {
                        $this.Events.Add('peer-dispose')
                        if ($this.Fail) { throw [InvalidOperationException]::new($this.Fail) }
                    }
                    $script:editorProcess = [pscustomobject]@{ Events = $events; Fail = $case.FailEditorDispose }
                    $script:editorProcess | Add-Member ScriptMethod Dispose {
                        $this.Events.Add('editor-dispose')
                        if ($this.Fail) { throw [InvalidOperationException]::new($this.Fail) }
                    }
                    $script:inputDriver = [pscustomobject]@{
                        HasMousePress = [bool]$case.FailEscTrace
                        SourceProcessId = [uint32]101
                        Events = $events
                        FailReleaseInput = $case.FailReleaseInput
                        FailReleaseKeys = $case.FailReleaseKeys
                        FailDispose = $case.FailDriverDispose
                    }
                    $script:inputDriver | Add-Member ScriptMethod Activate { param($ProcId); $this.Events.Add('activate'); throw 'ACTIVATE_UNAVAILABLE_SENTINEL' }
                    $script:inputDriver | Add-Member ScriptMethod Escape { $this.Events.Add('escape') }
                    $script:inputDriver | Add-Member ScriptMethod ReleaseOwnedInput {
                        param($ExitedSource)
                        $this.Events.Add('release-input')
                        if ($this.FailReleaseInput) { throw [InvalidOperationException]::new($this.FailReleaseInput) }
                    }
                    $script:inputDriver | Add-Member ScriptMethod ReleaseOwnedKeys {
                        $this.Events.Add('release-keys')
                        if ($this.FailReleaseKeys) { throw [InvalidOperationException]::new($this.FailReleaseKeys) }
                    }
                    $script:inputDriver | Add-Member ScriptMethod Dispose {
                        $this.Events.Add('driver-dispose')
                        if ($this.FailDispose) { throw [InvalidOperationException]::new($this.FailDispose) }
                    }
                    $failFailureTrace = $case.FailFailureTrace
                    $failEscTrace = $case.FailEscTrace
                    $failGate = $case.FailGate
                    $failStopPeer = $case.FailStopPeer
                    $failResults = $case.FailResults
                    $failSession = $case.FailSession
                    function Write-DragTrace {
                        param([string]$Event, $Data)
                        $events.Add("trace-$Event")
                        if ($Event -ceq 'failure' -and $failFailureTrace) { throw $failFailureTrace }
                        if ($Event -ceq 'cleanup-escape-unavailable' -and $failEscTrace) { throw $failEscTrace }
                    }
                    function Stop-PressedDragSource { $events.Add('stop-pressed'); return $script:editorProcess }
                    function Write-Atomic {
                        param([string]$Path, [string]$Value)
                        $events.Add('gate-' + ([IO.Path]::GetFileName($Path)))
                        if ($failGate) { throw ($failGate + '-' + [IO.Path]::GetFileName($Path)) }
                        [IO.File]::WriteAllText($Path, $Value, $script:utf8)
                    }
                    function Stop-OwnedPeer { $events.Add('stop-peer'); if ($failStopPeer) { throw $failStopPeer } }
                    function Stop-EditorTestSession { param($Session); $events.Add('session-stop'); if ($failSession) { throw $failSession } }
                    function Write-Warning { param([string]$Message); $warnings.Add($Message) }
                    function Set-Content {
                        param([string]$LiteralPath, [string]$Encoding, [Parameter(ValueFromPipeline)]$Value)
                        begin { $items = [Collections.Generic.List[object]]::new() }
                        process { $items.Add($Value) }
                        end {
                            $events.Add('results-write')
                            if ($failResults) { throw $failResults }
                            Microsoft.PowerShell.Management\Set-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                        }
                    }
                    $expectedSummary = "PASS: 1/1 cross-process matrix cases selected, 4 assertions. Evidence: $caseDir"
                    $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
                    $bodyAction = if ($primaryException) { { throw $primaryException } } else { { $summary = $expectedSummary } }
                    $caught = $null
                    try { . $dd.Harness | ForEach-Object { $emitted.Add($_) } } catch { $caught = $_ }
                    foreach ($requiredStep in @('release-input', 'release-keys', 'gate-case-a.release-data', 'gate-case-a.release-drop', 'stop-peer', 'peer-dispose', 'driver-dispose', 'results-write', 'session-stop', 'editor-dispose')) {
                        if ($events -notcontains $requiredStep) {
                            throw "Test-EditorDragDrop $($case.Name) skipped cleanup step '$requiredStep' (observed: $($events -join ','))."
                        }
                    }
                    if ($case.Name -ceq 'PrimaryAndCascadingCleanup') {
                        if ($events -notcontains 'trace-failure' -or $events -notcontains 'stop-pressed') {
                            throw "Test-EditorDragDrop $($case.Name) did not exercise guarded failure trace and pressed-source recovery: $($events -join ',')"
                        }
                        if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                            $caught.Exception.Message -cne 'PRIMARY_DRAG_SENTINEL' -or $emitted.Count -ne 0) {
                            throw "Test-EditorDragDrop lost primary ErrorRecord identity or emitted PASS: $caught"
                        }
                        foreach ($sentinel in @('TRACE_DRAG_FAILURE_SENTINEL', 'CLEANUP_DRAG_TRACE_ESC', 'CLEANUP_DRAG_RELEASE_INPUT', 'CLEANUP_DRAG_RELEASE_KEYS', 'CLEANUP_DRAG_GATE-case-a.release-data', 'CLEANUP_DRAG_GATE-case-a.release-drop', 'CLEANUP_DRAG_STOP_PEER', 'CLEANUP_DRAG_PEER_DISPOSE', 'CLEANUP_DRAG_DRIVER_DISPOSE', 'CLEANUP_DRAG_RESULTS', 'CLEANUP_DRAG_SESSION', 'CLEANUP_DRAG_EDITOR_DISPOSE')) {
                            if (@($warnings | Where-Object { $_ -like "*$sentinel*" }).Count -ne 1) {
                                throw "Test-EditorDragDrop dropped secondary warning '$sentinel': $($warnings -join '; ')"
                            }
                        }
                        if ($warnings.Count -ne 13) {
                            throw "Test-EditorDragDrop did not emit every secondary fault separately (expected 13, got $($warnings.Count)): $($warnings -join '; ')"
                        }
                    }
                    elseif ($case.Name -ceq 'PrimaryOnlyCleanTeardown') {
                        if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                            $warnings.Count -ne 0 -or $emitted.Count -ne 0 -or
                            ![IO.File]::Exists((Join-Path $caseDir 'drag-results.json')) -or
                            ![IO.File]::Exists((Join-Path $caseDir 'drag-cleanup-errors.txt'))) {
                            throw "Test-EditorDragDrop failed primary-only clean teardown: $caught | warnings=$($warnings -join '; ')"
                        }
                    }
                    elseif ($case.Name -ceq 'PassWithResultsWriteFault') {
                        if (!$caught -or $caught.ToString() -notlike '*RESULTS_ONLY_DRAG_SENTINEL*' -or $emitted.Count -ne 0) {
                            throw "Test-EditorDragDrop emitted PASS or suppressed results write fault: $caught | emitted=$($emitted -join '|')"
                        }
                    }
                    elseif ($case.Name -ceq 'PassWithCleanupErrorsFileFault') {
                        if (!$caught -or $caught.ToString() -notlike '*Drag cleanup failed:*drag-cleanup-errors.txt*' -or $emitted.Count -ne 0) {
                            throw "Test-EditorDragDrop emitted PASS or suppressed drag-cleanup-errors.txt write fault: $caught | emitted=$($emitted -join '|')"
                        }
                    }
                    elseif ($case.Name -ceq 'PassWithPeerAndEditorDisposeFaults') {
                        if (!$caught -or $caught.ToString() -notlike '*PEER_DISPOSE_ONLY_DRAG_SENTINEL*' -or
                            $caught.ToString() -notlike '*EDITOR_DISPOSE_ONLY_DRAG_SENTINEL*' -or $emitted.Count -ne 0) {
                            throw "Test-EditorDragDrop emitted PASS or dropped handle dispose faults: $caught | emitted=$($emitted -join '|')"
                        }
                    }
                    else {
                        if ($caught -or $emitted.Count -ne 1 -or $emitted[0] -cne $expectedSummary -or
                            ![IO.File]::Exists((Join-Path $caseDir 'drag-results.json')) -or
                            ![IO.File]::Exists((Join-Path $caseDir 'drag-cleanup-errors.txt'))) {
                            throw "Test-EditorDragDrop clean pass failed or missed summary/evidence: $caught | emitted=$($emitted -join '|')"
                        }
                    }
                }
            }
            # Inner ReleaseEscape finally in Start-RealDrag
            $dragEscapeTries = @($dd.Ast.FindAll({
                param($n)
                $n -is [Management.Automation.Language.TryStatementAst] -and
                $n.Finally -and $n.Finally.Extent.Text.Contains('$script:inputDriver.ReleaseEscape()')
            }, $true))
            if ($dragEscapeTries.Count -ne 1 -or $dragEscapeTries[0].CatchClauses.Count -ne 1) {
                throw "Expected 1 guarded inner ReleaseEscape try/catch/finally block in Test-EditorDragDrop.ps1; found $($dragEscapeTries.Count)."
            }
            & {
                $innerTry = $dragEscapeTries[0]
                $innerBlock = [scriptblock]::Create("`$escapeFailed = `$false`ntry { . `$innerAction }`n" + $innerTry.CatchClauses[0].Extent.Text + "`nfinally " + $innerTry.Finally.Extent.Text)
                $innerWarnings = [Collections.Generic.List[string]]::new()
                $innerPrimary = [InvalidOperationException]::new('INNER_DRAG_ESCAPE_PRIMARY')
                $script:inputDriver = [pscustomobject]@{ FailEscape = $true; ReleaseCalls = 0 }
                $script:inputDriver | Add-Member ScriptMethod ReleaseEscape {
                    $this.ReleaseCalls++
                    if ($this.FailEscape) { throw [InvalidOperationException]::new('INNER_DRAG_ESCAPE_CLEANUP') }
                }
                function Write-Warning { param([string]$Message); $innerWarnings.Add($Message) }
                $innerAction = { throw $innerPrimary }
                $innerCaught = $null
                try { . $innerBlock } catch { $innerCaught = $_ }
                if (!$innerCaught -or ![object]::ReferenceEquals($innerCaught.Exception, $innerPrimary) -or
                    $innerWarnings.Count -ne 1 -or $innerWarnings[0] -notlike '*INNER_DRAG_ESCAPE_CLEANUP*' -or
                    $script:inputDriver.ReleaseCalls -ne 1) {
                    throw "Test-EditorDragDrop inner ReleaseEscape masked primary failure: $innerCaught | warnings=$($innerWarnings -join '; ')"
                }
                $innerWarnings.Clear()
                $innerAction = { }
                $innerPassCaught = $null
                try { . $innerBlock } catch { $innerPassCaught = $_ }
                if (!$innerPassCaught -or $innerPassCaught.Exception.GetBaseException().Message -cne 'INNER_DRAG_ESCAPE_CLEANUP' -or $innerWarnings.Count -ne 0) {
                    throw "Test-EditorDragDrop inner ReleaseEscape suppressed pass-mode cleanup failure: $innerPassCaught"
                }
                $script:inputDriver.FailEscape = $false
                $innerCleanCaught = $null
                try { . $innerBlock } catch { $innerCleanCaught = $_ }
                if ($innerCleanCaught -or $script:inputDriver.ReleaseCalls -ne 3 -or $innerWarnings.Count -ne 0) {
                    throw "Test-EditorDragDrop inner ReleaseEscape clean pass failed: $innerCleanCaught"
                }
            }
            # Wait-DragEvent timeout diagnostic trace guard (blocked drag-driver.jsonl and missing peer channel)
            & {
                $traceFn = $dd.Ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Write-DragTrace' }, $false)
                $eventPathFn = $dd.Ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Event-Path' }, $false)
                $waitDragFn = $dd.Ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Wait-DragEvent' }, $false)
                if (!$traceFn -or !$eventPathFn -or !$waitDragFn) { throw 'Missing Write-DragTrace, Event-Path, or Wait-DragEvent in Test-EditorDragDrop.ps1.' }
                . ([scriptblock]::Create($traceFn.Extent.Text))
                . ([scriptblock]::Create($eventPathFn.Extent.Text))
                . ([scriptblock]::Create($waitDragFn.Extent.Text))
                foreach ($wCase in @('BlockedTraceFile', 'MissingPeerChannel', 'CleanTimeout')) {
                    & {
                        $wRoot = Join-Path $ddBase "wait-drag-$wCase"
                        $wEditor = Join-Path $wRoot 'editor'
                        $wPeer = Join-Path $wRoot 'peer'
                        [void][IO.Directory]::CreateDirectory($wEditor)
                        if ($wCase -ne 'MissingPeerChannel') { [void][IO.Directory]::CreateDirectory($wPeer) }
                        if ($wCase -ceq 'BlockedTraceFile') { [void][IO.Directory]::CreateDirectory((Join-Path $wRoot 'drag-driver.jsonl')) }
                        $script:utf8 = [Text.UTF8Encoding]::new($false)
                        $script:activeCase = "case-$wCase"
                        $script:session = @{ Root = $wRoot; Channel = $wEditor }
                        $script:peer = @{ Channel = $(if ($wCase -ceq 'MissingPeerChannel') { Join-Path $wRoot 'missing-peer-channel' } else { $wPeer }) }
                        $wWarnings = [Collections.Generic.List[string]]::new()
                        function Assert-DragAlive { }
                        function Start-Sleep { param([int]$Milliseconds); throw 'UNEXPECTED sleep during zero-budget Wait-DragEvent timeout test.' }
                        function Write-Warning { param([string]$Message); $wWarnings.Add($Message) }
                        $side = if ($wCase -ceq 'MissingPeerChannel') { 'editor' } else { 'peer' }
                        $wCaught = $null
                        try { Wait-DragEvent $side 'missing-event' -TimeoutSeconds 0 | Out-Null } catch { $wCaught = $_ }
                        $expectedMsg = "*Real $side event 'missing-event' was not observed*"
                        if (!$wCaught -or $wCaught.ToString() -notlike $expectedMsg) {
                            throw "Test-EditorDragDrop Wait-DragEvent ($wCase) masked primary timeout error: $wCaught"
                        }
                        if ($wCase -ceq 'BlockedTraceFile') {
                            if ($wWarnings.Count -ne 1 -or $wWarnings[0] -notlike '*Could not write event-timeout trace*' -or $wWarnings[0] -notlike '*drag-driver.jsonl*') {
                                throw "Test-EditorDragDrop Wait-DragEvent ($wCase) dropped blocked drag-driver.jsonl trace warning: $($wWarnings -join '; ')"
                            }
                        }
                        elseif ($wCase -ceq 'MissingPeerChannel') {
                            if ($wWarnings.Count -ne 1 -or $wWarnings[0] -notlike '*Could not write event-timeout trace*' -or $wWarnings[0] -notlike '*missing-peer-channel*') {
                                throw "Test-EditorDragDrop Wait-DragEvent ($wCase) dropped missing peer channel trace warning: $($wWarnings -join '; ')"
                            }
                        }
                        else {
                            $tracePath = Join-Path $wRoot 'drag-driver.jsonl'
                            if ($wWarnings.Count -ne 0 -or ![IO.File]::Exists($tracePath) -or ![IO.File]::ReadAllText($tracePath).Contains('"event-timeout"')) {
                                throw "Test-EditorDragDrop Wait-DragEvent ($wCase) failed clean timeout trace write: warnings=$($wWarnings -join '; ')"
                            }
                        }
                    }
                }
            }
        }
        finally {
            foreach ($vName in $savedScriptVars.Keys) {
                if ($savedScriptVars[$vName].Exists) { Set-Variable -Name $vName -Scope Script -Value $savedScriptVars[$vName].Value }
                else { Remove-Variable -Name $vName -Scope Script -ErrorAction Ignore }
            }
        }
        $contractChecks.Add('Actual Test-EditorDragDrop outer cleanup/data-writes/handles, inner ReleaseEscape, and Wait-DragEvent timeout trace preserve primary ErrorRecord, run all teardown steps, and never publish PASS before cleanup')
    }

    # 8. Test-EditorDpi.ps1 (normal + PreflightOnly PASS ordering + scale/settings/session cleanup)
    & {
        $dpi = Get-DriverCleanupHarness 'scripts/Test-EditorDpi.ps1'
        if (@($dpi.Try.Body.FindAll({ param($n) $n -is [Management.Automation.Language.ReturnStatementAst] }, $true)).Count -ne 0) {
            throw 'Test-EditorDpi.ps1 contains a return inside outer try that would bypass post-finally cleanup checks.'
        }
        if ($dpi.Try.Body.Extent.Text.Contains('Write-Output "PASS: Windows offers standard display scaling') -or
            $dpi.Try.Body.Extent.Text.Contains('Write-Output "PASS: $script:checks DPI checks')) {
            throw 'Test-EditorDpi.ps1 still emits PreflightOnly or final summary PASS inside try before finally restoration/cleanup completes.'
        }
        if (!(($dpi.Post | ForEach-Object { $_.Extent.Text }) -join "`n").Contains('Write-Output $summary')) {
            throw 'Test-EditorDpi.ps1 is missing its post-finally PASS summary statement.'
        }
        $dpiBase = Join-Path $fixtureRoot 'dpi-[literal]'
        [void][IO.Directory]::CreateDirectory($dpiBase)
        $savedDpiVars = @{}
        foreach ($vName in @('checks', 'observations')) {
            $existingVar = Get-Variable -Name $vName -Scope Script -ErrorAction Ignore
            $savedDpiVars[$vName] = if ($existingVar) { @{ Exists = $true; Value = $existingVar.Value } } else { @{ Exists = $false; Value = $null } }
        }
        try {
            foreach ($case in @(
                @{ Name = 'PrimaryAndCascadingCleanup'; Primary = 'PRIMARY_DPI_SENTINEL'; RestoreNeeded = $true; HasSession = $true; FailScale = 'CLEANUP_DPI_SCALE_SENTINEL'; FailSettings = 'CLEANUP_DPI_SETTINGS_SENTINEL'; FailObs = 'CLEANUP_DPI_OBS_SENTINEL'; FailSession = 'CLEANUP_DPI_SESSION_SENTINEL' },
                @{ Name = 'PrimaryOnlyCleanTeardown'; Primary = 'PRIMARY_DPI_ONLY'; RestoreNeeded = $true; HasSession = $true },
                @{ Name = 'PassNormalWithScaleRestoreFault'; RestoreNeeded = $true; HasSession = $true; FailScale = 'SCALE_ONLY_DPI_SENTINEL'; Summary = 'PASS: 12 DPI checks. CurrentScaleOnly=False.' },
                @{ Name = 'PassPreflightWithSettingsCloseFault'; RestoreNeeded = $false; HasSession = $false; FailSettings = 'PREFLIGHT_CLOSE_DPI_SENTINEL'; Summary = 'PASS: Windows offers standard display scaling; original=125%. No setting changed.' },
                @{ Name = 'PassPreflightCleanTeardown'; RestoreNeeded = $false; HasSession = $false; Summary = 'PASS: Windows offers standard display scaling; original=125%. No setting changed.' },
                @{ Name = 'PassNormalCleanTeardown'; RestoreNeeded = $true; HasSession = $true; Summary = 'PASS: 12 DPI checks. CurrentScaleOnly=False.' }
            )) {
                & {
                    $caseDir = Join-Path $dpiBase $case.Name
                    [void][IO.Directory]::CreateDirectory($caseDir)
                    $events = [Collections.Generic.List[string]]::new()
                    $warnings = [Collections.Generic.List[string]]::new()
                    $emitted = [Collections.Generic.List[object]]::new()
                    $failure = $null
                    $summary = $null
                    $cleanupErrors = [Collections.Generic.List[string]]::new()
                    $restoreNeeded = [bool]$case.RestoreNeeded
                    $settings = @{ Original = 125 }
                    $session = if ($case.HasSession) { @{ Root = $caseDir } } else { $null }
                    $script:checks = 12
                    $script:observations = [Collections.Generic.List[object]]::new()
                    $script:observations.Add([ordered]@{ Label = 'inert'; State = @{ panes = '1' } })
                    $displayRecord = [ordered]@{ CurrentScaleOnly = $false; OriginalPercent = 125; LastRequestedPercent = 150; Restoration = 'Pending' }
                    $failScale = $case.FailScale
                    $failSettings = $case.FailSettings
                    $failObs = $case.FailObs
                    $failSession = $case.FailSession
                    function Assert-Dpi { param([bool]$Condition, [string]$Message); if (!$Condition) { throw $Message }; $script:checks++ }
                    function Set-DisplayScalePercent { param($Settings, $Percent); $events.Add('scale-restore'); if ($failScale) { throw $failScale } }
                    function Get-DisplayScalePercent { param($Settings); return 125 }
                    function Close-DisplayScaleSettings { param($Settings); $events.Add('settings-close'); if ($failSettings) { throw $failSettings } }
                    function Stop-EditorTestSession { param($Session); $events.Add('session-stop'); if ($failSession) { throw $failSession } }
                    function Write-Warning { param([string]$Message); $warnings.Add($Message) }
                    function Set-Content {
                        param([string]$LiteralPath, [string]$Encoding, [Parameter(ValueFromPipeline)]$Value)
                        begin { $items = [Collections.Generic.List[object]]::new() }
                        process { $items.Add($Value) }
                        end {
                            if ($LiteralPath -like '*dpi-observations.json') {
                                $events.Add('obs-write')
                                if ($failObs) { throw $failObs }
                            }
                            elseif ($LiteralPath -like '*display-settings.json') {
                                $events.Add('display-record-write')
                            }
                            Microsoft.PowerShell.Management\Set-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                        }
                    }
                    $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
                    $caseSummary = $case.Summary
                    $bodyAction = if ($primaryException) { { throw $primaryException } } else { { $summary = $caseSummary } }
                    $caught = $null
                    try { . $dpi.Harness | ForEach-Object { $emitted.Add($_) } } catch { $caught = $_ }
                    if ($case.HasSession) {
                        foreach ($requiredStep in @('scale-restore', 'settings-close', 'obs-write', 'session-stop')) {
                            if ($events -notcontains $requiredStep) {
                                throw "Test-EditorDpi $($case.Name) skipped cleanup step '$requiredStep' (observed: $($events -join ','))."
                            }
                        }
                    }
                    else {
                        if ($events -notcontains 'settings-close') {
                            throw "Test-EditorDpi $($case.Name) skipped Close-DisplayScaleSettings."
                        }
                    }
                    if ($case.Name -ceq 'PrimaryAndCascadingCleanup') {
                        if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                            $caught.Exception.Message -cne 'PRIMARY_DPI_SENTINEL' -or $emitted.Count -ne 0) {
                            throw "Test-EditorDpi destroyed primary ErrorRecord identity or emitted PASS: $caught"
                        }
                        if ($warnings.Count -ne 4) {
                            throw "Test-EditorDpi did not report all 4 secondary cleanup faults separately (count=$($warnings.Count)): $($warnings -join '; ')"
                        }
                        foreach ($sentinel in @('CLEANUP_DPI_SCALE_SENTINEL', 'CLEANUP_DPI_SETTINGS_SENTINEL', 'CLEANUP_DPI_OBS_SENTINEL', 'CLEANUP_DPI_SESSION_SENTINEL')) {
                            if (@($warnings | Where-Object { $_ -like "*$sentinel*" }).Count -ne 1) {
                                throw "Test-EditorDpi dropped secondary cleanup warning '$sentinel': $($warnings -join '; ')"
                            }
                        }
                    }
                    elseif ($case.Name -ceq 'PrimaryOnlyCleanTeardown') {
                        if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                            $warnings.Count -ne 0 -or $emitted.Count -ne 0 -or
                            $displayRecord.Restoration -cne 'Verified' -or
                            ![IO.File]::Exists((Join-Path $caseDir 'dpi-observations.json'))) {
                            throw "Test-EditorDpi failed primary-only clean teardown: $caught"
                        }
                    }
                    elseif ($case.Name -ceq 'PassNormalWithScaleRestoreFault') {
                        if (!$caught -or $caught.ToString() -notlike '*SCALE_ONLY_DPI_SENTINEL*' -or $emitted.Count -ne 0) {
                            throw "Test-EditorDpi emitted PASS over scale restoration failure: $caught | emitted=$($emitted -join '|')"
                        }
                    }
                    elseif ($case.Name -ceq 'PassPreflightWithSettingsCloseFault') {
                        if (!$caught -or $caught.ToString() -notlike '*PREFLIGHT_CLOSE_DPI_SENTINEL*' -or $emitted.Count -ne 0) {
                            throw "Test-EditorDpi emitted PreflightOnly PASS over Settings close failure: $caught | emitted=$($emitted -join '|')"
                        }
                    }
                    else {
                        if ($caught -or $emitted.Count -ne 1 -or $emitted[0] -cne $case.Summary) {
                            throw "Test-EditorDpi $($case.Name) did not emit post-finally PASS summary: $caught | emitted=$($emitted -join '|')"
                        }
                    }
                }
            }
            # Wait-Dpi timeout diagnostic write (dpi-timeout.json) fault isolation
            & {
                $waitDpiFn = $dpi.Ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Wait-Dpi' }, $false)
                if (!$waitDpiFn) { throw 'Missing Wait-Dpi in Test-EditorDpi.ps1.' }
                $waitDpiZero = $waitDpiFn.Extent.Text.Replace('[DateTime]::UtcNow.AddSeconds(10)', '[DateTime]::UtcNow.AddSeconds(0)')
                if ($waitDpiZero -ceq $waitDpiFn.Extent.Text) { throw 'Wait-Dpi deadline boundary was not found.' }
                . ([scriptblock]::Create($waitDpiZero))
                foreach ($wdCase in @('BlockedTimeoutJson', 'CleanTimeoutJson')) {
                    & {
                        $wdDir = Join-Path $dpiBase "wait-dpi-$wdCase"
                        [void][IO.Directory]::CreateDirectory($wdDir)
                        $timeoutFile = Join-Path $wdDir 'dpi-timeout.json'
                        if ($wdCase -ceq 'BlockedTimeoutJson') {
                            [IO.File]::WriteAllText($timeoutFile, 'readonly-blocker')
                            [IO.File]::SetAttributes($timeoutFile, [IO.FileAttributes]::ReadOnly)
                        }
                        $session = @{ Root = $wdDir }
                        $wdWarnings = [Collections.Generic.List[string]]::new()
                        function Invoke-EditorTestCommand { param($Session, [string]$Command); return @{ panes = '1'; windowsScale = '1.0' } }
                        function Test-DpiReady { param($State, $Before, [double]$Scale); return $false }
                        function Start-Sleep { param([int]$Milliseconds) }
                        function Write-Warning { param([string]$Message); $wdWarnings.Add($Message) }
                        $wdCaught = $null
                        try {
                            try { Wait-Dpi 1.5 @{ panes = '1'; windowsScale = '1.0' } | Out-Null } catch { $wdCaught = $_ }
                        }
                        finally {
                            if ([IO.File]::Exists($timeoutFile)) { [IO.File]::SetAttributes($timeoutFile, [IO.FileAttributes]::Normal) }
                        }
                        if (!$wdCaught -or $wdCaught.ToString() -notlike '*did not converge to scale 1.5.*') {
                            throw "Test-EditorDpi Wait-Dpi ($wdCase) masked primary convergence timeout: $wdCaught"
                        }
                        if ($wdCase -ceq 'BlockedTimeoutJson') {
                            if ($wdWarnings.Count -ne 1 -or $wdWarnings[0] -notlike '*Could not write dpi-timeout.json*' -or $wdWarnings[0] -notlike '*dpi-timeout.json*') {
                                throw "Test-EditorDpi Wait-Dpi ($wdCase) dropped dpi-timeout.json warning: $($wdWarnings -join '; ')"
                            }
                        }
                        else {
                            if ($wdWarnings.Count -ne 0 -or ![IO.File]::Exists($timeoutFile)) {
                                throw "Test-EditorDpi Wait-Dpi ($wdCase) failed clean dpi-timeout.json write: warnings=$($wdWarnings -join '; ')"
                            }
                        }
                    }
                }
            }
        }
        finally {
            foreach ($vName in $savedDpiVars.Keys) {
                if ($savedDpiVars[$vName].Exists) { Set-Variable -Name $vName -Scope Script -Value $savedDpiVars[$vName].Value }
                else { Remove-Variable -Name $vName -Scope Script -ErrorAction Ignore }
            }
        }
        $contractChecks.Add('Actual Test-EditorDpi preserves primary ErrorRecord identity, isolates Wait-Dpi timeout trace writes, warns every secondary fault, and emits normal/PreflightOnly PASS only after restoration and cleanup')
    }

    # 9. EditorTestSession.ps1 (Start-EditorTestSession startup failure + Stop-EditorTestSession cleanup fault)
    & {
        $etsErrors = $null
        $etsAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/EditorTestSession.ps1'), [ref]$null, [ref]$etsErrors)
        if ($etsErrors.Count) { throw 'EditorTestSession.ps1 has parse errors.' }
        $startFn = $etsAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Start-EditorTestSession' }, $false)
        if (!$startFn) { throw 'Start-EditorTestSession not found in EditorTestSession.ps1.' }
        $etsBase = Join-Path $fixtureRoot 'start-editor-session-[literal]'
        [void][IO.Directory]::CreateDirectory($etsBase)
        foreach ($case in @(
            @{ Name = 'PrimaryAndCleanupFault'; Primary = 'PRIMARY_START_SESSION_SENTINEL'; FailStop = 'CLEANUP_STOP_SESSION_SENTINEL' },
            @{ Name = 'PrimaryOnlyCleanTeardown'; Primary = 'PRIMARY_START_SESSION_ONLY' },
            @{ Name = 'CleanPass' }
        )) {
            & {
                . ([scriptblock]::Create($startFn.Extent.Text))
                $caseRoot = Join-Path $etsBase $case.Name
                $channelDir = Join-Path $caseRoot 'InteractiveTests\run-1'
                [void][IO.Directory]::CreateDirectory($channelDir)
                if (!$case.Primary) { [IO.File]::WriteAllText((Join-Path $channelDir 'ready.txt'), 'ready') }
                $stopCalls = 0
                $warnings = [Collections.Generic.List[string]]::new()
                $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
                $failStop = $case.FailStop
                function Start-IsolatedTestPackage {
                    param($Platform, $Configuration, $SourceLayout)
                    return @{ RunId = 'run-1'; Root = $caseRoot; RunRoot = $caseRoot; Layout = $caseRoot }
                }
                function Start-IsolatedTestProcess {
                    param($Session, $Argument)
                    if ($primaryException) { throw $primaryException }
                    return @{ Id = 42; StartTicks = 12345L }
                }
                function Assert-EditorTestAlive { param($Session) }
                function Stop-EditorTestSession {
                    param($Session)
                    $script:etsStopCalls++
                    if ($failStop) { throw $failStop }
                }
                function Write-Warning { param([string]$Message); $warnings.Add($Message) }
                $existingStopCalls = Get-Variable -Name etsStopCalls -Scope Script -ErrorAction Ignore
                $savedStopCalls = if ($existingStopCalls) { @{ Exists = $true; Value = $existingStopCalls.Value } } else { @{ Exists = $false; Value = $null } }
                $script:etsStopCalls = 0
                try {
                    $caught = $null
                    $returned = $null
                    try { $returned = Start-EditorTestSession -Platform 'ARM64' -TimeoutSeconds 1 } catch { $caught = $_ }
                    if ($case.Name -ceq 'PrimaryAndCleanupFault') {
                        if ($script:etsStopCalls -ne 1 -or !$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                            $caught.Exception.Message -cne 'PRIMARY_START_SESSION_SENTINEL' -or
                            $warnings.Count -ne 1 -or $warnings[0] -notlike '*CLEANUP_STOP_SESSION_SENTINEL*') {
                            throw "Start-EditorTestSession lost primary ErrorRecord or cleanup warning: $caught | warnings=$($warnings -join '; ')"
                        }
                    }
                    elseif ($case.Name -ceq 'PrimaryOnlyCleanTeardown') {
                        if ($script:etsStopCalls -ne 1 -or !$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                            $warnings.Count -ne 0) {
                            throw "Start-EditorTestSession failed primary-only preservation: $caught"
                        }
                    }
                    else {
                        if ($caught -or $script:etsStopCalls -ne 0 -or !$returned -or $returned.ProcessId -ne 42 -or $warnings.Count -ne 0) {
                            throw "Start-EditorTestSession clean pass failed: $caught"
                        }
                    }
                }
                finally {
                    if ($savedStopCalls.Exists) { $script:etsStopCalls = $savedStopCalls.Value }
                    else { Remove-Variable -Name etsStopCalls -Scope Script -ErrorAction Ignore }
                }
            }
        }
        $contractChecks.Add('Actual Start-EditorTestSession preserves primary ErrorRecord identity and warns on Stop-EditorTestSession cleanup failure')
    }

    # 10. Build-CI.ps1 (PATH restore + results.json and GITHUB_STEP_SUMMARY independent report writes)
    & {
        $ciHarness = Get-DriverCleanupHarness 'scripts/Build-CI.ps1'
        if (@($ciHarness.Try.Body.FindAll({ param($n) $n -is [Management.Automation.Language.ReturnStatementAst] }, $true)).Count -ne 0) {
            throw 'Build-CI.ps1 contains a return inside outer try that would bypass post-finally error propagation.'
        }
        $ciBase = Join-Path $fixtureRoot 'build-ci-[literal]'
        [void][IO.Directory]::CreateDirectory($ciBase)
        $savedPath = $env:PATH
        $savedSummary = $env:GITHUB_STEP_SUMMARY
        try {
            foreach ($case in @(
                @{ Name = 'PrimaryAndBothReportFaults'; Primary = 'PRIMARY_CI_BUILD_SENTINEL'; FailResults = 'CLEANUP_CI_RESULTS_SENTINEL'; FailSummary = 'CLEANUP_CI_SUMMARY_SENTINEL' },
                @{ Name = 'PrimaryOnlyCleanReports'; Primary = 'PRIMARY_CI_BUILD_ONLY' },
                @{ Name = 'PassWithResultsWriteFault'; FailResults = 'RESULTS_ONLY_CI_SENTINEL' },
                @{ Name = 'PassWithSummaryWriteFault'; FailSummary = 'SUMMARY_ONLY_CI_SENTINEL' },
                @{ Name = 'PassCleanReports' }
            )) {
                & {
                    $caseDir = Join-Path $ciBase $case.Name
                    [void][IO.Directory]::CreateDirectory($caseDir)
                    $summaryFile = Join-Path $caseDir 'step-summary.md'
                    $priorPath = $savedPath
                    $env:PATH = $savedPath
                    $env:GITHUB_STEP_SUMMARY = $summaryFile
                    $Platform = 'x64'
                    $runRoot = $caseDir
                    $report = [ordered]@{ Platform = $Platform; Configuration = 'Production'; Status = 'RUNNING'; Error = $null; Packages = @() }
                    $primaryFailure = $null
                    $cleanupErrors = [Collections.Generic.List[string]]::new()
                    $events = [Collections.Generic.List[string]]::new()
                    $warnings = [Collections.Generic.List[string]]::new()
                    $failResults = $case.FailResults
                    $failSummary = $case.FailSummary
                    function Write-Host { param($Object) }
                    function Write-Warning { param([string]$Message); $warnings.Add($Message) }
                    function Set-Content {
                        param([string]$LiteralPath, [Parameter(ValueFromPipeline)]$Value)
                        begin { $items = [Collections.Generic.List[object]]::new() }
                        process { $items.Add($Value) }
                        end {
                            $events.Add('results-write')
                            if ($failResults) { throw $failResults }
                            Microsoft.PowerShell.Management\Set-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                        }
                    }
                    function Add-Content {
                        param([string]$LiteralPath, [Parameter(ValueFromPipeline)]$Value)
                        begin { $items = [Collections.Generic.List[object]]::new() }
                        process { $items.Add($Value) }
                        end {
                            $events.Add('summary-write')
                            if ($failSummary) { throw $failSummary }
                            Microsoft.PowerShell.Management\Add-Content -LiteralPath $LiteralPath -Value $items -Encoding utf8
                        }
                    }
                    $primaryException = if ($case.Primary) { [InvalidOperationException]::new($case.Primary) } else { $null }
                    $bodyAction = if ($primaryException) {
                        { $env:PATH = 'MUTATED_CI_PATH'; throw $primaryException }
                    } else {
                        { $env:PATH = 'MUTATED_CI_PATH'; $report.Status = 'PASS' }
                    }
                    $caught = $null
                    try { . $ciHarness.Harness } catch { $caught = $_ }
                    if ($env:PATH -cne $priorPath) {
                        throw "Build-CI $($case.Name) did not restore env:PATH."
                    }
                    if (($events -join ',') -cne 'results-write,summary-write') {
                        throw "Build-CI $($case.Name) skipped a report write step: $($events -join ',')"
                    }
                    if ($case.Name -ceq 'PrimaryAndBothReportFaults') {
                        if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                            $caught.Exception.Message -cne 'PRIMARY_CI_BUILD_SENTINEL' -or $report.Status -cne 'FAIL') {
                            throw "Build-CI lost primary ErrorRecord identity: $caught"
                        }
                        if ($warnings.Count -ne 2 -or
                            @($warnings | Where-Object { $_ -like '*CLEANUP_CI_RESULTS_SENTINEL*' }).Count -ne 1 -or
                            @($warnings | Where-Object { $_ -like '*CLEANUP_CI_SUMMARY_SENTINEL*' }).Count -ne 1) {
                            throw "Build-CI did not emit separate warnings for both report write failures: $($warnings -join '; ')"
                        }
                    }
                    elseif ($case.Name -ceq 'PrimaryOnlyCleanReports') {
                        $summaryText = Get-Content -LiteralPath ('FileSystem::' + $summaryFile) -Raw
                        if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                            $warnings.Count -ne 0 -or $summaryText -notlike '*: FAIL.*') {
                            throw "Build-CI failed primary-only clean reports: $caught"
                        }
                    }
                    elseif ($case.Name -ceq 'PassWithResultsWriteFault') {
                        $summaryText = Get-Content -LiteralPath ('FileSystem::' + $summaryFile) -Raw
                        if (!$caught -or $caught.ToString() -notlike '*RESULTS_ONLY_CI_SENTINEL*' -or $summaryText -like '*: PASS.*') {
                            throw "Build-CI suppressed results.json fault or wrote PASS summary: $caught | summary=$summaryText"
                        }
                    }
                    elseif ($case.Name -ceq 'PassWithSummaryWriteFault') {
                        if (!$caught -or $caught.ToString() -notlike '*SUMMARY_ONLY_CI_SENTINEL*') {
                            throw "Build-CI suppressed GITHUB_STEP_SUMMARY fault: $caught"
                        }
                    }
                    else {
                        $summaryText = Get-Content -LiteralPath ('FileSystem::' + $summaryFile) -Raw
                        $resultsObj = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $caseDir 'results.json')) -Raw | ConvertFrom-Json
                        if ($caught -or $warnings.Count -ne 0 -or $resultsObj.Status -cne 'PASS' -or $summaryText -notlike '*: PASS.*') {
                            throw "Build-CI clean pass failed: $caught"
                        }
                    }
                }
            }
        }
        finally {
            $env:PATH = $savedPath
            $env:GITHUB_STEP_SUMMARY = $savedSummary
        }
        $contractChecks.Add('Actual Build-CI catch/finally restores PATH, isolates results.json and GITHUB_STEP_SUMMARY writes, preserves primary ErrorRecord, and fails on passing-body report faults')
    }

    # 11. IsolatedTestPackage.ps1 (Wait/Complete-IsolatedTestActivation, Start-IsolatedTestPackage, Invoke-IsolatedTestPhase, Invoke-LeaseProbe)
    & {
        $isoErrors = $null
        $isoAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/IsolatedTestPackage.ps1'), [ref]$null, [ref]$isoErrors)
        if ($isoErrors.Count) { throw 'IsolatedTestPackage.ps1 has parse errors.' }
        $isoBase = Join-Path $fixtureRoot 'isolated-cleanup-[literal]'
        [void][IO.Directory]::CreateDirectory($isoBase)

        # 11a. Wait-IsolatedTestActivation and Complete-IsolatedTestActivation
        & {
            $waitFn = $isoAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Wait-IsolatedTestActivation' }, $false)
            $completeFn = $isoAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Complete-IsolatedTestActivation' }, $false)
            if (!$waitFn -or !$completeFn) { throw 'Missing Wait/Complete-IsolatedTestActivation in IsolatedTestPackage.ps1.' }
            . ([scriptblock]::Create($waitFn.Extent.Text))
            $waitRunDir = Join-Path $isoBase 'wait-activation'
            [void][IO.Directory]::CreateDirectory($waitRunDir)
            [IO.File]::WriteAllText((Join-Path $waitRunDir 'receipt-1.json'), '{"ProcessId":42,"StartTicks":1}')
            $warnings = [Collections.Generic.List[string]]::new()
            $completeCalls = 0
            $waitPrimary = [InvalidOperationException]::new('PRIMARY_WAIT_ACTIVATION_SENTINEL')
            function Register-IsolatedTestProcess { param($Session, $ProcessId, $ExpectedStartTicks); throw $waitPrimary }
            function Complete-IsolatedTestActivation {
                param($Session)
                $script:isoCompleteCalls++
                throw 'CLEANUP_WAIT_COMPLETE_SENTINEL'
            }
            function Write-Warning { param([string]$Message); $warnings.Add($Message) }
            $existingCompleteCalls = Get-Variable -Name isoCompleteCalls -Scope Script -ErrorAction Ignore
            $savedCompleteCalls = if ($existingCompleteCalls) { @{ Exists = $true; Value = $existingCompleteCalls.Value } } else { @{ Exists = $false; Value = $null } }
            $script:isoCompleteCalls = 0
            try {
                $tcs = [Threading.Tasks.TaskCompletionSource[uint32]]::new()
                $tcs.SetResult(42u)
                $wSession = @{
                    RunRoot = $waitRunDir
                    PendingActivation = @{ Task = $tcs.Task; Identity = $null; Receipt = $null; Marker = (Join-Path $waitRunDir 'm.txt'); ReceiptPattern = 'receipt-*.json'; PriorReceipts = @() }
                }
                $caught = $null
                try { Wait-IsolatedTestActivation $wSession -TimeoutMilliseconds 0 | Out-Null } catch { $caught = $_ }
                if ($script:isoCompleteCalls -ne 1 -or !$caught -or ![object]::ReferenceEquals($caught.Exception, $waitPrimary) -or
                    $warnings.Count -ne 1 -or $warnings[0] -notlike '*CLEANUP_WAIT_COMPLETE_SENTINEL*') {
                    throw "Wait-IsolatedTestActivation masked primary failure during finally completion: $caught | warnings=$($warnings -join '; ')"
                }
                # Pass-mode finally fault propagation on actual Wait-IsolatedTestActivation try/catch/finally
                $waitTry = $waitFn.Body.Find({ param($n) $n -is [Management.Automation.Language.TryStatementAst] -and $n.Finally -and $n.Finally.Extent.Text.Contains('Complete-IsolatedTestActivation') }, $true)
                if (!$waitTry -or $waitTry.CatchClauses.Count -ne 1) { throw 'Wait-IsolatedTestActivation is missing guarded try/catch/finally.' }
                $waitPassBlock = [scriptblock]::Create("`$waitFailed = `$false`ntry { . `$bodyAction }`n" + $waitTry.CatchClauses[0].Extent.Text + "`nfinally " + $waitTry.Finally.Extent.Text)
                $warnings.Clear()
                $Session = $wSession
                $bodyAction = { }
                $passCaught = $null
                try { . $waitPassBlock } catch { $passCaught = $_ }
                if (!$passCaught -or $passCaught.ToString() -notlike '*CLEANUP_WAIT_COMPLETE_SENTINEL*' -or $warnings.Count -ne 0) {
                    throw "Wait-IsolatedTestActivation suppressed pass-mode finally Complete-IsolatedTestActivation fault: $passCaught"
                }
            }
            finally {
                if ($savedCompleteCalls.Exists) { $script:isoCompleteCalls = $savedCompleteCalls.Value }
                else { Remove-Variable -Name isoCompleteCalls -Scope Script -ErrorAction Ignore }
            }
            # Actual Complete-IsolatedTestActivation, Start-IsolatedTestActivation rollback, Wait-IsolatedTestActivation no-Task fast-fail,
            # and Complete-IsolatedTestPackage fence retention / unlock-retry / idempotent mismatch & unverified-PID controls
            & {
                if (!('RunnerActivationRollbackLauncher' -as [type])) {
                    Add-Type @'
public static class RunnerActivationRollbackLauncher {
    public static System.Exception ThrowOnLaunch;
    public static string ReplaceMarkerWithDirectory;
    public static int LaunchCalls;
    private static void FailIfConfigured() {
        if (!string.IsNullOrEmpty(ReplaceMarkerWithDirectory)) {
            if (System.IO.File.Exists(ReplaceMarkerWithDirectory)) System.IO.File.Delete(ReplaceMarkerWithDirectory);
            System.IO.Directory.CreateDirectory(ReplaceMarkerWithDirectory);
        }
        if (ThrowOnLaunch != null) throw ThrowOnLaunch;
    }
    public static uint Launch(string app, string arguments, uint options) {
        LaunchCalls++;
        FailIfConfigured();
        return 42u;
    }
    public static System.Threading.Tasks.Task<uint> LaunchAsync(string app, string arguments, uint options) {
        LaunchCalls++;
        FailIfConfigured();
        return System.Threading.Tasks.Task.FromResult(42u);
    }
    public static System.Threading.Tasks.Task<uint> LaunchProtocolAsync(string app, string uri) {
        LaunchCalls++;
        FailIfConfigured();
        return System.Threading.Tasks.Task.FromResult(42u);
    }
}
'@
                }
                foreach ($fnName in @('Start-IsolatedTestActivation', 'Start-IsolatedTestProcess')) {
                    $fnAst = $isoAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $fnName }, $false)
                    if (!$fnAst) { throw "Missing $fnName in IsolatedTestPackage.ps1." }
                    . ([scriptblock]::Create($fnAst.Extent.Text.Replace('[PreservingUwpTestLauncher]', '[RunnerActivationRollbackLauncher]')))
                }
                foreach ($fnName in @('Complete-IsolatedTestActivation', 'Wait-IsolatedTestActivation', 'Complete-IsolatedTestPackage')) {
                    $fnAst = $isoAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $fnName }, $false)
                    if (!$fnAst) { throw "Missing $fnName in IsolatedTestPackage.ps1." }
                    . ([scriptblock]::Create($fnAst.Extent.Text))
                }

                $cWarnings = [Collections.Generic.List[string]]::new()
                $probe = @{
                    RegisterCalls = 0
                    UnownedPid = 0
                    CleanupCalls = 0
                    RemoveCalls = 0
                    RestoreCalls = 0
                    Registration = $null
                    Prior = $null
                }
                function Assert-IsolatedTestRunOwnership { param($Session) }
                function Assert-IsolatedTestPreservation { param($Session) }
                function Start-Sleep { param([int]$Milliseconds); throw "UNEXPECTED sleep ($Milliseconds ms) during activation fence/retry contract." }
                function Get-AppxPackage { param($Name); return $probe.Registration }
                function Remove-AppxPackage { param($Package, [switch]$PreserveApplicationData); $probe.RemoveCalls++; $probe.Registration = $null }
                function Add-AppxPackage { param($Register); $probe.RestoreCalls++; $probe.Registration = $probe.Prior }
                function Get-IsolatedTestProcess { param($Identity); return $null }
                function Stop-IsolatedTestProcess { param($Session, $Identity, [switch]$CleanupAfterFailure); $null = $Session.Processes.Remove($Identity) }
                function Invoke-IsolatedTestPhase {
                    param($Session, $Argument, $TimeoutSeconds)
                    $probe.CleanupCalls++
                    foreach ($gName in @('grants-before.json', 'grants-after.json')) {
                        [IO.File]::WriteAllText((Join-Path $Session.RunRoot $gName), '{"k":"v"}')
                    }
                }
                function Register-IsolatedTestProcess {
                    param($Session, $ProcessId, $ExpectedStartTicks, [switch]$ExpectedTermination)
                    $probe.RegisterCalls++
                    $idObj = @{ Id = [uint32]$ProcessId; Verified = $false; ExpectedTermination = [bool]$ExpectedTermination; Process = $null }
                    $Session.Processes.Add($idObj)
                    if ($probe.UnownedPid -and [uint32]$ProcessId -eq [uint32]$probe.UnownedPid) {
                        throw 'Activation returned an unowned executable.'
                    }
                    $idObj.Verified = $true
                    return $idObj
                }
                function Write-Warning { param([string]$Message); $cWarnings.Add($Message) }
                function New-FenceSession([string]$Name) {
                    $sRoot = Join-Path $isoBase $Name
                    $sLayout = [IO.Path]::GetFullPath((Join-Path $sRoot 'layout'))
                    $sRun = [IO.Path]::GetFullPath((Join-Path $sRoot 'run'))
                    $sPriorDir = [IO.Path]::GetFullPath((Join-Path $sRoot 'prior'))
                    foreach ($d in @($sLayout, $sRun, $sPriorDir)) { [void][IO.Directory]::CreateDirectory($d) }
                    $sPrior = [pscustomobject]@{ PackageFullName = "Prior.$Name"; InstallLocation = $sPriorDir; Architecture = 'Arm64' }
                    $sReg = [pscustomobject]@{ PackageFullName = "Owned.$Name"; InstallLocation = $sLayout; PackageFamilyName = 'InertFamily' }
                    $probe.Prior = $sPrior
                    $probe.Registration = $sReg
                    $sMutex = [pscustomobject]@{ Released = $false; Disposed = $false }
                    $sMutex | Add-Member ScriptMethod ReleaseMutex { $this.Released = $true }
                    $sMutex | Add-Member ScriptMethod Dispose { $this.Disposed = $true }
                    $sRunId = "run-$Name"
                    [IO.File]::WriteAllText((Join-Path $sRun 'runner-sentinel.txt'), $sRunId)
                    return @{
                        Root = $sRoot; Layout = $sLayout; RunRoot = $sRun; RunId = $sRunId
                        Package = $sReg; Prior = $sPrior; RegisteredOwned = $true; UnregisteredPrior = $true
                        Completed = $false; Processes = [Collections.Generic.List[object]]::new()
                        PendingActivation = $null; Before = @{}; PriorDirectories = @()
                        Mutex = $sMutex; MutexHeld = $true; CleanupStarted = $false
                    }
                }

                # 11a-1. Broker-fault + marker-delete fault retains exact PendingActivation and physical marker; unlock + retry clears both
                $markerBroker = Join-Path $isoBase 'complete-broker-marker'
                [void][IO.Directory]::CreateDirectory($markerBroker)
                $brokerFault = [InvalidOperationException]::new('PRIMARY_COMPLETE_BROKER_SENTINEL')
                $faultTcs = [Threading.Tasks.TaskCompletionSource[uint32]]::new()
                $faultTcs.SetException($brokerFault)
                $pendingBroker = @{ Task = $faultTcs.Task; Identity = $null; Marker = $markerBroker }
                $cSession = @{ PendingActivation = $pendingBroker; Processes = [Collections.Generic.List[object]]::new() }
                $cCaught = $null
                try { Complete-IsolatedTestActivation $cSession } catch { $cCaught = $_ }
                if (![object]::ReferenceEquals($cSession.PendingActivation, $pendingBroker) -or
                    ![IO.Directory]::Exists($markerBroker) -or
                    !$cCaught -or ![object]::ReferenceEquals($cCaught.Exception.GetBaseException(), $brokerFault) -or
                    $cWarnings.Count -ne 1 -or $cWarnings[0] -notlike '*Could not remove pending activation marker*' -or
                    $cWarnings[0] -notlike '*complete-broker-marker*') {
                    throw "Complete-IsolatedTestActivation must retain exact PendingActivation and marker on delete fault while preserving primary broker error: $cCaught | warnings=$($cWarnings -join '; ')"
                }
                [IO.Directory]::Delete($markerBroker)
                [IO.File]::WriteAllText($markerBroker, 'unlocked-broker-marker')
                $cWarnings.Clear()
                $cRetryCaught = $null
                try { Complete-IsolatedTestActivation $cSession } catch { $cRetryCaught = $_ }
                if ($cSession.PendingActivation -or [IO.File]::Exists($markerBroker) -or $cWarnings.Count -ne 0 -or
                    !$cRetryCaught -or ![object]::ReferenceEquals($cRetryCaught.Exception.GetBaseException(), $brokerFault)) {
                    throw "Complete-IsolatedTestActivation retry after unblocking did not clear marker and PendingActivation cleanly: $cRetryCaught | warnings=$($cWarnings -join '; ')"
                }

                # 11a-2. Pass-mode marker-delete fault retains PendingActivation, blocks Launch/Cleanup/Unregister/Restore while pending, and unlock+retry clears cleanly without duplicating process entries
                $cWarnings.Clear()
                $probe.RegisterCalls = 0; $probe.CleanupCalls = 0; $probe.RemoveCalls = 0; $probe.RestoreCalls = 0
                [RunnerActivationRollbackLauncher]::LaunchCalls = 0
                [RunnerActivationRollbackLauncher]::ThrowOnLaunch = $null
                [RunnerActivationRollbackLauncher]::ReplaceMarkerWithDirectory = $null
                $cSession2 = New-FenceSession 'complete-pass-fence'
                $markerPass = Join-Path $cSession2.Layout 'PendingTestActivation.txt'
                [void][IO.Directory]::CreateDirectory($markerPass)
                $okTcs = [Threading.Tasks.TaskCompletionSource[uint32]]::new()
                $okTcs.SetResult(77u)
                $pendingPass = @{ Task = $okTcs.Task; Identity = $null; BrokerIdentity = $null; Receipt = $null; Marker = $markerPass; ReceiptPattern = 'r-*.json'; PriorReceipts = @() }
                $cSession2.PendingActivation = $pendingPass
                $cPassCaught = $null
                try { Complete-IsolatedTestActivation $cSession2 } catch { $cPassCaught = $_ }
                if (![object]::ReferenceEquals($cSession2.PendingActivation, $pendingPass) -or
                    ![IO.Directory]::Exists($markerPass) -or
                    !$cPassCaught -or $cPassCaught.ToString() -notlike '*PendingTestActivation.txt*' -or
                    $cWarnings.Count -ne 0 -or $cSession2.Processes.Count -ne 1 -or $probe.RegisterCalls -ne 1) {
                    throw "Complete-IsolatedTestActivation pass-mode delete fault did not retain fence or surface blocked marker fault: $cPassCaught | procs=$($cSession2.Processes.Count)"
                }
                $blockedRetryCaught = $null
                try { Complete-IsolatedTestActivation $cSession2 } catch { $blockedRetryCaught = $_ }
                if (!$blockedRetryCaught -or $blockedRetryCaught.ToString() -notlike '*PendingTestActivation.txt*' -or
                    ![object]::ReferenceEquals($cSession2.PendingActivation, $pendingPass) -or
                    $cSession2.Processes.Count -ne 1 -or $probe.RegisterCalls -ne 1) {
                    throw "Complete-IsolatedTestActivation pass-mode blocked retry duplicated process entry or lost fence: $blockedRetryCaught | procs=$($cSession2.Processes.Count) | reg=$($probe.RegisterCalls)"
                }
                $blockedLaunchCaught = $null
                try { Start-IsolatedTestProcess $cSession2 '--blocked' | Out-Null } catch { $blockedLaunchCaught = $_ }
                $blockedAsyncCaught = $null
                try { Start-IsolatedTestActivation $cSession2 '--blocked' -ReceiptPattern 'r-*.json' | Out-Null } catch { $blockedAsyncCaught = $_ }
                $blockedPkgCaught = $null
                try { Complete-IsolatedTestPackage $cSession2 | Out-Null } catch { $blockedPkgCaught = $_ }
                if (!$blockedLaunchCaught -or $blockedLaunchCaught.ToString() -notlike '*unfinished activation*' -or
                    !$blockedAsyncCaught -or $blockedAsyncCaught.ToString() -notlike '*unfinished activation*' -or
                    !$blockedPkgCaught -or $blockedPkgCaught.ToString() -notlike '*unfinished activation remains*' -or
                    [RunnerActivationRollbackLauncher]::LaunchCalls -ne 0 -or
                    $probe.CleanupCalls -ne 0 -or $probe.RemoveCalls -ne 0 -or $probe.RestoreCalls -ne 0 -or
                    ![object]::ReferenceEquals($cSession2.PendingActivation, $pendingPass) -or
                    $cSession2.Processes.Count -ne 0 -or $probe.RegisterCalls -ne 1) {
                    throw "Retained pending fence allowed extra launch, cleanup, unregister, restore, or duplicate registration: launch=$blockedLaunchCaught | pkg=$blockedPkgCaught | procs=$($cSession2.Processes.Count) | reg=$($probe.RegisterCalls)"
                }
                [IO.Directory]::Delete($markerPass)
                [IO.File]::WriteAllText($markerPass, $cSession2.RunId)
                $cWarnings.Clear()
                $cPassRetryCaught = $null
                try { Complete-IsolatedTestActivation $cSession2 } catch { $cPassRetryCaught = $_ }
                if ($cPassRetryCaught -or $cWarnings.Count -ne 0 -or $cSession2.PendingActivation -or
                    [IO.File]::Exists($markerPass) -or $cSession2.Processes.Count -ne 0 -or $probe.RegisterCalls -ne 1) {
                    throw "Complete-IsolatedTestActivation pass-mode unlock retry failed or duplicated process registration: $cPassRetryCaught | procs=$($cSession2.Processes.Count) | reg=$($probe.RegisterCalls)"
                }

                # 11a-3. Disagreeing PID (receipt=42, broker=43) retains both identities, does not duplicate BrokerIdentity across retries, and clears marker+Pending on unlock
                $cWarnings.Clear()
                $probe.RegisterCalls = 0
                $markerMismatch = Join-Path $isoBase 'complete-mismatch-marker'
                [void][IO.Directory]::CreateDirectory($markerMismatch)
                $mismatchTcs = [Threading.Tasks.TaskCompletionSource[uint32]]::new()
                $mismatchTcs.SetResult(43u)
                $receiptIdentity = @{ Id = [uint32]42; Verified = $true; ExpectedTermination = $false; Process = $null }
                $mPending = @{ Task = $mismatchTcs.Task; Identity = $receiptIdentity; BrokerIdentity = $null; Marker = $markerMismatch }
                $mSession = @{ PendingActivation = $mPending; Processes = [Collections.Generic.List[object]]::new() }
                $mSession.Processes.Add($receiptIdentity)
                $mCaught1 = $null
                try { Complete-IsolatedTestActivation $mSession } catch { $mCaught1 = $_ }
                if (!$mCaught1 -or $mCaught1.ToString() -notlike '*activation result and callback process differ*' -or
                    ![object]::ReferenceEquals($mSession.PendingActivation, $mPending) -or
                    $cWarnings.Count -ne 1 -or $cWarnings[0] -notlike '*Could not remove pending activation marker*' -or
                    $mSession.Processes.Count -ne 2 -or ($mSession.Processes.Id -join ',') -cne '42,43' -or
                    !$mPending.BrokerIdentity -or $mPending.BrokerIdentity.Id -ne 43 -or $probe.RegisterCalls -ne 1) {
                    throw "Disagreeing PID first Complete did not retain both identities or fence: $mCaught1 | procs=$($mSession.Processes.Id -join ',')"
                }
                $cWarnings.Clear()
                $mCaught2 = $null
                try { Complete-IsolatedTestActivation $mSession } catch { $mCaught2 = $_ }
                if (!$mCaught2 -or $mCaught2.ToString() -notlike '*activation result and callback process differ*' -or
                    ![object]::ReferenceEquals($mSession.PendingActivation, $mPending) -or
                    $cWarnings.Count -ne 1 -or $mSession.Processes.Count -ne 2 -or $probe.RegisterCalls -ne 1) {
                    throw "Disagreeing PID blocked retry duplicated BrokerIdentity registration or lost fence: $mCaught2 | procs=$($mSession.Processes.Count) | reg=$($probe.RegisterCalls)"
                }
                [IO.Directory]::Delete($markerMismatch)
                [IO.File]::WriteAllText($markerMismatch, 'unlocked-mismatch')
                $cWarnings.Clear()
                $mCaught3 = $null
                try { Complete-IsolatedTestActivation $mSession } catch { $mCaught3 = $_ }
                if (!$mCaught3 -or $mCaught3.ToString() -notlike '*activation result and callback process differ*' -or
                    $mSession.PendingActivation -or [IO.File]::Exists($markerMismatch) -or $cWarnings.Count -ne 0 -or
                    $mSession.Processes.Count -ne 2 -or ($mSession.Processes.Id -join ',') -cne '42,43' -or $probe.RegisterCalls -ne 1) {
                    throw "Disagreeing PID unlock retry did not clear fence idempotently: $mCaught3 | procs=$($mSession.Processes.Id -join ',') | reg=$($probe.RegisterCalls)"
                }

                # 11a-4. Unowned/arbitrary broker PID registration fault keeps PID unverified and idempotent across unlock retry
                $cWarnings.Clear()
                $probe.RegisterCalls = 0; $probe.UnownedPid = 999
                $markerUnowned = Join-Path $isoBase 'complete-unowned-marker'
                [void][IO.Directory]::CreateDirectory($markerUnowned)
                $unownedTcs = [Threading.Tasks.TaskCompletionSource[uint32]]::new()
                $unownedTcs.SetResult(999u)
                $uReceipt = @{ Id = [uint32]42; Verified = $true; ExpectedTermination = $false; Process = $null }
                $uPending = @{ Task = $unownedTcs.Task; Identity = $uReceipt; BrokerIdentity = $null; Marker = $markerUnowned }
                $uSession = @{ PendingActivation = $uPending; Processes = [Collections.Generic.List[object]]::new() }
                $uSession.Processes.Add($uReceipt)
                try {
                    $uCaught1 = $null
                    try { Complete-IsolatedTestActivation $uSession } catch { $uCaught1 = $_ }
                    if (!$uCaught1 -or $uCaught1.ToString() -notlike '*Activation returned an unowned executable.*' -or
                        ![object]::ReferenceEquals($uSession.PendingActivation, $uPending) -or
                        $cWarnings.Count -ne 1 -or $uSession.Processes.Count -ne 2 -or
                        $uSession.Processes[1].Id -ne 999 -or $uSession.Processes[1].Verified -or $probe.RegisterCalls -ne 1) {
                        throw "Unowned broker PID was marked verified or dropped fence on marker delete fault: $uCaught1 | verified=$($uSession.Processes[1].Verified)"
                    }
                    [IO.Directory]::Delete($markerUnowned)
                    [IO.File]::WriteAllText($markerUnowned, 'unlocked-unowned')
                    $cWarnings.Clear()
                    $uCaught2 = $null
                    try { Complete-IsolatedTestActivation $uSession } catch { $uCaught2 = $_ }
                    if (!$uCaught2 -or $uCaught2.ToString() -notlike '*Activation returned an unowned executable.*' -or
                        $uSession.PendingActivation -or [IO.File]::Exists($markerUnowned) -or $cWarnings.Count -ne 0 -or
                        $uSession.Processes.Count -ne 2 -or $uSession.Processes[1].Verified -or $probe.RegisterCalls -ne 1) {
                        throw "Unowned broker PID unlock retry duplicated registration or marked arbitrary PID verified: $uCaught2 | procs=$($uSession.Processes.Count) | reg=$($probe.RegisterCalls)"
                    }
                }
                finally { $probe.UnownedPid = 0 }

                # 11a-5. Start-IsolatedTestActivation rollback: positive clean rollback, negative FileDelete fault + retained QueueFailed fence,
                # fast-fail Wait without 15s sleep, blocked Complete-IsolatedTestPackage, unlock+retry cleanup/restore, and unknown no-Task control
                $cWarnings.Clear()
                $sClean = New-FenceSession 'start-rollback-clean'
                $cleanPrimary = [InvalidOperationException]::new('PRIMARY_START_ROLLBACK_CLEAN_SENTINEL')
                [RunnerActivationRollbackLauncher]::LaunchCalls = 0
                [RunnerActivationRollbackLauncher]::ThrowOnLaunch = $cleanPrimary
                [RunnerActivationRollbackLauncher]::ReplaceMarkerWithDirectory = $null
                $sCleanCaught = $null
                try { Start-IsolatedTestActivation $sClean '--open' -ReceiptPattern 'r-*.json' | Out-Null } catch { $sCleanCaught = $_ }
                $cleanMarker = Join-Path $sClean.Layout 'PendingTestActivation.txt'
                if (!$sCleanCaught -or ![object]::ReferenceEquals($sCleanCaught.Exception.GetBaseException(), $cleanPrimary) -or
                    $cWarnings.Count -ne 0 -or $sClean.PendingActivation -or [IO.File]::Exists($cleanMarker)) {
                    throw "Start-IsolatedTestActivation clean rollback failed: $sCleanCaught | warnings=$($cWarnings -join '; ')"
                }

                $cWarnings.Clear()
                $probe.CleanupCalls = 0; $probe.RemoveCalls = 0; $probe.RestoreCalls = 0
                $sFault = New-FenceSession 'start-rollback-delete-fault'
                $faultMarker = Join-Path $sFault.Layout 'PendingTestActivation.txt'
                $faultPrimary = [InvalidOperationException]::new('PRIMARY_START_ROLLBACK_DELETE_FAULT_SENTINEL')
                [RunnerActivationRollbackLauncher]::LaunchCalls = 0
                [RunnerActivationRollbackLauncher]::ThrowOnLaunch = $faultPrimary
                [RunnerActivationRollbackLauncher]::ReplaceMarkerWithDirectory = $faultMarker
                $sFaultCaught = $null
                try { Start-IsolatedTestActivation $sFault '--open' -ReceiptPattern 'r-*.json' | Out-Null } catch { $sFaultCaught = $_ }
                [RunnerActivationRollbackLauncher]::ThrowOnLaunch = $null
                [RunnerActivationRollbackLauncher]::ReplaceMarkerWithDirectory = $null
                $retainedFaultPending = $sFault.PendingActivation
                if (!$sFaultCaught -or ![object]::ReferenceEquals($sFaultCaught.Exception.GetBaseException(), $faultPrimary) -or
                    !$retainedFaultPending -or !$retainedFaultPending.QueueFailed -or $retainedFaultPending.Task -or
                    ![IO.Directory]::Exists($faultMarker) -or
                    $cWarnings.Count -ne 1 -or $cWarnings[0] -notlike '*Could not remove pending activation marker after launch failure*' -or
                    $cWarnings[0] -notlike '*PendingTestActivation.txt*') {
                    throw "Start-IsolatedTestActivation delete-fault rollback lost primary error, warning, or QueueFailed fence: $sFaultCaught | warnings=$($cWarnings -join '; ')"
                }
                # While QueueFailed marker stays blocked: Launch blocked, Wait fails fast (0 sleeps), Complete-IsolatedTestPackage stays fenced
                [RunnerActivationRollbackLauncher]::LaunchCalls = 0
                $qfLaunchCaught = $null
                try { Start-IsolatedTestProcess $sFault '--blocked' | Out-Null } catch { $qfLaunchCaught = $_ }
                $cWarnings.Clear()
                $qfWaitCaught = $null
                try { Wait-IsolatedTestActivation $sFault | Out-Null } catch { $qfWaitCaught = $_ }
                $qfPkgCaught = $null
                try { Complete-IsolatedTestPackage $sFault | Out-Null } catch { $qfPkgCaught = $_ }
                if (!$qfLaunchCaught -or $qfLaunchCaught.ToString() -notlike '*unfinished activation*' -or
                    [RunnerActivationRollbackLauncher]::LaunchCalls -ne 0 -or
                    !$qfWaitCaught -or $qfWaitCaught.ToString() -notlike '*failed before queuing a launch task*' -or
                    $cWarnings.Count -ne 1 -or $cWarnings[0] -notlike '*Could not complete isolated activation after failure*' -or
                    !$qfPkgCaught -or $qfPkgCaught.ToString() -notlike '*unfinished activation remains*' -or
                    $probe.CleanupCalls -ne 0 -or $probe.RemoveCalls -ne 0 -or $probe.RestoreCalls -ne 0 -or
                    ![object]::ReferenceEquals($sFault.PendingActivation, $retainedFaultPending)) {
                    throw "Retained QueueFailed fence did not fail fast or block cleanup/restore: wait=$qfWaitCaught | pkg=$qfPkgCaught"
                }
                # Unlock QueueFailed marker and verify Complete-IsolatedTestPackage retries removal cleanly and restores registration without sleeping
                [IO.Directory]::Delete($faultMarker)
                [IO.File]::WriteAllText($faultMarker, $sFault.RunId)
                $sFault.Completed = $false
                $cWarnings.Clear()
                $qfRetryCaught = $null
                try { Complete-IsolatedTestPackage $sFault | Out-Null } catch { $qfRetryCaught = $_ }
                if ($qfRetryCaught -or $sFault.PendingActivation -or [IO.File]::Exists($faultMarker) -or
                    $probe.CleanupCalls -ne 1 -or $probe.RemoveCalls -ne 1 -or $probe.RestoreCalls -ne 1) {
                    throw "Complete-IsolatedTestPackage failed to recover unlocked QueueFailed fence cleanly: $qfRetryCaught | cleanup=$($probe.CleanupCalls) | remove=$($probe.RemoveCalls) | restore=$($probe.RestoreCalls)"
                }

                # Unknown broker state (Task = $null, QueueFailed not set) with a deletable marker must NEVER clear fence or delete marker, and Wait/Complete must fail fast
                $cWarnings.Clear()
                $probe.CleanupCalls = 0; $probe.RemoveCalls = 0; $probe.RestoreCalls = 0
                $unkSession = New-FenceSession 'unknown-notask-control'
                $unkMarker = Join-Path $unkSession.Layout 'PendingTestActivation.txt'
                [IO.File]::WriteAllText($unkMarker, $unkSession.RunId)
                $unkPending = @{ Task = $null; Marker = $unkMarker }
                $unkSession.PendingActivation = $unkPending
                Complete-IsolatedTestActivation $unkSession
                if (![object]::ReferenceEquals($unkSession.PendingActivation, $unkPending) -or ![IO.File]::Exists($unkMarker)) {
                    throw 'Complete-IsolatedTestActivation cleared an unknown no-Task activation fence.'
                }
                $unkWaitCaught = $null
                try { Wait-IsolatedTestActivation $unkSession | Out-Null } catch { $unkWaitCaught = $_ }
                $unkPkgCaught = $null
                try { Complete-IsolatedTestPackage $unkSession | Out-Null } catch { $unkPkgCaught = $_ }
                if (!$unkWaitCaught -or $unkWaitCaught.ToString() -notlike '*has no launch task*' -or
                    !$unkPkgCaught -or $unkPkgCaught.ToString() -notlike '*unfinished activation remains*' -or
                    ![object]::ReferenceEquals($unkSession.PendingActivation, $unkPending) -or
                    ![IO.File]::Exists($unkMarker) -or
                    $probe.CleanupCalls -ne 0 -or $probe.RemoveCalls -ne 0 -or $probe.RestoreCalls -ne 0) {
                    throw "Unknown no-Task control failed to keep registration fenced or did not fail fast: wait=$unkWaitCaught | pkg=$unkPkgCaught"
                }
            }
        }

        # 11b. Start-IsolatedTestPackage startup failure + preservation cleanup fault
        & {
            $startPkgFn = $isoAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Start-IsolatedTestPackage' }, $false)
            $startTry = $startPkgFn.Body.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] -and $_.CatchClauses.Count -eq 1 -and $_.CatchClauses[0].Extent.Text.Contains('Complete-IsolatedTestPackage') }
            if (@($startTry).Count -ne 1) { throw 'Start-IsolatedTestPackage startup catch block not found.' }
            $startBlock = [scriptblock]::Create("try { . `$bodyAction }`n" + $startTry.CatchClauses[0].Extent.Text)
            $pWarnings = [Collections.Generic.List[string]]::new()
            $pPrimary = [InvalidOperationException]::new('PRIMARY_START_PKG_SENTINEL')
            $failComplete = $true
            $session = @{ RunId = 'r1' }
            function Complete-IsolatedTestPackage { param($Session, [switch]$SkipHostCleanup); if ($failComplete) { throw 'CLEANUP_START_PKG_SENTINEL' } }
            function Write-Warning { param([string]$Message); $pWarnings.Add($Message) }
            $bodyAction = { throw $pPrimary }
            $pCaught = $null
            try { . $startBlock } catch { $pCaught = $_ }
            if (!$pCaught -or ![object]::ReferenceEquals($pCaught.Exception, $pPrimary) -or
                $pWarnings.Count -ne 1 -or $pWarnings[0] -notlike '*CLEANUP_START_PKG_SENTINEL*') {
                throw "Start-IsolatedTestPackage destroyed primary ErrorRecord or dropped cleanup warning: $pCaught | warnings=$($pWarnings -join '; ')"
            }
            $pWarnings.Clear()
            $failComplete = $false
            $pCaught2 = $null
            try { . $startBlock } catch { $pCaught2 = $_ }
            if (!$pCaught2 -or ![object]::ReferenceEquals($pCaught2.Exception, $pPrimary) -or $pWarnings.Count -ne 0) {
                throw "Start-IsolatedTestPackage primary-only preservation failed: $pCaught2"
            }
        }

        # 11c. Invoke-IsolatedTestPhase PASS ordering + primary/multiple cleanup faults + pass-mode evidence fault
        & {
            $phaseFn = $isoAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Invoke-IsolatedTestPhase' }, $false)
            $phaseStmts = @($phaseFn.Body.EndBlock.Statements)
            $phaseTry = @($phaseStmts | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })
            $phaseTryIdx = [Array]::IndexOf($phaseStmts, $phaseTry[0])
            $phasePostText = ($phaseStmts[($phaseTryIdx + 1)..($phaseStmts.Count - 1)] | ForEach-Object { $_.Extent.Text }) -join "`n"
            if ($phaseTry.Count -ne 1 -or $phaseTry[0].Body.Extent.Text.Contains('Write-Output ("PASS phase') -or
                $phaseTry[0].Body.Extent.Text.Contains('Write-Output $result') -or
                !$phasePostText.Contains('Write-Output $phaseResult') -or
                !$phasePostText.Contains('Write-Output $phaseSummary')) {
                throw 'Invoke-IsolatedTestPhase must defer PASS output until after finally cleanup completes.'
            }
            foreach ($pCase in @('PassWithEvidenceFault', 'PrimaryWithMultipleEvidenceFaults', 'CleanPass')) {
                & {
                    $pRoot = Join-Path $isoBase "phase-$pCase"
                    $pRun = Join-Path $pRoot 'run'
                    [void][IO.Directory]::CreateDirectory($pRun)
                    $pWarnings = [Collections.Generic.List[string]]::new()
                    $pEmitted = [Collections.Generic.List[object]]::new()
                    $pPrimary = [InvalidOperationException]::new('PRIMARY_PHASE_OWNERSHIP_SENTINEL')
                    $pSession = @{
                        Root = $pRoot; RunRoot = $pRun; RunId = 'phase-r1'; Phase = 0
                        Processes = [Collections.Generic.List[object]]::new()
                    }
                    $fakeProc = [pscustomobject]@{ HasExited = $true }
                    $fakeProc | Add-Member ScriptMethod WaitForExit { param([int]$Ms); return $true }
                    $fakeProc | Add-Member ScriptMethod get_ExitCode { return 0 }
                    $fakeProc | Add-Member ScriptMethod Dispose { }
                    $blockedFiles = [Collections.Generic.List[string]]::new()
                    if ($pCase -ceq 'PassWithEvidenceFault') {
                        $blocked = Join-Path $pRoot 'phase-1-results.txt'
                        [IO.File]::WriteAllText($blocked, 'readonly-blocker')
                        [IO.File]::SetAttributes($blocked, [IO.FileAttributes]::ReadOnly)
                        $blockedFiles.Add($blocked)
                    }
                    elseif ($pCase -ceq 'PrimaryWithMultipleEvidenceFaults') {
                        foreach ($bName in @('phase-1-results.txt', 'phase-1-report.json', 'phase-1-process.json')) {
                            $blocked = Join-Path $pRoot $bName
                            [IO.File]::WriteAllText($blocked, 'readonly-blocker')
                            [IO.File]::SetAttributes($blocked, [IO.FileAttributes]::ReadOnly)
                            $blockedFiles.Add($blocked)
                        }
                    }
                    function Start-IsolatedTestProcess {
                        param($Session, $Argument)
                        [IO.File]::WriteAllText((Join-Path $Session.RunRoot 'results.txt'), 'PASS: inert phase ok')
                        @{ Phase = $Argument; Status = 'PASS' } | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $Session.RunRoot 'report.json'))
                        $id = @{ Id = 55; Verified = $true; ExpectedTermination = $false; Process = $fakeProc; ExitCode = 0 }
                        $Session.Processes.Add($id)
                        return $id
                    }
                    function Get-IsolatedTestProcess { param($Identity); return $null }
                    function Assert-IsolatedTestExit { param($Identity); $Identity.ExitCode = 0 }
                    function Close-IsolatedTestProcess { param($Session, $Identity); $null = $Session.Processes.Remove($Identity) }
                    function Assert-IsolatedTestRunOwnership {
                        param($Session)
                        if ($pCase -ceq 'PrimaryWithMultipleEvidenceFaults') { throw $pPrimary }
                    }
                    function Write-Warning { param([string]$Message); $pWarnings.Add($Message) }
                    $caught = $null
                    try {
                        try { Invoke-IsolatedTestPhase $pSession '--inert-phase' | ForEach-Object { $pEmitted.Add($_) } } catch { $caught = $_ }
                    }
                    finally {
                        foreach ($bf in $blockedFiles) {
                            if ([IO.File]::Exists($bf)) { [IO.File]::SetAttributes($bf, [IO.FileAttributes]::Normal) }
                        }
                    }
                    if ($pCase -ceq 'PassWithEvidenceFault') {
                        if (!$caught -or $caught.ToString() -notlike '*Preserving results.txt failed*' -or
                            $caught.ToString() -notlike '*phase-1-results.txt*' -or $pEmitted.Count -ne 0 -or
                            ![IO.File]::Exists((Join-Path $pRoot 'phase-1-report.json')) -or
                            ![IO.File]::Exists((Join-Path $pRoot 'phase-1-process.json'))) {
                            throw "Invoke-IsolatedTestPhase emitted PASS over evidence fault, lost blocked path identity, or skipped remaining evidence steps: $caught | emitted=$($pEmitted -join '|')"
                        }
                    }
                    elseif ($pCase -ceq 'PrimaryWithMultipleEvidenceFaults') {
                        if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $pPrimary) -or
                            $pEmitted.Count -ne 0 -or $pWarnings.Count -ne 3 -or
                            @($pWarnings | Where-Object { $_ -like '*Preserving results.txt failed*' -and $_ -like '*phase-1-results.txt*' }).Count -ne 1 -or
                            @($pWarnings | Where-Object { $_ -like '*Preserving report.json failed*' -and $_ -like '*phase-1-report.json*' }).Count -ne 1 -or
                            @($pWarnings | Where-Object { $_ -like '*Preserving process exit metadata failed*' -and $_ -like '*phase-1-process.json*' }).Count -ne 1) {
                            throw "Invoke-IsolatedTestPhase lost primary ErrorRecord, emitted PASS, or dropped distinct secondary evidence warnings (count=$($pWarnings.Count)): $caught | warnings=$($pWarnings -join '; ')"
                        }
                    }
                    else {
                        if ($caught -or $pEmitted.Count -ne 2 -or $pEmitted[0] -notlike 'PASS: inert phase ok*' -or
                            $pEmitted[1] -notlike 'PASS phase --inert-phase:*' -or
                            ![IO.File]::Exists((Join-Path $pRoot 'phase-1-results.txt'))) {
                            throw "Invoke-IsolatedTestPhase clean pass failed or missed PASS output: $caught | emitted=$($pEmitted -join '|')"
                        }
                    }
                }
            }
        }

        # 11d. Invoke-LeaseProbe PASS publication ordering + primary/multiple cleanup faults + pass-mode ReadOnly evidence fault
        & {
            $leaseFn = $isoAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Invoke-LeaseProbe' }, $false)
            $leaseTry = @($leaseFn.Body.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })
            if ($leaseTry.Count -ne 1 -or $leaseTry[0].Body.Extent.Text.Contains('Write-Output $result')) {
                throw 'Invoke-LeaseProbe still emits $result inside try before validation, ownership check, and finally cleanup.'
            }
            foreach ($lCase in @('FailedResultText', 'OwnershipFailure', 'PassWithReadOnlyEvidenceFault', 'PrimaryPlusEvidenceFault', 'CleanPass')) {
                & {
                    $lRoot = Join-Path $isoBase "lease-$lCase"
                    $lRun = Join-Path $lRoot 'run'
                    [void][IO.Directory]::CreateDirectory($lRun)
                    $blockingProto = Join-Path $lRoot 'lease-protocol'
                    if ($lCase -in @('PassWithReadOnlyEvidenceFault', 'PrimaryPlusEvidenceFault')) {
                        [IO.File]::WriteAllText($blockingProto, 'readonly-blocker')
                        [IO.File]::SetAttributes($blockingProto, [IO.FileAttributes]::ReadOnly)
                    }
                    $lWarnings = [Collections.Generic.List[string]]::new()
                    $lEmitted = [Collections.Generic.List[object]]::new()
                    $lPrimary = [InvalidOperationException]::new("PRIMARY_LEASE_${lCase}_SENTINEL")
                    $lSession = @{ Root = $lRoot; RunRoot = $lRun; Processes = [Collections.Generic.List[object]]::new() }
                    $probeProc = [pscustomobject]@{ HasExited = $true }
                    $probeProc | Add-Member ScriptMethod WaitForExit { param([int]$Ms); return $true }
                    $probeProc | Add-Member ScriptMethod Dispose { }
                    function Start-IsolatedTestProcess {
                        param($Session, $Argument, [switch]$ExpectedTermination)
                        $scope = $Argument.Split('=')[1]
                        $stateDir = Join-Path $Session.RunRoot "LeaseTests\$scope"
                        if ($ExpectedTermination) {
                            [void][IO.Directory]::CreateDirectory((Join-Path $stateDir 'documents'))
                            [IO.File]::WriteAllText((Join-Path $stateDir 'holder-ready'), '1001')
                            [IO.File]::WriteAllText((Join-Path $stateDir 'terminate-holder'), 'go')
                            $resText = if ($lCase -ceq 'FailedResultText') { 'PASS: step1 FAIL: step2' } else { 'PASS: inert lease ok' }
                            [IO.File]::WriteAllText((Join-Path $stateDir 'result.txt'), $resText)
                            $id = @{ Id = 1001L; Path = 'holder.exe'; StartTicks = 1L; Verified = $true; ExpectedTermination = $true; Process = $null }
                            $Session.Processes.Add($id)
                            return $id
                        }
                        $id = @{ Id = 1002L; Path = 'probe.exe'; StartTicks = 2L; Verified = $true; ExpectedTermination = $false; Process = $probeProc }
                        $Session.Processes.Add($id)
                        return $id
                    }
                    function Get-IsolatedTestProcess { param($Identity); return $null }
                    function Stop-IsolatedTestProcess { param($Session, $Identity); $null = $Session.Processes.Remove($Identity) }
                    function Assert-IsolatedTestExit { param($Identity); $Identity.ExitCode = 0 }
                    function Close-IsolatedTestProcess { param($Session, $Identity); $null = $Session.Processes.Remove($Identity) }
                    function Assert-IsolatedTestRunOwnership {
                        param($Session)
                        if ($lCase -in @('OwnershipFailure', 'PrimaryPlusEvidenceFault')) { throw $lPrimary }
                    }
                    function Write-Warning { param([string]$Message); $lWarnings.Add($Message) }
                    $caught = $null
                    try {
                        try { Invoke-LeaseProbe $lSession -TimeoutSeconds 5 | ForEach-Object { $lEmitted.Add($_) } } catch { $caught = $_ }
                    }
                    finally {
                        if ([IO.File]::Exists($blockingProto)) { [IO.File]::SetAttributes($blockingProto, [IO.FileAttributes]::Normal) }
                    }
                    if ($lCase -ceq 'FailedResultText') {
                        if (!$caught -or $caught.ToString() -notlike '*Packaged multi-process lease test failed.*' -or $lEmitted.Count -ne 0) {
                            throw "Invoke-LeaseProbe emitted PASS/result on FAIL text: $caught | emitted=$($lEmitted -join '|')"
                        }
                    }
                    elseif ($lCase -ceq 'OwnershipFailure') {
                        if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $lPrimary) -or $lEmitted.Count -ne 0) {
                            throw "Invoke-LeaseProbe emitted PASS before ownership validation or lost primary error: $caught | emitted=$($lEmitted -join '|')"
                        }
                    }
                    elseif ($lCase -ceq 'PassWithReadOnlyEvidenceFault') {
                        if (!$caught -or $caught.ToString() -notlike '*Could not preserve lease protocol evidence*' -or
                            $caught.ToString() -notlike '*lease-protocol*' -or $lEmitted.Count -ne 0) {
                            throw "Invoke-LeaseProbe emitted PASS over ReadOnly lease-protocol copy fault or lost blocked path identity: $caught | emitted=$($lEmitted -join '|')"
                        }
                    }
                    elseif ($lCase -ceq 'PrimaryPlusEvidenceFault') {
                        if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $lPrimary) -or
                            $lEmitted.Count -ne 0 -or $lWarnings.Count -ne 1 -or
                            $lWarnings[0] -notlike '*Could not preserve lease protocol evidence*' -or
                            $lWarnings[0] -notlike '*lease-protocol*') {
                            throw "Invoke-LeaseProbe lost primary error or evidence warning: $caught | warnings=$($lWarnings -join '; ')"
                        }
                    }
                    else {
                        if ($caught -or $lEmitted.Count -ne 1 -or $lEmitted[0] -cne 'PASS: inert lease ok' -or
                            ![IO.File]::Exists((Join-Path $lRoot 'lease-protocol\result.txt'))) {
                            throw "Invoke-LeaseProbe clean pass failed or missed output/evidence: $caught | emitted=$($lEmitted -join '|')"
                        }
                    }
                }
            }
        }
        $contractChecks.Add('Actual IsolatedTestPackage Wait/Complete-Activation, Start-Package, Invoke-Phase, and Invoke-LeaseProbe preserve primary ErrorRecord and enforce post-cleanup PASS publication')
    }

    # 12. DisplayScaleSettings.ps1 (Set-DisplayScalePercent inner Collapse finally)
    & {
        $dsErrors = $null
        $dsAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/DisplayScaleSettings.ps1'), [ref]$null, [ref]$dsErrors)
        if ($dsErrors.Count) { throw 'DisplayScaleSettings.ps1 has parse errors.' }
        $collapseTries = @($dsAst.FindAll({
            param($n)
            $n -is [Management.Automation.Language.TryStatementAst] -and
            $n.Finally -and $n.Finally.Extent.Text.Contains('$expand.Collapse()')
        }, $true))
        if ($collapseTries.Count -ne 1 -or $collapseTries[0].CatchClauses.Count -ne 1) {
            throw "Expected 1 guarded inner Collapse try/catch/finally block in DisplayScaleSettings.ps1; found $($collapseTries.Count)."
        }
        $collapseBlock = [scriptblock]::Create("`$selectFailed = `$false`ntry { . `$innerAction }`n" + $collapseTries[0].CatchClauses[0].Extent.Text + "`nfinally " + $collapseTries[0].Finally.Extent.Text)
        $dsWarnings = [Collections.Generic.List[string]]::new()
        $dsPrimary = [InvalidOperationException]::new('PRIMARY_SCALE_SELECT_SENTINEL')
        $expand = [pscustomobject]@{ FailCollapse = $true; Calls = 0 }
        $expand | Add-Member ScriptMethod Collapse {
            $this.Calls++
            if ($this.FailCollapse) { throw [InvalidOperationException]::new('CLEANUP_SCALE_COLLAPSE_SENTINEL') }
        }
        function Write-Warning { param([string]$Message); $dsWarnings.Add($Message) }
        $innerAction = { throw $dsPrimary }
        $dsCaught = $null
        try { . $collapseBlock } catch { $dsCaught = $_ }
        if (!$dsCaught -or ![object]::ReferenceEquals($dsCaught.Exception, $dsPrimary) -or
            $expand.Calls -ne 1 -or $dsWarnings.Count -ne 1 -or $dsWarnings[0] -notlike '*CLEANUP_SCALE_COLLAPSE_SENTINEL*') {
            throw "DisplayScaleSettings Set-DisplayScalePercent masked primary failure during Collapse: $dsCaught | warnings=$($dsWarnings -join '; ')"
        }
        $dsWarnings.Clear()
        $innerAction = { }
        $dsPassCaught = $null
        try { . $collapseBlock } catch { $dsPassCaught = $_ }
        if (!$dsPassCaught -or $dsPassCaught.Exception.GetBaseException().Message -cne 'CLEANUP_SCALE_COLLAPSE_SENTINEL' -or $dsWarnings.Count -ne 0) {
            throw "DisplayScaleSettings Set-DisplayScalePercent suppressed pass-mode Collapse failure: $dsPassCaught"
        }
        $expand.FailCollapse = $false
        $dsCleanCaught = $null
        try { . $collapseBlock } catch { $dsCleanCaught = $_ }
        if ($dsCleanCaught -or $expand.Calls -ne 3 -or $dsWarnings.Count -ne 0) {
            throw "DisplayScaleSettings Set-DisplayScalePercent clean pass failed: $dsCleanCaught"
        }
        $contractChecks.Add('Actual DisplayScaleSettings Set-DisplayScalePercent Collapse finally preserves primary ErrorRecord and propagates pass-mode Collapse faults')
    }

    # 13. PackagedAppProcess.ps1 (Stop-PackagedAppProcesses evidence Add-Content failure isolation)
    & {
        $papErrors = $null
        $papAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/PackagedAppProcess.ps1'), [ref]$null, [ref]$papErrors)
        if ($papErrors.Count) { throw 'PackagedAppProcess.ps1 has parse errors.' }
        $stopFn = $papAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Stop-PackagedAppProcesses' }, $false)
        if (!$stopFn) { throw 'Stop-PackagedAppProcesses not found.' }
        . ([scriptblock]::Create($stopFn.Extent.Text))
        $papBase = Join-Path $fixtureRoot 'packaged-process-cleanup-[literal]'
        [void][IO.Directory]::CreateDirectory($papBase)
        foreach ($papCase in @('PrimaryPlusReadOnlyEvidenceFault', 'PassPlusReadOnlyEvidenceFault', 'CleanPass')) {
            & {
                $evFile = Join-Path $papBase "$papCase.jsonl"
                if ($papCase -ne 'CleanPass') {
                    [IO.File]::WriteAllText($evFile, '')
                    [IO.File]::SetAttributes($evFile, [IO.FileAttributes]::ReadOnly)
                }
                $papWarnings = [Collections.Generic.List[string]]::new()
                function Write-Warning { param([string]$Message); $papWarnings.Add($Message) }
                $proc = [pscustomobject]@{
                    Id = 707; Path = 'inert-app.exe'; StartTime = [DateTime]::UtcNow
                    HasExited = $true; ExitCode = $(if ($papCase -ceq 'PrimaryPlusReadOnlyEvidenceFault') { 13 } else { 0 })
                }
                $proc | Add-Member ScriptMethod WaitForExit { param([int]$Ms); return $true }
                $proc | Add-Member ScriptMethod Kill { throw 'Unexpected Kill on exited inert handle.' }
                $completed = [Collections.Generic.HashSet[object]]::new()
                $caught = $null
                try {
                    try { Stop-PackagedAppProcesses @($proc) $completed $evFile $papCase ([Collections.Generic.HashSet[object]]::new()) } catch { $caught = $_ }
                }
                finally {
                    if ([IO.File]::Exists($evFile)) { [IO.File]::SetAttributes($evFile, [IO.FileAttributes]::Normal) }
                }
                if ($papCase -ceq 'PrimaryPlusReadOnlyEvidenceFault') {
                    if (!$caught -or $caught.ToString() -notlike '*0x0000000D*' -or
                        $papWarnings.Count -ne 1 -or $papWarnings[0] -notlike '*Could not append packaged process exit evidence*') {
                        throw "Stop-PackagedAppProcesses masked primary exit failure during evidence append: $caught | warnings=$($papWarnings -join '; ')"
                    }
                }
                elseif ($papCase -ceq 'PassPlusReadOnlyEvidenceFault') {
                    if (!$caught -or $caught.ToString() -notlike '*PassPlusReadOnlyEvidenceFault.jsonl*' -or $papWarnings.Count -ne 0) {
                        throw "Stop-PackagedAppProcesses suppressed pass-mode evidence append failure or lost blocked path identity: $caught"
                    }
                }
                else {
                    if ($caught -or $papWarnings.Count -ne 0 -or ![IO.File]::Exists($evFile) -or !$completed.Contains($proc)) {
                        throw "Stop-PackagedAppProcesses clean pass failed: $caught"
                    }
                }
            }
        }
        $contractChecks.Add('Actual PackagedAppProcess Stop-PackagedAppProcesses isolates evidence write failures without masking primary process errors')
    }

    # 14. Test.ps1 (Invoke-ReportedTest and outer try/catch/finally results.json write fault isolation)
    & {
        $testHarness = Get-DriverCleanupHarness 'scripts/Test.ps1'
        $reportedFn = $testHarness.Ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Invoke-ReportedTest' }, $false)
        if (!$reportedFn) { throw 'Invoke-ReportedTest not found in Test.ps1.' }
        $tBase = Join-Path $fixtureRoot 'test-runner-cleanup-[literal]'
        [void][IO.Directory]::CreateDirectory($tBase)
        # 14a. Invoke-ReportedTest
        foreach ($rtCase in @('PrimaryPlusResultsFault', 'PassPlusResultsFault', 'CleanPass')) {
            & {
                . ([scriptblock]::Create($reportedFn.Extent.Text))
                $reportRoot = Join-Path $tBase "reported-$rtCase"
                [void][IO.Directory]::CreateDirectory($reportRoot)
                $resPath = Join-Path $reportRoot 'results.json'
                if ($rtCase -ne 'CleanPass') {
                    [IO.File]::WriteAllText($resPath, 'readonly-blocker')
                    [IO.File]::SetAttributes($resPath, [IO.FileAttributes]::ReadOnly)
                }
                $reports = [Collections.Generic.List[object]]::new()
                $rtWarnings = [Collections.Generic.List[string]]::new()
                $rtEmitted = [Collections.Generic.List[object]]::new()
                $rtPrimary = [InvalidOperationException]::new('PRIMARY_REPORTED_TEST_SENTINEL')
                function Write-Host { param($Object) }
                function Write-Warning { param([string]$Message); $rtWarnings.Add($Message) }
                $caught = $null
                try {
                    try {
                        $act = if ($rtCase -ceq 'PrimaryPlusResultsFault') { { throw $rtPrimary } } else { { } }
                        Invoke-ReportedTest 'InertGroup' $act | ForEach-Object { $rtEmitted.Add($_) }
                    } catch { $caught = $_ }
                }
                finally {
                    if ([IO.File]::Exists($resPath)) { [IO.File]::SetAttributes($resPath, [IO.FileAttributes]::Normal) }
                }
                if ($rtCase -ceq 'PrimaryPlusResultsFault') {
                    if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $rtPrimary) -or
                        $rtWarnings.Count -ne 1 -or $rtWarnings[0] -notlike '*Could not write test results.json*' -or
                        @($rtEmitted | Where-Object { $_ -like 'PASS*' }).Count -ne 0) {
                        throw "Test.ps1 Invoke-ReportedTest masked primary error or emitted PASS: $caught | warnings=$($rtWarnings -join '; ') | emitted=$($rtEmitted -join '|')"
                    }
                }
                elseif ($rtCase -ceq 'PassPlusResultsFault') {
                    if (!$caught -or $caught.ToString() -notlike '*results.json*' -or
                        $caught.ToString() -notlike "*reported-$rtCase*" -or $rtWarnings.Count -ne 0 -or
                        @($rtEmitted | Where-Object { $_ -like 'PASS*' }).Count -ne 0 -or
                        $reports[0].Status -cne 'FAIL') {
                        throw "Test.ps1 Invoke-ReportedTest emitted PASS or suppressed results.json write fault: $caught | status=$($reports[0].Status) | emitted=$($rtEmitted -join '|')"
                    }
                }
                else {
                    if ($caught -or $rtWarnings.Count -ne 0 -or $rtEmitted.Count -ne 1 -or $rtEmitted[0] -notlike 'PASS InertGroup*' -or
                        ![IO.File]::Exists($resPath)) {
                        throw "Test.ps1 Invoke-ReportedTest clean pass failed: $caught | emitted=$($rtEmitted -join '|')"
                    }
                }
            }
        }
        # 14b. Outer Test.ps1 try/catch/finally
        foreach ($otCase in @('PrimaryPlusResultsFault', 'PassPlusResultsFault', 'CleanPass')) {
            & {
                $reportRoot = Join-Path $tBase "outer-$otCase"
                [void][IO.Directory]::CreateDirectory($reportRoot)
                $resPath = Join-Path $reportRoot 'results.json'
                if ($otCase -ne 'CleanPass') {
                    [IO.File]::WriteAllText($resPath, 'readonly-blocker')
                    [IO.File]::SetAttributes($resPath, [IO.FileAttributes]::ReadOnly)
                }
                $Suite = 'Integration'
                $selected = @('GroupA', 'GroupB')
                $reports = [Collections.Generic.List[object]]::new()
                $reports.Add([ordered]@{ Name = 'GroupA'; Status = $(if ($otCase -ceq 'PrimaryPlusResultsFault') { 'FAIL' } else { 'PASS' }); DurationMilliseconds = 1; Error = $null })
                $primaryFailure = $null
                $reportError = $null
                $otWarnings = [Collections.Generic.List[string]]::new()
                $otEmitted = [Collections.Generic.List[object]]::new()
                $otPrimary = [InvalidOperationException]::new('PRIMARY_TEST_OUTER_SENTINEL')
                function Write-Warning { param([string]$Message); $otWarnings.Add($Message) }
                $bodyAction = if ($otCase -ceq 'PrimaryPlusResultsFault') { { throw $otPrimary } } else { { $reports.Add([ordered]@{ Name = 'GroupB'; Status = 'PASS'; DurationMilliseconds = 1; Error = $null }) } }
                $caught = $null
                try {
                    try { . $testHarness.Harness | ForEach-Object { $otEmitted.Add($_) } } catch { $caught = $_ }
                }
                finally {
                    if ([IO.File]::Exists($resPath)) { [IO.File]::SetAttributes($resPath, [IO.FileAttributes]::Normal) }
                }
                if ($otEmitted.Count -ne 1 -or $otEmitted[0] -cne "Test report: $reportRoot") {
                    throw "Test.ps1 outer finally skipped report path announcement ($otCase): $($otEmitted -join '|')"
                }
                if ($otCase -ceq 'PrimaryPlusResultsFault') {
                    if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $otPrimary) -or
                        $otWarnings.Count -ne 1 -or $otWarnings[0] -notlike '*Could not write final test results.json*' -or
                        $reports.Count -ne 2 -or $reports[1].Status -cne 'NOT_RUN') {
                        throw "Test.ps1 outer finally masked primary error or lost NOT_RUN/warning: $caught | warnings=$($otWarnings -join '; ')"
                    }
                }
                elseif ($otCase -ceq 'PassPlusResultsFault') {
                    if (!$caught -or $caught.ToString() -notlike '*results.json*' -or
                        $caught.ToString() -notlike "*outer-$otCase*" -or $otWarnings.Count -ne 0) {
                        throw "Test.ps1 outer finally suppressed pass-mode results.json write fault or lost blocked path identity: $caught"
                    }
                }
                else {
                    if ($caught -or $otWarnings.Count -ne 0 -or ![IO.File]::Exists($resPath)) {
                        throw "Test.ps1 outer clean pass failed: $caught"
                    }
                }
            }
        }
        $contractChecks.Add('Actual Test.ps1 Invoke-ReportedTest and outer try/catch/finally isolate results.json write faults without masking primary errors or emitting false PASS')
    }
} $checks

# Scope the registration boundary to this script; no OS registration is read or
# changed. The current process is queried only; termination uses an inert guard.
function Get-AppxPackage {
    param([string] $Name)
    if ($Name -ne 'Notepads.Editor.Tests') { throw 'Unexpected package query.' }
    return $probeRegistration
}

$runId = [Guid]::NewGuid().ToString('N')
$sentinel = Join-Path $fixtureRoot 'runner-sentinel.txt'
[IO.File]::WriteAllText($sentinel, $runId)
$ownedRegistration = [pscustomobject]@{ PackageFullName = 'Synthetic.Test'; InstallLocation = $fixtureRoot }
$probeRegistration = $ownedRegistration
$session = @{
    Package = $ownedRegistration; Layout = $fixtureRoot; RunRoot = $fixtureRoot; RunId = $runId; Root = $fixtureRoot; Phase = 0
    PriorDirectories = @($fixtureRoot); Before = @{}
    Processes = [Collections.Generic.List[object]]::new()
}
$session.Before[$sentinel] = (Get-FileHash -LiteralPath ('FileSystem::' + $sentinel) -Algorithm SHA256).Hash
Assert-IsolatedTestRunOwnership $session
Assert-IsolatedTestPreservation $session
$checks.Add('Valid owned registration, sentinel and prior data are accepted')

$listedGroups = @(& (Join-Path $repo 'scripts/Test.ps1') -Suite Integration -List)
$documents = @($listedGroups | Where-Object Group -eq 'Documents')
$formats = @($listedGroups | Where-Object Group -eq 'DocumentFormatPerformance')
if ($documents.Count -ne 1 -or !$documents[0].Default -or $documents[0].Performance -or
    $documents[0].Phases -ne '--document-content, --document-drafts, --document-save-all, --document-close, --documents' -or
    $formats.Count -ne 1 -or $formats[0].Default -or !$formats[0].Performance -or $formats[0].Phases -ne '--document-format-performance') {
    throw 'Document correctness phases must all be present, with format performance opt-in.'
}
$checks.Add('Document coverage survives per-process isolation and format performance stays explicit')
$longLines = @($listedGroups | Where-Object Group -eq 'LongLines')
$longLinePerformance = @($listedGroups | Where-Object Group -eq 'LongLinePerformance')
if ($longLines.Count -ne 1 -or !$longLines[0].Default -or $longLines[0].Performance -or $longLines[0].Phases -ne '--long-lines' -or
    $longLinePerformance.Count -ne 1 -or $longLinePerformance[0].Default -or !$longLinePerformance[0].Performance -or
    $longLinePerformance[0].Phases -ne '--long-line-scroll') {
    throw 'Long-line correctness/performance groups are not reproducible through the unified runner.'
}
$checks.Add('Generated long-line correctness is default and performance is explicit')
Expect-Rejection 'External long-line input cannot silently affect correctness groups' '*requires*LongLinePerformance*' {
    & (Join-Path $repo 'scripts/Test.ps1') -Suite Integration -Group LongLines -LongLineInputPath ('FileSystem::' + $sentinel)
}
$missingLongLineInput = Join-Path $fixtureRoot ([Guid]::NewGuid().ToString('N') + '-missing.html')
Expect-Rejection 'Missing long-line input rejects before build/registration' '*Long-line input file is missing*' {
    & (Join-Path $repo 'scripts/Test.ps1') -Suite Integration -Group LongLinePerformance -LongLineInputPath ('FileSystem::' + $missingLongLineInput)
}
Expect-Rejection 'Isolated runner rejects input for unrelated phases before registration' '*requires the --long-line-scroll phase*' {
    & (Join-Path $repo 'scripts/Test-IsolatedUwp.ps1') -TestArguments '--editor' -LongLineInputPath ('FileSystem::' + $sentinel)
}
Expect-Rejection 'Isolated runner rejects missing input before registration' '*Long-line input file is missing*' {
    & (Join-Path $repo 'scripts/Test-IsolatedUwp.ps1') -TestArguments '--long-line-scroll' -LongLineInputPath ('FileSystem::' + $missingLongLineInput)
}
Expect-Rejection 'Raw external phase cannot consume an ambient package input' '*Use --long-line-scroll with -LongLineInputPath*' {
    & (Join-Path $repo 'scripts/Test-IsolatedUwp.ps1') -TestArguments '--long-line-scroll-external'
}

& {
    # Exercise the real session initializer without registering a package. Its
    # retained hashes must distinguish real NTFS entries with case-only parents.
    $start = (Get-Command Start-IsolatedTestPackage).ScriptBlock.Ast
    $initializer = $start.Body.Find({ param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
        $node.Left.VariablePath.UserPath -ceq 'session'
    }, $false)
    if (!$initializer) { throw 'The runner session initializer was not found.' }
    $retained = & ([scriptblock]::Create($initializer.Right.Extent.Text))
    $caseRoot = Join-Path $fixtureRoot 'case-sensitive-retention'
    [IO.Directory]::CreateDirectory($caseRoot) | Out-Null
    if (!('RunnerCaseSensitiveDirectory' -as [type])) {
        Add-Type @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class RunnerCaseSensitiveDirectory {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref uint data, uint size);
    public static void Enable(string path) {
        using var handle = CreateFileW(path, 0x100, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception();
        uint enabled = 1;
        if (!SetFileInformationByHandle(handle, 23, ref enabled, 4)) throw new Win32Exception();
    }
}
'@
    }
    [RunnerCaseSensitiveDirectory]::Enable($caseRoot)
    $lower = Join-Path ([IO.Directory]::CreateDirectory((Join-Path $caseRoot 'parent')).FullName) 'note.txt'
    $upper = Join-Path ([IO.Directory]::CreateDirectory((Join-Path $caseRoot 'PARENT')).FullName) 'note.txt'
    [IO.File]::WriteAllText($lower, 'lower content')
    [IO.File]::WriteAllText($upper, 'different upper content')
    $retained.PriorDirectories = @($caseRoot)
    foreach ($file in Get-ChildItem -Force -LiteralPath ('FileSystem::' + $caseRoot) -File -Recurse) {
        $retained.Before[$file.FullName] = (Get-FileHash -LiteralPath ('FileSystem::' + $file.FullName) -Algorithm SHA256).Hash
    }
    if ($retained.Before.Count -ne 2 -or $retained.Before[$lower] -ceq $retained.Before[$upper]) {
        throw 'Case-sensitive retained file paths were merged.'
    }
    Assert-IsolatedTestPreservation $retained
    $roundTrip = $retained.Before | ConvertTo-Json | ConvertFrom-Json -AsHashtable
    if ($roundTrip.Count -ne 2 -or $roundTrip[$lower] -cne $retained.Before[$lower] -or
        $roundTrip[$upper] -cne $retained.Before[$upper]) { throw 'Retained case-sensitive evidence lost an entry.' }
    $checks.Add('Retained data and JSON evidence distinguish case-sensitive parent entries')
    foreach ($path in @($lower, $upper)) {
        $original = [IO.File]::ReadAllBytes($path)
        try {
            [IO.File]::AppendAllText($path, ' changed')
            Expect-Rejection "Changed retained case-sensitive entry $([IO.Path]::GetDirectoryName($path))" `
                '*Pre-existing test data changed*' { Assert-IsolatedTestPreservation $retained }
        }
        finally { [IO.File]::WriteAllBytes($path, $original) }
        Assert-IsolatedTestPreservation $retained
    }
}

$session.Completed = $true
Expect-Rejection 'Completed session cannot launch more work' '*already completed*' { Assert-IsolatedTestRunOwnership $session }
$session.Completed = $false

[IO.File]::WriteAllText($sentinel, 'changed')
Expect-Rejection 'Changed sentinel' '*owned test sentinel changed*' { Assert-IsolatedTestRunOwnership $session }
Expect-Rejection 'Changed retained data' '*Pre-existing test data changed*' { Assert-IsolatedTestPreservation $session }
[IO.File]::WriteAllText($sentinel, $runId)
$probeRegistration = [pscustomobject]@{ PackageFullName = 'Foreign.Test'; InstallLocation = $fixtureRoot }
Expect-Rejection 'Foreign registration' '*isolated test registration changed*' { Assert-IsolatedTestRunOwnership $session }
$probeRegistration = $null
Expect-Rejection 'Missing registration' '*isolated test registration changed*' { Assert-IsolatedTestRunOwnership $session }
$probeRegistration = $ownedRegistration

$currentProcess = Get-Process -Id $PID
$null = $currentProcess.Handle
$identity = @{ Id = $PID; Path = $currentProcess.Path; StartTicks = $currentProcess.StartTime.ToUniversalTime().Ticks; Verified = $true; ExpectedTermination = $false; Process = $currentProcess }
$null = Get-IsolatedTestProcess $identity
$checks.Add('Exact current process identity is accepted without mutation')
# Protect the runner itself even if a regression removes the rejection guard.
$killGuard = [pscustomobject]@{ HasExited = $false }
$killGuard | Add-Member ScriptMethod Kill { throw 'A runner contract attempted to terminate its parent.' }
$identity.Process = $killGuard
Expect-Rejection 'Ordinary process cannot be forcibly counted as PASS' '*forced termination cannot count as PASS*' { Stop-IsolatedTestProcess $session $identity }
$identity.Process = $currentProcess
$identity.Verified = $false
Expect-Rejection 'Unverified PID' '*left untouched*' { Get-IsolatedTestProcess $identity }
$identity.Verified = $true
$identity.StartTicks++
Expect-Rejection 'Reused PID with different creation time' '*left untouched*' { Get-IsolatedTestProcess $identity }
$currentProcess.Dispose()

# Exit may occur after the retained-handle check but during the separate PID
# metadata lookup. Only the verified handle may establish that the process ended;
# live mismatches and live query failures must still be rejected.
& {
    function Get-Process { param($Id, $ErrorAction); return $observation }
    foreach ($missingPath in @($false, $true)) {
        foreach ($exitsDuringQuery in @($false, $true)) {
            $retained = [pscustomobject]@{ HasExited = $false }
            $observation = [pscustomobject]@{ Retained = $retained; Exits = $exitsDuringQuery; MissingPath = $missingPath; Disposed = $false }
            $observation | Add-Member ScriptProperty Path {
                $this.Retained.HasExited = $this.Exits
                if ($this.MissingPath) { return $null }
                return 'changed executable'
            }
            $observation | Add-Member ScriptMethod Dispose { $this.Disposed = $true }
            $identity = @{ Id = 123; Path = 'owned executable'; StartTicks = 1L; Verified = $true; Process = $retained }
            $name = "PID metadata race (path unavailable=$missingPath, process exits=$exitsDuringQuery)"
            if ($exitsDuringQuery) {
                if ($null -ne (Get-IsolatedTestProcess $identity)) { throw "$name returned an exited process." }
                $checks.Add($name)
            }
            else {
                Expect-Rejection $name '*left untouched*' { Get-IsolatedTestProcess $identity }
            }
            if (!$observation.Disposed) { throw "$name leaked its metadata probe." }
        }
    }
}

function New-ExitedProcessFixture([int] $ExitCode) {
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:SystemRoot 'System32/cmd.exe'))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardInput = $true
    # Keep the child alive until the limited handle has captured its identity.
    # Windows can no longer query its image once an immediate exit has finished.
    foreach ($argument in @('/d', '/q', '/c', "set /p fixtureReady= & exit $ExitCode")) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $retained = $null
    try {
        $retained = [IsolatedTestProcess]::new($process.Id)
        $identity = @{ Id = $process.Id; Path = $retained.Path; StartTicks = $retained.StartTime.Ticks; Verified = $true; ExpectedTermination = $false; Process = $retained }
        $process.StandardInput.WriteLine('ready')
        $process.StandardInput.Close()
        if (!$process.WaitForExit(5000)) { $process.Kill(); throw 'Private exit-code fixture timed out.' }
        return $identity
    }
    catch { if ($retained) { $retained.Dispose() }; throw }
    finally {
        if (!$process.HasExited) { $process.Kill(); $null = $process.WaitForExit(5000) }
        $process.Dispose()
    }
}

# A live private child verifies wait, identity and termination through the same
# limited handle. The exited-child fixtures also dispose the launcher object.
$childStart = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
$childStart.UseShellExecute = $false
$childStart.CreateNoWindow = $true
$childStart.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$childStart.RedirectStandardInput = $true
foreach ($argument in @('-NoLogo', '-NoProfile', '-Command', '[Console]::ReadLine() | Out-Null')) { $childStart.ArgumentList.Add($argument) }
$child = [Diagnostics.Process]::Start($childStart)
$retained = $null
try {
    $retained = [IsolatedTestProcess]::new($child.Id)
    if ($retained.Path -ne $childStart.FileName -or $retained.StartTime.Ticks -ne $child.StartTime.ToUniversalTime().Ticks -or
        $retained.WaitForExit(0)) { throw 'Retained process metadata or live wait is incorrect.' }
    $checks.Add('Limited process handle preserves executable, creation time and live state')
    Expect-Rejection 'A live process has no final exit code' '*still running*' { $retained.get_ExitCode() }
    $retained.Kill()
    if (!$retained.WaitForExit(5000) -or $retained.get_ExitCode() -ne -1) { throw 'Exact-handle termination or exit-code observation failed.' }
    $checks.Add('Limited process handle terminates only its owned child and retains the exit code')
}
finally {
    if ($retained) { $retained.Dispose() }
    if (!$child.HasExited) { $child.Kill(); $null = $child.WaitForExit(5000) }
    $child.Dispose()
}

# The child has exited before the first poll: a fresh Get-Process lookup cannot
# supply its exit code. The actual phase must use the retained process handle.
& {
    function Start-IsolatedTestProcess {
        param($Session, $Argument)
        $identity = New-ExitedProcessFixture $fixtureExitCode
        $Session.Processes.Add($identity)
        [IO.File]::WriteAllText((Join-Path $Session.RunRoot 'results.txt'), 'PASS: completed assertion')
        @{ Phase = $Argument; Status = 'PASS' } | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $Session.RunRoot 'report.json'))
        return $identity
    }
    $fixtureExitCode = 0
    Invoke-IsolatedTestPhase $session '--fixture' | Out-Null
    if ($session.Processes.Count) { throw 'A successful phase retained its process handle.' }
    $checks.Add('Published PASS plus zero process exit succeeds and closes the handle')
    $fixtureExitCode = 17
    try {
        Expect-Rejection 'Published PASS plus nonzero process exit' '*exited with code 17*' { Invoke-IsolatedTestPhase $session '--fixture' }
        $failedPhase = $session.Phase
        foreach ($name in @('results.txt', 'report.json', 'process.json')) {
            if (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $fixtureRoot "phase-$failedPhase-$name")))) {
                throw "Failed process exit lost its $name evidence."
            }
        }
        $savedProcess = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $fixtureRoot "phase-$failedPhase-process.json")) -Raw | ConvertFrom-Json
        if ($savedProcess.ExitCode -ne 17) { throw 'Failed phase exit code was not preserved.' }
        [IO.File]::WriteAllText((Join-Path $session.RunRoot 'results.txt'), 'PASS: later cleanup')
        if ((Get-Content -LiteralPath ('FileSystem::' + (Join-Path $fixtureRoot "phase-$failedPhase-results.txt")) -Raw) -ne 'PASS: completed assertion') {
            throw 'Cleanup overwrote failed phase evidence.'
        }
        $checks.Add('Failed phase preserves report, result and exit code before cleanup replaces protocol files')
        $failed = $session.Processes[0]
        $failed.ExpectedTermination = $true
        Assert-IsolatedTestExit $failed
        $checks.Add('Only explicitly expected termination bypasses exit-code rejection')
    }
    finally { foreach ($pending in $session.Processes.ToArray()) { Close-IsolatedTestProcess $session $pending } }
    $fixtureExitCode = 1
    try { Expect-Rejection 'Unclassified exit code one remains a failure' '*exited with code 1*' { Invoke-IsolatedTestPhase $session '--fixture' } }
    finally { foreach ($pending in $session.Processes.ToArray()) { Close-IsolatedTestProcess $session $pending } }
}

# Hold the junction itself without delete sharing. Cleanup must stop the exact
# phase process before it can delete the parked link and leave the target intact.
foreach ($readOnlyProtocol in @($false, $true)) {
& {
    $phaseName = if ($readOnlyProtocol) { 'document-timeout-readonly-protocol' } else { 'document-timeout' }
    $phaseRoot = (New-Item -ItemType Directory -Path ('FileSystem::' + (Join-Path $fixtureRoot $phaseName))).FullName
    $timedSession = $session.Clone()
    $timedSession.RunRoot = $phaseRoot
    $timedSession.Root = $phaseRoot
    $timedSession.Executable = (Get-Process -Id $PID).Path
    $timedSession.Processes = [Collections.Generic.List[object]]::new()
    $fixture = @{ Child = $null; BrokerRoot = $null; ReadOnlyProtocol = $readOnlyProtocol }
    $timeoutWarnings = [Collections.Generic.List[string]]::new()
    function Write-Warning { param([string] $Message); $timeoutWarnings.Add($Message) }
    function Start-IsolatedTestProcess {
        param($Session, $Argument)
        $grants = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $Session.RunRoot 'document-grants.json')) -Raw | ConvertFrom-Json
        if ($grants.fixtureName -notmatch '^NotepadsBrokered-[a-f0-9]{32}$' -or !$grants.canonical -or !$grants.casing) {
            throw 'The timed-out fixture did not publish the required private single-file grants.'
        }
        $fixture.BrokerRoot = Join-Path ([IO.Path]::GetTempPath()) $grants.fixtureName
        if (![IO.File]::Exists((Join-Path $fixture.BrokerRoot 'canonical.txt'))) { throw 'Missing external broker fixture.' }
        $start = [Diagnostics.ProcessStartInfo]::new($Session.Executable)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        $start.RedirectStandardInput = $true
        $start.WorkingDirectory = $Session.RunRoot
        $holdLink = @'
$ErrorActionPreference = 'Stop'
Add-Type -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);' -Name LinkHandle -Namespace RunnerFixture
[IO.Directory]::Move('document-retarget', 'document-parked')
[IO.File]::WriteAllText('document-parked/target.txt', 'target stays intact')
$handle = [RunnerFixture.LinkHandle]::CreateFileW('document-parked', 0, 3, [IntPtr]::Zero, 3, 0x02200000, [IntPtr]::Zero)
if ($handle.IsInvalid) { throw [ComponentModel.Win32Exception]::new() }
try {
    [IO.File]::WriteAllText('progress.txt', 'holding parked junction')
    [Console]::ReadLine() | Out-Null
}
finally { $handle.Dispose() }
'@
        foreach ($argument in @('-NoLogo', '-NoProfile', '-Command', $holdLink)) { $start.ArgumentList.Add($argument) }
        $fixture.Child = [Diagnostics.Process]::Start($start)
        $identity = Register-IsolatedTestProcess $Session $fixture.Child.Id
        $ready = Join-Path $Session.RunRoot 'progress.txt'
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while (![IO.File]::Exists($ready)) {
            if ($fixture.Child.HasExited -or [DateTime]::UtcNow -ge $deadline) { throw 'Private child failed to hold the parked junction.' }
            Start-Sleep -Milliseconds 25
        }
        if ($fixture.ReadOnlyProtocol) {
            [IO.File]::SetAttributes((Join-Path $Session.RunRoot 'document-grants.json'), [IO.FileAttributes]::ReadOnly)
        }
        return $identity
    }
    try {
        $timeoutCheck = if ($readOnlyProtocol) { 'A document timeout survives protocol cleanup failure' } else { 'A timed-out document phase preserves its timeout' }
        Expect-Rejection $timeoutCheck '*Test phase timed out: --documents*' {
            Invoke-IsolatedTestPhase $timedSession '--documents' -TimeoutSeconds 0
        }
        if (!$fixture.Child.HasExited -or $timedSession.Processes.Count) { throw 'Document timeout retained its child or process handle.' }
        $protocol = Join-Path $phaseRoot 'document-grants.json'
        $expectedWarningCount = if ($readOnlyProtocol) { 1 } else { 0 }
        if ($timeoutWarnings.Count -ne $expectedWarningCount -or
            ($readOnlyProtocol -and (!$timeoutWarnings[0].StartsWith('Could not clean up all document test fixtures: Remove document grant protocol: ') -or
                !$timeoutWarnings[0].Contains($protocol, [StringComparison]::Ordinal)))) {
            throw "Document timeout produced unexpected cleanup warnings: $($timeoutWarnings -join '; ')"
        }
        if ([IO.Directory]::Exists($fixture.BrokerRoot) -or [IO.File]::Exists($protocol) -ne $readOnlyProtocol) {
            throw 'Document timeout did not attempt external broker fixture and protocol cleanup.'
        }
        $progress = Join-Path $timedSession.Root "phase-$($timedSession.Phase)-progress.txt"
        $process = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $timedSession.Root "phase-$($timedSession.Phase)-process.json")) -Raw | ConvertFrom-Json
        if ([IO.File]::ReadAllText($progress) -ne 'holding parked junction' -or $process.ProcessId -ne $fixture.Child.Id -or $process.ExitCode -ne -1) {
            throw 'Document timeout lost the original progress or exact process evidence.'
        }
        $remainingLinks = @(Get-ChildItem -LiteralPath ('FileSystem::' + $phaseRoot) -Force -Attributes ReparsePoint)
        $remainingTargetLinks = @(Get-ChildItem -LiteralPath ('FileSystem::' + (Join-Path $phaseRoot 'document-targets')) -Force -Attributes ReparsePoint)
        if ($remainingLinks.Count -or $remainingTargetLinks.Count -or
            [IO.File]::ReadAllText((Join-Path $phaseRoot 'document-targets/target.txt')) -ne 'target stays intact') {
            throw 'Document timeout did not remove its fixture links and preserve their target.'
        }
        if ($readOnlyProtocol) { $checks.Add('Read-only protocol cleanup failure preserves the timeout, removes remaining fixture links and retains their target') }
        else { $checks.Add('Document timeout releases a locked parked junction, retains its target and preserves phase evidence') }
    }
    finally {
        if ($fixture.Child) {
            $fixture.Child.StandardInput.Close()
            if (!$fixture.Child.WaitForExit(5000)) { $fixture.Child.Kill(); $null = $fixture.Child.WaitForExit(5000) }
            $fixture.Child.Dispose()
        }
        foreach ($pending in $timedSession.Processes.ToArray()) { Close-IsolatedTestProcess $timedSession $pending }
        $protocol = Join-Path $phaseRoot 'document-grants.json'
        if ([IO.File]::Exists($protocol)) {
            [IO.File]::SetAttributes($protocol, [IO.FileAttributes]::Normal)
            [IO.File]::Delete($protocol)
        }
    }
}
}

& {
    function Start-IsolatedTestProcess {
        param($Session, $Argument, [switch] $ExpectedTermination)
        $scope = $Argument.Split('=')[1]
        $state = Join-Path $Session.RunRoot "LeaseTests/$scope"
        if ($ExpectedTermination) {
            New-Item -ItemType Directory -Path ('FileSystem::' + (Join-Path $state 'documents')) -Force | Out-Null
            [IO.File]::WriteAllText((Join-Path $state 'holder-ready'), '4294967294')
            [IO.File]::WriteAllText((Join-Path $state 'terminate-holder'), '')
            [IO.File]::WriteAllText((Join-Path $state 'result.txt'), 'PASS: lease assertions completed')
            $identity = @{ Id = 4294967294L; ExpectedTermination = $true; Process = $null }
        }
        else { $identity = New-ExitedProcessFixture 19 }
        $Session.Processes.Add($identity)
        return $identity
    }
    function Stop-IsolatedTestProcess {
        param($Session, $Identity)
        if (!$Identity.ExpectedTermination) { throw 'Unexpected forced termination in the lease fixture.' }
        $null = $Session.Processes.Remove($Identity)
    }
    try { Expect-Rejection 'Lease probe PASS plus nonzero process exit' '*exited with code 19*' { Invoke-LeaseProbe $session } }
    finally { foreach ($pending in $session.Processes.ToArray()) { Close-IsolatedTestProcess $session $pending } }
}

& {
    . (Join-Path $repo 'scripts/EditorTestSession.ps1')
    function Complete-IsolatedTestPackage { param($Session); $Session.Completed = $true }
    $interactive = @{ ProcessIdentity = New-ExitedProcessFixture 0; Processes = [Collections.Generic.List[object]]::new() }
    try {
        Expect-Rejection 'Interactive early zero exit without shutdown acknowledgement' '*before shutdown was acknowledged*' { Stop-EditorTestSession $interactive }
    }
    finally { $interactive.ProcessIdentity.Process.Dispose() }
    # Simulate the command acknowledgement boundary; the actual shutdown code
    # still waits on and validates a real failed child process.
    function Get-IsolatedTestProcess { param($Identity); return $Identity.Process }
    function Invoke-EditorTestCommand { return @{} }
    $interactive = @{ ProcessIdentity = New-ExitedProcessFixture 23; Processes = [Collections.Generic.List[object]]::new() }
    try { Expect-Rejection 'Interactive acknowledged shutdown with nonzero exit' '*exited with code 23*' { Stop-EditorTestSession $interactive } }
    finally { $interactive.ProcessIdentity.Process.Dispose() }
}

# Publish only from the process-observation boundary: the real poll has already
# seen no response/result. Actual exited child handles still supply exit codes.
& {
    function Start-IsolatedTestProcess {
        param($Session, $Argument)
        $identity = New-ExitedProcessFixture $publication.ExitCode
        $Session.Processes.Add($identity)
        return $identity
    }
    function Get-IsolatedTestProcess {
        param($Identity)
        $publication.Checks++
        $result = Join-Path $session.RunRoot 'results.txt'
        if (Test-Path -LiteralPath ('FileSystem::' + $result)) { throw 'Phase fixture did not reach the absent-result boundary.' }
        if ($publication.Result) {
            [IO.File]::WriteAllText($result, $publication.Result)
            if ($publication.Report) {
                $publication.Report | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $session.RunRoot 'report.json'))
            }
        }
        return $null
    }
    foreach ($case in @(
        @{ Name = 'Phase result published during exit observation succeeds'; ExitCode = 0; Result = 'PASS: late completion'; Report = @{ Phase = '--publication'; Status = 'PASS' } },
        @{ Name = 'Phase exit without its result is rejected'; ExitCode = 0; Error = '*exited without a result*' },
        @{ Name = 'Late phase result cannot hide nonzero exit'; ExitCode = 29; Result = 'PASS: late completion'; Report = @{ Phase = '--publication'; Status = 'PASS' }; Error = '*exited with code 29*' },
        @{ Name = 'Late phase result requires its completion report'; ExitCode = 0; Result = 'PASS: late completion'; Error = '*omitted its structured completion report*' },
        @{ Name = 'Late phase result rejects a report for another phase'; ExitCode = 0; Result = 'PASS: late completion'; Report = @{ Phase = '--other'; Status = 'PASS' }; Error = '*Isolated phase failed*' },
        @{ Name = 'Late phase result rejects failed report status'; ExitCode = 0; Result = 'PASS: late completion'; Report = @{ Phase = '--publication'; Status = 'FAIL' }; Error = '*Isolated phase failed*' },
        @{ Name = 'Late phase result rejects failed result content'; ExitCode = 0; Result = "PASS: earlier assertion`nFAIL: later assertion"; Report = @{ Phase = '--publication'; Status = 'PASS' }; Error = '*Isolated phase failed*' }
    )) {
        $publication = $case.Clone()
        $publication.Checks = 0
        try {
            if ($case.Error) { Expect-Rejection $case.Name $case.Error { Invoke-IsolatedTestPhase $session '--publication' } }
            else {
                Invoke-IsolatedTestPhase $session '--publication' | Out-Null
                if ($session.Processes.Count) { throw 'Late phase completion retained its process handle.' }
                $checks.Add($case.Name)
            }
            if ($publication.Checks -ne 1) { throw 'Phase fixture did not exercise exactly one exit-observation boundary.' }
        }
        finally { foreach ($pending in $session.Processes.ToArray()) { Close-IsolatedTestProcess $session $pending } }
    }
}

& {
    . (Join-Path $repo 'scripts/EditorTestSession.ps1')
    function Complete-IsolatedTestPackage {
        param($Session)
        [IO.File]::WriteAllText((Join-Path $Session.RunRoot 'results.txt'), 'PASS: fixture cleanup')
        $Session.Completed = $true
    }
    function Get-IsolatedTestProcess {
        param($Identity)
        $publication.Checks++
        if ($publication.Checks -lt $publication.ExitCheck) { return $Identity.Process }
        $command = Join-Path $interactive.Channel 'command-0001.txt'
        $response = Join-Path $interactive.Channel 'response-0001.txt'
        if (!(Test-Path -LiteralPath ('FileSystem::' + $command)) -or (Test-Path -LiteralPath ('FileSystem::' + $response))) {
            throw 'Interactive fixture did not reach the pending current-command boundary.'
        }
        if ($publication.Response) {
            $name = if ($publication.StaleResponse) { 'response-0000.txt' } else { 'response-0001.txt' }
            [IO.File]::WriteAllText((Join-Path $interactive.Channel $name), $publication.Response)
        }
        if ($publication.Fatal) { [IO.File]::WriteAllText((Join-Path $interactive.Channel 'fatal.txt'), 'Fixture fatal failure') }
        return $null
    }
    foreach ($case in @(
        @{ Name = 'Exit ACK published during exit observation succeeds'; Command = 'exit'; ExitCode = 0; Response = "OK`n" },
        @{ Name = 'Exit observation without an ACK is rejected'; Command = 'exit'; ExitCode = 0; Error = '*Isolated editor process exited*' },
        @{ Name = 'Exit observation cannot reuse a prior command ACK'; Command = 'exit'; ExitCode = 0; Response = "OK`n"; StaleResponse = $true; Error = '*Isolated editor process exited*' },
        @{ Name = 'Late exit ACK cannot hide nonzero exit'; Command = 'exit'; ExitCode = 31; Response = "OK`n"; Result = 'FAIL: unhandled fixture exception'; Error = '*exited with code 31*' },
        @{ Name = 'Late exit response must acknowledge success'; Command = 'exit'; ExitCode = 0; Response = "ERROR`nFixture command failure"; Error = '*Fixture command failure*' },
        @{ Name = 'Late exit ACK cannot hide fatal evidence'; Command = 'exit'; ExitCode = 0; Response = "OK`n"; Fatal = $true; Error = '*Fixture fatal failure*' },
        @{ Name = 'Ordinary command response cannot authorize process exit'; Command = 'snapshot'; ExitCode = 0; Response = "OK`n"; Error = '*Isolated editor process exited*' }
    )) {
        $channel = Join-Path $fixtureRoot ('interactive-publication-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path ('FileSystem::' + $channel) -Force | Out-Null
        $runRoot = Join-Path $channel 'data'
        New-Item -ItemType Directory -Path ('FileSystem::' + $runRoot) -Force | Out-Null
        $interactive = @{
            ProcessIdentity = New-ExitedProcessFixture $case.ExitCode
            Processes = [Collections.Generic.List[object]]::new()
            Channel = $channel; Root = $channel; RunRoot = $runRoot; Sequence = 0
        }
        $interactive.Processes.Add($interactive.ProcessIdentity)
        $publication = $case.Clone()
        $publication.Checks = 0
        $publication.ExitCheck = if ($case.Command -ceq 'exit') { 3 } else { 2 }
        if ($case.Result) { [IO.File]::WriteAllText((Join-Path $runRoot 'results.txt'), $case.Result) }
        try {
            $action = {
                if ($case.Command -ceq 'exit') { Stop-EditorTestSession $interactive }
                else { Invoke-EditorTestCommand $interactive $case.Command }
            }
            if ($case.Error) { Expect-Rejection $case.Name $case.Error $action }
            else {
                & $action
                if (!$interactive.Completed -or $interactive.Processes.Count) { throw 'Acknowledged shutdown did not finish cleanup and release its handle.' }
                $checks.Add($case.Name)
            }
            if ($publication.Checks -ne $publication.ExitCheck) { throw 'Interactive fixture missed its exact exit-observation boundary.' }
            if ($case.Command -ceq 'exit') {
                $preserved = Join-Path $channel 'interactive-results.txt'
                if ($case.Result) {
                    if ((Get-Content -LiteralPath ('FileSystem::' + $preserved) -Raw) -cne $case.Result) {
                        throw 'Interactive exception evidence was not preserved before cleanup.'
                    }
                    $checks.Add('Interactive exception evidence survives cleanup replacing results.txt')
                }
                elseif (Test-Path -LiteralPath ('FileSystem::' + $preserved)) { throw 'Cleanup evidence was mistaken for an interactive exception.' }
                if ((Get-Content -LiteralPath ('FileSystem::' + (Join-Path $runRoot 'results.txt')) -Raw) -cne 'PASS: fixture cleanup') {
                    throw 'Interactive fixture did not exercise cleanup replacing results.txt.'
                }
            }
        }
        finally { foreach ($pending in $interactive.Processes.ToArray()) { Close-IsolatedTestProcess $interactive $pending } }
    }
}

& {
    function Get-IsolatedTestProcess {
        param($Identity)
        $publication.Checks++
        if (Test-Path -LiteralPath ('FileSystem::' + $publication.Marker)) { throw 'Lease fixture did not reach the absent-marker boundary.' }
        if ($publication.Publish) { [IO.File]::WriteAllText($publication.Marker, 'PASS: late lease completion') }
        return $null
    }
    foreach ($case in @(
        @{ Name = 'Terminal lease marker published during exit observation succeeds'; MarkerName = 'result.txt'; Publish = $true; ExitCode = 0 },
        @{ Name = 'Lease exit without its terminal marker is rejected'; MarkerName = 'result.txt'; ExitCode = 0; Error = '*exited before result.txt*' },
        @{ Name = 'Late terminal lease marker cannot hide nonzero exit'; MarkerName = 'result.txt'; Publish = $true; ExitCode = 37; Error = '*exited with code 37*' },
        @{ Name = 'Late holder readiness still requires a live process'; MarkerName = 'holder-ready'; Publish = $true; ExitCode = 0; Error = '*exited before holder-ready*' },
        @{ Name = 'Late termination request still requires a live process'; MarkerName = 'terminate-holder'; Publish = $true; ExitCode = 0; Error = '*exited before terminate-holder*' }
    )) {
        $state = Join-Path $fixtureRoot ('lease-publication-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path ('FileSystem::' + $state) -Force | Out-Null
        $lease = @{ Processes = [Collections.Generic.List[object]]::new() }
        $identity = New-ExitedProcessFixture $case.ExitCode
        $lease.Processes.Add($identity)
        $publication = $case.Clone()
        $publication.Checks = 0
        $publication.Marker = Join-Path $state $case.MarkerName
        try {
            $action = {
                Wait-LeaseMarker $lease $state $case.MarkerName ([DateTime]::UtcNow.AddSeconds(1))
                Assert-IsolatedTestExit $identity
            }
            if ($case.Error) { Expect-Rejection $case.Name $case.Error $action }
            else { & $action; $checks.Add($case.Name) }
            if ($publication.Checks -ne 1) { throw 'Lease fixture missed its exact exit-observation boundary.' }
        }
        finally { Close-IsolatedTestProcess $lease $identity }
    }
}

& {
    # Load only helper functions, never the automation script's desktop setup.
    # The inert UIA method throws before any fallback input can be reached if a
    # regression moves the entry guard after SetFocus. Native types stay unloaded.
    $tokens = $null
    $parseErrors = $null
    $automation = [Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $repo 'scripts/Test-EditorAutomation.ps1'), [ref] $tokens, [ref] $parseErrors)
    if ($parseErrors.Count) { throw "Automation script did not parse: $parseErrors" }
    $focus = @($automation.FindAll({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Focus-Editor'
    }, $false))
    if ($focus.Count -ne 1) { throw 'Expected one production Focus-Editor function.' }
    . ([scriptblock]::Create($focus[0].Extent.Text))
    function Assert-EditorForeground {
        if (!$interruption.Foreground) { throw 'Fixture foreground was interrupted.' }
        if (!$interruption.Idle) { throw 'Fixture physical input is held.' }
    }
    function Invoke-EditorTestCommand { throw 'The interrupted focus fixture reached a command.' }
    $element = [pscustomobject]@{ FocusCalls = 0 }
    $element | Add-Member ScriptMethod SetFocus {
        $this.FocusCalls++
        throw 'The interrupted focus fixture reached UIA SetFocus.'
    }
    foreach ($interruption in @(
        @{ Foreground = $false; Idle = $true; Name = 'Lost foreground rejects child focus'; Error = '*Fixture foreground was interrupted*' },
        @{ Foreground = $true; Idle = $false; Name = 'Held physical input rejects child focus'; Error = '*Fixture physical input is held*' }
    )) {
        Expect-Rejection $interruption.Name $interruption.Error { Focus-Editor }
        if ($element.FocusCalls -ne 0) { throw 'Focus was mutated before interruption was rejected.' }
    }

    # Exercise the actual keyboard helpers with inert input endpoints. No native
    # driver is loaded: a regression can record an attempted injection, but cannot
    # send Ctrl+Escape (or any other key) to the desktop running these contracts.
    $keyboardBoundary = [pscustomobject]@{
        Alive = $true; Idle = $true; Foreground = $true; PopupCount = 1
        Inputs = [Collections.Generic.List[string]]::new()
        PopupObservations = [Collections.Generic.List[int]]::new()
    }
    $keyboardBoundary | Add-Member ScriptMethod RequireIdle {
        if (!$this.Idle) { throw 'Fixture physical input is held.' }
    }
    $keyboardBoundary | Add-Member ScriptMethod Key {
        param($ProcessId, $Key, $Control, $Shift, $Alt = $false)
        if (!$this.Foreground) { throw 'Fixture foreground was interrupted.' }
        $this.Inputs.Add("key|$ProcessId|$Key|$Control|$Shift|$Alt")
        if ($Key -eq 0x1b) { $this.PopupCount = 0 }
    }
    $keyboardBoundary | Add-Member ScriptMethod Type {
        param($ProcessId, $Text)
        if (!$this.Foreground) { throw 'Fixture foreground was interrupted.' }
        $this.Inputs.Add("text|$ProcessId|$Text")
    }
    function Assert-EditorTestAlive {
        param($Session)
        if (!$keyboardBoundary.Alive) { throw 'Fixture editor exited.' }
    }
    function Wait-EditorState {
        param([scriptblock] $Condition, [string] $Label)
        Assert-EditorTestAlive $session
        $state = @{ openPopups = [string] $keyboardBoundary.PopupCount }
        $keyboardBoundary.PopupObservations.Add($keyboardBoundary.PopupCount)
        if (!(& $Condition $state)) { throw "Fixture popup state does not satisfy: $Label" }
        return $state
    }
    $session = @{ ProcessId = 42 }
    $element = [pscustomobject]@{ Current = [pscustomobject]@{ HasKeyboardFocus = $true } }
    $toolsTarget = [pscustomobject]@{ Current = [pscustomobject]@{ HasKeyboardFocus = $true } }
    foreach ($name in @('Assert-EditorKeyboardTarget', 'Send-EditorKey', 'Send-EditorText', 'Close-EditorContextMenu')) {
        $functions = @($automation.FindAll({
            param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
        }, $false))
        if ($functions.Count -ne 1) { throw "Expected one production $name function." }
        $body = $functions[0].Extent.Text.Replace('[EditorAutomationInput]::', '$keyboardBoundary.').
            Replace('[PackagedAppDriver]::', '$keyboardBoundary.')
        . ([scriptblock]::Create($body))
    }
    foreach ($case in @(
        @{ Name = 'Editor key'; Action = { Send-EditorKey 0x27 $true $true }; Expected = 'key|42|39|True|True|False'; EditorFocus = $true },
        @{ Name = 'Editor text'; Action = { Send-EditorText 'אX' }; Expected = 'text|42|אX'; EditorFocus = $true },
        @{ Name = 'Tools Ctrl+Enter'; Action = { Send-EditorKey 0x0d $true -Target $toolsTarget }; Expected = 'key|42|13|True|False|False'; EditorFocus = $false; Target = $toolsTarget },
        @{ Name = 'Tools Alt+D'; Action = { Send-EditorKey 0x44 -Alt $true -Target $toolsTarget }; Expected = 'key|42|68|False|False|True'; EditorFocus = $false; Target = $toolsTarget },
        @{ Name = 'Menu Escape'; Action = { Close-EditorContextMenu }; Expected = 'key|42|27|False|False|False'; EditorFocus = $false }
    )) {
        $element.Current.HasKeyboardFocus = $case.EditorFocus
        $keyboardBoundary.Idle = $false
        Expect-Rejection "$($case.Name) rejects held physical input" '*Fixture physical input is held*' $case.Action
        $keyboardBoundary.Idle = $true
        $keyboardBoundary.Foreground = $false
        Expect-Rejection "$($case.Name) rejects lost foreground" '*Fixture foreground was interrupted*' $case.Action
        $keyboardBoundary.Foreground = $true
        $keyboardBoundary.Alive = $false
        Expect-Rejection "$($case.Name) rejects an exited editor" '*Fixture editor exited*' $case.Action
        $keyboardBoundary.Alive = $true
        if ($case.EditorFocus) {
            $element.Current.HasKeyboardFocus = $false
            Expect-Rejection "$($case.Name) rejects lost child focus" '*Editor focus changed*' $case.Action
            $element.Current.HasKeyboardFocus = $true
        }
        if ($case.Target) {
            $case.Target.Current.HasKeyboardFocus = $false
            Expect-Rejection "$($case.Name) rejects lost tools focus" '*Editor focus changed*' $case.Action
            $case.Target.Current.HasKeyboardFocus = $true
        }
        if ($keyboardBoundary.Inputs.Count) { throw "$($case.Name) injected input before rejecting interruption." }
        $keyboardBoundary.PopupObservations.Clear()
        & $case.Action
        if ($keyboardBoundary.Inputs.Count -ne 1 -or $keyboardBoundary.Inputs[0] -cne $case.Expected) {
            throw "$($case.Name) did not forward exactly the requested input to the owned target."
        }
        if ($case.Name -eq 'Menu Escape') {
            if ($keyboardBoundary.PopupObservations.Count -ne 2 -or
                $keyboardBoundary.PopupObservations[0] -ne 1 -or $keyboardBoundary.PopupObservations[1] -ne 0) {
                throw 'Menu dismissal must observe an open popup before Escape and its removal afterward.'
            }
            $checks.Add('Menu dismissal observes popup opening and visual-tree removal around guarded Escape')
        }
        $checks.Add("$($case.Name) forwards guarded input with the appropriate child focus")
        $keyboardBoundary.Inputs.Clear()
    }

    # Prevent a new test case or finally block from bypassing these boundaries.
    foreach ($call in $automation.FindAll({
        param($node)
        $node -is [Management.Automation.Language.InvokeMemberExpressionAst] -and
        $node.Expression -is [Management.Automation.Language.TypeExpressionAst] -and
        $node.Expression.TypeName.FullName -eq 'PackagedAppDriver' -and $node.Member.Value -in @('Key', 'Type')
    }, $true)) {
        $owner = $call.Parent
        while ($owner -and $owner -isnot [Management.Automation.Language.FunctionDefinitionAst]) { $owner = $owner.Parent }
        if (!$owner -or $owner.Name -notin @('Send-EditorKey', 'Send-EditorText', 'Close-EditorContextMenu')) {
            throw "Keyboard injection bypasses the guarded helpers at line $($call.Extent.StartLineNumber)."
        }
    }
    $checks.Add('All physical keyboard call sites use the guarded helpers, including menu cleanup')
}

& {
    # Execute the actual declined-prelaunch driver with inert activation/process
    # boundaries. A receipt alone must never mask a live or failed process.
    $ast = [Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $repo 'scripts/Test-AppLifecycle.ps1'), [ref]$null, [ref]$null)
    foreach ($name in @('Check', 'Assert-FrameworkExitMarker', 'Check-DeclinedPrelaunch', 'Send-Command')) {
        $definition = $ast.Find({ param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
        }, $false)
        $body = $definition.Extent.Text.Replace('[PreservingUwpTestLauncher]', '[LifecycleContractLauncher]')
        . ([scriptblock]::Create($body.Replace('[IO.File]::Move(', '[LifecycleContractFiles]::Move(').
            Replace('[IO.File]::Replace(', '[LifecycleContractFiles]::Replace(')))
    }
    $activationAst = [Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $repo 'scripts/IsolatedTestPackage.ps1'), [ref]$null, [ref]$null)
    $startActivation = $activationAst.Find({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Start-IsolatedTestActivation'
    }, $false)
    . ([scriptblock]::Create($startActivation.Extent.Text.Replace('[PreservingUwpTestLauncher]', '[LifecycleContractLauncher]')))
    if (!('LifecycleContractLauncher' -as [type])) {
        Add-Type @'
public static class LifecycleContractLauncher {
    public static string Root, Receipt;
    public static bool Exiting;
    public static System.Threading.Tasks.Task<uint> LaunchAsync(string app, string arguments, uint options) {
        System.IO.File.WriteAllText(System.IO.Path.Combine(Root, "lifecycle-42-declined-0001.json"), Receipt);
        if (Exiting) System.IO.File.WriteAllText(System.IO.Path.Combine(Root, "framework-exiting-42.txt"), "123");
        return System.Threading.Tasks.Task.FromResult(42u);
    }
}
public static class LifecycleContractFiles {
    public static int Failures, Code, Moves;
    private static void BeforePublication() {
        Moves++;
        if (Failures-- > 0) throw new System.IO.IOException("Command publication rejected", unchecked((int)0x80070000) | Code);
    }
    public static void Move(string source, string target) {
        BeforePublication();
        System.IO.File.Move(source, target);
    }
    public static void Replace(string source, string target, string backup) {
        BeforePublication();
        System.IO.File.Replace(source, target, backup);
    }
}
'@
    }
    function Assert-IsolatedTestRunOwnership { param($Session) }
    function Register-IsolatedTestProcess {
        param($Session, $ProcessId, $ExpectedStartTicks)
        $identity = @{ Id = $ProcessId; StartTicks = 123L; Verified = $true; Process = $observation; ExpectedTermination = $false }
        $Session.Processes.Add($identity)
        return $identity
    }
    foreach ($case in @(
        @{ Name = 'Natural successful decline'; Exited = $true; Framework = $true; ExpectedCode = 0; Code = 0; Error = '' },
        @{ Name = 'Framework-defined exit code'; Exited = $true; Framework = $true; ExpectedCode = 1; Code = 1; Error = '' },
        @{ Name = 'Receipt with live process'; Exited = $false; Framework = $true; ExpectedCode = 0; Code = 0; Error = '*did not exit naturally*' },
        @{ Name = 'Receipt with failed process'; Exited = $true; Framework = $true; ExpectedCode = 0; Code = 1; Error = '*differs from the framework control*' },
        @{ Name = 'Receipt without framework shutdown'; Exited = $true; Framework = $false; ExpectedCode = 0; Code = 0; Error = '*did not acknowledge framework shutdown*' }
    )) {
        $root = Join-Path $fixtureRoot $case.Name
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + (Join-Path $root 'data')) -Force
        $session = @{ Root = $root; Layout = $root; RunRoot = (Join-Path $root 'data'); RunId = 'fixture';
            Package = @{ PackageFamilyName = 'fixture' }; Processes = [Collections.Generic.List[object]]::new(); FrameworkExitCode = $case.ExpectedCode }
        $observation = [pscustomobject]@{ HasExited = $case.Exited; Code = $case.Code; Disposed = $false }
        $observation | Add-Member ScriptMethod WaitForExit { param($Timeout); return $this.HasExited }
        $observation | Add-Member ScriptMethod get_ExitCode { return $this.Code }
        $observation | Add-Member ScriptMethod Dispose { $this.Disposed = $true }
        [LifecycleContractLauncher]::Root = $session.RunRoot
        [LifecycleContractLauncher]::Exiting = $case.Framework
        [LifecycleContractLauncher]::Receipt = @{ ProcessId = 42; StartTicks = 123L; HasWorkspace = $false;
            Primary = $false; Visible = $false; ClipboardFlushes = 0; SettingsBefore = 'same'; SettingsAfter = 'same' } | ConvertTo-Json
        if ($case.Error) {
            Expect-Rejection $case.Name $case.Error { Check-DeclinedPrelaunch }
            if ($session.Processes.Count -ne 1 -or $observation.Disposed) { throw 'A failed decline escaped owned process cleanup.' }
        }
        else {
            Check-DeclinedPrelaunch
            if ($session.Processes.Count -ne 0 -or !$observation.Disposed) { throw 'A successful decline retained its process handle.' }
            $checks.Add($case.Name)
        }
    }
    function Get-IsolatedTestProcess { param($Identity); return $Identity }
    function Start-Sleep { param($Milliseconds) }
    $session = @{ RunRoot = (Join-Path $fixtureRoot 'command-replacement') }
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $session.RunRoot)
    $identity = @{ Id = 42 }
    $command = Join-Path $session.RunRoot 'lifecycle-42-command.txt'
    [IO.File]::WriteAllText($command, 'old')
    [LifecycleContractFiles]::Failures = 1
    [LifecycleContractFiles]::Code = 32
    [LifecycleContractFiles]::Moves = 0
    Send-Command $identity new-window
    if ([IO.File]::ReadAllText($command) -ne '1:new-window' -or [LifecycleContractFiles]::Moves -ne 2) {
        throw 'A transient reader lock did not publish exactly one complete command.'
    }
    $checks.Add('Atomic lifecycle command replacement retries transient reader locks')
    [LifecycleContractFiles]::Failures = 1
    [LifecycleContractFiles]::Code = 1175
    [LifecycleContractFiles]::Moves = 0
    Send-Command $identity reuse-window
    if ([IO.File]::ReadAllText($command) -ne '2:reuse-window' -or [LifecycleContractFiles]::Moves -ne 2) {
        throw 'ReplaceFile could not republish a staged command after a transient removal failure.'
    }
    $checks.Add('Lifecycle command replacement retries ERROR_UNABLE_TO_REMOVE_REPLACED')
    [LifecycleContractFiles]::Failures = 1
    [LifecycleContractFiles]::Code = 5
    [LifecycleContractFiles]::Moves = 0
    Expect-Rejection 'Non-sharing command I/O error' '*Command publication rejected*' { Send-Command $identity exit }
    if ([IO.File]::ReadAllText($command) -ne '2:reuse-window' -or [LifecycleContractFiles]::Moves -ne 1) {
        throw 'A non-sharing publication error was retried or changed the previous command.'
    }

    & {
        # Exercise the real Windows I/O boundary as well as the injected errors.
        # File.Move(overwrite: true) reports ACCESS_DENIED for an open destination,
        # not the sharing violation simulated above. Hold the observer's actual
        # File.ReadAllText sharing mode until the publisher backs off once.
        $send = $ast.Find({ param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Send-Command'
        }, $false)
        . ([scriptblock]::Create($send.Extent.Text))
        $session = @{ RunRoot = (Join-Path $fixtureRoot 'real-command-replacement') }
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + $session.RunRoot)
        $identity = @{ Id = 42 }
        $command = Join-Path $session.RunRoot 'lifecycle-42-command.txt'
        $publication = @{ Sleeps = 0; Reader = $null; Path = $command }
        function Start-Sleep {
            param([int] $Milliseconds)
            if ($Milliseconds -ne 25 -or ++$publication.Sleeps -ne 1 -or !$publication.Reader) {
                throw 'Command publication retried beyond the held reader.'
            }
            if ($publication.Reader.ReadToEnd() -cne '1:new-window' -or
                [IO.File]::ReadAllText($publication.Path) -cne '1:new-window') {
                throw 'Failed publication changed the complete previous command.'
            }
            $publication.Reader.Dispose()
        }
        Send-Command $identity new-window
        if ([IO.File]::ReadAllText($command) -cne '1:new-window' -or $publication.Sleeps) {
            throw 'First command publication did not create the complete command directly.'
        }
        $checks.Add('Lifecycle first command publication creates the complete file')
        $publication.Reader = [IO.StreamReader]::new([IO.File]::OpenRead($command))
        try { Send-Command $identity reuse-window }
        finally { $publication.Reader.Dispose() }
        if ($publication.Sleeps -ne 1 -or [IO.File]::ReadAllText($command) -cne '2:reuse-window' -or
            (Test-Path -LiteralPath ('FileSystem::' + ($command + '.tmp')))) {
            throw 'The actual Windows reader lock prevented complete command replacement after release.'
        }
        $checks.Add('Lifecycle command replacement survives a real Windows reader lock')

        [IO.File]::SetAttributes($command, [IO.FileAttributes]::ReadOnly)
        try {
            $failure = $null
            try { Send-Command $identity exit } catch { $failure = $_.Exception.GetBaseException() }
            if (!$failure -or ($failure.HResult -band 0xffff) -ne 5) {
                throw 'A read-only command destination did not report access denied.'
            }
            if ($publication.Sleeps -ne 1 -or [IO.File]::ReadAllText($command) -cne '2:reuse-window') {
                throw 'A genuine access denial was retried or changed the previous command.'
            }
            $checks.Add('Read-only command destination is rejected without retry or data loss')
        }
        finally { [IO.File]::SetAttributes($command, [IO.FileAttributes]::Normal) }
    }
}

$manifestSource = Join-Path $repo 'tests/IntegrationTests/Package.appxmanifest'
if ($manifestSource -notin @(Get-TestSourceFiles App)) { throw 'App build discovery omits Package.appxmanifest.' }
$checks.Add('App source discovery includes its package manifest')
foreach ($relative in @('tests/IntegrationTests/Package.appxmanifest', 'tests/IntegrationTests/IntegrationTests.csproj',
    'tests/IntegrationTests/Directory.Build.props', 'src/Notepads.App/Composition/InstanceRouter.cs',
    'src/Notepads.App/App.xaml.cs', 'tests/IntegrationTests/Lifecycle/LifecycleProgram.cs')) {
    if ((Join-Path $repo $relative) -notin @(Get-TestSourceFiles Lifecycle)) {
        throw "Lifecycle build discovery omits $relative."
    }
}
$checks.Add('Lifecycle source discovery includes the real activation path and package/project inputs')
$markdownSourceRoot = [IO.Path]::GetFullPath((Join-Path $repo 'src/Notepads.Markdown')) + [IO.Path]::DirectorySeparatorChar
foreach ($profile in @('Unit', 'Headless')) {
    if (@(Get-TestSourceFiles $profile | Where-Object { $_.StartsWith($markdownSourceRoot, [StringComparison]::OrdinalIgnoreCase) }).Count) {
        throw "$profile source discovery entered the native Markdown module."
    }
}
$checks.Add('Unit and Headless source identity remain independent of the native Markdown module')
$unitSources = @(Get-TestSourceFiles Unit)
foreach ($relative in @('src/Notepads.App/Presentation/Controls/Markdown/Source/MarkdownDirtySpan.cs',
    'src/Notepads.App/Presentation/Controls/Markdown/Images/MarkdownDataImage.cs',
    'src/Notepads.App/Presentation/Controls/Markdown/Scrolling/MarkdownFollowCoordinator.cs',
    'src/Notepads.App/Presentation/Controls/TextEditor/MarkdownViewportSample.cs',
    'src/Notepads.App/Presentation/Controls/TextEditor/MarkdownSearchMatch.cs')) {
    if ((Join-Path $repo $relative) -notin $unitSources) { throw "Unit build discovery omits $relative." }
}
$checks.Add('Unit source identity includes the linked Markdown host files')
$sourceMarkdownPayload = @('Notepads.Markdown.dll', 'Notepads.Markdown.winmd', 'Notepads.Markdown.pri',
    'Notepads.Markdown/Themes/Generic.xaml') | ForEach-Object { [pscustomobject]@{ PackagePath = $_ } }
Assert-TestMarkdownRecipe $sourceMarkdownPayload
foreach ($relative in @($sourceMarkdownPayload.PackagePath)) {
    Expect-Rejection "Missing Markdown source payload $relative" "*requires one $relative*found 0*" {
        Assert-TestMarkdownRecipe @($sourceMarkdownPayload | Where-Object PackagePath -ne $relative)
    }
    Expect-Rejection "Duplicate Markdown source payload $relative" "*requires one $relative*found 2*" {
        Assert-TestMarkdownRecipe (@($sourceMarkdownPayload) + @([pscustomobject]@{ PackagePath = $relative.ToUpperInvariant().Replace('/', '\') }))
    }
}
foreach ($relative in @('Notepads.Markdown/Unexpected.dll', 'Notepads.Markdown.Unsupported.dll',
    'Notepads.Markdown/Themes/Other.xaml')) {
    Expect-Rejection "Unexpected Markdown package payload $relative" '*Unexpected source Markdown recipe asset:*' {
        Assert-TestMarkdownRecipe (@($sourceMarkdownPayload) + @([pscustomobject]@{ PackagePath = $relative }))
    }
}
foreach ($relative in @('../Unexpected.dll', '/Unexpected.dll', '\Unexpected.dll', 'C:/Unexpected.dll',
    'Assets/../Unexpected.dll', 'Assets/./Unexpected.dll', 'Assets//Unexpected.dll', 'Assets/Unexpected.dll.',
    'Assets/Unexpected.dll ', 'Assets/Unexpected:stream', 'Assets/Unexpected?.dll', 'Assets/', '')) {
    Expect-Rejection "Invalid package destination [$relative]" '*Invalid app recipe package path:*' {
        Assert-TestMarkdownRecipe (@($sourceMarkdownPayload) + @([pscustomobject]@{ PackagePath = $relative }))
    }
}
Expect-Rejection 'Duplicate unrelated package destination ignores case and separators' '*Duplicate app recipe package path:*' {
    Assert-TestMarkdownRecipe (@($sourceMarkdownPayload) + @([pscustomobject]@{ PackagePath = 'Assets/Other.dll' },
        [pscustomobject]@{ PackagePath = 'assets\OTHER.dll' }))
}
$otherAppPayload = @('Notepads.Markdown.Projection.dll', 'WinUIEditor.dll', 'Microsoft.UI.Xaml.winmd',
    'Microsoft.Graphics.Canvas.dll', 'Microsoft.Web.WebView2.Core.dll', 'OtherApp.Component.dll',
    'ThirdPartyNotices/Notepads.Markdown/LICENSE') | ForEach-Object { [pscustomobject]@{ PackagePath = $_ } }
Assert-TestMarkdownRecipe (@($sourceMarkdownPayload) + @($otherAppPayload))
$checks.Add('Markdown recipes require each native/metadata/PRI/template asset once, allow the Debug projection and unrelated app dependencies, and reject unexpected module assets or invalid/duplicate destinations')
& {
    $inputRepo = Join-Path $fixtureRoot 'manifest-inputs'
    foreach ($relative in @('scripts', 'src', 'tests/Shared', 'tests/IntegrationTests/App')) {
        New-Item -ItemType Directory -Path ('FileSystem::' + (Join-Path $inputRepo $relative)) -Force | Out-Null
    }
    Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'scripts/TestBuildIdentity.ps1')) -Destination ('FileSystem::' + (Join-Path $inputRepo 'scripts/TestBuildIdentity.ps1'))
    Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'scripts/DevBuildTools.ps1')) -Destination ('FileSystem::' + (Join-Path $inputRepo 'scripts/DevBuildTools.ps1'))
    . (Join-Path $inputRepo 'scripts/TestBuildIdentity.ps1')
    $inputManifest = Join-Path $inputRepo 'tests/IntegrationTests/Package.appxmanifest'
    [IO.File]::WriteAllText($inputManifest, '<Package Identity="before" />')
    $generatedInputs = @(
        'src/ARM64/Release/WinUIEditor/WinUIEditor.dll',
        'src/x64/Debug/WinUIEditor/WinUIEditor.pdb',
        'src/Win32/Release/WinUIEditor/WinUIEditor.lib',
        'src/Release/WinUIEditor/WinUIEditor.dll',
        'src/Notepads.Editor/WinUIEditor/ARM64/Release/Editor.obj',
        'src/Notepads.Editor/WinUIEditor/Generated Files/Editor.g.h',
        'src/_buildUwp/ARM64/Release/Editor.obj',
        'src/_buildWinUI3/x64/Debug/Editor.obj',
        'src/Notepads.App/AppPackages/Product.msix',
        'src/Notepads.App/BundleArtifacts/Product.msixbundle',
        'src/Notepads.App/bin/Release/Product.dll',
        'src/Notepads.App/obj/Release/Product.g.cs',
        'src/Notepads.Markdown/target/x86_64-pc-windows-msvc/release/core.lib',
        'src/Notepads.Markdown/crates/markdown-math/target/release/math.lib',
        'src/Notepads.Markdown/scripts/code-syntax-pack/target/debug/syntax-pack.exe',
        'src/Notepads.Markdown/artifacts/native/component.dll',
        'src/Notepads.Markdown/.tools/cargo/bin/cargo.exe',
        'src/Notepads.Markdown/crates/markdown-core/bin/Release/generated.dll')
    $realInputs = @(
        'src/Notepads.Editor/scintilla/win32/ScintillaWin.cxx',
        'src/Notepads.Editor/scintilla/winui/ScintillaWin.cxx',
        'src/Notepads.Editor/WinUIEditor/Editor.cpp',
        'src/Notepads.App/Assets/ARM64/Release/icon.png',
        'src/Notepads.App/Assets/x64/icon.png',
        'src/Notepads.Markdown/Cargo.toml',
        'src/Notepads.Markdown/Cargo.lock',
        'src/Notepads.Markdown/.cargo/config.toml',
        'src/Notepads.Markdown/build/Notepads.Markdown.Consumer.targets',
        'src/Notepads.Markdown/crates/markdown-core/src/lib.rs',
        'src/Notepads.Markdown/vendor/example/src/lib.rs',
        'src/Notepads.Markdown/tests/fixtures/unchanged.md')
    $sourceBinInputs = @(
        'src/Notepads.Markdown/vendor/ratex-bounded/ratex-layout/src/bin/layout.rs',
        'src/Notepads.Markdown/vendor/ratex-bounded/ratex-lexer/src/bin/lex.rs',
        'src/Notepads.Markdown/vendor/ratex-bounded/ratex-parser/src/bin/parse.rs')
    $realInputs += $sourceBinInputs
    foreach ($relative in $generatedInputs + $realInputs) {
        $fixturePath = Join-Path $inputRepo $relative
        New-Item -ItemType Directory -Path ('FileSystem::' + (Split-Path $fixturePath)) -Force | Out-Null
        [IO.File]::WriteAllText($fixturePath, 'before')
    }
    $fixtureArtifact = Join-Path $inputRepo 'app.dll'
    [IO.File]::WriteAllText($fixtureArtifact, 'fixed-output')
    function Get-TestArtifactFiles { return @($fixtureArtifact) }
    $beforeManifest = Get-TestSourceHashes App
    foreach ($relative in $generatedInputs) {
        if ($beforeManifest.Contains($relative)) { throw "Generated build/publish output entered source fingerprint: $relative" }
    }
    foreach ($relative in $realInputs) {
        if (!$beforeManifest.Contains($relative)) { throw "Real platform source/asset disappeared from source fingerprint: $relative" }
    }
    $checks.Add('Source discovery excludes build/publish outputs and retains native/platform assets')
    $null = Write-TestBuildIdentity App Release ARM64 $beforeManifest
    $null = Assert-TestBuildIdentity App Release ARM64
    foreach ($relative in $generatedInputs) { [IO.File]::WriteAllText((Join-Path $inputRepo $relative), 'rebuilt-output') }
    [IO.File]::WriteAllText((Join-Path $inputRepo 'src/Notepads.App/AppPackages/new-package.msix'), 'new-package')
    $null = Assert-TestBuildIdentity App Release ARM64
    $checks.Add('Rebuilt and newly published outputs do not invalidate source identity')
    foreach ($relative in (@($realInputs[0], $realInputs[3], $realInputs[6], $realInputs[9], $realInputs[10]) + $sourceBinInputs)) {
        [IO.File]::WriteAllText((Join-Path $inputRepo $relative), 'changed-source')
        Expect-Rejection "Changed retained input $relative" '*Source changed since build:*' { Assert-TestBuildIdentity App Release ARM64 }
        [IO.File]::WriteAllText((Join-Path $inputRepo $relative), 'before')
    }
    [IO.File]::WriteAllText($inputManifest, '<Package Identity="after" />')
    Expect-Rejection 'Manifest-only source edit invalidates NoBuild' '*Source changed since build:*Package.appxmanifest*' { Assert-TestBuildIdentity App Release ARM64 }
}

& {
    # Exercise DPI readiness and disabled-settings guards without loading UIA,
    # launching Settings, changing a scale or waiting for a real desktop event.
    . (Join-Path $repo 'scripts/DisplayScaleSettings.ps1')
    foreach ($label in @(@('100%', 100), @('125% (Recommended)', 125), @('300％', 300))) {
        if ((Read-DisplayScalePercent $label[0]) -ne $label[1]) { throw 'Incorrect display scale parsing.' }
        $checks.Add('Display scale label: ' + $label[0])
    }
    Expect-Rejection 'Invalid display scale label' '*Unrecognized display scale*' { Read-DisplayScalePercent 'Custom' }
    function Get-DisplayScaleCombo { param($Settings); [pscustomobject]@{ Current = [pscustomobject]@{ IsEnabled = $false } } }
    Expect-Rejection 'Disabled custom scaling cannot be changed' '*disabled standard display scaling*No setting was changed*' {
        Set-DisplayScalePercent @{} 125
    }
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/Test-EditorDpi.ps1'), [ref]$null, [ref]$errors)
    if ($errors.Count) { throw 'The DPI runner has parse errors.' }
    $helper = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-DpiReady' }, $true)
    if (!$helper) { throw 'The DPI readiness helper is missing.' }
    . ([scriptblock]::Create($helper.Extent.Text))
    $before = @{ panes = '1'; windowsScale = '1'; '0_scale' = '1'; '0_pending' = 'False'; '0_dpiEvents' = '2'; '0_geometryEvents' = '3'; '0_paints' = '4' }
    $after = @{ panes = '1'; windowsScale = '1.5'; '0_scale' = '1.5'; '0_pending' = 'False'; '0_dpiEvents' = '3'; '0_geometryEvents' = '4'; '0_paints' = '5' }
    $before['0_paintScale'] = $before['0_geometryScale'] = '1'
    $after['0_paintScale'] = $after['0_geometryScale'] = '1.5'
    if (!(Test-DpiReady $after $before 1.5)) { throw 'Completed DPI transition was rejected.' }
    $checks.Add('DPI completion requires the actual system and native transition')
    foreach ($key in @('windowsScale', '0_scale', '0_paintScale', '0_geometryScale', '0_dpiEvents', '0_geometryEvents', '0_paints')) {
        $incomplete = $after.Clone()
        $incomplete[$key] = $before[$key]
        if (Test-DpiReady $incomplete $before 1.5) { throw "DPI readiness ignored stale $key." }
        $checks.Add('DPI readiness rejects stale ' + $key)
    }
    $pending = $after.Clone()
    $pending['0_pending'] = 'True'
    if (Test-DpiReady $pending $before 1.5) { throw 'DPI readiness accepted a pending viewport.' }
    $checks.Add('DPI readiness waits for viewport restoration')
    $empty = @{ panes = '0'; windowsScale = '1.5' }
    if (Test-DpiReady $empty $empty 1.5) { throw 'No editor cannot count as DPI coverage.' }
    $checks.Add('An empty DPI fixture is rejected')
}

& {
    # Run the actual DPI setup block with inert OS boundaries. A held key must
    # be rejected before even UIA SetFocus, not just before caption injection.
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/Test-EditorDpi.ps1'), [ref]$null, [ref]$null)
    $setup = $ast.Find({ param($node)
        $node -is [Management.Automation.Language.IfStatementAst] -and $node.Extent.Text.StartsWith('if (!$foregroundAcquired)')
    }, $true)
    if (!$setup) { throw 'DPI foreground setup is missing.' }
    $body = $setup.Extent.Text.Replace('[OwnedWindowActivation]::', '$focusBoundary.').Replace('[PackagedAppDriver]::', '$focusBoundary.')
    $focusBoundary = [pscustomobject]@{ Held = $false; Calls = [Collections.Generic.List[string]]::new() }
    $focusBoundary | Add-Member ScriptMethod RequireIdle {
        $this.Calls.Add('Idle')
        if ($this.Held) { throw 'Fixture input is held.' }
    }
    $focusBoundary | Add-Member ScriptMethod Window { param($ProcessId); return [IntPtr]42 }
    $focusBoundary | Add-Member ScriptMethod Acquire {
        param($ProcessId, $Window)
        $this.Calls.Add('Acquire')
        if ($this.Held) { throw 'Fixture input is held.' }
    }
    $element = [pscustomobject]@{ Calls = $focusBoundary.Calls }
    $element | Add-Member ScriptMethod SetFocus { $this.Calls.Add('Focus') }
    function Find-DpiEditor { param($Index); return $element }
    $session = @{ ProcessId = 42 }
    $foregroundAcquired = $false
    $focusBoundary.Held = $true
    Expect-Rejection 'DPI setup rejects held input before changing focus' '*Fixture input is held*' { & ([scriptblock]::Create($body)) }
    if (($focusBoundary.Calls -join ',') -ne 'Idle') { throw 'Held input reached a focus or foreground mutation.' }
    $focusBoundary.Held = $false
    $focusBoundary.Calls.Clear()
    & ([scriptblock]::Create($body))
    if (($focusBoundary.Calls -join ',') -ne 'Idle,Focus,Acquire') { throw 'Idle DPI setup did not execute its guarded focus path.' }
    $checks.Add('Idle DPI setup acquires focus after its input guard')
}

& {
    # Keep discovery/ownership/cleanup control flow real; replace only Settings
    # launch, process/UIA boundaries and sleep. Timeout zero still attempts one
    # discovery, so failures require no wall-clock wait or desktop mutation.
    . (Join-Path $repo 'scripts/DisplayScaleSettings.ps1')
    $settingsAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/DisplayScaleSettings.ps1'), [ref]$null, [ref]$null)
    foreach ($name in @('Open-DisplayScaleSettings', 'Close-DisplayScaleSettings')) {
        $function = $settingsAst.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
        $body = $function.Extent.Text.Replace('[PackagedAppDriver]::', '$settingsBoundary.').
            Replace('[Windows.Automation.AutomationElement]::FromHandle', '$settingsBoundary.FromHandle').
            Replace('([Windows.Automation.WindowPattern] $root.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern)).Close()', '$settingsBoundary.Close($root)')
        . ([scriptblock]::Create($body))
    }
    function Start-Process { param($FilePath); $settingsBoundary.Launched = $true }
    function Get-Process {
        param($Name, $ErrorAction)
        if ($settingsBoundary.Existing -or $settingsBoundary.Launched) { return $settingsProcess }
    }
    function Start-Sleep { param($Milliseconds) }
    function Get-DisplayScalePercent {
        param($Settings)
        if ($settingsBoundary.ChangedIdentity) { $settingsProcess.StartTime = $settingsProcess.StartTime.AddSeconds(1) }
        if ($settingsBoundary.ReadFailure) { throw 'Fixture scale discovery failed.' }
        return 125
    }
    foreach ($case in @(
        @{ Name = 'Failed discovery closes its newly opened Settings window'; ReadFailure = $true; Closes = 1; Error = '*did not become ready*Fixture scale discovery failed*' },
        @{ Name = 'Failed discovery preserves a pre-existing Settings window'; ReadFailure = $true; Existing = $true; Closes = 0; Error = '*did not become ready*Fixture scale discovery failed*' },
        @{ Name = 'Successful discovery transfers cleanup to the caller'; Closes = 1 },
        @{ Name = 'Settings cleanup failure preserves the discovery error'; ReadFailure = $true; CloseFailure = $true; Closes = 1; Error = '*Fixture scale discovery failed*Closing the owned Settings window failed*Fixture close failed*' },
        @{ Name = 'Settings cleanup rejects a replacement process'; ReadFailure = $true; ChangedIdentity = $true; Closes = 0; Error = '*Fixture scale discovery failed*refusing to close a different process*' }
    )) {
        $settingsBoundary = [pscustomobject]@{
            Existing = [bool] $case.Existing; Launched = $false; ReadFailure = [bool] $case.ReadFailure
            CloseFailure = [bool] $case.CloseFailure; ChangedIdentity = [bool] $case.ChangedIdentity; Closes = 0
        }
        $settingsBoundary | Add-Member ScriptMethod Window { param($ProcessId); return [IntPtr]42 }
        $settingsBoundary | Add-Member ScriptMethod FromHandle { param($Window); return $Window }
        $settingsBoundary | Add-Member ScriptMethod Close {
            param($Window)
            ++$this.Closes
            if ($this.CloseFailure) { throw 'Fixture close failed.' }
        }
        $settingsProcess = [pscustomobject]@{
            Id = 42; HasExited = $false; StartTime = [DateTime]::UtcNow
            Path = Join-Path $env:SystemRoot 'ImmersiveControlPanel/SystemSettings.exe'
        }
        $settingsProcess | Add-Member ScriptMethod Refresh { }
        if ($case.Error) { Expect-Rejection $case.Name $case.Error { Open-DisplayScaleSettings -TimeoutSeconds 0 } }
        else {
            $opened = Open-DisplayScaleSettings -TimeoutSeconds 0
            if (!$opened.Opened -or $opened.Original -ne 125 -or $settingsBoundary.Closes) { throw 'Discovery lost ownership or closed the successful window.' }
            Close-DisplayScaleSettings $opened
            $checks.Add($case.Name)
        }
        if ($settingsBoundary.Closes -ne $case.Closes) { throw "Incorrect Settings window cleanup: $($case.Name)" }
    }
}

# Build manifests use actual hashing/serialization/validation against one private
# artifact. Only source/artifact discovery and manifest location are substituted.
$identityPath = Join-Path $fixtureRoot 'build-identity.json'
$artifactPath = Join-Path $fixtureRoot 'fixture.dll'
[IO.File]::WriteAllBytes($artifactPath, [byte[]](1, 2, 3, 4))
$sourceHashes = [ordered]@{ 'fixture.cs' = 'fixed-source-hash' }
function Get-TestSourceHashes { param([string] $Profile); return $sourceHashes }
function Get-TestArtifactFiles { param([string] $Profile, [string] $Configuration, [string] $Platform); return @($artifactPath) }
function Get-TestIdentityPath { param([string] $Profile, [string] $Configuration, [string] $Platform); return $identityPath }

$null = Write-TestBuildIdentity Unit Release AnyCPU $sourceHashes
$null = Assert-TestBuildIdentity Unit Release AnyCPU
$checks.Add('Matching build identity is accepted')
Expect-Rejection 'Wrong build configuration' '*configuration*does not match*' { Assert-TestBuildIdentity Unit Debug AnyCPU }
Expect-Rejection 'Wrong build profile' '*Build profile*does not match*' { Assert-TestBuildIdentity Headless Release AnyCPU }
Expect-Rejection 'Wrong build platform' '*platform*does not match*' { Assert-TestBuildIdentity Unit Release ARM64 }
$sourceHashes = [ordered]@{ 'fixture.cs' = 'changed-source-hash' }
Expect-Rejection 'Stale source content' '*Source changed since build*' { Assert-TestBuildIdentity Unit Release AnyCPU }
$sourceHashes = [ordered]@{ 'fixture.cs' = 'fixed-source-hash'; 'new.cs' = 'new-source-hash' }
Expect-Rejection 'Changed source membership' '*source file set changed*' { Assert-TestBuildIdentity Unit Release AnyCPU }
$sourceHashes = [ordered]@{ 'fixture.cs' = 'fixed-source-hash' }
$beforeIdentity = (Get-FileHash -LiteralPath ('FileSystem::' + $identityPath) -Algorithm SHA256).Hash
Expect-Rejection 'Source changed during build' '*Source inputs changed during the build*' {
    Write-TestBuildIdentity Unit Release AnyCPU ([ordered]@{ 'fixture.cs' = 'earlier-source-hash' })
}
if ((Get-FileHash -LiteralPath ('FileSystem::' + $identityPath) -Algorithm SHA256).Hash -ne $beforeIdentity) { throw 'A rejected build replaced the last valid manifest.' }
[IO.File]::WriteAllBytes($artifactPath, [byte[]](4, 3, 2, 1))
Expect-Rejection 'Changed output bytes' '*Built artifact changed*' { Assert-TestBuildIdentity Unit Release AnyCPU }
[IO.File]::WriteAllBytes($artifactPath, [byte[]](1, 2, 3, 4))
$null = Assert-TestBuildIdentity Unit Release AnyCPU
Assert-IsolatedTestRunOwnership $session
Assert-IsolatedTestPreservation $session
$checks.Add('Restored fixtures accept the unchanged valid build and ownership')
# File helpers are exact trusted native files, even in a bracketed checkout
# with another checkout that matches its wildcard spelling.
& {
    $fileLoads = 0
    foreach ($relative in @(
        'scripts/IsolatedTestPackage.ps1',
        'scripts/Test-AppLifecycle.ps1',
        'scripts/Test-EditorAutomation.ps1',
        'scripts/Test-EditorDpi.ps1',
        'scripts/Test-EditorDragDrop.ps1',
        'scripts/Test-ImeComposition.ps1',
        'scripts/Test-InternationalKeyboard.ps1',
        'scripts/Test-Markdown.ps1',
        'scripts/Test-PackagedApp.ps1',
        'scripts/Test-TabDragging.ps1',
        'src/Notepads.Markdown/scripts/Build-Rust.ps1',
        'tests/IntegrationTests/Support/EditorDragInputContracts.ps1',
        'tests/IntegrationTests/Support/PackagedAppInputContracts.ps1',
        'tests/IntegrationTests/Support/PackagedAppProcessContracts.ps1',
        'tests/IntegrationTests/Support/TabDragRasterContracts.ps1'
    )) {
        $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $relative), [ref]$null, [ref]$null)
        foreach ($command in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Add-Type' }, $true)) {
            $parameters = @($command.CommandElements | Where-Object { $_ -is [Management.Automation.Language.CommandParameterAst] })
            if (@($parameters | Where-Object ParameterName -eq 'Path').Count) { throw "A helper file load still expands wildcard paths: $relative" }
            if (@($parameters | Where-Object ParameterName -eq 'LiteralPath').Count) { $fileLoads++ }
        }
    }
    if ($fileLoads -ne 30) { throw 'The complete actual helper-file load inventory changed.' }
    $checks.Add('All30 computed helper-file loads across scripts/build/contracts use LiteralPath')
    $probeRoot = [IO.Path]::Combine($fixtureRoot, 'literal-helper-compilation')
    [void][IO.Directory]::CreateDirectory($probeRoot)
    $probe = [IO.Path]::Combine($probeRoot, 'Compile-ExactHelper.ps1')
    $code = @'
param([string] $Root, [ValidateSet('Path','LiteralPath')][string] $Binding, [switch] $Shadow)
$ErrorActionPreference = 'Stop'
Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1') -replace '([`*?\[\]])', '`$1')) -Force
$class = 'RunnerLiteralHelper' + [Guid]::NewGuid().ToString('N')
$exact = [IO.Path]::Combine($Root, 'repo[1]')
$sibling = [IO.Path]::Combine($Root, 'repo1')
foreach ($directory in @($exact, $sibling)) { [void][IO.Directory]::CreateDirectory($directory) }
$path = [IO.Path]::Combine($exact, $class + '.cs')
[IO.File]::WriteAllText($path, ('public static class ' + $class + ' { public const string Marker = "EXACT"; }'))
[IO.File]::WriteAllText([IO.Path]::Combine($sibling, $class + '.cs'), ('public static class ' + $class + ' { public const string Marker = "SIBLING"; }'))
# A top-level Local scope cannot shadow the engine's existing C drive. Keep
# creation, compilation, JSON publication and cleanup in the same child scope.
& {
$created = $false
try {
    if ($Shadow) { $shadowRoot = [IO.Path]::Combine($Root, 'shadow'); [void][IO.Directory]::CreateDirectory($shadowRoot); New-PSDrive -Name C -PSProvider FileSystem -Root $shadowRoot -Scope Local | Out-Null; $created = $true }
    $parameters = @{ PassThru = $true }; $parameters[$Binding] = 'FileSystem::' + $path
    $type = Add-Type @parameters
    [pscustomobject]@{ Marker = $type.GetField('Marker').GetRawConstantValue(); ExactFileExists = [IO.File]::Exists($path); Engine = $PSVersionTable.PSVersion.ToString() } | ConvertTo-Json -Compress
}
finally { if ($created) { Remove-PSDrive -Name C -Scope Local -Force } }
}
'@
    [IO.File]::WriteAllText($probe, $code)
    $engines = @((Join-Path $PSHOME 'pwsh.exe'), (Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'))
    foreach ($engine in $engines) {
        foreach ($binding in @('Path', 'LiteralPath')) {
            $result = Invoke-DevNativeCapture $engine @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $probe, '-Root', $probeRoot, '-Binding', $binding) $probeRoot
            if ($result.ExitCode -ne 0) { throw "Helper marker compiler failed ($engine / $binding / exit=$($result.ExitCode)). STDOUT: $($result.Stdout) STDERR: $($result.Stderr)" }
            $observed = $result.Stdout | ConvertFrom-Json
            $expected = if ($binding -eq 'Path') { 'SIBLING' } else { 'EXACT' }
            if (!$observed.ExactFileExists -or $observed.Marker -cne $expected) { throw 'Helper compilation did not distinguish literal source from matching sibling.' }
            $checks.Add('Actual compiler distinguishes existing bracketed exact/sibling sources: ' + $observed.Engine + '/' + $binding)
        }
        $result = Invoke-DevNativeCapture $engine @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $probe, '-Root', $probeRoot, '-Binding', 'LiteralPath', '-Shadow') $probeRoot
        if ($result.ExitCode -ne 0 -or ($result.Stdout | ConvertFrom-Json).Marker -cne 'EXACT') { throw "A known native Add-Type file was retargeted through C ($engine / exit=$($result.ExitCode)). STDOUT: $($result.Stdout) STDERR: $($result.Stderr)" }
        $checks.Add('Actual LiteralPath native helper compilation remains physical under shadow C: ' + $engine)
    }
}

# Exercise the exact pre-registration admission and source-copy pipeline only.
# No mutex, package lookup, registration, existing userdata or UI is touched.
& {
    $start = (Get-Command Start-IsolatedTestPackage).ScriptBlock.Ast
    $admission = @($start.Body.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Extent.Text.Contains('Resolve-FileSystemDirectoryPath $SourceLayout') })
    $copy = @($start.Body.FindAll({ param($node) $node -is [Management.Automation.Language.IfStatementAst] -and
        $node.Clauses[0].Item1.Extent.Text -ceq '$SourceLayout' -and $node.Clauses[0].Item2.Extent.Text.Contains('Copy-Item') }, $false))
    if ($admission.Count -ne 1 -or $copy.Count -ne 1) { throw 'Missing actual pre-registration user SourceLayout admission or copy branch.' }
    # Execute the real IfStatement. A bare StatementBlock extent includes
    # braces and would only publish an inner scriptblock literal when invoked.
    $copyText = $copy[0].Extent.Text
    $locationRoot = [IO.Path]::Combine($fixtureRoot, 'layout-location')
    $processRoot = [IO.Path]::Combine($fixtureRoot, 'layout-process')
    foreach ($directory in @($locationRoot, $processRoot)) { [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($directory, 'source')) }
    [IO.File]::WriteAllText([IO.Path]::Combine($locationRoot, 'source/marker.txt'), 'CURRENT')
    [IO.File]::WriteAllText([IO.Path]::Combine($processRoot, 'source/marker.txt'), 'PROCESS')
    $oldLocation = Get-Location
    $oldProcess = [Environment]::CurrentDirectory
    $drive = 'RunnerLayoutFixture' + [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $created = $false
    try {
        Set-Location -LiteralPath ('FileSystem::' + $locationRoot)
        [Environment]::CurrentDirectory = $processRoot
        New-PSDrive -Name $drive -PSProvider FileSystem -Root $locationRoot -Scope Local | Out-Null
        $created = $true
        $index = 0
        foreach ($inputPath in @('source', 'FileSystem::source', 'FileSystem::.\source', 'Microsoft.PowerShell.Core\FileSystem::source', ('FileSystem::' + $drive + ':source'), ('FileSystem::' + [IO.Path]::Combine($locationRoot, 'source')), ($drive + ':\source'))) {
            $SourceLayout = $inputPath
            . ([scriptblock]::Create($admission[0].Extent.Text))
            $layout = [IO.Path]::Combine($fixtureRoot, 'layout-copy-' + $index++)
            [void][IO.Directory]::CreateDirectory($layout)
            . ([scriptblock]::Create($copyText))
            if ($SourceLayout -cne [IO.Path]::Combine($locationRoot, 'source') -or [IO.File]::ReadAllText([IO.Path]::Combine($layout, 'marker.txt')) -cne 'CURRENT') { throw 'Actual layout admission/copy selected process cwd or the wrong provider.' }
            $checks.Add('Actual isolated layout admission/copy preserves PS relative/provider/PSDrive source: ' + $inputPath)
        }
        Expect-Rejection 'SourceLayout rejects other providers before registration or output creation' '*requires a filesystem*' {
            $SourceLayout = 'Env:\TEMP'
            . ([scriptblock]::Create($admission[0].Extent.Text))
        }
    }
    finally {
        if ($created) { Remove-PSDrive -Name $drive -Scope Local -Force }
        Set-Location -LiteralPath $oldLocation.Path
        [Environment]::CurrentDirectory = $oldProcess
    }
}
# Native owned outputs must retain physical identity through every filesystem
# consumer, even when a caller owns a C PSDrive and an explicit source PSDrive.
foreach ($engine in @((Join-Path $PSHOME 'pwsh.exe'), (Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'))) {
    $engineName = [IO.Path]::GetFileNameWithoutExtension($engine)
    $result = Invoke-DevNativeCapture $engine @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
        (Join-Path $PSScriptRoot 'PhysicalOutputContracts.ps1'), '-Repository', $repo, '-EvidenceRoot',
        (Join-Path $fixtureRoot ('physical-output-' + $engineName))) $fixtureRoot
    if ($result.ExitCode -ne 0 -or $result.Stdout -notlike '*PASS: Physical output contracts*') {
        throw "Physical output contracts failed ($engine / exit=$($result.ExitCode)). STDOUT: $($result.Stdout) STDERR: $($result.Stderr)"
    }
    $checks.Add('Exact physical-output statements and public Session boundaries under shadow C: ' + $engineName)
    $engineering = Invoke-DevNativeCapture $engine @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
        (Join-Path $PSScriptRoot 'EngineeringPathContracts.ps1'), '-Repository', $repo, '-EvidenceRoot',
        (Join-Path $fixtureRoot ('engineering-paths-' + $engineName))) $fixtureRoot
    if ($engineering.ExitCode -ne 0 -or $engineering.Stdout -notlike '*PASS: Engineering path contracts*') {
        throw "Engineering path contracts failed ($engine / exit=$($engineering.ExitCode)). STDOUT: $($engineering.Stdout) STDERR: $($engineering.Stderr)"
    }
    $checks.Add('Actual namespace, layout membership, CI/Rust/Header identities and child bootstrap: ' + $engineName)
}
# Exercise actual Test-IsolatedUwp.ps1 and Complete-IsolatedTestPackage/Invoke-LeaseProbe
# cleanup isolation with inert stubs (no OS input, process kill, SDK, or package install).
& {
    $uwpAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'scripts/Test-IsolatedUwp.ps1'), [ref]$null, [ref]$null)
    $uwpStatements = @($uwpAst.EndBlock.Statements)
    $startIndex = -1
    for ($i = 0; $i -lt $uwpStatements.Count; $i++) {
        if ($uwpStatements[$i] -is [Management.Automation.Language.AssignmentStatementAst] -and
            $uwpStatements[$i].Left.Extent.Text -ceq '$session') {
            $startIndex = $i
            break
        }
    }
    if ($startIndex -lt 0) { throw 'Missing actual Test-IsolatedUwp session try/catch/finally block.' }
    $uwpTail = ($uwpStatements[$startIndex..($uwpStatements.Count - 1)] | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine
    $uwpBlock = [scriptblock]::Create("param([string] `$Platform, [string] `$Configuration, [string[]] `$TestArguments, [int] `$TimeoutSeconds, [switch] `$WaitForUserExit, [switch] `$LeaseProbe, [string] `$SourceLayout, [string] `$ExpectedRegistration, [string] `$LongLineInputPath)`n" + $uwpTail)

    foreach ($case in @(
        @{ Name = 'primary-plus-cleanup-fault'; FailBody = $true; FailCleanup = $true },
        @{ Name = 'pass-plus-cleanup-fault'; FailBody = $false; FailCleanup = $true },
        @{ Name = 'primary-plus-clean-teardown'; FailBody = $true; FailCleanup = $false }
    )) {
        $probe = @{ CleanupCalls = 0; Warnings = [Collections.Generic.List[string]]::new() }
        $primaryException = [InvalidOperationException]::new('PRIMARY_PHASE_TIMEOUT_SENTINEL')
        function Start-IsolatedTestPackage { param($Platform, $Configuration, $SourceLayout, $ExpectedRegistration); return @{ Root = $fixtureRoot; RunRoot = $fixtureRoot } }
        function Invoke-IsolatedTestPhase {
            param($Session, $Argument, [int] $TimeoutSeconds, [switch] $WaitForUserExit)
            if ($case.FailBody) { throw $primaryException }
        }
        function Complete-IsolatedTestPackage {
            param($Session)
            $probe.CleanupCalls++
            if ($case.FailCleanup) { throw 'An ordinary owned process required forced termination during cleanup.' }
        }
        function Write-Warning { param([string] $Message); $probe.Warnings.Add($Message) }
        $caught = $null
        try { & $uwpBlock -Platform 'ARM64' -Configuration 'Release' -TestArguments @('--workspace') -TimeoutSeconds 180 | Out-Null } catch { $caught = $_ }
        if ($probe.CleanupCalls -ne 1) { throw "Test-IsolatedUwp did not execute Complete-IsolatedTestPackage exactly once ($($case.Name))." }
        if ($case.FailBody) {
            if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $primaryException) -or
                $caught.Exception.Message -cne 'PRIMARY_PHASE_TIMEOUT_SENTINEL') {
                throw "Test-IsolatedUwp lost original primary ErrorRecord ($($case.Name)): $caught"
            }
            if ($case.FailCleanup -and (@($probe.Warnings | Where-Object { $_ -like '*forced termination during cleanup*' }).Count -ne 1)) {
                throw "Test-IsolatedUwp did not report secondary cleanup failure ($($case.Name))."
            }
            if (!$case.FailCleanup -and $probe.Warnings.Count -ne 0) {
                throw "Test-IsolatedUwp emitted unexpected cleanup warning ($($case.Name))."
            }
        }
        else {
            if (!$caught -or $caught.Exception.Message -notlike '*forced termination during cleanup*') {
                throw "Test-IsolatedUwp did not propagate cleanup-only failure ($($case.Name)): $caught"
            }
        }
        $checks.Add('Actual Test-IsolatedUwp cleanup isolation: ' + $case.Name)
    }
}
& {
    # Actual Complete-IsolatedTestPackage isolates preservation.json write, retained
    # process handle disposal, ReleaseMutex, and Mutex.Dispose without masking errors.
    function Get-IsolatedTestProcess { param($Identity); if ($completeProbe.ForceLive) { return $Identity.Process }; return $null }
    function Stop-IsolatedTestProcess { param($Session, $Identity, [switch] $CleanupAfterFailure); $completeProbe.Stops++ }
    function Get-AppxPackage { return $null }
    function Remove-AppxPackage { throw 'UNEXPECTED Remove-AppxPackage' }
    function Add-AppxPackage { throw 'UNEXPECTED Add-AppxPackage' }
    function Assert-IsolatedTestPreservation { param($Session) }
    foreach ($case in @('primary-plus-teardown-faults', 'pass-plus-mutex-release-fault')) {
        $caseRoot = [IO.Path]::Combine($fixtureRoot, 'complete-isolation-' + $case)
        [void][IO.Directory]::CreateDirectory($caseRoot)
        $runId = [Guid]::NewGuid().ToString('N')
        [IO.File]::WriteAllText([IO.Path]::Combine($caseRoot, 'runner-sentinel.txt'), $runId)
        if ($case -eq 'primary-plus-teardown-faults') {
            [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($caseRoot, 'preservation.json'))
        }
        $completeProbe = @{ ForceLive = ($case -eq 'primary-plus-teardown-faults'); Stops = 0; Proc1Disposed = 0; Proc2Disposed = 0; MutexReleases = 0; MutexDisposals = 0 }
        $proc1 = [pscustomobject]@{}
        $proc1 | Add-Member ScriptMethod Dispose { $completeProbe.Proc1Disposed++; throw 'PROC1_DISPOSE_SENTINEL' }
        $proc2 = [pscustomobject]@{}
        $proc2 | Add-Member ScriptMethod Dispose { $completeProbe.Proc2Disposed++ }
        $mutex = [pscustomobject]@{}
        $mutex | Add-Member ScriptMethod ReleaseMutex { $completeProbe.MutexReleases++; throw 'MUTEX_RELEASE_SENTINEL' }
        $mutex | Add-Member ScriptMethod Dispose { $completeProbe.MutexDisposals++ }
        $procs = [Collections.Generic.List[object]]::new()
        if ($case -eq 'primary-plus-teardown-faults') {
            $procs.Add(@{ Id = 101; ExpectedTermination = $false; Process = $proc1 })
            $procs.Add(@{ Id = 102; ExpectedTermination = $false; Process = $proc2 })
        }
        $owned = @{
            RunId = $runId; Root = $caseRoot; RunRoot = $caseRoot; Layout = 'inert-layout'
            PendingActivation = $null; Processes = $procs; Before = @{}; RegisteredOwned = $false
            UnregisteredPrior = $false; MutexHeld = $true; Mutex = $mutex; Completed = $false
        }
        $caught = $null
        try { Complete-IsolatedTestPackage $owned -SkipHostCleanup | Out-Null } catch { $caught = $_ }
        if (!$owned.Completed -or $owned.MutexHeld -or $completeProbe.MutexReleases -ne 1 -or $completeProbe.MutexDisposals -ne 1) {
            throw "Complete-IsolatedTestPackage skipped mutex teardown ($case)."
        }
        if ($case -eq 'primary-plus-teardown-faults') {
            if ($completeProbe.Proc1Disposed -ne 1 -or $completeProbe.Proc2Disposed -ne 1 -or $procs[0].Process -or $procs[1].Process) {
                throw 'Complete-IsolatedTestPackage skipped subsequent retained process disposal.'
            }
            if (!$caught -or $caught.Exception.Message -notlike '*An ordinary owned process required forced termination during cleanup.*' -or
                $caught.Exception.Message -notlike '*Writing preservation.json failed*' -or
                $caught.Exception.Message -notlike '*PROC1_DISPOSE_SENTINEL*' -or
                $caught.Exception.Message -notlike '*MUTEX_RELEASE_SENTINEL*') {
                throw "Complete-IsolatedTestPackage masked primary or teardown errors ($case): $caught"
            }
        }
        else {
            if (!$caught -or $caught.Exception.Message -notlike '*MUTEX_RELEASE_SENTINEL*') {
                throw "Complete-IsolatedTestPackage did not fail on mutex-release fault ($case): $caught"
            }
        }
        $checks.Add('Actual Complete-IsolatedTestPackage teardown isolation: ' + $case)
    }
}
& {
    # Actual Invoke-LeaseProbe preserves primary failure when lease-protocol evidence copy faults.
    $leaseRoot = [IO.Path]::Combine($fixtureRoot, 'lease-finally-isolation')
    $leaseRunRoot = [IO.Path]::Combine($leaseRoot, 'run')
    [void][IO.Directory]::CreateDirectory($leaseRunRoot)
    $blockingProtocol = [IO.Path]::Combine($leaseRoot, 'lease-protocol')
    [IO.File]::WriteAllText($blockingProtocol, 'blocking-file')
    [IO.File]::SetAttributes($blockingProtocol, [IO.FileAttributes]::ReadOnly)
    $leaseSession = @{ Root = $leaseRoot; RunRoot = $leaseRunRoot; Processes = [Collections.Generic.List[object]]::new() }
    $leasePrimary = [InvalidOperationException]::new('PRIMARY_LEASE_SENTINEL')
    $leaseWarnings = [Collections.Generic.List[string]]::new()
    function Start-IsolatedTestProcess {
        param($Session, $Argument, [switch] $ExpectedTermination)
        $scope = $Argument.Split('=')[1]
        $scopeDir = [IO.Path]::Combine($Session.RunRoot, "LeaseTests\$scope")
        [void][IO.Directory]::CreateDirectory($scopeDir)
        [IO.File]::WriteAllText([IO.Path]::Combine($scopeDir, 'holder-ready'), '42')
        throw $leasePrimary
    }
    function Write-Warning { param([string] $Message); $leaseWarnings.Add($Message) }
    $caught = $null
    try {
        try { Invoke-LeaseProbe $leaseSession -TimeoutSeconds 5 | Out-Null } catch { $caught = $_ }
    }
    finally {
        if ([IO.File]::Exists($blockingProtocol)) { [IO.File]::SetAttributes($blockingProtocol, [IO.FileAttributes]::Normal) }
    }
    if (!$caught -or ![object]::ReferenceEquals($caught.Exception, $leasePrimary) -or
        (@($leaseWarnings | Where-Object { $_ -like '*Could not preserve lease protocol evidence*' }).Count -ne 1)) {
        throw "Invoke-LeaseProbe masked primary error during evidence preservation: $caught"
    }
    $checks.Add('Actual Invoke-LeaseProbe preserves primary error when finally evidence preservation faults')
}
$checks | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $fixtureRoot 'checks.json')) -Encoding utf8
Write-Output "PASS: Runner contracts ($($checks.Count) checks); private evidence: $fixtureRoot"
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'V1UpgradeContracts.ps1') (Join-Path $fixtureRoot 'v1-upgrade-[literal]')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'CIContracts.ps1') (Join-Path $fixtureRoot 'ci-[literal]')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'PackagedAppProcessContracts.ps1') (Join-Path $fixtureRoot 'packaged-processes')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'PackagedAppInputContracts.ps1') (Join-Path $fixtureRoot 'packaged-input')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'InternationalKeyboardContracts.ps1') (Join-Path $fixtureRoot 'international-keyboard')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'EditorDragInputContracts.ps1') (Join-Path $fixtureRoot 'drag-input')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'TabDragRasterContracts.ps1') (Join-Path $fixtureRoot 'tab-raster')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'ActivationContracts.ps1') (Join-Path $fixtureRoot 'activation')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'LifecycleSamplingContracts.ps1') (Join-Path $fixtureRoot 'lifecycle-sampling')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'LifecycleGateContracts.ps1') (Join-Path $fixtureRoot 'lifecycle-gate')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'DevBuildContracts.ps1') (Join-Path $fixtureRoot 'dev-build')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'NativeAotContracts.ps1') (Join-Path $fixtureRoot 'native-aot')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'OfflinePackageContracts.ps1') (Join-Path $fixtureRoot 'offline-package')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'SourceBackupContracts.ps1') (Join-Path $fixtureRoot 'source-backup')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'TestPlatformContracts.ps1') (Join-Path $fixtureRoot 'platforms')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'MarkdownAssetContracts.ps1') (Join-Path $fixtureRoot 'markdown-assets')
Invoke-RunnerFixture (Join-Path $PSScriptRoot 'MarkdownBuildContracts.ps1') (Join-Path $fixtureRoot 'markdown-build')

Invoke-RunnerFixture (Join-Path $PSScriptRoot 'PathAdmissionContracts.ps1') (Join-Path $fixtureRoot 'path-admission-[literal]')
