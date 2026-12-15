# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Builds the released V1 source and current V2 test host, then updates a unique
# development registration in place. This is not a signed MSIX/Store update test.
#requires -Version 7.4
param(
    [Parameter(Mandatory)][string] $V1SourceRoot,
    [ValidateSet('x64', 'ARM64')][string] $Platform = 'ARM64',
    [string] $ResumeRoot = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'DevBuildTools.ps1')
. (Join-Path $PSScriptRoot 'TestBuildIdentity.ps1')
. (Join-Path $PSScriptRoot 'IsolatedTestPackage.ps1')
$V1SourceRoot = Resolve-DevFileSystemPath $V1SourceRoot
if ($ResumeRoot) { $ResumeRoot = Resolve-DevFileSystemPath $ResumeRoot }
$repo = Split-Path $PSScriptRoot -Parent
$v1Commit = '39a2159ca24d2c04889b651c41889c72a7a9db43'
$resolved = & git -C $V1SourceRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $resolved -cne $v1Commit) { throw 'Supply the fetched v1.5.6.0 checkout.' }
if (& git -C $V1SourceRoot status --porcelain --untracked-files=no) { throw 'The V1 source checkout must be unchanged.' }
if (![Environment]::UserInteractive) { throw 'Upgrade tests require an interactive Windows session.' }
$runId = [Guid]::NewGuid().ToString('N')
$root = Join-Path $repo "artifacts/v1-upgrade/$runId"
if ($ResumeRoot) {
    $root = [IO.Path]::GetFullPath($ResumeRoot).TrimEnd('\', '/')
    if (!$root.StartsWith([IO.Path]::GetFullPath((Join-Path $repo 'artifacts/v1-upgrade/')), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'ResumeRoot must be an existing upgrade evidence directory in this checkout.'
    }
    $runId = (Get-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'run.json')) -Raw | ConvertFrom-Json).RunId
    $parsedRun = [Guid]::Empty
    if (![Guid]::TryParseExact($runId, 'N', [ref]$parsedRun) -or $parsedRun -eq [Guid]::Empty) { throw 'Invalid upgrade run receipt.' }
    $history = Join-Path $root ('attempt-history/' + [Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $history)
    Get-ChildItem -LiteralPath ('FileSystem::' + $root) -File | Where-Object Extension -in '.json', '.log', '.txt' |
        Copy-Item -Destination ('FileSystem::' + $history)
    if (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $root 'data-after'))) {
        Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $root 'data-after')) -Destination ('FileSystem::' + (Join-Path $history 'data-after')) -Recurse -Force
    }
}
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $root) -Force
$name = 'Notepads.Upgrade.Tests.' + $runId.Substring(0, 16)
if (Get-AppxPackage -Name $name) { throw 'This unique upgrade identity already exists; no registration was replaced.' }
$attemptId = [Guid]::NewGuid().ToString('N')
$report = [ordered]@{ RunId = $runId; Attempt = $attemptId; V1Commit = $resolved; V2Commit = (& git -C $repo rev-parse HEAD); V1Platform = 'x64'; Platform = $Platform;
    Mode = 'DevelopmentRegistrationUpdate'; Status = 'RUNNING'; Phases = @(); Error = $null; CleanupErrors = @();
    DriverSha256 = (Get-FileHash -LiteralPath ('FileSystem::' + $PSCommandPath)).Hash;
    V1HostSha256 = (Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $repo 'tests/IntegrationTests/Support/V1UpgradeHost.cs'))).Hash }
