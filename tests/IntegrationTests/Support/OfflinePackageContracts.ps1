# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Exercise the distributed entry point with inert installation/registration boundaries.
# Restore only the pinned MSIX test dependency into this run's private package cache.
param([string] $EvidenceRoot = '')
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $repo 'scripts/DevBuildTools.ps1')
if (!$EvidenceRoot) { $EvidenceRoot = 'FileSystem::' + (Join-Path $repo ('artifacts/offline-contracts/' + [Guid]::NewGuid().ToString('N'))) }
# Anchor explicit caller syntax before any fixture changes either working directory.
$EvidenceRoot = Resolve-DevFileSystemPath $EvidenceRoot
if ([IO.Directory]::Exists($EvidenceRoot) -and [IO.Directory]::GetFileSystemEntries($EvidenceRoot).Length) {
    throw 'Use an empty evidence directory for offline package contracts.'
}
$root = Join-Path $EvidenceRoot 'bundle'
$architecture = Get-DevHostPlatform
$layout = Join-Path $root "App/$architecture"
$frameworks = Join-Path $root "Dependencies/$architecture"
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $layout), ('FileSystem::' + $frameworks) -Force
Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'scripts/Install-Offline.ps1')) -Destination ('FileSystem::' + (Join-Path $root 'Install.ps1'))
Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'scripts/OfflineDeployment.ps1')) -Destination ('FileSystem::' + $root)
$helper = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'scripts/DevBuildTools.ps1')) -Raw
$boundary = @'
function Get-OfflineInstallRoot {
    if ($fixtureInstallRoot) { return $fixtureInstallRoot }
    [IO.Path]::Combine($EvidenceRoot, 'managed')
}
function Enable-DevRegistration {
    if ($fixtureRace) { $fixtureRace.Armed = $true }
    [IO.File]::WriteAllText((Join-Path $EvidenceRoot 'enable-called.txt'), 'inert')
}
function Test-DevRegistrationEnabled { $false }
function Get-Process { param($Name, $ErrorAction) if ($fixtureBusy -or ($fixtureRace -and $fixtureRace.Reopened)) { [pscustomobject]@{ Path = $null } } }
function Get-AppxPackage {
    param($Name)
    if ($Name -eq 'Framework.Test' -and $fixtureFrameworkInstalled) {
        return [pscustomobject]@{ Publisher = 'CN=Microsoft'; Architecture = 'Neutral'; Version = '1.0.0.0'; Status = 'Ok' }
    }
    if ($Name -ne '19282JackieLiu.Notepads-Beta') { return }
    if ($fixtureRace -and $fixtureRace.Changed) { return }
    if ($fixtureStore) { return [pscustomobject]@{ SignatureKind = 'Store'; IsDevelopmentMode = $false } }
    $record = Join-Path $EvidenceRoot 'register-called.txt'
    if ([IO.File]::Exists($record)) {
        $active = [IO.File]::ReadAllText($record)
        $id = ([xml][IO.File]::ReadAllText($active)).Package.Identity
        [pscustomobject]@{ Publisher = $id.Publisher; Architecture = $id.ProcessorArchitecture;
            Status = $(if ($fixtureRepair -and $fixtureRepair.Deployed) { 'Ok' } elseif ($fixtureStatus) { $fixtureStatus } else { 'Ok' })
            Version = $id.Version; IsDevelopmentMode = $true; SignatureKind = 'None'
            InstallLocation = [IO.Path]::GetDirectoryName($active); PackageFamilyName = 'inert' }
    }
}
function Add-AppxPackage {
    param($Register, $Path, $DependencyPath)
    foreach ($argument in @($Register, $Path) + @($DependencyPath)) {
        if ($argument -and !$argument.StartsWith('FileSystem::', [StringComparison]::Ordinal)) { throw 'Deployment arguments must retain the physical filesystem provider.' }
    }
    $rawArguments = @($Register, $Path) + @($DependencyPath)
    if ($Register) { $Register = $ExecutionContext.SessionState.Path.GetResolvedProviderPathFromPSPath($Register, [ref]([Management.Automation.ProviderInfo]$null))[0] }
    if ($Path) { $Path = $ExecutionContext.SessionState.Path.GetResolvedProviderPathFromPSPath($Path, [ref]([Management.Automation.ProviderInfo]$null))[0] }
    $DependencyPath = @($DependencyPath | Where-Object { $_ } | ForEach-Object { $ExecutionContext.SessionState.Path.GetResolvedProviderPathFromPSPath($_, [ref]([Management.Automation.ProviderInfo]$null))[0] })
    if ($Path) {
        if ($fixtureFailFramework) { throw 'Simulated framework failure' }
        [IO.File]::AppendAllText((Join-Path $EvidenceRoot 'framework-called.txt'), $Path + [Environment]::NewLine)
        if ($fixtureRepair) { $fixtureRepair.Deployed = $true }
        return
    }
    if ($DependencyPath -or !(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'framework-called.txt')))) {
        throw 'Frameworks must be deployed before loose registration, without Register+DependencyPath.'
    }
    [IO.File]::AppendAllText((Join-Path $EvidenceRoot 'registrations.txt'), $Register + [Environment]::NewLine)
    if ($fixtureFailRegistration) { throw 'Simulated registration failure' }
    [IO.File]::WriteAllText((Join-Path $EvidenceRoot 'register-called.txt'), $Register)
}
function Start-Process { throw 'UNEXPECTED process launch' }
function Save-DevDownload { throw 'UNEXPECTED network access' }
'@
[IO.File]::WriteAllText((Join-Path $root 'DevBuildTools.ps1'), ($helper + "`r`n" + $boundary))
# Simulate a change as the real hash pass completes.
$afterVerify = @'
$verifyCopy = (Get-Command Assert-OfflineCopy -CommandType Function).ScriptBlock
function Assert-OfflineCopy {
    param($Directory, $Expected, [switch] $ResumingCleanup)
    & $verifyCopy $Directory $Expected -ResumingCleanup:$ResumingCleanup
    if ($fixtureRace -and $fixtureRace.Armed) { $fixtureRace[$fixtureRace.Event] = $true }
}
'@
[IO.File]::AppendAllText((Join-Path $root 'OfflineDeployment.ps1'), [Environment]::NewLine + $afterVerify)
$minimumWindows = '10.0.22000.0'
$manifest = @"
<Package><Identity Name="19282JackieLiu.Notepads-Beta" Publisher="CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804" Version="2.0.0.0" ProcessorArchitecture="$architecture" />
<Properties><PublisherDisplayName>Jackie Liu</PublisherDisplayName></Properties>
<Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="$minimumWindows" /><PackageDependency Name="Framework.Test" Publisher="CN=Microsoft" MinVersion="1.0.0.0" /></Dependencies>
<Applications><Application Id="App" Executable="Notepads.exe" EntryPoint="Notepads.App"><VisualElements DisplayName="Notepads" /><Extensions><Extension Category="windows.protocol" /></Extensions></Application></Applications><Capabilities><Capability Name="internetClient" /></Capabilities></Package>
"@
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest)
$exe = Join-Path $layout 'Notepads.exe'
[IO.File]::WriteAllText($exe, 'inert executable')
Add-Type -AssemblyName System.IO.Compression.FileSystem
function New-OfflineTestFramework {
    param($Path, $Platform, $Name = 'Framework.Test', $Version = '1.0.0.0', $Child = '',
        [switch] $Unsigned, [switch] $NotFramework, [string] $ResourceId = '', [string] $FrameworkValue = 'true')
    $zip = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        if (!$Unsigned) {
            $signature = $zip.CreateEntry('AppxSignature.p7x').Open()
            try { $signature.WriteByte(1) } finally { $signature.Dispose() }
        }
        $edge = if ($Child) { '<PackageDependency Publisher="CN=Microsoft" MinVersion="1.0.0.0" Name="' + $Child + '"/>' }
        $writer = [IO.StreamWriter]::new($zip.CreateEntry('AppxManifest.xml').Open())
        try {
            $archAttribute = if ($Platform) { ' ProcessorArchitecture="' + $Platform + '"' } else { '' }
            if ($NotFramework) { $FrameworkValue = 'false' }
            $resource = if ($ResourceId) { ' ResourceId="' + $ResourceId + '"' }
            $dependencies = if ($edge) { '<Dependencies>' + $edge + '</Dependencies>' }
            $writer.Write((('<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">' +
                '<Identity Name="{0}" Publisher="CN=Microsoft" Version="{1}"{2}{3}/>' +
                '<Properties><Framework>{4}</Framework></Properties>{5}</Package>') -f
                $Name, $Version, $archAttribute, $resource, $FrameworkValue, $dependencies))
        } finally { $writer.Dispose() }
    } finally { $zip.Dispose() }
}
New-OfflineTestFramework (Join-Path $frameworks 'framework.appx') $architecture
$info = [ordered]@{ Format = 1; Version = '2.0.0.0'; Commit = 'fixture'; Platforms = @($architecture); Files = @() }
function Write-Receipt {
    $info.Files = @(Get-ChildItem -LiteralPath ('FileSystem::' + $root) -Recurse -File -Force | Where-Object Name -ne 'bundle.json' | ForEach-Object {
        [ordered]@{ Path = $_.FullName.Substring($root.Length + 1).Replace('\', '/'); Sha256 = (Get-FileHash -LiteralPath ('FileSystem::' + $_.FullName) -Algorithm SHA256).Hash }
    })
    $info | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'bundle.json')) -Encoding utf8
}
$checks = [Collections.Generic.List[string]]::new()
function Check([bool] $Condition, [string] $Name) {
    if (!$Condition) { throw $Name }
    $checks.Add($Name)
}
# Reject stray files before signing tools or a compiler are needed.
& {
    $builder = Join-Path $repo 'scripts/Build-OfflineInstaller.ps1'
    $feed = Join-Path $EvidenceRoot 'installer-feed'
    $failure = $null
    try { & $builder -Payload ([IO.Path]::GetPathRoot($EvidenceRoot)) -OutputDirectory (Join-Path $feed 'build') }
    catch { $failure = $_ }
    Check ($failure -like '*payload subdirectory*') 'Installer cannot interpret a drive root as the current directory'
    $payload = Join-Path $feed '2.0.0.0'
    [void][IO.Directory]::CreateDirectory($payload)
    $name = 'Notepads.GitHub_2.0.0.0.msixbundle'
    $path = Join-Path $payload $name
    [IO.File]::WriteAllText($path, 'inert bundle')
    $files = @{}
    $files[$name] = (Get-FileHash -LiteralPath ('FileSystem::' + $path)).Hash
    $receipt = @{ name = 'Notepads.GitHub'; bundle = $name; files = $files }
    [IO.File]::WriteAllText((Join-Path $feed 'installer-input.json'), ($receipt | ConvertTo-Json))
    [IO.File]::WriteAllText((Join-Path $payload 'plan.json'), 'not for distribution')
    $failure = $null
    try { & $builder -Payload $payload -OutputDirectory (Join-Path $feed 'build') } catch { $failure = $_ }
    Check ($failure -like '*files differ from the installer receipt*') 'Release payloads reject even preview metadata outside the receipt'
    $failure = $null
    try { & $builder -Payload $payload -OutputDirectory (Join-Path $payload 'build') } catch { $failure = $_ }
    Check ($failure -like '*outside the payload directory*') 'Installer output cannot pollute the hosted payload'
    $aliasPath = Join-Path $feed 'payload-alias'
    $aliasTarget = if ($PSVersionTable.PSVersion.Major -lt 6) { 'FileSystem::' + [Management.Automation.WildcardPattern]::Escape($payload) } else { $payload }
    $null = New-Item -ItemType Junction -Path ('FileSystem::' + $aliasPath) -Target $aliasTarget
    try {
        $failure = $null
        try { & $builder -Payload $payload -OutputDirectory (Join-Path $aliasPath 'nested/build') } catch { $failure = $_ }
        Check ($failure -like '*outside the payload directory*' -and
            ![IO.Directory]::Exists((Join-Path $payload 'nested'))) 'Installer output cannot enter the hosted payload via a junction'
    } finally { [IO.Directory]::Delete($aliasPath, $false) }
}
# Exercise the same native logging boundary as all SDK restore/MSBuild calls.
# Console.Error writes real stderr: PS5.1 would terminate a direct 2>&1 capture
# under this script's Stop preference, even when the child exits successfully.
& {
    $fixtureRoot = Join-Path $EvidenceRoot 'native-stderr'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $fixtureRoot) -Force
    $native = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
    $previousExitCode = Get-Variable LASTEXITCODE -Scope Global -ValueOnly -ErrorAction Ignore
    try {
        foreach ($expectedExitCode in @(0, 7)) {
            $command = "[Console]::Out.WriteLine('OFFLINE_NATIVE_STDOUT'); [Console]::Error.WriteLine('OFFLINE_NATIVE_STDERR'); exit $expectedExitCode"
            $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
            $log = Join-Path $fixtureRoot ("exit-$expectedExitCode.log")
            $global:LASTEXITCODE = 2468
            $code = Invoke-DevNativeLogged $native @('-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded) $log
            $text = [IO.File]::ReadAllText($log)
            Check ($code -eq $expectedExitCode) "Native stderr retains the actual exit code for SDK callers: $expectedExitCode"
            Check ($text.Contains('OFFLINE_NATIVE_STDOUT') -and $text.Contains('OFFLINE_NATIVE_STDERR')) "SDK command logging retains stdout and forced stderr: $expectedExitCode"
            Check ($ErrorActionPreference -ceq 'Stop' -and $global:LASTEXITCODE -eq 2468) "SDK native logging restores caller preference and exit-code state: $expectedExitCode"
        }
    }
    finally { $global:LASTEXITCODE = $previousExitCode }
}
function Reject([string] $Name, [string] $Pattern) {
    $failure = $null
    try { & (Join-Path $root 'Install.ps1') -CheckOnly | Out-Null } catch { $failure = $_ }
    Check ($failure -and $failure.Exception.Message -like $Pattern) $Name
}
# Simulate the BOM-less UTF-8 receipt written by the PowerShell 7 CI exporter,
# including a non-ASCII leaf on a Windows PowerShell host.
$unicodeFile = Join-Path $layout ([string][char]0x6587 + [char]0x4ef6 + ' + %20.txt')
[IO.File]::WriteAllText($unicodeFile, 'fixture')
Write-Receipt
[IO.File]::WriteAllText((Join-Path $root 'bundle.json'), ($info | ConvertTo-Json -Depth 5))
$unicodeResult = & (Join-Path $root 'Install.ps1') -CheckOnly
Check ($unicodeResult -like 'PASS:*') 'UTF-8 receipt preserves Unicode and literal percent filenames without a BOM'
[IO.File]::Delete($unicodeFile)
Write-Receipt
$result = & (Join-Path $root 'Install.ps1') -CheckOnly
Check ($result -like 'PASS:*') 'Distributed CheckOnly validates the complete offline payload'
& {
    Set-StrictMode -Version Latest
    $strictResult = & (Join-Path $root 'Install.ps1') -CheckOnly
    Check ($strictResult -like 'PASS:*') 'Strict CheckOnly accepts a signed framework without ResourceId or Dependencies'
}
& {
    # CheckOnly reaches real receipt/enumeration/hash/framework consumers. The
    # preexisting deployment stubs remain inert and no registration is requested.
    $consumerShadow = Join-Path $EvidenceRoot 'installer-consumer-shadow'
    [void][IO.Directory]::CreateDirectory($consumerShadow)
    $oldLocation = Get-Location
    $created = $false
    try {
        Set-Location -LiteralPath ('FileSystem::' + $EvidenceRoot)
        $driveName = [IO.Path]::GetPathRoot($root).TrimEnd(':','\')
        New-PSDrive -Name $driveName -PSProvider FileSystem -Root $consumerShadow -Scope Local | Out-Null
        $created = $true
        $physicalCheck = & (Join-Path $root 'Install.ps1') -CheckOnly
        Check ($physicalCheck -like 'PASS:*') 'Actual distributed installer CheckOnly retains physical receipt/payload under a local shadowed drive'
        $dependency = ([xml]$manifest).Package.Dependencies.PackageDependency
        $physicalFramework = Find-DevFrameworkPackage $dependency $frameworks $architecture
        Check ($physicalFramework -ceq [IO.Path]::Combine($frameworks, 'framework.appx')) 'Actual framework package enumeration returns the same native physical package under a shadowed drive'
        Check (![IO.File]::Exists([IO.Path]::Combine($EvidenceRoot, 'enable-called.txt')) -and
            ![IO.File]::Exists([IO.Path]::Combine($EvidenceRoot, 'register-called.txt'))) 'Shadowed-drive CheckOnly never crosses the real deployment boundaries'
    }
    finally {
        if ($created) { Remove-PSDrive -Name $driveName -Scope Local -Force }
        Set-Location -LiteralPath $oldLocation.Path
    }
}

foreach ($hidden in @((Join-Path $frameworks 'framework.appx'), $frameworks)) {
    $attributes = [IO.File]::GetAttributes($hidden)
    try {
        [IO.File]::SetAttributes($hidden, $attributes -bor [IO.FileAttributes]::Hidden)
        $hiddenResult = & (Join-Path $root 'Install.ps1') -CheckOnly
        Check ($hiddenResult -like 'PASS:*') 'Hashed Windows-Hidden framework files and directories remain discoverable'
    }
    finally { [IO.File]::SetAttributes($hidden, $attributes) }
}
Push-Location 'HKLM:\SOFTWARE'
try {
    $installerProvider = (Get-Location).Path
    $providerResult = & (Join-Path $root 'Install.ps1') -CheckOnly
    Check ($providerResult -like 'PASS:*' -and (Get-Location).Path -ceq $installerProvider) 'Distributed validation works from Registry and restores caller provider'
}
finally { Pop-Location }
Check (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'enable-called.txt'))) -and
    !(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'register-called.txt')))) 'CheckOnly never enables Developer Mode or registers a package'
