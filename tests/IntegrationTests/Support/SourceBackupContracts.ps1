# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

[CmdletBinding()]
param([Parameter(Mandatory)][string] $EvidenceRoot)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../../src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
$EvidenceRoot = Resolve-OrdinaryFileSystemPath $EvidenceRoot
$null = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($EvidenceRoot))
$isolatedGitConfig = Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'empty-global-git-config'
[IO.File]::WriteAllText($isolatedGitConfig, '')
$configurationEnvironment = @{}
foreach ($name in @('GIT_CONFIG_NOSYSTEM', 'GIT_CONFIG_GLOBAL')) {
    $configurationEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
try {
$env:GIT_CONFIG_NOSYSTEM = '1'
$env:GIT_CONFIG_GLOBAL = $isolatedGitConfig
$helper = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../scripts/Backup-Source.ps1'))
$fixture = Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'source'
$checks = [Collections.Generic.List[string]]::new()
function Write-Fixture([string] $Relative, [string] $Text) {
    $path = Join-Path $fixture $Relative
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $path))
    [IO.File]::WriteAllText($path, $Text, [Text.UTF8Encoding]::new($false))
}
function Expect-Rejection([string] $Name, [string] $Message, [scriptblock] $Action) {
    $failure = $null
    try { & $Action | Out-Null } catch { $failure = $_ }
    if (!$failure -or $failure.Exception.Message -notlike $Message) { throw "$Name did not fail with expected guard ($Message): $failure" }
    $checks.Add($Name)
}
$sourceBins = @(
    'src/Notepads.Markdown/vendor/ratex-bounded/ratex-layout/src/bin/layout.rs',
    'src/Notepads.Markdown/vendor/ratex-bounded/ratex-lexer/src/bin/lex.rs',
    'src/Notepads.Markdown/vendor/ratex-bounded/ratex-parser/src/bin/parse.rs')
$included = @('.git/HEAD', '.git/logs/HEAD.log', '.git/objects/ab/history', '.git/bin/history', '.git/obj/index',
    '.gitignore', 'docs/private ignored.md', 'docs/reference/bin/example.rs', 'docs/original-run.log', 'untracked.cs',
    'src/Notepads.App/Assets/ARM64/Release/icon.png', 'src/Notepads.Editor/scintilla/win32/ScintillaWin.cxx') + $sourceBins
$excluded = @('.tools/cargo/bin/cargo.exe', 'artifacts/evidence/out.json',
    'src/_buildUwp/x64/Release/Editor.dll', 'src/_buildWinUI3/x64/Debug/Editor.obj',
    'src/Notepads.App/bin/Release/App.dll', 'src/Notepads.App/obj/Release/App.g.cs',
    'src/Notepads.App/AppPackages/App.msix', 'src/Notepads.App/BundleArtifacts/App.msixbundle',
    'src/ARM64/Release/legacy.dll', 'src/Notepads.Editor/WinUIEditor/Win32/Release/legacy.lib',
    'src/Notepads.Native/WinUIEditor/x64/Release/legacy.lib',
    'src/Notepads.Markdown/crates/core/bin/Release/generated.dll',
    'src/Notepads.Markdown/target/release/core.lib', 'src/Notepads.Markdown/windows/packages/CppWinRT/input.h',
    'src/Notepads.Markdown/artifacts/native/component.dll', '.vs/state', 'tests/TestResults/report.xml',
    'tests/__pycache__/fixture.pyc', 'scripts/build.log', 'scripts/build.binlog')