$report | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'run.json'))
$processes = [Collections.Generic.List[object]]::new()
$installed = $null
$driver = $null
$failure = $null
$msbuildRoot = & (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe') -latest -products '*' -property installationPath
$msbuild = Join-Path $msbuildRoot 'MSBuild/Current/Bin/MSBuild.exe'
$nativeMSBuild = Join-Path $msbuildRoot 'MSBuild/Current/Bin/arm64/MSBuild.exe'
if (Test-Path -LiteralPath ('FileSystem::' + $nativeMSBuild)) { $nativeMSBuildForV2 = $nativeMSBuild } else { $nativeMSBuildForV2 = $msbuild }

function Build-Step([string] $Label, [string] $Executable, [string[]] $Arguments) {
    $log = Join-Path $root ($Label + '.log')
    Write-Host "$Label`: $log"
    & $Executable @Arguments *>&1 | Out-File -LiteralPath ('FileSystem::' + $log)
    if ($LASTEXITCODE -ne 0) { Get-Content -LiteralPath ('FileSystem::' + $log) -Tail 30; throw "$Label failed: $LASTEXITCODE" }
}

function Rewrite-Source([string] $Path, [string] $From, [string] $To) {
    $text = [IO.File]::ReadAllText($Path)
    if (!$text.Contains($From)) { throw "Pinned V1 instrumentation anchor changed: $Path" }
    [IO.File]::WriteAllText($Path, $text.Replace($From, $To), [Text.UTF8Encoding]::new($false))
}

function Set-InnerAlias([string] $Path, [string] $Alias) {
    $original = [IO.File]::ReadAllText($Path)
    $text = [regex]::Replace($original, '(?m)^[ \t]*using ' + [regex]::Escape($Alias) + ';\r?\n', '')
    $pattern = [regex]::new('namespace\s+Notepads(?:\.[A-Za-z0-9_]+)*\s*\{')
    $text = $pattern.Replace($text, { param($match) $match.Value + "`r`n    using $Alias;" }, 1)
    if ($text -cne $original) { [IO.File]::WriteAllText($Path, $text, [Text.UTF8Encoding]::new($false)) }
}

function Export-Recipe([string] $RecipePath, [string] $Destination, [string] $Version) {
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $Destination) -Force
    [xml]$recipe = Get-Content -LiteralPath ('FileSystem::' + $RecipePath) -Raw
    foreach ($entry in $recipe.SelectNodes("//*[local-name()='PackagePath']/..")) {
        $relative = [string]$entry.PackagePath
        $source = [regex]::Replace($entry.GetAttribute('Include'), '%([0-9A-Fa-f]{2})', { param($m) [char][Convert]::ToInt32($m.Groups[1].Value, 16) })
        if (!$source -or !$relative) { throw 'Invalid package recipe entry.' }
        $target = [IO.Path]::GetFullPath((Join-Path $Destination $relative))
        if (!$target.StartsWith([IO.Path]::GetFullPath($Destination).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Recipe destination escaped its staging root.' }
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + (Split-Path $target -Parent)) -Force
        if (Test-Path -LiteralPath ('FileSystem::' + $target)) {
            if ((Get-FileHash -LiteralPath ('FileSystem::' + $target)).Hash -ne (Get-FileHash -LiteralPath ('FileSystem::' + $source)).Hash) { throw "Conflicting recipe payload: $relative" }
        }
        else { Copy-Item -LiteralPath ('FileSystem::' + $source) -Destination ('FileSystem::' + $target) }
    }
    $manifestPath = Join-Path $Destination 'AppxManifest.xml'
    [xml]$manifest = Get-Content -LiteralPath ('FileSystem::' + $manifestPath) -Raw
    $manifest.Package.Identity.SetAttribute('Name', $name)
    $manifest.Package.Identity.SetAttribute('Version', $Version)
    foreach ($node in @($manifest.SelectNodes("//*[local-name()='PhoneIdentity' or local-name()='Extensions']"))) {
        $null = $node.ParentNode.RemoveChild($node)
    }
    $manifest.Save($manifestPath)
    $sdkHost = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64' } else { 'x64' }
    $makepri = Join-Path ${env:ProgramFiles(x86)} "Windows Kits/10/bin/10.0.26100.0/$sdkHost/makepri.exe"
    $dump = Join-Path $root ("pri-identity-$Version.xml")
    & $makepri dump /if (Join-Path $Destination 'resources.pri') /of $dump /o *>&1 |
        Out-File -LiteralPath ('FileSystem::' + (Join-Path $root "pri-identity-$Version.log"))
    if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the upgrade package resource identity.' }
    [xml]$pri = Get-Content -LiteralPath ('FileSystem::' + $dump) -Raw
    if ($pri.SelectSingleNode('//ResourceMap[@primary="true"]').GetAttribute('name') -ne $name) {
        throw 'Upgrade resources were compiled for another package identity.'
    }
    return $manifestPath
}

function Wait-File([string] $Path, [object] $Process, [int] $Seconds = 180) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath ('FileSystem::' + $Path))) {
        $producerFailure = Join-Path (Split-Path $Path -Parent) 'v1-upgrade.failed'
        if ([IO.Path]::GetFileName($Path) -eq 'v1-upgrade.ready' -and (Test-Path -LiteralPath ('FileSystem::' + $producerFailure))) {
            # CreateFileAsync exposes the failure file before its text is done.
            if (!$Process.WaitForExit(5000)) { throw 'V1 producer published a failure but failed to exit cleanly.' }
            throw (Get-Content -LiteralPath ('FileSystem::' + $producerFailure) -Raw)
        }
        if ($Process.HasExited) {
            # Publication can finish between the first path check and exit.
            if ([IO.Path]::GetFileName($Path) -eq 'v1-upgrade.ready' -and (Test-Path -LiteralPath ('FileSystem::' + $producerFailure))) {
                throw (Get-Content -LiteralPath ('FileSystem::' + $producerFailure) -Raw)
            }
            if (Test-Path -LiteralPath ('FileSystem::' + $Path)) { break }
            throw "Owned process exited before publishing $Path"
        }
        if ($watch.Elapsed.TotalSeconds -gt $Seconds) { throw "Timed out waiting for $Path" }
        Start-Sleep -Milliseconds 100
    }
}

