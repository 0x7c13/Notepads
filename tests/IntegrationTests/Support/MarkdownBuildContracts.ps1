# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Exercise the actual native target's shell/argument boundary without a native build or VS installation.
# The child PATH is empty: the documented Windows PowerShell entry must not depend on PowerShell 7.
param([string] $EvidenceRoot = '', [string] $NativeProjectPath = '')
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $repo 'scripts/DevBuildTools.ps1')
$dotnet = Get-Command dotnet.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
if (!$NativeProjectPath) { $NativeProjectPath = 'FileSystem::' + (Join-Path $repo 'src/Notepads.Markdown/windows/Notepads.Markdown/Notepads.Markdown.vcxproj') }
$NativeProjectPath = Resolve-DevFileSystemPath $NativeProjectPath
if (!$EvidenceRoot) { $EvidenceRoot = 'FileSystem::' + (Join-Path $repo ('artifacts/markdown-build-contracts/' + [Guid]::NewGuid().ToString('N'))) }
$EvidenceRoot = Resolve-DevFileSystemPath $EvidenceRoot
$root = [IO.Path]::GetFullPath((Join-Path $EvidenceRoot 'shell fixture [literal] with spaces'))
[IO.Directory]::CreateDirectory((Join-Path $root 'module/scripts')) | Out-Null
$stub = @'
param([string] $Target, [string] $TargetDirectory, [string] $StagedLibrary,
    [string] $NativeOutput, [string] $TrackedHeader, [string] $VsInstallRoot, [string] $Diagnostics)
$ErrorActionPreference = 'Stop'
$env:PSModulePath = $env:NOTEPADS_MARKDOWN_TEST_MODULE_PATH
__UTILITY_IMPORT__
if ($PSVersionTable.PSVersion.Major -ne 5 -or $PSVersionTable.PSVersion.Minor -lt 1) {
    throw 'The source build must support the bundled Windows PowerShell 5.1.'
}
$hashInput = $NativeOutput + '.input'
[IO.File]::WriteAllBytes($hashInput, [Text.Encoding]::ASCII.GetBytes('abc'))
if ((Get-FileHash -LiteralPath $hashInput -Algorithm SHA256).Hash -cne
    'BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD') {
    throw 'The native build requires this engine''s Utility module for hashing and JSON receipts.'
}
[pscustomobject]@{ Target = $Target; TargetDirectory = $TargetDirectory; StagedLibrary = $StagedLibrary;
    NativeOutput = $NativeOutput; TrackedHeader = $TrackedHeader; VsInstallRoot = $VsInstallRoot; Diagnostics = $Diagnostics;
    ShellVersion = $PSVersionTable.PSVersion.ToString() } |
    ConvertTo-Json | Set-Content -LiteralPath ($NativeOutput + '.json') -Encoding utf8
