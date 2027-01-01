# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Both Windows PowerShell and PowerShell 7 can exercise these exact source
# statements. No product build, compiler, package query, registration or UI runs.
param([string] $Repository = '', [string] $EvidenceRoot = '')
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 6) {
    # A PS7 parent can pass its module search path to this PS5 child. Bind the
    # hash/JSON commands to this engine before reading any native source file.
    Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1') -replace '([`*?\[\]])', '`$1')) -Force
}
$intrinsicRepository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $intrinsicRepository 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
if (!$Repository) { $Repository = 'FileSystem::' + $intrinsicRepository }
# Admit explicit caller syntax once; defaults and runner-owned values remain
# native. Anchor before any fixture changes either working directory.
$Repository = Resolve-OrdinaryFileSystemPath $Repository
$repositoryPrefix = $Repository.TrimEnd([char[]]'\/') + [IO.Path]::DirectorySeparatorChar
if (!$EvidenceRoot) { $EvidenceRoot = 'FileSystem::' + ([IO.Path]::Combine($Repository, 'artifacts/physical-output-contracts', [Guid]::NewGuid().ToString('N'))) }
$EvidenceRoot = Resolve-OrdinaryFileSystemPath $EvidenceRoot
[void][IO.Directory]::CreateDirectory($EvidenceRoot)
. ([IO.Path]::Combine($Repository, 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1'))
# Module.Path is display metadata and can change after a repeated import under
# a local drive. Bind the actual command implementation and native bytes instead.
function Get-PhysicalByteHash([byte[]] $Bytes) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($Bytes)).Replace('-', '') }
    finally { $algorithm.Dispose() }
}
function Get-PhysicalHashImplementation {
    $command = Get-Command Get-FileHash
    $bodyHash = $null; $definitionMatches = $null; $version = $null; $assemblyIdentity = $null
    if ($command.CommandType -eq 'Cmdlet') {
        $native = $command.ImplementingType.Assembly.Location
        $implementation = $command.ImplementingType.FullName
        $assemblyIdentity = $command.ImplementingType.Assembly.FullName
        $version = $command.ImplementingType.Assembly.GetName().Version.ToString()
        $expectedAssembly = [IO.Path]::GetFullPath([IO.Path]::Combine($PSHOME, 'Microsoft.PowerShell.Commands.Utility.dll'))
        if ($implementation -cne 'Microsoft.PowerShell.Commands.GetFileHashCommand' -or
            $command.ImplementingType.Assembly.GetName().Name -cne 'Microsoft.PowerShell.Commands.Utility' -or
            [IO.Path]::GetFullPath($native) -cne $expectedAssembly) { throw 'Unexpected native hash cmdlet implementation.' }
    }
    elseif ($command.CommandType -eq 'Function') {
        $native = $command.ScriptBlock.File
        $expectedSource = [IO.Path]::GetFullPath([IO.Path]::Combine($PSHOME, 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psm1'))
        if (![string]::Equals([IO.Path]::GetFullPath($native), $expectedSource, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected native hash function source.' }
        $implementation = 'Get-FileHash function'
        $ast = [Management.Automation.Language.Parser]::ParseFile($native, [ref]$null, [ref]$null)
        $definitions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Get-FileHash' }, $true))
        $definitionMatches = $definitions.Count -eq 1 -and $command.ScriptBlock.Ast.Extent.Text -ceq $definitions[0].Extent.Text
        if (!$definitionMatches) { throw 'The active hash function differs from its engine-native source definition.' }
        $bodyHash = Get-PhysicalByteHash ([Text.Encoding]::UTF8.GetBytes($command.ScriptBlock.Ast.Extent.Text))
    }
    else { throw 'Expected the real engine hash cmdlet or function.' }
    $native = [IO.Path]::GetFullPath($native)
    $engineRoot = [IO.Path]::GetFullPath($PSHOME).TrimEnd('\') + '\'
    if (!$native.StartsWith($engineRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Hash implementation is not owned by this engine.' }
    return [ordered]@{ Kind = [string]$command.CommandType; Implementation = $implementation;
        NativeFile = $native; NativeFileSHA256 = (Get-PhysicalByteHash ([IO.File]::ReadAllBytes($native)));
        FunctionSHA256 = $bodyHash; NativeDefinitionMatches = $definitionMatches;
        AssemblyVersion = $version; AssemblyIdentity = $assemblyIdentity; ModulePathMetadata = [string]$command.Module.Path }
}
$utilityBefore = Get-PhysicalHashImplementation
$checks = [Collections.Generic.List[string]]::new()
$boundaries = [Collections.Generic.List[string]]::new()
$sources = [Collections.Generic.List[object]]::new()
# Keep real Windows PowerShell/.NET Framework fixtures within MAX_PATH even
# when the checkout and evidence directory are deeply nested.
$runtimeRoot = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'NpdPhysical-' + [Guid]::NewGuid().ToString('N'))
$sourceFiles = @(
    'Test.ps1', 'IsolatedTestPackage.ps1', 'EditorTestSession.ps1',
    'Test-AppLifecycle.ps1', 'Test-EditorDragDrop.ps1', 'Test-Markdown.ps1'
)
$asts = @{}
foreach ($file in $sourceFiles) {
    $path = [IO.Path]::Combine($Repository, 'scripts', $file)
    $tokens = $null; $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($path), [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count) { throw "Cannot parse $file : $parseErrors" }
    $asts[$file] = $ast
    $sources.Add([ordered]@{ Path = ('scripts/' + $file); Sha256 = (Get-FileHash -LiteralPath ('FileSystem::' + $path) -Algorithm SHA256).Hash })
}
function One-Node($Ast, [string] $Kind, [string] $Name, [string] $Contains) {
    $nodes = @($Ast.FindAll({ param($node)
        if ($Kind -eq 'Command') { return $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -ceq $Name -and $node.Extent.Text.Contains($Contains) }
        return $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $Name
    }, $true))
    if ($nodes.Count -ne 1) { throw "Expected one actual $Kind $Name containing $Contains; found $($nodes.Count)." }
    return $nodes[0]
}
function One-Assignment($Statements, [string] $Name) {
    $nodes = @($Statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -ceq ('$' + $Name) })
    if ($nodes.Count -ne 1) { throw "Expected one actual assignment to $Name." }
    return $nodes[0]
}
function Same-Bytes([string] $Left, [string] $Right) {
    if ((Get-FileHash -LiteralPath ('FileSystem::' + $Left) -Algorithm SHA256).Hash -cne
        (Get-FileHash -LiteralPath ('FileSystem::' + $Right) -Algorithm SHA256).Hash) { throw "Fixture bytes differ: $Left / $Right" }
}
$runner = $asts['Test.ps1']
$isolated = $asts['IsolatedTestPackage.ps1']
$start = One-Node $isolated Function Start-IsolatedTestPackage ''
$layoutBranch = @($start.Body.FindAll({ param($node) $node -is [Management.Automation.Language.IfStatementAst] -and
    $node.Clauses[0].Item1.Extent.Text -ceq '$SourceLayout' -and $node.Clauses[0].Item2.Extent.Text.Contains('Copy-Item') }, $false))
if ($layoutBranch.Count -ne 1) { throw 'Missing actual source/recipe layout copy branch.' }
$snapshot = @($start.Body.FindAll({ param($node) $node -is [Management.Automation.Language.IfStatementAst] -and
    $node.Clauses[0].Item1.Extent.Text.Contains('Test-Path') -and $node.Clauses[0].Item1.Extent.Text.Contains('$localState') }, $false))
if ($snapshot.Count -ne 1) { throw 'Missing actual prior-data snapshot.' }

# This child scope owns both drives. No parent or global PSDrive is changed.
& {
    $physical = [IO.Path]::Combine($runtimeRoot, 'physical[1]`tick')
    $shadow = [IO.Path]::Combine($runtimeRoot, 'shadow')
    $inputRoot = [IO.Path]::Combine($runtimeRoot, 'named-input[2]`tick')
    foreach ($directory in @($physical, $shadow, $inputRoot)) { [void][IO.Directory]::CreateDirectory($directory) }
    $source = [IO.Path]::Combine($inputRoot, 'layout[3]`tick')
    [void][IO.Directory]::CreateDirectory($source)
    $markerBytes = [byte[]](0, 1, 2, 9, 10, 13, 127, 128, 254, 255)
    [IO.File]::WriteAllBytes([IO.Path]::Combine($source, 'marker[4]`tick.bin'), $markerBytes)
    [IO.File]::WriteAllText([IO.Path]::Combine($inputRoot, 'expected[5]`tick.json'), '{"PackageFullName":"PRIVATE","InstallLocation":"fixture"}')
    $oldLocation = Get-Location
    $drive = 'RunnerPhysical' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $createdShadow = $false; $createdInput = $false
    try {
        Set-Location -LiteralPath ('FileSystem::' + $physical)
        New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local | Out-Null
        $createdShadow = $true
        New-PSDrive -Name $drive -PSProvider FileSystem -Root $inputRoot -Scope Local | Out-Null
        $createdInput = $true
        $repo = [IO.Path]::Combine($physical, 'runner-repo')
        . ([scriptblock]::Create((One-Assignment $runner.EndBlock.Statements 'reportRoot').Extent.Text))
        $mkdir = One-Node $runner Command New-Item '$reportRoot'
        . ([scriptblock]::Create($mkdir.Extent.Text)) | Out-Null
        $mappedRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($reportRoot)
        $pathIdentity = [ordered]@{ Engine = $PSVersionTable.PSVersion.ToString(); FixtureRoot = $runtimeRoot;
            Sources = @($sources); NativeReportRoot = $reportRoot; MappedReportRoot = $mappedRoot;
            NativeRootExists = [IO.Directory]::Exists($reportRoot); MappedRootExists = [IO.Directory]::Exists($mappedRoot);
            ActualMkdirSource = $mkdir.Extent.Text; ActualMkdirLine = $mkdir.Extent.StartLineNumber }
        [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot, 'runner-path-identity.json'), ($pathIdentity | ConvertTo-Json -Depth 6))
        if (!$pathIdentity.NativeRootExists) { throw 'Actual runner mkdir created a different filesystem directory than its advertised native root.' }
        $log = [IO.Path]::Combine($reportRoot, 'build-Unit-Release.log')
        $payload = 'PRIVATE INERT LOG; no build executed'
        $logWriters = @($runner.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -ceq 'Out-File' }, $true))
        if ($logWriters.Count -ne 4) { throw 'Runner build-log writer inventory changed.' }
        foreach ($writer in $logWriters) {
            . ([scriptblock]::Create('$payload | ' + $writer.Extent.Text))
            if ([IO.File]::ReadAllText($log).Trim() -cne $payload) { throw 'An actual build log writer selected the wrong path.' }
        }
        $reports = @([ordered]@{ Name = 'Fixture'; Status = 'PASS'; DurationMilliseconds = 0; Error = $null })
        $json = $reports | ConvertTo-Json -Depth 5
        $resultWriters = @($runner.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -ceq 'Set-Content' -and $node.Extent.Text.Contains("'results.json'") }, $true))
        if ($resultWriters.Count -ne 2) { throw 'Runner results writer inventory changed.' }
        foreach ($writer in $resultWriters) {
            . ([scriptblock]::Create('$json | ' + $writer.Extent.Text))
            if (([IO.File]::ReadAllText([IO.Path]::Combine($reportRoot, 'results.json')) | ConvertFrom-Json).Status -cne 'PASS') { throw 'An actual results writer selected the wrong root.' }
        }
        [IO.File]::WriteAllText([IO.Path]::Combine($reportRoot, 'unit.trx'), '<TestRun><ResultSummary><Counters executed="1"/></ResultSummary></TestRun>')
        [xml] $trx = . ([scriptblock]::Create((One-Node $runner Command Get-Content "'unit.trx'").Extent.Text))
        if ($trx.TestRun.ResultSummary.Counters.executed -ne 1) { throw 'Actual unit report reader selected the wrong file.' }
        $advertised = . ([scriptblock]::Create((One-Node $runner Command Write-Output 'Test report:').Extent.Text))
        if ($advertised -cne ('Test report: ' + $reportRoot)) { throw 'The runner advertised a different report root.' }
        $checks.Add('Actual runner mkdir, four inert log writers, both results writers, trx reader and advertised root agree physically')

        $admissions = @($start.Body.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and
            ($_.Extent.Text.Contains('Resolve-FileSystemDirectoryPath $SourceLayout') -or $_.Extent.Text.Contains('Resolve-FileSystemLeafPath $ExpectedRegistration')) })
        if ($admissions.Count -ne 2) { throw 'Missing actual source statements for the two explicit input admissions.' }
        $SourceLayout = $drive + ':\layout[3]`tick'
        $ExpectedRegistration = $drive + ':\expected[5]`tick.json'
        $dragAdmission = @($asts['Test-EditorDragDrop.ps1'].EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and
            $_.Extent.Text.Contains('Resolve-FileSystemDirectoryPath $SourceLayout') })
        if ($dragAdmission.Count -ne 1) { throw 'The public drag caller must admit its user SourceLayout once before later I/O.' }
        . ([scriptblock]::Create($dragAdmission[0].Extent.Text))
        if ($sourceDirectory -cne $source) { throw 'The public drag caller selected a different filesystem source.' }
        foreach ($admission in $admissions) { . ([scriptblock]::Create($admission.Extent.Text)) }
        if ($SourceLayout -cne $source -or $ExpectedRegistration -cne [IO.Path]::Combine($inputRoot, 'expected[5]`tick.json')) { throw 'Explicit caller PSDrive input was not mapped exactly once.' }
        $expectedRead = One-Node $start Command Get-Content '$ExpectedRegistration'
        $expected = . ([scriptblock]::Create($expectedRead.Extent.Text)) | ConvertFrom-Json
        if ($expected.PackageFullName -cne 'PRIVATE') { throw 'ExpectedRegistration read was remapped after admission.' }
        $checks.Add('Named user inputs and the actual public drag/owner handoff retain one namespace mapping and literal brackets/backticks under shadow C')

        $repo = [IO.Path]::Combine($physical, 'isolated-repo')
        $runId = [Guid]::NewGuid().ToString('N')
        . ([scriptblock]::Create((One-Assignment $start.Body.EndBlock.Statements 'root').Extent.Text))
        . ([scriptblock]::Create((One-Assignment $start.Body.EndBlock.Statements 'layout').Extent.Text))
        . ([scriptblock]::Create((One-Node $start Command New-Item '$layout').Extent.Text)) | Out-Null
        . ([scriptblock]::Create($layoutBranch[0].Extent.Text))
        Same-Bytes ([IO.Path]::Combine($source, 'marker[4]`tick.bin')) ([IO.Path]::Combine($layout, 'marker[4]`tick.bin'))
        $checks.Add('Actual named SourceLayout copy lands byte-identically in the native owned layout')

        $localState = [IO.Path]::Combine($physical, 'local-state[6]`tick')
        [void][IO.Directory]::CreateDirectory($localState)
        [IO.File]::WriteAllBytes([IO.Path]::Combine($localState, 'prior[7]`tick.bin'), $markerBytes)
        $session = @{ Before = @{}; PriorDirectories = @(); Root = $root; RunRoot = $localState }
        . ([scriptblock]::Create($snapshot[0].Extent.Text))
        if ($session.Before.Count -ne 1 -or $session.PriorDirectories.Count -ne 1) { throw 'Actual snapshot enumerated a remapped local state.' }
        $prior = [pscustomobject]@{ Name = 'PRIVATE'; PackageFullName = 'PRIVATE'; PackageFamilyName = 'PRIVATE'; InstallLocation = $localState; Architecture = 'ARM64'; IsDevelopmentMode = $true }
        $json = $session.Before | ConvertTo-Json -Depth 4
        . ([scriptblock]::Create('$json | ' + (One-Node $start Command Set-Content "'prior-data-hashes.json'").Extent.Text))
        $json = $prior | ConvertTo-Json
        . ([scriptblock]::Create('$json | ' + (One-Node $start Command Set-Content "'prior-registration.json'").Extent.Text))
        if (![IO.File]::Exists([IO.Path]::Combine($root, 'prior-data-hashes.json')) -or ![IO.File]::Exists([IO.Path]::Combine($root, 'prior-registration.json'))) { throw 'Actual prior-data receipts missed the native root.' }
        . ([scriptblock]::Create((One-Node $isolated Function Assert-IsolatedTestPreservation '').Extent.Text))
        Assert-IsolatedTestPreservation $session
        $checks.Add('Actual prior-data snapshot, hashes, receipt writers and preservation guard use the same native state')

        # The actual recipe branch receives native Include paths from MSBuild;
        # its percent decoding must not send them through C a second time.
        $recipeSource = [IO.Path]::Combine($physical, 'recipe payload[8]`tick.bin')
        [IO.File]::WriteAllBytes($recipeSource, $markerBytes)
        $Platform = 'ARM64'; $Configuration = 'Release'; $IntegrationHost = 'App'
        $recipeDirectory = [IO.Path]::Combine($repo, 'tests/IntegrationTests/bin/App/ARM64/Release/net10.0-windows10.0.26100.0/win-arm64')
        [void][IO.Directory]::CreateDirectory($recipeDirectory)
        $recipePath = [IO.Path]::Combine($recipeDirectory, 'IntegrationTests.build.appxrecipe')
        $recipe = [xml] '<Project><ItemGroup><AppxPackagedFile Include="" PackagePath="nested[9]`tick/payload[0]`tick.bin"/></ItemGroup></Project>'
        $recipe.Project.ItemGroup.AppxPackagedFile.SetAttribute('Include', $recipeSource.Replace(' ', '%20'))
        $recipe.Save($recipePath)
        $SourceLayout = ''
        . ([scriptblock]::Create($layoutBranch[0].Extent.Text))
        Same-Bytes $recipeSource ([IO.Path]::Combine($layout, 'nested[9]`tick/payload[0]`tick.bin'))
        $checks.Add('Actual recipe reader, native percent-decoded Include, parent mkdir and copy retain literal bytes and destinations')

        $manifestPath = [IO.Path]::Combine($layout, 'AppxManifest.xml')
        $marker = [IO.Path]::Combine($layout, 'TestIsolation.txt')
        [IO.File]::WriteAllText($manifestPath, '<Package/>')
        [IO.File]::WriteAllText($marker, 'Notepads.TestStorage/1')
        [xml] $manifest = . ([scriptblock]::Create((One-Node $start Command Get-Content '$manifestPath').Extent.Text))
        $markerText = . ([scriptblock]::Create((One-Node $start Command Get-Content '$marker').Extent.Text))
        if ($manifest.DocumentElement.Name -cne 'Package' -or $markerText -cne 'Notepads.TestStorage/1') { throw 'Actual staged manifest/contract readers were remapped.' }
        . ([scriptblock]::Create((One-Assignment ($start.Body.FindAll({ param($node) $node -is [Management.Automation.Language.AssignmentStatementAst] }, $false)) 'session.RunRoot').Extent.Text))
        . ([scriptblock]::Create((One-Node $start Command New-Item '$session.RunRoot').Extent.Text)) | Out-Null
        $sentinelWrite = @($start.Body.FindAll({ param($node) $node -is [Management.Automation.Language.InvokeMemberExpressionAst] -and
            $node.Extent.Text.Contains('runner-sentinel.txt') }, $false))
        if ($sentinelWrite.Count -ne 1) { throw 'Missing actual native sentinel writer.' }
        . ([scriptblock]::Create($sentinelWrite[0].Extent.Text))
        if ([IO.File]::ReadAllText([IO.Path]::Combine($session.RunRoot, 'runner-sentinel.txt')) -cne $runId) { throw 'Native sentinel and actual RunRoot mkdir disagree.' }
        $checks.Add('Actual manifest/contract reads, RunRoot mkdir and unchanged native sentinel writer agree physically')

        $state = [IO.Path]::Combine($physical, 'junction-state')
        [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($state, 'documents'))
        $aliasPath = [IO.Path]::Combine($state, 'alias')
        $lease = One-Node $isolated Function Invoke-LeaseProbe ''
        $junctionCommand = One-Node $lease Command New-Item '$aliasPath'
        # IsolatedTestPackage requires 7.4. Windows PowerShell's older Junction
        # provider remaps its native Target under shadow C; do not claim that
        # unsupported whole-owner runtime from the compatible extracted probes.
        if ($PSVersionTable.PSVersion.Major -ge 7) {
            $junction = . ([scriptblock]::Create($junctionCommand.Extent.Text))
            [IO.File]::WriteAllBytes([IO.Path]::Combine($aliasPath, 'marker.bin'), $markerBytes)
            Same-Bytes ([IO.Path]::Combine($aliasPath, 'marker.bin')) ([IO.Path]::Combine($state, 'documents/marker.bin'))
            if ($junction.FullName -cne $aliasPath) { throw 'Actual junction Path was remapped.' }
            $checks.Add('Actual supported-owner junction Path stays physical while its unchanged native Target selects the intended directory')
        }
        else { $boundaries.Add('Junction runtime was not executed: the owning IsolatedTestPackage script requires PowerShell 7.4') }

        # Exercise actual retained-receipt filtering and a public Session caller.
        $session.RunRoot = $localState
        [IO.File]::WriteAllText([IO.Path]::Combine($localState, 'entry-one.json'), 'one')
        [IO.File]::WriteAllText([IO.Path]::Combine($localState, 'other.json'), 'other')
        $ReceiptPattern = 'entry-*.json'
        $activation = One-Assignment (One-Node $isolated Function Start-IsolatedTestActivation '').Body.EndBlock.Statements 'activation'
        . ([scriptblock]::Create($activation.Extent.Text))
        if ($activation.PriorReceipts.Count -ne 1 -or [IO.Path]::GetFileName($activation.PriorReceipts[0]) -cne 'entry-one.json') { throw 'Actual receipt filter or native root changed.' }
        $activation.Receipt = [IO.Path]::Combine($localState, 'entry-one.json')
        $receipt = . ([scriptblock]::Create((One-Node $asts['Test-AppLifecycle.ps1'] Command Get-Item '$activation.Receipt').Extent.Text))
        if ($receipt.FullName -cne $activation.Receipt -or $receipt.Name -cne 'entry-one.json' -or [IO.File]::ReadAllText($receipt.FullName) -cne 'one') { throw 'Actual lifecycle receipt lookup selected a different native receipt.' }
        $lifecycleWriter = One-Node $asts['Test-AppLifecycle.ps1'] Command Set-Content '$receipt.BaseName'
        $json = [pscustomobject]@{ Marker = $receipt.Name } | ConvertTo-Json
        . ([scriptblock]::Create('$json | ' + $lifecycleWriter.Extent.Text))
        if (([IO.File]::ReadAllText([IO.Path]::Combine($root, 'entry-one.json')) | ConvertFrom-Json).Marker -cne 'entry-one.json') { throw 'Actual lifecycle receipt evidence missed the native root.' }
        $checks.Add('Actual lifecycle Get-Item selects the owned native receipt and its derived evidence records that exact marker')
        $publicWriter = One-Node $asts['Test-Markdown.ps1'] Command Set-Content "'markdown-keyboard-results.json'"
        $json = '{"Case":"PRIVATE"}'
        . ([scriptblock]::Create('$json | ' + $publicWriter.Extent.Text))
        if (([IO.File]::ReadAllText([IO.Path]::Combine($root, 'markdown-keyboard-results.json')) | ConvertFrom-Json).Case -cne 'PRIVATE') { throw 'Public Session receipt writer was remapped.' }
        $session.Channel = $localState
        [IO.File]::WriteAllText([IO.Path]::Combine($localState, 'fatal.txt'), 'PRIVATE FATAL')
        . ([scriptblock]::Create((One-Node $asts['EditorTestSession.ps1'] Function Read-EditorTestFile '').Extent.Text))
        . ([scriptblock]::Create((One-Node $asts['EditorTestSession.ps1'] Function Assert-EditorTestNoFatalError '').Extent.Text))
        $failure = $null
        try { Assert-EditorTestNoFatalError $session } catch { $failure = $_ }
        if (!$failure -or $failure.Exception.Message -cne 'PRIVATE FATAL') { throw 'Public Session protocol reader missed its physical fatal marker.' }
        $stop = One-Node $asts['EditorTestSession.ps1'] Function Stop-EditorTestSession ''
        $evidence = [IO.Path]::Combine($root, 'commands')
        . ([scriptblock]::Create((One-Node $stop Command New-Item '$evidence').Extent.Text)) | Out-Null
        $publicCopy = One-Node $stop Command Copy-Item '$evidence'
        . ([scriptblock]::Create($publicCopy.Parent.Extent.Text))
        Same-Bytes ([IO.Path]::Combine($localState, 'fatal.txt')) ([IO.Path]::Combine($evidence, 'fatal.txt'))
        $phase = One-Node $isolated Function Invoke-IsolatedTestPhase ''
        $resultPath = [IO.Path]::Combine($localState, 'results.txt')
        $reportPath = [IO.Path]::Combine($localState, 'report.json')
        foreach ($file in @($resultPath, $reportPath)) { [IO.File]::WriteAllText($file, 'PRIVATE') }
        $reset = @($phase.Body.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.ForEachStatementAst] -and $_.Extent.Text.Contains('@($resultPath, $reportPath)') })
        if ($reset.Count -ne 1) { throw 'Missing actual phase result reset.' }
        . ([scriptblock]::Create($reset[0].Extent.Text))
        if ([IO.File]::Exists($resultPath) -or [IO.File]::Exists($reportPath)) { throw 'Actual phase reset removed remapped paths instead of its owned outputs.' }
        if (@([IO.Directory]::EnumerateFileSystemEntries($shadow)).Count -ne 0) { throw 'An owned physical consumer wrote into the caller shadow drive.' }
        $checks.Add('Actual receipt wildcard, public Session writer/reader/copy and phase cleanup stay physical; caller shadow remains empty')
        foreach ($inputPath in @('Env:\TEMP', 'FileSystem::FileSystem::C:\invalid')) {
            foreach ($admission in $admissions) {
                $SourceLayout = $inputPath; $ExpectedRegistration = $inputPath
                $failure = $null
                try { . ([scriptblock]::Create($admission.Extent.Text)) } catch { $failure = $_ }
                if (!$failure) { throw "An explicit input admission accepted an invalid provider or double qualification: $inputPath" }
            }
        }
        $checks.Add('Both explicit inputs reject other providers and double qualification before owned I/O')
    }
    finally {
        if ($createdInput) { Remove-PSDrive -Name $drive -Scope Local -Force }
        if ($createdShadow) { Remove-PSDrive -Name C -Scope Local -Force }
        Set-Location -LiteralPath $oldLocation.Path
    }
}
# Public evidence owners execute with a caller-local C drive, using exact
# functions/prefixes and private files. No package, UI or live process is used.
& {
    $ownerRoot = [IO.Path]::Combine($runtimeRoot, 'owner-evidence[1]`tick')
    $ownerShadow = [IO.Path]::Combine($runtimeRoot, 'owner-shadow')
    foreach ($directory in @($ownerRoot,$ownerShadow)) { [void][IO.Directory]::CreateDirectory($directory) }
    function Read-Owner([string] $Relative) {
        $path = [IO.Path]::Combine($Repository, $Relative)
        $sources.Add([ordered]@{ Path=$Relative; Sha256=(Get-FileHash -LiteralPath ('FileSystem::' + $path)).Hash })
        $ast = [Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($path),[ref]$null,[ref]$null)
        return $ast
    }
    $processAst = Read-Owner 'scripts/PackagedAppProcess.ps1'
    $scenarioAst = Read-Owner 'tests/IntegrationTests/PackagedApp/Scenarios.ps1'
    $headerAst = Read-Owner 'tests/IntegrationTests/Support/HeaderContracts.ps1'
    $localizationAst = Read-Owner 'tests/IntegrationTests/Support/LocalizationContracts.ps1'
    $runnerAst = Read-Owner 'tests/IntegrationTests/Support/RunnerContracts.ps1'
    $toolsAst = Read-Owner 'scripts/DevBuildTools.ps1'
    $oldLocation = Get-Location
    New-PSDrive -Name C -PSProvider FileSystem -Root $ownerShadow -Scope Local | Out-Null
    try {
        . ([scriptblock]::Create((One-Node $processAst Function Stop-PackagedAppProcesses '').Extent.Text))
        $process = [pscustomobject]@{ Id=42; Path='PRIVATE OWNED HANDLE'; StartTime=[DateTime]::UtcNow; HasExited=$true; ExitCode=0 }
        $process | Add-Member ScriptMethod WaitForExit { param($Timeout); return $true }
        $process | Add-Member ScriptMethod Kill { throw 'An exited inert handle must not be killed.' }
        $completed = [Collections.Generic.HashSet[object]]::new()
        $path = [IO.Path]::Combine($ownerRoot,'process-exits.jsonl')
        Stop-PackagedAppProcesses @($process) $completed $path 'private boundary' ([Collections.Generic.HashSet[object]]::new())
        $record = [IO.File]::ReadAllText($path) | ConvertFrom-Json
        if ($record.Status -cne 'PASS' -or $record.ProcessId -ne 42 -or !$completed.Contains($process)) { throw 'Packaged process evidence changed physical identity.' }
        $checks.Add('Actual PackagedAppProcess publishes its verified inert-handle receipt to the native evidence file under shadow C')

        . ([scriptblock]::Create((One-Node $scenarioAst Function Check '').Extent.Text))
        . ([scriptblock]::Create((One-Node $scenarioAst Function Run-Case '').Extent.Text))
        $EvidenceRoot = $ownerRoot; $Cases = [Collections.Generic.List[object]]::new(); $script:assertions = 0
        Run-Case 'private success' { Check $true 'private assertion' }
        $failure = $null
        try { Run-Case 'private failure' { throw 'PRIVATE SCENARIO FAILURE' } } catch { $failure = $_ }
        $records = [IO.File]::ReadAllText([IO.Path]::Combine($ownerRoot,'cases.json')) | ConvertFrom-Json
        if (!$failure -or $records.Count -ne 2 -or $records[0].Status -cne 'PASS' -or $records[1].Status -cne 'FAIL' -or $records[1].Error -notlike '*PRIVATE SCENARIO FAILURE*') { throw 'Scenario evidence lost a success/failure or native location.' }
        $checks.Add('Actual Scenarios case writer preserves successful and failed case evidence at the physical target under shadow C')

        $fixtureRoot = [IO.Path]::Combine($ownerRoot,'runner-prefix')
        $mkdir = @($runnerAst.EndBlock.Statements | Where-Object {
            $_ -is [Management.Automation.Language.PipelineAst] -and $_.Extent.Text.StartsWith('New-Item ') })
        if ($mkdir.Count -ne 1) { throw 'Missing unique actual Runner evidence creation statement.' }
        . ([scriptblock]::Create($mkdir[0].Extent.Text)) | Out-Null
        if (![IO.Directory]::Exists($fixtureRoot)) { throw 'Runner prefix remapped its native evidence directory.' }
        foreach ($name in @('ConvertTo-DevProcessArgument','Invoke-DevNativeCapture')) { . ([scriptblock]::Create((One-Node $toolsAst Function $name '').Extent.Text)) }
        . ([scriptblock]::Create((One-Node $runnerAst Function Invoke-RunnerFixture '').Extent.Text))
        $repo = $Repository
        $child = [IO.Path]::Combine($ownerRoot,'standalone-fixture.ps1')
        [IO.File]::WriteAllText($child, @'
param([string] $EvidenceRoot)
$ErrorActionPreference='Stop'
$null=New-Item -ItemType Directory -Path $EvidenceRoot -Force
[IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,'drive.txt'), (Get-PSDrive C).Root)
[Console]::Error.WriteLine('PRIVATE CHILD STDERR')
Write-Output 'PRIVATE CHILD STDOUT'
if($EvidenceRoot.EndsWith('failure')){exit 17}
'@)
        foreach ($case in @('success','failure')) {
            $directory = [IO.Path]::Combine($ownerRoot,'child-' + $case)
            $failure = $null
            try { Invoke-RunnerFixture $child $directory | Out-Null } catch { $failure = $_ }
            $receipt = [IO.File]::ReadAllText($directory + '.result.json') | ConvertFrom-Json
            $nativeRoot = [IO.Path]::GetPathRoot($ownerRoot)
            if ([IO.File]::ReadAllText([IO.Path]::Combine($directory,'drive.txt')) -cne $nativeRoot -or
                [IO.File]::ReadAllText($directory + '.stdout.txt') -notlike '*PRIVATE CHILD STDOUT*' -or
                [IO.File]::ReadAllText($directory + '.stderr.txt') -notlike '*PRIVATE CHILD STDERR*' -or
                ($case -eq 'success' -and ($failure -or $receipt.ExitCode -ne 0 -or $receipt.Status -cne 'PASS')) -or
                ($case -eq 'failure' -and (!$failure -or $receipt.ExitCode -ne 17 -or $receipt.Status -cne 'FAIL'))) { throw 'Standalone Runner boundary lost the native drive, streams, exit or structured status.' }
        }
        $checks.Add('Actual Runner standalone child boundary excludes caller-local C drive and preserves both streams, native 0/17 exits and structured success/failure receipts')

        if ($PSVersionTable.PSVersion.Major -ge 7) {
            foreach ($definition in @(
                @{Ast=$headerAst; File='HeaderContracts.ps1'; Stop="Invoke-Contract 'canonical-lf'"},
                @{Ast=$localizationAst; File='LocalizationContracts.ps1'; Stop='function Test-Rejection'}
            )) {
                $file = [IO.Path]::Combine($Repository,'tests/IntegrationTests/Support',$definition.File)
                $text = [IO.File]::ReadAllText($file)
                $prefix = $text.Substring(0,$text.IndexOf($definition.Stop,[StringComparison]::Ordinal))
                # Substitute only the intrinsic native source directory when an
                # exact entry prefix is evaluated as an inert scriptblock.
                $nativeSupport = "'" + [IO.Path]::GetDirectoryName($file).Replace("'","''") + "'"
                $prefix = $prefix.Replace('$PSScriptRoot',$nativeSupport)
                if ($definition.File -eq 'HeaderContracts.ps1') { $prefix += "`nInvoke-Contract 'shadow-physical' '' {}`n" }
                $prefixPath = [IO.Path]::Combine($ownerRoot,'entry-' + $definition.File)
                [IO.File]::WriteAllText($prefixPath,$prefix)
                & $prefixPath -EvidenceRoot ('FileSystem::' + [IO.Path]::Combine($ownerRoot,$definition.File)) | Out-Null
            }
            $headerLog = [IO.Path]::Combine($ownerRoot,'HeaderContracts.ps1/shadow-physical/check.log')
            if (![IO.File]::Exists($headerLog) -or [IO.File]::ReadAllText($headerLog) -notlike '*PASS Headers:*') { throw 'Actual Header entry/function chain did not reach its physical Git fixture and checker.' }
            $checks.Add('Actual Header and Localization entry/function prefixes create and read physical private fixtures under shadow C with native checker handoffs')
        }
        else { $boundaries.Add('Actual Header/Localization entry prefixes require PowerShell 7.4 and are not executed in Windows PowerShell') }
        if ([IO.Directory]::GetFileSystemEntries($ownerShadow).Length -ne 0) { throw 'A public owner wrote into the caller shadow drive.' }
    }
    finally { Remove-PSDrive -Name C -Scope Local -Force; Set-Location -LiteralPath $oldLocation.Path }
}
# Exact deployment argument expressions are exercised through inert capture;
# real installed cmdlet WhatIf/public-certificate probes remain separate evidence.
& {
    $root = [IO.Path]::Combine($runtimeRoot, 'deployment%23#hash[8]`tick')
    $shadow = [IO.Path]::Combine($runtimeRoot, 'deployment-shadow')
    foreach ($directory in @($root, $shadow)) { [void][IO.Directory]::CreateDirectory($directory) }
    $deploymentAsts = @{}
    foreach ($relative in @('scripts/DevBuildTools.ps1', 'scripts/OfflineDeployment.ps1', 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1',
        'scripts/Initialize-CIDesktop.ps1', 'scripts/IsolatedTestPackage.ps1', 'scripts/Test-PackagedApp.ps1')) {
        $file = [IO.Path]::Combine($Repository, $relative)
        $deploymentAsts[$relative] = [Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($file), [ref]$null, [ref]$null)
        $sources.Add([ordered]@{ Path=$relative; Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$file)).Hash })
    }
    foreach ($definition in @(
        @{File='scripts/DevBuildTools.ps1'; Name='ConvertTo-DevAppxPath'},
        @{File='src/Notepads.Markdown/scripts/FileSystemPaths.ps1'; Name='ConvertTo-FileSystemAppxPath'})) {
        . ([scriptblock]::Create((One-Node $deploymentAsts[$definition.File] Function $definition.Name '').Extent.Text))
    }
    $captured = [Collections.Generic.List[string]]::new()
    function Add-AppxPackage {
        param($Path, $Register, [string[]]$DependencyPath=@())
        foreach ($argument in @($Path, $Register)+$DependencyPath) {
            if (!$argument) { continue }
            $resolved = @($ExecutionContext.SessionState.Path.GetResolvedProviderPathFromPSPath($argument, [ref]([Management.Automation.ProviderInfo]$null)))
            if ($resolved.Count -ne 1 -or [IO.File]::ReadAllText($resolved[0]) -cne 'OWNED LITERAL DEPLOYMENT') { throw 'Deployment argument changed physical identity or selected multiple files.' }
            $captured.Add($resolved[0])
        }
    }
    foreach ($literalLeaf in @('ordinary','tick`[1]','double``tick')) { foreach ($extended in @($false,$true)) {
        $literal = if ($extended) { '\\?\'+[IO.Path]::Combine($root,($literalLeaf+'.')) } else { [IO.Path]::Combine($root,$literalLeaf) }
        [void][IO.Directory]::CreateDirectory($literal)
        $manifestPath = $literal+'\AppxManifest.xml'
        [IO.File]::WriteAllText($manifestPath,'OWNED LITERAL DEPLOYMENT')
        if ($extended) {
            $alias = [IO.Path]::Combine($root,$literalLeaf); [void][IO.Directory]::CreateDirectory($alias)
            [IO.File]::WriteAllText(($alias+'\AppxManifest.xml'),'ORDINARY ALIAS MUST NOT BE SELECTED')
        }
        $path=$manifestPath; $package=$path; $bundle=$path; $siblings=@($path)
        $Session=@{Prior=@{InstallLocation=$literal}}
        New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local | Out-Null
        try {
            foreach ($ast in $deploymentAsts.Values) {
                foreach ($call in @($ast.FindAll({param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq 'Add-AppxPackage'},$true))) {
                    . ([scriptblock]::Create($call.Extent.Text))
                }
            }
            foreach ($name in @('ConvertTo-DevAppxPath','ConvertTo-FileSystemAppxPath')) {
                $argument = & $name $manifestPath
                $resolved = @($ExecutionContext.SessionState.Path.GetResolvedProviderPathFromPSPath($argument,[ref]([Management.Automation.ProviderInfo]$null)))
                if ($resolved.Count -ne 1 -or $resolved[0] -cne $manifestPath) { throw 'Native deployment helper changed a literal path spelling.' }
            }
        } finally { Remove-PSDrive -Name C -Scope Local -Force }
    } }
    if ($captured.Count -ne 54 -or [IO.Directory]::GetFileSystemEntries($shadow).Length) { throw 'Deployment caller inventory or shadow isolation changed.' }
    $checks.Add('All nine actual deployment arguments, including dependency repair, dependency arrays and registration restore, retain literal bytes under shadow C and distinguish extended-dot identity from its ordinary alias')
}