$savedFiles = $info.Files
$info.Files = @($info.Files | Where-Object Path -ne 'DevBuildTools.ps1')
$info | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'bundle.json')) -Encoding utf8
Reject 'An unhashed executable helper is rejected before loading it' '*unlisted file*'
$helperPath = Join-Path $root 'DevBuildTools.ps1'
$helperAttributes = [IO.File]::GetAttributes($helperPath)
try {
    [IO.File]::SetAttributes($helperPath, $helperAttributes -bor [IO.FileAttributes]::Hidden)
    Reject 'An unlisted Windows-Hidden helper is rejected before execution' '*unlisted file*'
}
finally { [IO.File]::SetAttributes($helperPath, $helperAttributes) }
$info.Files = $savedFiles
Write-Receipt
[IO.File]::Delete($exe)
Write-Receipt
Reject 'CheckOnly rejects a missing main executable even with a rebuilt receipt' '*Missing required*Notepads.exe*'
[IO.File]::WriteAllText($exe, 'inert executable')
Write-Receipt
[IO.File]::WriteAllText($exe, 'damaged')
Reject 'Corrupt payload is rejected before any OS boundary' '*incomplete or damaged*'
[IO.File]::WriteAllText($exe, 'inert executable')
$info.Files += @{ Path = '../outside.txt'; Sha256 = ('a' * 64) }
$info | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'bundle.json')) -Encoding utf8
Reject 'Escaping receipt path is rejected' '*incomplete or damaged*'
$info.Platforms = @('unsupported')
Write-Receipt
Reject 'Unsupported host architecture is rejected' '*Invalid offline bundle metadata*'
$info.Platforms = @($true)
Write-Receipt
Reject 'Architecture names must be strings' '*Invalid offline bundle metadata*'
$info.Platforms = @($architecture)
& {
    & {
        . (Join-Path $repo 'scripts/OfflineDeployment.ps1')
        $all = @('x86','x64','ARM64')
        Check ((Select-OfflinePlatform ARM64 22000 @('x86','x64') '') -eq 'x64') 'ARM64 prefers x64 emulation on Windows 11'
        Check ((Select-OfflinePlatform ARM64 21999 @('x86','x64') '') -eq 'x86') 'Older ARM64 hosts do not select x64 emulation'
        Check ((Select-OfflinePlatform ARM64 22000 $all 'x64') -eq 'x64') 'ARM64 keeps the registered x64 architecture'
        Check ((Select-OfflinePlatform ARM64 22000 $all '') -eq 'ARM64') 'ARM64 prefers native when no registration exists'
        Check ((Select-OfflinePlatform x64 22000 $all 'x86') -eq 'x86') 'x64 keeps the registered x86 architecture'
        Check ((Select-OfflinePlatform x64 22000 @('ARM64') '') -eq 'x64') 'Incompatible ZIPs still report the missing platform'
    }
    if ($architecture -ne 'ARM64' -or [Environment]::OSVersion.Version.Build -lt 22000) { return }
    $original = $root
    $root = Join-Path $EvidenceRoot 'multi-architecture'
    Copy-Item -LiteralPath $original -Destination $root -Recurse
    $info = @{} + $info
    foreach ($fallback in @('x86', 'x64')) {
        $fallbackLayout = Join-Path $root ("App/$fallback")
        $fallbackFrameworks = Join-Path $root ("Dependencies/$fallback")
        [void][IO.Directory]::CreateDirectory($fallbackLayout)
        [void][IO.Directory]::CreateDirectory($fallbackFrameworks)
        [IO.File]::WriteAllText((Join-Path $fallbackLayout 'AppxManifest.xml'), $manifest.Replace('ProcessorArchitecture="ARM64"', "ProcessorArchitecture=`"$fallback`""))
        [IO.File]::WriteAllText((Join-Path $fallbackLayout 'Notepads.exe'), 'inert fallback executable')
        New-OfflineTestFramework (Join-Path $fallbackFrameworks 'framework.appx') $fallback
    }
    $info.Platforms = @('x86', 'x64')
    Write-Receipt
    $autoResult = & (Join-Path $root 'Install.ps1') -CheckOnly *>&1
    Check (($autoResult | Out-String) -like '* / x64 / source fixture*') 'ARM64 Windows11 prefers supported x64 over x86 when native payload is absent'
    & {
        $EvidenceRoot = [IO.Path]::Combine($EvidenceRoot, 'emulated')
        [void][IO.Directory]::CreateDirectory($EvidenceRoot)
        & (Join-Path $root 'Install.ps1') -NoLaunch -Platform x64
        $info.Platforms = @('x86','x64','ARM64')
        Write-Receipt
        $result = & (Join-Path $root 'Install.ps1') -NoLaunch *>&1
        Check (($result | Out-String) -like '* / x64 / source fixture*') 'Auto preserves a previous x64 registration when ARM64 is added to the ZIP'
    }
}
$newerWindows = "10.0.$([Environment]::OSVersion.Version.Build + 1).0"
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest.Replace($minimumWindows, $newerWindows))
Write-Receipt
Reject 'An unsupported Windows build is rejected before registration' '*requires Windows 11*'
# Modify the dependency identity inside the private fixture instead of deleting
# outside a known path. Rehashing keeps the corruption guard from masking this oracle.
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest.Replace('Framework.Test', 'Missing.Framework'))
Write-Receipt
Reject 'A framework missing from the ZIP fails even on a provisioned machine' '*Missing framework package Missing.Framework*'
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest.Replace('19282JackieLiu.Notepads-Beta', 'Notepads-Dev'))
Write-Receipt
Reject 'Offline installation requires the unchanged Production identity' '*Only the matching 19282JackieLiu.Notepads-Beta*'
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest.Replace('DisplayName="Notepads"', 'DisplayName="Notepads-Dev"'))
Write-Receipt
Reject 'A Dev display name is rejected' '*display name*'
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest.Replace('Version="2.0.0.0"', 'Version="2.0.1.0"'))
Write-Receipt
Reject 'Receipt version must match the payload' '*version or display name*'
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest)
Write-Receipt
Check (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'enable-called.txt'))) -and
    !(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'register-called.txt')))) 'Every rejected payload leaves system mutation boundaries untouched'
$managed = Join-Path $EvidenceRoot 'managed'
$activeRecord = Join-Path $EvidenceRoot 'register-called.txt'
$frameworkRecord = Join-Path $EvidenceRoot 'framework-called.txt'
function Reject-OfflineInstall([string] $Expected) {
    $failure = $null
    try { & (Join-Path $root 'Install.ps1') -NoLaunch }
    catch { $failure = $_ }
    Check ($null -ne $failure -and $failure.Exception.Message -like $Expected) "Expected $Expected but got $failure"
}
Check (![IO.Directory]::Exists($managed)) 'CheckOnly never creates installation state'
$fixtureStore = $true
Reject-OfflineInstall '*Store, signed or unknown*'
$fixtureStore = $false
Check (![IO.File]::Exists($frameworkRecord)) 'Store protection precedes deployment'
& (Join-Path $root 'Install.ps1') -NoLaunch
$first = Join-Path $managed "versions/2.0.0.0-$architecture/App/AppxManifest.xml"
Check ([IO.File]::ReadAllText($activeRecord) -eq $first) 'NoLaunch registers the independent copy without launching'
Check (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'enable-called.txt'))) 'Installation checks/enables Developer Mode before registration'
Check (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'framework-called.txt'))) 'A clean-machine install deploys the bundled signed framework before loose registration'
$fixtureFailFramework = $true
$fixtureFailRegistration = $true
& (Join-Path $root 'Install.ps1') -NoLaunch
$fixtureFailRegistration = $false
& {
    $fixtureRace = @{ Armed = $true; Event = 'Changed' }
    Reject-OfflineInstall '*registration changed*'
}
Check ([IO.File]::ReadAllLines((Join-Path $EvidenceRoot 'registrations.txt')).Length -eq 1) 'Same version never registers twice'
$fixtureStatus = 'DependencyIssue, Modified'
Reject-OfflineInstall '*unhealthy*Modified*'
$fixtureStatus = 'DependencyIssue'
Reject-OfflineInstall '*simulated framework failure*'
& {
    $fixtureFrameworkInstalled = $true
    Reject-OfflineInstall '*unhealthy*DependencyIssue*'
}
$firstReceipt = Join-Path $managed "versions/2.0.0.0-$architecture/offline-install.json"
$pendingReceipt = Join-Path $managed "versions/2.0.0.0-$architecture/offline-cleanup.json"
[IO.File]::Move($firstReceipt, $pendingReceipt)
Reject-OfflineInstall '*unfinished*maintenance*'
[IO.File]::Move($pendingReceipt, $firstReceipt)
$firstReceiptBytes = [IO.File]::ReadAllBytes($firstReceipt)
[IO.File]::Delete($firstReceipt)
Reject-OfflineInstall '*missing or invalid installation receipt*'
[IO.File]::WriteAllBytes($firstReceipt, $firstReceiptBytes)
Check ([IO.File]::ReadAllText($activeRecord) -eq $first) 'Same version and files are idempotent'
[IO.File]::WriteAllText($exe, 'different build')
Write-Receipt
Reject-OfflineInstall '*different or damaged*'
$fixtureStatus = $null
[IO.File]::WriteAllText($exe, 'inert executable')
function Set-OfflineFixtureVersion([string] $Value) {
    $info.Version = $Value
    [IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest.Replace('2.0.0.0', $Value))
    Write-Receipt
}
Set-OfflineFixtureVersion '1.9.0.0'
& {
    $stage = $EvidenceRoot # Deliberately shadow the installer's local staging variable.
    $failure = $null
    $captured = @()
    try { & (Join-Path $root 'Install.ps1') -NoLaunch -WarningVariable captured -WarningAction SilentlyContinue }
    catch { $failure = $_ }
    Check ($failure -like '*downgrades*' -and !$captured) 'Preflight retains the downgrade error without referring to an unrelated staging folder'
}
Set-OfflineFixtureVersion '2.0.1.0'
[IO.File]::Delete($firstReceipt)
Reject-OfflineInstall '*missing or invalid installation receipt*'
[IO.File]::WriteAllBytes($firstReceipt, $firstReceiptBytes)
$fixtureBusy = $true
Reject-OfflineInstall '*close all*'
$fixtureBusy = $false
Reject-OfflineInstall '*simulated framework failure*'
$stagedReceipt = Join-Path $managed "versions/2.0.1.0-$architecture/offline-install.json"
$stagedBytes = [IO.File]::ReadAllBytes($stagedReceipt)
[IO.File]::WriteAllText($exe, 'same version rebuilt')
Write-Receipt
Reject-OfflineInstall '*exact original ZIP*higher version*'
Check ([IO.File]::ReadAllText($activeRecord) -eq $first -and
    [IO.File]::ReadAllText((Join-Path $managed "versions/2.0.1.0-$architecture/App/Notepads.exe")) -ceq 'inert executable') 'Conflicting retry preserves both the current registration and the interrupted copy'
[IO.File]::WriteAllText($exe, 'inert executable')
Write-Receipt
[IO.File]::WriteAllBytes($stagedReceipt, $firstReceiptBytes)
Reject-OfflineInstall '*missing or invalid installation receipt*'
foreach ($field in 'Version','Format','Publisher','Platform') {
    $invalid = [Text.Encoding]::UTF8.GetString($stagedBytes) | ConvertFrom-Json
    $invalid.$field = $true
    [IO.File]::WriteAllText($stagedReceipt, ($invalid | ConvertTo-Json -Depth 5))
    Reject-OfflineInstall '*missing or invalid installation receipt*'
}
[IO.File]::WriteAllBytes($stagedReceipt, $stagedBytes)
$fixtureFailFramework = $false
& {
    $fixtureRace = @{ Armed = $false; Event = 'Reopened' }
    Reject-OfflineInstall '*close all*'
    $fixtureRace = @{ Armed = $false; Event = 'Changed' }
    Reject-OfflineInstall '*installed Notepads changed*'
    Check ([IO.File]::ReadAllLines((Join-Path $EvidenceRoot 'registrations.txt')).Length -eq 1) 'Reopening or a registration change during final verification stops before Add-AppxPackage -Register'
}
$fixtureFailRegistration = $true
Reject-OfflineInstall '*simulated registration failure*'
$fixtureFailRegistration = $false
Check ([IO.File]::ReadAllText($activeRecord) -eq $first -and [IO.File]::Exists($first)) 'Failed deployments keep the old registration and its files'
[IO.File]::Delete($frameworkRecord)
$second = Join-Path $managed "versions/2.0.1.0-$architecture/App/AppxManifest.xml"
$fixtureStatus = 'DependencyIssue'
Reject-OfflineInstall '*unhealthy*DependencyIssue*'
Check ([IO.File]::ReadAllText($activeRecord) -eq $second -and [IO.File]::Exists($second) -and [IO.File]::Exists($first)) 'A failed post-registration health check keeps both copies even if Windows already switched'
$attemptsFile = Join-Path $EvidenceRoot 'registrations.txt'
$attempts = [IO.File]::ReadAllLines($attemptsFile).Length
Check ([IO.File]::Exists($frameworkRecord)) 'A retry deploys missing dependencies before registration'
$enableRecord = Join-Path $EvidenceRoot 'enable-called.txt'
[IO.File]::Delete($enableRecord)
[IO.File]::Delete($frameworkRecord)
& (Join-Path $root 'Install.ps1') -CheckOnly | Out-Null
$failure = $null
try { & (Join-Path $root 'Install.ps1') -NoLaunch -CleanPrevious } catch { $failure = $_ }
Check ($failure -like '*unhealthy*DependencyIssue*' -and [IO.File]::Exists($first)) 'Maintenance refuses dependency repair'
& {
    $fixtureRace = @{ Armed = $true; Event = 'Reopened' }
    Reject-OfflineInstall '*close all*'
    $fixtureRace = @{ Armed = $true; Event = 'Changed' }
    Reject-OfflineInstall '*registration changed*'
}
Check (![IO.File]::Exists($frameworkRecord)) 'Checks, maintenance and changed or busy registrations never deploy repair frameworks'
Reject-OfflineInstall '*unhealthy*DependencyIssue*'
Check ([IO.File]::Exists($frameworkRecord) -and [IO.File]::Exists($first) -and [IO.File]::Exists($second)) 'An unsuccessful framework repair checks health and preserves both copies'
[IO.File]::Delete($frameworkRecord)
& {
    $fixtureRepair = @{ Deployed = $false }
    & (Join-Path $root 'Install.ps1') -NoLaunch
    Check ($fixtureRepair.Deployed -and [IO.File]::ReadAllLines($frameworkRecord).Length -eq 1) 'The same ZIP can restore a missing framework after registration switched'
}
Check (![IO.File]::Exists($enableRecord) -and [IO.File]::ReadAllLines($attemptsFile).Length -eq $attempts) 'Dependency repairs neither enable Developer Mode nor register the app'
$fixtureStatus = $null
& (Join-Path $root 'Install.ps1') -NoLaunch
Check ([IO.File]::ReadAllText($activeRecord) -eq $second -and [IO.File]::ReadAllLines($attemptsFile).Length -eq $attempts) 'A healthy retry validates the new registration without registering again'
Set-OfflineFixtureVersion '2.0.2.0'
$legacy = Join-Path $managed 'legacy'
[IO.Directory]::CreateDirectory((Join-Path $legacy "App/$architecture")) | Out-Null
$legacyPath = Join-Path $legacy "App/$architecture/AppxManifest.xml"
[IO.File]::Copy($first, $legacyPath)
$legacyReceipt = Join-Path $legacy 'bundle.json'
$legacyExe = Join-Path $legacy "App/$architecture/Notepads.exe"
[IO.File]::Copy((Join-Path ([IO.Path]::GetDirectoryName($first)) 'Notepads.exe'), $legacyExe)
$legacyMetadata = @{Format=1; Version='2.0.0.0'; Platforms=@($architecture)}
[IO.File]::WriteAllText($legacyReceipt, ($legacyMetadata | ConvertTo-Json))
[IO.File]::WriteAllText($activeRecord, $legacyPath)
$fixtureInstallRoot = $legacy
Reject-OfflineInstall '*overlaps*'
Check (![IO.File]::Exists((Join-Path $legacy 'install.lock'))) 'An overlapping legacy ZIP stays byte-for-byte untouched'
$fixtureInstallRoot = $null
Reject-OfflineInstall '*does not match its receipt*'
$legacyMetadata.Files = @(foreach ($path in $legacyPath, $legacyExe) {
    @{Path="App/$architecture/$([IO.Path]::GetFileName($path))"; Sha256=(Get-FileHash -LiteralPath $path).Hash}
})
$validLegacy = $legacyMetadata | ConvertTo-Json -Depth 4
[IO.File]::Delete($legacyReceipt)
Reject-OfflineInstall '*Missing legacy bundle.json*Restore*'
[IO.File]::WriteAllText($legacyReceipt, '{"Format":1,"Version":"2.0.0.0","Platforms":[true]}')
Reject-OfflineInstall '*does not match its receipt*'
[IO.File]::WriteAllText($legacyReceipt, $validLegacy)
foreach ($path in $legacyPath, $legacyExe) {
    $original = [IO.File]::ReadAllBytes($path)
    [IO.File]::AppendAllText($path, ' ')
    Reject-OfflineInstall '*does not match its receipt*'
    [IO.File]::WriteAllBytes($path, $original)
}
Check ([IO.File]::ReadAllText($activeRecord) -eq $legacyPath) 'A mismatched legacy receipt must leave the original registration in place'
Reject-OfflineInstall '*requires confirmation*'
[IO.File]::Delete($frameworkRecord)
& (Join-Path $root 'Install.ps1') -NoLaunch -MigrateLegacy
Check ([IO.File]::Exists($legacyPath) -and [IO.File]::ReadAllText($activeRecord) -eq (Join-Path $managed "versions/2.0.2.0-$architecture/App/AppxManifest.xml")) 'Confirmed migration preserves the original extraction'
& {
    # Exercise the distributed batch entry point in Windows PowerShell 5.1.
    # Only fixture files are reachable through the deployment and launch stubs.
    $parent = Join-Path $EvidenceRoot 'launcher'
    $source = $root
    $root = Join-Path $parent 'ZIP [2]'
    $other = Join-Path $parent 'ZIP 2'
    [void][IO.Directory]::CreateDirectory($other)
    Copy-Item -LiteralPath $source -Destination $root -Recurse
    foreach ($name in 'DevBuildTools.ps1', 'OfflineDeployment.ps1') {
        [IO.File]::WriteAllText((Join-Path $other $name), "throw 'Wrong helper directory'")
    }
    $script = Join-Path $repo 'scripts/New-OfflinePackage.ps1'
    $ast = [Management.Automation.Language.Parser]::ParseFile($script, [ref]$null, [ref]$null)
    $launcher = $ast.Find({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and
        $n.Left.Extent.Text -ceq '$launcher' }, $true).Right.Expression.Value
    [IO.File]::WriteAllText((Join-Path $root 'Start.cmd'), ($launcher -replace '\r?\n', "`r`n"), [Text.Encoding]::ASCII)
    $stubs = @'
$EvidenceRoot = [IO.Path]::GetDirectoryName($PSScriptRoot)
if ($PSVersionTable.PSVersion.Major -ne 5 -or !$Interactive) { throw 'Expected Windows PowerShell and interactive migration' }
if ([Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess) { throw 'Expected native Windows PowerShell' }
function Start-Process { [IO.File]::WriteAllText((Join-Path $EvidenceRoot 'launch.txt'), 'inert') }
'@
    [IO.File]::AppendAllText((Join-Path $root 'DevBuildTools.ps1'), [Environment]::NewLine + $stubs)
    $info = @{} + $info
    Write-Receipt
    $record = Join-Path $parent 'register-called.txt'
    [IO.File]::WriteAllText($record, $legacyPath)
    foreach ($answer in 'NO', 'YES') {
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = Join-Path $env:SystemRoot 'System32/cmd.exe'
        $wow = Join-Path $env:SystemRoot 'SysWOW64/cmd.exe'
        if ($answer -eq 'YES' -and [IO.File]::Exists($wow)) { $start.FileName = $wow }
        $start.Arguments = '/d /c Start.cmd'
        $start.WorkingDirectory = $root
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
        $process = [Diagnostics.Process]::Start($start)
        try {
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            $process.StandardInput.WriteLine($answer)
            $process.StandardInput.Close()
            if (!$process.WaitForExit(30000)) {
                if ($PSVersionTable.PSVersion.Major -ge 7) { $process.Kill($true) } else { $process.Kill() }
                throw 'Start.cmd timed out.'
            }
            $log = $stdout.Result + $stderr.Result
            $launched = [IO.File]::Exists((Join-Path $parent 'launch.txt'))
            if ($answer -eq 'NO') {
                $ok = $process.ExitCode -ne 0 -and $log.Contains('Legacy Notepads folder') -and !$launched -and
                    [IO.File]::ReadAllText($record) -eq $legacyPath
                $label = 'Start.cmd preserves registration on refusal'
            } else {
                $ok = $process.ExitCode -eq 0 -and $launched -and [IO.File]::ReadAllText($record) -eq
                    (Join-Path $parent "managed/versions/2.0.2.0-$architecture/App/AppxManifest.xml")
                $label = 'Start.cmd migrates with explicit consent'
            }
            if (!$ok) { throw "$label. $log" }
            Check $ok $label
        } finally { $process.Dispose() }
    }
}
$fixtureStatus = 'DependencyIssue'
$failure = $null
try { & (Join-Path $root 'Install.ps1') -NoLaunch -CleanPrevious } catch { $failure = $_ }
Check ($failure -like '*unhealthy*' -and [IO.File]::Exists($second) -and [IO.File]::Exists($first)) 'An unhealthy active package blocks maintenance'
$fixtureStatus = $null
$backup = Join-Path $managed "versions/02.0.0.0-$architecture"
Copy-Item -LiteralPath (Join-Path $managed "versions/2.0.0.0-$architecture") -Destination $backup -Recurse
$stray = Join-Path $managed "versions/1.2.3.4-$architecture"
[void][IO.Directory]::CreateDirectory((Join-Path $managed "versions/3000000000.0.0.0-$architecture"))
[void][IO.Directory]::CreateDirectory($stray)
[IO.File]::WriteAllText((Join-Path $stray 'user.txt'), 'keep')
$extra = Join-Path ([IO.Path]::GetDirectoryName($first)) 'unowned.txt'
[IO.File]::WriteAllText($extra, 'keep')
$broken = Join-Path $managed "versions/1.0.1.0-$architecture"
[void][IO.Directory]::CreateDirectory($broken)
$brokenReceipt = Join-Path $broken 'offline-install.json'
[IO.File]::WriteAllText($brokenReceipt, '{')
$invalidPending = Join-Path $managed "versions/1.0.2.0-$architecture/offline-cleanup.json"
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($invalidPending))
[IO.File]::WriteAllText($invalidPending, '{}')
$blocked = $null
try { & (Join-Path $root 'Install.ps1') -NoLaunch -CleanPrevious } catch { $blocked = $_ }
Check ($blocked -like '*Different or damaged files*' -and [IO.File]::Exists($first) -and [IO.File]::Exists($extra)) 'Maintenance never removes an old layout containing unexpected files'
Check ($blocked.Exception.Message.Contains($broken) -and [IO.File]::Exists($brokenReceipt) -and ![IO.File]::Exists($second)) 'Bad old directories are reported individually and do not block verified cleanup'
Check ($blocked.Exception.Message.Contains([IO.Path]::GetDirectoryName($invalidPending)) -and
    [IO.File]::ReadAllText($invalidPending) -ceq '{}') 'A parseable but incomplete maintenance receipt is reported and preserved'
[IO.File]::Delete($invalidPending)
[IO.File]::Delete($brokenReceipt)
[IO.File]::Delete($extra)
# Windows can leave this hidden directory in a previously registered loose layout.
$metadata = Join-Path ([IO.Path]::GetDirectoryName($first)) 'microsoft.system.package.metadata'
[void][IO.Directory]::CreateDirectory($metadata)
[IO.File]::SetAttributes($metadata, [IO.FileAttributes]::Hidden)
$foreignFile = Join-Path $metadata 'keep.txt'
[IO.File]::WriteAllText($foreignFile, 'must stay')
$blocked = $null
try { & (Join-Path $root 'Install.ps1') -NoLaunch -CleanPrevious } catch { $blocked = $_ }
Check ($blocked -like '*Different or damaged files*' -and [IO.File]::Exists($foreignFile) -and
    [IO.File]::Exists($firstReceipt)) 'Metadata directories with unlisted contents block cleanup'
[IO.File]::Delete($foreignFile)
$unknown = Join-Path ([IO.Path]::GetDirectoryName($first)) 'other.metadata'
[void][IO.Directory]::CreateDirectory($unknown)
$blocked = $null
try { & (Join-Path $root 'Install.ps1') -NoLaunch -CleanPrevious } catch { $blocked = $_ }
Check ($blocked -like '*Unexpected directory*other.metadata*' -and [IO.Directory]::Exists($unknown) -and
    [IO.File]::Exists($firstReceipt)) 'Unknown empty directories still block cleanup'
[IO.Directory]::Delete($unknown, $false)
# Switch the simulated registration as the final pre-delete hash finishes.
& {
    $current = [IO.File]::ReadAllText($activeRecord)
    $pending = Join-Path $managed "versions/2.0.0.0-$architecture/offline-cleanup.json"
    $originalHash = Get-Command Get-FileHash
    function Get-FileHash {
        param($LiteralPath, $Algorithm = 'SHA256')
        $hash = & $originalHash -LiteralPath $LiteralPath -Algorithm $Algorithm
        if ($LiteralPath -eq "FileSystem::$first" -and [IO.File]::Exists($pending)) {
            [IO.File]::WriteAllText($activeRecord, $first)
        }
        $hash
    }
    $blocked = $null
    try { & (Join-Path $root 'Install.ps1') -NoLaunch -CleanPrevious } catch { $blocked = $_ }
    finally { [IO.File]::WriteAllText($activeRecord, $current) }
    Check ($blocked -like '*Registration changed*' -and [IO.File]::Exists($pending) -and
        [IO.File]::Exists($first) -and [IO.File]::Exists((Join-Path ([IO.Path]::GetDirectoryName($first)) 'Notepads.exe'))) 'Registration change during cleanup preserves the entire old layout'
}
$busyFile = [IO.File]::Open($first, 'Open', 'Read', 'Read')
try {
    $blocked = $null
    try { & (Join-Path $root 'Install.ps1') -NoLaunch -CleanPrevious } catch { $blocked = $_ }
    Check ($blocked -and [IO.File]::Exists($first) -and [IO.File]::Exists((Join-Path $managed "versions/2.0.0.0-$architecture/offline-cleanup.json"))) 'An interrupted cleanup retains a resumable receipt'
} finally { $busyFile.Dispose() }
# Once the manifest has gone, a locked payload must still be retryable.
$oldExe = Join-Path ([IO.Path]::GetDirectoryName($first)) 'Notepads.exe'
$busyFile = [IO.File]::Open($oldExe, 'Open', 'Read', 'Read')
try {
    $blocked = $null
    try { & (Join-Path $root 'Install.ps1') -NoLaunch -CleanPrevious } catch { $blocked = $_ }
    Check ($blocked -and ![IO.File]::Exists($first) -and [IO.File]::Exists($oldExe) -and
        [IO.File]::Exists($pendingReceipt)) 'Cleanup can resume after removing the manifest but before removing the payload'
} finally { $busyFile.Dispose() }
$interrupted = Join-Path $managed "versions/1.0.0.0-$architecture"
[void][IO.Directory]::CreateDirectory($interrupted)
$pending = Join-Path $interrupted 'offline-cleanup.json'
$oldRecord = [Text.Encoding]::UTF8.GetString($firstReceiptBytes) | ConvertFrom-Json
$oldRecord.Version = '1.0.0.0'
[IO.File]::WriteAllText($pending, ($oldRecord | ConvertTo-Json -Depth 5))
[IO.File]::WriteAllText((Join-Path $interrupted 'keep.txt'), 'keep')
& (Join-Path $root 'Install.ps1') -NoLaunch -CleanPrevious
Check (![IO.File]::Exists($pending) -and [IO.File]::Exists((Join-Path $interrupted 'keep.txt'))) 'Completing receipt cleanup preserves unrelated siblings'
Check (![IO.File]::Exists($first) -and ![IO.File]::Exists($second) -and [IO.File]::Exists($legacyPath) -and
    [IO.File]::Exists([IO.File]::ReadAllText($activeRecord)) -and [IO.File]::Exists((Join-Path $stray 'user.txt'))) 'Explicit maintenance removes only old managed copies'
Check (![IO.Directory]::Exists((Join-Path $managed "versions/2.0.0.0-$architecture")) -and
    ![IO.Directory]::Exists((Join-Path $managed "versions/2.0.1.0-$architecture"))) 'Completed cleanup leaves no stale receipt or managed version directory'
Check ([IO.File]::Exists((Join-Path $backup 'App/AppxManifest.xml'))) 'Noncanonical backup directory is never cleaned'
Set-OfflineFixtureVersion '2.0.3.0'
$redirect = Join-Path $managed "versions/2.0.3.0-$architecture"
$null = New-Item -ItemType Junction -Path $redirect -Target $stray
Reject-OfflineInstall '*reparse point*'
Check (![IO.Directory]::Exists((Join-Path $stray 'App'))) 'A linked destination cannot redirect installation'
Set-OfflineFixtureVersion '2.0.0.0'

& {
    Set-StrictMode -Version Latest
    $graph = Join-Path $EvidenceRoot 'graph'
    [void][IO.Directory]::CreateDirectory($graph)
    function Write-GraphNode([string] $Name, [string] $Child) {
        New-OfflineTestFramework (Join-Path $graph "$Name.appx") $architecture -Name $Name -Child $Child
    }
    Write-GraphNode 'Framework.Test' 'Middle'
    Write-GraphNode 'Middle' 'Leaf'
    $missing = $null
    try { $null = Get-OfflineFrameworks ([xml]$manifest) $graph $architecture } catch { $missing = $_ }
    Check ($missing -like '*Missing framework package Leaf*') 'Missing transitive dependencies fail before deployment'
    New-OfflineTestFramework (Join-Path $graph 'Leaf.appx') '' -Name 'Leaf' -FrameworkValue ' 1 '
    $implicit = @(Get-OfflineFrameworks ([xml]$manifest) $graph $architecture)
    Check ($implicit[0].Identity.ProcessorArchitecture -eq 'neutral') 'An omitted framework architecture resolves as neutral'
    $order = @(Get-OfflineFrameworks ([xml]$manifest) $graph $architecture | ForEach-Object { $_.Identity.Name })
    Check (($order -join ',') -eq 'Leaf,Middle,Framework.Test') 'All framework dependencies precede their consumers'
    Write-GraphNode 'Cycle' 'Cycle'
    $cycle = $null
    try { $null = Get-OfflineFrameworks ([xml]$manifest.Replace('Framework.Test','Cycle')) $graph $architecture } catch { $cycle = $_ }
    Check ($cycle -like '*Circular framework dependency*') 'Cyclic dependencies fail closed'
    New-OfflineTestFramework (Join-Path $graph 'Leaf2.appx') $architecture 'Leaf' '2.0.0.0'
    New-OfflineTestFramework (Join-Path $graph 'Unsigned.appx') $architecture 'Leaf' '3.0.0.0' -Unsigned
    New-OfflineTestFramework (Join-Path $graph 'NotFramework.appx') $architecture 'Leaf' '4.0.0.0' -NotFramework
    New-OfflineTestFramework (Join-Path $graph 'Resource.appx') $architecture 'Leaf' '5.0.0.0' -ResourceId 'scale'
    $rejected = $null
    try {
        $null = Get-OfflineFrameworks ([xml]$manifest) '' $architecture @{ 'Framework.Test'=(Join-Path $graph 'Unsigned.appx') }
    } catch { $rejected = $_ }
    Check ($rejected -like '*Invalid offline framework*') 'Strict explicit graphs reject an unsigned package without accessing a null manifest'
    Check (@(Get-DevPackageDependencies ([xml]'<Package><Dependencies><TargetDeviceFamily/></Dependencies></Package>')).Count -eq 0) 'TargetDeviceFamily alone needs no dependent frameworks'
    $high = '<PackageDependency Name="Leaf" Publisher="CN=Microsoft" MinVersion="2.0.0.0" />'
    foreach ($case in $manifest.Replace('</Dependencies>', $high + '</Dependencies>'), $manifest.Replace('<Dependencies>', '<Dependencies>' + $high)) {
        $resolved = @(Get-OfflineFrameworks ([xml]$case) $graph $architecture)
        Check ($resolved.Count -eq 3 -and $resolved[0].Identity.Version -eq '2.0.0.0') 'Select the highest compatible framework independent of declaration order'
    }
}

& {
    Set-StrictMode -Version Latest
    $dir = Join-Path $EvidenceRoot 'percent-layout'
    $archive = Join-Path $EvidenceRoot 'percent.msix'
    # Use distinct payloads to catch a silent exchange between literal and escaped names.
    $entries = [ordered]@{
        'a%252520b.txt' = 'a%2520b.txt'
        'a%2520b.txt' = 'a%20b.txt'
        'a%20b.txt' = 'a b.txt'
        'dir%2B/a%2Bb.txt' = 'dir+\a+b.txt'
        'dir%252B/a%252Bb.txt' = 'dir%2B\a%2Bb.txt'
        'v1%2Bspec/LICENSE' = 'v1+spec\LICENSE'
        'Text%20Document.txt' = 'Text Document.txt'
        'plain%25.txt' = 'plain%.txt'
        'case%20a.txt' = 'case a.txt'
        'case%2520A.txt' = 'case%20A.txt'
        'a%2520dir.txt' = 'a%20dir.txt'
        'a%20dir.txt/test.txt' = 'a dir.txt\test.txt'
        'literal%2F.txt' = 'literal%2F.txt'
    }
    $map = '<BlockMap>' + (($entries.Values | ForEach-Object { '<File Name="' + $_ + '"/>' }) -join '') + '</BlockMap>'
    $zip = [IO.Compression.ZipFile]::Open($archive, 'Create')
    try {
        foreach ($source in @($entries.Keys) + 'AppxBlockMap.xml') {
            $writer = [IO.StreamWriter]::new($zip.CreateEntry($source).Open())
            try { if ($source -eq 'AppxBlockMap.xml') { $writer.Write($map) } else { $writer.Write($source) } }
            finally { $writer.Dispose() }
        }
    } finally { $zip.Dispose() }
    Expand-DevPackageLayout $archive ($dir + '\')
    $names = [IO.Directory]::GetFiles($dir) | ForEach-Object { [IO.Path]::GetFileName($_) }
    Check ('case a.txt' -cin $names -and 'case%20A.txt' -cin $names) 'Physical names retain exact block map spelling'
    $restoredArchive = Join-Path $EvidenceRoot 'restored.zip'
    $restored = Join-Path $EvidenceRoot 'restored'
    [IO.Compression.ZipFile]::CreateFromDirectory($dir, $restoredArchive)
    Expand-DevPackageLayout $restoredArchive $restored
    foreach ($source in $entries.Keys) {
        Check ([IO.File]::ReadAllText((Join-Path $dir $entries[$source])) -ceq $source -and
            [IO.File]::ReadAllText((Join-Path $restored $entries[$source])) -ceq $source) "Raw and restored layouts retain the content for $source"
    }
    Check ([IO.Directory]::GetFiles($dir, '*', 'AllDirectories').Length -eq $entries.Count + 1) 'Restoration neither drops nor adds files'
    $zip = [IO.Compression.ZipFile]::Open($archive, 'Update')
    try { $null = $zip.CreateEntry('a b.txt') } finally { $zip.Dispose() }
    $conflicting = Join-Path $EvidenceRoot 'conflicting'
    $rejected = $null
    try { Expand-DevPackageLayout $archive $conflicting } catch { $rejected = $_ }
    Check ($rejected -like '*conflicting MSIX*' -and ![IO.Directory]::Exists($conflicting)) 'Conflicting sources are rejected before extraction'
}

# Exercise the real CI export path against inert native-image ZIPs. Recompiling
# is forbidden here: the payload must come from the existing upload package.
$fixture = Join-Path $EvidenceRoot 'export'
$scripts = Join-Path $fixture 'scripts'
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $scripts), ('FileSystem::' + (Join-Path $fixture 'src')) -Force
foreach ($name in @('New-OfflinePackage.ps1', 'Install-Offline.ps1', 'OfflineDeployment.ps1', 'DevBuildTools.ps1', 'TestBuildIdentity.ps1', 'Test-AppPackage.ps1')) {
    Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo "scripts/$name")) -Destination ('FileSystem::' + $scripts)
}
Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'LICENSE.txt')) -Destination ('FileSystem::' + $fixture)
[IO.File]::WriteAllText((Join-Path $fixture 'src/fixture.cs'), '// inert product source')
# Export identifies HEAD; keep this fixture independent of any enclosing checkout.
$emptyGitTemplate = Join-Path $EvidenceRoot 'empty-git-template'
[IO.Directory]::CreateDirectory($emptyGitTemplate) | Out-Null
& git -C $fixture init --quiet ("--template=$emptyGitTemplate")
if ($LASTEXITCODE) { throw 'Private offline fixture git init failed.' }
& git -C $fixture -c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgsign=false `
    -c "core.hooksPath=$emptyGitTemplate" commit --quiet --allow-empty -m 'Offline package fixture'
if ($LASTEXITCODE) { throw 'Private offline fixture commit failed.' }
& {
    . (Join-Path $scripts 'TestBuildIdentity.ps1')
    Get-TestSourceHashes Product
} | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $fixture 'sources.json')) -Encoding utf8
[IO.File]::WriteAllText((Join-Path $scripts 'Run-Dev.ps1'), "throw 'UNEXPECTED rebuild'")
& {
    # Execute only the actual output-directory initialization; this inspects
    # the real known-folder default without creating or writing a Desktop file.
    $outputAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $scripts 'New-OfflinePackage.ps1'), [ref]$null, [ref]$null)
    $outputParameter = $outputAst.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'OutputDirectory' }
    $outputGuard = $outputAst.Find({ param($node)
        $node -is [Management.Automation.Language.IfStatementAst] -and $node.Extent.Text.Contains("PSBoundParameters.ContainsKey('OutputDirectory')")
    }, $false)
    $outputResolve = $outputAst.Find({ param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left.Extent.Text -ceq '$OutputDirectory' -and $node.Right.Extent.Text.Contains('Resolve-DevFileSystemPath')
    }, $false)
    if (!$outputParameter -or !$outputResolve) { throw 'Missing actual offline output-directory initialization.' }
    $initialization = '[CmdletBinding()]param([string]$OutputDirectory = ' + $outputParameter.DefaultValue.Extent.Text + ')' + "`r`n" +
        $(if ($outputGuard) { $outputGuard.Extent.Text } else { '' }) + "`r`n" + $outputResolve.Extent.Text + "`r`n" + '$OutputDirectory'
    $defaultDirectory = [Environment]::GetFolderPath('Desktop')
    $defaultShadow = [IO.Path]::Combine([IO.Path]::GetFullPath($EvidenceRoot), 'default-output-shadow')
    [void][IO.Directory]::CreateDirectory($defaultShadow)
    $oldLocation = Get-Location
    $created = $false
    try {
        Set-Location -LiteralPath ('FileSystem::' + [IO.Path]::GetFullPath($EvidenceRoot))
        $driveName = [IO.Path]::GetPathRoot($defaultDirectory).TrimEnd(':','\')
        New-PSDrive -Name $driveName -PSProvider FileSystem -Root $defaultShadow -Scope Local | Out-Null
        $created = $true
        $defaultOutput = & ([scriptblock]::Create($initialization))
        Check ($defaultOutput -ceq [IO.Path]::GetFullPath($defaultDirectory)) 'Actual known-folder default output initialization stays native under a shadowed drive without writing the Desktop'
        $explicit = [IO.Path]::GetPathRoot($defaultDirectory) + 'owned-explicit-output'
        $explicitOutput = & ([scriptblock]::Create($initialization)) -OutputDirectory $explicit
        Check ($explicitOutput -ceq [IO.Path]::Combine($defaultShadow, 'owned-explicit-output')) 'Explicit offline output initialization retains exactly one user PSDrive mapping'
        $qualifiedOutput = & ([scriptblock]::Create($initialization)) -OutputDirectory ('FileSystem::' + $defaultDirectory)
        Check ($qualifiedOutput -ceq [IO.Path]::GetFullPath($defaultDirectory)) 'Explicit native offline output initialization stays physical under a shadowed drive without writing the Desktop'
    }
    finally {
        if ($created) { Remove-PSDrive -Name $driveName -Scope Local -Force }
        Set-Location -LiteralPath $oldLocation.Path
    }
}
function New-TestArchive([string] $Path, [hashtable] $Files) {
    $archive = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        foreach ($name in $Files.Keys) {
            $stream = $archive.CreateEntry($name).Open()
            try {
                if ($Files[$name] -is [byte[]]) { $bytes = $Files[$name] }
                else { $bytes = [Text.Encoding]::UTF8.GetBytes($Files[$name]) }
                $stream.Write($bytes, 0, $bytes.Length)
            } finally { $stream.Dispose() }
        }
    } finally { $archive.Dispose() }
}
function New-TestNativeImage([string] $Architecture) {
    $image = [byte[]]::new(512)
    $image[0] = 0x4d; $image[1] = 0x5a; $image[60] = 128
    $image[128] = 0x50; $image[129] = 0x45
    $machine = switch ($Architecture) { 'x86' { 0x014c } 'x64' { 0x8664 } 'ARM64' { 0xaa64 } }
    [BitConverter]::GetBytes([uint16]$machine).CopyTo($image, 132)
    $magic = if ($Architecture -eq 'x86') { 0x010b } else { 0x020b }
    [BitConverter]::GetBytes([uint16]$magic).CopyTo($image, 152)
    return ,$image
}
$image = New-TestNativeImage $architecture
function New-MarkdownPackagePayload([string] $Manifest, [byte[]] $Application, [byte[]] $Library) {
    $payload = @{
        'AppxManifest.xml' = $Manifest; 'Notepads.exe' = $Application; 'fixture.dll' = $Library
        'Notepads.Markdown.dll' = $Application; 'Notepads.Markdown.winmd' = 'Notepads.Markdown.MarkdownView'
        'Notepads.Markdown.pri' = 'inert resource fixture'; 'Notepads.Markdown/Themes/Generic.xaml' = 'inert template fixture'
        'ThirdPartyNotices/Notepads.Markdown/LICENSE' = 'inert module license fixture'
        'ThirdPartyNotices/Notepads.Markdown/NativeSvg/fixture/LICENSE' = 'inert upstream license fixture'
    }
    $noticesRoot = Join-Path $repo 'src/Notepads.App/ThirdPartyNotices/App'
    foreach ($notice in Get-ChildItem -Force -LiteralPath ('FileSystem::' + $noticesRoot) -Recurse -File) {
        $relative = $notice.FullName.Substring($noticesRoot.Length + 1).Replace('\', '/')
        $payload['ThirdPartyNotices/App/' + $relative] = 'inert application notice fixture'
    }
    return $payload
}

# Notice provenance is checked independently of the synthetic package contents.
# The source .gitattributes preserves original bytes and the recorded hashes.
$appNoticesRoot = Join-Path $repo 'src/Notepads.App/ThirdPartyNotices/App'
$appNoticeInventory = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $appNoticesRoot 'Inventory.json')) -Raw | ConvertFrom-Json
[xml]$appNoticeProject = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'src/Notepads.App/Notepads.App.csproj')) -Raw
[xml]$appNoticeVersions = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'Directory.Packages.props')) -Raw
$appDirectPackages = @($appNoticeProject.Project.ItemGroup.PackageReference.Include | Where-Object { $_ } | Sort-Object)
$appInventoryPackages = @($appNoticeInventory.Packages.Id | Sort-Object)
Check ($appNoticeInventory.Packages.Count -eq 10) 'Application notice inventory covers all ten direct packages'
Check (($appDirectPackages -join ',') -ceq ($appInventoryPackages -join ',')) 'Application notice inventory matches direct package references'
foreach ($packageNotice in $appNoticeInventory.Packages) {
    $selectedVersion = $appNoticeVersions.SelectSingleNode("//PackageVersion[@Include='$($packageNotice.Id)']").GetAttribute('Version')
    Check ($selectedVersion -ceq $packageNotice.Version) "Application notice version: $($packageNotice.Id)"
    foreach ($noticeFile in $packageNotice.Files) {
        Check ((Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $appNoticesRoot $noticeFile.Path))).Hash -ceq $noticeFile.Sha256) "Original application notice hash: $($noticeFile.Path)"
    }
}
Check ((Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $appNoticesRoot $appNoticeInventory.CopiedToolkit.LicensePath))).Hash -ceq
    $appNoticeInventory.CopiedToolkit.LicenseSha256) 'Copied Toolkit original MIT license hash'