foreach ($relative in $included + $excluded) { Write-Fixture $relative ("fixture bytes: " + $relative) }
Write-Fixture '.gitignore' "docs/`n**/bin/`n"
$hiddenFiles = @('.git/HEAD', 'docs/private ignored.md', 'untracked.cs')
foreach ($relative in $hiddenFiles) {
    $hiddenPath = Join-Path $fixture $relative
    [IO.File]::SetAttributes($hiddenPath, [IO.File]::GetAttributes($hiddenPath) -bor [IO.FileAttributes]::Hidden)
}
$backup = Join-Path $EvidenceRoot 'checkpoint'
$result = & $helper -RepositoryRoot ('FileSystem::' + $fixture) -Destination ('FileSystem::' + $backup)
$manifest = Get-Content -LiteralPath ('FileSystem::' + $result.Manifest) -Raw | ConvertFrom-Json
if ($result.VerifiedFiles -ne $included.Count -or $manifest.Count -ne $included.Count) { throw 'Backup source membership is incomplete or includes generated output.' }
foreach ($relative in $included) {
    $entry = @($manifest | Where-Object Path -eq $relative)
    if ($entry.Count -ne 1 -or !(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $backup $relative)) -PathType Leaf) -or
        (Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $fixture $relative)) -Algorithm SHA256).Hash -cne $entry[0].SHA256 -or
        (Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $backup $relative)) -Algorithm SHA256).Hash -cne $entry[0].SHA256) {
        throw "Missing or incorrect source/history backup: $relative"
    }
}
foreach ($relative in $excluded) {
    if ($relative -in $manifest.Path -or (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $backup $relative)))) { throw "Generated output entered backup: $relative" }
}
$summary = Get-Content -LiteralPath ('FileSystem::' + $result.Summary) -Raw | ConvertFrom-Json
if ($summary.Status -ne 'VERIFIED' -or $summary.ManifestSHA256 -cne (Get-FileHash -LiteralPath ('FileSystem::' + $result.Manifest) -Algorithm SHA256).Hash) {
    throw 'Backup completion receipt is not bound to its source manifest.'
}
$checks.Add('Current/ignored sources, all six Cargo src/bin entries and complete .git metadata retain exact SHA256')
$checks.Add('Native/MSBuild/Cargo/tool caches and generated bin paths remain excluded; real platform assets remain included')
$checks.Add('Completion receipt binds the verified file inventory')
foreach ($relative in $hiddenFiles) {
    $entry = @($manifest | Where-Object Path -eq $relative)
    $original = Join-Path $fixture $relative
    $copied = Join-Path $backup $relative
    if ($entry.Count -ne 1 -or $entry[0].Bytes -ne [IO.FileInfo]::new($original).Length -or
        $entry[0].Bytes -ne [IO.FileInfo]::new($copied).Length -or
        ([IO.File]::GetAttributes($copied) -band [IO.FileAttributes]::Hidden) -eq 0) {
        throw "Hidden source, ignored document or Git metadata lost verified bytes/attributes: $relative"
    }
}
$checks.Add('Windows-Hidden source, ignored document and Git metadata retain exact bytes, hashes and attributes')
Expect-Rejection 'Existing destination is preserved' '*destination exists*' { & $helper -RepositoryRoot ('FileSystem::' + $fixture) -Destination ('FileSystem::' + $backup) }
Expect-Rejection 'Normalized repository-internal destination is rejected' '*must be outside the repository*' {
    & $helper -RepositoryRoot ('FileSystem::' + $fixture) -Destination ('FileSystem::' + (Join-Path $fixture 'docs/../unsafe'))
}
# Aliases of the same Win32 directory cannot bypass the pre-write guard.
foreach ($case in @(
    @{ Name = 'extended excluded destination'; Source = 'FileSystem::' + $fixture; Destination = '\\?\' + (Join-Path $fixture 'artifacts/inside-alias'); Target = (Join-Path $fixture 'artifacts/inside-alias'); Message = '*must be outside the repository*' },
    @{ Name = 'extended ordinary destination'; Source = 'FileSystem::' + $fixture; Destination = '\\?\' + (Join-Path $fixture 'inside-alias'); Target = (Join-Path $fixture 'inside-alias'); Message = '*must be outside the repository*' },
    @{ Name = 'provider-qualified extended destination'; Source = 'FileSystem::' + $fixture; Destination = 'FileSystem::\\?\' + (Join-Path $fixture 'inside-qualified-alias'); Target = (Join-Path $fixture 'inside-qualified-alias'); Message = '*must be outside the repository*' },
    @{ Name = 'extended repository root'; Source = '\\?\' + $fixture; Destination = 'FileSystem::' + (Join-Path $fixture 'inside-root-alias'); Target = (Join-Path $fixture 'inside-root-alias'); Message = '*must be outside the repository*' },
    @{ Name = 'device destination'; Source = 'FileSystem::' + $fixture; Destination = '\\.\' + (Join-Path $fixture 'inside-device-alias'); Target = (Join-Path $fixture 'inside-device-alias'); Message = '*requires a filesystem path*' }
)) {
    Expect-Rejection ("Namespace alias rejected before creation: " + $case.Name) $case.Message {
        & $helper -RepositoryRoot $case.Source -Destination $case.Destination
    }
    if (Test-Path -LiteralPath ('FileSystem::' + $case.Target)) { throw 'A namespace alias created a repository-internal backup.' }
}
Expect-Rejection 'Conflicting destination options are rejected' '*not both*' {
    & $helper -RepositoryRoot ('FileSystem::' + $fixture) -Destination ('FileSystem::' + (Join-Path $EvidenceRoot 'unused')) -BackupRoot ('FileSystem::' + (Join-Path $EvidenceRoot 'unused-parent'))
}
$compatibility = & $helper -RepositoryRoot ('FileSystem::' + $fixture) -BackupRoot ('FileSystem::' + (Join-Path $EvidenceRoot 'parent'))
if ($compatibility.VerifiedFiles -ne $included.Count) { throw 'BackupRoot compatibility dropped source files.' }
$checks.Add('BackupRoot creates a new verified checkpoint without requiring a clean commit')
$positional = & $helper ('FileSystem::' + (Join-Path $EvidenceRoot 'parent')) -RepositoryRoot ('FileSystem::' + $fixture)
if ($positional.VerifiedFiles -ne $included.Count -or
    (Split-Path -Parent $positional.Backup) -ne (Join-Path $EvidenceRoot 'parent')) {
    throw 'The original positional BackupRoot invocation no longer creates a child checkpoint.'
}
$checks.Add('Positional BackupRoot retains the original existing-parent invocation')
foreach ($kind in @('alternates', 'http-alternates', 'partial-config', 'promisor-config', 'promisor-pack', 'hidden-promisor-pack')) {
    $historyFixture = Join-Path $EvidenceRoot ('history-' + $kind)
    $null = [IO.Directory]::CreateDirectory((Join-Path $historyFixture '.git/objects/pack'))
    $null = [IO.Directory]::CreateDirectory((Join-Path $historyFixture '.git/objects/info'))
    $metadata = switch ($kind) {
        'alternates' { 'objects/info/alternates' }
        'http-alternates' { 'objects/info/http-alternates' }
        'promisor-pack' { 'objects/pack/fixture.promisor' }
        'hidden-promisor-pack' { 'objects/pack/fixture.promisor' }
        default { 'config' }
    }
    $value = switch ($kind) {
        'partial-config' { "[extensions]`npartialClone = origin`n" }
        'promisor-config' { "[remote `"origin`"]`npromisor = true`n" }
        default { 'external object dependency' }
    }
    [IO.File]::WriteAllText((Join-Path (Join-Path $historyFixture '.git') $metadata), $value)
    if ($kind -eq 'hidden-promisor-pack') {
        $marker = Join-Path (Join-Path $historyFixture '.git') $metadata
        [IO.File]::SetAttributes($marker, [IO.File]::GetAttributes($marker) -bor [IO.FileAttributes]::Hidden)
    }
    $historyBackup = Join-Path $EvidenceRoot ('blocked-' + $kind)
    Expect-Rejection "Non-self-contained history is refused: $kind" '*self-contained Git objects*' {
        & $helper -RepositoryRoot ('FileSystem::' + $historyFixture) -Destination ('FileSystem::' + $historyBackup)
    }
    if (Test-Path -LiteralPath ('FileSystem::' + $historyBackup)) { throw 'Rejected history published a partial destination.' }
}
foreach ($case in @(
    @{ Name = 'included-partial'; Included = "[extensions]`npartialClone = origin`n"; Tail = ''; Reject = $true },
    @{ Name = 'included-promisor'; Included = "[remote `"origin`"]`npromisor = true`n"; Tail = ''; Reject = $true },
    @{ Name = 'included-false'; Included = "[remote `"origin`"]`npromisor = false`n"; Tail = ''; Reject = $false },
    @{ Name = 'true-overridden-false'; Included = "[remote `"origin`"]`npromisor = true`n"; Tail = "[remote `"origin`"]`npromisor = false`n"; Reject = $false },
    @{ Name = 'false-overridden-true'; Included = "[remote `"origin`"]`npromisor = false`n"; Tail = "[remote `"origin`"]`npromisor = true`n"; Reject = $true }
)) {
    $history = Join-Path $EvidenceRoot ('resolved-' + $case.Name)
    [void][IO.Directory]::CreateDirectory((Join-Path $history '.git/objects'))
    [void][IO.Directory]::CreateDirectory((Join-Path $history '.git/refs'))
    [IO.File]::WriteAllText((Join-Path $history '.git/HEAD'), "ref: refs/heads/main`n")
    [IO.File]::WriteAllText((Join-Path $history '.git/included.cfg'), $case.Included)
    [IO.File]::WriteAllText((Join-Path $history '.git/config'), "[include]`npath = included.cfg`n" + $case.Tail)
    $destination = Join-Path $EvidenceRoot ('resolved-copy-' + $case.Name)
    if ($case.Reject) {
        Expect-Rejection ('Resolved included Git configuration is rejected: ' + $case.Name) '*self-contained Git objects*' {
            & $helper -RepositoryRoot ('FileSystem::' + $history) -Destination ('FileSystem::' + $destination)
        }
        if (Test-Path -LiteralPath ('FileSystem::' + $destination)) { throw 'Rejected effective Git configuration created a destination.' }
    }
    else {
        $effectiveCopy = & $helper -RepositoryRoot ('FileSystem::' + $history) -Destination ('FileSystem::' + $destination)
        $effectiveSummary = Get-Content -LiteralPath ('FileSystem::' + $effectiveCopy.Summary) -Raw | ConvertFrom-Json
        if ($effectiveSummary.Status -ne 'VERIFIED') { throw 'An effective false promisor setting was incorrectly rejected.' }
        $checks.Add('Git boolean false/last-value precedence preserves self-contained backup: ' + $case.Name)
    }
}
$priority = Join-Path $EvidenceRoot 'git-precedence'
[void][IO.Directory]::CreateDirectory((Join-Path $priority '.git/objects'))
[void][IO.Directory]::CreateDirectory((Join-Path $priority '.git/refs'))
[IO.File]::WriteAllText((Join-Path $priority '.git/HEAD'), "ref: refs/heads/main`n")
[IO.File]::WriteAllText((Join-Path $priority '.git/config'), "[remote `"origin`"]`npromisor = false`n")
$priorityDestination = Join-Path $EvidenceRoot 'command-promisor-rejected'
# Scope command configuration to a child: Windows PowerShell cannot restore an
# inherited empty environment value via Environment.SetEnvironmentVariable.
$quoteHelper = "'" + $helper.Replace("'", "''") + "'"
$quotePriority = "'" + $priority.Replace("'", "''") + "'"
$quoteDestination = "'" + $priorityDestination.Replace("'", "''") + "'"
$priorityCommand = '$ErrorActionPreference=''Stop'';try { & ' + $quoteHelper + ' -RepositoryRoot ' + $quotePriority +
    ' -Destination ' + $quoteDestination + ' | Out-Null;exit 2 } catch {if($_.Exception.Message -notlike ''*self-contained Git objects*''){[Console]::Error.WriteLine($_.ToString());exit 3};exit 0}'
$priorityStart = [Diagnostics.ProcessStartInfo]::new()
$priorityStart.FileName = Join-Path $PSHOME $(if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh.exe' } else { 'powershell.exe' })
$priorityStart.Arguments = '-NoProfile -ExecutionPolicy Bypass -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($priorityCommand))
$priorityStart.UseShellExecute = $false
$priorityStart.CreateNoWindow = $true
$priorityStart.RedirectStandardOutput = $true
$priorityStart.RedirectStandardError = $true
$priorityStart.EnvironmentVariables['GIT_CONFIG_COUNT'] = '1'
$priorityStart.EnvironmentVariables['GIT_CONFIG_KEY_0'] = 'remote.origin.promisor'
$priorityStart.EnvironmentVariables['GIT_CONFIG_VALUE_0'] = 'true'
$priorityProcess = [Diagnostics.Process]::new()
$priorityProcess.StartInfo = $priorityStart
try {
    [void]$priorityProcess.Start()
    $priorityOutput = $priorityProcess.StandardOutput.ReadToEndAsync()
    $priorityError = $priorityProcess.StandardError.ReadToEndAsync()
    if (!$priorityProcess.WaitForExit(30000)) { $priorityProcess.Kill(); throw 'Command configuration fixture timed out.' }
    $priorityLog = $priorityOutput.GetAwaiter().GetResult() + $priorityError.GetAwaiter().GetResult()
    [IO.File]::WriteAllText((Join-Path $EvidenceRoot 'command-promisor.log'), $priorityLog)
    if ($priorityProcess.ExitCode -ne 0 -or (Test-Path -LiteralPath ('FileSystem::' + $priorityDestination))) {
        throw "Higher-precedence command environment true did not reject local false: $priorityLog"
    }
    $checks.Add('Higher-precedence command environment true overrides local false')
}
finally { $priorityProcess.Dispose() }
[IO.File]::WriteAllText((Join-Path $priority '.git/config'), "[core]`nrepositoryFormatVersion = 1`n[extensions]`nworktreeConfig = true`n[remote `"origin`"]`npromisor = true`n")
[IO.File]::WriteAllText((Join-Path $priority '.git/config.worktree'), "[remote `"origin`"]`npromisor = false`n")
$worktreeCopy = & $helper -RepositoryRoot ('FileSystem::' + $priority) -Destination ('FileSystem::' + (Join-Path $EvidenceRoot 'worktree-false-checkpoint'))
if ((Get-Content -LiteralPath ('FileSystem::' + $worktreeCopy.Summary) -Raw | ConvertFrom-Json).Status -ne 'VERIFIED' -or
    ![IO.File]::Exists((Join-Path $worktreeCopy.Backup '.git/config.worktree'))) { throw 'Persisted worktree boolean precedence was lost.' }
$checks.Add('Higher-precedence persisted worktree false overrides local true and is copied')
$malformed = Join-Path $EvidenceRoot 'malformed-local-promisor'
[void][IO.Directory]::CreateDirectory((Join-Path $malformed '.git/objects'))
[void][IO.Directory]::CreateDirectory((Join-Path $malformed '.git/refs'))
[IO.File]::WriteAllText((Join-Path $malformed '.git/HEAD'), 'malformed HEAD fixture')
[IO.File]::WriteAllText((Join-Path $malformed '.git/config'), "[remote `"origin`"]`npromisor = true`n")
$isolatedGlobalBytes = [IO.File]::ReadAllBytes($isolatedGitConfig)
try {
    [IO.File]::WriteAllText($isolatedGitConfig, "[remote `"origin`"]`npromisor = false`n")
    $malformedDestination = Join-Path $EvidenceRoot 'malformed-promisor-rejected'
    Expect-Rejection 'Global false cannot mask unsafe local metadata when HEAD is malformed' '*self-contained Git objects*' {
        & $helper -RepositoryRoot ('FileSystem::' + $malformed) -Destination ('FileSystem::' + $malformedDestination)
    }
    if (Test-Path -LiteralPath ('FileSystem::' + $malformedDestination)) { throw 'Malformed promisor rejection published a destination.' }
}
finally { [IO.File]::WriteAllBytes($isolatedGitConfig, $isolatedGlobalBytes) }
Expect-Rejection 'Repository provider must be filesystem' '*requires a filesystem path*' {
    & $helper -RepositoryRoot 'HKLM:\SOFTWARE' -Destination ('FileSystem::' + (Join-Path $EvidenceRoot 'registry-source-rejected'))
}
Push-Location -LiteralPath ('FileSystem::' + ([IO.Path]::GetFullPath($EvidenceRoot)))
try {
    $relativeCopy = & $helper -RepositoryRoot 'source' -Destination 'relative-checkpoint'
    if ($relativeCopy.Backup -cne (Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'relative-checkpoint')) {
        throw 'Backup relative paths did not follow caller filesystem location.'
    }
    $checks.Add('Relative source/destination follow PowerShell filesystem location')
    $qualifiedCopy = & $helper -RepositoryRoot 'FileSystem::source' -Destination 'FileSystem::qualified-checkpoint'
    if ($qualifiedCopy.Backup -cne (Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'qualified-checkpoint')) {
        throw 'Provider-qualified relative backup paths ignored the PowerShell filesystem location.'
    }
    $checks.Add('Provider-qualified relative source and destination follow PowerShell filesystem location')
}
finally { Pop-Location }
Push-Location 'HKLM:\SOFTWARE'
try {
    $registryLocation = (Get-Location).Path
    $registryCopy = & $helper -RepositoryRoot ('FileSystem::' + $fixture) -Destination ('FileSystem::' + (Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'registry-caller-checkpoint'))
    if ((Get-Location).Path -cne $registryLocation -or ![IO.File]::Exists($registryCopy.Manifest)) {
        throw 'Absolute filesystem backup from Registry did not restore caller provider.'
    }
    $checks.Add('Absolute filesystem backup works from Registry and restores provider')
}
finally { Pop-Location }
$junction = Join-Path $EvidenceRoot 'junction'
# Windows PowerShell resolves Target through its wildcard/provider namespace;
# PowerShell 7 passes an absolute native Target straight to junction creation.
$junctionTarget = if ($PSVersionTable.PSVersion.Major -lt 6) {
    'FileSystem::' + ($fixture -replace '([`*?\[\]])', '`$1')
} else { $fixture }
$null = New-Item -ItemType Junction -Path ('FileSystem::' + $junction) -Target $junctionTarget -ErrorAction Stop
Expect-Rejection 'Destination junction cannot redirect the checkpoint into source' '*reparse point*' {
    & $helper -RepositoryRoot ('FileSystem::' + $fixture) -Destination ('FileSystem::' + (Join-Path $junction 'unsafe'))
}
if (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $fixture 'unsafe'))) { throw 'Rejected destination changed the source tree.' }
Write-Fixture 'backup-manifest.json' 'existing source receipt name'
Expect-Rejection 'Receipt name cannot overwrite a source file' '*would overwrite a source path*' {
    & $helper -RepositoryRoot ('FileSystem::' + $fixture) -Destination ('FileSystem::' + (Join-Path $EvidenceRoot 'receipt-collision'))
}
if (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'receipt-collision'))) { throw 'Receipt rejection created a partial backup.' }

function Invoke-BackupGit([string[]] $GitArguments) {
    $previousPreference = $ErrorActionPreference
    try {
        # Git may emit informational notices on stderr for an unborn repository.
        $ErrorActionPreference = 'Continue'
        $output = & git @GitArguments 2>&1
        $exitCode = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previousPreference }
    if ($exitCode -ne 0) { throw "Git fixture failed ($exitCode): $($GitArguments -join ' '): $output" }
    return $output
}
foreach ($kind in @('redirect', 'partial', 'promisor', 'included-promisor', 'last-false')) {
    $worktreeSource = Join-Path $EvidenceRoot ('malformed-worktree-' + $kind)
    $worktreeBackup = Join-Path $EvidenceRoot ('malformed-worktree-copy-' + $kind)
    Invoke-BackupGit @('init', '--quiet', $worktreeSource) | Out-Null
    Invoke-BackupGit @('-C', $worktreeSource, 'config', 'extensions.worktreeConfig', 'true') | Out-Null
    $worktreeConfig = Join-Path $worktreeSource '.git/config.worktree'
    $worktreeKey = switch ($kind) { 'redirect' { 'core.worktree' }; 'partial' { 'extensions.partialclone' }; default { 'remote.origin.promisor' } }
    $worktreeValue = switch ($kind) { 'redirect' { $worktreeSource }; 'partial' { 'origin' }; default { 'true' } }
    if ($kind -eq 'included-promisor') {
        $includedConfig = Join-Path $worktreeSource '.git/included-worktree'
        Invoke-BackupGit @('config', '--file', $worktreeConfig, 'include.path', $includedConfig) | Out-Null
        Invoke-BackupGit @('config', '--file', $includedConfig, $worktreeKey, $worktreeValue) | Out-Null
    }
    else { Invoke-BackupGit @('config', '--file', $worktreeConfig, $worktreeKey, $worktreeValue) | Out-Null }
    if ($kind -eq 'last-false') {
        Invoke-BackupGit @('config', '--file', $worktreeConfig, '--add', $worktreeKey, 'false') | Out-Null
    }
    [IO.File]::WriteAllText((Join-Path $worktreeSource '.git/HEAD'), 'malformed history')
    if ($kind -eq 'last-false') {
        $worktreeCopy = & $helper -RepositoryRoot ('FileSystem::' + $worktreeSource) -Destination ('FileSystem::' + $worktreeBackup)
        if (![IO.File]::Exists($worktreeCopy.Manifest)) { throw 'Safe final worktree boolean did not produce a verified copy.' }
        $checks.Add('Malformed-history worktree fallback preserves last-value false semantics')
    }
    else {
        $pattern = if ($kind -eq 'redirect') { '*does not support core.worktree*' } else { '*self-contained Git objects*' }
        Expect-Rejection "Malformed history still validates copied worktree configuration: $kind" $pattern {
            & $helper -RepositoryRoot ('FileSystem::' + $worktreeSource) -Destination ('FileSystem::' + $worktreeBackup)
        }
        if (Test-Path -LiteralPath ('FileSystem::' + $worktreeBackup)) { throw 'Rejected worktree configuration published a destination.' }
    }
}
$driveRoot = [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($fixture))
if (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $driveRoot '.git')))) {
    $originalProcessRoot = [Environment]::CurrentDirectory
    Push-Location -LiteralPath ('FileSystem::' + $fixture)
    try {
        [Environment]::CurrentDirectory = $fixture
        $rootDestination = Join-Path $EvidenceRoot 'rejected-drive-root'
        Expect-Rejection 'Drive-root source remains absolute instead of selecting the drive current directory' '*requires a local .git directory*' {
            & $helper -RepositoryRoot ('FileSystem::' + $driveRoot) -Destination ('FileSystem::' + $rootDestination)
        }
        if (Test-Path -LiteralPath ('FileSystem::' + $rootDestination)) { throw 'Rejected drive-root source published a destination.' }
    }
    finally {
        Pop-Location
        [Environment]::CurrentDirectory = $originalProcessRoot
    }
}
foreach ($kind in @('packed', 'unborn')) {
    $gitSource = Join-Path $EvidenceRoot ('real-git-' + $kind)
    $gitBackup = Join-Path $EvidenceRoot ('real-git-backup-' + $kind)
    Invoke-BackupGit @('init', '--quiet', $gitSource) | Out-Null
    $null = [IO.Directory]::CreateDirectory((Join-Path $gitSource '.git/private-empty/nested'))
    $null = [IO.Directory]::CreateDirectory((Join-Path $gitSource '.git/worktrees'))
    [IO.File]::WriteAllText((Join-Path $gitSource 'fixture.txt'), 'source bytes')
    if ($kind -eq 'packed') {
        Invoke-BackupGit @('-C', $gitSource, 'add', 'fixture.txt') | Out-Null
        $hooksConfiguration = 'core.hooksPath=' + (Join-Path $gitSource '.git/private-empty')
        Invoke-BackupGit @('-C', $gitSource, '-c', $hooksConfiguration, '-c', 'commit.gpgsign=false',
            '-c', 'user.name=Backup fixture', '-c', 'user.email=fixture@example.invalid',
            'commit', '--quiet', '-m', 'backup fixture') | Out-Null
        Invoke-BackupGit @('-C', $gitSource, 'pack-refs', '--all', '--prune') | Out-Null
        if (@(Get-ChildItem -Force -LiteralPath ('FileSystem::' + (Join-Path $gitSource '.git/refs')) -Recurse -File).Count) {
            throw 'The packed-ref fixture still has loose refs.'
        }
    }
    $real = & $helper -RepositoryRoot ('FileSystem::' + $gitSource) -Destination ('FileSystem::' + $gitBackup)
    $realSummary = Get-Content -LiteralPath ('FileSystem::' + $real.Summary) -Raw | ConvertFrom-Json
    foreach ($relative in @('.git/objects', '.git/refs', '.git/private-empty/nested', '.git/worktrees')) {
        if (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $gitBackup $relative)) -PathType Container) -or
            $relative -notin $realSummary.HistoryDirectories) {
            throw "The $kind backup dropped an empty Git directory: $relative"
        }
    }
    $gitDirectoryArgument = '--git-dir=' + (Join-Path $gitBackup '.git')
    $sourceHead = Invoke-BackupGit @('-C', $gitSource, 'symbolic-ref', 'HEAD')
    $backupHead = Invoke-BackupGit @($gitDirectoryArgument, 'symbolic-ref', 'HEAD')
    if ($sourceHead -cne $backupHead) { throw 'The restored Git HEAD differs from the source.' }
    Invoke-BackupGit @($gitDirectoryArgument, 'fsck', '--full') | Out-Null
    if ($kind -eq 'packed') {
        Invoke-BackupGit @($gitDirectoryArgument, 'cat-file', '-e', 'HEAD:fixture.txt') | Out-Null
    }
    $checks.Add("Real $kind Git backup preserves empty directories and independently passes fsck")
}
$registeredSource = Join-Path $EvidenceRoot 'real-git-packed'
$linkedWorktree = Join-Path $EvidenceRoot 'linked-working-copy'
$registeredBackup = Join-Path $EvidenceRoot 'blocked-registered-worktree'
$registeredHooks = 'core.hooksPath=' + (Join-Path $registeredSource '.git/private-empty')
Invoke-BackupGit @('-C', $registeredSource, '-c', $registeredHooks, 'worktree', 'add', '--quiet', '--detach', $linkedWorktree, 'HEAD') | Out-Null
$linkedPointer = Join-Path $linkedWorktree '.git'
$linkedPointerBefore = (Get-FileHash -LiteralPath ('FileSystem::' + $linkedPointer) -Algorithm SHA256).Hash
Expect-Rejection 'Registered linked worktrees are refused before copying metadata' '*does not support registered linked worktrees*' {
    & $helper -RepositoryRoot ('FileSystem::' + $registeredSource) -Destination ('FileSystem::' + $registeredBackup)
}
if (Test-Path -LiteralPath ('FileSystem::' + $registeredBackup)) { throw 'Rejected linked-worktree registry created a partial backup.' }
if ((Get-FileHash -LiteralPath ('FileSystem::' + $linkedPointer) -Algorithm SHA256).Hash -cne $linkedPointerBefore) {
    throw 'Rejected backup changed the original linked-worktree pointer.'
}
foreach ($name in @('GIT_DIR', 'GIT_WORK_TREE', 'GIT_COMMON_DIR', 'GIT_INDEX_FILE', 'GIT_SHALLOW_FILE',
    'GIT_OBJECT_DIRECTORY', 'GIT_ALTERNATE_OBJECT_DIRECTORIES')) {
    $previousValue = [Environment]::GetEnvironmentVariable($name, 'Process')
    $blocked = Join-Path $EvidenceRoot ('blocked-env-' + $name)
    try {
        [Environment]::SetEnvironmentVariable($name, (Join-Path $EvidenceRoot 'external-git-state'), 'Process')
        Expect-Rejection "External Git environment is refused: $name" "*Git environment override $name*" {
            & $helper -RepositoryRoot ('FileSystem::' + $fixture) -Destination ('FileSystem::' + $blocked)
        }
        if (Test-Path -LiteralPath ('FileSystem::' + $blocked)) { throw 'Rejected Git environment created a partial backup.' }
    }
    finally {
        if ($null -eq $previousValue) { Remove-Item -LiteralPath "Env:\$name" -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($name, $previousValue, 'Process') }
    }
}
$commonSource = Join-Path $EvidenceRoot 'external-common-source'
$null = [IO.Directory]::CreateDirectory((Join-Path $commonSource '.git'))
[IO.File]::WriteAllText((Join-Path $commonSource '.git/commondir'), '../external')
$commonBackup = Join-Path $EvidenceRoot 'blocked-common'
Expect-Rejection 'External common Git metadata is refused' '*external common Git directories*' {
    & $helper -RepositoryRoot ('FileSystem::' + $commonSource) -Destination ('FileSystem::' + $commonBackup)
}
if (Test-Path -LiteralPath ('FileSystem::' + $commonBackup)) { throw 'Rejected common Git directory created a partial backup.' }
foreach ($kind in @('direct', 'included', 'global')) {
    $worktreeSource = Join-Path $EvidenceRoot ('worktree-' + $kind)
    $worktreeBackup = Join-Path $EvidenceRoot ('blocked-worktree-' + $kind)
    Invoke-BackupGit @('init', '--quiet', $worktreeSource) | Out-Null
    $configuration = if ($kind -eq 'direct') { Join-Path $worktreeSource '.git/config' }
        elseif ($kind -eq 'global') { $isolatedGitConfig }
        else { Join-Path $EvidenceRoot 'external-worktree-config' }
    Invoke-BackupGit @('config', '--file', $configuration, 'core.worktree', $worktreeSource) | Out-Null
    if ($kind -eq 'included') {
        Invoke-BackupGit @('-C', $worktreeSource, 'config', 'include.path', $configuration) | Out-Null
    }
    Expect-Rejection "Git worktree redirection is refused: $kind" '*does not support core.worktree*' {
        & $helper -RepositoryRoot ('FileSystem::' + $worktreeSource) -Destination ('FileSystem::' + $worktreeBackup)
    }
    if (Test-Path -LiteralPath ('FileSystem::' + $worktreeBackup)) { throw 'Rejected worktree redirection created a partial backup.' }
    [IO.File]::WriteAllText($isolatedGitConfig, '')
}
$pathSource = Join-Path $EvidenceRoot 'real-git-unborn'
$extendedDestination = Join-Path $EvidenceRoot 'extended-healthy-git'
$extendedResult = & $helper -RepositoryRoot ('\\?\' + $pathSource) -Destination ('FileSystem::\\?\' + $extendedDestination)
$extendedSummary = Get-Content -LiteralPath ('FileSystem::' + $extendedResult.Summary) -Raw | ConvertFrom-Json
if ($extendedResult.Backup -cne $extendedDestination -or $extendedSummary.Status -ne 'VERIFIED') {
    throw 'Extended ordinary filesystem spellings failed to preserve a healthy Git backup.'
}
$checks.Add('Extended repository and destination spellings normalize before Git checks and publish an ordinary verified path')
$pathLocation = [IO.Path]::GetFullPath((Join-Path $EvidenceRoot 'path-location'))
$pathProcess = [IO.Path]::GetFullPath((Join-Path $EvidenceRoot 'path-process'))
$null = [IO.Directory]::CreateDirectory($pathLocation)
$null = [IO.Directory]::CreateDirectory($pathProcess)
$originalLocation = Get-Location
$originalProcessDirectory = [Environment]::CurrentDirectory
$driveName = 'BackupFixture' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$driveCreated = $false
try {
    Set-Location -LiteralPath ('FileSystem::' + $pathLocation)
    [Environment]::CurrentDirectory = $pathProcess
    foreach ($kind in @('Destination', 'NamedRoot', 'PositionalRoot', 'QualifiedDestination')) {
        $relative = 'relative-' + $kind
        $pathResult = switch ($kind) {
            'Destination' { & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination $relative }
            'NamedRoot' { & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -BackupRoot $relative }
            'PositionalRoot' { & $helper $relative -RepositoryRoot ('FileSystem::' + $pathSource) }
            'QualifiedDestination' { & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination ('FileSystem::' + $relative) }
        }
        $actual = if ($kind -in @('Destination', 'QualifiedDestination')) { $pathResult.Backup } else { Split-Path -Parent $pathResult.Backup }
        if ($actual -ne (Join-Path $pathLocation $relative) -or
            (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $pathProcess $relative)))) {
            throw "Relative $kind ignored the PowerShell working location."
        }
        $checks.Add("Relative $kind follows PowerShell location independently of process cwd")
    }
    $providerTarget = Join-Path $pathLocation 'provider-target'
    $providerResult = & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination ('FileSystem::' + $providerTarget)
    if ($providerResult.Backup -ne $providerTarget) { throw 'Filesystem provider-qualified backup path changed.' }
    $checks.Add('Filesystem provider-qualified destinations retain their filesystem target')
    $null = New-PSDrive -Name $driveName -PSProvider FileSystem -Root $pathLocation
    $driveCreated = $true
    $driveResult = & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination ($driveName + ':\drive-target')
    if ($driveResult.Backup -ne (Join-Path $pathLocation 'drive-target')) { throw 'Filesystem PSDrive backup path changed.' }
    $checks.Add('Filesystem PSDrive destinations resolve before path containment checks')
    Set-Location -LiteralPath ('FileSystem::' + $pathSource)
    Expect-Rejection 'Relative destination inside source is rejected using PowerShell location' '*must be outside the repository*' {
        & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination 'inside-source'
    }
    if ((Test-Path -LiteralPath ('FileSystem::' + (Join-Path $pathSource 'inside-source'))) -or
        (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $pathProcess 'inside-source')))) {
        throw 'Rejected relative source-internal destination created output.'
    }
    $environmentName = 'NotepadsBackupFixture' + [Guid]::NewGuid().ToString('N')
    Expect-Rejection 'Non-filesystem destination providers are rejected' '*requires a filesystem path*' {
        & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination ('Env:\' + $environmentName)
    }
    if (Test-Path -LiteralPath ('Env:\' + $environmentName)) { throw 'Rejected backup wrote an environment variable.' }
}
finally {
    Set-Location -LiteralPath $originalLocation.Path
    [Environment]::CurrentDirectory = $originalProcessDirectory
    if ($driveCreated) { Remove-PSDrive -Name $driveName -Force }
}
if ((Get-Location).Path -ne $originalLocation.Path -or [Environment]::CurrentDirectory -ne $originalProcessDirectory) {
    throw 'Backup path fixtures did not restore the caller location.'
}
# Exercise the actual backup entry point while its caller uses a namespace cwd.
Push-Location -LiteralPath ('FileSystem::\\?\' + $pathSource)
try {
    Expect-Rejection 'Extended direct cwd keeps relative source-internal backup rejected before creation' '*must be outside the repository*' {
        & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination 'inside-namespace-cwd'
    }
    if (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $pathSource 'inside-namespace-cwd'))) { throw 'Relative namespace cwd backup polluted its source.' }
    $rootRelativeTarget = Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'namespace-root-relative-copy'
    $nativeRoot = [IO.Path]::GetPathRoot($rootRelativeTarget)
    $rootRelative = '\' + $rootRelativeTarget.Substring($nativeRoot.Length)
    $rootCopy = & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination $rootRelative
    if ($rootCopy.Backup -cne $rootRelativeTarget) { throw 'Backup root-relative destination followed namespace cwd instead of the physical root.' }
    $checks.Add('Extended direct cwd root-relative backup targets the exact owned physical directory')
    $parentTarget = Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'namespace-parent-copy'
    $parentCopy = & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination 'FileSystem::..\namespace-parent-copy'
    if ($parentCopy.Backup -cne $parentTarget) { throw 'Qualified parent-relative backup did not normalize its cwd before combining.' }
    $checks.Add('Extended direct cwd qualified parent-relative backup preserves legitimate dotdot traversal')
}
finally { Pop-Location }
Push-Location -LiteralPath ('FileSystem::\\.\' + $pathSource)
try {
    Expect-Rejection 'Device cwd is rejected before interpreting a relative backup destination' '*requires a filesystem path*' {
        & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination 'device-cwd-relative'
    }
    $absoluteTarget = Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'device-cwd-absolute-copy'
    $absoluteCopy = & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination ('FileSystem::' + $absoluteTarget)
    if ($absoluteCopy.Backup -cne $absoluteTarget) { throw 'An explicit native backup destination was retargeted by an unrelated device cwd.' }
    $checks.Add('Explicit native backup paths remain independent of a device namespace cwd')
}
finally { Pop-Location }
$literalSlashTarget = Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'namespace-literal-rejected'
foreach ($bad in @(('\\?\' + $literalSlashTarget + '/child'), ('\\?\' + $literalSlashTarget + '\\child'))) {
    Expect-Rejection 'Literal extended namespace spelling is rejected before any backup creation' '*requires a filesystem path*' {
        & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination $bad
    }
}
if (Test-Path -LiteralPath ('FileSystem::' + $literalSlashTarget)) { throw 'A rewritten literal extended path published a backup directory.' }
# A returned physical path must stay physical at actual filesystem consumers.
$consumerShadow = Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'consumer-shadow'
$consumerCopy = Join-Path ([IO.Path]::GetFullPath($EvidenceRoot)) 'consumer-native-copy'
[void][IO.Directory]::CreateDirectory($consumerShadow)
& {
    $oldLocation = Get-Location
    $created = $false
    try {
        Set-Location -LiteralPath ('FileSystem::' + [IO.Path]::GetFullPath($EvidenceRoot))
        New-PSDrive -Name C -PSProvider FileSystem -Root $consumerShadow -Scope Local | Out-Null
        $created = $true
        $physicalCopy = & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -Destination ('FileSystem::' + $consumerCopy)
        if ($physicalCopy.Backup -cne $consumerCopy -or
            ![IO.File]::Exists([IO.Path]::Combine($consumerCopy, '.git/HEAD')) -or
            [IO.File]::ReadAllText([IO.Path]::Combine($consumerCopy, '.git/HEAD')) -cne [IO.File]::ReadAllText([IO.Path]::Combine($pathSource, '.git/HEAD'))) {
            throw 'Actual backup consumers reinterpreted the normalized physical source/destination through a shadowed drive.'
        }
        $checks.Add('Actual backup entry retains physical source, destination, receipt and exact Git bytes under a local shadowed native drive')
        $physicalParent = [IO.Path]::Combine([IO.Path]::GetFullPath($EvidenceRoot), 'consumer-native-parent')
        $generatedCopy = & $helper -RepositoryRoot ('FileSystem::' + $pathSource) -BackupRoot ('FileSystem::' + $physicalParent)
        if ([IO.Path]::GetDirectoryName($generatedCopy.Backup) -cne $physicalParent) { throw 'A generated native destination was interpreted through the caller PSDrive again.' }
        $checks.Add('BackupRoot-generated native child destination stays physical under a local shadowed native drive')
        $localScripts = [IO.Path]::Combine($pathSource, 'scripts')
        [void][IO.Directory]::CreateDirectory($localScripts)
        $localHelper = [IO.Path]::Combine($localScripts, 'Backup-Source.ps1')
        [IO.File]::Copy($helper, $localHelper)
        $defaultRepositoryCopy = [IO.Path]::Combine([IO.Path]::GetFullPath($EvidenceRoot), 'consumer-default-repository')
        $defaultCopy = & $localHelper -Destination ('FileSystem::' + $defaultRepositoryCopy)
        $defaultSummary = [IO.File]::ReadAllText($defaultCopy.Summary) | ConvertFrom-Json
        if ($defaultSummary.Repository -cne $pathSource -or $defaultCopy.Backup -cne $defaultRepositoryCopy) { throw 'The physical script-root default repository was reinterpreted through a shadowed drive.' }
        $checks.Add('Script-root default repository remains physical at the actual backup entry point under a shadowed native drive')
        $previousProfile = $env:USERPROFILE
        try {
            $env:USERPROFILE = [IO.Path]::Combine([IO.Path]::GetFullPath($EvidenceRoot), 'owned-profile')
            $profileCopy = & $localHelper
            if ([IO.Path]::GetDirectoryName($profileCopy.Backup) -cne [IO.Path]::Combine($env:USERPROFILE, '.notepads-backups')) { throw 'The known physical USERPROFILE default was reinterpreted through a shadowed drive.' }
            $checks.Add('Owned USERPROFILE default backup parent and generated destination remain physical under a shadowed native drive')
        }
        finally { $env:USERPROFILE = $previousProfile }
    }
    finally {
        if ($created) { Remove-PSDrive -Name C -Scope Local -Force }
        Set-Location -LiteralPath $oldLocation.Path
    }
}
$checks | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'checks.json')) -Encoding utf8
Write-Output "PASS source backup contracts: $($checks.Count) checks; private fixtures only, no build/UI/deletion."
}
finally {
    foreach ($name in $configurationEnvironment.Keys) {
        if ($null -eq $configurationEnvironment[$name]) {
            Remove-Item -LiteralPath "Env:\$name" -ErrorAction SilentlyContinue
        }
        else { [Environment]::SetEnvironmentVariable($name, $configurationEnvironment[$name], 'Process') }
    }
}