# Hidden membership is part of both data preservation and artifact provenance.
& {
    $root = [IO.Path]::Combine($runtimeRoot,'hidden-membership')
    [void][IO.Directory]::CreateDirectory($root)
    $file = [IO.Path]::Combine($root,'hidden.json'); [IO.File]::WriteAllText($file,'OWNED HIDDEN BYTES')
    [IO.File]::SetAttributes($file,[IO.FileAttributes]::Hidden)
    $folder = [IO.Path]::Combine($root,'dotnet-hidden');[void][IO.Directory]::CreateDirectory($folder)
    [IO.File]::SetAttributes($folder,[IO.FileAttributes]::Hidden)
    $session=@{RunRoot=$root}; $Session=$session; $state=$root; $StringsRoot=$root; $ToolsRoot=$root
    $packageRoot=$root; $packages=$root; $source=$file; $staged=$file; $NativeOutput=$file
    $activation=@{Receipt=$file;ReceiptPattern='*.json'}; $ReceiptPattern='*.json'; $receiptPattern='*.json'
    $members = [Collections.Generic.List[object]]::new()
    foreach ($relative in @('scripts/Build-CI.ps1','scripts/Run-Dev.ps1','scripts/TestBuildIdentity.ps1',
        'scripts/Test-AppLifecycle.ps1','scripts/IsolatedTestPackage.ps1','scripts/Test-Localization.ps1',
        'scripts/DevBuildTools.ps1','src/Notepads.Markdown/scripts/Build-Rust.ps1')) {
        $native = [IO.Path]::Combine($Repository,$relative)
        $ast=[Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($native),[ref]$null,[ref]$null)
        $sources.Add([ordered]@{Path=$relative;Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$native)).Hash})
        foreach ($call in @($ast.FindAll({param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -in @('Get-Item','Get-ChildItem')},$true))) {
            # Select the finite metadata/discovery consumers fixed in this class.
            $text=$call.Extent.Text
            if ($text -match 'Get-Item .*\$(source|staged|NativeOutput)' -or
                $text -match 'Get-ChildItem .*\$(root|StringsRoot|ToolsRoot|packageRoot|packages)' -or
                $text -match 'Get-ChildItem .*\$(session|Session)\.RunRoot' -or
                $text -match 'Get-ChildItem .*\$state' -or $text -match 'Get-Item .*\$activation\.Receipt') {
                # Receipt name filters differ by lifecycle phase; use each actual
                # source command with its filter values bound to the owned file.
                if ($text.Contains('"lifecycle-') -or $text.Contains("'move-entry-") -or ($relative -eq 'scripts/DevBuildTools.ps1' -and !$text.Contains('$ToolsRoot'))) { continue }
                $items=@(. ([scriptblock]::Create($text)))
                if (!$items.Count) { throw "Actual hidden consumer omitted its owned member: $relative : $text" }
                $members.Add([ordered]@{Path=$relative;Line=$call.Extent.StartLineNumber;Count=$items.Count})
            }
        }
    }
    # The data guard must include hidden preexisting identity directories.
    $guardFile=[IO.Path]::Combine($Repository,'scripts/Test-PackagedApp.ps1')
    $guardAst=[Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($guardFile),[ref]$null,[ref]$null)
    $guard=@($guardAst.FindAll({param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -ceq '$priorData'},$true))
    if ($guard.Count -ne 1) { throw 'Missing unique actual prior-data guard.' }
    $guard=$guard[0]
    $oldLocal=$env:LOCALAPPDATA
    try {
        $env:LOCALAPPDATA=$root; $identity=[pscustomobject]@{Name='PRIVATEHIDDEN'}
        $prior=[IO.Path]::Combine($root,'Packages','PRIVATEHIDDEN_fixture');[void][IO.Directory]::CreateDirectory($prior)
        [IO.File]::SetAttributes($prior,[IO.FileAttributes]::Hidden)
        . ([scriptblock]::Create($guard.Extent.Text))
        if ($priorData.Count -ne 1 -or $priorData[0].FullName -cne $prior) { throw 'Prior-data admission omitted a hidden identity directory.' }
    } finally { $env:LOCALAPPDATA=$oldLocal }
    # All reparse targets remain inside this run's owned directory. Refusal must
    # inspect a hidden junction itself, before a native linker can follow it.
    $rustFile=[IO.Path]::Combine($Repository,'src/Notepads.Markdown/scripts/Build-Rust.ps1')
    $rustAst=[Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($rustFile),[ref]$null,[ref]$null)
    . ([scriptblock]::Create((One-Node $rustAst Function Assert-PlainPath '').Extent.Text))
    $target=[IO.Path]::Combine($root,'owned-target');[void][IO.Directory]::CreateDirectory($target)
    [IO.File]::WriteAllText([IO.Path]::Combine($target,'native.lib'),'OWNED INTERNAL REPARSE TARGET')
    $junction=[IO.Path]::Combine($root,'owned-hidden-junction')
    New-Item -ItemType Junction -Path ('FileSystem::'+$junction) -Target $(if ($PSVersionTable.PSVersion.Major -lt 6) { 'FileSystem::' + ($target -replace '([`*?\[\]])', '`$1') } else { $target }) | Out-Null
    [IO.File]::SetAttributes($junction,([IO.File]::GetAttributes($junction) -bor [IO.FileAttributes]::Hidden))
    $metadata=Get-Item -LiteralPath ('FileSystem::'+$junction) -Force
    if (!(($metadata.Attributes -band [IO.FileAttributes]::Hidden) -and ($metadata.Attributes -band [IO.FileAttributes]::ReparsePoint))) { throw 'The owned reparse control must really be hidden.' }
    $failure=$null;try{Assert-PlainPath ([IO.Path]::Combine($junction,'native.lib'))}catch{$failure=$_}
    if (!$failure -or $failure.ToString() -notlike '*cannot traverse a reparse point*' -or [IO.File]::ReadAllText([IO.Path]::Combine($target,'native.lib')) -cne 'OWNED INTERNAL REPARSE TARGET') { throw 'Hidden reparse refusal lost identity or changed its internal target.' }
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,'hidden-consumers.json'),($members|ConvertTo-Json -Depth 4))
    $checks.Add('Actual hidden artifact/receipt/locale/tool discovery and Rust metadata consumers include owned hidden members; prior-user-data guard retains a hidden identity directory')
}