foreach ($toolkitSource in $appNoticeInventory.CopiedToolkit.LocalFiles) {
    Check ((Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $repo $toolkitSource.Path))).Hash -ceq $toolkitSource.Sha256) "Copied Toolkit reviewed source hash: $($toolkitSource.Path)"
}

# Exercise the centrally selected MSIX SDK's actual PDB filtering. A cold Runner
# must not depend on a product restore or packages left by another CI job.
$symbolRoot = Join-Path $EvidenceRoot 'symbols'
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $symbolRoot) -Force
[xml]$versions = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'Directory.Packages.props')) -Raw
$msixVersion = [string]$versions.Project.PropertyGroup.MicrosoftWindowsSdkBuildToolsMSIXPackageVersion
if (!$msixVersion) { throw 'The central MSIX SDK version is missing.' }
$packageRoot = [IO.Path]::GetFullPath((Join-Path $symbolRoot 'packages'))
$restoreProject = Join-Path $symbolRoot 'RestoreMsix.csproj'
$restoreText = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
    <RestoreFallbackFolders>clear</RestoreFallbackFolders>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Windows.SDK.BuildTools.MSIX" Version="MSIX_VERSION" />
  </ItemGroup>
</Project>
'@
[IO.File]::WriteAllText($restoreProject, $restoreText.Replace('MSIX_VERSION', [Security.SecurityElement]::Escape($msixVersion)))
$restoreLogPath = Join-Path $symbolRoot 'restore.log'
$restoreCode = Invoke-DevNativeLogged 'dotnet' @('restore', $restoreProject, '--packages', $packageRoot, '--verbosity', 'minimal') $restoreLogPath
$restoreLog = [IO.File]::ReadAllText($restoreLogPath)
if ($restoreCode) { throw "The isolated MSIX SDK restore failed ($restoreCode): $restoreLog" }
$msixTargets = Join-Path $packageRoot "microsoft.windows.sdk.buildtools.msix/$msixVersion/build/Microsoft.Windows.SDK.BuildTools.MSIX.Packaging.targets"
Check (Test-Path -LiteralPath ('FileSystem::' + $msixTargets) -PathType Leaf) "The isolated restore supplies the centrally selected MSIX SDK $msixVersion"
# A successful fallback hit does not populate --packages. Exercise that real
# NuGet behavior with only a private local feed/fallback, then verify the exact
# temporary project above uses NuGet's clear sentinel to populate its own cache.
# Normal SDK restore keeps the user's package sources, including enterprise feeds.
& {
    # Keep target paths no longer than the main cache for PowerShell 5.1.
    $fixtureRoot = Join-Path $symbolRoot 'f'
    $feed = Join-Path $fixtureRoot 'feed'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $feed) -Force
    $packageId = 'microsoft.windows.sdk.buildtools.msix'
    Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $packageRoot "$packageId/$msixVersion/$packageId.$msixVersion.nupkg")) -Destination ('FileSystem::' + $feed)
    $config = Join-Path $fixtureRoot 'NuGet.Config'
    $configText = '<configuration><packageSources><clear /><add key="private-local-feed" value="' +
        [Security.SecurityElement]::Escape($feed) + '" /></packageSources><fallbackPackageFolders><clear />' +
        '<add key="private-fallback" value="' + [Security.SecurityElement]::Escape($packageRoot) +
        '" /></fallbackPackageFolders></configuration>'
    [IO.File]::WriteAllText($config, $configText)
    foreach ($isolated in @($false, $true)) {
        $name = if ($isolated) { 'isolated' } else { 'fallback-control' }
        $directory = Join-Path $fixtureRoot ([int]$isolated)
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + $directory) -Force
        $project = Join-Path $directory 'RestoreMsix.csproj'
        $packages = Join-Path $directory 'p'
        $projectText = $restoreText.Replace('MSIX_VERSION', [Security.SecurityElement]::Escape($msixVersion))
        if (!$isolated) { $projectText = $projectText.Replace('<RestoreFallbackFolders>clear</RestoreFallbackFolders>', '') }
        [IO.File]::WriteAllText($project, $projectText)
        $logPath = Join-Path $directory 'restore.log'
        $code = Invoke-DevNativeLogged 'dotnet' @('restore', $project, '--packages', $packages, '--configfile', $config, '--verbosity', 'minimal') $logPath
        $log = [IO.File]::ReadAllText($logPath)
        if ($code) { throw "The private MSIX fallback fixture failed ($name, $code): $log" }
        $targets = Join-Path $packages "$packageId/$msixVersion/build/Microsoft.Windows.SDK.BuildTools.MSIX.Packaging.targets"
        Check ((Test-Path -LiteralPath ('FileSystem::' + $targets) -PathType Leaf) -eq $isolated) "MSIX fallback fixture owns its extracted targets only with the clear sentinel: $name"
        $assets = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $directory 'obj/project.assets.json')) -Raw | ConvertFrom-Json
        $fallbackListed = @($assets.packageFolders.PSObject.Properties | Where-Object {
            $_.Name.TrimEnd('\', '/') -ieq $packageRoot.TrimEnd('\', '/')
        }).Count -ne 0
        Check ($fallbackListed -ne $isolated) "MSIX restore package folders respect the temporary project's fallback isolation: $name"
    }
}
[xml]$sdk = Get-Content -LiteralPath ('FileSystem::' + $msixTargets) -Raw
foreach ($mapping in @(
    @{ Target = '_GenerateAppxSymbolPackage'; Input = '@(PDBPayload)' },
    @{ Target = '_GenerateAppxUploadSymbolPackage'; Input = '@(PDBUploadPayload)' }
)) {
    $target = @($sdk.Project.Target | Where-Object Name -eq $mapping.Target)
    Check ($target.Count -eq 1 -and $target[0].WinAppSdkGenerateAppxSymbolPackage.InputPdbs -ceq $mapping.Input) "The selected SDK consumes $($mapping.Input) for $($mapping.Target)"
}
$symbolProject = Join-Path $symbolRoot 'Symbols.proj'
$symbolText = @'
<Project>
  <PropertyGroup>
    <Configuration>Production</Configuration>
    <PublishAot>true</PublishAot>
    <IncludePublishItemsOutputGroup>true</IncludePublishItemsOutputGroup>
    <TargetPlatformMinVersion>10.0.22000.0</TargetPlatformMinVersion>
    <TargetPlatformVersion>10.0.26100.0</TargetPlatformVersion>
    <AppxSymbolPackageEnabled>true</AppxSymbolPackageEnabled>
    <BuildAppxSideloadPackageForUap>true</BuildAppxSideloadPackageForUap>
    <BuildAppxUploadPackageForUap>true</BuildAppxUploadPackageForUap>
    <NotepadsMarkdownBuildRoot>BUILD_ROOT</NotepadsMarkdownBuildRoot>
    <SymbolCalculations>_CalculateInputsForGenerateAppxPackageRecipe;_CalculateInputsForGenerateAppxUploadPackageRecipe</SymbolCalculations>
    <SymbolCalculations Condition="'$(ReverseOrder)' == 'true'">_CalculateInputsForGenerateAppxUploadPackageRecipe;_CalculateInputsForGenerateAppxPackageRecipe</SymbolCalculations>
  </PropertyGroup>
  <Import Project="CONSUMER_TARGETS" Condition="'$(WithoutConsumer)' != 'true'" />
  <Import Project="MSIX_TARGETS" />
  <ItemGroup>
    <AppxPackagePayload Include="managed.pdb">
      <NearestTargetFramework>net10.0</NearestTargetFramework><OutputGroup>DebugSymbolsProjectOutputGroup</OutputGroup><TargetPath>managed.pdb</TargetPath>
    </AppxPackagePayload>
    <AppxUploadPackagePayload Include="@(AppxPackagePayload)" />
    <AppxPackagePayload Include="$(NotepadsMarkdownNativeDir)Notepads.Markdown.pdb" Condition="'$(ExistingNativeSymbol)' == 'true'">
      <NearestTargetFramework></NearestTargetFramework><OutputGroup>DebugSymbolsProjectOutputGroup</OutputGroup><TargetPath>Notepads.Markdown.pdb</TargetPath>
    </AppxPackagePayload>
    <AppxUploadPackagePayload Include="$(NotepadsMarkdownNativeDir)Notepads.Markdown.pdb" Condition="'$(ExistingNativeSymbol)' == 'true'">
      <NearestTargetFramework></NearestTargetFramework><OutputGroup>DebugSymbolsProjectOutputGroup</OutputGroup><TargetPath>Notepads.Markdown.pdb</TargetPath>
    </AppxUploadPackagePayload>
  </ItemGroup>
  <Target Name="Verify" DependsOnTargets="$(SymbolCalculations)">
    <PropertyGroup><ExpectedSymbolCount Condition="'$(ExpectedSymbolCount)' == ''">1</ExpectedSymbolCount></PropertyGroup>
    <Error Condition="'@(PDBPayload->Count())' != '$(ExpectedSymbolCount)' or '@(PDBUploadPayload->Count())' != '$(ExpectedSymbolCount)'" Text="Both SDK PDB inputs must contain exactly the matching native symbol." />
    <Error Condition="'$(ExpectedSymbolCount)' == '1' and ('@(PDBPayload)' != '$(NotepadsMarkdownNativeDir)Notepads.Markdown.pdb' or '@(PDBUploadPayload)' != '$(NotepadsMarkdownNativeDir)Notepads.Markdown.pdb')" Text="The SDK PDB inputs must use this architecture's native output." />
    <Error Condition="'$(ExpectedSymbolCount)' == '1' and ('@(PDBPayload->'%(TargetPath)')' != 'Notepads.Markdown.pdb' or '@(PDBUploadPayload->'%(TargetPath)')' != 'Notepads.Markdown.pdb')" Text="The native PDB must retain its symbol package name." />
    <Error Condition="'@(AppxPackagePayload)' != '' or '@(AppxUploadPackagePayload)' != ''" Text="The SDK must remove all PDBs from installed package payloads." />
    <ItemGroup><_PdbContent Include="@(Content)" Condition="'%(Extension)' == '.pdb'" /></ItemGroup>
    <Error Condition="'@(_PdbContent)' != ''" Text="The native PDB must not be ordinary Content." />
  </Target>