function Start-Owned([string] $Argument, [string] $RunRoot) {
    $registered = Get-AppxPackage -Name $name
    if (!$registered -or $registered.PackageFullName -ne $installed.PackageFullName -or $registered.InstallLocation -ne $installed.InstallLocation) {
        throw 'The owned upgrade registration changed.'
    }
    $id = [V1UpgradeActivation]::Launch($installed.PackageFamilyName + '!App', "--test-run $runId $Argument")
    $process = [IsolatedTestProcess]::new($id)
    $processes.Add($process)
    [xml]$manifest = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $installed.InstallLocation 'AppxManifest.xml')) -Raw
    $expectedExecutable = Join-Path $installed.InstallLocation $manifest.Package.Applications.Application.Executable
    if ($process.Path -ne $expectedExecutable) { throw 'Activation returned an unexpected executable.' }
    if ($Argument -ne '--v1-upgrade-seed') {
        [IO.File]::WriteAllText((Join-Path $RunRoot "retained-process-$id.txt"),
            $process.StartTime.ToUniversalTime().Ticks.ToString([Globalization.CultureInfo]::InvariantCulture))
    }
    return $process
}

try {
    $source = Join-Path $root 'source-v1'
    if (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $source 'UpgradeFixture.targets')))) {
        # Preserve any interrupted owned export before retrying into an empty
        # directory. Never overwrite partially instrumented source on resume.
        if ([IO.Directory]::Exists($source)) {
            $partial = [IO.Path]::GetFullPath((Join-Path $root ('source-v1-incomplete-' + [Guid]::NewGuid().ToString('N'))))
            $fullSource = [IO.Path]::GetFullPath($source)
            $fullRoot = [IO.Path]::GetFullPath($root).TrimEnd('\', '/')
            if (![IO.Path]::GetDirectoryName($fullSource).Equals($fullRoot, [StringComparison]::OrdinalIgnoreCase) -or
                ![IO.Path]::GetDirectoryName($partial).Equals($fullRoot, [StringComparison]::OrdinalIgnoreCase) -or
                ((Get-Item -LiteralPath ('FileSystem::' + $fullSource) -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Incomplete V1 source is not an ordinary owned staging directory.'
            }
            [IO.Directory]::Move($fullSource, $partial)
            $report['IncompleteSourceBackup'] = $partial
        }
        $archive = Join-Path $root 'v1-source.zip'
        & git -C $V1SourceRoot archive --format=zip "--output=$archive" $resolved
        if ($LASTEXITCODE -ne 0) { throw 'Could not export pinned V1 source.' }
        Expand-DevArchive $archive $source
        $app = Join-Path $source 'src/Notepads'
        Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'tests/IntegrationTests/Support/V1UpgradeHost.cs')) -Destination ('FileSystem::' + (Join-Path $app 'UpgradeFixture.cs'))
        foreach ($relative in @('Utilities/SessionUtility.cs', 'Utilities/FileSystemUtility.cs')) {
            $path = Join-Path $app $relative
            Rewrite-Source $path 'namespace Notepads' "using ApplicationData = Notepads.UpgradeData;`r`n`r`nnamespace Notepads"
        }
        foreach ($file in Get-ChildItem -LiteralPath ('FileSystem::' + $app) -Recurse -File -Filter '*.cs') {
            if ([IO.File]::ReadAllText($file.FullName).Contains('ApplicationSettingsStore.')) {
                Rewrite-Source $file.FullName 'namespace Notepads' "using ApplicationSettingsStore = Notepads.UpgradeSettings;`r`n`r`nnamespace Notepads"
            }
        }
        Rewrite-Source (Join-Path $app 'Program.cs') 'IActivatedEventArgs activatedArgs = AppInstance.GetActivatedEventArgs();' @'
IActivatedEventArgs activatedArgs = AppInstance.GetActivatedEventArgs();
            UpgradeData.Configure(activatedArgs);
            Windows.UI.Xaml.Application.Start(p => new App());
            return;
'@
        Rewrite-Source (Join-Path $app 'App.xaml.cs') 'await ActivateAsync(e);' 'await UpgradeFixture.RunAsync();'
        # Synthetic test events must not enter the production telemetry backend.
        [IO.File]::WriteAllText((Join-Path $app 'Services/AnalyticsService.cs'), @'
namespace Notepads.Services {
    public static class AnalyticsService {
        public static void TrackEvent(string name, System.Collections.Generic.IDictionary<string,string> properties = null) { }
        public static void TrackError(System.Exception error, System.Collections.Generic.IDictionary<string,string> properties = null) { }
    }
}
'@)
    }
    # Revalidate on every attempt, including an export with a completion marker
    # but a missing/truncated receipt. Publish only a fully verified receipt.
    $app = Join-Path $source 'src/Notepads'
    $productionSources = @(@('Core/SessionManager.cs', 'Core/SessionDataModels/NotepadsSessionData.cs', 'Core/SessionDataModels/TextEditorSessionData.cs',
        'Controls/TextEditor/TextEditorStateMetaData.cs', 'Utilities/EncodingUtility.cs', 'Utilities/LineEndingUtility.cs') | ForEach-Object {
        $original = (Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $V1SourceRoot ('src/Notepads/' + $_)))).Hash
        $staged = (Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $app $_))).Hash
        if ($original -ne $staged) { throw "V1 production compatibility source changed: $_" }
        [pscustomobject]@{ Path = $_; Sha256 = $original }
    })
    $sourceReceipt = Join-Path $root 'v1-production-sources.json'
    $pendingReceipt = $sourceReceipt + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($pendingReceipt, ($productionSources | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($pendingReceipt, $sourceReceipt, $true)
    if (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $source 'UpgradeFixture.targets')))) {
        [IO.File]::WriteAllText((Join-Path $source 'UpgradeFixture.targets'), '<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003"><ItemGroup><Compile Include="$(MSBuildProjectDirectory)\UpgradeFixture.cs" Condition="''$(MSBuildProjectName)'' == ''Notepads''" /></ItemGroup></Project>')
    }
    $hostSource = Join-Path $repo 'tests/IntegrationTests/Support/V1UpgradeHost.cs'
    $stagedHost = Join-Path $source 'src/Notepads/UpgradeFixture.cs'
    if ((Get-FileHash -LiteralPath ('FileSystem::' + $hostSource)).Hash -ne (Get-FileHash -LiteralPath ('FileSystem::' + $stagedHost)).Hash) {
        Copy-Item -LiteralPath ('FileSystem::' + $hostSource) -Destination ('FileSystem::' + $stagedHost) -Force
    }
    # V1 imports Windows.Storage/Toolkit inside its namespaces. Put aliases in
    # that same scope so the old inner namespace imports cannot shadow them.
    $app = Join-Path $source 'src/Notepads'
    foreach ($relative in @('Utilities/SessionUtility.cs', 'Utilities/FileSystemUtility.cs')) {
        Set-InnerAlias (Join-Path $app $relative) 'ApplicationData = Notepads.UpgradeData'
    }
    foreach ($file in Get-ChildItem -LiteralPath ('FileSystem::' + $app) -Recurse -File -Filter '*.cs') {
        if ([IO.File]::ReadAllText($file.FullName).Contains('ApplicationSettingsStore.')) {
            Set-InnerAlias $file.FullName 'ApplicationSettingsStore = Notepads.UpgradeSettings'
        }
    }
    $v1Project = Join-Path $source 'src/Notepads/Notepads.csproj'
    $v1SourceManifest = Join-Path $source 'src/Notepads/Package.appxmanifest'
    [xml]$v1Xml = Get-Content -LiteralPath ('FileSystem::' + $v1SourceManifest) -Raw
    if ($v1Xml.Package.Identity.Name -ne $name) {
        $v1Xml.Package.Identity.SetAttribute('Name', $name)
        $v1Xml.Save($v1SourceManifest)
    }
    $v1Options = @('/p:Configuration=Production', '/p:Platform=x64', '/p:TargetPlatformVersion=10.0.26100.0', '/p:AppxBundle=Never', '/p:ManagePackageVersionsCentrally=false',
        '/p:AppxPackageSigningEnabled=false', '/p:GenerateAppxPackageOnBuild=false', "/p:CustomAfterMicrosoftCommonTargets=$(Join-Path $source 'UpgradeFixture.targets')", '/nologo', '/v:minimal')
    Build-Step 'v1-restore' $msbuild (@((Join-Path $source 'src/Notepads.sln'), '/t:Restore') + $v1Options)
    Build-Step 'v1-build' $msbuild (@($v1Project, '/t:Build') + $v1Options)
    $before = Get-TestSourceHashes App
    $v2SourceManifest = Join-Path $root 'v2-source.appxmanifest'
    [xml]$v2Xml = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'tests/IntegrationTests/Package.appxmanifest')) -Raw
    $v2Xml.Package.Identity.SetAttribute('Name', $name)
    $v2Xml.Package.Identity.SetAttribute('Version', '2.0.0.0')
    $existingV2Xml = if (Test-Path -LiteralPath ('FileSystem::' + $v2SourceManifest)) { [xml](Get-Content -LiteralPath ('FileSystem::' + $v2SourceManifest) -Raw) } else { $null }
    if (!$existingV2Xml -or $existingV2Xml.OuterXml -cne $v2Xml.OuterXml) { $v2Xml.Save($v2SourceManifest) }
    $v2Targets = Join-Path $root 'UpgradeV2.targets'
    $escapedManifest = [Security.SecurityElement]::Escape($v2SourceManifest)
    $targetText = '<Project><Target Name="SelectUpgradeManifest" BeforeTargets="PrepareForBuild" Condition="''$(MSBuildProjectName)'' == ''IntegrationTests''"><ItemGroup><AppxManifest Remove="@(AppxManifest)" /><AppxManifest Include="' + $escapedManifest + '" /></ItemGroup></Target></Project>'
    if (!(Test-Path -LiteralPath ('FileSystem::' + $v2Targets)) -or [IO.File]::ReadAllText($v2Targets) -cne $targetText) {
        [IO.File]::WriteAllText($v2Targets, $targetText)
    }
    # Keep native packaging's longest notice paths below legacy Windows path limits.
    $v2BuildRoot = Join-Path $env:USERPROFILE ('.notepads-build/upgrade/' + $runId.Substring(0, 12) + '/' + $Platform)
    $report['V2BuildRoot'] = $v2BuildRoot
    $priorPath = $env:PATH
    try {
        $env:PATH = (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer') + ';' + $priorPath
        Build-Step 'v2-build' $nativeMSBuildForV2 @((Join-Path $repo 'tests/IntegrationTests/IntegrationTests.csproj'), '/restore', '/t:Publish',
            '/p:RestorePackagesConfig=true', '/p:Configuration=Release', "/p:Platform=$Platform", '/p:IntegrationHost=App',
            "/p:NotepadsUpgradeBuildRoot=$v2BuildRoot", "/p:CustomAfterMicrosoftCommonTargets=$v2Targets",
            '/p:AppxBundle=Never', '/p:AppxPackageSigningEnabled=false', "/p:SolutionDir=$(Join-Path $repo 'src')\", '/nologo', '/v:minimal')
    }
    finally { $env:PATH = $priorPath }
    $after = Get-TestSourceHashes App
    if (($before | ConvertTo-Json -Compress) -cne ($after | ConvertTo-Json -Compress)) { throw 'V2 sources changed during the upgrade build.' }
    $before | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'v2-source-hashes.json'))
    $layoutRoot = Join-Path $root ('layouts/' + $attemptId.Substring(0, 8))
    $v1Manifest = Export-Recipe (Join-Path $source 'src/Notepads/bin/x64/Production/Notepads.build.appxrecipe') (Join-Path $layoutRoot 'v1') '1.5.6.0'
    $v2Recipes = @(Get-ChildItem -LiteralPath ('FileSystem::' + (Join-Path $v2BuildRoot 'bin')) -Filter '*.build.appxrecipe' -Recurse)
    if ($v2Recipes.Count -ne 1) { throw 'Expected one fresh V2 App recipe.' }
    $v2Manifest = Export-Recipe $v2Recipes[0].FullName (Join-Path $layoutRoot 'v2') '2.0.0.0'
    if (!('V1UpgradeActivation' -as [type])) { Add-Type @'
using System;
using System.Runtime.InteropServices;
[ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IV1UpgradeActivation {
    [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.LPWStr)] string args, uint options, out uint pid);
}
public static class V1UpgradeActivation {
    public static uint Launch(string id, string args) {
        var manager = (IV1UpgradeActivation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("45ba127d-10a8-46ea-8ab7-56ea9078943c")));
        try { uint pid; Marshal.ThrowExceptionForHR(manager.ActivateApplication(id, args, 0, out pid)); return pid; }
        finally { Marshal.ReleaseComObject(manager); }
    }
}
'@ }
    Add-AppxPackage -Register $v1Manifest
    $installed = Get-AppxPackage -Name $name
    if (!$installed -or !$installed.IsDevelopmentMode -or $installed.InstallLocation -ne (Split-Path $v1Manifest -Parent)) { throw 'Unexpected V1 test registration.' }
    $family = $installed.PackageFamilyName
    $runRoot = Join-Path $env:LOCALAPPDATA "Packages/$family/LocalState/WorkspaceTests/$runId"
    $producer = Start-Owned '--v1-upgrade-seed' $runRoot
    Wait-File (Join-Path $runRoot 'v1-upgrade.ready') $producer
    [IO.File]::WriteAllText((Join-Path $runRoot 'v1-upgrade.exit'), $runId)
    if (!$producer.WaitForExit(30000)) { throw 'V1 producer did not exit naturally.' }
    $report['V1ExitCode'] = $producer.get_ExitCode()
    # UWP Application.Exit does not specify CLI success; this V1 host normally
    # returns 1. Reject crash/abnormal codes and any producer failure receipt.
    if ($report.V1ExitCode -notin @(0, 1) -or (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $runRoot 'v1-upgrade.failed')))) {
        throw 'V1 producer reported failure or exited abnormally after its checkpoint.'
    }
    Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $runRoot 'v1-upgrade.expected.json')) -Destination ('FileSystem::' + (Join-Path $root 'expected-v1.json'))
    $expectedRows = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $runRoot 'v1-upgrade.expected.json')) -Raw | ConvertFrom-Json
    $externalPath = ($expectedRows.Rows | Where-Object Name -eq 'utf16-be').FilePath
    if (![IO.Path]::GetFullPath($externalPath).StartsWith([IO.Path]::GetFullPath((Join-Path $runRoot 'V1Files')).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The externally modified fixture escaped its owned directory.'
    }
    [IO.File]::WriteAllText($externalPath, 'newer external disk content that V2 must preserve', [Text.UTF8Encoding]::new($false))
    $originals = @(Get-ChildItem -LiteralPath ('FileSystem::' + $runRoot) -Recurse -File | Where-Object { $_.Directory.Name -eq 'V1Files' -or $_.Directory.Name -like '*BackupFiles' -or $_.Name -like '*NotepadsSessionData.json' })
    $hashes = @{}
    foreach ($file in $originals) { $hashes.Add($file.FullName, (Get-FileHash -LiteralPath ('FileSystem::' + $file.FullName)).Hash) }
    $report['OriginalFileCount'] = $hashes.Count
    $hashes | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'original-v1-hashes.json'))
    # There is deliberately no Remove-AppxPackage between these registrations.
    Add-AppxPackage -Register $v2Manifest
    $installed = Get-AppxPackage -Name $name
    if ($installed.PackageFamilyName -ne $family -or $installed.Version -ne [version]'2.0.0.0' -or
        $installed.InstallLocation -ne (Split-Path $v2Manifest -Parent)) { throw 'V2 did not update the same test package family.' }
    foreach ($phase in @('--v1-upgrade-import', '--v1-upgrade-restart', '--v1-upgrade-restart', '--v1-upgrade-save')) {
        foreach ($leaf in @('results.txt', 'report.json')) {
            $path = Join-Path $runRoot $leaf
            if (Test-Path -LiteralPath ('FileSystem::' + $path)) { Remove-Item -LiteralPath ('FileSystem::' + $path) }
        }
        $process = Start-Owned $phase $runRoot
        Wait-File (Join-Path $runRoot 'results.txt') $process
        # The file can be visible while WriteAllText still owns the writer.
        if (!$process.WaitForExit(15000)) { throw "V2 phase failed to exit cleanly: $phase" }
        $text = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $runRoot 'results.txt')) -Raw
        $phaseIndex = $report.Phases.Count + 1
        [IO.File]::WriteAllText((Join-Path $root "phase-$phaseIndex.txt"), $text)
        if ($process.get_ExitCode() -ne 0) { throw "V2 phase failed to exit cleanly: $phase`n$text" }
        if ($text.Contains('FAIL:') -or !$text.Contains('PASS:')) { throw "V2 phase failed: $phase`n$text" }
        foreach ($entry in $hashes.GetEnumerator()) {
            if (!(Test-Path -LiteralPath ('FileSystem::' + $entry.Key)) -or (Get-FileHash -LiteralPath ('FileSystem::' + $entry.Key)).Hash -ne $entry.Value) { throw "V1 source changed after $phase`: $($entry.Key)" }
        }
        $report.Phases += $phase
        Write-Host "PASS $phase"
    }
    $report.Status = 'PASS'
}
catch { $failure = $_; $report.Status = 'FAIL'; $report.Error = $_.ToString() }
finally {
    foreach ($process in $processes) {
        try { if (!$process.HasExited) { $process.Kill(); $null = $process.WaitForExit(5000) }; $process.Dispose() }
        catch { $report.CleanupErrors += $_.ToString() }
    }
    if ($installed) {
        try {
            $current = Get-AppxPackage -Name $name
            if ($current -and $current.PackageFamilyName -eq $installed.PackageFamilyName -and
                $current.InstallLocation.StartsWith($root.TrimEnd('\', '/') + '\', [StringComparison]::OrdinalIgnoreCase)) {
                if ($runRoot -and (Test-Path -LiteralPath ('FileSystem::' + $runRoot))) {
                    $dataAfter = Join-Path $root ('data-after/' + $attemptId.Substring(0, 8))
                    $null = New-Item -ItemType Directory -Path ('FileSystem::' + (Split-Path $dataAfter -Parent)) -Force
                    Copy-Item -LiteralPath ('FileSystem::' + $runRoot) -Destination ('FileSystem::' + $dataAfter) -Recurse -Force
                    $report['DataAfter'] = $dataAfter
                }
                Remove-AppxPackage -Package $current.PackageFullName
                if (Get-AppxPackage -Name $name) { throw 'The owned upgrade package was not removed.' }
            }
            elseif ($current) { throw 'Upgrade registration changed; cleanup refused to remove it.' }
        }
        catch { $report.CleanupErrors += $_.ToString() }
    }
    if ($report.CleanupErrors.Count) { $report.Status = 'FAIL' }
    try { $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'run.json')) }
    catch { $report.CleanupErrors += "Writing run.json failed: $_"; $report.Status = 'FAIL' }
    Write-Host "Upgrade evidence: $root"
}
if ($failure) {
    foreach ($cleanupError in $report.CleanupErrors) { Write-Warning "Additional upgrade cleanup failure: $cleanupError" }
    throw $failure
}
if ($report.CleanupErrors.Count) { throw ($report.CleanupErrors -join "`n") }