# Run the actual offline entry in a private copied script closure. Only Git and
# source fingerprint boundaries are inert; invalid inputs cannot reach a build.
& {
    $offlineRoot=[IO.Path]::Combine($runtimeRoot,'offline-preflight')
    $scriptRoot=[IO.Path]::Combine($offlineRoot,'scripts');[void][IO.Directory]::CreateDirectory($scriptRoot)
    foreach ($name in @('New-OfflinePackage.ps1','DevBuildTools.ps1')) { [IO.File]::Copy([IO.Path]::Combine($Repository,'scripts',$name),[IO.Path]::Combine($scriptRoot,$name)) }
    [IO.File]::WriteAllText([IO.Path]::Combine($scriptRoot,'TestBuildIdentity.ps1'),"function Get-TestSourceHashes { param(`$Profile) return [ordered]@{ 'owned-source'='CURRENT' } }")
    function git { $global:LASTEXITCODE=0; 'owned-fixture' }
    $rows=[Collections.Generic.List[object]]::new()
    foreach ($kind in @('MissingRoot','MissingReceipt','MalformedReceipt','StaleReceipt','UnknownSource')) {
        $caseRoot=[IO.Path]::Combine($offlineRoot,$kind);[void][IO.Directory]::CreateDirectory($caseRoot)
        $packageRoot=[IO.Path]::Combine($caseRoot,'packages');$output=[IO.Path]::Combine($caseRoot,'output')
        if ($kind-ne'MissingRoot') { [void][IO.Directory]::CreateDirectory($packageRoot) }
        $receipt=switch($kind){ 'MalformedReceipt'{'{'} 'StaleReceipt'{'{"owned-source":"STALE"}'} 'UnknownSource'{'{"unknown":"CURRENT"}'} default{$null} }
        if ($receipt) { [IO.File]::WriteAllText([IO.Path]::Combine($caseRoot,'sources.json'),$receipt) }
        $failure=$null
        try { & ([IO.Path]::Combine($scriptRoot,'New-OfflinePackage.ps1')) -Platform ARM64 -PackageRoot ('FileSystem::'+$packageRoot) -OutputDirectory ('FileSystem::'+$output) -AsDirectory | Out-Null } catch { $failure=$_ }
        $outputExists=[IO.Directory]::Exists($output);$runExists=[IO.Directory]::Exists([IO.Path]::Combine($offlineRoot,'artifacts/offline'))
        $rows.Add([ordered]@{Case=$kind;OutputExists=$outputExists;RunExists=$runExists;Error=$(if($failure){$failure.ToString()}else{$null})})
        [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,'offline-preflight.json'),($rows|ConvertTo-Json -Depth 5))
        if (!$failure -or $outputExists -or $runExists) { throw "Invalid reused source input mutated offline outputs: $kind" }
    }
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,'offline-preflight.json'),($rows|ConvertTo-Json -Depth 5))
    $checks.Add('Actual offline entry rejects missing roots/receipts, malformed JSON, stale hashes and unknown sources before creating output or offline GUID directories')
}

# Exact entry admissions, first I/O and final sinks across the standalone
# contract closure. Compiler/SDK/UI/registration bodies are not executed.
& {
    $mainSourceRecords = $sources
    . ([IO.Path]::Combine($Repository,'scripts/DevBuildTools.ps1'))
$owned=[IO.Path]::Combine([IO.Path]::GetTempPath(),'NpdEntry-'+[guid]::NewGuid().ToString('N').Substring(0,9))
$caller=[IO.Path]::Combine($owned,'caller');$process=[IO.Path]::Combine($owned,'process');$shadow=[IO.Path]::Combine($owned,'shadow')
foreach($directory in @($caller,$process,$shadow)){[void][IO.Directory]::CreateDirectory($directory)}
$rows=[Collections.Generic.List[object]]::new();$entrySources=[Collections.Generic.List[object]]::new()
$rootNames=@('repo','intrinsicRepository','Repository','EvidenceRoot','SourceRoot','BaselineRoot','ValidatorPath','ModuleAttributesPath','NativeProjectPath')
$aliases=@{CI=@('ciFixtureRoot');TestPlatform=@('fixture','scripts');OfflinePackage=@('root','architecture','layout','frameworks');MarkdownAsset=@('module');MarkdownBuild=@('root');Localization=@('fixtureRoot');PathAdmission=@('root');Runner=@('fixtureRoot')}
foreach($file in [IO.Directory]::EnumerateFiles([IO.Path]::Combine($Repository,'tests/IntegrationTests/Support'),'*Contracts.ps1')){
 $name=[IO.Path]::GetFileNameWithoutExtension($file).Replace('Contracts','');$text=[IO.File]::ReadAllText($file)
 $ast=[Management.Automation.Language.Parser]::ParseInput($text,[ref]$null,[ref]$null)
 if(!@($ast.ParamBlock.Parameters|Where-Object{$_.Name.VariablePath.UserPath-ceq'EvidenceRoot'}).Count){continue}
 if($ast.ScriptRequirements -and $ast.ScriptRequirements.RequiredPSVersion -and $PSVersionTable.PSVersion -lt $ast.ScriptRequirements.RequiredPSVersion){continue}
 $relative='tests/IntegrationTests/Support/'+[IO.Path]::GetFileName($file)
 $entrySources.Add([ordered]@{Path=$relative;SHA256=(Get-FileHash -LiteralPath ('FileSystem::'+$file)).Hash})
 $admissions=[Collections.Generic.List[string]]::new();$admissions.Add($ast.ParamBlock.Extent.Text);$admissions.Add("`$ErrorActionPreference='Stop'")
 foreach($statement in $ast.EndBlock.Statements){
  $include=$false
  if($statement-is[Management.Automation.Language.AssignmentStatementAst]-and$statement.Left-is[Management.Automation.Language.VariableExpressionAst]){$include=$statement.Left.VariablePath.UserPath-in$rootNames}
  elseif($statement-is[Management.Automation.Language.IfStatementAst]){$include=$statement.Clauses[0].Item1.Extent.Text-match'^!?\$(EvidenceRoot|Repository|SourceRoot|BaselineRoot|ValidatorPath|ModuleAttributesPath|NativeProjectPath)$'}
  if($include){$admissions.Add($statement.Extent.Text)}
 }
 $prefix=($admissions-join"`n").Replace('$PSScriptRoot',("'"+[IO.Path]::GetDirectoryName($file).Replace("'","''")+"'"))
 $first=@($ast.EndBlock.Statements|Where-Object{$_-isnot[Management.Automation.Language.FunctionDefinitionAst]-and$_.Find({param($n)($n-is[Management.Automation.Language.CommandAst]-and$n.GetCommandName()-ceq'New-Item')-or($n-is[Management.Automation.Language.InvokeMemberExpressionAst]-and$n.Member.Extent.Text-ceq'CreateDirectory')},$true)}|Select-Object -First 1)
 if($first.Count-ne1){throw "No unique initial actual I/O: $name"}
 foreach($origin in @('relative','qualified','named')){& {
  $old=Get-Location;$oldProcess=[Environment]::CurrentDirectory;$drive='EntryOrigin'+[guid]::NewGuid().ToString('N').Substring(0,6)
  $expected=[IO.Path]::Combine($caller,$name+'-'+$origin+'[1]`tick')
  $argument=switch($origin){'relative'{$name+'-'+$origin+'[1]`tick'}'qualified'{'FileSystem::'+$expected}'named'{$drive+':\'+[IO.Path]::GetFileName($expected)}}
  $failure=$null;$anchor=$false;$created=$false;$resultWritten=$null
  $caseShadow=[IO.Path]::Combine($shadow,$name+'-'+$origin);[void][IO.Directory]::CreateDirectory($caseShadow)
  New-PSDrive -Name $drive -PSProvider FileSystem -Root $caller -Scope Local|Out-Null
  Set-Location -LiteralPath ('FileSystem::'+$caller);[Environment]::CurrentDirectory=$process
  New-PSDrive -Name C -PSProvider FileSystem -Root $caseShadow -Scope Local|Out-Null
  try{
   try{
    $parameters=@{EvidenceRoot=$argument}
    if(@($ast.ParamBlock.Parameters|Where-Object{$_.Name.VariablePath.UserPath-ceq'Repository'}).Count){$parameters.Repository='FileSystem::'+$Repository}
    $setup=$prefix+"`n"+'[pscustomobject]@{Evidence=$EvidenceRoot;Repository=$Repository;Repo=$repo}'
    $value=& ([scriptblock]::Create($setup)) @parameters
    $EvidenceRoot=$value.Evidence;$repo=if($value.Repo){$value.Repo}else{$value.Repository}
    $anchor=$EvidenceRoot-ceq$expected
    foreach($alias in $aliases[$name]){
     $assignment=@($ast.EndBlock.Statements|Where-Object{$_-is[Management.Automation.Language.AssignmentStatementAst]-and$_.Left.Extent.Text-ceq('$'+$alias)}|Select-Object -First 1)
     if($assignment.Count-ne1){throw "Missing actual root alias: $name/$alias"}
     . ([scriptblock]::Create($assignment[0].Extent.Text))
    }
    . ([scriptblock]::Create($first[0].Extent.Text))|Out-Null
    $created=[IO.Directory]::Exists($expected)
    $sinks=@($ast.FindAll({param($n)$n-is[Management.Automation.Language.CommandAst]-and$n.GetCommandName()-ceq'Set-Content'-and($n.Extent.Text.Contains("'checks.json'")-or$n.Extent.Text.Contains("'verified-cases.json'"))},$true))
    if($sinks.Count-eq1){
     $checks=@('OWNED ENTRY '+$name);$cases=$checks;. ([scriptblock]::Create($sinks[0].Parent.Extent.Text))
     $resultName=if($sinks[0].Extent.Text.Contains('verified-cases')){'verified-cases.json'}else{'checks.json'}
     $resultRoot=if($name-eq'MarkdownBuild'){$root}else{$expected}
     $resultWritten=([IO.File]::ReadAllText([IO.Path]::Combine($resultRoot,$resultName))|ConvertFrom-Json)-ceq('OWNED ENTRY '+$name)
    }
    if(@([IO.Directory]::EnumerateFileSystemEntries($caseShadow)).Count){throw 'Actual entry wrote output into its caller shadow.'}
    if(!$anchor-or!$created-or$resultWritten-eq$false){throw 'Actual entry admission/I-O/result sink disagrees with the advertised native root.'}
   }catch{$failure=$_}
  }finally{Remove-PSDrive -Name C -Scope Local -Force;Set-Location -LiteralPath $old.Path;[Environment]::CurrentDirectory=$oldProcess;Remove-PSDrive -Name $drive -Scope Local -Force}
  $rows.Add([ordered]@{Owner=$name;Origin=$origin;Expected=$expected;Admitted=$(if($value){$value.Evidence}else{$null});Anchor=$anchor;ActualFirstIO=$created;ActualResult=$resultWritten;FirstIOSource=$first[0].Extent.Text;Error=$(if($failure){$failure.ToString()}else{$null})})
 }}
}
[IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,'contract-entry-boundaries.json'),([ordered]@{Engine=$PSVersionTable.PSVersion.ToString();OwnedRoot=$owned;Sources=@($entrySources);Rows=@($rows)}|ConvertTo-Json -Depth 6))
if(@($rows|Where-Object Error).Count){throw 'Contract entry boundary failed; inspect results.json.'}

    foreach ($record in $entrySources) { $mainSourceRecords.Add($record) }
    $checks.Add('All standalone contract root admissions, actual first I/O and result sinks retain relative/qualified/named caller origin under divergent cwd and shadow C')
}

# Exercise the six admitted-native standalone owners past their first actual
# I/O, through native input consumers and final result sinks. SDK bodies stay
# outside this pure-I/O probe; source statements are executed without substitutes.
& {
    $EvidenceRootForStandalone=$EvidenceRoot;$standaloneChecks=$checks
    $nativeBase=[IO.Path]::Combine($runtimeRoot,'standalone-native[6]`tick')
    $shadow=[IO.Path]::Combine($runtimeRoot,'standalone-shadow')
    foreach($directory in @($nativeBase,$shadow)){[void][IO.Directory]::CreateDirectory($directory)}
    $drive='StandaloneNative'+[guid]::NewGuid().ToString('N').Substring(0,8)
    $previousLocation=Get-Location; $previousProcess=[Environment]::CurrentDirectory
    $callerC=(Get-PSDrive C).Root
    $rows=[Collections.Generic.List[object]]::new()
    New-PSDrive -Name $drive -PSProvider FileSystem -Root $nativeBase -Scope Local | Out-Null
    New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local | Out-Null
    try {
        foreach($definition in @(
            @{Name='DevBuild';Stop='$checks = '},
            @{Name='OfflinePackage';Stop='$helper = '},
            @{Name='SourceBackup';Stop='$isolatedGitConfig = '},
            @{Name='MarkdownAsset';Stop='function Write-Fixture'},
            @{Name='MarkdownBuild';Stop='$stub = '},
            @{Name='NativeAot';Stop='$checks = '})) {
            foreach($origin in @('qualified','named')) {
                $case=$definition.Name+'-'+$origin
                $expected=[IO.Path]::Combine($nativeBase,$case)
                $inputRoot=if($origin-eq'qualified'){'FileSystem::'+$expected}else{$drive+':\'+$case}
                $relative='tests/IntegrationTests/Support/'+$definition.Name+'Contracts.ps1'
                $file=[IO.Path]::Combine($Repository,$relative);$text=[IO.File]::ReadAllText($file)
                $ast=[Management.Automation.Language.Parser]::ParseInput($text,[ref]$null,[ref]$null)
                $sources.Add([ordered]@{Path=$relative;Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$file)).Hash})
                $end=$text.IndexOf($definition.Stop,[StringComparison]::Ordinal)
                if($end-lt0){throw "Missing exact standalone entry boundary: $case"}
                $prefix=$text.Substring(0,$end).Replace('$PSScriptRoot',("'"+[IO.Path]::GetDirectoryName($file).Replace("'","''")+"'"))
                $prefix+='[pscustomobject]@{ Evidence=$EvidenceRoot; Root=$root; Module=$module; Validator=$ValidatorPath; Project=$NativeProjectPath }'
                $input=[IO.Path]::Combine($nativeBase,$case+'-input[2]`tick.ps1')
                $mappedInput=[IO.Path]::Combine($shadow,$input.Substring([IO.Path]::GetPathRoot($input).Length))
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($mappedInput))
                $isProject=$definition.Name-eq'MarkdownBuild'
                $nativeBytes=if($isProject){'<Project Origin="NATIVE" />'}else{'{"Origin":"NATIVE"}'}
                $shadowBytes=if($isProject){'<Project Origin="SHADOW" />'}else{'{"Origin":"SHADOW"}'}
                [IO.File]::WriteAllText($input,$nativeBytes);[IO.File]::WriteAllText($mappedInput,$shadowBytes)
                $arguments=@{EvidenceRoot=$inputRoot}
                $explicitInput=if($origin-eq'qualified'){'FileSystem::'+$input}else{$drive+':\'+[IO.Path]::GetFileName($input)}
                if($definition.Name-eq'MarkdownAsset'){$arguments.ValidatorPath=$explicitInput}
                if($isProject){$arguments.NativeProjectPath=$explicitInput}
                if($definition.Name-eq'NativeAot') {
                    $nativeAssets=[IO.Path]::Combine($expected,'obj/project.assets.json')
                    $mappedAssets=[IO.Path]::Combine($shadow,$nativeAssets.Substring([IO.Path]::GetPathRoot($nativeAssets).Length))
                    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($mappedAssets))
                    [IO.File]::WriteAllText($mappedAssets,$shadowBytes)
                }
                $beforeShadow=@([IO.Directory]::EnumerateFileSystemEntries($shadow,'*',[IO.SearchOption]::AllDirectories))
                $failure=$null;$entry=$null;$inputVerified=$false;$resultsVerified=$false;$firstIOVerified=$false
                try {
                    $root=$null;$module=$null;$ValidatorPath=$null;$NativeProjectPath=$null
                    $entry=& ([scriptblock]::Create($prefix)) @arguments
                    $firstIOVerified=[IO.Directory]::Exists($expected)
                    if(!$firstIOVerified){throw 'Actual initial I/O did not create the admitted native root.'}
                    if($definition.Name-eq'MarkdownAsset') {
                        $ValidatorPath=$entry.Validator;$fixtureValidator=[IO.Path]::Combine($expected,'copied-validator.ps1')
                        $copy=One-Node $ast Command Copy-Item '$ValidatorPath'
                        . ([scriptblock]::Create($copy.Extent.Text))
                        $inputVerified=[IO.File]::ReadAllText($fixtureValidator)-ceq$nativeBytes
                    } elseif($isProject) {
                        $NativeProjectPath=$entry.Project
                        $read=One-Node $ast Command Get-Content '$NativeProjectPath'
                        [xml]$projectText=. ([scriptblock]::Create($read.Extent.Text))
                        $inputVerified=$projectText.Project.Origin-ceq'NATIVE'
                    } elseif($definition.Name-eq'SourceBackup') {
                        $result=@{Manifest=$input}
                        $read=One-Node $ast Command Get-Content '$result.Manifest'
                        $inputVerified=(. ([scriptblock]::Create($read.Parent.Extent.Text))).Origin-ceq'NATIVE'
                        $fixture=[IO.Path]::Combine($expected,'junction-target');$junction=[IO.Path]::Combine($expected,'junction-link')
                        [void][IO.Directory]::CreateDirectory($fixture)
                        [IO.File]::WriteAllText([IO.Path]::Combine($fixture,'marker.bin'),'OWNED NATIVE JUNCTION TARGET')
                        $targetAdmission=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text-ceq'$junctionTarget'},$true))
                        if($targetAdmission.Count){. ([scriptblock]::Create($targetAdmission[0].Extent.Text))}
                        $makeJunction=One-Node $ast Command New-Item '$junction'
                        . ([scriptblock]::Create($makeJunction.Extent.Text)) | Out-Null
                        $inputVerified=$inputVerified-and[IO.File]::ReadAllText([IO.Path]::Combine($junction,'marker.bin'))-ceq'OWNED NATIVE JUNCTION TARGET'
                    } elseif($definition.Name-eq'NativeAot') {
                        $EvidenceRoot=$entry.Evidence;$staleDirectory=[IO.Path]::Combine($expected,'stale/0.0.1/build')
                        foreach($call in @($ast.FindAll({param($n)$n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName()-ceq'New-Item' -and ($n.Extent.Text.Contains('$staleDirectory')-or$n.Extent.Text.Contains("'obj'"))},$true))) {
                            . ([scriptblock]::Create($call.Extent.Text)) | Out-Null
                        }
                        $assetsPath=[IO.Path]::Combine($expected,'obj/project.assets.json')
                        [IO.File]::WriteAllText($assetsPath,$nativeBytes)
                        $read=One-Node $ast Command Get-Content 'project.assets.json'
                        $inputVerified=(. ([scriptblock]::Create($read.Parent.Extent.Text))).Origin-ceq'NATIVE'
                    } elseif($definition.Name-eq'OfflinePackage') {
                        $root=$entry.Root;$info=[ordered]@{Files=@()}
                        . ([scriptblock]::Create((One-Node $ast Function Write-Receipt '').Extent.Text))
                        Write-Receipt
                        $receipt=[IO.File]::ReadAllText([IO.Path]::Combine($root,'bundle.json'))|ConvertFrom-Json
                        $inputVerified=[IO.Directory]::Exists([IO.Path]::Combine($entry.Root,'Dependencies'))-and
                            [IO.File]::ReadAllText([IO.Path]::Combine($entry.Root,'Install.ps1'))-ceq[IO.File]::ReadAllText([IO.Path]::Combine($Repository,'scripts/Install-Offline.ps1'))-and
                            $receipt.Files.Count-eq2
                        foreach ($pair in @(@('Install.ps1','Install-Offline.ps1'),@('OfflineDeployment.ps1','OfflineDeployment.ps1'))) {
                            $sourcePath=[IO.Path]::Combine($Repository,'scripts',$pair[1])
                            $record=@($receipt.Files | Where-Object Path -CEQ $pair[0])
                            $inputVerified=$inputVerified-and$record.Count-eq1-and
                                [IO.File]::ReadAllText([IO.Path]::Combine($entry.Root,$pair[0]))-ceq[IO.File]::ReadAllText($sourcePath)-and
                                $record[0].Sha256-ceq(Get-FileHash -LiteralPath ('FileSystem::'+$sourcePath)).Hash
                        }
                    } else {
                        $EvidenceRoot=$entry.Evidence;$oldEngineOutput='OWNED NATIVE OLD ENGINE LOG'
                        $logSink=One-Node $ast Command Set-Content 'test-entry-old-engine.log'
                        . ([scriptblock]::Create($logSink.Parent.Extent.Text))
                        $inputVerified=[IO.File]::ReadAllText([IO.Path]::Combine($EvidenceRoot,'test-entry-old-engine.log')).Trim()-ceq$oldEngineOutput
                    }
                    if(!$inputVerified){throw 'An actual native input copy/read selected shadow bytes.'}
                    $EvidenceRoot=$entry.Evidence;$root=$entry.Root
                    $checks=[Collections.Generic.List[string]]::new();$checks.Add('OWNED NATIVE RESULT '+$case)
                    $sink=One-Node $ast Command Set-Content "'checks.json'"
                    . ([scriptblock]::Create($sink.Parent.Extent.Text))
                    $resultRoot=if($isProject){$entry.Root}else{$entry.Evidence}
                    $resultPath=[IO.Path]::Combine($resultRoot,'checks.json')
                    $resultsVerified=([IO.File]::ReadAllText($resultPath)|ConvertFrom-Json)-ceq('OWNED NATIVE RESULT '+$case)
                    if(!$resultsVerified){throw 'Actual checks sink did not publish the expected native JSON bytes.'}
                    $afterShadow=@([IO.Directory]::EnumerateFileSystemEntries($shadow,'*',[IO.SearchOption]::AllDirectories))
                    if(($beforeShadow-join"`n")-cne($afterShadow-join"`n")-or[IO.File]::ReadAllText($mappedInput)-cne$shadowBytes){throw 'Standalone owner wrote new output into the caller shadow.'}
                    if((Get-PSDrive C).Root-cne$shadow-or(Get-PSDrive $drive).Root-cne$nativeBase-or(Get-Location).Path-cne$previousLocation.Path-or[Environment]::CurrentDirectory-cne$previousProcess){throw 'Standalone boundary changed caller drives or working directory.'}
                } catch {$failure=$_}
                $rows.Add([ordered]@{Case=$case;Source=$relative;NativeRoot=$expected;FirstIO=$firstIOVerified;NativeInput=$inputVerified;NativeResults=$resultsVerified;Error=$(if($failure){$failure.ToString()}else{$null})})
                [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRootForStandalone,'standalone-native-handoffs.json'),($rows|ConvertTo-Json -Depth 6))
            }
        }
    } finally {Remove-PSDrive -Name C -Scope Local -Force;Remove-PSDrive -Name $drive -Scope Local -Force;Set-Location -LiteralPath $previousLocation.Path;[Environment]::CurrentDirectory=$previousProcess}
    if((Get-PSDrive C).Root-cne$callerC-or@($rows|Where-Object Error).Count){throw 'A standalone native I/O boundary failed; inspect standalone-native-handoffs.json.'}
    $standaloneChecks.Add('Six actual standalone owners retain qualified/named input origin across first I/O, validator/project/receipt reads and final JSON sinks under shadow C without caller mutation')
}

