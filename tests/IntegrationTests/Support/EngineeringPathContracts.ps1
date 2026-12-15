# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Inert filesystem/native-path fixtures only. No Cargo, VS, compiler, desktop,
# registry, package discovery or registration is invoked.
param([string] $Repository = '', [string] $EvidenceRoot = '',
    [ValidateSet('All', 'Namespace', 'Layout', 'CI', 'Rust', 'Headers', 'Bootstrap', 'Roots')][string] $Case = 'All')
$ErrorActionPreference = 'Stop'
# Bind source-hash and JSON commands before a fixture can shadow the engine drive.
Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1') -replace '([`*?\[\]])', '`$1')) -Force
$intrinsicRepository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $intrinsicRepository 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
if (!$Repository) { $Repository = 'FileSystem::' + $intrinsicRepository }
# Admit explicit caller syntax once; defaults and runner-owned values remain
# native. Anchor before any fixture changes either working directory.
$Repository = Resolve-OrdinaryFileSystemPath $Repository
if (!$EvidenceRoot) { $EvidenceRoot = 'FileSystem::' + ([IO.Path]::Combine($Repository, 'artifacts/engineering-path-contracts', [Guid]::NewGuid().ToString('N'))) }
$EvidenceRoot = Resolve-OrdinaryFileSystemPath $EvidenceRoot
[void][IO.Directory]::CreateDirectory($EvidenceRoot)
$fixture = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'NpdPaths-' + [Guid]::NewGuid().ToString('N'))
$caller = [IO.Path]::Combine($fixture, 'caller[1]`tick')
$processRoot = [IO.Path]::Combine($fixture, 'process')
$shadow = [IO.Path]::Combine($fixture, 'shadow')
foreach ($directory in @($caller, $processRoot, $shadow)) { [void][IO.Directory]::CreateDirectory($directory) }
$checks = [Collections.Generic.List[string]]::new()
$boundaries = [Collections.Generic.List[string]]::new()
$sources = [Collections.Generic.List[object]]::new()
$observations = [Collections.Generic.List[object]]::new()
function Read-Source([string] $Relative) {
    $path = [IO.Path]::Combine($Repository, $Relative)
    $sources.Add([pscustomobject]@{ Path = $Relative; SHA256 = (Get-FileHash -LiteralPath ('FileSystem::' + $path) -Algorithm SHA256).Hash })
    $errors = $null; $tokens = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($path), [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw "Cannot parse $Relative : $errors" }
    return $ast
}
function Node($Ast, [string] $Type, [string] $Name, [string] $Contains = '') {
    $nodes = @($Ast.FindAll({ param($n)
        if ($Type -eq 'Function') { return $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $Name }
        if ($Type -eq 'Assignment') { return $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -ceq ('$' + $Name) -and $n.Extent.Text.Contains($Contains) }
        return $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq $Name -and $n.Extent.Text.Contains($Contains)
    }, $true))
    if ($nodes.Count -ne 1) { throw "Missing unique actual $Type $Name $Contains." }
    return $nodes[0]
}
function Require([bool] $Condition, [string] $Message, $Details = $null) {
    $observations.Add([pscustomobject]@{ Case = $Case; Check = $Message; Passed = $Condition; Details = $Details })
    if (!$Condition) { throw $Message }
    $checks.Add($Message)
}
function Hash([string] $Path) { return (Get-FileHash -LiteralPath ('FileSystem::' + $Path) -Algorithm SHA256).Hash }
. ([IO.Path]::Combine($Repository, 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1'))
$oldLocation = Get-Location; $oldProcess = [Environment]::CurrentDirectory
$oldCargo = $env:CARGO_TARGET_DIR; $oldToolchain = $env:RUSTUP_TOOLCHAIN; $oldPackages = $env:NUGET_PACKAGES
$failure = $null
try {
    Set-Location -LiteralPath ('FileSystem::' + $caller)
    [Environment]::CurrentDirectory = $processRoot
    if ($Case -in @('All', 'Namespace')) {
        $marker = [IO.Path]::Combine($caller, 'marker[2]`tick.txt')
        [IO.File]::WriteAllText($marker, 'PRIVATE-NAMESPACE-MARKER')
        foreach ($definition in @(
            @{ File='src/Notepads.Markdown/scripts/FileSystemPaths.ps1'; Name='Resolve-OrdinaryFileSystemPath' },
            @{ File='scripts/DevBuildTools.ps1'; Name='Resolve-DevFileSystemPath' },
            @{ File='scripts/Backup-Source.ps1'; Name='Resolve-BackupFileSystemPath' },
            @{ File='src/Notepads.Markdown/scripts/Test-FixedAssets.ps1'; Name='Resolve-FixedAssetFileSystemPath' }
        )) {
            . ([scriptblock]::Create((Node (Read-Source $definition.File) Function $definition.Name).Extent.Text))
            foreach ($inputPath in @(('\\?\UNC\?\' + $marker), ('FileSystem::\\?\UNC\?\' + $marker),
                '\\?\UNC\?\UNC\npd-invalid-server\share\leaf', ('\\?\UNC\.\' + $marker))) {
                $actual = $null; $errorText = $null; $readMarker = $null
                try { $actual = & $definition.Name $inputPath; if ($actual -ceq $marker) { $readMarker = [IO.File]::ReadAllText($actual) } } catch { $errorText = $_.Exception.Message }
                Require ([bool]$errorText) ('Malformed extended UNC cannot change namespace: ' + $definition.Name) @{ Input=$inputPath; Actual=$actual; Error=$errorText; ReadOwnedMarker=$readMarker }
            }
            $actual = & $definition.Name ('\\?\' + $marker)
            Require ($actual -ceq $marker -and [IO.File]::ReadAllText($actual) -ceq 'PRIVATE-NAMESPACE-MARKER') ('Valid extended DOS retains marker identity: ' + $definition.Name)
            foreach ($server in @('npd-invalid-server', 'server[1]`tick')) {
                $ordinary = '\\' + $server + '\share[2]`tick\leaf'
                Require ((& $definition.Name ('\\?\UNC\' + $ordinary.Substring(2))) -ceq $ordinary) ('Valid extended UNC server/share spelling is retained without share I/O: ' + $definition.Name + '/' + $server)
            }
        }
    }
    & {
        $made = $false; $namedMade = $false
        $drive = 'EngineeringPaths' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
        try {
            New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local | Out-Null; $made = $true
            New-PSDrive -Name $drive -PSProvider FileSystem -Root $caller -Scope Local | Out-Null; $namedMade = $true
            if ($Case -in @('All', 'Layout')) {
                $ast = Read-Source 'scripts/IsolatedTestPackage.ps1'
                $start = Node $ast Function Start-IsolatedTestPackage
                $branch = @($start.Body.FindAll({ param($n) $n -is [Management.Automation.Language.IfStatementAst] -and
                    $n.Clauses[0].Item1.Extent.Text -ceq '$SourceLayout' -and $n.Clauses[0].Item2.Extent.Text.Contains('Copy-Item') }, $false))
                if ($branch.Count -ne 1) { throw 'Missing actual layout copy branch.' }
                $sourceRoot = [IO.Path]::Combine($caller, 'source')
                $layout = [IO.Path]::Combine($caller, 'layout')
                foreach ($directory in @($sourceRoot, $layout, [IO.Path]::Combine($sourceRoot, 'hidden-dir'), [IO.Path]::Combine($sourceRoot, 'visible-dir'))) { [void][IO.Directory]::CreateDirectory($directory) }
                $members = @('visible.bin', 'hidden-top.bin', 'hidden-dir/visible-child.bin', 'hidden-dir/hidden-child.bin', 'visible-dir/hidden-child.bin')
                foreach ($member in $members) { [IO.File]::WriteAllText([IO.Path]::Combine($sourceRoot, $member), ('OWNED ' + $member)) }
                foreach ($member in @('hidden-top.bin', 'hidden-dir/hidden-child.bin', 'visible-dir/hidden-child.bin')) { [IO.File]::SetAttributes([IO.Path]::Combine($sourceRoot, $member), [IO.FileAttributes]::Hidden) }
                [IO.File]::SetAttributes([IO.Path]::Combine($sourceRoot, 'hidden-dir'), [IO.FileAttributes]::Hidden -bor [IO.FileAttributes]::Directory)
                $SourceLayout = Resolve-FileSystemDirectoryPath ($drive + ':\source')
                . ([scriptblock]::Create($branch[0].Extent.Text))
                $actualMembers = @([IO.Directory]::EnumerateFiles($layout, '*', [IO.SearchOption]::AllDirectories) | ForEach-Object { $_.Substring($layout.Length + 1).Replace('\', '/') } | Sort-Object)
                Require (($actualMembers -join '|') -ceq (($members | Sort-Object) -join '|')) 'SourceLayout preserves hidden top-level files, hidden directories and hidden descendants' @{ Expected=$members; Actual=$actualMembers }
                foreach ($member in $members) { Require ((Hash ([IO.Path]::Combine($sourceRoot, $member))) -ceq (Hash ([IO.Path]::Combine($layout, $member)))) ('Copied layout byte identity: ' + $member) }
                $drag = Read-Source 'scripts/Test-EditorDragDrop.ps1'
                foreach ($directory in @($sourceRoot, $layout)) {
                    $hidden = [IO.Path]::Combine($directory, 'hidden-native')
                    [void][IO.Directory]::CreateDirectory($hidden)
                    $library = [IO.Path]::Combine($hidden, 'WinUIEditor.dll')
                    [IO.File]::WriteAllText($library, 'PRIVATE HIDDEN NATIVE LIBRARY')
                    [IO.File]::SetAttributes($library, [IO.FileAttributes]::Hidden)
                    [IO.File]::SetAttributes($hidden, [IO.FileAttributes]::Hidden -bor [IO.FileAttributes]::Directory)
                }
                $sourceDirectory = $sourceRoot; $script:session = @{ Layout = $layout }
                . ([scriptblock]::Create((Node $drag Assignment sourceNative 'Get-ChildItem').Extent.Text))
                . ([scriptblock]::Create((Node $drag Assignment nativeLayout 'Get-ChildItem').Extent.Text))
                Require ($sourceNative.Count -eq 1 -and $nativeLayout.Count -eq 1 -and
                    (Hash $sourceNative[0].FullName) -ceq (Hash $nativeLayout[0].FullName)) 'Actual drag source and staged native discovery retain a hidden DLL under a hidden ancestor and shadow C'
            }
            if ($Case -in @('All', 'CI')) {
                $ast = Read-Source 'scripts/Initialize-CIDesktop.ps1'
                $repo = [IO.Path]::Combine($caller, 'ci-repo'); [void][IO.Directory]::CreateDirectory($repo)
                [IO.File]::WriteAllText([IO.Path]::Combine($repo, 'Directory.Packages.props'), '<Project><Marker>NATIVE</Marker></Project>')
                [xml] $versions = . ([scriptblock]::Create((Node $ast Command Get-Content 'Directory.Packages.props').Extent.Text))
                Require ($versions.Project.Marker -ceq 'NATIVE') 'CI desktop reads the native props bytes under shadow C'
                Add-Type -AssemblyName System.IO.Compression.FileSystem
                $package = [IO.Path]::Combine($caller, 'framework[3]`tick.appx')
                $zip = [IO.Compression.ZipFile]::Open($package, 'Create')
                try { $writer = [IO.StreamWriter]::new($zip.CreateEntry('marker.txt').Open()); try { $writer.Write('NATIVE PACKAGE') } finally { $writer.Dispose() } } finally { $zip.Dispose() }
                $seen = . ([scriptblock]::Create((Node $ast Command Test-Path '$package').Extent.Text))
                . ([scriptblock]::Create((Node $ast Assignment archive 'OpenRead($package)').Extent.Text))
                try { $reader = [IO.StreamReader]::new($archive.GetEntry('marker.txt').Open()); try { $markerText = $reader.ReadToEnd() } finally { $reader.Dispose() } } finally { $archive.Dispose() }
                Require ($seen -and $markerText -ceq 'NATIVE PACKAGE') 'CI desktop native package check and unchanged native ZIP open select one archive'
                foreach ($environmentPath in @($caller, 'relative-native-cache')) {
                    $env:NUGET_PACKAGES = $environmentPath
                    . ([scriptblock]::Create((Node $ast Assignment packages).Extent.Text))
                    Require ($packages -ceq [IO.Path]::GetFullPath($environmentPath)) 'NuGet environment cache retains native process path semantics' @{ Environment=$environmentPath; Native=$packages; Process=$processRoot }
                }
            }
            if ($Case -in @('All', 'Rust')) {
                $build = Read-Source 'src/Notepads.Markdown/scripts/Build-Rust.ps1'
                $test = Read-Source 'src/Notepads.Markdown/scripts/Test-Rust.ps1'
                $moduleRoot = [IO.Path]::Combine($caller, 'module'); [void][IO.Directory]::CreateDirectory($moduleRoot)
                [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($caller, 'vs'))
                $buildAdmissions = @($build.EndBlock.Statements | Where-Object { $_.Extent.Text.Contains('Resolve-OrdinaryFileSystemPath $') -or $_.Extent.Text.Contains('Resolve-FileSystemDirectoryPath $VsInstallRoot') })
                $testAdmissions = @($test.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Clauses[0].Item1.Extent.Text -ceq '$TargetDirectory' })
                foreach ($mode in @('relative', 'named', 'physical')) {
                    $prefix = if ($mode -eq 'relative') { '' } elseif ($mode -eq 'named') { $drive + ':\' } else { 'FileSystem::' + $caller + '\' }
                    $TargetDirectory = $prefix + 'cargo'; $StagedLibrary = $prefix + 'stage[4]`tick.lib'; $NativeOutput = $prefix + 'native.dll'; $TrackedHeader = $prefix + 'tracked.h'; $VsInstallRoot = $prefix + 'vs'
                    foreach ($admission in $buildAdmissions) { . ([scriptblock]::Create($admission.Extent.Text)) }
                    . ([scriptblock]::Create((Node $build Command Push-Location '$moduleRoot').Extent.Text))
                    try { . ([scriptblock]::Create((Node $build Assignment 'env:CARGO_TARGET_DIR' '$TargetDirectory').Extent.Text)) } finally { Pop-Location }
                    Require ($env:CARGO_TARGET_DIR -ceq [IO.Path]::Combine($caller, 'cargo')) ('Build Rust output root follows caller filesystem identity: ' + $mode) @{ Actual=$env:CARGO_TARGET_DIR; Caller=$caller; Process=$processRoot }
                    Require ($StagedLibrary -ceq [IO.Path]::Combine($caller, 'stage[4]`tick.lib') -and $NativeOutput -ceq [IO.Path]::Combine($caller, 'native.dll') -and $TrackedHeader -ceq [IO.Path]::Combine($caller, 'tracked.h') -and $VsInstallRoot -ceq [IO.Path]::Combine($caller, 'vs')) ('Build Rust explicit output/header/VS paths retain caller identity: ' + $mode)
                    $TargetDirectory = $prefix + 'test-cargo'
                    foreach ($admission in $testAdmissions) { . ([scriptblock]::Create($admission.Extent.Text)) }
                    . ([scriptblock]::Create((Node $test Command Push-Location '$moduleRoot').Extent.Text))
                    try { . ([scriptblock]::Create((Node $test Assignment 'env:CARGO_TARGET_DIR' '$TargetDirectory').Extent.Text)) } finally { Pop-Location }
                    Require ($env:CARGO_TARGET_DIR -ceq [IO.Path]::Combine($caller, 'test-cargo')) ('Test Rust output root follows caller filesystem identity: ' + $mode)
                }
                $TargetDirectory = ''; $previousTarget = 'inherited-native-cache'
                foreach ($admission in $testAdmissions) { . ([scriptblock]::Create($admission.Extent.Text)) }
                Require ($TargetDirectory -ceq [IO.Path]::Combine($processRoot, $previousTarget)) 'Inherited Cargo environment root retains native process semantics'
                foreach ($parameter in @('TargetDirectory', 'StagedLibrary', 'NativeOutput', 'TrackedHeader', 'VsInstallRoot')) {
                    $TargetDirectory = 'cargo'; $StagedLibrary = 'stage.lib'; $NativeOutput = 'native.dll'; $TrackedHeader = 'tracked.h'; $VsInstallRoot = 'vs'
                    Set-Variable -Name $parameter -Value 'Env:\TEMP' -Scope Local
                    $rejected = $false
                    try { foreach ($admission in $buildAdmissions) { . ([scriptblock]::Create($admission.Extent.Text)) } } catch { $rejected = $true }
                    Require $rejected ('Build Rust rejects non-filesystem explicit input before tool work: ' + $parameter)
                }
                # Invoke the real staging tail with an inert scriptblock in place
                # of Cargo. This exercises copied bytes, hashes, receipts and exits.
                . ([scriptblock]::Create((Node $build Function Assert-PlainPath).Extent.Text))
                $buildText = [IO.File]::ReadAllText([IO.Path]::Combine($Repository, 'src/Notepads.Markdown/scripts/Build-Rust.ps1'))
                $tail = [scriptblock]::Create($buildText.Substring($buildText.IndexOf('$previousTarget = $env:CARGO_TARGET_DIR', [StringComparison]::Ordinal)))
                $TargetDirectory = [IO.Path]::Combine($caller, 'cargo-stage'); $StagedLibrary = [IO.Path]::Combine($caller, 'stage[4]`tick.lib'); $NativeOutput = [IO.Path]::Combine($caller, 'native.dll')
                $Target = 'x86_64-pc-windows-msvc'; $Diagnostics = 'false'; $channel = '9.8.7'; $cargoFails = $false
                $cargoPath = {
                    $global:LASTEXITCODE = if ($cargoFails) { 17 } else { 0 }
                    if (!$cargoFails) { $library = [IO.Path]::Combine($env:CARGO_TARGET_DIR, $Target, 'release/markdown_ffi.lib'); [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($library)); [IO.File]::WriteAllText($library, 'INERT NATIVE LIBRARY'); [IO.File]::SetAttributes($library, [IO.FileAttributes]::Hidden) }
                }
                $beforeTarget = $env:CARGO_TARGET_DIR; $beforeToolchain = $env:RUSTUP_TOOLCHAIN
                . $tail
                $receipt = [IO.File]::ReadAllText($StagedLibrary + '.json') | ConvertFrom-Json
                Require ((Hash $StagedLibrary) -ceq (Hash $receipt.Source) -and $receipt.SHA256 -ceq (Hash $StagedLibrary) -and $env:CARGO_TARGET_DIR -ceq $beforeTarget -and $env:RUSTUP_TOOLCHAIN -ceq $beforeToolchain) 'Actual Rust staging tail preserves native bytes, receipt identity and environment'
                $cargoFails = $true; $errorText = $null
                try { . $tail } catch { $errorText = $_.Exception.Message }
                Require ($errorText -like '*Cargo failed with exit code 17*' -and $env:CARGO_TARGET_DIR -ceq $beforeTarget -and $env:RUSTUP_TOOLCHAIN -ceq $beforeToolchain) 'Actual Rust staging tail preserves failed native exit and restores environment'
                $testText = [IO.File]::ReadAllText([IO.Path]::Combine($Repository, 'src/Notepads.Markdown/scripts/Test-Rust.ps1'))
                $testTail = [scriptblock]::Create($testText.Substring($testText.IndexOf('$previousToolchain = $env:RUSTUP_TOOLCHAIN', [StringComparison]::Ordinal)))
                $Layer = 'Svg'; $previousTarget = $env:CARGO_TARGET_DIR
                $cargoCalls = [Collections.Generic.List[object]]::new()
                $cargoPath = { $cargoCalls.Add(@($args)); $global:LASTEXITCODE = 23 }
                $errorText = $null; try { . $testTail } catch { $errorText = $_.Exception.Message }
                Require ($errorText -like '*Markdown Svg tests failed with exit code 23*' -and $cargoCalls.Count -eq 1 -and $cargoCalls[0][0] -ceq 'test' -and $env:CARGO_TARGET_DIR -ceq $beforeTarget -and $env:RUSTUP_TOOLCHAIN -ceq $beforeToolchain) 'Actual Rust test tail preserves native arguments, failed exit and environment restoration'
                [IO.File]::WriteAllText($NativeOutput, 'OWNED NATIVE OUTPUT'); [IO.File]::SetAttributes($NativeOutput, [IO.FileAttributes]::Hidden); [IO.File]::SetLastWriteTimeUtc($NativeOutput, [DateTime]::UtcNow.AddDays(1))
                $NativeOutput = Resolve-OrdinaryFileSystemPath ($drive + ':\native.dll'); $now = [DateTime]::UtcNow
                $guard = @($build.FindAll({ param($n) $n -is [Management.Automation.Language.IfStatementAst] -and $n.Extent.Text.Contains('Native output timestamp is in the future') }, $true))
                if ($guard.Count -ne 1) { throw 'Missing actual NativeOutput future-time guard.' }
                . ([scriptblock]::Create((Node $build Command Push-Location '$moduleRoot').Extent.Text))
                try { $errorText = $null; try { . ([scriptblock]::Create($guard[0].Extent.Text)) } catch { $errorText = $_.Exception.Message } } finally { Pop-Location }
                Require ($errorText -like '*Native output timestamp is in the future*') 'Actual NativeOutput guard observes the caller file after module Push-Location'
                . ([scriptblock]::Create((Node $build Command Import-Module 'Microsoft.PowerShell.Utility.psd1').Extent.Text))
                Require ([bool](Get-Command Get-FileHash)) 'Actual engine-local Rust Utility import remains usable under shadow C'
            }
            if ($Case -in @('All', 'Headers')) {
                if ($PSVersionTable.PSVersion.Major -lt 7) { $boundaries.Add('Actual Test-Headers entry requires PowerShell 7.4; not executed in Windows PowerShell') }
                else {
                    $headerAst = Read-Source 'scripts/Test-Headers.ps1'
                    $headerPath = [IO.Path]::Combine($Repository, 'scripts/Test-Headers.ps1')
                    $headerRoot = [IO.Path]::Combine($caller, 'header-root')
                    [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($headerRoot, 'tests/IntegrationTests/Support'))
                    & git -C $headerRoot init --quiet
                    if ($LASTEXITCODE) { throw 'Cannot initialize owned header Git fixture.' }
                    $terms = "Private fixture MIT license.`n"; [IO.File]::WriteAllText([IO.Path]::Combine($headerRoot, 'LICENSE.txt'), $terms)
                    $banner = "// ---------------------------------------------------------------------------------------------`n//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.`n//  See LICENSE.txt in the project root for license information.`n// ---------------------------------------------------------------------------------------------`n`nclass Owned { }"
                    [IO.File]::WriteAllText([IO.Path]::Combine($headerRoot, 'own.cs'), $banner)
                    $policy = @{ ownedXml=@(); preserved=@(); licenses=@(@{path='LICENSE.txt';sha256=(Hash ([IO.Path]::Combine($headerRoot, 'LICENSE.txt')))}) }
                    # The real checker is also copied with its complete adjacent
                    # helper closure, so its native default root can be exercised.
                    $copiedChecker = [IO.Path]::Combine($headerRoot, 'scripts/Test-Headers.ps1')
                    $copiedHelper = [IO.Path]::Combine($headerRoot, 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
                    foreach ($file in @($copiedChecker, $copiedHelper)) { [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file)) }
                    [IO.File]::Copy($headerPath, $copiedChecker)
                    [IO.File]::Copy([IO.Path]::Combine($Repository, 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1'), $copiedHelper)
                    $moduleLicense = [IO.Path]::Combine($headerRoot, 'src/Notepads.Markdown/LICENSE')
                    [IO.File]::WriteAllText($moduleLicense, "Private module fixture MIT license.`n")
                    $policy.licenses += @{path='src/Notepads.Markdown/LICENSE';sha256=(Hash $moduleLicense)}
                    $policy.sourceModules = @(@{path='src/Notepads.Markdown';license='src/Notepads.Markdown/LICENSE';licenseName='LICENSE file';allowCompactBanner=$true})
                    [IO.File]::WriteAllText([IO.Path]::Combine($headerRoot, 'tests/IntegrationTests/Support/HeaderPolicy.json'), ($policy | ConvertTo-Json -Depth 6))
                    $headerDrive = 'EngineeringHeader' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
                    New-PSDrive -Name $headerDrive -PSProvider FileSystem -Root $headerRoot -Scope Local | Out-Null
                    try {
                        foreach ($inputPath in @(('FileSystem::' + $headerRoot), ('FileSystem::' + $headerRoot + '\'), ($headerDrive + ':\'))) {
                            $output = & $headerPath -RepoRoot $inputPath
                            Require ($output -like '*PASS Headers:*') ('Actual Headers native Git/policy entry retains equivalent root spelling: ' + $inputPath)
                        }
                        Require ((& $copiedChecker) -like '*PASS Headers:*') 'Actual copied Headers default and adjacent helper closure retain the physical native repository under shadow C'
                        & {
                            $gitCalls = 0
                            function git { $gitCalls++; throw 'Unexpected Git access before RepoRoot admission' }
                            $errorText = $null; try { & $headerPath -RepoRoot 'Env:\TEMP' | Out-Null } catch { $errorText = $_.Exception.Message }
                            Require ($errorText -like '*requires a filesystem directory*' -and $gitCalls -eq 0) 'Actual Headers rejects another provider before native Git or input I/O'
                        }
                        [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($headerRoot, 'sub'))
                        $errorText = $null; try { & $headerPath -RepoRoot ($headerDrive + ':\sub') | Out-Null } catch { $errorText = $_.Exception.Message }
                        Require ($errorText -like '*requires a Git working-tree root*') 'Actual Headers still rejects a Git subdirectory instead of silently using its ancestor'
                    }
                    finally { Remove-PSDrive -Name $headerDrive -Scope Local -Force }
                    # Ordinary explicit DOS spelling keeps its usual user drive
                    # semantics; exercise it with the ordinary C drive visible.
                    Remove-PSDrive -Name C -Scope Local -Force; $made = $false
                    try {
                        foreach ($inputPath in @($headerRoot, ($headerRoot + '\'))) {
                            Require ((& $headerPath -RepoRoot $inputPath) -like '*PASS Headers:*') ('Actual Headers accepts an ordinary root with equivalent trailing separator: ' + $inputPath)
                        }
                    }
                    finally { New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local | Out-Null; $made = $true }
                }
            }
            if ($Case -in @('All', 'Bootstrap')) {
                if ($PSVersionTable.PSVersion.Major -lt 7) { $boundaries.Add('Cross-engine launch is exercised by the PowerShell 7 parent') }
                else {
                    $toolsAst = Read-Source 'scripts/DevBuildTools.ps1'
                    [void](Read-Source 'tests/IntegrationTests/Support/PhysicalOutputContracts.ps1')
                    foreach ($name in @('ConvertTo-DevProcessArgument', 'Invoke-DevNativeCapture')) { . ([scriptblock]::Create((Node $toolsAst Function $name).Extent.Text)) }
                    $modulePathBefore = $env:PSModulePath
                    $childEvidence = [IO.Path]::Combine($EvidenceRoot, 'cross-engine-physical')
                    try {
                        $env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
                        $nativeChild = [IO.Path]::Combine($env:SystemRoot, 'System32/WindowsPowerShell/v1.0/powershell.exe')
                        $child = Invoke-DevNativeCapture $nativeChild @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
                            [IO.Path]::Combine($Repository, 'tests/IntegrationTests/Support/PhysicalOutputContracts.ps1'),
                            '-Repository', $Repository, '-EvidenceRoot', $childEvidence) $caller
                        Require ($child.ExitCode -eq 0 -and $child.Stdout -like '*PASS: Physical output contracts*') 'Actual native-capture child launch survives an inherited PowerShell 7-only module path' @{ ExitCode=$child.ExitCode; Stdout=$child.Stdout; Stderr=$child.Stderr; InheritedPSModulePath=$env:PSModulePath }
                        $childReport = [IO.File]::ReadAllText([IO.Path]::Combine($childEvidence, 'checks.json')) | ConvertFrom-Json
                        $verification = $childReport.UtilityVerification
                        Require ($verification.ImplementationStable -and $verification.Before.Kind -ceq 'Function' -and
                            $verification.Before.NativeDefinitionMatches -and $verification.After.NativeDefinitionMatches -and
                            $verification.After.NativeFile.StartsWith($childReport.EngineHome + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and
                            $verification.MarkerSHA256 -ceq 'BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD') 'Cross-engine child retains the actual native hash implementation and known-byte behavior' @{ Engine=$childReport.Engine; EngineHome=$childReport.EngineHome; UtilityModuleMetadata=$childReport.UtilityModule; Implementation=$verification }
                    }
                    finally { $env:PSModulePath = $modulePathBefore }
                }
            }
            Require (@([IO.Directory]::EnumerateFileSystemEntries($shadow)).Count -eq 0) 'Native fixture operations leave the caller-owned shadow C untouched'
        }
        finally { if ($namedMade) { Remove-PSDrive -Name $drive -Scope Local -Force }; if ($made) { Remove-PSDrive -Name C -Scope Local -Force } }
    }
    if ($Case -in @('All','Roots')) {
        if ($PSVersionTable.PSVersion.Major -lt 7) { $boundaries.Add('Relative-root child entry regressions use the PowerShell 7 parent') }
        else {
            $tools = Read-Source 'scripts/DevBuildTools.ps1'
            foreach ($name in @('ConvertTo-DevProcessArgument','Invoke-DevNativeCapture')) { . ([scriptblock]::Create((Node $tools Function $name).Extent.Text)) }
            [void](Read-Source 'tests/IntegrationTests/Support/EngineeringPathContracts.ps1')
            $entry = [IO.Path]::Combine($Repository,'tests/IntegrationTests/Support/EngineeringPathContracts.ps1')
            $nativeCaller = [IO.Path]::Combine($fixture,'root-caller')
            [void][IO.Directory]::CreateDirectory($nativeCaller)
            $relativeRepository = 'relative-repo'
            foreach ($relative in @('src/Notepads.Markdown/scripts/FileSystemPaths.ps1','scripts/DevBuildTools.ps1',
                'scripts/Backup-Source.ps1','src/Notepads.Markdown/scripts/Test-FixedAssets.ps1')) {
                $target = [IO.Path]::Combine($nativeCaller,$relativeRepository,$relative)
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
                [IO.File]::Copy([IO.Path]::Combine($Repository,$relative),$target)
            }
            foreach ($definition in @(
                @{ Name='relative-repository'; Repository=$relativeRepository; Evidence=([IO.Path]::Combine($EvidenceRoot,'relative-repository')); Case='Namespace' },
                @{ Name='relative-evidence'; Repository=$Repository; Evidence='relative-evidence[1]`tick'; Case='Bootstrap' }
            )) {
                $result = Invoke-DevNativeCapture (Join-Path $PSHOME 'pwsh.exe') @('-NoProfile','-ExecutionPolicy','Bypass','-File',$entry,
                    '-Repository',$definition.Repository,'-EvidenceRoot',$definition.Evidence,'-Case',$definition.Case) $nativeCaller
                [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,$definition.Name+'.stdout.txt'),$result.Stdout)
                [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot,$definition.Name+'.stderr.txt'),$result.Stderr)
                Require ($result.ExitCode -eq 0 -and $result.Stdout -like '*PASS: Engineering path contracts*') ('Actual contract entry anchors native roots before its process/location mutation: '+$definition.Name) @{ ExitCode=$result.ExitCode; Stdout=$result.Stdout; Stderr=$result.Stderr }
                $nativeEvidence = [IO.Path]::GetFullPath([IO.Path]::Combine($nativeCaller,$definition.Evidence))
                $childReport = [IO.File]::ReadAllText([IO.Path]::Combine($nativeEvidence,'checks.json')) | ConvertFrom-Json
                Require (!$childReport.Failure -and $childReport.Checks.Count -gt 0) ('Relative entry publishes its completed report to the original native caller root: '+$definition.Name)
            }
        }
    }
}
catch { $failure = $_ }
finally {
    Set-Location -LiteralPath $oldLocation.Path; [Environment]::CurrentDirectory = $oldProcess
    $env:CARGO_TARGET_DIR = $oldCargo; $env:RUSTUP_TOOLCHAIN = $oldToolchain; $env:NUGET_PACKAGES = $oldPackages
    $result = [ordered]@{ Engine=$PSVersionTable.PSVersion.ToString(); Case=$Case; Fixture=$fixture; Sources=@($sources); Checks=@($checks); Observations=@($observations); Boundaries=@($boundaries); Failure=$(if($failure){$failure.ToString()}else{$null}) }
    [IO.File]::WriteAllText([IO.Path]::Combine($EvidenceRoot, 'checks.json'), ($result | ConvertTo-Json -Depth 8))
}
if ($failure) { throw $failure }
Write-Output "PASS: Engineering path contracts ($($checks.Count) checks); engine $($PSVersionTable.PSVersion); evidence $EvidenceRoot"