'@
$buildScriptPath = Join-Path $repo 'src/Notepads.Markdown/scripts/Build-Rust.ps1'
$parseTokens = $null
$parseErrors = $null
$buildAst = [Management.Automation.Language.Parser]::ParseFile($buildScriptPath, [ref]$parseTokens, [ref]$parseErrors)
$utilityImports = @($buildAst.FindAll({ param($node)
    $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Import-Module' -and
        $node.Extent.Text.Contains('Microsoft.PowerShell.Utility.psd1')
}, $false))
if ($parseErrors.Count -or $utilityImports.Count -ne 1) { throw 'Expected one engine-local Utility module initialization in the native build script.' }
$stub = $stub.Replace('__UTILITY_IMPORT__', $utilityImports[0].Extent.Text)
[IO.File]::WriteAllText((Join-Path $root 'module/scripts/Build-Rust.ps1'), $stub, [Text.UTF8Encoding]::new($true))
[xml]$project = Get-Content -LiteralPath ('FileSystem::' + $NativeProjectPath) -Raw
$targets = @($project.Project.Target | Where-Object Name -eq 'BuildNotepadsMarkdownRust')
if ($targets.Count -ne 1 -or @($targets[0].Exec).Count -ne 1) { throw 'Expected one native Rust build command.' }
$checks = [Collections.Generic.List[string]]::new()
. (Join-Path $repo 'src/Notepads.Markdown/scripts/RustToolchain.ps1')
foreach ($case in @(
    @{ Triple = 'aarch64-pc-windows-msvc'; Architecture = 'arm64' },
    @{ Triple = 'x86_64-pc-windows-msvc'; Architecture = 'x64' },
    @{ Triple = 'i686-pc-windows-msvc'; Architecture = 'x64' }
)) {
    $architecture = Get-MarkdownRustDevShellArchitecture @('cargo probe', ('host: ' + $case.Triple), 'release: probe')
    if ($architecture -cne $case.Architecture) { throw "Wrong desktop tools for Cargo host $($case.Triple)." }
}
$checks.Add('The Rust host selects native desktop tools independently of the Markdown library target')
foreach ($diagnostics in @('false', 'true')) {
    $properties = [ordered]@{
        SystemRoot = $env:SystemRoot
        NotepadsMarkdownRoot = (Join-Path $root 'module') + '\'
        NotepadsMarkdownRustTarget = 'x86_64-pc-windows-msvc'
        NotepadsMarkdownRustTargetDir = (Join-Path $root 'Cargo output') + '\'
        NotepadsMarkdownRustLibrary = Join-Path $root 'staged library.lib'
        OutDir = $root + '\'
        TargetName = 'native-' + $diagnostics
        GeneratedFilesDir = (Join-Path $root 'Generated Files') + '\'
        VsInstallRoot = Join-Path $root 'Selected Visual Studio'
        NotepadsMarkdownEnableDiagnostics = $diagnostics
    }
    $command = [string]$targets[0].Exec.Command
    foreach ($name in $properties.Keys) { $command = $command.Replace('$(' + $name + ')', $properties[$name]) }
    if ($command.Contains('$(')) { throw 'The native Rust command contains an unbound property.' }
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $env:ComSpec
    $start.Arguments = '/d /s /c "' + $command + '"'
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.EnvironmentVariables['PATH'] = Join-Path $root 'empty-path'
    $start.EnvironmentVariables['NOTEPADS_MARKDOWN_TEST_MODULE_PATH'] = Join-Path $root 'foreign PS7 modules'
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errorOutput = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) { $process.Kill(); $process.WaitForExit(); throw 'Native Rust shell fixture timed out.' }
        $log = $output.GetAwaiter().GetResult() + $errorOutput.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $root ('shell-' + $diagnostics + '.log')), $log)
        if ($process.ExitCode -ne 0) { throw "Native Rust command failed without PowerShell 7: $log" }
    } finally { $process.Dispose() }
    $receipt = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $root ('native-' + $diagnostics + '.dll.json'))) -Raw | ConvertFrom-Json
    if ($receipt.Target -cne $properties.NotepadsMarkdownRustTarget -or
        $receipt.TargetDirectory -cne ($properties.NotepadsMarkdownRustTargetDir + '.') -or
        $receipt.StagedLibrary -cne $properties.NotepadsMarkdownRustLibrary -or
        $receipt.NativeOutput -cne ($properties.OutDir + $properties.TargetName + '.dll') -or
        $receipt.TrackedHeader -cne ($properties.GeneratedFilesDir + 'winrt\Notepads.Markdown.h') -or
        $receipt.VsInstallRoot -cne ($properties.VsInstallRoot + '\.') -or
        $receipt.Diagnostics -cne $diagnostics) { throw 'The native Rust shell boundary changed its quoted arguments.' }
    $checks.Add('Windows PowerShell 5.1 launches the actual native command, initializes Utility despite foreign module paths, and preserves exact spaced arguments; diagnostics=' + $diagnostics)
}
$brokerProbe = @'
param([string] $Root, [string] $BuildTools)
$ErrorActionPreference = 'Stop'
. $BuildTools
$source = @"
using System;
using System.IO;
public static class BrokerBuildFixture {
    public static int Main(string[] args) {
        File.WriteAllLines(Environment.GetEnvironmentVariable("NOTEPADS_MSBUILD_FIXTURE_ARGS"), args);
        foreach (string argument in args) {
            if (!argument.StartsWith("/p:OutDir=", StringComparison.Ordinal)) continue;
            string directory = argument.Substring(10);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "Notepads.DocumentAssets.exe"), "inert fixture");
        }
        Console.Error.WriteLine("inert MSBuild diagnostic");
        return Environment.GetEnvironmentVariable("NOTEPADS_MSBUILD_FIXTURE_FAIL") == "1" ? 17 : 0;
    }
}
"@
$fakeBuild = Join-Path $Root 'fixture-msbuild.exe'
if (!(Test-Path -LiteralPath $fakeBuild)) {
    # Compile straight to the bracketed native target. Add-Type's output path
    # has wildcard semantics; Framework csc already backs the argv contracts.
    $fixtureSource = Join-Path $Root 'fixture-msbuild.cs'
    [IO.File]::WriteAllText($fixtureSource, $source, [Text.UTF8Encoding]::new($true))
    & (Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe') /nologo /target:exe "/out:$fakeBuild" $fixtureSource
    if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists($fakeBuild)) { throw 'Cannot compile the exact inert broker fixture executable.' }
}
$env:NOTEPADS_MSBUILD_FIXTURE_ARGS = Join-Path $Root 'broker-build-arguments.txt'
$checkout = Join-Path $Root 'checkout with spaces'
$output = Join-Path $Root 'broker output with spaces'
$executable = Build-DevDocumentAssetBroker $fakeBuild $checkout ARM64 $output
$arguments = [IO.File]::ReadAllLines($env:NOTEPADS_MSBUILD_FIXTURE_ARGS)
$outputArguments = @($arguments | Where-Object { $_.StartsWith('/p:OutDir=', [StringComparison]::Ordinal) })
if ($arguments.Length -ne 7 -or $arguments[0] -cne (Join-Path $checkout 'src/Notepads.DocumentAssets/Notepads.DocumentAssets.vcxproj') -or
    '/p:Platform=ARM64' -cnotin $arguments -or $outputArguments.Count -ne 1 -or
    [IO.Path]::GetFullPath($outputArguments[0].Substring(10)).TrimEnd('\') -cne [IO.Path]::GetFullPath($output) -or
    $executable -cne (Join-Path $output 'Notepads.DocumentAssets.exe')) { throw 'PS5 changed a spaced broker build argument.' }
if (!(Select-String -LiteralPath (Join-Path $output 'desktop-bridge.log') -SimpleMatch 'inert MSBuild diagnostic')) {
    throw 'The successful broker build lost its stderr diagnostic.'
}
$env:NOTEPADS_MSBUILD_FIXTURE_FAIL = '1'
try {
    $null = Build-DevDocumentAssetBroker $fakeBuild $checkout ARM64 $output
    throw 'A nonzero native exit passed the broker build.'
}
catch {
    if ($_.Exception.Message -notlike 'Desktop bridge build failed (17).*') { throw }
}
$global:LASTEXITCODE = 0
try {
    $null = Invoke-DevNativeLogged (Join-Path $Root 'missing-msbuild.exe') @() (Join-Path $Root 'missing-msbuild.log')
    throw 'A stale native exit code passed a launch failure.'
}
catch {
    if ($_.FullyQualifiedErrorId -ne 'CommandNotFoundException' -and
        $_.Exception.Message -notlike 'No native exit code from *') { throw }
}
if ($global:LASTEXITCODE -ne 0) { throw 'The native helper changed the caller exit code.' }
try {
    $null = Invoke-DevNativeLogged (Join-Path $env:SystemRoot 'System32/cmd.exe') @('/d', '/c', 'exit 0') $output
    throw 'Logging to a directory passed the native invocation.'
}
catch {
    if ($_.InvocationInfo.MyCommand.Name -ne 'Out-File') { throw }
}
'@
$brokerProbePath = Join-Path $root 'broker-build-probe.ps1'
[IO.File]::WriteAllText($brokerProbePath, $brokerProbe, [Text.UTF8Encoding]::new($true))
& (Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe') -NoLogo -NoProfile -ExecutionPolicy Bypass `
    -File $brokerProbePath -Root $root -BuildTools (Join-Path $repo 'scripts/DevBuildTools.ps1') *>&1 |
    Out-File -LiteralPath ('FileSystem::' + (Join-Path $root 'broker-build-probe.log'))
if ($LASTEXITCODE -ne 0) { throw "PS5 broker build boundary failed; see $root/broker-build-probe.log" }
$checks.Add('Windows PowerShell 5.1 preserves spaced broker build argv, logs stderr and rejects nonzero exits, launch failures and log failures')
& {
    # Evaluate the real props at their SDK import point without restoring packages
    # or referencing the native project. Defaults and explicit contexts must agree.
    $managedProject = Join-Path $root 'ManagedProbe.csproj'
    $directoryProps = Join-Path $repo 'src/Notepads.Markdown/Directory.Build.props'
    $managedFixture = @'
<Project>
  <PropertyGroup>
    <DirectoryBuildPropsPath>__DIRECTORY_PROPS__</DirectoryBuildPropsPath>
    <TargetFramework>net10.0</TargetFramework>
    <EnableDefaultItems>false</EnableDefaultItems>
  </PropertyGroup>
  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
</Project>
'@
    [IO.File]::WriteAllText($managedProject, $managedFixture.Replace('__DIRECTORY_PROPS__', [Security.SecurityElement]::Escape($directoryProps)))
    $buildRoot = Join-Path $root 'managed output'
    $propertyNames = 'Configuration,Platform,NotepadsMarkdownVariant,NotepadsMarkdownNativePlatform,BaseIntermediateOutputPath,MSBuildProjectExtensionsPath,IntermediateOutputPath,BaseOutputPath,OutputPath'
    foreach ($case in @(
        @{ Name = 'defaults'; Configuration = 'Debug'; Platform = 'AnyCPU'; Variant = 'production'; Properties = @() },
        @{ Name = 'implicit-debug'; Configuration = 'Debug'; Platform = 'x64'; Variant = 'production'; Properties = @('/p:Platform=x64') },
        @{ Name = 'explicit-debug'; Configuration = 'Debug'; Platform = 'x64'; Variant = 'production'; Properties = @('/p:Configuration=Debug', '/p:Platform=x64') },
        @{ Name = 'project-defaults'; Configuration = 'Release'; Platform = 'ARM64'; Variant = 'production'; Properties = @('/p:DefaultProjectConfiguration=Release', '/p:DefaultProjectPlatform=ARM64') },
        @{ Name = 'diagnostics'; Configuration = 'Release'; Platform = 'ARM64'; Variant = 'diagnostics'; Properties = @('/p:Configuration=Release', '/p:Platform=ARM64', '/p:NotepadsMarkdownEnableDiagnostics=true') },
        @{ Name = 'production-x86'; Configuration = 'Production'; Platform = 'x86'; Variant = 'production'; Properties = @('/p:Configuration=Production', '/p:Platform=x86') }
    )) {
        $propertyLog = Join-Path $root ('managed-properties-' + $case.Name + '.json')
        $arguments = @('msbuild', $managedProject, '/nologo', "/getProperty:$propertyNames",
            "/p:NotepadsMarkdownBuildRoot=$buildRoot\") + @($case.Properties)
        $evaluation = Invoke-DevNativeCapture $dotnet.Source $arguments $repo
        [IO.File]::WriteAllText($propertyLog, $evaluation.Stdout)
        [IO.File]::WriteAllText($propertyLog + '.stderr.txt', $evaluation.Stderr)
        if ($evaluation.ExitCode -ne 0) { throw "Managed Markdown property evaluation failed: $propertyLog" }
        $evaluated = ($evaluation.Stdout | ConvertFrom-Json).Properties
        $projectRoot = Join-Path $buildRoot ('managed/' + $case.Variant + '/ManagedProbe')
        $obj = [IO.Path]::GetFullPath((Join-Path $projectRoot 'obj')) + '\'
        $bin = [IO.Path]::GetFullPath((Join-Path $projectRoot 'bin')) + '\'
        $context = $case.Platform + '\' + $case.Configuration + '\'
        $sdkContext = if ($case.Platform -eq 'AnyCPU') { $case.Configuration + '\' } else { $context }
        $nativePlatform = switch ($case.Platform) { 'x86' { 'Win32' } 'AnyCPU' { '' } default { $case.Platform } }
        if ($evaluated.Configuration -cne $case.Configuration -or $evaluated.Platform -cne $case.Platform -or
            $evaluated.NotepadsMarkdownVariant -cne $case.Variant -or
            $evaluated.NotepadsMarkdownNativePlatform -cne $nativePlatform -or
            $evaluated.BaseIntermediateOutputPath -ine $obj -or $evaluated.BaseOutputPath -ine $bin -or
            $evaluated.MSBuildProjectExtensionsPath -ine ($obj + $context) -or
            $evaluated.IntermediateOutputPath -ine ($obj + $sdkContext + 'net10.0\') -or
            $evaluated.OutputPath -ine ($bin + $sdkContext + 'net10.0\')) {
            throw "Managed Markdown paths lost context isolation or duplicated SDK suffixes: $propertyLog"
        }
        $checks.Add('Managed Markdown property evaluation preserves variant/configuration/platform isolation: ' + $case.Name)
    }
    $nativeProbe = Join-Path $root 'NativeProbe.vcxproj'
    [IO.File]::WriteAllText($nativeProbe, '<Project><Import Project="' + [Security.SecurityElement]::Escape($directoryProps) + '" /></Project>')
    $nativeLog = Join-Path $root 'native-properties.json'
    $evaluation = Invoke-DevNativeCapture $dotnet.Source @('msbuild', $nativeProbe, '/nologo',
        '/getProperty:BaseIntermediateOutputPath,MSBuildProjectExtensionsPath,BaseOutputPath') $repo
    [IO.File]::WriteAllText($nativeLog, $evaluation.Stdout)
    [IO.File]::WriteAllText($nativeLog + '.stderr.txt', $evaluation.Stderr)
    if ($evaluation.ExitCode -ne 0) { throw "Native Markdown property evaluation failed: $nativeLog" }
    $nativeProperties = ($evaluation.Stdout | ConvertFrom-Json).Properties
    if ($nativeProperties.BaseIntermediateOutputPath -or $nativeProperties.MSBuildProjectExtensionsPath -or $nativeProperties.BaseOutputPath) {
        throw 'Managed Markdown output paths leaked into a native project.'
    }
    $checks.Add('Managed Markdown output paths do not override native project defaults')
}
$consumer = Join-Path $repo 'src/Notepads.Markdown/build/Notepads.Markdown.Consumer.targets'
$guardProject = Join-Path $root 'consumer-guard.proj'
[IO.File]::WriteAllText($guardProject, ('<Project><Import Project="' + [Security.SecurityElement]::Escape($consumer) + '" /></Project>'))
foreach ($case in @(
    @{ Configuration = 'Production'; Diagnostics = 'false'; Reject = $false },
    @{ Configuration = 'Release'; Diagnostics = 'true'; Reject = $false },
    @{ Configuration = 'Production'; Diagnostics = 'true'; Reject = $true }
)) {
    $guardLog = Join-Path $root ('consumer-' + $case.Configuration + '-' + $case.Diagnostics + '.log')
    $evaluation = Invoke-DevNativeCapture $dotnet.Source @('msbuild', $guardProject, '/nologo',
        '/t:ValidateNotepadsMarkdownConsumerConfiguration', "/p:Configuration=$($case.Configuration)",
        "/p:NotepadsMarkdownEnableDiagnostics=$($case.Diagnostics)") $repo
    [IO.File]::WriteAllText($guardLog, $evaluation.Stdout + $evaluation.Stderr)
    if (($evaluation.ExitCode -ne 0) -ne $case.Reject -or
        ($case.Reject -and [IO.File]::ReadAllText($guardLog) -notlike '*Production packages cannot enable Notepads.Markdown diagnostics*')) {
        throw "The Markdown consumer configuration guard changed: $guardLog"
    }
    $checks.Add('Consumer diagnostics guard: ' + $case.Configuration + '/' + $case.Diagnostics)
}
# Run the real Rust test entry and the real native staging tail with an inert
# Cargo boundary. No Rust compiler, package installation or user clipboard is invoked.
& {
    $policyRoot = Join-Path $root 'rust entry policy'
    [IO.Directory]::CreateDirectory((Join-Path $policyRoot 'scripts')) | Out-Null
    [IO.File]::WriteAllText((Join-Path $policyRoot 'rust-toolchain.toml'), "[toolchain]" + [Environment]::NewLine + 'channel = "9.8.7"')
    $testEntry = Join-Path $policyRoot 'scripts/Test-Rust.ps1'
    Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'src/Notepads.Markdown/scripts/Test-Rust.ps1')) -Destination ('FileSystem::' + $testEntry)
    $rustHelper = Join-Path $repo 'src/Notepads.Markdown/scripts/RustToolchain.ps1'
    Copy-Item -LiteralPath ('FileSystem::' + $rustHelper) -Destination ('FileSystem::' + (Join-Path $policyRoot 'scripts/RustToolchain.ps1'))
    [IO.File]::Copy((Join-Path $repo 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1'), (Join-Path $policyRoot 'scripts/FileSystemPaths.ps1'))
    . $rustHelper
    $buildText = [IO.File]::ReadAllText($buildScriptPath)
    $policyStatements = @($buildAst.FindAll({ param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and
            $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
            $node.Left.VariablePath.UserPath -in @('rustPolicy', 'channel')
    }, $false))
    $plainPath = @($buildAst.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Assert-PlainPath'
    }, $false))
    $tailStart = $buildText.IndexOf('$previousTarget = $env:CARGO_TARGET_DIR', [StringComparison]::Ordinal)
    if ($policyStatements.Count -ne 2 -or $plainPath.Count -ne 1 -or $tailStart -lt 0) {
        throw 'The native Rust policy/staging fixture no longer identifies the real entry statements.'
    }
    $nativeEntry = [scriptblock]::Create(($policyStatements[0].Extent.Text, $policyStatements[1].Extent.Text, $plainPath[0].Extent.Text, $buildText.Substring($tailStart)) -join [Environment]::NewLine)
    $invocations = [Collections.Generic.List[object]]::new()
    $fixtureCargo = {
        $invocations.Add([pscustomobject]@{ Channel = $env:RUSTUP_TOOLCHAIN; TargetDirectory = $env:CARGO_TARGET_DIR; Arguments = @($args) })
        $global:LASTEXITCODE = if ($fixtureMode -eq 'failure') { 1 } else { 0 }
        if ($fixtureMode -eq 'success' -and $args[0] -eq 'rustc') {
            $source = Join-Path $env:CARGO_TARGET_DIR "$Target/release/markdown_ffi.lib"
            [IO.Directory]::CreateDirectory((Split-Path -Parent $source)) | Out-Null
            [IO.File]::WriteAllBytes($source, [Text.Encoding]::ASCII.GetBytes('inert Rust static library'))
        }
    }
    function Get-Command {
        param([string] $Name, [string] $ErrorAction)
        if ($Name -ne 'cargo.exe') { throw 'Unexpected command discovery in Rust test fixture.' }
        [pscustomobject]@{ Source = $fixtureCargo }
    }
    $priorToolchain = $env:RUSTUP_TOOLCHAIN
    $priorTarget = $env:CARGO_TARGET_DIR
    try {
        foreach ($entry in @('test', 'native')) {
            foreach ($fixtureMode in @('success', 'failure')) {
                $env:RUSTUP_TOOLCHAIN = 'ambient-contract-override'
                $env:CARGO_TARGET_DIR = 'ambient-contract-target'
                $before = $invocations.Count
                $failure = $null
                $TargetDirectory = Join-Path $policyRoot ($entry + '-' + $fixtureMode)
                try {
                    if ($entry -eq 'test') { & $testEntry -Layer Svg -TargetDirectory ('FileSystem::' + $TargetDirectory) | Out-Null }
                    else {
                        $moduleRoot = $policyRoot
                        $Target = 'x86_64-pc-windows-msvc'
                        $Diagnostics = 'false'
                        $StagedLibrary = Join-Path $TargetDirectory 'staged/markdown_ffi.lib'
                        $NativeOutput = Join-Path $TargetDirectory 'Notepads.Markdown.dll'
                        $cargoPath = $fixtureCargo
                        & $nativeEntry | Out-Null
                    }
                } catch { $failure = $_ }
                if (($fixtureMode -eq 'failure') -ne [bool]$failure -or $invocations.Count -ne $before + 1 -or
                    $invocations[$before].Channel -cne '9.8.7' -or
                    [IO.Path]::GetFullPath($invocations[$before].TargetDirectory) -cne [IO.Path]::GetFullPath($TargetDirectory) -or
                    $env:RUSTUP_TOOLCHAIN -cne 'ambient-contract-override' -or $env:CARGO_TARGET_DIR -cne 'ambient-contract-target') {
                    throw "Rust entry did not pin/restore its checked-in channel and Cargo directory: $entry/$fixtureMode/$failure"
                }
                $checks.Add('Actual Rust entry pins the policy channel and restores inherited overrides: ' + $entry + '/' + $fixtureMode)
            }
        }

        # Exercise actual Test-Rust.ps1 inherited CARGO_TARGET_DIR admission and restore
        # under divergent PowerShell and process working directories.
        $cargoEnvLocation = Join-Path $policyRoot 'cargo-env-ps-location'
        $cargoEnvProcess = Join-Path $policyRoot 'cargo-env-process-cwd'
        $cargoEnvCanonical = Join-Path $policyRoot 'cargo-env-canonical'
        foreach ($cargoDir in @($cargoEnvLocation, $cargoEnvProcess)) { [void][IO.Directory]::CreateDirectory($cargoDir) }
        $cargoEnvProcDriveRoot = [IO.Path]::GetPathRoot($cargoEnvProcess)
        $cargoEnvProcDriveLetter = $cargoEnvProcDriveRoot.Substring(0, 1)
        $cargoEnvOldLoc = Get-Location
        $cargoEnvOldProc = [Environment]::CurrentDirectory
        try {
            Set-Location -LiteralPath ('FileSystem::' + $cargoEnvLocation)
            [Environment]::CurrentDirectory = $cargoEnvProcess
            $fixtureMode = 'success'
            foreach ($cargoCase in @(
                @{ Name = 'relative'; Input = 'env-rel-target'; Expected = [IO.Path]::Combine($cargoEnvProcess, 'env-rel-target') },
                @{ Name = 'root-relative'; Input = '\env-root-target'; Expected = ($cargoEnvProcDriveRoot + 'env-root-target') },
                @{ Name = 'drive-relative'; Input = ($cargoEnvProcDriveLetter + ':env-drive-target'); Expected = [IO.Path]::Combine($cargoEnvProcess, 'env-drive-target') },
                @{ Name = 'extended-dos'; Input = ('\\?\' + $cargoEnvCanonical); Expected = $cargoEnvCanonical }
            )) {
                $env:RUSTUP_TOOLCHAIN = 'ambient-contract-override'
                $env:CARGO_TARGET_DIR = $cargoCase.Input
                $before = $invocations.Count
                & $testEntry -Layer Svg | Out-Null
                if ($invocations.Count -ne $before + 1 -or
                    $invocations[$before].TargetDirectory -cne $cargoCase.Expected -or
                    $env:CARGO_TARGET_DIR -cne $cargoCase.Input -or
                    $env:RUSTUP_TOOLCHAIN -cne 'ambient-contract-override') {
                    throw "Test-Rust inherited CARGO_TARGET_DIR ($($cargoCase.Name)) lost native process semantics or failed to restore env."
                }
                $checks.Add('Actual Test-Rust resolves and restores inherited native CARGO_TARGET_DIR: ' + $cargoCase.Name)
            }
            foreach ($badCargoEnv in @('//?/C:/foo/../bar', '//?/C:/target', '   ')) {
                $env:CARGO_TARGET_DIR = $badCargoEnv
                $before = $invocations.Count
                $badCargoErr = $null
                try { & $testEntry -Layer Svg | Out-Null } catch { $badCargoErr = $_ }
                if (!$badCargoErr -or $badCargoErr.Exception.Message -notlike '*CARGO_TARGET_DIR requires a native filesystem path*' -or
                    $invocations.Count -ne $before -or $env:CARGO_TARGET_DIR -cne $badCargoEnv) {
                    throw "Test-Rust failed to reject invalid CARGO_TARGET_DIR before Cargo invocation: [$badCargoEnv]"
                }
                $checks.Add('Actual Test-Rust rejects malformed/whitespace CARGO_TARGET_DIR before Cargo: ' + $badCargoEnv)
            }
            $env:CARGO_TARGET_DIR = '//?/C:/foo/../bar'
            $before = $invocations.Count
            $explicitOverrideTarget = Join-Path $policyRoot 'explicit-override-target'
            & $testEntry -Layer Svg -TargetDirectory ('FileSystem::' + $explicitOverrideTarget) | Out-Null
            if ($invocations.Count -ne $before + 1 -or
                $invocations[$before].TargetDirectory -cne $explicitOverrideTarget -or
                $env:CARGO_TARGET_DIR -cne '//?/C:/foo/../bar') {
                throw 'Test-Rust explicit -TargetDirectory did not override and restore ambient CARGO_TARGET_DIR.'
            }
            $checks.Add('Actual Test-Rust explicit -TargetDirectory overrides invalid ambient CARGO_TARGET_DIR and restores it')
        }
        finally {
            Set-Location -LiteralPath $cargoEnvOldLoc.Path
            [Environment]::CurrentDirectory = $cargoEnvOldProc
        }
    } finally { $env:RUSTUP_TOOLCHAIN = $priorToolchain; $env:CARGO_TARGET_DIR = $priorTarget }
}
& {
    $clipboardSource = [IO.File]::ReadAllText((Join-Path $repo 'scripts/MarkdownClipboardLease.cs'))
    if ($clipboardSource -notmatch '(?s)public MarkdownClipboardLease\([^{}]*\)\s*\{[^{}]*RequireAtomHeadroom\(\);[^{}]*CreateWindowEx\(' -or
        $clipboardSource -notmatch '(?s)private void WriteText\([^{}]*\)\s*\{[^{}]*RequireAtomHeadroom\(\);\s*Open\(\);') {
        throw 'Check atom headroom before acquiring the clipboard lease and before writing each copy canary.'
    }
    # Exercise the actual guard with a simulated table. No Windows atoms or clipboard writes.
    if (!('MarkdownAtomGuardFixture' -as [type])) {
        $guard = [regex]::Match($clipboardSource, '(?ms)^    private static void RequireAtomHeadroom\(\).*?^    \}')
        if (!$guard.Success) { throw 'Clipboard atom preflight is missing.' }
        Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
public static class MarkdownAtomGuardFixture {
    private static int used;
    private static int probes, releases;
    private static int GlobalGetAtomName(ushort id, StringBuilder name, int size) { return id >= 65536 - used ? 1 : 0; }
    private static ushort GlobalAddAtom(string name) { probes++; return 1; }
    private static void GlobalDeleteAtom(ushort atom) { if (atom == 1) releases++; }
    $($guard.Value)
    public static bool Check(int count, bool shouldPass) {
        used = count;
        probes = releases = 0;
        try { RequireAtomHeadroom(); }
        catch (InvalidOperationException) { return !shouldPass && probes == 0 && releases == 0; }
        return shouldPass && probes == 1 && releases == 1;
    }
}
"@
    }
    if (![MarkdownAtomGuardFixture]::Check(15359, $true) -or ![MarkdownAtomGuardFixture]::Check(15360, $false) -or
        ![MarkdownAtomGuardFixture]::Check(16320, $false)) {
        throw 'Physical clipboard preflight must reject a nearly full table even if a single allocation would succeed.'
    }
    $checks.Add('Physical clipboard rejects low global atom headroom before probing or writing')
    $declaration = [regex]::Match($clipboardSource, '(?m)^\s*public void RestoreAfterTestCopy\([^\r\n]+\)')
    if (!$declaration.Success) { throw 'Clipboard recovery API declaration is missing.' }
    # Compile only the actual declaration into a C# 5 facade. PS5's Add-Type
    # compiler cannot consume the physical driver's newer C# implementation.
    if (!('MarkdownClipboardRecoveryApiFixture' -as [type])) {
        $api = 'public sealed class MarkdownClipboardRecoveryApiFixture { ' + $declaration.Value.Trim() + ' {} }'
        Add-Type -TypeDefinition $api
    }
    $parameters = [MarkdownClipboardRecoveryApiFixture].GetMethod('RestoreAfterTestCopy').GetParameters()
    if ($parameters.Count -ne 3 -or $parameters[1].ParameterType -ne [uint32] -or $parameters[2].ParameterType -ne [bool]) {
        throw 'Clipboard recovery must accept the retained isolated process ID and liveness without a Process type conversion.'
    }
    $clipboardTokens = $null
    $clipboardErrors = $null
    $clipboardAst = [Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $repo 'scripts/Test-Markdown.ps1'), [ref]$clipboardTokens, [ref]$clipboardErrors)
    $copyCleanup = @($clipboardAst.FindAll({ param($node)
        $node -is [Management.Automation.Language.IfStatementAst] -and
            $node.Extent.Text.StartsWith('if ($copyAttempted)', [StringComparison]::Ordinal)
    }, $false))
    if ($clipboardErrors.Count -or $copyCleanup.Count -ne 1) { throw 'Expected one physical Markdown copy cleanup branch.' }
    $clipboard = [pscustomobject]@{ Receipt = $null }
    $clipboard | Add-Member -MemberType ScriptMethod -Name RestoreAfterTestCopy -Value {
        param([string] $Text, [uint32] $ProcessId, [bool] $Alive)
        $this.Receipt = [pscustomobject]@{ Text = $Text; ProcessId = $ProcessId; Alive = $Alive }
    }
    $copyAttempted = $true
    $ownedClipboardText = 'inert verified test text'
    $session = @{ ProcessIdentity = @{ Process = [pscustomobject]@{ Id = [uint32]42; HasExited = $false } } }
    & ([scriptblock]::Create($copyCleanup[0].Extent.Text))
    if ($clipboard.Receipt.Text -cne $ownedClipboardText -or $clipboard.Receipt.ProcessId -ne 42 -or !$clipboard.Receipt.Alive) {
        throw 'The physical Markdown failure cleanup changed its retained process arguments.'
    }
    $checks.Add('Actual physical Markdown failure cleanup binds the clipboard API without touching the clipboard')

    # Run the driver's paste and timeout paths with an external clipboard change,
    # no real target and no desktop input.
    foreach ($name in @('Send-Key', 'Wait-State')) {
        $functionAst = $clipboardAst.Find({ param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
        }, $false)
        . ([scriptblock]::Create($functionAst.Extent.Text))
    }
    $clipboard | Add-Member -MemberType ScriptMethod -Name MatchesText -Value {
        param($expected)
        return $this.Receipt.Text -ceq $expected
    }
    function Invoke-EditorTestCommand($session, $command) { $session.Expected = $command }
    function Require-Target($target) { $clipboard.Receipt.Text = 'external replacement' }
    $session.Root = $root
    $session.ProcessId = 0
    foreach ($key in @(0x43, 0x58, 0x56)) {
        $clipboard.Receipt.Text = $ownedClipboardText
        try {
            Send-Key $null $key $true
            throw 'A changed clipboard reached key dispatch.'
        }
        catch { if ($_.Exception.Message -cne 'The clipboard changed before the test shortcut.') { throw } }
    }
    $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($ownedClipboardText))
    if ($session.Expected -cne "markdown-expect-paste|$encoded") { throw 'The app must check the same expected paste text.' }
    $TimeoutSeconds = 0
    function State { @{ markdownStatus = 'Updating'; markdownSource64 = 'source-secret'; markdownPreview64 = 'preview-secret'; text64 = 'editor-secret' } }
    try { Wait-State { $false } 'simulated timeout' }
    catch { if ($_.Exception.Message -cne 'simulated timeout') { throw } }
    $failure = [IO.File]::ReadAllText((Join-Path $root 'markdown-state-failure.json'))
    if ($failure -match 'secret' -or $failure -notmatch 'Updating') { throw 'Timeout evidence must retain status without document text.' }
    $checks.Add('Physical Markdown copy, cut and paste recheck the clipboard and timeout evidence excludes document text')
}

# Read the exact policy helper against different PowerShell/process cwd trees.
& {
    $policyFixture = [IO.Path]::Combine($root, 'provider-policy')
    $locationRoot = [IO.Path]::Combine($policyFixture, 'location')
    $processRoot = [IO.Path]::Combine($policyFixture, 'process')
    foreach ($directory in @($locationRoot, $processRoot)) { [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($directory, 'module')) }
    [IO.File]::WriteAllText([IO.Path]::Combine($locationRoot, 'module/rust-toolchain.toml'), 'channel = "1.2.3"')
    [IO.File]::WriteAllText([IO.Path]::Combine($processRoot, 'module/rust-toolchain.toml'), 'channel = "9.8.7"')
    $oldLocation = Get-Location
    $oldProcess = [Environment]::CurrentDirectory
    $drive = 'RustPolicyFixture' + [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $created = $false
    try {
        Set-Location -LiteralPath ('FileSystem::' + $locationRoot)
        [Environment]::CurrentDirectory = $processRoot
        New-PSDrive -Name $drive -PSProvider FileSystem -Root $locationRoot -Scope Local | Out-Null
        $created = $true
        Set-Location -LiteralPath ($drive + ':\')
        # Keep only this fixture-owned drive's root cache relative to its root.
        (Get-PSDrive -Name $drive).CurrentLocation = ''
        if ((Read-MarkdownRustPolicy 'module').Channel -cne '1.2.3') { throw 'An ordinary bracketed cwd produced an escaped native policy filename.' }
        $checks.Add('Rust policy retains ordinary bracketed cwd relative filesystem semantics in this engine')
        Set-Location -LiteralPath ('FileSystem::' + $locationRoot)
        (Get-PSDrive -Name $drive).CurrentLocation = ''
        foreach ($inputPath in @('module', 'FileSystem::module', 'FileSystem::.\module', 'Microsoft.PowerShell.Core\FileSystem::module', ('FileSystem::' + $drive + ':module'), ('FileSystem::' + [IO.Path]::Combine($locationRoot, 'module')), ($drive + ':\module'))) {
            if ((Read-MarkdownRustPolicy $inputPath).Channel -cne '1.2.3') { throw 'Rust policy read a process-cwd or different-provider baseline.' }
            $checks.Add('Actual Rust policy reads the PowerShell-selected relative/provider/PSDrive native file: ' + $inputPath)
        }
        $literalTickRoot = [IO.Path]::Combine($locationRoot, 'tick`[1]')
        $unescapedTickRoot = [IO.Path]::Combine($locationRoot, 'tick[1]')
        foreach ($directory in @($literalTickRoot, $unescapedTickRoot)) { [void][IO.Directory]::CreateDirectory($directory) }
        [IO.File]::WriteAllText([IO.Path]::Combine($literalTickRoot, 'rust-toolchain.toml'), 'channel = "2.3.4"')
        [IO.File]::WriteAllText([IO.Path]::Combine($unescapedTickRoot, 'rust-toolchain.toml'), 'channel = "9.8.7"')
        if ((Read-MarkdownRustPolicy ('FileSystem::' + $literalTickRoot)).Channel -cne '2.3.4') { throw 'A literal backtick was treated as a wildcard escape and read another policy.' }
        $checks.Add('Rust policy preserves a real literal-backtick directory independently of its unescaped sibling')
        $policyFunction = (Get-Command Read-MarkdownRustPolicy).ScriptBlock.Ast
        $admissionStatements = @()
        foreach ($statement in $policyFunction.Body.EndBlock.Statements) {
            if ($statement -is [Management.Automation.Language.AssignmentStatementAst] -and $statement.Left -is [Management.Automation.Language.VariableExpressionAst] -and $statement.Left.VariablePath.UserPath -ceq 'text') { break }
            $admissionStatements += $statement.Extent.Text
        }
        $admitHome = [scriptblock]::Create('param([string] $ModuleRoot)' + [Environment]::NewLine + ($admissionStatements -join [Environment]::NewLine) + [Environment]::NewLine + '$nativeRoot')
        $policyHomePath = & $admitHome '~'
        if ([IO.Path]::GetFullPath($policyHomePath) -ine [IO.Path]::GetFullPath((Get-PSProvider FileSystem).Home)) { throw 'Native directory admission changed provider Home expansion.' }
        $checks.Add('Actual Rust directory admission preserves provider Home without reading or writing Home files')
        $failure = $null
        try { Read-MarkdownRustPolicy 'Env:\TEMP' | Out-Null } catch { $failure = $_ }
        if (!$failure -or $failure.Exception.Message -notlike '*requires a filesystem*') { throw 'Rust policy accepted a non-filesystem ModuleRoot.' }
        $checks.Add('Rust policy rejects other providers before native IO')
        $nativeModule = [IO.Path]::Combine($locationRoot, 'module')
        $shadow = [IO.Path]::Combine($policyFixture, 'shadow')
        [void][IO.Directory]::CreateDirectory($shadow)
        & {
            New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local | Out-Null
            try {
                # Execute the exact initializer prefix through policy admission;
                # stop before any rustup discovery/install/native command.
                $initializePath = Join-Path $repo 'scripts/Initialize-RustToolchain.ps1'
                $initializeText = [IO.File]::ReadAllText($initializePath)
                $initializeAst = [Management.Automation.Language.Parser]::ParseInput($initializeText, [ref]$null, [ref]$null)
                $policyRead = @($initializeAst.FindAll({ param($node) $node -is [Management.Automation.Language.AssignmentStatementAst] -and
                    $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and $node.Left.VariablePath.UserPath -ceq 'rustPolicy' }, $false))
                if ($policyRead.Count -ne 1) { throw 'Missing actual initializer policy prefix.' }
                $entryRoot = [IO.Path]::Combine($policyFixture, 'initializer-repository')
                $entryScripts = [IO.Path]::Combine($entryRoot, 'scripts')
                $entryModule = [IO.Path]::Combine($entryRoot, 'src/Notepads.Markdown')
                foreach ($directory in @($entryScripts, [IO.Path]::Combine($entryModule, 'scripts'), [IO.Path]::Combine($shadow, 'module'))) { [void][IO.Directory]::CreateDirectory($directory) }
                [IO.File]::Copy((Join-Path $repo 'src/Notepads.Markdown/scripts/RustToolchain.ps1'), [IO.Path]::Combine($entryModule, 'scripts/RustToolchain.ps1'))
                [IO.File]::Copy((Join-Path $repo 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1'), [IO.Path]::Combine($entryModule, 'scripts/FileSystemPaths.ps1'))
                [IO.File]::WriteAllText([IO.Path]::Combine($entryModule, 'rust-toolchain.toml'), 'channel = "1.2.3"')
                [IO.File]::WriteAllText([IO.Path]::Combine($shadow, 'module/rust-toolchain.toml'), 'channel = "9.8.7"')
                $entryPath = [IO.Path]::Combine($entryScripts, 'Initialize-RustPolicy-Prefix.ps1')
                [IO.File]::WriteAllText($entryPath, $initializeText.Substring(0, $policyRead[0].Extent.EndOffset) + [Environment]::NewLine + '$rustPolicy.Channel')
                if ((& $entryPath) -cne '1.2.3') { throw 'The initializer native default was mapped through shadow C.' }
                $checks.Add('Actual initializer default policy remains physical under a shadow native drive')
                if ((& $entryPath -ModuleRoot 'C:\module') -cne '9.8.7') { throw 'An explicit user policy path lost its PSDrive mapping.' }
                $checks.Add('Actual initializer explicit user ModuleRoot retains its single PSDrive mapping')
                if ((& $entryPath -ModuleRoot ('FileSystem::' + $entryModule)) -cne '1.2.3') { throw 'An explicit native initializer policy was remapped.' }
                $checks.Add('Actual initializer explicit provider-native ModuleRoot remains native')
                foreach ($relative in @('src/Notepads.Markdown/scripts/Build-Rust.ps1', 'src/Notepads.Markdown/scripts/Test-Rust.ps1')) {
                    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $relative), [ref]$null, [ref]$null)
                    $assignment = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and
                        $n.Left -is [Management.Automation.Language.VariableExpressionAst] -and $n.Left.VariablePath.UserPath -ceq 'rustPolicy' }, $false))
                    if ($assignment.Count -ne 1) { throw 'Missing actual native-producer Rust policy admission.' }
                    $moduleRoot = $nativeModule
                    . ([scriptblock]::Create($assignment[0].Extent.Text))
                    if ($rustPolicy.Channel -cne '1.2.3') { throw 'A known native Markdown producer was mapped through C again.' }
                    $checks.Add('Actual known-native Rust policy caller bypasses a shadow drive once: ' + $relative)
                    $move = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -ceq 'Push-Location' }, $false))
                    if ($move.Count -ne 1) { throw 'Missing unique actual native Rust location boundary.' }
                    $moved = $false
                    try {
                        . ([scriptblock]::Create($move[0].Extent.Text))
                        $moved = $true
                        if ([IO.Path]::GetFullPath((Get-Location).ProviderPath) -ine [IO.Path]::GetFullPath($nativeModule)) { throw 'A native Rust working location was expanded or mapped through the shadow drive.' }
                        $checks.Add('Actual Rust location command selects the exact bracketed physical module under shadow C: ' + $relative)
                    }
                    finally { if ($moved) { Pop-Location } }
                }
            }
            finally { Remove-PSDrive -Name C -Scope Local -Force }
        }
    }
    finally {
        if ($created) { Remove-PSDrive -Name $drive -Scope Local -Force }
        Set-Location -LiteralPath $oldLocation.Path
        [Environment]::CurrentDirectory = $oldProcess
    }
}
$checks | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'checks.json')) -Encoding utf8
Write-Output "PASS: Markdown build shell contracts ($($checks.Count) checks); private evidence: $root"