# Ordinary PSDrive cwd rows must retain Drive identity as well as native bytes.
# Execute the actual internal setup/move statements, including provider overrides.
& {
    $cwdEvidence=$EvidenceRoot
    $owned=[IO.Path]::Combine([IO.Path]::GetTempPath(),'NpdCwd-'+[guid]::NewGuid().ToString('N').Substring(0,12))
    $nativeBase=[IO.Path]::Combine($owned,'native[1]`tick');$shadow=[IO.Path]::Combine($owned,'shadow')
    foreach($directory in @($nativeBase,$shadow)){[void][IO.Directory]::CreateDirectory($directory)}
    $oldCwd=Get-Location;$oldProcessCwd=[Environment]::CurrentDirectory;$oldCRoot=(Get-PSDrive C).Root
    $originDrive='CwdOrigin'+[guid]::NewGuid().ToString('N').Substring(0,8)
    $cwdRows=[Collections.Generic.List[object]]::new()
    $toolsPath=[IO.Path]::Combine($Repository,'scripts/DevBuildTools.ps1')
    $toolsAst=[Management.Automation.Language.Parser]::ParseFile($toolsPath,[ref]$null,[ref]$null)
    . ([scriptblock]::Create((One-Node $toolsAst Function Resolve-DevFileSystemPath '').Extent.Text))
    $sources.Add([ordered]@{Path='scripts/DevBuildTools.ps1';Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$toolsPath)).Hash})
    $cwdFsPath=[IO.Path]::Combine($Repository,'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
    $cwdFsAst=[Management.Automation.Language.Parser]::ParseFile($cwdFsPath,[ref]$null,[ref]$null)
    $cwdPolicyPath=[IO.Path]::Combine($Repository,'src/Notepads.Markdown/scripts/RustToolchain.ps1')
    $cwdPolicyAst=[Management.Automation.Language.Parser]::ParseFile($cwdPolicyPath,[ref]$null,[ref]$null)
    foreach($path in @($cwdFsPath,$cwdPolicyPath)){$sources.Add([ordered]@{Path=$path.Substring($repositoryPrefix.Length).Replace('\','/');Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$path)).Hash})}
    function Cwd-Assignment($Ast,[string]$Name,[string]$Contains='') {
        $nodes=@($Ast.FindAll({param($n)$n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text-ceq('$'+$Name) -and $n.Extent.Text.Contains($Contains)},$true))
        if($nodes.Count-ne1){throw "Missing unique actual cwd assignment: $Name / $Contains"};return $nodes[0]
    }
    function Observe-ActualCwd([string]$Owner,[string]$Origin,[string]$Context,[string]$ExpectedNative,[string]$ExpectedDrive,[bool]$Registry,[string]$RelativeChannel) {
        $current=Get-Location
        $selected=if($Registry){$ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath}else{$current.ProviderPath}
        $actualDrive=if($current.Drive){$current.Drive.Name}else{''}
        $markerText=[IO.File]::ReadAllText([IO.Path]::Combine([IO.Path]::Combine($selected,'module'),'rust-toolchain.toml'))

        $selectedOrdinary=Resolve-OrdinaryFileSystemPath ('FileSystem::'+$selected)
        $passed=[string]::Equals($selectedOrdinary.TrimEnd([char[]]'\/'),[IO.Path]::GetFullPath($ExpectedNative).TrimEnd([char[]]'\/'),[StringComparison]::OrdinalIgnoreCase)-and
            $actualDrive-ceq$ExpectedDrive-and$markerText-ceq'channel = "1.2.3"'-and$RelativeChannel-ceq'1.2.3'-and
            (($Registry-and$current.Provider.Name-eq'Registry')-or(!$Registry-and$current.Provider.Name-eq'FileSystem'))
        $cwdRows.Add([ordered]@{Owner=$Owner;Origin=$Origin;Context=$Context;ExpectedNative=$ExpectedNative;ActualNative=$selected;CanonicalNative=$selectedOrdinary;ExpectedDrive=$ExpectedDrive;ActualDrive=$actualDrive;DriveIsNull=($null-eq$current.Drive);SourceStatement=$actualMoveSource;SourceLine=$actualMoveLine;Provider=$current.Provider.Name;MarkerText=$markerText;RelativePolicyChannel=$RelativeChannel;Passed=$passed})
        if(!$passed){throw "Actual cwd lost native/ordinary/provider identity: $Owner / $Origin / $Context"}
    }
    New-PSDrive -Name $originDrive -PSProvider FileSystem -Root $nativeBase -Scope Local|Out-Null
    New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local|Out-Null
    try {
        foreach($owner in @('DevBuild','MarkdownBuild','PathAdmission')) {
            $relative='tests/IntegrationTests/Support/'+$owner+'Contracts.ps1';$file=[IO.Path]::Combine($Repository,$relative)
            $ast=[Management.Automation.Language.Parser]::ParseFile($file,[ref]$null,[ref]$null)
            $sources.Add([ordered]@{Path=$relative;Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$file)).Hash})
            foreach($origin in @('qualified','named')) {
                $failure=$null
                try { & {
                    $caseRoot=[IO.Path]::Combine($nativeBase,$owner+'-'+$origin)
                    $EvidenceRoot=if($origin-eq'qualified'){'FileSystem::'+$caseRoot}else{$originDrive+':\'+$owner+'-'+$origin}
                    . ([scriptblock]::Create((Cwd-Assignment $ast EvidenceRoot 'Resolve-').Extent.Text))
                    if($EvidenceRoot-cne$caseRoot){throw 'Actual owner evidence admission changed native cwd input.'}
                    # These exact policy/admission functions execute in the owned
                    # fixture scope where its local named drives are defined.
                    foreach($name in @('Resolve-OrdinaryFileSystemPath','Resolve-FileSystemDirectoryPath')){. ([scriptblock]::Create((One-Node $cwdFsAst Function $name '').Extent.Text))}
                    . ([scriptblock]::Create((One-Node $cwdPolicyAst Function Read-MarkdownRustPolicy '').Extent.Text))
                    if($owner-eq'DevBuild') {
                        foreach($name in @('pathLocation','pathProcess','fileDrive')){. ([scriptblock]::Create((Cwd-Assignment $ast $name).Extent.Text))}
                        $locations=@($pathLocation);$processRoot=$pathProcess
                    } elseif($owner-eq'MarkdownBuild') {
                        foreach($name in @('root','policyFixture','locationRoot','processRoot','drive')){. ([scriptblock]::Create((Cwd-Assignment $ast $name).Extent.Text))}
                        $locations=@($locationRoot)
                    } else {
                        foreach($name in @('root','processRoot')){. ([scriptblock]::Create((Cwd-Assignment $ast $name).Extent.Text))}
                        $locations=@('ordinary','direct','ordinary[1]','direct[1]','extended','extended[1]','registry','shadow[1]')
                    }
                    [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($processRoot,'module'))
                    [IO.File]::WriteAllText([IO.Path]::Combine($processRoot,'module/rust-toolchain.toml'),'channel = "9.8.7"')
                    foreach($case in $locations) {
                        if($owner-eq'PathAdmission'){$context=$case;. ([scriptblock]::Create((Cwd-Assignment $ast locationRoot).Extent.Text))}
                        $selectedRoot=if($owner-eq'DevBuild'){$pathLocation}else{$locationRoot}
                        [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($selectedRoot,'module'))
                        [IO.File]::WriteAllText([IO.Path]::Combine($selectedRoot,'module/rust-toolchain.toml'),'channel = "1.2.3"')
                        $mapped=[IO.Path]::Combine($shadow,$selectedRoot.Substring([IO.Path]::GetPathRoot($selectedRoot).Length))
                        [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($mapped,'module'))
                        [IO.File]::WriteAllText([IO.Path]::Combine($mapped,'module/rust-toolchain.toml'),'channel = "9.8.7"')
                        $ownedDrive=$null
                        try {
                            if($owner-eq'DevBuild') {
                                . ([scriptblock]::Create((One-Node $ast Command New-PSDrive '-Name $fileDrive ').Extent.Text)) | Out-Null;$ownedDrive=$fileDrive
                                $loop=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.ForEachStatementAst] -and $n.Variable.Extent.Text-ceq'$location' -and $n.Condition.Extent.Text.Contains('HKLM:') -and ($n.Condition.Extent.Text.Contains('$pathLocation')-or$n.Condition.Extent.Text.Contains('$fileDrive'))},$true))
                                if($loop.Count-ne1){throw 'Missing actual Dev ordinary/Registry loop.'}
                                $setup=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName()-ceq'Set-Location' -and $n.Extent.Text.Contains("'FileSystem::' + `$pathLocation")},$true)|Sort-Object {$_.Extent.StartOffset})
                                $actualMoveSource=$setup[0].Extent.Text;$actualMoveLine=$setup[0].Extent.StartLineNumber
                                . ([scriptblock]::Create($actualMoveSource))
                                $relativePolicy=Read-MarkdownRustPolicy 'module'
                                Observe-ActualCwd $owner $origin 'direct-setup' $selectedRoot $null $false $relativePolicy.Channel
                                $processMove=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text-ceq'[Environment]::CurrentDirectory' -and $n.Right.Extent.Text-ceq'$pathProcess'},$true))
                                if($processMove.Count-ne1){throw 'Missing actual Dev process cwd mutation.'}
                                . ([scriptblock]::Create($processMove[0].Extent.Text))
                                foreach($location in @(. ([scriptblock]::Create($loop[0].Condition.Extent.Text)))) {
                                    $move=One-Node $ast Command Set-Location '-LiteralPath $location'
                                    $actualMoveSource=$move.Extent.Text;$actualMoveLine=$move.Extent.StartLineNumber
                                    . ([scriptblock]::Create($actualMoveSource))
                                    $cache=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text.Contains('Get-PSDrive -Name $fileDrive')},$true))
                                    if($cache.Count){. ([scriptblock]::Create($cache[0].Extent.Text))}
                                    $registry=$location.StartsWith('HKLM:',[StringComparison]::Ordinal)
                                    $relativePolicy=Read-MarkdownRustPolicy $(if($registry){'FileSystem::module'}else{'module'})
                                    Observe-ActualCwd $owner $origin $(if($registry){'registry'}else{'ordinary'}) $selectedRoot $(if($registry){'HKLM'}else{$ownedDrive}) $registry $relativePolicy.Channel
                                }
                            } elseif($owner-eq'MarkdownBuild') {
                                . ([scriptblock]::Create((One-Node $ast Command New-PSDrive '-Name $drive ').Extent.Text)) | Out-Null;$ownedDrive=$drive
                                $moves=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName()-ceq'Set-Location' -and ($n.Extent.Text.Contains('$locationRoot')-or$n.Extent.Text.Contains("(`$drive + ':\')"))},$true)|Sort-Object {$_.Extent.StartOffset})
                                if($moves.Count-ne3){throw 'Missing actual Markdown direct/ordinary/direct sequence.'}
                                for($index=0;$index-lt3;$index++) {
                                    $actualMoveSource=$moves[$index].Extent.Text;$actualMoveLine=$moves[$index].Extent.StartLineNumber
                                    . ([scriptblock]::Create($actualMoveSource))
                                    $cache=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text.Contains('Get-PSDrive -Name $drive') -and $n.Extent.StartOffset -gt $moves[$index].Extent.StartOffset},$true)|Sort-Object {$_.Extent.StartOffset})
                                    if($index-gt0-and$cache.Count){. ([scriptblock]::Create($cache[0].Extent.Text))}
                                    [Environment]::CurrentDirectory=$processRoot
                                    $relativePolicy=Read-MarkdownRustPolicy 'module'
                                    Observe-ActualCwd $owner $origin ('sequence-'+$index) $selectedRoot $(if($index-eq1){$ownedDrive}else{$null}) $false $relativePolicy.Channel
                                }
                            } else {
                                . ([scriptblock]::Create((Cwd-Assignment $ast driveName).Extent.Text))
                                . ([scriptblock]::Create((One-Node $ast Command New-PSDrive '-Name $driveName ').Extent.Text)) | Out-Null;$ownedDrive=$driveName
                                $move=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName()-ceq'Set-Location' -and ($n.Extent.Text-ceq'Set-Location -LiteralPath $locationRoot'-or$n.Extent.Text.Contains("(`$driveName+':\')"))},$true))
                                if($move.Count-ne1){throw 'Missing actual PathAdmission initial cwd.'}
                                $actualMoveSource=$move[0].Extent.Text;$actualMoveLine=$move[0].Extent.StartLineNumber
                                . ([scriptblock]::Create($actualMoveSource))
                                $override=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.IfStatementAst] -and $n.Extent.Text.StartsWith("if(`$context.StartsWith('direct'",[StringComparison]::Ordinal)},$true))
                                if($override.Count-ne1){throw 'Missing actual PathAdmission provider overrides.'}
                                . ([scriptblock]::Create($override[0].Extent.Text))
                                $cache=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text.Contains('Get-PSDrive -Name $driveName')},$true))
                                if($cache.Count){. ([scriptblock]::Create($cache[0].Extent.Text))}
                                [Environment]::CurrentDirectory=$processRoot
                                $registry=$context-eq'registry';$ordinary=$context.StartsWith('ordinary',[StringComparison]::Ordinal)
                                $relativePolicy=Read-MarkdownRustPolicy $(if($registry){'FileSystem::module'}else{'module'})
                                Observe-ActualCwd $owner $origin $context $selectedRoot $(if($registry){'HKLM'}elseif($ordinary){$ownedDrive}else{$null}) $registry $relativePolicy.Channel
                            }
                        } finally {Set-Location -LiteralPath ('FileSystem::'+$nativeBase);if($ownedDrive){Remove-PSDrive -Name $ownedDrive -Scope Local -Force}}
                    }
                } } catch {$failure=$_}
                if($failure){$cwdRows.Add([ordered]@{Owner=$owner;Origin=$origin;Passed=$false;Error=$failure.ToString()})}
            }
        }
    } finally {Remove-PSDrive -Name C -Scope Local -Force;Set-Location -LiteralPath $oldCwd.Path;[Environment]::CurrentDirectory=$oldProcessCwd;Remove-PSDrive -Name $originDrive -Scope Local -Force}
    [IO.File]::WriteAllText([IO.Path]::Combine($cwdEvidence,'internal-cwd-handoffs.json'),($cwdRows|ConvertTo-Json -Depth 5))
    if(@($cwdRows|Where-Object{!$_.Passed}).Count-or(Get-PSDrive C).Root-cne$oldCRoot){throw 'An exact internal ordinary/provider cwd handoff failed.'}
}

# Actual module consumers, not Module.Path metadata, distinguish loaded code.
& {
    $owned=[IO.Path]::Combine([IO.Path]::GetTempPath(),'NpdImport-'+[guid]::NewGuid().ToString('N').Substring(0,9))
    [void][IO.Directory]::CreateDirectory($owned)
    $rows=[Collections.Generic.List[object]]::new()
    $toolsFile=[IO.Path]::Combine($Repository,'scripts/DevBuildTools.ps1')
    $toolsAst=[Management.Automation.Language.Parser]::ParseFile($toolsFile,[ref]$null,[ref]$null)
    $sources.Add([ordered]@{Path='scripts/DevBuildTools.ps1';Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$toolsFile)).Hash})
    if($PSVersionTable.PSVersion.Major-lt6){
        $bootstrap=@($toolsAst.EndBlock.Statements|Where-Object{$_-is[Management.Automation.Language.IfStatementAst]-and$_.Extent.Text.Contains('Microsoft.PowerShell.Utility.psd1')})
        if($bootstrap.Count-ne1){throw 'Missing actual PS5 bootstrap.'}
        foreach($mode in @('RawControl','Actual')){& {
            $shadow=[IO.Path]::Combine($owned,$mode);[void][IO.Directory]::CreateDirectory($shadow);$markers=@()
            foreach($name in @('Microsoft.PowerShell.Utility','Microsoft.PowerShell.Security')){
                $native=[IO.Path]::Combine($PSHOME,'Modules',$name,$name+'.psd1')
                $mapped=[IO.Path]::Combine($shadow,$native.Substring([IO.Path]::GetPathRoot($native).Length));[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($mapped))
                $markers+=[IO.Path]::Combine([IO.Path]::GetDirectoryName($mapped),'executed.txt')
                [IO.File]::WriteAllText($mapped,("@{ModuleVersion='99.0.0';GUID='"+[guid]::NewGuid().ToString()+"';RootModule='owned-shadow.psm1';FunctionsToExport=@()}"))
                [IO.File]::WriteAllText([IO.Path]::Combine([IO.Path]::GetDirectoryName($mapped),'owned-shadow.psm1'),"[IO.File]::WriteAllText([IO.Path]::Combine(`$PSScriptRoot,'executed.txt'),'OWNED SHADOW MODULE EXECUTED')")
            }
            New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local|Out-Null
            try{
                if($mode-eq'Actual'){. ([scriptblock]::Create($bootstrap[0].Extent.Text))}
                else{foreach($name in @('Microsoft.PowerShell.Utility','Microsoft.PowerShell.Security')){Import-Module ([IO.Path]::Combine($PSHOME,'Modules',$name,$name+'.psd1')) -Force}}
            }finally{Remove-PSDrive -Name C -Scope Local -Force}
            $executed=@($markers|Where-Object{[IO.File]::Exists($_)}).Count
            $rows.Add([ordered]@{Consumer='Actual PS5 bootstrap';Mode=$mode;ShadowRootModulesExecuted=$executed})
            if(($mode-eq'Actual'-and$executed-ne0)-or($mode-eq'RawControl'-and$executed-ne2)){throw 'The actual bootstrap consumed a populated shadow or its negative control failed.'}
        }}
    }
    $buildFile=[IO.Path]::Combine($Repository,'src/Notepads.Markdown/scripts/Build-Rust.ps1')
    $buildAst=[Management.Automation.Language.Parser]::ParseFile($buildFile,[ref]$null,[ref]$null)
    $import=One-Node $buildAst Command Import-Module 'Microsoft.VisualStudio.DevShell.dll'
    $sources.Add([ordered]@{Path='src/Notepads.Markdown/scripts/Build-Rust.ps1';Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$buildFile)).Hash})
    $utility=(Get-Command ConvertTo-Json).ImplementingType.Assembly.Location
    $management=(Get-Command Get-ChildItem).ImplementingType.Assembly.Location
    foreach($leaf in @('vs[1]','vs`[1]','vs``name')){& {
        $vsRoot=[IO.Path]::Combine($owned,$leaf);$native=[IO.Path]::Combine($vsRoot,'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($native));[IO.File]::Copy($utility,$native)
        if($leaf-eq'vs[1]'){$sibling=[IO.Path]::Combine($owned,'vs1','Common7/Tools/Microsoft.VisualStudio.DevShell.dll');[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($sibling));[IO.File]::Copy($management,$sibling)}
        $observation=@{Utility=$false;Management=$false;Argument=$null}
        function Import-Module {
            param([string]$Name)
            $loaded=Microsoft.PowerShell.Core\Import-Module -Name $Name -PassThru -ErrorAction Stop
            $observation.Argument=$Name
            $observation.Utility=$loaded.ExportedCmdlets.ContainsKey('ConvertTo-Json')
            $observation.Management=$loaded.ExportedCmdlets.ContainsKey('Get-ChildItem')
        }
        . ([scriptblock]::Create($import.Extent.Text))
        $rows.Add([ordered]@{Consumer='Actual DevShell import expression';Leaf=$leaf;Argument=$observation.Argument;ExpectedUtilityExport=$observation.Utility;WrongSiblingManagementExport=$observation.Management})
        if(!$observation.Utility-or$observation.Management){throw 'Actual DevShell import selected a wildcard sibling or different bytes.'}
    }}
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,'literal-module-imports.json'),($rows|ConvertTo-Json -Depth 5))
    $checks.Add('Actual native module imports preserve literal bracket/backtick paths and reject populated shadow PS5 root-module execution')
}