</Project>
'@
$symbolText = $symbolText.Replace('BUILD_ROOT', [Security.SecurityElement]::Escape((Join-Path $symbolRoot 'build') + '\'))
$symbolText = $symbolText.Replace('CONSUMER_TARGETS', [Security.SecurityElement]::Escape((Join-Path $repo 'src/Notepads.Markdown/build/Notepads.Markdown.Consumer.targets')))
$symbolText = $symbolText.Replace('MSIX_TARGETS', [Security.SecurityElement]::Escape($msixTargets))
[IO.File]::WriteAllText($symbolProject, $symbolText)
foreach ($target in @('x86', 'x64', 'ARM64')) {
    $nativePlatform = if ($target -eq 'x86') { 'Win32' } else { $target }
    $native = Join-Path $symbolRoot "build/native/production/$nativePlatform/Release/bin"
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $native) -Force
    [IO.File]::WriteAllText((Join-Path $native 'Notepads.Markdown.pdb'), 'inert native symbol input')
}
foreach ($probe in @(
    @{ Name = 'x86'; Arguments = @('/p:Platform=x86') },
    @{ Name = 'x64'; Arguments = @('/p:Platform=x64') },
    @{ Name = 'ARM64'; Arguments = @('/p:Platform=ARM64') },
    @{ Name = 'reverse-order'; Arguments = @('/p:Platform=ARM64', '/p:ReverseOrder=true') },
    @{ Name = 'existing-native'; Arguments = @('/p:Platform=ARM64', '/p:ExistingNativeSymbol=true') },
    @{ Name = 'without-consumer'; Arguments = @('/p:Platform=ARM64', '/p:WithoutConsumer=true', '/p:ExpectedSymbolCount=0') },
    @{ Name = 'design-time'; Arguments = @('/p:Platform=ARM64', '/p:DesignTimeBuild=true', '/p:ExpectedSymbolCount=0') },
    @{ Name = 'symbols-disabled'; Arguments = @('/p:Platform=ARM64', '/p:AppxSymbolPackageEnabled=false', '/p:ExpectedSymbolCount=0') },
    @{ Name = 'packaging-disabled'; Arguments = @('/p:Platform=ARM64', '/p:BuildAppxSideloadPackageForUap=false', '/p:BuildAppxUploadPackageForUap=false', '/p:ExpectedSymbolCount=0') },
    @{ Name = 'missing-pdb'; Arguments = @('/p:Platform=ARM64', "/p:NotepadsMarkdownBuildRoot=$symbolRoot/missing/"); Error = 'The matching Notepads.Markdown native PDB must build before symbol packaging.' }
)) {
    $arguments = $probe.Arguments
    $logPath = Join-Path $symbolRoot ($probe.Name + '.log')
    $code = Invoke-DevNativeLogged 'dotnet' (@('msbuild', $symbolProject, '/nologo', '/t:Verify', '/v:minimal') + $arguments) $logPath
    $text = [IO.File]::ReadAllText($logPath)
    Check (($probe.Error -and $code -ne 0 -and $text.Contains($probe.Error)) -or (!$probe.Error -and $code -eq 0)) "SDK Markdown symbol inputs: $($probe.Name) ($text)"
}

$symbolPath = Join-Path $symbolRoot 'complete.appxsym'
$completeSymbols = @{ 'Notepads.pdb' = 'inert application PDB'; 'WinUIEditor.pdb' = 'inert editor PDB'; 'Notepads.Markdown.pdb' = 'inert Markdown PDB' }
New-TestArchive $symbolPath $completeSymbols
$symbolBytes = [IO.File]::ReadAllBytes($symbolPath)
$payloadManifest = $manifest.Replace('<PackageDependency Name="Framework.Test" Publisher="CN=Microsoft" MinVersion="1.0.0.0" />',
    '<PackageDependency Name="Microsoft.UI.Xaml.2.8" Publisher="CN=Microsoft" MinVersion="1.0.0.0" /><PackageDependency Name="Microsoft.VCLibs.140.00" Publisher="CN=Microsoft" MinVersion="1.0.0.0" /><PackageDependency Name="Microsoft.Services.Store.Engagement" Publisher="CN=Microsoft" MinVersion="1.0.0.0" />')

# A correct manifest alone cannot prove that native DLLs match its architecture.
# Exercise the actual package validator with mixed-machine and missing-framework
# payloads as well as valid PE32/PE32+ images for every shipping architecture.
foreach ($target in @('x86', 'x64', 'ARM64')) {
    foreach ($case in @('valid', 'wrong-dll', 'wrong-header', 'managed-dll', 'missing-winui', 'missing-vclibs', 'missing-engagement',
        'windows-10-minimum', 'newer-windows-minimum', 'wrong-device-family', 'extra-device-family',
        'missing-markdown-dll', 'missing-markdown-winmd', 'missing-markdown-pri', 'missing-markdown-template',
        'missing-markdown-license', 'missing-markdown-notices', 'markdown-diagnostics',
        'missing-app-notice', 'missing-toolkit-notice', 'missing-store-redist', 'missing-notice-inventory', 'empty-app-notice',
        'store-broker-file', 'store-broker-file-mixed-case', 'store-broker-file-nested',
        'store-fulltrust-extension', 'store-fulltrust-capability')) {
        $targetManifest = $payloadManifest.Replace("ProcessorArchitecture=`"$architecture`"", "ProcessorArchitecture=`"$target`"")
        $targetImage = New-TestNativeImage $target
        $library = New-TestNativeImage $target
        $expectedError = ''
        switch ($case) {
            'windows-10-minimum' {
                $targetManifest = $targetManifest.Replace('MinVersion="10.0.22000.0"', 'MinVersion="10.0.19041.0"')
                $expectedError = '*Unexpected minimum Windows version*'
            }
            'newer-windows-minimum' {
                $targetManifest = $targetManifest.Replace('MinVersion="10.0.22000.0"', 'MinVersion="10.0.22621.0"')
                $expectedError = '*Unexpected minimum Windows version*'
            }
            'wrong-device-family' {
                $targetManifest = $targetManifest.Replace('Name="Windows.Desktop"', 'Name="Windows.Universal"')
                $expectedError = '*Unexpected minimum Windows version*'
            }
            'extra-device-family' {
                $targetManifest = $targetManifest.Replace('</Dependencies>', '<TargetDeviceFamily Name="Windows.Universal" MinVersion="10.0.22000.0" /></Dependencies>')
                $expectedError = '*Unexpected minimum Windows version*'
            }
            'wrong-dll' {
                $other = if ($target -eq 'x86') { 'x64' } else { 'x86' }
                $library = New-TestNativeImage $other
                $expectedError = '*Native image architecture does not match*fixture.dll*'
            }
            'wrong-header' {
                $library[153] = if ($target -eq 'x86') { 2 } else { 1 }
                $expectedError = '*Invalid optional header*fixture.dll*'
            }
            'managed-dll' {
                $directory = if ($target -eq 'x86') { 96 } else { 112 }
                $library[152 + $directory + 14 * 8] = 1
                $expectedError = '*Managed image in Native AOT package*fixture.dll*'
            }
        }
        if ($case -in @('missing-winui', 'missing-vclibs', 'missing-engagement')) {
            $dependency = switch ($case) {
                'missing-winui' { 'Microsoft.UI.Xaml.2.8' }
                'missing-vclibs' { 'Microsoft.VCLibs.140.00' }
                'missing-engagement' { 'Microsoft.Services.Store.Engagement' }
            }
            $targetManifest = $targetManifest.Replace("<PackageDependency Name=`"$dependency`" Publisher=`"CN=Microsoft`" MinVersion=`"1.0.0.0`" />", '')
            $expectedError = '*Missing native framework dependency*'
        }
        $package = Join-Path $fixture "$target-$case.msix"
        $assets = New-MarkdownPackagePayload $targetManifest $targetImage $library
        if ($case -in @('missing-app-notice', 'missing-toolkit-notice', 'missing-store-redist', 'missing-notice-inventory', 'empty-app-notice')) {
            $noticePath = switch ($case) {
                'missing-app-notice' { 'UTF.Unknown/MPL-1.1.txt' }
                'missing-toolkit-notice' { 'WindowsCommunityToolkit.Source/License.md' }
                'missing-store-redist' { 'Microsoft.Services.Store.Engagement/Redist.txt' }
                'missing-notice-inventory' { 'Inventory.json' }
                'empty-app-notice' { 'CommunityToolkit.Common/ThirdPartyNotices.txt' }
            }
            $noticePath = 'ThirdPartyNotices/App/' + $noticePath
            if ($case -eq 'empty-app-notice') { $assets[$noticePath] = '' }
            else { $assets.Remove($noticePath) }
            $expectedError = '*Missing or empty application third-party notice*'
        }
        if ($case -like 'missing-markdown-*') {
            $missing = switch ($case) {
                'missing-markdown-dll' { 'Notepads.Markdown.dll' }
                'missing-markdown-winmd' { 'Notepads.Markdown.winmd' }
                'missing-markdown-pri' { 'Notepads.Markdown.pri' }
                'missing-markdown-template' { 'Notepads.Markdown/Themes/Generic.xaml' }
                'missing-markdown-license' { 'ThirdPartyNotices/Notepads.Markdown/LICENSE' }
                'missing-markdown-notices' { 'ThirdPartyNotices/Notepads.Markdown/NativeSvg/fixture/LICENSE' }
            }
            $assets.Remove($missing)
            $expectedError = '*Missing Markdown*'
        }
        if ($case -eq 'markdown-diagnostics') {
            $assets['Notepads.Markdown.winmd'] = 'Notepads.Markdown.CoreValidationProbe'
            $expectedError = '*Markdown diagnostics leaked*'
        }
        if ($case -like 'store-*') {
            switch ($case) {
                'store-broker-file' { $assets['Notepads.DocumentAssets.exe'] = $targetImage }
                'store-broker-file-mixed-case' { $assets['notepads.documentassets.exe'] = $targetImage }
                'store-broker-file-nested' { $assets['tools/Notepads.DocumentAssets.exe'] = $targetImage }
                'store-fulltrust-extension' {
                    $assets['AppxManifest.xml'] = $targetManifest.Replace('</Extensions>', '<Extension Category="windows.fullTrustProcess" /></Extensions>')
                }
                'store-fulltrust-capability' {
                    $assets['AppxManifest.xml'] = $targetManifest.Replace('</Capabilities>', '<Capability Name="runFullTrust" /></Capabilities>')
                }
            }
            $expectedError = '*forbidden in Store uploads*'
        }
        New-TestArchive $package $assets
        if ($case -like 'store-*') {
            $upload = Join-Path $fixture "$target-$case.msixupload"
            New-TestArchive $upload @{ 'app.msix' = [IO.File]::ReadAllBytes($package); 'app.appxsym' = $symbolBytes }
            $package = $upload
        }
        $failure = $null
        try { & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $package) -ExpectedArchitectures $target | Out-Null }
        catch { $failure = $_ }
        Check ((!$expectedError -and !$failure) -or
            ($expectedError -and $failure -and $failure.Exception.Message -like $expectedError)) "Native package validation: $target/$case ($failure)"
        if ($case -eq 'valid') {
            & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $package) -ExpectedArchitectures $target -ExpectedVersion '2.0' | Out-Null
            $versionFailure = $null
            try { & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $package) -ExpectedVersion '2.0.1' | Out-Null }
            catch { $versionFailure = $_ }
            Check ($versionFailure -and $versionFailure.Exception.Message -like '*does not match expected version*') "Explicit expected package version rejects a mismatched main application: $target"
            Push-Location -LiteralPath ('FileSystem::' + (Split-Path -Parent $package))
            try {
                $leaf = [IO.Path]::GetFileName($package)
                $qualifiedResult = & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $leaf) -ExpectedArchitectures $target
                Check ($qualifiedResult -like "PASS: $leaf contains*" -and $qualifiedResult -notlike '*FileSystem::*') "Filesystem-qualified package names use the resolved native leaf: $target"
                $extendedResult = & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::\\?\' + $package) -ExpectedArchitectures $target
                Check ($extendedResult -like "PASS: $leaf contains*" -and $extendedResult -notlike '*FileSystem::*') "Extended package aliases use the same validated native package and leaf: $target"
                $nativeDrive = Get-PSDrive -Name ([IO.Path]::GetPathRoot($package).Substring(0, 1))
                $nativeDriveLocation = $nativeDrive.CurrentLocation
                $nativeDriveInput = 'FileSystem::' + $nativeDrive.Name + ':' + $leaf
                # Provider-direct location, PSDrive current location and process
                # cwd are independent. Verify the native drive cache without
                # mutating caller state, then validate an owned non-root PSDrive.
                $nativeDriveExpected = [IO.Path]::GetFullPath([IO.Path]::Combine($nativeDrive.Root, $nativeDriveLocation, $leaf))
                Check ((Resolve-DevFileSystemPath $nativeDriveInput) -ceq $nativeDriveExpected) "Provider-qualified native drive-relative package path uses its PowerShell drive cache: $target"
                $providerDirectLocation = (Get-Location).Path
                $outerProcessCwd = [Environment]::CurrentDirectory
                & {
                    $driveFixtureRoot = [IO.Path]::Combine($EvidenceRoot, 'drive-relative-' + $target)
                    $ownedDriveRoot = [IO.Path]::Combine($driveFixtureRoot, 'root[1]`tick')
                    $ownedSubdir = 'cwd[1]`tick'
                    $ownedDriveCwd = [IO.Path]::Combine($ownedDriveRoot, $ownedSubdir)
                    $ownedProviderDirectCwd = [IO.Path]::Combine($driveFixtureRoot, 'provider-direct')
                    $ownedProcessCwd = [IO.Path]::Combine($driveFixtureRoot, 'process-cwd')
                    $ownedWildcardSibling = [IO.Path]::Combine($ownedDriveRoot, 'cwd1`tick')
                    $ownedUnescapedSibling = [IO.Path]::Combine($ownedDriveRoot, 'cwd[1]tick')
                    foreach ($directory in @($ownedDriveCwd, $ownedProviderDirectCwd, $ownedProcessCwd, $ownedWildcardSibling, $ownedUnescapedSibling)) {
                        [void][IO.Directory]::CreateDirectory($directory)
                    }
                    $ownedLeaf = $target + '-drive-valid[1]`tick.msix'
                    $ownedPackage = [IO.Path]::GetFullPath([IO.Path]::Combine($ownedDriveCwd, $ownedLeaf))
                    $sourceBytes = [IO.File]::ReadAllBytes($package)
                    [IO.File]::Copy($package, $ownedPackage, $true)
                    Check ([Convert]::ToBase64String([IO.File]::ReadAllBytes($ownedPackage)) -ceq [Convert]::ToBase64String($sourceBytes)) "Owned drive-relative package retains exact fixture bytes: $target"
                    foreach ($decoyDirectory in @($ownedDriveRoot, $ownedProviderDirectCwd, $ownedProcessCwd, $ownedWildcardSibling, $ownedUnescapedSibling)) {
                        [IO.File]::WriteAllText([IO.Path]::Combine($decoyDirectory, $ownedLeaf), 'INVALID DECOY PACKAGE')
                    }
                    $ownedDrive = @('Q', 'R', 'S', 'T', 'U', 'V', 'W', 'X', 'Y', 'Z') |
                        Where-Object { !(Get-PSDrive -Name $_ -ErrorAction SilentlyContinue) -and ![IO.Directory]::Exists($_ + ':\') } |
                        Select-Object -First 1
                    if (!$ownedDrive) {
                        $ownedDrive = @('Q', 'R', 'S', 'T', 'U', 'V', 'W', 'X', 'Y', 'Z') |
                            Where-Object { !(Get-PSDrive -Name $_ -ErrorAction SilentlyContinue) } |
                            Select-Object -First 1
                    }
                    if (!$ownedDrive) { throw 'No vacant letter for the private offline drive-relative package fixture.' }
                    $ownedDriveCreated = $false
                    try {
                        New-PSDrive -Name $ownedDrive -PSProvider FileSystem -Root $ownedDriveRoot -Scope Local | Out-Null
                        $ownedDriveCreated = $true
                        [Environment]::CurrentDirectory = $ownedProcessCwd
                        foreach ($context in @('owned-drive', 'provider-direct', 'registry')) {
                            if ($context -eq 'owned-drive') { Set-Location -LiteralPath ($ownedDrive + ':\' + $ownedSubdir) }
                            elseif ($context -eq 'provider-direct') { Set-Location -LiteralPath ('FileSystem::' + $ownedProviderDirectCwd) }
                            else { Set-Location -LiteralPath 'HKLM:\SOFTWARE' }
                            # Keep only this fixture-owned drive at its exact non-root subdirectory.
                            (Get-PSDrive -Name $ownedDrive).CurrentLocation = $ownedSubdir
                            $current = Get-Location
                            $contextLocation = $current.Path
                            $correctContext = if ($context -eq 'owned-drive') { $null -ne $current.Drive -and $current.Drive.Name -ceq $ownedDrive -and $current.Provider.Name -eq 'FileSystem' }
                                elseif ($context -eq 'provider-direct') { $null -eq $current.Drive -and $current.Provider.Name -eq 'FileSystem' }
                                else { $current.Provider.Name -eq 'Registry' }
                            Check $correctContext "Drive-relative package fixture establishes context ($context): $target"
                            foreach ($prefix in @('', 'FileSystem::', 'Microsoft.PowerShell.Core\FileSystem::')) {
                                $driveRelative = $prefix + $ownedDrive + ':' + $ownedLeaf
                                $resolvedOwned = Resolve-DevFileSystemPath $driveRelative
                                Check ($resolvedOwned -ceq $ownedPackage) "Drive-relative package path resolves to owned non-root drive location ($context / $prefix): $target"
                                $driveResult = & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path $driveRelative -ExpectedArchitectures $target
                                Check ($driveResult -is [string] -and
                                    $driveResult.StartsWith("PASS: $ownedLeaf contains", [StringComparison]::Ordinal) -and
                                    !$driveResult.Contains('FileSystem::') -and
                                    (Get-Location).Path -ceq $contextLocation) "Provider-qualified drive-relative package uses its PowerShell drive location ($context / $prefix): $target"
                            }
                        }
                    }
                    finally {
                        Set-Location -LiteralPath $providerDirectLocation
                        [Environment]::CurrentDirectory = $outerProcessCwd
                        if ($ownedDriveCreated) { Remove-PSDrive -Name $ownedDrive -Scope Local -Force }
                    }
                }
                Check ((Get-Location).Path -ceq $providerDirectLocation -and
                    [Environment]::CurrentDirectory -ceq $outerProcessCwd -and
                    $ErrorActionPreference -ceq 'Stop' -and
                    (Get-PSDrive -Name $nativeDrive.Name).CurrentLocation -ceq $nativeDriveLocation) "Drive-relative package validation restores caller location, process cwd, preference and native drive cache: $target"
            }
            finally { Pop-Location }
            Push-Location 'HKLM:\SOFTWARE'
            try {
                $absoluteResult = & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $package) -ExpectedArchitectures $target
                Check ($absoluteResult -like "PASS: $leaf contains*" -and (Get-Location).Path -ceq 'HKLM:\SOFTWARE') "Absolute package validation from Registry restores caller provider: $target"
                $rootRelative = & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $package.Substring(2)) -ExpectedArchitectures $target
                Check ($rootRelative -like "PASS: $leaf contains*" -and (Get-Location).Path -ceq 'HKLM:\SOFTWARE') "Provider-qualified root-relative package uses the filesystem drive from Registry: $target"
                $providerFailure = $null
                try { & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path 'HKLM:\NotepadsMissingPackageFixture' | Out-Null }
                catch { $providerFailure = $_ }
                Check ($providerFailure -and $providerFailure.Exception.Message -like '*requires a filesystem path*') "Non-filesystem package paths fail before file access: $target"
                $unc = '\\notepads-invalid-fixture\share\app.msix'
                Check ((Resolve-DevFileSystemPath $unc) -ceq $unc) "UNC package paths normalize under FileSystem from Registry without share access: $target"
            }
            finally { Pop-Location }
            $namespaceDirectory = Join-Path (Split-Path -Parent $package) ('namespace-cwd-' + $target)
            [void][IO.Directory]::CreateDirectory($namespaceDirectory)
            Push-Location -LiteralPath ('FileSystem::\\?\' + $namespaceDirectory)
            try {
                $parentPackage = 'FileSystem::..\' + [IO.Path]::GetFileName($package)
                $parentResult = & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path $parentPackage -ExpectedArchitectures $target
                Check ($parentResult -like "PASS: $leaf contains*") "Native package validates qualified parent-relative input from an extended direct cwd: $target"
                $rootInput = '\' + $package.Substring([IO.Path]::GetPathRoot($package).Length)
                $rootResult = & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path $rootInput -ExpectedArchitectures $target
                Check ($rootResult -like "PASS: $leaf contains*") "Native package root-relative input uses the physical root from an extended direct cwd: $target"
                Push-Location -LiteralPath 'HKLM:\SOFTWARE'
                try {
                    $lastResult = & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path $parentPackage -ExpectedArchitectures $target
                    Check ($lastResult -like "PASS: $leaf contains*") "Native package uses canonical last-filesystem cwd after switching to Registry: $target"
                }
                finally { Pop-Location }
            }
            finally { Pop-Location }
            Push-Location -LiteralPath ('FileSystem::\\.\' + $namespaceDirectory)
            try {
                $deviceFailure = $null
                try { & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('..\' + [IO.Path]::GetFileName($package)) -ExpectedArchitectures $target | Out-Null }
                catch { $deviceFailure = $_ }
                Check ($deviceFailure -and $deviceFailure.Exception.Message -like '*requires a filesystem path*') "Native package relative path rejects device namespace cwd before archive access: $target"
                $absoluteDevice = & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $package) -ExpectedArchitectures $target
                Check ($absoluteDevice -like "PASS: $leaf contains*") "Explicit native package remains independent of a device namespace cwd: $target"
            }
            finally { Pop-Location }
        }
    }
}
# Publishing checks follow the actual upload -> bundle -> application structure.
# A complete archive for one architecture cannot hide another's missing PDB.
foreach ($case in @('complete', 'with-resources', 'missing-archive', 'unrelated-archive', 'missing-markdown',
    'empty-markdown', 'duplicate-markdown', 'invalid-archive', 'empty-archive', 'duplicate-archive',
    'multi-architecture', 'multi-architecture-missing-markdown')) {
    $caseRoot = Join-Path $symbolRoot $case
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $caseRoot) -Force
    $packages = @{}
    $uploadFiles = @{}
    $targets = if ($case -like 'multi-architecture*') { @('x86', 'ARM64') } else { @($architecture) }
    foreach ($target in $targets) {
        $stem = "app-$target"
        $application = Join-Path $caseRoot "$stem.msix"
        $targetManifest = $payloadManifest.Replace("ProcessorArchitecture=`"$architecture`"", "ProcessorArchitecture=`"$target`"")
        $targetImage = New-TestNativeImage $target
        New-TestArchive $application (New-MarkdownPackagePayload $targetManifest $targetImage $targetImage)
        $packages["$stem.msix"] = [IO.File]::ReadAllBytes($application)
        $files = $completeSymbols.Clone()
        if ($case -eq 'missing-markdown' -or ($case -eq 'multi-architecture-missing-markdown' -and $target -eq 'ARM64')) {
            $files.Remove('Notepads.Markdown.pdb')
        }
        if ($case -eq 'empty-markdown') { $files['Notepads.Markdown.pdb'] = '' }
        if ($case -eq 'duplicate-markdown') { $files['nested/Notepads.Markdown.pdb'] = 'ambiguous second PDB' }
        if ($case -eq 'empty-archive') { $files = @{} }
        $symbols = Join-Path $caseRoot "$stem.appxsym"
        New-TestArchive $symbols $files
        if ($case -ne 'missing-archive') { $uploadFiles["$stem.appxsym"] = [IO.File]::ReadAllBytes($symbols) }
        if ($case -eq 'unrelated-archive') {
            $uploadFiles.Remove("$stem.appxsym")
            $uploadFiles['unrelated.appxsym'] = $symbolBytes
        }
        if ($case -eq 'invalid-archive') { $uploadFiles["$stem.appxsym"] = 'invalid symbol ZIP' }
        if ($case -eq 'duplicate-archive') { $uploadFiles["nested/$stem.appxsym"] = $symbolBytes }
    }
    if ($case -eq 'with-resources') {
        $resource = Join-Path $caseRoot 'resources.msix'
        New-TestArchive $resource @{ 'AppxManifest.xml' = '<Package><Identity Name="Resource" ProcessorArchitecture="neutral" /></Package>' }
        $packages['resources.msix'] = [IO.File]::ReadAllBytes($resource)
    }
    $bundlePath = Join-Path $caseRoot 'app.msixbundle'
    New-TestArchive $bundlePath $packages
    $uploadFiles['app.msixbundle'] = [IO.File]::ReadAllBytes($bundlePath)
    $upload = Join-Path $caseRoot 'app.msixupload'
    New-TestArchive $upload $uploadFiles
    $failure = $null
    try { & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $upload) -ExpectedArchitectures $targets | Out-Null }
    catch { $failure = $_ }
    $expectedError = switch ($case) {
        'missing-archive' { '*Missing publishing symbols*' }
        'unrelated-archive' { '*Missing or ambiguous publishing symbols*' }
        'duplicate-archive' { '*Missing or ambiguous publishing symbols*' }
        'invalid-archive' { '*Invalid publishing symbols archive*' }
        { $_ -in 'missing-markdown', 'empty-markdown', 'duplicate-markdown', 'empty-archive', 'multi-architecture-missing-markdown' } { '*Missing, empty or ambiguous publishing symbol*' }
        default { '' }
    }
    Check ((!$expectedError -and !$failure) -or ($expectedError -and $failure -and $failure.Exception.Message -like $expectedError)) "Publishing symbol validation: $case ($failure)"
}

foreach ($case in @('resource-only', 'other-application-only')) {
    $caseRoot = Join-Path $symbolRoot $case
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $caseRoot) -Force
    $application = Join-Path $caseRoot 'app.msix'
    $assets = @{ 'AppxManifest.xml' = '<Package><Identity Name="Resource" ProcessorArchitecture="neutral" /></Package>' }
    if ($case -eq 'other-application-only') {
        $assets['AppxManifest.xml'] = "<Package><Identity Name=`"Other.App`" ProcessorArchitecture=`"$architecture`" /><Applications><Application Executable=`"Other.exe`" /></Applications></Package>"
        $assets['Other.exe'] = $image
    }
    New-TestArchive $application $assets
    $upload = Join-Path $caseRoot 'app.msixupload'
    New-TestArchive $upload @{ 'app.msix' = [IO.File]::ReadAllBytes($application); 'app.appxsym' = 'not a symbol ZIP' }
    $failure = $null
    # Omit ExpectedArchitectures so a resource-only upload cannot be rejected by
    # the architecture oracle while silently skipping all application symbols.
    try { & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $upload) | Out-Null }
    catch { $failure = $_ }
    Check ($failure -and $failure.Exception.Message -like '*No Notepads application package found in publishing upload*') "Publishing upload requires a main application before validating symbols: $case ($failure)"
}

