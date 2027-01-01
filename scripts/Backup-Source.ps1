# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

[CmdletBinding(PositionalBinding = $false)]
param(
    [string] $Destination,
    [Parameter(Position = 0)]
    [string] $BackupRoot,
    [string] $RepositoryRoot = ('FileSystem::' + [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..')))
)

$ErrorActionPreference = 'Stop'
# A PS7 parent can pass incompatible module paths to this PS5 child.
if ($PSVersionTable.PSVersion.Major -lt 6) {
    Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1') -replace '([`*?\[\]])', '`$1')) -Force
}
Set-StrictMode -Version Latest
function Resolve-BackupFileSystemPath([string] $Path) {
    $failure = 'Source/history backup requires a filesystem path in the ordinary DOS/UNC namespace.'
    # Normalize only ordinary DOS/UNC spellings. Other Win32 namespaces have
    # different semantics and cannot participate in lexical containment checks.
    $normalizeNamespace = {
        param([string] $Value)
        if ([string]::IsNullOrWhiteSpace($Value)) { throw $failure }
        # Extended namespace components are literal. Do not turn an invalid
        # spelling into a different ordinary path while removing the prefix.
        $extended = $Value.StartsWith('\\?\', [StringComparison]::Ordinal)
        if ($extended -and ($Value.Contains('/') -or $Value.Substring(4).Contains('\\'))) { throw $failure }
        $value = $Value.Replace('/', '\')
        if ($value.StartsWith('\\\', [StringComparison]::Ordinal) -or
            $value.StartsWith('\\.\', [StringComparison]::Ordinal)) { throw $failure }
        if ($value.StartsWith('\\', [StringComparison]::Ordinal) -and
            $value -notmatch '^\\\\[^\\]+\\[^\\]+(?:\\|$)') { throw $failure }
        if ($value.StartsWith('\\?\', [StringComparison]::Ordinal)) {
            if (!$extended) { throw $failure }
            $native = $value.Substring(4)
            if ($native -cmatch '^[A-Za-z]:\\') { $value = $native }
            elseif ($native.StartsWith('UNC\', [StringComparison]::OrdinalIgnoreCase) -and
                $native.Substring(4) -match '^[^\\]+\\[^\\]+(?:\\|$)') {
                $value = '\\' + $native.Substring(4)
            }
            else { throw $failure }
            # Removing an extended prefix must not silently change a component
            # whose spelling has special meaning in the ordinary Win32 namespace.
            foreach ($component in $value.Split([char[]]'\')) {
                if ($component -in @('.', '..') -or $component.EndsWith(' ', [StringComparison]::Ordinal) -or
                    $component.EndsWith('.', [StringComparison]::Ordinal)) { throw $failure }
            }
        }
        # An extended UNC authority must not become a second device namespace
        # that a later normalization pass could peel into a different path.
        if ($value.StartsWith('\\?\', [StringComparison]::Ordinal) -or
            $value.StartsWith('\\.\', [StringComparison]::Ordinal)) { throw $failure }
        # These documented DOS device names remain reserved with extensions.
        # UNC server/share names are not filesystem components and are skipped.
        $components = $value.Split([char[]]'\')
        $firstComponent = if ($value.StartsWith('\\', [StringComparison]::Ordinal)) { 4 } else { 0 }
        for ($index = $firstComponent; $index -lt $components.Length; $index++) {
            if ($components[$index] -match '^(?:CON|PRN|AUX|NUL|COM[1-9\u00B9\u00B2\u00B3]|LPT[1-9\u00B9\u00B2\u00B3])(?:\.|$)') { throw $failure }
        }
        return $value
    }
    if ([string]::IsNullOrWhiteSpace($Path)) { throw $failure }
    # Strip the filesystem qualifier before namespace validation, then restore
    # it for PowerShell's provider resolution (also when currently in Registry).
    $qualified = $false
    foreach ($prefix in @('FileSystem::', 'Microsoft.PowerShell.Core\FileSystem::')) {
        if ($Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            $Path = $Path.Substring($prefix.Length)
            $qualified = $true
            break
        }
    }
    # A raw extended DOS spelling is native too. Preserve that qualification
    # before prefix removal, so it cannot be reinterpreted through a PSDrive.
    $forceFileSystem = $qualified -or $Path.Replace('/', '\').StartsWith('\\', [StringComparison]::Ordinal)
    $Path = & $normalizeNamespace $Path
    # Provider-direct namespace locations can be damaged by PowerShell before
    # its returned path reaches us. Resolve ordinary relative input against the
    # canonical native base first. Keep Home expansion and mounted PSDrives on
    # the provider API path so their existing semantics are preserved.
    $current = $ExecutionContext.SessionState.Path.CurrentLocation
    $homeRelative = $Path -eq '~' -or $Path.StartsWith('~\', [StringComparison]::Ordinal)
    $relative = !$Path.StartsWith('\\', [StringComparison]::Ordinal) -and
        $Path -notmatch '^[^\\:]+:' -and !$Path.Contains('::') -and !$homeRelative
    $directFileSystem = $current.Provider.Name -eq 'FileSystem' -and $null -eq $current.Drive
    if ($relative -and ($qualified -or $directFileSystem)) {
        $basePath = if ($qualified) { $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath } else { $current.ProviderPath }
        $basePath = & $normalizeNamespace $basePath
        if ($Path.StartsWith('\', [StringComparison]::Ordinal)) {
            $basePath = [IO.Path]::GetPathRoot($basePath)
            $resolved = [IO.Path]::Combine($basePath, $Path.TrimStart('\'))
        }
        else { $resolved = [IO.Path]::Combine($basePath, $Path) }
    }
    else {
        if ($forceFileSystem) { $Path = 'FileSystem::' + $Path }
        $provider = $null
        $drive = $null
        $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath(
            $Path, [ref]$provider, [ref]$drive)
        if ($null -eq $provider -or $provider.Name -ne 'FileSystem') { throw $failure }
        $resolved = & $normalizeNamespace $resolved
        # Resolve a still-present named/relative drive exactly once, without
        # reinterpreting an already resolved physical DOS path as a PSDrive.
        if ($resolved -match '^[^\\:]+:' -and $resolved -cnotmatch '^[A-Za-z]:\\') {
            $driveProvider = $null
            $driveInfo = $null
            $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath(
                $resolved, [ref]$driveProvider, [ref]$driveInfo)
            if ($null -eq $driveProvider -or $driveProvider.Name -ne 'FileSystem' -or $null -eq $driveInfo) { throw $failure }
            $resolved = & $normalizeNamespace $resolved
            if ($resolved -cnotmatch '^[A-Za-z]:\\' -and !$resolved.StartsWith('\\', [StringComparison]::Ordinal)) { throw $failure }
        }
    }
    $root = [IO.Path]::GetPathRoot($resolved)
    if (!$root) {
        $basePath = & $normalizeNamespace $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath
        $resolved = [IO.Path]::Combine($basePath, $resolved)
    }
    elseif ($root.Length -eq 1) {
        $basePath = & $normalizeNamespace $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath
        $baseRoot = [IO.Path]::GetPathRoot($basePath)
        $resolved = [IO.Path]::Combine($baseRoot, $resolved.TrimStart('\', '/'))
    }
    $fullPath = [IO.Path]::GetFullPath((& $normalizeNamespace $resolved))
    # GetFullPath can itself turn DOS aliases into a device namespace. Nothing
    # may rewrite the spelling after this final namespace validation.
    return & $normalizeNamespace $fullPath
}
$repositoryPath = Resolve-BackupFileSystemPath $RepositoryRoot
if ($repositoryPath.Length -gt [IO.Path]::GetPathRoot($repositoryPath).Length) {
    $repositoryPath = $repositoryPath.TrimEnd('\', '/')
}
$repositoryPrefix = $repositoryPath.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
if (!(Test-Path -LiteralPath ('FileSystem::' + [IO.Path]::Combine($repositoryPath, '.git')) -PathType Container)) {
    throw 'Source/history backup requires a local .git directory; external Git worktree metadata is not included implicitly.'
}
if ($Destination -and $BackupRoot) { throw 'Specify Destination or BackupRoot, not both.' }
if (!$Destination) {
    if (!$BackupRoot) { $BackupRoot = 'FileSystem::' + [IO.Path]::Combine($env:USERPROFILE, '.notepads-backups') }
    $BackupRoot = Resolve-BackupFileSystemPath $BackupRoot
    $Destination = 'FileSystem::' + [IO.Path]::Combine($BackupRoot, ('Notepads-source-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N')))
}
$backupPath = Resolve-BackupFileSystemPath $Destination
if ($backupPath.Length -gt [IO.Path]::GetPathRoot($backupPath).Length) {
    $backupPath = $backupPath.TrimEnd('\', '/')
}
if ($backupPath.Equals($repositoryPath, [StringComparison]::OrdinalIgnoreCase) -or
    $backupPath.StartsWith($repositoryPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Source/history backups must be outside the repository.'
}
Push-Location -LiteralPath ('FileSystem::' + $repositoryPath)
try {
if (Test-Path -LiteralPath ('FileSystem::' + $backupPath)) { throw 'Backup destination exists; use a new destination instead of overwriting.' }

function Assert-BackupPlainPath([string] $Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if (Test-Path -LiteralPath ('FileSystem::' + $current)) {
            $entry = Get-Item -LiteralPath ('FileSystem::' + $current) -Force
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Backup refuses a reparse point: $current" }
        }
        $parent = [IO.Path]::GetDirectoryName($current)
        if ($parent -eq $current) { break }
        $current = $parent
    }
}

function Get-BackupSourceFiles {
    $files = [Collections.Generic.List[string]]::new()
    $generatedNames = @('.git', '.tools', 'artifacts', 'packages', 'target', 'obj', 'bin',
        '_buildUwp', '_buildWinUI3', 'AppPackages', 'BundleArtifacts', 'Generated Files',
        'TestResults', '__pycache__', '.vs', '.idea')
    $legacyOutputs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($relative in @('src', 'src/Notepads.Native/WinUIEditor', 'src/Notepads.Editor/WinUIEditor')) {
        foreach ($configuration in @('Debug', 'Release', 'Production')) {
            $null = $legacyOutputs.Add([IO.Path]::GetFullPath((Join-Path $repositoryPath "$relative/$configuration")))
            foreach ($architecture in @('ARM', 'ARM64', 'x64', 'x86', 'Win32')) {
                $null = $legacyOutputs.Add([IO.Path]::GetFullPath((Join-Path $repositoryPath "$relative/$architecture/$configuration")))
            }
        }
    }
    $markdownRoot = [IO.Path]::GetFullPath((Join-Path $repositoryPath 'src/Notepads.Markdown')).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    $documentsRoot = [IO.Path]::GetFullPath((Join-Path $repositoryPath 'docs')).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    # History is inventoried separately without source-output exclusions. In
    # particular, .git/logs and every object/index file belong to the checkpoint.
    foreach ($tree in @(@{ Path = $repositoryPath; History = $false }, @{ Path = (Join-Path $repositoryPath '.git'); History = $true })) {
        $pending = [Collections.Generic.Stack[string]]::new()
        $pending.Push($tree.Path)
        while ($pending.Count) {
            $directory = $pending.Pop()
            foreach ($entry in Get-ChildItem -LiteralPath ('FileSystem::' + $directory) -Force) {
                $document = $entry.FullName.StartsWith($documentsRoot, [StringComparison]::OrdinalIgnoreCase)
                if ($entry.PSIsContainer -and !$tree.History -and !$document) {
                    $sourceBin = $entry.Name -eq 'bin' -and [IO.Path]::GetFileName($directory) -eq 'src' -and
                        $entry.FullName.StartsWith($markdownRoot, [StringComparison]::OrdinalIgnoreCase)
                    if (($entry.Name -in $generatedNames -and !$sourceBin) -or $legacyOutputs.Contains($entry.FullName)) { continue }
                }
                if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Source inventory refuses a reparse point: $($entry.FullName)" }
                if ($entry.PSIsContainer) { $pending.Push($entry.FullName) }
                elseif ($tree.History -or $document -or $entry.Extension -notin @('.user', '.log', '.binlog', '.pyc', '.pyo')) { $files.Add($entry.FullName) }
            }
        }
    }
    return @($files | Sort-Object)
}

function Get-BackupHistoryDirectories([string] $HistoryRoot) {
    $root = [IO.Path]::GetFullPath($HistoryRoot).TrimEnd('\', '/')
    $directories = [Collections.Generic.List[string]]::new()
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($root)
    while ($pending.Count) {
        $directory = $pending.Pop()
        $directories.Add('.git' + $directory.Substring($root.Length).Replace('\', '/'))
        foreach ($entry in Get-ChildItem -LiteralPath ('FileSystem::' + $directory) -Force -Directory) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "History directory inventory refuses a reparse point: $($entry.FullName)"
            }
            $pending.Push($entry.FullName)
        }
    }
    return @($directories | Sort-Object)
}

Assert-BackupPlainPath $repositoryPath
Assert-BackupPlainPath (Join-Path $repositoryPath '.git')
Assert-BackupPlainPath $backupPath
# Copying local metadata cannot make borrowed or lazily fetched Git objects
# self-contained. Refuse these repositories before creating any destination.
$gitPath = Join-Path $repositoryPath '.git'
foreach ($name in @('GIT_DIR', 'GIT_WORK_TREE', 'GIT_COMMON_DIR', 'GIT_INDEX_FILE', 'GIT_SHALLOW_FILE',
    'GIT_OBJECT_DIRECTORY', 'GIT_ALTERNATE_OBJECT_DIRECTORIES')) {
    if (![string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($name, 'Process'))) {
        throw "Source/history backup does not support Git environment override $name; use the repository's local metadata."
    }
}
if (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $gitPath 'commondir'))) {
    throw 'Source/history backup requires self-contained Git objects; external common Git directories are not supported.'
}
$worktreesPath = Join-Path $gitPath 'worktrees'
if (Test-Path -LiteralPath ('FileSystem::' + $worktreesPath)) {
    Assert-BackupPlainPath $worktreesPath
    if (@(Get-ChildItem -LiteralPath ('FileSystem::' + $worktreesPath) -Force).Count) {
        throw 'Source/history backup does not support registered linked worktrees; preserve their sources separately and use a self-contained Git bundle.'
    }
}
# An absolute core.worktree would leave Git in the copy operating on the source.
# Resolve includes and inherited configuration in a child with an explicit Git
# directory; do not change the caller's Git environment or native exit status.
function Read-BackupGitConfig([string] $Query, [switch] $ExplicitLocal, [switch] $ExplicitWorktree, [switch] $ProbeLocalScope) {
    $config = [IO.Path]::Combine($gitPath, $(if ($ExplicitWorktree) { 'config.worktree' } else { 'config' }))
    $explicitFile = $ExplicitLocal -or $ExplicitWorktree
    if ($explicitFile -and ![IO.File]::Exists($config)) { return [pscustomobject]@{ Found = $false; Text = '' } }
    $gitCommand = Get-Command git -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $gitStart = [Diagnostics.ProcessStartInfo]::new()
    $gitStart.FileName = $gitCommand.Source
    $gitStart.Arguments = if ($explicitFile) { 'config --file ' + ('"' + $config + '"') + ' --includes ' + $Query } else { 'config --includes ' + $Query }
    $gitStart.WorkingDirectory = $repositoryPath
    $gitStart.UseShellExecute = $false
    $gitStart.CreateNoWindow = $true
    $gitStart.RedirectStandardOutput = $true
    $gitStart.RedirectStandardError = $true
    $gitStart.EnvironmentVariables['GIT_DIR'] = $gitPath
    $gitProcess = [Diagnostics.Process]::new()
    $gitProcess.StartInfo = $gitStart
    try {
        $null = $gitProcess.Start()
        $gitOutput = $gitProcess.StandardOutput.ReadToEndAsync()
        $gitError = $gitProcess.StandardError.ReadToEndAsync()
        if (!$gitProcess.WaitForExit(30000)) {
            $gitProcess.Kill()
            throw 'Git configuration validation timed out; no backup was created.'
        }
        $text = $gitOutput.GetAwaiter().GetResult()
        $gitErrorText = $gitError.GetAwaiter().GetResult()
        if ($ProbeLocalScope -and $gitProcess.ExitCode -eq 128) { return [pscustomobject]@{ Found = $false; Text = ''; Available = $false } }
        if ($gitProcess.ExitCode -notin @(0, 1)) { throw "Cannot resolve Git backup configuration: $gitErrorText" }
        return [pscustomobject]@{ Found = $gitProcess.ExitCode -eq 0; Text = $text; Available = $true }
    }
    finally { $gitProcess.Dispose() }
}
$localScope = Read-BackupGitConfig '--local --get core.repositoryformatversion' -ProbeLocalScope
if ((Read-BackupGitConfig '--get core.worktree').Found -or
    (Read-BackupGitConfig '--get core.worktree' -ExplicitLocal).Found -or
    (!$localScope.Available -and (Read-BackupGitConfig '--get core.worktree' -ExplicitWorktree).Found)) {
    throw 'Source/history backup does not support core.worktree; the copied metadata must not redirect the restored worktree.'
}
$partialClone = (Read-BackupGitConfig '--get extensions.partialclone').Found -or
    (Read-BackupGitConfig '--get extensions.partialclone' -ExplicitLocal).Found -or
    (!$localScope.Available -and (Read-BackupGitConfig '--get extensions.partialclone' -ExplicitWorktree).Found)
$promisorValues = Read-BackupGitConfig '--bool --null --get-regexp ^remote\..*\.promisor$'
$localPromisorValues = Read-BackupGitConfig '--bool --null --get-regexp ^remote\..*\.promisor$' -ExplicitLocal
function ConvertFrom-BackupGitBooleans([string] $Text) {
    $values = [Collections.Generic.Dictionary[string, bool]]::new([StringComparer]::Ordinal)
    foreach ($record in $Text.Split([char[]]@([char]0), [StringSplitOptions]::RemoveEmptyEntries)) {
        $separator = $record.LastIndexOf("`n")
        if ($separator -lt 0) { throw 'Invalid Git boolean configuration response.' }
        $values[$record.Substring(0, $separator)] = $record.Substring($separator + 1) -ceq 'true'
    }
    return ,$values
}
$effectivePromisor = ConvertFrom-BackupGitBooleans $promisorValues.Text
$localPromisor = ConvertFrom-BackupGitBooleans $localPromisorValues.Text
if ($localScope.Available) {
    # Worktree/command values resolved by Git take priority over fallback local values.
    foreach ($key in $effectivePromisor.Keys) { $localPromisor[$key] = $effectivePromisor[$key] }
    $promisor = @($localPromisor.Values | Where-Object { $_ }).Count -ne 0
}
else {
    # Malformed history is still backed up, but an unrelated global value must
    # never mask unsafe local metadata that Git omitted from effective lookup.
    $worktreeValues = Read-BackupGitConfig '--bool --null --get-regexp ^remote\..*\.promisor$' -ExplicitWorktree
    $worktreePromisor = ConvertFrom-BackupGitBooleans $worktreeValues.Text
    $promisor = @(@($localPromisor.Values) + @($effectivePromisor.Values) + @($worktreePromisor.Values) | Where-Object { $_ }).Count -ne 0
}
foreach ($relative in @('objects/info/alternates', 'objects/info/http-alternates')) {
    if (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $gitPath $relative))) {
        throw 'Source/history backup requires self-contained Git objects; alternate object stores are not supported.'
    }
}
if (@(Get-ChildItem -LiteralPath ('FileSystem::' + (Join-Path $gitPath 'objects/pack')) -Filter '*.promisor' -File -Force -ErrorAction SilentlyContinue).Count -or
    $partialClone -or $promisor) {
    throw 'Source/history backup requires self-contained Git objects; partial clones and promisor objects are not supported.'
}
$files = @(Get-BackupSourceFiles)
$historyDirectories = @(Get-BackupHistoryDirectories $gitPath)
if (!$files.Count) { throw 'Source inventory is empty.' }
foreach ($name in @('backup-manifest.json', 'backup-summary.json')) {
    if (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $repositoryPath $name))) { throw "Backup receipt would overwrite a source path: $name" }
}
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $backupPath) -ErrorAction Stop
# Git requires objects/ and refs/ even when there are no loose objects/refs.
# File copying alone loses these directories in unborn or fully packed repos.
foreach ($relative in $historyDirectories) {
    $directory = Join-Path $backupPath $relative
    $null = [IO.Directory]::CreateDirectory($directory)
    Assert-BackupPlainPath $directory
}
$manifest = [Collections.Generic.List[object]]::new()
foreach ($source in $files) {
    $relative = $source.Substring($repositoryPrefix.Length).Replace('\', '/')
    $copy = Join-Path $backupPath $relative
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $copy))
    Assert-BackupPlainPath (Split-Path -Parent $copy)
    [IO.File]::Copy($source, $copy, $false)
    $sourceHash = (Get-FileHash -LiteralPath ('FileSystem::' + $source) -Algorithm SHA256).Hash
    $copyHash = (Get-FileHash -LiteralPath ('FileSystem::' + $copy) -Algorithm SHA256).Hash
    if ($sourceHash -cne $copyHash) { throw "Backup SHA256 mismatch: $relative" }
    $manifest.Add([pscustomobject]@{ Path = $relative; SHA256 = $sourceHash; Bytes = (Get-Item -LiteralPath ('FileSystem::' + $copy) -Force).Length })
}

# Publish receipts only after source membership and both copies have been read
# back again. A failed/in-flight checkpoint remains an unverified destination.
$finalFiles = @(Get-BackupSourceFiles)
if ($finalFiles.Count -ne $files.Count -or ($finalFiles -join "`0") -cne ($files -join "`0")) {
    throw 'Source membership changed during backup; no completion receipt was published.'
}
$copiedFiles = @(Get-ChildItem -LiteralPath ('FileSystem::' + $backupPath) -Recurse -Force -File)
if ($copiedFiles.Count -ne $manifest.Count) { throw 'Backup payload membership changed; no completion receipt was published.' }
$finalHistoryDirectories = @(Get-BackupHistoryDirectories $gitPath)
$copiedHistoryDirectories = @(Get-BackupHistoryDirectories (Join-Path $backupPath '.git'))
if (($finalHistoryDirectories -join "`0") -cne ($historyDirectories -join "`0") -or
    ($copiedHistoryDirectories -join "`0") -cne ($historyDirectories -join "`0")) {
    throw 'Git directory membership changed; no completion receipt was published.'
}
foreach ($entry in $manifest) {
    $source = Join-Path $repositoryPath $entry.Path
    $copy = Join-Path $backupPath $entry.Path
    if ((Get-FileHash -LiteralPath ('FileSystem::' + $source) -Algorithm SHA256).Hash -cne $entry.SHA256 -or
        (Get-FileHash -LiteralPath ('FileSystem::' + $copy) -Algorithm SHA256).Hash -cne $entry.SHA256 -or
        (Get-Item -LiteralPath ('FileSystem::' + $source) -Force).Length -ne $entry.Bytes -or (Get-Item -LiteralPath ('FileSystem::' + $copy) -Force).Length -ne $entry.Bytes) {
        throw "Source or backup changed before final verification: $($entry.Path)"
    }
}
$manifestPath = Join-Path $backupPath 'backup-manifest.json'
[IO.File]::WriteAllText($manifestPath, (ConvertTo-Json -InputObject $manifest.ToArray() -Depth 4), [Text.UTF8Encoding]::new($false))
$manifestHash = (Get-FileHash -LiteralPath ('FileSystem::' + $manifestPath) -Algorithm SHA256).Hash
$summary = [ordered]@{
    Schema = 1; Status = 'VERIFIED'; CreatedUtc = [DateTime]::UtcNow.ToString('o')
    Repository = $repositoryPath; Backup = $backupPath; VerifiedFiles = $manifest.Count
    Bytes = ($manifest | Measure-Object -Property Bytes -Sum).Sum
    Verification = 'Current source, ignored documents and local .git copied; every file SHA256 verified, then source membership and both copies rechecked.'
    Manifest = $manifestPath; ManifestSHA256 = $manifestHash
    HistoryDirectories = $historyDirectories
}
$summaryPath = Join-Path $backupPath 'backup-summary.json'
[IO.File]::WriteAllText($summaryPath, (ConvertTo-Json -InputObject $summary -Depth 4), [Text.UTF8Encoding]::new($false))
[pscustomobject]@{ Backup = $backupPath; VerifiedFiles = $manifest.Count; Manifest = $manifestPath; ManifestSHA256 = $manifestHash; Summary = $summaryPath }
} finally { Pop-Location }