# Reset actual private result/gate leaves and discover actual hidden evidence.
& {
    $owned=[IO.Path]::Combine([IO.Path]::GetTempPath(),'NpdReset-'+[guid]::NewGuid().ToString('N').Substring(0,9));[void][IO.Directory]::CreateDirectory($owned)
    $rows=[Collections.Generic.List[object]]::new()
    foreach($relative in @('scripts/IsolatedTestPackage.ps1','scripts/Test-AppLifecycle.ps1')){
        $file=[IO.Path]::Combine($Repository,$relative);$ast=[Management.Automation.Language.Parser]::ParseFile($file,[ref]$null,[ref]$null)
        $sources.Add([ordered]@{Path=$relative;Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$file)).Hash})
        $resets=@($ast.FindAll({param($node)$node-is[Management.Automation.Language.CommandAst]-and$node.GetCommandName()-ceq'Remove-Item'},$true))
        foreach($reset in $resets){
            $native=[IO.Path]::Combine($owned,'result`[1]-'+[guid]::NewGuid().ToString('N').Substring(0,6)+'.txt')
            [IO.File]::WriteAllText($native,'OWNED HIDDEN READONLY RESULT')
            [IO.File]::SetAttributes($native,([IO.FileAttributes]::Hidden-bor[IO.FileAttributes]::ReadOnly))
            $path=$native;$gate=$native;$exitGate=$native
            . ([scriptblock]::Create($reset.Extent.Text))
            if([IO.File]::Exists($native)){throw 'Actual result/gate reset retained a hidden readonly leaf.'}
            $rows.Add([ordered]@{Consumer=$relative;Line=$reset.Extent.StartLineNumber;Source=$reset.Extent.Text;Removed=$true})
        }
    }
    $oldPeer=Get-Variable -Name peer -Scope Script -ErrorAction Ignore
    try{
        foreach($definition in @(
            @{File='scripts/EditorTestSession.ps1';Contains='$Session.Channel';Kind='Channel'},
            @{File='scripts/Test-EditorDragDrop.ps1';Contains='$script:peer.Channel';Kind='Peer'},
            @{File='scripts/Test-TabDragging.ps1';Contains="'ref'";Kind='Reference'},
            @{File='tests/IntegrationTests/Support/TabDragRasterContracts.ps1';Contains="'ref'";Kind='Reference'})){
            $root=[IO.Path]::Combine($owned,[guid]::NewGuid().ToString('N').Substring(0,7));[void][IO.Directory]::CreateDirectory($root)
            $directory=if($definition.Kind-eq'Reference'){[IO.Path]::Combine($root,'ref')}else{$root};[void][IO.Directory]::CreateDirectory($directory)
            $hidden=[IO.Path]::Combine($directory,'hidden`[1].dll');[IO.File]::WriteAllText($hidden,'OWNED HIDDEN EVIDENCE');[IO.File]::SetAttributes($hidden,[IO.FileAttributes]::Hidden)
            $Session=@{Channel=$root};$script:peer=@{Channel=$root}
            $file=[IO.Path]::Combine($Repository,$definition.File);$ast=[Management.Automation.Language.Parser]::ParseFile($file,[ref]$null,[ref]$null)
            $command=One-Node $ast Command Get-ChildItem $definition.Contains
            # Substitute only the intrinsic native runtime directory for a
            # private reference-directory replica; never alter installed files.
            $source=$command.Extent.Text
            if($definition.Kind-eq'Reference'){$source=$source.Replace('$PSHOME',("'"+$root.Replace("'","''")+"'"))}
            $items=@(. ([scriptblock]::Create($source)))
            if($items.Count-ne1-or$items[0].FullName-cne$hidden-or[IO.File]::ReadAllText($items[0].FullName)-cne'OWNED HIDDEN EVIDENCE'){throw 'Actual evidence/reference enumeration omitted hidden owned bytes.'}
            $sources.Add([ordered]@{Path=$definition.File;Sha256=(Get-FileHash -LiteralPath ('FileSystem::'+$file)).Hash})
            $rows.Add([ordered]@{Consumer=$definition.File;Line=$command.Extent.StartLineNumber;Source=$command.Extent.Text;HiddenBytesIncluded=$true})
        }
    }finally{if($oldPeer){$script:peer=$oldPeer.Value}else{Remove-Variable -Name peer -Scope Script -ErrorAction Ignore}}
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,'hidden-result-evidence.json'),($rows|ConvertTo-Json -Depth 5))
    $checks.Add('Actual hidden readonly result/gate resets and hidden channel/reference discovery preserve owned evidence semantics')
}