foreach ($case in @('resource-root', 'other-application-root')) {
    $caseRoot = Join-Path $symbolRoot $case
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $caseRoot) -Force
    $assets = @{ 'AppxManifest.xml' = '<Package><Identity Name="Resource" ProcessorArchitecture="neutral" /></Package>' }
    if ($case -eq 'other-application-root') {
        $assets['AppxManifest.xml'] = "<Package><Identity Name=`"Other.App`" ProcessorArchitecture=`"$architecture`" /><Applications><Application Executable=`"Other.exe`" /></Applications></Package>"
        $assets['Other.exe'] = $image
    }
    $package = Join-Path $caseRoot 'standalone.msix'
    New-TestArchive $package $assets
    $failure = $null
    try { & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $package) | Out-Null }
    catch { $failure = $_ }
    Check (!$failure) "Root manifests remain valid in standalone application/resource packages: $case ($failure)"
    $upload = Join-Path $caseRoot 'malformed.msixupload'
    New-TestArchive $upload $assets
    $failure = $null
    try { & (Join-Path $repo 'scripts/Test-AppPackage.ps1') -Path ('FileSystem::' + $upload) | Out-Null }
    catch { $failure = $_ }
    Check ($failure -and $failure.Exception.Message -like '*Publishing upload must contain nested packages, not a root AppxManifest.xml*') "Publishing upload cannot bypass nested application and symbol checks with a root manifest: $case ($failure)"
}

