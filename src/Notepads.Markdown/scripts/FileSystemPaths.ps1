# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE file in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Pure ordinary DOS/UNC path policy shared by module and repository entry points.
# Keep namespace semantics in parity with the standalone Dev/Backup/FixedAssets
# resolvers; those tools remain independently copyable/offline-bundle compatible.
function Resolve-OrdinaryFileSystemPath([string] $Path,
    [string] $Failure = 'This operation requires a filesystem path in the ordinary DOS/UNC namespace.') {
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
$qualified = $false
foreach ($prefix in @('FileSystem::', 'Microsoft.PowerShell.Core\FileSystem::')) {
        if ($Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            $Path = $Path.Substring($prefix.Length)
            $qualified = $true
            break
        }
    }
$forceFileSystem = $qualified -or $Path.Replace('/', '\').StartsWith('\\', [StringComparison]::Ordinal)
$Path = & $normalizeNamespace $Path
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
return & $normalizeNamespace $fullPath
}

function Resolve-FileSystemDirectoryPath([string] $Path, [string] $Failure = 'This operation requires a filesystem directory.') {
    $directoryNativePath = Resolve-OrdinaryFileSystemPath $Path $Failure
    $directoryItem = Get-Item -LiteralPath ('FileSystem::' + $directoryNativePath) -Force -ErrorAction Stop
    if (!$directoryItem.PSIsContainer) { throw $Failure }
    return $directoryItem.FullName
}

function Resolve-FileSystemLeafPath([string] $Path, [string] $Failure = 'This operation requires a filesystem file.') {
    $leafNativePath = Resolve-OrdinaryFileSystemPath $Path $Failure
    if (!(Test-Path -LiteralPath ('FileSystem::' + $leafNativePath) -PathType Leaf)) { throw $Failure }
    return (Get-Item -LiteralPath ('FileSystem::' + $leafNativePath) -Force -ErrorAction Stop).FullName
}

# Appx resolves wildcards and PSDrives even for native input. Qualify the
# filesystem provider and escape wildcard syntax without changing native identity.
function ConvertTo-FileSystemAppxPath([string] $NativePath) {
    return 'FileSystem::' + ($NativePath -replace '([`*?\[\]])', '`$1')
}