# Execute the actual generated private selector stub. The PS7 launcher calls it
# in the same engine, so its result marker must keep its admitted native identity.
& {
    $ciSourcePath=[IO.Path]::Combine($Repository,'tests/IntegrationTests/Support/CIContracts.ps1')
    $ciAst=[Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($ciSourcePath),[ref]$null,[ref]$null)
    $stubs=@($ciAst.FindAll({param($node)$node-is[Management.Automation.Language.StringConstantExpressionAst]-and$node.Value.Contains('Incorrect hosted UI group selection.')},$true))
    if($stubs.Count-ne1){throw 'Expected one actual generated private CI selector stub.'}
    $launcherSource=[IO.Path]::Combine($Repository,'scripts/Test-CIUI.ps1')
    foreach($source in @($ciSourcePath,$launcherSource)){$sources.Add([ordered]@{Path=$source.Substring($repositoryPrefix.Length).Replace('\','/');SHA256=(Get-FileHash -LiteralPath ('FileSystem::'+$source)).Hash})}
    $rows=[Collections.Generic.List[object]]::new()
    $priorRunnerEnvironment=$env:RUNNER_ENVIRONMENT
    try {
        $env:RUNNER_ENVIRONMENT='github-hosted'
        foreach($lane in @('E2E','Faults')){foreach($mode in @('success','test-failure')){& {
            $ciRoot=[IO.Path]::Combine($runtimeRoot,'ci-selector[1]`tick',$lane+'-'+$mode)
            [void][IO.Directory]::CreateDirectory($ciRoot)
            $shadow=[IO.Path]::Combine($ciRoot,'shadow');[void][IO.Directory]::CreateDirectory($shadow)
            $shadowTarget=[IO.Path]::Combine($shadow,$ciRoot.Substring(3));[void][IO.Directory]::CreateDirectory($shadowTarget)
            $stub=[IO.Path]::Combine($ciRoot,'Test.ps1');[IO.File]::WriteAllText($stub,$stubs[0].Value)
            $launcher=[IO.Path]::Combine($ciRoot,'Test-CIUI.ps1');[IO.File]::Copy($launcherSource,$launcher)
            $configuration=if($lane-eq'E2E'){'Release'}else{'Debug'}
            $groups=if($lane-eq'E2E'){@('UIAutomation','DragDrop','TabDragging','AppLifecycle','WindowMoveBroker','MarkdownCoreInterop','MarkdownCoreImages','Search','Diff','NativeStorage','SessionResilience','Editor','FutureFeature')}else{@('NativeFaults')}
            [IO.File]::WriteAllText([IO.Path]::Combine($ciRoot,'case.json'),(@{Mode=$mode;Configuration=$configuration;Groups=($groups-join',')}|ConvertTo-Json))
            $failure=$null
            New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local|Out-Null
            try {
                try {
                    if($PSVersionTable.PSVersion.Major-ge7){& $launcher -Lane $lane|Out-Null}
                    else{& $stub -Suite Integration -Configuration $configuration -Platform x64 -Group $groups|Out-Null}
                }catch{$failure=$_}
            }finally{Remove-PSDrive -Name C -Scope Local -Force}
            $marker=[IO.Path]::Combine($ciRoot,'invoked.txt');$shadowMarker=[IO.Path]::Combine($shadowTarget,'invoked.txt')
            [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,'ci-selector-'+$lane+'-'+$mode+'-diagnostic.json'),
                (@{NativeMarker=[IO.File]::Exists($marker);ShadowMarker=[IO.File]::Exists($shadowMarker);Failure=$(if($failure){$failure.ToString()}else{$null});NativePath=$marker;ShadowPath=$shadowMarker}|ConvertTo-Json))
            if(![IO.File]::Exists($marker)-or[IO.File]::ReadAllText($marker).Trim()-cne($groups-join',')-or[IO.File]::Exists($shadowMarker)-or
                ($mode-eq'success'-and$failure)-or($mode-eq'test-failure'-and(!$failure-or$failure.ToString()-notlike'*fixture UI test failure*'))){throw 'The actual private CI selector stub lost its native marker or expected error.'}
            $rows.Add([ordered]@{Lane=$lane;Mode=$mode;Entry=$(if($PSVersionTable.PSVersion.Major-ge7){'Actual Test-CIUI launcher and generated Test stub'}else{'Actual generated Test stub only; launcher requires7.4'});NativeMarker=$true;ShadowMarker=$false;ExpectedErrorPreserved=($mode-eq'success'-or$failure.ToString()-like'*fixture UI test failure*')})
        }}}
    }finally{$env:RUNNER_ENVIRONMENT=$priorRunnerEnvironment}
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,'ci-selector-marker.json'),($rows|ConvertTo-Json -Depth 5))
    $checks.Add('Actual private CI selector marker stays physical under caller shadow and preserves test failures')
}

# Product physical-consumer AST inventory across scripts/ and Notepads.Markdown/scripts/.
# Explicitly includes Test-Workflows.ps1 and Initialize-Editor.ps1 without skipping owners.
& {
    function Test-NonFileSystemProviderAst([Management.Automation.Language.Ast] $Node, [string] $RelativePath) {
        if ($null -eq $Node) { return $false }
        $text = $Node.Extent.Text
        if (($RelativePath -ceq 'scripts/Initialize-CIDesktop.ps1' -and $text -ceq '$policy') -or
            ($RelativePath -ceq 'scripts/Test-PackagedApp.ps1' -and $text -ceq '$cert.PSPath')) {
            return $true
        }
        if ($Node -is [Management.Automation.Language.ParenExpressionAst]) {
            $stmts = @($Node.Pipeline.PipelineElements)
            if ($stmts.Count -eq 1) {
                if ($stmts[0] -is [Management.Automation.Language.CommandExpressionAst]) {
                    return (Test-NonFileSystemProviderAst $stmts[0].Expression $RelativePath)
                }
                if ($stmts[0] -is [Management.Automation.Language.CommandAst]) {
                    return (Test-NonFileSystemProviderAst $stmts[0] $RelativePath)
                }
            }
            return $false
        }
        if ($Node -is [Management.Automation.Language.SubExpressionAst]) {
            $stmts = @($Node.SubExpression.Statements)
            if ($stmts.Count -eq 1 -and $stmts[0] -is [Management.Automation.Language.PipelineAst] -and $stmts[0].PipelineElements.Count -eq 1) {
                $elem = $stmts[0].PipelineElements[0]
                if ($elem -is [Management.Automation.Language.CommandExpressionAst]) {
                    return (Test-NonFileSystemProviderAst $elem.Expression $RelativePath)
                }
                if ($elem -is [Management.Automation.Language.CommandAst]) {
                    return (Test-NonFileSystemProviderAst $elem $RelativePath)
                }
            }
            return $false
        }
        if ($Node -is [Management.Automation.Language.StringConstantExpressionAst] -or
            $Node -is [Management.Automation.Language.ExpandableStringExpressionAst]) {
            return ($Node.Value -match '^(?:(?:Microsoft\.PowerShell\.[A-Za-z0-9_.]+\\)?(?:Registry::|Environment::|Variable::|Certificate::)|(?:HKLM|Cert|Env|Variable):)')
        }
        if ($Node -is [Management.Automation.Language.BinaryExpressionAst] -and
            $Node.Operator -eq [Management.Automation.Language.TokenKind]::Plus) {
            return (Test-NonFileSystemProviderAst $Node.Left $RelativePath)
        }
        if ($Node -is [Management.Automation.Language.CommandAst] -and $Node.GetCommandName() -ceq 'Join-Path') {
            $joinElems = $Node.CommandElements
            for ($i = 1; $i -lt $joinElems.Count; $i++) {
                if ($joinElems[$i] -is [Management.Automation.Language.CommandParameterAst]) {
                    if ($joinElems[$i].ParameterName -in @('Path', 'LiteralPath')) {
                        $joinArg = if ($null -ne $joinElems[$i].Argument) { $joinElems[$i].Argument }
                            elseif (($i + 1) -lt $joinElems.Count -and $joinElems[$i + 1] -isnot [Management.Automation.Language.CommandParameterAst]) { $joinElems[$i + 1] }
                            else { $null }
                        return (Test-NonFileSystemProviderAst $joinArg $RelativePath)
                    }
                    if ($null -eq $joinElems[$i].Argument -and ($i + 1) -lt $joinElems.Count -and $joinElems[$i + 1] -isnot [Management.Automation.Language.CommandParameterAst]) { $i++ }
                }
                else {
                    return (Test-NonFileSystemProviderAst $joinElems[$i] $RelativePath)
                }
            }
        }
        return $false
    }
    function Invoke-ProductPhysicalConsumerAudit([Management.Automation.Language.Ast] $Ast, [string] $RelativePath) {
        $fsCmdlets = @('Test-Path', 'Get-Content', 'Set-Content', 'Add-Content', 'Out-File', 'Tee-Object',
            'New-Item', 'Remove-Item', 'Copy-Item', 'Move-Item', 'Get-Item', 'Get-ChildItem', 'Get-FileHash',
            'Invoke-WebRequest', 'Invoke-RestMethod')
        $literalCmdlets = @('Test-Path', 'Get-Content', 'Set-Content', 'Add-Content', 'Out-File', 'Tee-Object',
            'Remove-Item', 'Copy-Item', 'Move-Item', 'Get-Item', 'Get-ChildItem', 'Get-FileHash')
        $webCmdlets = @('Invoke-WebRequest', 'Invoke-RestMethod')
        $pathParams = @('Path', 'LiteralPath', 'Destination', 'OutFile')
        $auditViolations = [Collections.Generic.List[object]]::new()
        $commandCount = 0
        $requiresPs6OrLater = $null -ne $Ast.ScriptRequirements -and
            $null -ne $Ast.ScriptRequirements.RequiredPSVersion -and
            $Ast.ScriptRequirements.RequiredPSVersion.Major -ge 6
        foreach ($command in $Ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] }, $true)) {
            $name = $command.GetCommandName()
            if ($name -in @('Expand-Archive', 'Compress-Archive')) {
                $auditViolations.Add([ordered]@{ Path = $RelativePath; Line = $command.Extent.StartLineNumber; Kind = 'WildcardArchiveCmdlet'; Source = $command.Extent.Text })
                continue
            }
            if ($name -notin $fsCmdlets) { continue }
            $commandCount++
            $elements = $command.CommandElements
            $namedParams = @($elements | Where-Object { $_ -is [Management.Automation.Language.CommandParameterAst] } | ForEach-Object ParameterName)
            if ($name -in $webCmdlets -and $namedParams -notcontains 'OutFile') { continue }
            if ($name -in $webCmdlets -and !$requiresPs6OrLater) {
                $auditViolations.Add([ordered]@{ Path = $RelativePath; Line = $command.Extent.StartLineNumber; Kind = 'Ps51WildcardOutFile'; Source = $command.Extent.Text })
            }
            $pathArgs = [Collections.Generic.List[object]]::new()
            for ($index = 1; $index -lt $elements.Count; $index++) {
                if ($elements[$index] -is [Management.Automation.Language.CommandParameterAst] -and $elements[$index].ParameterName -in $pathParams) {
                    $argument = if ($null -ne $elements[$index].Argument) { $elements[$index].Argument }
                        elseif (($index + 1) -lt $elements.Count -and $elements[$index + 1] -isnot [Management.Automation.Language.CommandParameterAst]) { $elements[$index + 1] }
                        else { $null }
                    if ($null -ne $argument) {
                        $pathArgs.Add([ordered]@{ Parameter = $elements[$index].ParameterName; Argument = $argument })
                    }
                }
            }
            if ($pathArgs.Count -eq 0 -and $name -notin $webCmdlets -and $elements.Count -gt 1 -and
                $elements[1] -isnot [Management.Automation.Language.CommandParameterAst]) {
                $pathArgs.Add([ordered]@{ Parameter = 'Positional'; Argument = $elements[1] })
            }
            $nonFsCommand = $pathArgs.Count -gt 0 -and @($pathArgs | Where-Object { !(Test-NonFileSystemProviderAst $_.Argument $RelativePath) }).Count -eq 0
            $cmdText = $command.Extent.Text
            if (!$nonFsCommand -and $name -in $literalCmdlets) {
                $pipelineCopy = $name -ceq 'Copy-Item' -and $namedParams -contains 'Destination' -and $namedParams -notcontains 'Path'
                if (!$pipelineCopy -and $namedParams -notcontains 'LiteralPath') {
                    $auditViolations.Add([ordered]@{ Path = $RelativePath; Line = $command.Extent.StartLineNumber; Kind = 'MissingLiteralPath'; Source = $cmdText })
                }
            }
            foreach ($entry in $pathArgs) {
                $argText = $entry.Argument.Extent.Text
                $nonFsArg = Test-NonFileSystemProviderAst $entry.Argument $RelativePath
                if (!$nonFsArg -and !$argText.Contains('FileSystem::') -and $argText -notmatch 'ConvertTo-.*AppxPath') {
                    $auditViolations.Add([ordered]@{ Path = $RelativePath; Line = $command.Extent.StartLineNumber; Kind = 'UnqualifiedPhysicalArgument'; Parameter = $entry.Parameter; Source = $cmdText })
                }
            }
        }
        return [ordered]@{ AuditedCommands = $commandCount; Violations = @($auditViolations) }
    }
    $productRoots = @(
        [IO.Path]::Combine($Repository, 'scripts'),
        [IO.Path]::Combine($Repository, 'src/Notepads.Markdown/scripts')
    )
    $productFiles = @($productRoots | ForEach-Object { [IO.Directory]::EnumerateFiles($_, '*.ps1') } | Sort-Object)
    $relativeInventory = @($productFiles | ForEach-Object { $_.Substring($repositoryPrefix.Length).Replace('\', '/') })
    foreach ($expectedOwner in @('scripts/DevBuildTools.ps1', 'scripts/Test-Workflows.ps1', 'scripts/Initialize-Editor.ps1')) {
        if ($relativeInventory -notcontains $expectedOwner) {
            throw "Product physical-consumer inventory is missing expected owner: $expectedOwner"
        }
    }
    $violations = [Collections.Generic.List[object]]::new()
    $auditedCommands = 0
    foreach ($file in $productFiles) {
        $relative = $file.Substring($repositoryPrefix.Length).Replace('\', '/')
        if ($relative -in @('scripts/Test-Workflows.ps1', 'scripts/Initialize-Editor.ps1')) {
            $sources.Add([ordered]@{ Path = $relative; Sha256 = (Get-FileHash -LiteralPath ('FileSystem::' + $file) -Algorithm SHA256).Hash })
        }
        $parseErrors = $null
        $ast = [Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($file), [ref]$null, [ref]$parseErrors)
        if ($parseErrors.Count) { throw "Cannot parse product script $relative : $parseErrors" }
        $audit = Invoke-ProductPhysicalConsumerAudit $ast $relative
        $auditedCommands += $audit.AuditedCommands
        foreach ($violation in $audit.Violations) { $violations.Add($violation) }
    }
    $controlCases = @(
        @{ Name = 'UnqualifiedEnvPath'; Relative = 'synthetic/control.ps1'; Code = 'Add-Content -Path $env:GITHUB_OUTPUT -Value "ok"'; Expected = @('MissingLiteralPath', 'UnqualifiedPhysicalArgument') },
        @{ Name = 'UnqualifiedEnvLiteral'; Relative = 'synthetic/control.ps1'; Code = 'Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "ok"'; Expected = @('UnqualifiedPhysicalArgument') },
        @{ Name = 'QualifiedEnvMissingLiteral'; Relative = 'synthetic/control.ps1'; Code = 'Add-Content -Path ("FileSystem::" + $env:GITHUB_OUTPUT) -Value "ok"'; Expected = @('MissingLiteralPath') },
        @{ Name = 'UnqualifiedEnvJoinPath'; Relative = 'synthetic/control.ps1'; Code = 'Get-ChildItem -Force -Path (Join-Path $env:LOCALAPPDATA "Packages") -Directory'; Expected = @('MissingLiteralPath', 'UnqualifiedPhysicalArgument') },
        @{ Name = 'UnqualifiedBracedEnvPositional'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path ${env:ProgramFiles(x86)}'; Expected = @('MissingLiteralPath', 'UnqualifiedPhysicalArgument') },
        @{ Name = 'UnqualifiedBracedEnvLiteral'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path -LiteralPath ${env:ProgramFiles(x86)}'; Expected = @('UnqualifiedPhysicalArgument') },
        @{ Name = 'UnqualifiedExpandableEnv'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path -LiteralPath "$env:LOCALAPPDATA\Packages"'; Expected = @('UnqualifiedPhysicalArgument') },
        @{ Name = 'UnqualifiedVariablePath'; Relative = 'synthetic/control.ps1'; Code = 'Get-Content -Path $variable:targetPath'; Expected = @('MissingLiteralPath', 'UnqualifiedPhysicalArgument') },
        @{ Name = 'UnqualifiedBracedVariableLiteral'; Relative = 'synthetic/control.ps1'; Code = 'Get-Content -LiteralPath ${variable:target path}'; Expected = @('UnqualifiedPhysicalArgument') },
        @{ Name = 'UnqualifiedNonPathRegistryValue'; Relative = 'synthetic/control.ps1'; Code = 'Set-Content -Path $target -Value "HKLM:\SOFTWARE\NotAPath"'; Expected = @('MissingLiteralPath', 'UnqualifiedPhysicalArgument') },
        @{ Name = 'UnqualifiedJoinPathChildEnvColon'; Relative = 'synthetic/control.ps1'; Code = 'Get-Content -LiteralPath (Join-Path $dir "Env:stream")'; Expected = @('UnqualifiedPhysicalArgument') },
        @{ Name = 'UnqualifiedPolicyOutsideOwner'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path -LiteralPath $policy'; Expected = @('UnqualifiedPhysicalArgument') },
        @{ Name = 'QualifiedEnvOutput'; Relative = 'synthetic/control.ps1'; Code = 'Add-Content -LiteralPath ("FileSystem::" + $env:GITHUB_OUTPUT) -Value "ok"'; Expected = @() },
        @{ Name = 'QualifiedEnvJoinPath'; Relative = 'synthetic/control.ps1'; Code = 'Get-ChildItem -Force -LiteralPath ("FileSystem::" + (Join-Path $env:LOCALAPPDATA "Packages")) -Directory'; Expected = @() },
        @{ Name = 'QualifiedBracedEnv'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path -LiteralPath ("FileSystem::" + ${env:ProgramFiles(x86)})'; Expected = @() },
        @{ Name = 'QualifiedVariable'; Relative = 'synthetic/control.ps1'; Code = 'Get-Content -LiteralPath ("FileSystem::" + $variable:targetPath)'; Expected = @() },
        @{ Name = 'QualifiedPhysicalAdsColon'; Relative = 'synthetic/control.ps1'; Code = 'Get-Content -LiteralPath ("FileSystem::" + "C:\tmp\a.txt:Zone.Identifier")'; Expected = @() },
        @{ Name = 'NonFsHklm'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path -LiteralPath "HKLM:\SOFTWARE\Microsoft"'; Expected = @() },
        @{ Name = 'NonFsCert'; Relative = 'synthetic/control.ps1'; Code = 'Get-ChildItem Cert:\CurrentUser\My'; Expected = @() },
        @{ Name = 'NonFsRegistryProvider'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path "Registry::HKEY_LOCAL_MACHINE\SOFTWARE"'; Expected = @() },
        @{ Name = 'NonFsEnvBackslash'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path "Env:\TEMP"'; Expected = @() },
        @{ Name = 'NonFsEnvBare'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path Env:TEMP'; Expected = @() },
        @{ Name = 'NonFsEnvRoot'; Relative = 'synthetic/control.ps1'; Code = 'Get-ChildItem Env:'; Expected = @() },
        @{ Name = 'NonFsEnvExpandable'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path "Env:\$name"'; Expected = @() },
        @{ Name = 'NonFsEnvConcat'; Relative = 'synthetic/control.ps1'; Code = 'Get-Item ("Env:\" + $name)'; Expected = @() },
        @{ Name = 'NonFsVariableBackslash'; Relative = 'synthetic/control.ps1'; Code = 'Get-Item "Variable:\HOME"'; Expected = @() },
        @{ Name = 'NonFsVariableBare'; Relative = 'synthetic/control.ps1'; Code = 'Test-Path Variable:HOME'; Expected = @() },
        @{ Name = 'NonFsVariableJoinPath'; Relative = 'synthetic/control.ps1'; Code = 'Get-Item (Join-Path "Variable:" $name)'; Expected = @() },
        @{ Name = 'WhitelistedPolicyOwner'; Relative = 'scripts/Initialize-CIDesktop.ps1'; Code = 'Test-Path -LiteralPath $policy'; Expected = @() },
        @{ Name = 'WhitelistedCertOwner'; Relative = 'scripts/Test-PackagedApp.ps1'; Code = 'Remove-Item -LiteralPath $cert.PSPath -Force'; Expected = @() },
        @{ Name = 'Ps51InvokeWebRequestOutFileQualified'; Relative = 'synthetic/control.ps1'; Code = 'Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile ("FileSystem::" + $out)'; Expected = @('Ps51WildcardOutFile') },
        @{ Name = 'Ps51Requires51InvokeWebRequestOutFile'; Relative = 'synthetic/control.ps1'; Code = "#requires -Version 5.1`nInvoke-WebRequest -UseBasicParsing -Uri `$uri -OutFile (`"FileSystem::`" + `$out)"; Expected = @('Ps51WildcardOutFile') },
        @{ Name = 'Ps51InvokeWebRequestOutFileUnqualified'; Relative = 'synthetic/control.ps1'; Code = 'Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $out'; Expected = @('Ps51WildcardOutFile', 'UnqualifiedPhysicalArgument') },
        @{ Name = 'Ps51InvokeRestMethodOutFileQualified'; Relative = 'synthetic/control.ps1'; Code = 'Invoke-RestMethod -Uri $uri -OutFile ("FileSystem::" + $out)'; Expected = @('Ps51WildcardOutFile') },
        @{ Name = 'Ps51InvokeWebRequestNoOutFile'; Relative = 'synthetic/control.ps1'; Code = 'Invoke-WebRequest -UseBasicParsing -Uri $uri'; Expected = @() },
        @{ Name = 'Ps51InvokeRestMethodNoOutFile'; Relative = 'synthetic/control.ps1'; Code = 'Invoke-RestMethod -Uri $uri'; Expected = @() },
        @{ Name = 'Ps7InvokeWebRequestOutFileQualified'; Relative = 'synthetic/control.ps1'; Code = "#requires -Version 7.4`nInvoke-WebRequest -Uri `$uri -OutFile (`"FileSystem::`" + `$out)"; Expected = @() },
        @{ Name = 'Ps7InvokeWebRequestOutFileUnqualified'; Relative = 'synthetic/control.ps1'; Code = "#requires -Version 7.4`nInvoke-WebRequest -Uri `$uri -OutFile `$out"; Expected = @('UnqualifiedPhysicalArgument') }
    )
    $controlResults = [Collections.Generic.List[object]]::new()
    foreach ($control in $controlCases) {
        $controlErrors = $null
        $controlAst = [Management.Automation.Language.Parser]::ParseInput($control.Code, [ref]$null, [ref]$controlErrors)
        if ($controlErrors.Count) { throw "Cannot parse synthetic control $($control.Name): $controlErrors" }
        $controlAudit = Invoke-ProductPhysicalConsumerAudit $controlAst $control.Relative
        $observed = @($controlAudit.Violations | ForEach-Object { $_.Kind })
        $passed = ($observed -join ',') -ceq ($control.Expected -join ',')
        $controlResults.Add([ordered]@{ Name = $control.Name; Passed = $passed; Expected = @($control.Expected); Observed = @($observed) })
    }
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot, 'product-physical-consumers.json'),
        ([ordered]@{ Engine = $PSVersionTable.PSVersion.ToString(); ProductFileCount = $productFiles.Count; AuditedCommands = $auditedCommands; Violations = @($violations); ControlCount = $controlResults.Count; Controls = @($controlResults) } | ConvertTo-Json -Depth 6))
    if (@($controlResults | Where-Object { !$_.Passed }).Count) { throw 'Product physical-consumer AST auditor failed a discriminating provider-vs-variable control. Inspect product-physical-consumers.json.' }
    if ($violations.Count) { throw "Unqualified physical filesystem consumer or wildcard archive cmdlet detected ($($violations.Count)). Inspect product-physical-consumers.json." }
    $checks.Add("All $($productFiles.Count) product PowerShell scripts qualify physical filesystem sinks and avoid wildcard archive cmdlets")
}

# Actual Initialize-Editor.ps1 physical packages.config read and leaf check under
# literal brackets/backticks, wildcard sibling and populated shadow C (PS5.1 + PS7).
& {
    $initRoot = [IO.Path]::GetFullPath([IO.Path]::Combine([IO.Path]::GetTempPath(), 'NpdIe-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)))
    $initRepo = [IO.Path]::Combine($initRoot, 'r[1]`t')
    $initSibling = [IO.Path]::Combine($initRoot, 'r1`t')
    $initShadow = [IO.Path]::Combine($initRoot, 's')
    foreach ($directory in @(
        [IO.Path]::Combine($initRepo, 'scripts'),
        [IO.Path]::Combine($initRepo, 'src/Notepads.Editor/WinUIEditor'),
        [IO.Path]::Combine($initSibling, 'src/Notepads.Editor/WinUIEditor'),
        $initShadow
    )) { [void][IO.Directory]::CreateDirectory($directory) }
    $copiedInit = [IO.Path]::Combine($initRepo, 'scripts/Initialize-Editor.ps1')
    [IO.File]::Copy([IO.Path]::Combine($Repository, 'scripts/Initialize-Editor.ps1'), $copiedInit)
    $physicalConfig = [IO.Path]::Combine($initRepo, 'src/Notepads.Editor/WinUIEditor/packages.config')
    $siblingConfig = [IO.Path]::Combine($initSibling, 'src/Notepads.Editor/WinUIEditor/packages.config')
    $mappedShadowConfig = [IO.Path]::Combine($initShadow, $physicalConfig.Substring([IO.Path]::GetPathRoot($physicalConfig).Length))
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($mappedShadowConfig))
    $physicalXml = '<?xml version="1.0" encoding="utf-8"?><packages><package id="Owned.Physical.Pkg" version="1.2.3" targetFramework="native" /></packages>'
    $siblingXml = '<?xml version="1.0" encoding="utf-8"?><packages><package id="Wrong.Sibling.Pkg" version="9.9.9" targetFramework="native" /></packages>'
    $shadowXml = '<?xml version="1.0" encoding="utf-8"?><packages><package id="Shadow.Poison.Pkg" version="6.6.6" targetFramework="native" /></packages>'
    [IO.File]::WriteAllText($physicalConfig, $physicalXml)
    [IO.File]::WriteAllText($siblingConfig, $siblingXml)
    [IO.File]::WriteAllText($mappedShadowConfig, $shadowXml)
    $beforeShadowEntries = @([IO.Directory]::EnumerateFileSystemEntries($initShadow, '*', [IO.SearchOption]::AllDirectories))
    $nugetCalls = [Collections.Generic.List[object]]::new()
    $nugetExit = 0
    function Invoke-InertNuGet {
        $nugetCalls.Add(@($args))
        $global:LASTEXITCODE = $nugetExit
    }
    $rows = [Collections.Generic.List[object]]::new()
    $oldExit = Get-Variable LASTEXITCODE -Scope Global -ValueOnly -ErrorAction Ignore
    New-PSDrive -Name C -PSProvider FileSystem -Root $initShadow -Scope Local | Out-Null
    try {
        $output = & $copiedInit -NuGetExe 'Invoke-InertNuGet'
        $expectedOutDir = [IO.Path]::GetFullPath([IO.Path]::Combine($initRepo, 'src\packages'))
        $expectedArgs = @('install', 'Owned.Physical.Pkg', '-Version', '1.2.3', '-OutputDirectory', $expectedOutDir, '-NonInteractive', '-Source', 'https://api.nuget.org/v3/index.json')
        $okPhysical = $nugetCalls.Count -eq 1 -and (($nugetCalls[0] -join '|') -ceq ($expectedArgs -join '|')) -and
            $output -ceq 'Internal UWP editor dependencies are ready. Before building src/Notepads.sln, verify the pinned Rust toolchain as described in CONTRIBUTING.md.'
        $rows.Add([ordered]@{ Case = 'PopulatedShadowAndSibling'; Passed = $okPhysical; CallCount = $nugetCalls.Count; Args = $(if ($nugetCalls.Count) { @($nugetCalls[0]) } else { @() }) })
        [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot, 'initialize-editor-physical.json'), ([ordered]@{ Engine = $PSVersionTable.PSVersion.ToString(); Rows = @($rows) } | ConvertTo-Json -Depth 6))
        if (!$okPhysical) { throw 'Initialize-Editor selected shadow/sibling packages.config or changed native NuGet arguments.' }

        $nugetCalls.Clear()
        [IO.File]::Delete($physicalConfig)
        [void][IO.Directory]::CreateDirectory($physicalConfig)
        $dirFailure = $null
        try { & $copiedInit -NuGetExe 'Invoke-InertNuGet' | Out-Null } catch { $dirFailure = $_ }
        $okDir = [bool]$dirFailure -and $dirFailure.ToString() -like '*Internal editor source is missing from this checkout.*' -and $nugetCalls.Count -eq 0
        $rows.Add([ordered]@{ Case = 'DirectoryNotLeaf'; Passed = $okDir; CallCount = $nugetCalls.Count; Error = $(if ($dirFailure) { $dirFailure.ToString() } else { $null }) })
        if (!$okDir) { throw 'Initialize-Editor accepted a directory or shadow leaf instead of a physical packages.config leaf.' }

        [IO.Directory]::Delete($physicalConfig)
        $missingFailure = $null
        try { & $copiedInit -NuGetExe 'Invoke-InertNuGet' | Out-Null } catch { $missingFailure = $_ }
        $okMissing = [bool]$missingFailure -and $missingFailure.ToString() -like '*Internal editor source is missing from this checkout.*' -and $nugetCalls.Count -eq 0
        $rows.Add([ordered]@{ Case = 'MissingPhysicalWithShadowLeaf'; Passed = $okMissing; CallCount = $nugetCalls.Count; Error = $(if ($missingFailure) { $missingFailure.ToString() } else { $null }) })
        if (!$okMissing) { throw 'Initialize-Editor read a shadow packages.config when the physical file was absent.' }

        [IO.File]::WriteAllText($physicalConfig, $physicalXml)
        $nugetExit = 5
        $exitFailure = $null
        try { & $copiedInit -NuGetExe 'Invoke-InertNuGet' | Out-Null } catch { $exitFailure = $_ }
        $okExit = [bool]$exitFailure -and $exitFailure.ToString() -like '*Could not restore Owned.Physical.Pkg.*' -and $nugetCalls.Count -eq 1
        $rows.Add([ordered]@{ Case = 'NonZeroExitPreserved'; Passed = $okExit; CallCount = $nugetCalls.Count; Error = $(if ($exitFailure) { $exitFailure.ToString() } else { $null }) })
        if (!$okExit) { throw 'Initialize-Editor lost non-zero NuGet exit code propagation.' }

        $afterShadowEntries = @([IO.Directory]::EnumerateFileSystemEntries($initShadow, '*', [IO.SearchOption]::AllDirectories))
        if (($beforeShadowEntries -join "`n") -cne ($afterShadowEntries -join "`n") -or [IO.File]::ReadAllText($mappedShadowConfig) -cne $shadowXml) {
            throw 'Initialize-Editor mutated the caller shadow drive.'
        }
    }
    finally {
        Remove-PSDrive -Name C -Scope Local -Force
        $global:LASTEXITCODE = $oldExit
    }
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot, 'initialize-editor-physical.json'),
        ([ordered]@{ Engine = $PSVersionTable.PSVersion.ToString(); Rows = @($rows) } | ConvertTo-Json -Depth 6))
    $checks.Add('Actual Initialize-Editor qualifies physical packages.config leaf reads under shadow C and literal brackets/backticks while preserving NuGetExe arguments and exit checks')
}

# Actual Save-DevDownload literal native file sink under brackets/backticks,
# wildcard sibling decoy, and shadow C using a private in-memory HTTP fixture (PS5.1 + PS7).
& {
    Add-Type -AssemblyName System.Net.Http
    $dlToolsPath = [IO.Path]::Combine($Repository, 'scripts/DevBuildTools.ps1')
    $dlToolsAst = [Management.Automation.Language.Parser]::ParseFile($dlToolsPath, [ref]$null, [ref]$null)
    . ([scriptblock]::Create((One-Node $dlToolsAst Function Resolve-DevFileSystemPath '').Extent.Text))
    . ([scriptblock]::Create((One-Node $dlToolsAst Function New-DevHttpClient '').Extent.Text))
    . ([scriptblock]::Create((One-Node $dlToolsAst Function Save-DevDownload '').Extent.Text))
    $dlRealClient = New-DevHttpClient
    try {
        if ($dlRealClient -isnot [Net.Http.HttpClient]) { throw 'New-DevHttpClient did not return a real System.Net.Http.HttpClient.' }
    }
    finally { $dlRealClient.Dispose() }

    $dlBase = [IO.Path]::GetFullPath([IO.Path]::Combine([IO.Path]::GetTempPath(), 'NpdDl-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)))
    $dlLiteral = [IO.Path]::Combine($dlBase, 'd[1]`t')
    $dlSibling = [IO.Path]::Combine($dlBase, 'd1`t')
    $dlShadow = [IO.Path]::Combine($dlBase, 's')
    foreach ($dlDir in @($dlLiteral, $dlSibling, $dlShadow)) { [void][IO.Directory]::CreateDirectory($dlDir) }
    $dlTarget = [IO.Path]::Combine($dlLiteral, 'tool[2]`tick.bin')
    $dlDecoy = [IO.Path]::Combine($dlSibling, 'tool2`tick.bin')
    [IO.File]::WriteAllText($dlDecoy, 'DECOY-BYTES-UNCHANGED')
    $dlBytes = [byte[]]::new(131072)
    for ($i = 0; $i -lt $dlBytes.Length; $i++) { $dlBytes[$i] = [byte](($i * 7 + 13) % 256) }
    $dlExpectedSha = Get-PhysicalByteHash $dlBytes
    $dlFixtureState = @{ StatusCode = [Net.HttpStatusCode]::OK; Bytes = $dlBytes; Fault = $false; Calls = 0; Disposals = 0 }
    function New-DevHttpClient {
        $dlFixtureState.Calls++
        $client = [pscustomobject]@{}
        $client | Add-Member ScriptMethod GetAsync {
            param([uri] $RequestUri, [Net.Http.HttpCompletionOption] $CompletionOption)
            $response = [Net.Http.HttpResponseMessage]::new($dlFixtureState.StatusCode)
            $response.RequestMessage = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $RequestUri)
            $stream = [IO.MemoryStream]::new([byte[]]$dlFixtureState.Bytes)
            if ($dlFixtureState.Fault) { $stream.Dispose() }
            $response.Content = [Net.Http.StreamContent]::new($stream)
            return [Threading.Tasks.Task[Net.Http.HttpResponseMessage]]::FromResult($response)
        }
        $client | Add-Member ScriptMethod Dispose { $dlFixtureState.Disposals++ }
        return $client
    }
    $dlRows = [Collections.Generic.List[object]]::new()
    New-PSDrive -Name C -PSProvider FileSystem -Root $dlShadow -Scope Local | Out-Null
    try {
        Save-DevDownload 'https://example.invalid/tool.bin' $dlTarget
        $dlWrittenSha = Get-PhysicalByteHash ([IO.File]::ReadAllBytes($dlTarget))
        $dlOkWrite = $dlWrittenSha -ceq $dlExpectedSha -and
            [IO.File]::ReadAllText($dlDecoy) -ceq 'DECOY-BYTES-UNCHANGED' -and
            [IO.Directory]::GetFileSystemEntries($dlShadow).Length -eq 0 -and
            @([IO.Directory]::EnumerateFiles($dlLiteral, '*.tmp')).Count -eq 0
        $dlRows.Add([ordered]@{ Case = 'LiteralBracketBacktickShadowWrite'; Passed = $dlOkWrite; SHA256 = $dlWrittenSha })
        if (!$dlOkWrite) { throw 'Save-DevDownload misrouted literal bracket/backtick download, mutated decoy/shadow, or leaked temp file.' }

        $dlFixtureState.StatusCode = [Net.HttpStatusCode]::InternalServerError
        $dlErr = $null
        try { Save-DevDownload 'https://example.invalid/fail.bin' $dlTarget } catch { $dlErr = $_ }
        $dlOkHttpErr = [bool]$dlErr -and (Get-PhysicalByteHash ([IO.File]::ReadAllBytes($dlTarget))) -ceq $dlExpectedSha -and
            @([IO.Directory]::EnumerateFiles($dlLiteral, '*.tmp')).Count -eq 0
        $dlRows.Add([ordered]@{ Case = 'HttpErrorPreservesExistingTarget'; Passed = $dlOkHttpErr })
        if (!$dlOkHttpErr) { throw 'Save-DevDownload HTTP error clobbered target or leaked temp file.' }

        $dlFixtureState.StatusCode = [Net.HttpStatusCode]::OK
        $dlFixtureState.Fault = $true
        $dlStreamErr = $null
        try { Save-DevDownload 'https://example.invalid/fault.bin' $dlTarget } catch { $dlStreamErr = $_ }
        $dlOkStreamErr = [bool]$dlStreamErr -and (Get-PhysicalByteHash ([IO.File]::ReadAllBytes($dlTarget))) -ceq $dlExpectedSha -and
            @([IO.Directory]::EnumerateFiles($dlLiteral, '*.tmp')).Count -eq 0 -and
            $dlFixtureState.Disposals -eq $dlFixtureState.Calls
        $dlRows.Add([ordered]@{ Case = 'StreamFaultCleansTempAndPreservesTarget'; Passed = $dlOkStreamErr })
        if (!$dlOkStreamErr) { throw 'Save-DevDownload stream failure leaked temp file or clobbered target.' }

        & {
            $cfState = @{
                LiteralDir = $dlLiteral
                PartialBytes = [Text.Encoding]::UTF8.GetBytes('PHYSICAL-PARTIAL-BEFORE-FAULT')
                ObservedTempCountDuringCopy = 0
                ObservedPartialBytes = 0
                SourceDisposals = 0
                ResponseDisposals = 0
                ClientDisposals = 0
            }
            function New-DevHttpClient {
                $cfClient = [pscustomobject]@{ State = $cfState }
                $cfClient | Add-Member ScriptMethod GetAsync {
                    param([uri] $RequestUri, [Net.Http.HttpCompletionOption] $CompletionOption)
                    $state = $this.State
                    $cfSource = [pscustomobject]@{ State = $state }
                    $cfSource | Add-Member ScriptMethod CopyTo {
                        param([IO.Stream] $Destination, [int] $BufferSize)
                        $bytes = [byte[]]$this.State.PartialBytes
                        $Destination.Write($bytes, 0, $bytes.Length)
                        $Destination.Flush()
                        $this.State.ObservedPartialBytes = $Destination.Length
                        $this.State.ObservedTempCountDuringCopy = @([IO.Directory]::EnumerateFiles($this.State.LiteralDir, '*.tmp')).Count
                        throw [IO.IOException]::new('ORIGINAL_PHYSICAL_BODY_SENTINEL')
                    }
                    $cfSource | Add-Member ScriptMethod Dispose {
                        $this.State.SourceDisposals++
                        throw [InvalidOperationException]::new('PHYSICAL_SOURCE_DISPOSE_FAULT')
                    }
                    $cfContent = [pscustomobject]@{ Source = $cfSource }
                    $cfContent | Add-Member ScriptMethod ReadAsStreamAsync {
                        return [Threading.Tasks.Task[object]]::FromResult($this.Source)
                    }
                    $cfResponse = [pscustomobject]@{
                        State = $state
                        Content = $cfContent
                        RequestMessage = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $RequestUri)
                    }
                    $cfResponse | Add-Member ScriptMethod EnsureSuccessStatusCode { return $this }
                    $cfResponse | Add-Member ScriptMethod Dispose {
                        $this.State.ResponseDisposals++
                        throw [InvalidOperationException]::new('PHYSICAL_RESPONSE_DISPOSE_FAULT')
                    }
                    return [Threading.Tasks.Task[object]]::FromResult($cfResponse)
                }
                $cfClient | Add-Member ScriptMethod Dispose {
                    $this.State.ClientDisposals++
                    throw [InvalidOperationException]::new('PHYSICAL_CLIENT_DISPOSE_FAULT')
                }
                return $cfClient
            }
            $cfEmitted = [Collections.Generic.List[object]]::new()
            $cfErr = $null
            try { Save-DevDownload 'https://example.invalid/physical-cleanup-fault.bin' $dlTarget | ForEach-Object { $cfEmitted.Add($_) } } catch { $cfErr = $_ }
            $cfOk = [bool]$cfErr -and
                $cfErr.Exception.Message -like '*ORIGINAL_PHYSICAL_BODY_SENTINEL*' -and
                $cfErr.Exception.GetBaseException().Message -ceq 'ORIGINAL_PHYSICAL_BODY_SENTINEL' -and
                $cfErr.Exception.Message -notlike '*DISPOSE_FAULT*' -and
                $cfState.ObservedTempCountDuringCopy -eq 1 -and
                $cfState.ObservedPartialBytes -eq $cfState.PartialBytes.Length -and
                $cfState.SourceDisposals -eq 1 -and
                $cfState.ResponseDisposals -eq 1 -and
                $cfState.ClientDisposals -eq 1 -and
                @([IO.Directory]::EnumerateFiles($dlLiteral, '*.tmp')).Count -eq 0 -and
                (Get-PhysicalByteHash ([IO.File]::ReadAllBytes($dlTarget))) -ceq $dlExpectedSha -and
                [IO.File]::ReadAllText($dlDecoy) -ceq 'DECOY-BYTES-UNCHANGED' -and
                [IO.Directory]::GetFileSystemEntries($dlShadow).Length -eq 0 -and
                $cfEmitted.Count -eq 0
            $dlRows.Add([ordered]@{ Case = 'CleanupFaultPreservesOriginalErrorAndDeletesTemp'; Passed = $cfOk })
            if (!$cfOk) { throw 'Save-DevDownload cleanup fault masked original error, skipped disposals, leaked temp file, or clobbered target.' }
        }
    }
    finally {
        Remove-PSDrive -Name C -Scope Local -Force
    }
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot, 'save-dev-download-physical.json'),
        ([ordered]@{ Engine = $PSVersionTable.PSVersion.ToString(); Rows = @($dlRows) } | ConvertTo-Json -Depth 6))
    $checks.Add('Actual Save-DevDownload streams literal bracket/backtick physical files under shadow C without touching wildcard sibling decoy and preserves target on HTTP/stream/cleanup errors')
}

# Actual Test-Workflows.ps1 preflight admission, physical sinks, and native literal ZIP
# re-extraction under literal brackets/backticks, wildcard sibling and shadow C (PS7.4+).
& {
    if ($PSVersionTable.PSVersion.Major -lt 7) {
        $boundaries.Add('Actual Test-Workflows runtime requires PowerShell 7.4; AST and physical-consumer checks executed in Windows PowerShell')
        return
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Add-Type -AssemblyName System.Net.Http
    . ([IO.Path]::Combine($Repository, 'scripts/DevBuildTools.ps1'))
    $wfBase = [IO.Path]::GetFullPath([IO.Path]::Combine([IO.Path]::GetTempPath(), 'NpdWf-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)))
    $wfRepo = [IO.Path]::Combine($wfBase, 'w[1]`t')
    $wfSibling = [IO.Path]::Combine($wfBase, 'w1`t')
    $wfCaller = [IO.Path]::Combine($wfBase, 'c[2]`t')
    $wfProcess = [IO.Path]::Combine($wfBase, 'p')
    $wfShadow = [IO.Path]::Combine($wfBase, 's')
    foreach ($directory in @(
        [IO.Path]::Combine($wfRepo, 'scripts'),
        [IO.Path]::Combine($wfRepo, 'src/Notepads.Markdown/scripts'),
        [IO.Path]::Combine($wfSibling, '.github/workflows'),
        $wfCaller, $wfProcess, $wfShadow
    )) { [void][IO.Directory]::CreateDirectory($directory) }
    $copiedWf = [IO.Path]::Combine($wfRepo, 'scripts/Test-Workflows.ps1')
    $copiedDevBuild = [IO.Path]::Combine($wfRepo, 'scripts/DevBuildTools.ps1')
    [IO.File]::Copy([IO.Path]::Combine($Repository, 'scripts/Test-Workflows.ps1'), $copiedWf)
    [IO.File]::Copy([IO.Path]::Combine($Repository, 'scripts/DevBuildTools.ps1'), $copiedDevBuild)
    [IO.File]::AppendAllText($copiedDevBuild, "`r`nfunction New-DevHttpClient { New-TestWorkflowsHttpClient }`r`n")
    [IO.File]::Copy([IO.Path]::Combine($Repository, 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1'), [IO.Path]::Combine($wfRepo, 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1'))
    [IO.File]::WriteAllText([IO.Path]::Combine($wfSibling, '.github/workflows/sibling-poison.yml'), 'name: sibling')
    $callerRel = [IO.Path]::Combine($wfCaller, 'rel[3]`tick.yml')
    $callerNamed = [IO.Path]::Combine($wfCaller, 'named.yaml')
    [IO.File]::WriteAllText($callerRel, 'name: caller-rel')
    [IO.File]::WriteAllText($callerNamed, 'name: caller-named')
    [IO.File]::WriteAllText([IO.Path]::Combine($wfProcess, 'rel[3]`tick.yml'), 'name: process-decoy')
    $arch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    $platform = if ($arch -eq 'Arm64') { 'arm64' } else { 'amd64' }
    $version = '1.7.12'
    $toolRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($wfRepo, ".tools/actionlint/$version/$platform"))
    $archive = [IO.Path]::GetFullPath([IO.Path]::Combine($toolRoot, 'actionlint.zip'))
    $executable = [IO.Path]::GetFullPath([IO.Path]::Combine($toolRoot, 'actionlint.exe'))
    $mappedShadowWorkflow = [IO.Path]::Combine($wfShadow, ([IO.Path]::Combine($wfRepo, '.github/workflows/shadow-poison.yml')).Substring([IO.Path]::GetPathRoot($wfRepo).Length))
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($mappedShadowWorkflow))
    [IO.File]::WriteAllText($mappedShadowWorkflow, 'name: shadow-poison')
    $mappedShadowArchive = [IO.Path]::Combine($wfShadow, $archive.Substring([IO.Path]::GetPathRoot($archive).Length))
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($mappedShadowArchive))
    function Write-FixtureZip([string] $ZipPath, [hashtable] $Entries) {
        if ([IO.File]::Exists($ZipPath)) { [IO.File]::Delete($ZipPath) }
        $zip = [IO.Compression.ZipFile]::Open($ZipPath, 'Create')
        try {
            foreach ($entryName in $Entries.Keys) {
                $writer = [IO.StreamWriter]::new($zip.CreateEntry($entryName).Open())
                try { $writer.Write([string]$Entries[$entryName]) } finally { $writer.Dispose() }
            }
        } finally { $zip.Dispose() }
    }
    Write-FixtureZip $mappedShadowArchive @{ 'actionlint.exe' = 'SHADOW-EXE-BYTES' }
    $beforeShadowEntries = @([IO.Directory]::EnumerateFileSystemEntries($wfShadow, '*', [IO.SearchOption]::AllDirectories))
    $wfFixtureZip = [IO.Path]::Combine($wfBase, 'valid-actionlint-fixture.zip')
    Write-FixtureZip $wfFixtureZip @{ 'actionlint.exe' = 'VERIFIED-ATOMIC-EXE-BYTES'; 'LICENSE.txt' = 'VERIFIED-LICENSE' }
    $validZipBytes = [IO.File]::ReadAllBytes($wfFixtureZip)
    $validZipSha = Get-PhysicalByteHash $validZipBytes
    $wfBadZip = [IO.Path]::Combine($wfBase, 'bad-actionlint-fixture.zip')
    Write-FixtureZip $wfBadZip @{ 'actionlint.exe' = 'CORRUPT-DOWNLOAD-BYTES' }
    $badZipBytes = [IO.File]::ReadAllBytes($wfBadZip)
    $wfHttpCalls = [Collections.Generic.List[object]]::new()
    $wfHttpState = @{
        Mode = 'AbortPartial'
        Bytes = $badZipBytes
        PartialBytes = [Text.Encoding]::UTF8.GetBytes('PARTIAL-ACTIONLINT-TRUNCATED-STREAM')
        FaultMessage = 'INERT-NETWORK-PARTIAL-ABORT'
        ObservedTempCountDuringCopy = 0
        Disposals = 0
    }
    $wfToolRoot = $toolRoot
    function New-TestWorkflowsHttpClient {
        $state = $wfHttpState
        $calls = $wfHttpCalls
        $client = [pscustomobject]@{ State = $state; Calls = $calls; ToolRoot = $wfToolRoot }
        $client | Add-Member ScriptMethod GetAsync {
            param([uri] $RequestUri, [Net.Http.HttpCompletionOption] $CompletionOption)
            $this.Calls.Add([ordered]@{ Uri = $RequestUri.AbsoluteUri; Option = $CompletionOption.ToString() })
            $st = $this.State
            if ($st.Mode -ceq 'HttpError') {
                $errResp = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]::BadGateway)
                $errResp.RequestMessage = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $RequestUri)
                return [Threading.Tasks.Task[Net.Http.HttpResponseMessage]]::FromResult($errResp)
            }
            if ($st.Mode -ceq 'RedirectToHttp') {
                $redirResp = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]::Found)
                $redirResp.Headers.Location = [uri]'http://downgrade.invalid/actionlint.zip'
                $redirResp.RequestMessage = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $RequestUri)
                return [Threading.Tasks.Task[Net.Http.HttpResponseMessage]]::FromResult($redirResp)
            }
            if ($st.Mode -ceq 'AbortPartial') {
                $src = [pscustomobject]@{ State = $st; ToolRoot = $this.ToolRoot }
                $src | Add-Member ScriptMethod CopyTo {
                    param([IO.Stream] $Destination, [int] $BufferSize)
                    $partial = [byte[]]$this.State.PartialBytes
                    $Destination.Write($partial, 0, $partial.Length)
                    $Destination.Flush()
                    $this.State.ObservedTempCountDuringCopy = @([IO.Directory]::EnumerateFiles($this.ToolRoot, '*.tmp')).Count
                    throw [IO.IOException]::new([string]$this.State.FaultMessage)
                }
                $src | Add-Member ScriptMethod Dispose { $this.State.Disposals++ }
                $content = [pscustomobject]@{ Source = $src }
                $content | Add-Member ScriptMethod ReadAsStreamAsync {
                    return [Threading.Tasks.Task[object]]::FromResult($this.Source)
                }
                $resp = [pscustomobject]@{
                    State = $st
                    Content = $content
                    RequestMessage = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $RequestUri)
                }
                $resp | Add-Member ScriptMethod EnsureSuccessStatusCode { return $this }
                $resp | Add-Member ScriptMethod Dispose { $this.State.Disposals++ }
                return [Threading.Tasks.Task[object]]::FromResult($resp)
            }
            $okResp = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]::OK)
            $okResp.RequestMessage = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $RequestUri)
            $okResp.Content = [Net.Http.StreamContent]::new([IO.MemoryStream]::new([byte[]]$st.Bytes))
            return [Threading.Tasks.Task[Net.Http.HttpResponseMessage]]::FromResult($okResp)
        }
        $client | Add-Member ScriptMethod Dispose { $this.State.Disposals++ }
        return $client
    }
    function New-DevHttpClient { New-TestWorkflowsHttpClient }
    function Invoke-WebRequest { throw 'UNEXPECTED-DIRECT-IWR-CALL' }
    $wfAst = [Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText([IO.Path]::Combine($Repository, 'scripts/Test-Workflows.ps1')), [ref]$null, [ref]$null)
    $wfDirectIwr = @($wfAst.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Invoke-WebRequest' }, $true))
    if ($wfDirectIwr.Count -ne 0) {
        throw 'Test-Workflows.ps1 must use atomic Save-DevDownload staging rather than direct Invoke-WebRequest.'
    }
    $wfAdmission = @($wfAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Extent.Text.Contains('Resolve-FileSystemLeafPath') })
    $wfArchiveUriAssign = One-Assignment $wfAst.EndBlock.Statements 'archiveUri'
    $wfArchiveValidAssign = One-Assignment $wfAst.EndBlock.Statements 'archiveValid'
    $wfAtomicDownloadIf = @($wfAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Extent.Text.Contains('Save-DevDownload') })
    $wfPostVerifyIf = @($wfAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Extent.Text.Contains('actionlint download checksum mismatch') -and !$_.Extent.Text.Contains('Save-DevDownload') })
    $wfStaleRemoval = @($wfAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Extent.Text.Contains('Remove-Item') -and $_.Extent.Text.Contains('$executable') })
    $wfExtractAssign = One-Assignment $wfAst.EndBlock.Statements 'extractRoot'
    $wfExtractTry = @($wfAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] -and $_.Extent.Text.Contains('Expand-DevArchive') })
    $wfInvoke = @($wfAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.PipelineAst] -and $_.Extent.Text.Contains('-shellcheck=') -and $_.Extent.Text.Contains('-pyflakes=') })
    $wfExitCheck = @($wfAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Extent.Text.Contains('$LASTEXITCODE') })
    $wfPassOutput = @($wfAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.PipelineAst] -and $_.Extent.Text.Contains('PASS: actionlint validated') })
    if ($wfAdmission.Count -ne 1 -or $wfAtomicDownloadIf.Count -ne 1 -or $wfPostVerifyIf.Count -ne 1 -or $wfStaleRemoval.Count -ne 1 -or $wfExtractTry.Count -ne 1 -or $wfInvoke.Count -ne 1 -or $wfExitCheck.Count -ne 1 -or $wfPassOutput.Count -ne 1) {
        throw 'Missing unique actual Test-Workflows admission, atomic download, verification, extraction, or invocation AST statements.'
    }
    $oldLoc = Get-Location
    $oldProc = [Environment]::CurrentDirectory
    $oldExit = Get-Variable LASTEXITCODE -Scope Global -ValueOnly -ErrorAction Ignore
    $wfDrive = 'WfInput' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $rows = [Collections.Generic.List[object]]::new()
    New-PSDrive -Name $wfDrive -PSProvider FileSystem -Root $wfCaller -Scope Local | Out-Null
    Set-Location -LiteralPath ('FileSystem::' + $wfCaller)
    [Environment]::CurrentDirectory = $wfProcess
    New-PSDrive -Name C -PSProvider FileSystem -Root $wfShadow -Scope Local | Out-Null
    try {
        foreach ($bad in @('Env:\TEMP', 'HKLM:\SOFTWARE', 'missing.yml', '', ('FileSystem::' + $wfCaller))) {
            $wfHttpCalls.Clear()
            $failure = $null
            try { & $copiedWf -Workflow $bad | Out-Null } catch { $failure = $_ }
            $toolsCreated = [IO.Directory]::Exists([IO.Path]::Combine($wfRepo, '.tools'))
            $ok = [bool]$failure -and !$toolsCreated -and $wfHttpCalls.Count -eq 0
            $rows.Add([ordered]@{ Case = ('RejectExplicit:' + $bad); Passed = $ok; ToolsCreated = $toolsCreated; DownloadCalls = $wfHttpCalls.Count })
            if (!$ok) { throw "Invalid explicit -Workflow was not rejected before .tools creation: $bad" }
        }
        $wfHttpCalls.Clear()
        $mixedFailure = $null
        try { & $copiedWf -Workflow @('rel[3]`tick.yml', 'missing.yml') | Out-Null } catch { $mixedFailure = $_ }
        if (!$mixedFailure -or [IO.Directory]::Exists([IO.Path]::Combine($wfRepo, '.tools')) -or $wfHttpCalls.Count -ne 0) {
            throw 'Mixed valid/invalid -Workflow array mutated .tools before full admission.'
        }
        $rows.Add([ordered]@{ Case = 'RejectMixedExplicitArray'; Passed = $true })

        foreach ($emptyCase in @('MissingWorkflowsDir', 'NoYamlFiles')) {
            if ($emptyCase -eq 'NoYamlFiles') {
                [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($wfRepo, '.github/workflows'))
                [IO.File]::WriteAllText([IO.Path]::Combine($wfRepo, '.github/workflows/README.txt'), 'not a workflow')
            }
            $wfHttpCalls.Clear()
            $failure = $null
            try { & $copiedWf | Out-Null } catch { $failure = $_ }
            $toolsCreated = [IO.Directory]::Exists([IO.Path]::Combine($wfRepo, '.tools'))
            $ok = [bool]$failure -and $failure.ToString() -like '*No workflows selected.*' -and !$toolsCreated -and $wfHttpCalls.Count -eq 0
            $rows.Add([ordered]@{ Case = ('OmittedEmpty:' + $emptyCase); Passed = $ok; ToolsCreated = $toolsCreated; DownloadCalls = $wfHttpCalls.Count })
            if (!$ok) { throw "Omitted -Workflow did not reject empty physical workflows before .tools creation: $emptyCase" }
        }

        $physicalCi = [IO.Path]::GetFullPath([IO.Path]::Combine($wfRepo, '.github/workflows/ci.yml'))
        $physicalHidden = [IO.Path]::GetFullPath([IO.Path]::Combine($wfRepo, '.github/workflows/.hidden.yaml'))
        [IO.File]::WriteAllText($physicalCi, 'name: physical-ci')
        [IO.File]::WriteAllText($physicalHidden, 'name: physical-hidden')
        [IO.File]::SetAttributes($physicalHidden, [IO.FileAttributes]::Hidden)

        $expectedUri = "https://github.com/rhysd/actionlint/releases/download/v$version/actionlint_${version}_windows_$platform.zip"
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'AbortPartial'
        $wfHttpState.ObservedTempCountDuringCopy = 0
        $dlFailure = $null
        try { & $copiedWf | Out-Null } catch { $dlFailure = $_ }
        $okMissingZip = [bool]$dlFailure -and $dlFailure.ToString() -like '*INERT-NETWORK-PARTIAL-ABORT*' -and
            $wfHttpCalls.Count -eq 1 -and $wfHttpCalls[0].Uri -ceq $expectedUri -and
            $wfHttpState.ObservedTempCountDuringCopy -eq 1 -and
            ![IO.File]::Exists($archive) -and
            @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -eq 0
        $rows.Add([ordered]@{ Case = 'FreshNetworkPartialFailLeavesNoCacheOrTemp'; Passed = $okMissingZip; ObservedTemps = $wfHttpState.ObservedTempCountDuringCopy })
        if (!$okMissingZip) { throw 'Test-Workflows trusted shadow actionlint.zip or left partial archive/temp files after aborted download.' }

        [void][IO.Directory]::CreateDirectory($archive)
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'AbortPartial'
        $dirArchiveFailure = $null
        try { & $copiedWf | Out-Null } catch { $dirArchiveFailure = $_ }
        $okDirArchive = [bool]$dirArchiveFailure -and $dirArchiveFailure.ToString() -like '*INERT-NETWORK-PARTIAL-ABORT*' -and
            $wfHttpCalls.Count -eq 1 -and [IO.Directory]::Exists($archive) -and
            @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -eq 0
        $rows.Add([ordered]@{ Case = 'DirectoryArchiveNotTrustedAsLeaf'; Passed = $okDirArchive })
        if (!$okDirArchive) { throw 'Test-Workflows treated a directory named actionlint.zip as an existing archive leaf or leaked temp files.' }
        [IO.Directory]::Delete($archive)

        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'Bytes'
        $wfHttpState.Bytes = $badZipBytes
        $freshHashFailure = $null
        try { & $copiedWf | Out-Null } catch { $freshHashFailure = $_ }
        $okFreshHash = [bool]$freshHashFailure -and $freshHashFailure.ToString() -like '*actionlint download checksum mismatch*' -and
            $wfHttpCalls.Count -eq 1 -and ![IO.File]::Exists($archive) -and
            @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -eq 0
        $rows.Add([ordered]@{ Case = 'FreshChecksumMismatchLeavesNoCacheOrTemp'; Passed = $okFreshHash })
        if (!$okFreshHash) { throw 'Test-Workflows published an unverified archive or leaked temp files on fresh checksum mismatch.' }

        Write-FixtureZip $archive @{ 'actionlint.exe' = 'PREEXISTING-CORRUPT-ARCHIVE' }
        [IO.File]::WriteAllText($executable, 'STALE-MUST-NOT-RUN')
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'Bytes'
        $wfHttpState.Bytes = $badZipBytes
        $badCacheFailure = $null
        try { & $copiedWf | Out-Null } catch { $badCacheFailure = $_ }
        $okBadCache = [bool]$badCacheFailure -and $badCacheFailure.ToString() -like '*actionlint download checksum mismatch*' -and
            $wfHttpCalls.Count -eq 1 -and
            @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -eq 0 -and
            [IO.File]::ReadAllText($executable) -ceq 'STALE-MUST-NOT-RUN'
        $rows.Add([ordered]@{ Case = 'PreexistingBadCacheTriggersRedownloadAndRejectsCorruptRepair'; Passed = $okBadCache })
        if (!$okBadCache) { throw 'Test-Workflows did not attempt redownload for a preexisting corrupt cache or leaked temp/executable state.' }
        [IO.File]::Delete($archive)
        [IO.File]::Delete($executable)

        # Actual Test-Workflows atomic cache verification/publish/recovery lifecycle
        # statements with controlled expectedHash matching the inert valid fixture ZIP.
        $expectedHash = $validZipSha.ToLowerInvariant()
        . ([scriptblock]::Create($wfArchiveUriAssign.Extent.Text))

        # 1. Fresh partial network failure leaves no cache/tmp; immediate retry publishes verified cache and extracts exe.
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'AbortPartial'
        $wfHttpState.ObservedTempCountDuringCopy = 0
        $partialErr = $null
        try {
            . ([scriptblock]::Create($wfArchiveValidAssign.Extent.Text))
            . ([scriptblock]::Create($wfAtomicDownloadIf.Extent.Text))
            . ([scriptblock]::Create($wfPostVerifyIf.Extent.Text))
        } catch { $partialErr = $_ }
        if (!$partialErr -or $partialErr.ToString() -notlike '*INERT-NETWORK-PARTIAL-ABORT*' -or
            $wfHttpCalls.Count -ne 1 -or $wfHttpState.ObservedTempCountDuringCopy -ne 1 -or
            [IO.File]::Exists($archive) -or @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -ne 0) {
            throw 'Fresh partial download failure left cache/temp files or skipped staging.'
        }
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'Bytes'
        $wfHttpState.Bytes = $validZipBytes
        . ([scriptblock]::Create($wfArchiveValidAssign.Extent.Text))
        . ([scriptblock]::Create($wfAtomicDownloadIf.Extent.Text))
        . ([scriptblock]::Create($wfPostVerifyIf.Extent.Text))
        . ([scriptblock]::Create($wfStaleRemoval[0].Extent.Text))
        . ([scriptblock]::Create($wfExtractAssign.Extent.Text))
        . ([scriptblock]::Create($wfExtractTry[0].Extent.Text))
        if ($wfHttpCalls.Count -ne 1 -or ![IO.File]::Exists($archive) -or
            (Get-PhysicalByteHash ([IO.File]::ReadAllBytes($archive))) -cne $validZipSha -or
            @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -ne 0 -or
            [IO.File]::ReadAllText($executable) -cne 'VERIFIED-ATOMIC-EXE-BYTES') {
            throw 'Retry after fresh partial download failure did not publish verified cache and extract actionlint.exe.'
        }
        $rows.Add([ordered]@{ Case = 'FreshPartialFailThenRetrySucceeds'; Passed = $true })

        # 2. Fresh checksum mismatch leaves no cache/tmp; retry publishes verified cache.
        [IO.File]::Delete($archive)
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'Bytes'
        $wfHttpState.Bytes = $badZipBytes
        $mismatchErr = $null
        try {
            . ([scriptblock]::Create($wfArchiveValidAssign.Extent.Text))
            . ([scriptblock]::Create($wfAtomicDownloadIf.Extent.Text))
            . ([scriptblock]::Create($wfPostVerifyIf.Extent.Text))
        } catch { $mismatchErr = $_ }
        if (!$mismatchErr -or $mismatchErr.ToString() -notlike '*actionlint download checksum mismatch*' -or
            [IO.File]::Exists($archive) -or @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -ne 0) {
            throw 'Fresh checksum mismatch published unverified archive or leaked temp files.'
        }
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'Bytes'
        $wfHttpState.Bytes = $validZipBytes
        . ([scriptblock]::Create($wfArchiveValidAssign.Extent.Text))
        . ([scriptblock]::Create($wfAtomicDownloadIf.Extent.Text))
        . ([scriptblock]::Create($wfPostVerifyIf.Extent.Text))
        if ($wfHttpCalls.Count -ne 1 -or (Get-PhysicalByteHash ([IO.File]::ReadAllBytes($archive))) -cne $validZipSha -or
            @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -ne 0) {
            throw 'Retry after fresh checksum mismatch did not publish verified archive.'
        }
        $rows.Add([ordered]@{ Case = 'FreshChecksumMismatchThenRetrySucceeds'; Passed = $true })

        # 3. Current valid cache skips network download and still re-extracts over a tampered executable.
        [IO.File]::WriteAllText($executable, 'TAMPERED-EXE-BEFORE-VALID-CACHE')
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'HttpError'
        . ([scriptblock]::Create($wfArchiveValidAssign.Extent.Text))
        . ([scriptblock]::Create($wfAtomicDownloadIf.Extent.Text))
        . ([scriptblock]::Create($wfPostVerifyIf.Extent.Text))
        . ([scriptblock]::Create($wfStaleRemoval[0].Extent.Text))
        . ([scriptblock]::Create($wfExtractAssign.Extent.Text))
        . ([scriptblock]::Create($wfExtractTry[0].Extent.Text))
        if ($wfHttpCalls.Count -ne 0 -or (Get-PhysicalByteHash ([IO.File]::ReadAllBytes($archive))) -cne $validZipSha -or
            [IO.File]::ReadAllText($executable) -cne 'VERIFIED-ATOMIC-EXE-BYTES') {
            throw 'Current valid cache triggered an unnecessary download or failed to re-extract actionlint.exe.'
        }
        $rows.Add([ordered]@{ Case = 'CurrentValidCacheSkipsDownloadAndReextracts'; Passed = $true })

        # 4. Existing valid cache is preserved intact if a repair path fails (partial abort or checksum mismatch).
        foreach ($repairMode in @('AbortPartial', 'Bytes')) {
            $wfHttpCalls.Clear()
            $wfHttpState.Mode = $repairMode
            $wfHttpState.Bytes = $badZipBytes
            $archiveValid = $false
            $preserveErr = $null
            try { . ([scriptblock]::Create($wfAtomicDownloadIf.Extent.Text)) } catch { $preserveErr = $_ }
            if (!$preserveErr -or (Get-PhysicalByteHash ([IO.File]::ReadAllBytes($archive))) -cne $validZipSha -or
                @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -ne 0) {
                throw "Failed repair ($repairMode) clobbered existing valid cache or leaked temp files."
            }
        }
        $rows.Add([ordered]@{ Case = 'ExistingValidCachePreservedDuringFailedRepair'; Passed = $true })

        # 5. Preexisting bad/corrupt cache does not poison future attempts: failed repair keeps rejecting,
        # and valid repair atomically replaces the bad cache and re-extracts verified actionlint.exe.
        [IO.File]::WriteAllBytes($archive, $badZipBytes)
        [IO.File]::WriteAllText($executable, 'STALE-EXE-WITH-BAD-CACHE')
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'AbortPartial'
        $badRepairAbort = $null
        try {
            . ([scriptblock]::Create($wfArchiveValidAssign.Extent.Text))
            . ([scriptblock]::Create($wfAtomicDownloadIf.Extent.Text))
            . ([scriptblock]::Create($wfPostVerifyIf.Extent.Text))
        } catch { $badRepairAbort = $_ }
        if (!$badRepairAbort -or $wfHttpCalls.Count -ne 1 -or @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -ne 0) {
            throw 'Preexisting bad cache did not attempt repair or leaked temp files on partial abort.'
        }
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'Bytes'
        $wfHttpState.Bytes = $validZipBytes
        . ([scriptblock]::Create($wfArchiveValidAssign.Extent.Text))
        . ([scriptblock]::Create($wfAtomicDownloadIf.Extent.Text))
        . ([scriptblock]::Create($wfPostVerifyIf.Extent.Text))
        . ([scriptblock]::Create($wfStaleRemoval[0].Extent.Text))
        . ([scriptblock]::Create($wfExtractAssign.Extent.Text))
        . ([scriptblock]::Create($wfExtractTry[0].Extent.Text))
        if ($wfHttpCalls.Count -ne 1 -or (Get-PhysicalByteHash ([IO.File]::ReadAllBytes($archive))) -cne $validZipSha -or
            @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -ne 0 -or
            [IO.File]::ReadAllText($executable) -cne 'VERIFIED-ATOMIC-EXE-BYTES') {
            throw 'Preexisting bad cache was not atomically replaced with verified bytes on valid repair.'
        }
        $rows.Add([ordered]@{ Case = 'PreexistingBadCacheRepairedAtomicallyAndReextracted'; Passed = $true })

        # 6. Cross-stage DevBuildTools HTTPS-only per-hop redirect guard agrees with Test-Workflows
        # fake HttpClient and rejects HTTPS->HTTP on hop 0 without issuing a 2nd request or leaving cache/temp.
        [IO.File]::Delete($archive)
        $wfHttpCalls.Clear()
        $wfHttpState.Mode = 'RedirectToHttp'
        $redirErr = $null
        try {
            . ([scriptblock]::Create($wfArchiveValidAssign.Extent.Text))
            . ([scriptblock]::Create($wfAtomicDownloadIf.Extent.Text))
        } catch { $redirErr = $_ }
        if (!$redirErr -or $redirErr.Exception.Message -notlike '*absolute HTTPS*' -or
            $wfHttpCalls.Count -ne 1 -or [IO.File]::Exists($archive) -or
            @([IO.Directory]::EnumerateFiles($toolRoot, '*.tmp')).Count -ne 0) {
            throw "Test-Workflows did not reject HTTPS->HTTP redirect on hop 0 via Save-DevDownload: $redirErr"
        }
        $rows.Add([ordered]@{ Case = 'HttpsToHttpRedirectRejectedBeforeSecondHop'; Passed = $true })

        # 7. Unowned colliding staging filename is refused before network I/O and never deleted.
        & {
            $downloadBlockStatements = @($wfAtomicDownloadIf[0].Clauses[0].Item2.Statements)
            if ($downloadBlockStatements.Count -lt 4) { throw 'Unexpected Test-Workflows atomic download block shape.' }
            $collisionFile = [IO.Path]::Combine($toolRoot, 'actionlint.collision-owned-elsewhere.tmp')
            [IO.File]::WriteAllText($collisionFile, 'UNOWNED-COLLIDING-TMP-BYTES')
            try {
                $wfHttpCalls.Clear()
                $stagedArchive = $collisionFile
                $ownedStagedArchive = $false
                $postAssignSource = ($downloadBlockStatements[1..($downloadBlockStatements.Count - 1)] | ForEach-Object { $_.Extent.Text }) -join "`n"
                $collisionErr = $null
                try { . ([scriptblock]::Create($postAssignSource)) } catch { $collisionErr = $_ }
                if (!$collisionErr -or $collisionErr.ToString() -notlike '*Refusing to reuse existing actionlint staging file*' -or
                    $wfHttpCalls.Count -ne 0 -or ![IO.File]::Exists($collisionFile) -or
                    [IO.File]::ReadAllText($collisionFile) -cne 'UNOWNED-COLLIDING-TMP-BYTES') {
                    throw "Test-Workflows reused or deleted an unowned colliding staging file: $collisionErr"
                }
            }
            finally {
                if ([IO.File]::Exists($collisionFile)) { [IO.File]::Delete($collisionFile) }
            }
            $rows.Add([ordered]@{ Case = 'UnownedStagingCollisionRefusedAndPreserved'; Passed = $true })
        }

        # Actual admission AST statements under shadow C and divergent process cwd.
        $repo = $wfRepo
        $Workflow = @('rel[3]`tick.yml', ($wfDrive + ':\named.yaml'), ('FileSystem::' + $physicalCi))
        . ([scriptblock]::Create($wfAdmission[0].Extent.Text))
        $expectedExplicit = @($callerRel, $callerNamed, $physicalCi)
        if (($Workflow -join '|') -cne ($expectedExplicit -join '|')) {
            throw 'Actual Test-Workflows explicit admission lost caller location, named drive, or FileSystem:: identity.'
        }
        $Workflow = @()
        . ([scriptblock]::Create($wfAdmission[0].Extent.Text))
        $discovered = @($Workflow | Sort-Object)
        $expectedDiscovered = @($physicalHidden, $physicalCi | Sort-Object)
        if (($discovered -join '|') -cne ($expectedDiscovered -join '|')) {
            throw 'Actual Test-Workflows default discovery read shadow/sibling workflows or missed hidden physical workflows.'
        }
        $rows.Add([ordered]@{ Case = 'ActualAdmissionExplicitAndDefaultPhysical'; Passed = $true; DiscoveredCount = $discovered.Count })

        # Actual native literal ZIP re-extraction and stale-executable replacement AST statements.
        Write-FixtureZip $archive @{ 'actionlint.exe' = 'VERIFIED-ARCHIVE-EXE-BYTES'; 'LICENSE.txt' = 'VERIFIED-LICENSE' }
        [IO.File]::WriteAllText($executable, 'STALE-TAMPERED-EXE-BYTES')
        [IO.File]::SetAttributes($executable, ([IO.FileAttributes]::Hidden -bor [IO.FileAttributes]::ReadOnly))
        . ([scriptblock]::Create($wfStaleRemoval[0].Extent.Text))
        . ([scriptblock]::Create($wfExtractAssign.Extent.Text))
        . ([scriptblock]::Create($wfExtractTry[0].Extent.Text))
        $extractedBytes = [IO.File]::ReadAllText($executable)
        $siblingTouched = [IO.Directory]::Exists([IO.Path]::Combine($wfSibling, '.tools'))
        $stagingLeft = [IO.Directory]::Exists($extractRoot)
        if ($extractedBytes -cne 'VERIFIED-ARCHIVE-EXE-BYTES' -or $siblingTouched -or $stagingLeft) {
            throw 'Actual literal ZIP extraction did not overwrite physical actionlint.exe, touched wildcard sibling, or leaked staging directory.'
        }
        $rows.Add([ordered]@{ Case = 'LiteralZipOverwritesHiddenReadOnlyStaleUnderShadowAndSibling'; Passed = $true })

        # Traversal and missing-executable archives must never fall back to a stale executable.
        [IO.File]::WriteAllText($executable, 'STALE-BEFORE-TRAVERSAL')
        Write-FixtureZip $archive @{ '../escape.exe' = 'ESCAPED' }
        $travFailure = $null
        . ([scriptblock]::Create($wfStaleRemoval[0].Extent.Text))
        . ([scriptblock]::Create($wfExtractAssign.Extent.Text))
        try { . ([scriptblock]::Create($wfExtractTry[0].Extent.Text)) } catch { $travFailure = $_ }
        if (!$travFailure -or $travFailure.ToString() -notlike '*escapes its destination*' -or
            [IO.File]::Exists($executable) -or [IO.File]::Exists([IO.Path]::Combine($toolRoot, 'escape.exe')) -or
            [IO.Directory]::Exists($extractRoot)) {
            throw 'Traversal archive failed containment or left a stale executable behind.'
        }
        $rows.Add([ordered]@{ Case = 'TraversalArchiveRejectedWithoutStaleFallback'; Passed = $true })

        [IO.File]::WriteAllText($executable, 'STALE-BEFORE-MISSING-EXE')
        Write-FixtureZip $archive @{ 'README.md' = 'no binary here' }
        $missingExeFailure = $null
        . ([scriptblock]::Create($wfStaleRemoval[0].Extent.Text))
        . ([scriptblock]::Create($wfExtractAssign.Extent.Text))
        try { . ([scriptblock]::Create($wfExtractTry[0].Extent.Text)) } catch { $missingExeFailure = $_ }
        if (!$missingExeFailure -or $missingExeFailure.ToString() -notlike '*missing actionlint.exe*' -or
            [IO.File]::Exists($executable) -or [IO.Directory]::Exists($extractRoot)) {
            throw 'Archive missing actionlint.exe left a stale executable behind.'
        }
        $rows.Add([ordered]@{ Case = 'MissingBinaryArchiveRejectedWithoutStaleFallback'; Passed = $true })

        # Extraction finally error preservation: failed extraction + Remove-Item fault preserves
        # original ErrorRecord identity and warns; passing extraction + Remove-Item fault still fails.
        & {
            $extractWarnings = [Collections.Generic.List[string]]::new()
            $primaryExtractEx = [InvalidOperationException]::new('PRIMARY_EXTRACT_FAILURE_SENTINEL')
            $extractCleanupMode = 'PrimaryAndCleanupFault'
            function Expand-DevArchive {
                param([string] $ArchivePath, [string] $Destination)
                [void][IO.Directory]::CreateDirectory($Destination)
                if ($extractCleanupMode -ceq 'PrimaryAndCleanupFault') {
                    throw $primaryExtractEx
                }
                [IO.File]::WriteAllText([IO.Path]::Combine($Destination, 'actionlint.exe'), 'PASS-EXTRACT-EXE-BYTES')
            }
            function Remove-Item {
                param([string] $LiteralPath, [switch] $Recurse, [switch] $Force)
                if ($LiteralPath -like '*extract-*') {
                    throw 'EXTRACT_ROOT_CLEANUP_SENTINEL'
                }
                Microsoft.PowerShell.Management\Remove-Item -LiteralPath $LiteralPath -Recurse:$Recurse -Force:$Force
            }
            function Write-Warning { param([string] $Message); $extractWarnings.Add($Message) }

            # Case A: primary extraction error + extractRoot cleanup fault -> preserve original ErrorRecord + warn
            . ([scriptblock]::Create($wfExtractAssign.Extent.Text))
            $extractCaught = $null
            try { . ([scriptblock]::Create($wfExtractTry[0].Extent.Text)) } catch { $extractCaught = $_ }
            $createdRootA = $extractRoot
            if (!$extractCaught -or ![object]::ReferenceEquals($extractCaught.Exception, $primaryExtractEx) -or
                $extractCaught.Exception.Message -cne 'PRIMARY_EXTRACT_FAILURE_SENTINEL' -or
                $extractWarnings.Count -ne 1 -or $extractWarnings[0] -notlike '*EXTRACT_ROOT_CLEANUP_SENTINEL*') {
                throw "Test-Workflows extraction finally masked primary error or dropped cleanup warning: $extractCaught | warnings=$($extractWarnings -join ';')"
            }
            if ([IO.Directory]::Exists($createdRootA)) { [IO.Directory]::Delete($createdRootA, $true) }

            # Case B: passing extraction + extractRoot cleanup fault -> cleanup fault still fails (not suppressed)
            $extractWarnings.Clear()
            $extractCleanupMode = 'PassAndCleanupFault'
            . ([scriptblock]::Create($wfExtractAssign.Extent.Text))
            $cleanupOnlyCaught = $null
            try { . ([scriptblock]::Create($wfExtractTry[0].Extent.Text)) } catch { $cleanupOnlyCaught = $_ }
            $createdRootB = $extractRoot
            if (!$cleanupOnlyCaught -or $cleanupOnlyCaught.Exception.Message -notlike '*EXTRACT_ROOT_CLEANUP_SENTINEL*' -or
                $extractWarnings.Count -ne 0) {
                throw "Test-Workflows extraction finally suppressed normal cleanup failure after passing extraction: $cleanupOnlyCaught"
            }
            if ([IO.Directory]::Exists($createdRootB)) { [IO.Directory]::Delete($createdRootB, $true) }
            $rows.Add([ordered]@{ Case = 'ExtractionFinallyPreservesPrimaryErrorAndPropagatesCleanupFault'; Passed = $true })
        }

        # Actual invocation flags, argument forwarding, exit code, and PASS message.
        $actionlintCalls = [Collections.Generic.List[object]]::new()
        $actionlintExit = 0
        function Invoke-InertActionlint {
            $actionlintCalls.Add(@($args))
            $global:LASTEXITCODE = $actionlintExit
        }
        $executable = 'Invoke-InertActionlint'
        $Workflow = @($physicalCi, $physicalHidden)
        . ([scriptblock]::Create($wfInvoke[0].Extent.Text))
        . ([scriptblock]::Create($wfExitCheck[0].Extent.Text))
        $passMessage = . ([scriptblock]::Create($wfPassOutput[0].Extent.Text))
        $expectedInvokeArgs = @('-shellcheck=', '-pyflakes=', $physicalCi, $physicalHidden)
        if ($actionlintCalls.Count -ne 1 -or (($actionlintCalls[0] -join '|') -cne ($expectedInvokeArgs -join '|')) -or
            $passMessage -cne 'PASS: actionlint validated 2 workflow(s).') {
            throw 'Actual Test-Workflows invocation arguments or PASS output changed.'
        }
        $actionlintExit = 1
        $exitFailure = $null
        . ([scriptblock]::Create($wfInvoke[0].Extent.Text))
        try { . ([scriptblock]::Create($wfExitCheck[0].Extent.Text)) } catch { $exitFailure = $_ }
        if (!$exitFailure -or $exitFailure.ToString() -cne 'Workflow validation failed (exit 1).') {
            throw 'Actual Test-Workflows non-zero exit error changed.'
        }
        $rows.Add([ordered]@{ Case = 'ActualInvocationArgumentsAndExitPreserved'; Passed = $true })

        $afterShadowEntries = @([IO.Directory]::EnumerateFileSystemEntries($wfShadow, '*', [IO.SearchOption]::AllDirectories))
        if (($beforeShadowEntries -join "`n") -cne ($afterShadowEntries -join "`n")) {
            throw 'Test-Workflows wrote output into the caller shadow drive.'
        }
    }
    finally {
        Remove-PSDrive -Name C -Scope Local -Force
        Set-Location -LiteralPath $oldLoc.Path
        [Environment]::CurrentDirectory = $oldProc
        Remove-PSDrive -Name $wfDrive -Scope Local -Force
        $global:LASTEXITCODE = $oldExit
    }
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot, 'test-workflows-physical.json'),
        ([ordered]@{ Engine = $PSVersionTable.PSVersion.ToString(); Rows = @($rows) } | ConvertTo-Json -Depth 6))
    $checks.Add('Actual Test-Workflows preflights explicit/default workflows, qualifies physical sinks, and extracts literal ZIP archives without shadow/sibling misrouting or stale fallback')
}