foreach ($case in @('complete', 'complete-relative', 'complete-registry', 'complete-backslash', 'complete-forwardslash', 'complete-spaced-backslash', 'split-resources', 'wrong-architecture', 'wrong-bridge-architecture', 'unknown-source', 'lowercase-source', 'stale-source')) {
    $caseRoot = Join-Path $fixture $case
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $caseRoot)
    $app = Join-Path $caseRoot 'app.msix'
    $payload = New-MarkdownPackagePayload $payloadManifest $image $image
    $payload['Resource/Text%20Document.txt'] = 'template'
    $payload['Resource/Text%2520Document.txt'] = 'literal'
    $payload['ThirdPartyNotices/v1%2Bspec/LICENSE'] = 'notice'
    $payload['AppxBlockMap.xml'] = '<BlockMap><File Name="Resource\Text Document.txt"/><File Name="Resource\Text%20Document.txt"/><File Name="ThirdPartyNotices\v1+spec\LICENSE"/></BlockMap>'
    New-TestArchive $app $payload
    $bridge = Join-Path $caseRoot 'DocumentAssets'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $bridge)
    $otherArchitecture = if ($architecture -eq 'x64') { 'ARM64' } else { 'x64' }
    $bridgeImage = if ($case -eq 'wrong-bridge-architecture') { New-TestNativeImage $otherArchitecture } else { $image }
    [IO.File]::WriteAllBytes((Join-Path $bridge 'Notepads.DocumentAssets.exe'), $bridgeImage)
    foreach ($name in @('Microsoft.UI.Xaml.2.8', 'Microsoft.VCLibs.140.00', 'Microsoft.Services.Store.Engagement')) {
        New-OfflineTestFramework (Join-Path $caseRoot ($name + '.appx')) $architecture -Name $name
    }
    $bundleManifest = "<Bundle><Packages><Package Type=`"application`" Architecture=`"$architecture`" FileName=`"app.msix`" />{0}</Packages></Bundle>"
    if ($case -eq 'wrong-architecture') { $bundleManifest = $bundleManifest.Replace($architecture, 'unknown') }
    $resource = if ($case -eq 'split-resources') { '<Package Type="resource" Architecture="neutral" FileName="resources.msix" />' } else { '' }
    $bundlePath = Join-Path $caseRoot 'app.msixbundle'
    New-TestArchive $bundlePath @{ 'AppxMetadata/AppxBundleManifest.xml' = ($bundleManifest -f $resource); 'app.msix' = [IO.File]::ReadAllBytes($app) }
    New-TestArchive (Join-Path $caseRoot 'app.msixupload') @{ 'app.msixbundle' = [IO.File]::ReadAllBytes($bundlePath) }
    $destination = Join-Path $caseRoot $(if ($case -eq 'complete-spaced-backslash') { 'download with spaces' } else { 'download' })
    if ($case -like '*backslash') { $destination += '\' }
    if ($case -eq 'complete-forwardslash') { $destination += '/' }
    if ($case -eq 'stale-source') { [IO.File]::WriteAllText((Join-Path $fixture 'src/fixture.cs'), '// changed source') }
    $sourceReceiptPath = Join-Path $fixture 'sources.json'
    $sourceReceiptBytes = [IO.File]::ReadAllBytes($sourceReceiptPath)
    if ($case -in @('unknown-source', 'lowercase-source')) {
        $sourceReceipt = Get-Content -LiteralPath ('FileSystem::' + $sourceReceiptPath) -Raw | ConvertFrom-Json
        $changedReceipt = [ordered]@{}
        foreach ($property in $sourceReceipt.PSObject.Properties) { $changedReceipt[$property.Name] = $property.Value }
        $firstSourceName = @($sourceReceipt.PSObject.Properties)[0].Name
        if ($case -eq 'unknown-source') {
            $changedReceipt.Remove($firstSourceName)
            $changedReceipt['unexpected.cs'] = $null
        } else { $changedReceipt[$firstSourceName] = ([string]$changedReceipt[$firstSourceName]).ToLowerInvariant() }
        $changedReceipt | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + $sourceReceiptPath) -Encoding utf8
    }
    $failure = $null
    try {
        if ($case -eq 'complete-relative') {
            Push-Location -LiteralPath ('FileSystem::' + $caseRoot)
            try {
                $export = & {
                    Set-StrictMode -Version Latest
                    & (Join-Path $scripts 'New-OfflinePackage.ps1') -PackageRoot '.' -Platform $architecture -OutputDirectory 'download' -AsDirectory
                }
            }
            finally { Pop-Location }
        }
        elseif ($case -eq 'complete-registry') {
            Push-Location 'HKLM:\SOFTWARE'
            try {
                $export = & (Join-Path $scripts 'New-OfflinePackage.ps1') -PackageRoot ('FileSystem::' + $caseRoot) -Platform $architecture -OutputDirectory ('FileSystem::' + $destination) -AsDirectory
                if ((Get-Location).Path -cne 'HKLM:\SOFTWARE') { throw 'Offline export did not restore caller provider.' }
            }
            finally { Pop-Location }
        }
        else { $export = & (Join-Path $scripts 'New-OfflinePackage.ps1') -PackageRoot ('FileSystem::' + $caseRoot) -Platform $architecture -OutputDirectory ('FileSystem::' + $destination) -AsDirectory }
    }
    catch { $failure = $_ }
    finally { [IO.File]::WriteAllBytes($sourceReceiptPath, $sourceReceiptBytes) }
    if ($case -like 'complete*') {
        Check (!$failure -and [IO.Path]::GetFullPath($export).TrimEnd('\', '/') -ceq [IO.Path]::GetFullPath($destination).TrimEnd('\', '/') -and (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $destination 'Start.cmd')))) "CI export creates a ready-to-extract installer without rebuilding ($failure)"
        $testedLauncher = Join-Path $EvidenceRoot 'launcher/ZIP [2]/Start.cmd'
        Check ([Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $destination 'Start.cmd'))) -ceq
            [Convert]::ToBase64String([IO.File]::ReadAllBytes($testedLauncher))) 'Exported Start.cmd matches the byte stream exercised by cmd.exe'
        Check ([Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $destination "App/$architecture/Notepads.exe"))) -ceq
            [Convert]::ToBase64String($image)) 'CI export preserves the native application payload bytes'
        $offlineApp = Join-Path $destination "App/$architecture"
        $listed = ([IO.File]::ReadAllText((Join-Path $destination 'bundle.json')) | ConvertFrom-Json).Files.Path
        foreach ($item in @{'Resource/Text Document.txt'='template'; 'Resource/Text%20Document.txt'='literal'; 'ThirdPartyNotices/v1+spec/LICENSE'='notice'}.GetEnumerator()) {
            Check ([IO.File]::ReadAllText((Join-Path $offlineApp $item.Key)) -ceq $item.Value -and
                "App/$architecture/$($item.Key)" -cin $listed) "CI export and receipt agree on the physical path $($item.Key)"
        }
        [xml]$offlineManifest = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $offlineApp 'AppxManifest.xml')) -Raw
        Check ($offlineManifest.Package.Properties.PublisherDisplayName -ceq 'Jiaqi (0x7c13) Liu') 'Offline layout retains the author credit outside the Store'
        Check ((Test-Path -LiteralPath ('FileSystem::' + (Join-Path $offlineApp 'Notepads.DocumentAssets.exe'))) -and
            @($offlineManifest.Package.Capabilities.ChildNodes | Where-Object Name -eq 'runFullTrust').Count -eq 1 -and
            @($offlineManifest.Package.Applications.Application.Extensions.ChildNodes |
                Where-Object Category -eq 'windows.fullTrustProcess').Count -eq 1) 'Only the offline layout receives the bridge and full-trust activation'
        & (Join-Path $destination 'Install.ps1') -CheckOnly -Platform $architecture | Out-Null
        if ($case -eq 'complete') {
            $physicalShadow = Join-Path $caseRoot 'native-consumer-shadow'
            $physicalOutput = Join-Path $caseRoot 'native-consumer-download'
            $brokerLayout = Join-Path $caseRoot 'native-broker-layout'
            $brokerExecutable = Join-Path $caseRoot 'native-broker.exe'
            foreach ($directory in @($physicalShadow, $brokerLayout)) { [void][IO.Directory]::CreateDirectory($directory) }
            [IO.File]::WriteAllText([IO.Path]::Combine($brokerLayout, 'AppxManifest.xml'), $manifest)
            [IO.File]::WriteAllBytes($brokerExecutable, $image)
            & {
                $oldLocation = Get-Location
                $created = $false
                try {
                    Set-Location -LiteralPath ('FileSystem::' + $caseRoot)
                    $driveName = [IO.Path]::GetPathRoot($caseRoot).TrimEnd(':','\')
                    New-PSDrive -Name $driveName -PSProvider FileSystem -Root $physicalShadow -Scope Local | Out-Null
                    $created = $true
                    Add-DevDocumentAssetBroker $brokerLayout $brokerExecutable
                    [xml]$nativeBrokerManifest = [IO.File]::ReadAllText([IO.Path]::Combine($brokerLayout, 'AppxManifest.xml'))
                    Check ([Convert]::ToBase64String([IO.File]::ReadAllBytes([IO.Path]::Combine($brokerLayout, 'Notepads.DocumentAssets.exe'))) -ceq
                        [Convert]::ToBase64String($image) -and
                        @($nativeBrokerManifest.Package.Capabilities.ChildNodes | Where-Object Name -eq 'runFullTrust').Count -eq 1) 'Actual broker read/copy/manifest consumers retain the physical layout and exact image bytes under a shadowed drive'
                    $nativeExport = & (Join-Path $scripts 'New-OfflinePackage.ps1') -PackageRoot ('FileSystem::' + $caseRoot) -Platform $architecture -OutputDirectory ('FileSystem::' + $physicalOutput) -AsDirectory
                    Check ($nativeExport -ceq $physicalOutput -and
                        [Convert]::ToBase64String([IO.File]::ReadAllBytes([IO.Path]::Combine($physicalOutput, "App/$architecture/Notepads.exe"))) -ceq [Convert]::ToBase64String($image)) 'Actual CI offline export retains normalized physical payload/output and source identity under a shadowed drive'
                    $nativeInstallCheck = & (Join-Path $physicalOutput 'Install.ps1') -CheckOnly -Platform $architecture
                    Check ($nativeInstallCheck -like 'PASS:*') 'Freshly exported installer CheckOnly validates the exact physical output under a shadowed drive'
                }
                finally {
                    if ($created) { Remove-PSDrive -Name $driveName -Scope Local -Force }
                    Set-Location -LiteralPath $oldLocation.Path
                }
            }
        }
        $offlineBridge = Join-Path $offlineApp 'Notepads.DocumentAssets.exe'
        [IO.File]::WriteAllBytes($offlineBridge, (New-TestNativeImage $otherArchitecture))
        $receiptPath = Join-Path $destination 'bundle.json'
        $receipt = Get-Content -LiteralPath ('FileSystem::' + $receiptPath) -Raw | ConvertFrom-Json
        $bridgeEntry = $receipt.Files | Where-Object Path -like '*Notepads.DocumentAssets.exe'
        $bridgeEntry.Sha256 = (Get-FileHash -LiteralPath ('FileSystem::' + $offlineBridge)).Hash
        $receipt | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath ('FileSystem::' + $receiptPath) -Encoding utf8
        $checkFailure = $null
        try { & (Join-Path $destination 'Install.ps1') -CheckOnly -Platform $architecture | Out-Null }
        catch { $checkFailure = $_ }
        Check ($checkFailure -and $checkFailure.ToString() -like '*Native image architecture does not match*Notepads.DocumentAssets.exe*') 'Offline installer rejects a mismatched helper even with a matching receipt'
        $duplicate = $null
        try { & (Join-Path $scripts 'New-OfflinePackage.ps1') -PackageRoot ('FileSystem::' + $caseRoot) -Platform $architecture -OutputDirectory ('FileSystem::' + $destination) -AsDirectory }
        catch { $duplicate = $_ }
        Check ($duplicate -and $duplicate.ToString() -like '*already exists*') 'An existing offline output is never mixed with a later build'
    }
    elseif ($case -eq 'wrong-bridge-architecture') {
        Check ($failure -and $failure.ToString() -like '*Native image architecture does not match*Notepads.DocumentAssets.exe*') 'Offline export rejects a mismatched helper'
    }
    elseif ($case -in @('stale-source', 'unknown-source', 'lowercase-source')) { Check ($failure -and $failure.ToString() -like '*do not match the current product sources*') 'Stale CI builds cannot be relabeled with current source metadata' }
    else { Check ($failure -and $failure.ToString() -like '*disable auto resource splitting*') "CI export rejects $case before producing an incomplete installer" }
}
$checks | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'checks.json')) -Encoding utf8
Write-Output "PASS: Offline distribution contracts ($($checks.Count) checks); evidence: $EvidenceRoot"