$utilityAfter = Get-PhysicalHashImplementation
$implementationStable = $utilityBefore.Kind -ceq $utilityAfter.Kind -and
    $utilityBefore.Implementation -ceq $utilityAfter.Implementation -and
    $utilityBefore.NativeFile -ceq $utilityAfter.NativeFile -and
    $utilityBefore.NativeFileSHA256 -ceq $utilityAfter.NativeFileSHA256 -and
    $utilityBefore.FunctionSHA256 -ceq $utilityAfter.FunctionSHA256
$hashMarker = [IO.Path]::Combine($runtimeRoot, 'actual-hash-command.bin')
[IO.File]::WriteAllBytes($hashMarker, [Text.Encoding]::ASCII.GetBytes('abc'))
$markerHash = (Get-FileHash -LiteralPath ('FileSystem::' + $hashMarker) -Algorithm SHA256).Hash
if (!$implementationStable -or $markerHash -cne 'BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD') {
    throw 'The active engine hash implementation or known-byte behavior changed.'
}
$utilityVerification = [ordered]@{ ImplementationStable = $implementationStable; MarkerSHA256 = $markerHash; Before = $utilityBefore; After = $utilityAfter }
$requiredSourcePaths = @(
    'src/Notepads.Markdown/scripts/FileSystemPaths.ps1',
    'src/Notepads.Markdown/scripts/RustToolchain.ps1',
    'scripts/DevBuildTools.ps1',
    'tests/IntegrationTests/Support/CIContracts.ps1',
    'scripts/Test-CIUI.ps1',
    'scripts/Test-Workflows.ps1',
    'scripts/Initialize-Editor.ps1'
)
$prefixSamples = @(
    'C:\Users\repo', 'C:\Users\repo\', 'C:\Users\repo/', 'R:\',
    '\\server\share', '\\server\share\', '\\server\share\repo', '\\server\share\repo\'
)
if ($repositoryPrefix.StartsWith('FileSystem::', [StringComparison]::OrdinalIgnoreCase) -or
    !$repositoryPrefix.EndsWith([string][IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) {
    throw "Invalid canonical repository prefix: $repositoryPrefix"
}
foreach ($sampleRepo in $prefixSamples) {
    $samplePrefix = $sampleRepo.TrimEnd([char[]]'\/') + [IO.Path]::DirectorySeparatorChar
    foreach ($sampleRelative in $requiredSourcePaths) {
        $sliced = [IO.Path]::Combine($sampleRepo, $sampleRelative).Substring($samplePrefix.Length).Replace('\', '/')
        if ($sliced -cne $sampleRelative) {
            throw "Repository prefix slicing corrupted relative path for $sampleRepo : expected $sampleRelative, got $sliced"
        }
    }
}
if ($sources.Count -eq 0) { throw 'Source provenance inventory is empty.' }
$recordedSourcePaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($sourceRecord in $sources) {
    $sourcePath = [string]$sourceRecord.Path
    if ($sourcePath -cnotmatch '^(scripts|src|tests)/[^\\]+$' -or $sourcePath.Contains('..') -or
        ![IO.File]::Exists([IO.Path]::Combine($Repository, $sourcePath))) {
        throw "Corrupted or missing provenance source path: $sourcePath"
    }
    [void]$recordedSourcePaths.Add($sourcePath)
}
foreach ($requiredSourcePath in $requiredSourcePaths) {
    if (!$recordedSourcePaths.Contains($requiredSourcePath)) {
        throw "Missing required intact provenance source path: $requiredSourcePath"
    }
}
$provenanceVerification = [ordered]@{ RepositoryPrefix = $repositoryPrefix; SourceCount = $sources.Count; AllPathsIntact = $true; RequiredPathsVerified = @($requiredSourcePaths); PrefixSamplesVerified = $prefixSamples.Count }
$result = [ordered]@{ Engine = $PSVersionTable.PSVersion.ToString(); EngineHome = $PSHOME; UtilityModule = (Get-Command Get-FileHash).Module.Path; UtilityVerification = $utilityVerification; ProvenanceVerification = $provenanceVerification; FixtureRoot = $runtimeRoot; Scope = 'Exact source AST statements, private offline entry and pure functions; deployment captures inert, no product build/compiler/UI/Appx query/registration'; Sources = @($sources); Checks = @($checks); Boundaries = @($boundaries) }
[IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot, 'checks.json'), ($result | ConvertTo-Json -Depth 6))
Write-Output "PASS: Physical output contracts ($($checks.Count) checks); engine $($PSVersionTable.PSVersion); private evidence: $EvidenceRoot"
