# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Shared by Run-Dev.ps1 and its inert boundary tests. Windows PowerShell 5.1 compatible.
# PS7 parents can pass their module search paths to a Windows PowerShell child.
# Resolve verification commands from this engine before reading untrusted bundles.
if ($PSVersionTable.PSVersion.Major -lt 6) {
    Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1') -replace '([`*?\[\]])', '`$1')) -Force
    Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Security/Microsoft.PowerShell.Security.psd1') -replace '([`*?\[\]])', '`$1')) -Force
}

function Resolve-DevFileSystemPath([string] $Path) {
    $failure = 'This operation requires a filesystem path in the ordinary DOS/UNC namespace.'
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

# Appx resolves wildcards and PSDrives even for native input. Qualify the
# filesystem provider and escape wildcard syntax without changing native identity.
function ConvertTo-DevAppxPath([string] $NativePath) {
    return 'FileSystem::' + ($NativePath -replace '([`*?\[\]])', '`$1')
}

function Get-DevHostPlatform {
    $architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    switch ($architecture) {
        'X64' { return 'x64' }
        'Arm64' { return 'ARM64' }
        default { throw 'Building Notepads requires a 64-bit Windows x64 or ARM64 host.' }
    }
}

function Resolve-DevCppCompilerHost([string] $VCToolArchitecture) {
    # Compiler selection belongs to the evaluated project, not to the OS or
    # MSBuild executable's architecture. Never fill a gap with another host.
    switch -CaseSensitive ($VCToolArchitecture) {
        'NativeARM64' { return 'arm64' }
        'Native64Bit' { return 'x64' }
        'Native32Bit' { return 'x86' }
        default { throw "The selected MSBuild compiler host is missing or unsupported: '$VCToolArchitecture'." }
    }
}

function ConvertTo-DevProcessArgument([string] $Value) {
    # Start-Process joins its argument array; quote for Windows argv, including
    # backslashes immediately before a quote or the closing quote.
    return '"' + ([regex]::Replace($Value, '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
}

function Invoke-DevNativeCapture([string] $Executable, [string[]] $Arguments, [string] $WorkingDirectory) {
    # Discovery parses stdout only. PowerShell 5.1 turns redirected native stderr
    # into terminating errors under Stop; merging it also corrupts JSON/version output.
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $Executable
    $start.Arguments = ($Arguments | ForEach-Object { ConvertTo-DevProcessArgument $_ }) -join ' '
    $start.WorkingDirectory = if ($WorkingDirectory) { [IO.Path]::GetFullPath($WorkingDirectory) } else { $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath }
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    try {
        if (!$process.Start()) { throw "Cannot start native discovery: $Executable" }
        # Drain both pipes concurrently before waiting, including when either
        # stream exceeds the OS pipe buffer. No shell preference or exit state changes.
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        return [pscustomobject]@{ ExitCode = $process.ExitCode
            Stdout = $stdout.GetAwaiter().GetResult(); Stderr = $stderr.GetAwaiter().GetResult() }
    } finally { $process.Dispose() }
}

function Get-DevDotnetSdkVersion([string] $Repo, [string] $Executable = 'dotnet.exe') {
    $result = Invoke-DevNativeCapture $Executable @('--version') $Repo
    $version = $result.Stdout.Trim()
    if ($result.ExitCode -ne 0 -or $version -notmatch '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$') {
        throw "Cannot determine the repository .NET SDK version ($($result.ExitCode)): $($result.Stdout) $($result.Stderr)"
    }
    return $version
}

function Invoke-DevElevatedProcess([string] $Executable, [string[]] $Arguments,
    [switch] $AllowRebootRequired, [string] $RestartScript = 'Run-Dev.ps1') {
    $commandLine = ($Arguments | ForEach-Object { ConvertTo-DevProcessArgument $_ }) -join ' '
    $process = Start-Process -FilePath $Executable -ArgumentList $commandLine -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    try {
        $exitCode = $process.ExitCode
        if ($exitCode -eq 1641 -or ($exitCode -eq 3010 -and !$AllowRebootRequired)) {
            throw "Setup requires a Windows restart. Restart, then run $RestartScript again."
        }
        if ($exitCode -ne 0 -and !($exitCode -eq 3010 -and $AllowRebootRequired)) { throw "Setup failed with exit code $exitCode." }
        # Preflight may prove installed tools usable despite 3010. Ordinary
        # Run-Dev callers retain strict restart handling and no pipeline output.
        if ($AllowRebootRequired) { return $exitCode }
    } finally { $process.Dispose() }
}

function New-DevHttpClient {
    Add-Type -AssemblyName System.Net.Http
    $handler = [Net.Http.HttpClientHandler]::new()
    try {
        $handler.AllowAutoRedirect = $false
        return [Net.Http.HttpClient]::new($handler, $true)
    }
    catch {
        $handler.Dispose()
        throw
    }
}

function Save-DevDownload([string] $Uri, [string] $Path) {
    $address = $null
    if (![uri]::TryCreate($Uri, [UriKind]::Absolute, [ref]$address) -or $address.Scheme -ne 'https') {
        throw 'Tool downloads require an absolute HTTPS address.'
    }
    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw 'This operation requires a filesystem path in the ordinary DOS/UNC namespace.'
    }
    $qualifiedPath = if ($Path -match '^(?:[^\\/:]+[\\/])?[^\\/:]+::') {
        $Path
    }
    else {
        'FileSystem::' + $Path
    }
    $nativePath = Resolve-DevFileSystemPath $qualifiedPath
    Write-Host "Downloading $Uri"
    # Stream directly to a literal native file rather than Invoke-WebRequest -OutFile,
    # whose Windows PowerShell 5.1 path qualification expands wildcards ([ / ]).
    Add-Type -AssemblyName System.Net.Http
    $client = New-DevHttpClient
    $response = $null
    $sourceStream = $null
    $fileStream = $null
    $tempPath = $null
    try {
        $maxRedirects = 50
        $redirects = 0
        $currentUri = $address
        while ($true) {
            $response = $client.GetAsync($currentUri, [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
            $statusCode = if ($null -ne $response.PSObject.Properties['StatusCode'] -and $null -ne $response.StatusCode) { [int]$response.StatusCode } else { 0 }
            $location = if ($null -ne $response.PSObject.Properties['Headers'] -and $null -ne $response.Headers) { $response.Headers.Location } else { $null }
            if ($statusCode -in @(300, 301, 302, 303, 307, 308) -and $null -ne $location) {
                $baseUri = if ($null -ne $response.PSObject.Properties['RequestMessage'] -and $null -ne $response.RequestMessage -and $null -ne $response.RequestMessage.RequestUri) {
                    $response.RequestMessage.RequestUri
                }
                else {
                    $currentUri
                }
                if ($baseUri.Scheme -ine 'https') {
                    throw 'Tool downloads require an absolute HTTPS address.'
                }
                $nextUri = $null
                if (![uri]::TryCreate($baseUri, $location, [ref]$nextUri) -or !$nextUri.IsAbsoluteUri -or
                    $nextUri.Scheme -ine 'https' -or [string]::IsNullOrWhiteSpace($nextUri.Host)) {
                    throw 'Tool downloads require an absolute HTTPS address.'
                }
                if ($redirects -ge $maxRedirects) {
                    throw [Net.Http.HttpRequestException]::new("Too many automatic redirections were attempted ($maxRedirects).")
                }
                $previousResponse = $response
                $response = $null
                $previousRequest = $null
                try { $previousRequest = $previousResponse.RequestMessage } catch {}
                try { $previousResponse.Dispose() } catch {}
                if ($null -ne $previousRequest) { try { $previousRequest.Dispose() } catch {} }
                $currentUri = $nextUri
                $redirects++
                continue
            }
            break
        }
        $null = $response.EnsureSuccessStatusCode()
        if ($null -ne $response.RequestMessage -and $null -ne $response.RequestMessage.RequestUri -and
            $response.RequestMessage.RequestUri.Scheme -ine 'https') {
            throw 'Tool downloads require an absolute HTTPS address.'
        }
        $sourceStream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $parent = [IO.Path]::GetDirectoryName($nativePath)
        if ($parent) { [void][IO.Directory]::CreateDirectory($parent) }
        $candidateTempPath = $nativePath + '.' + [Guid]::NewGuid().ToString('N').Substring(0, 8) + '.tmp'
        $fileStream = [IO.File]::Open($candidateTempPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        $tempPath = $candidateTempPath
        $sourceStream.CopyTo($fileStream, 81920)
        $fileStream.Flush()
        $fileStream.Dispose()
        $fileStream = $null
        if ([IO.File]::Exists($nativePath)) {
            [IO.File]::Replace($tempPath, $nativePath, [NullString]::Value)
        }
        else {
            [IO.File]::Move($tempPath, $nativePath)
        }
        $tempPath = $null
    }
    finally {
        if ($null -ne $fileStream) { try { $fileStream.Dispose() } catch {} }
        if ($null -ne $sourceStream) { try { $sourceStream.Dispose() } catch {} }
        if ($null -ne $response) {
            $finalRequest = $null
            try { $finalRequest = $response.RequestMessage } catch {}
            try { $response.Dispose() } catch {}
            if ($null -ne $finalRequest) { try { $finalRequest.Dispose() } catch {} }
        }
        if ($null -ne $client) { try { $client.Dispose() } catch {} }
        if ($tempPath) {
            try {
                if ([IO.File]::Exists($tempPath)) { [IO.File]::Delete($tempPath) }
            }
            catch {}
        }
    }
}

function Expand-DevArchive([string] $Archive, [string] $Destination, [switch] $PackageLayout) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $root = [IO.Path]::GetFullPath($Destination).TrimEnd('\') + '\'
    $zip = [IO.Compression.ZipFile]::OpenRead($Archive)
    try {
        if ($PackageLayout) {
            $renames = Get-DevPackageNameMap $zip
            $targets = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
        }
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('/', '\')
            if ([IO.Path]::IsPathRooted($name) -or $name.Contains(':')) { throw 'Archive entry escapes its destination.' }
            if ($PackageLayout -and $renames.ContainsKey($name)) { $name = $renames[$name] }
            $target = [IO.Path]::GetFullPath([IO.Path]::Combine($root, $name))
            if (!$target.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw 'Archive entry escapes its destination.' }
            if ($PackageLayout -and !$name.EndsWith('\')) { $targets.Add($target, $entry) }
        }
        if ($PackageLayout) {
            # Write only the final paths. An encoded directory can otherwise
            # occupy the path of a file with a literal percent sign.
            foreach ($target in $targets.Keys) {
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
                [IO.Compression.ZipFileExtensions]::ExtractToFile($targets[$target], $target)
            }
            return
        }
    } finally { $zip.Dispose() }
    [IO.Compression.ZipFile]::ExtractToDirectory($Archive, $Destination)
}

# ZIP entries in an MSIX use URI-escaped names. A loose layout needs the
# physical names from the block map, including the Explorer ShellNew template.
function Get-DevPackageNameMap($Zip) {
    $map = $Zip.GetEntry('AppxBlockMap.xml')
    if (!$map) { return @{} }
    $reader = [IO.StreamReader]::new($map.Open())
    try { $blockMap = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    # ZIP and block map names have exact spelling. The extraction target
    # dictionary separately rejects paths that would alias on Windows.
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $blockMap.BlockMap.File) { [void]$names.Add($item.Name.Replace('/', '\')) }
    $files = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $Zip.Entries) {
        $name = $entry.FullName.Replace('/', '\')
        if (!$name.EndsWith('\')) { [void]$files.Add($name) }
    }
    # A literal percent escape can itself be a declared name. Only a name
    # outside the map forces a rename. Follow occupied destinations, e.g.
    # a%2520b -> a%20b -> a b, decoding each source exactly once.
    $moves = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    $targets = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($relative in $files) {
        if (!$relative.Contains('%') -or $names.Contains($relative)) { continue }
        $source = $relative
        while ($files.Contains($source)) {
            $parts = foreach ($segment in $source.Split('\')) {
                $part = [Uri]::UnescapeDataString($segment)
                if (!$part -or $part -match '[\\/:]|[. ]$') { throw 'Invalid MSIX file name.' }
                $part
            }
            $physical = $parts -join '\'
            if ($physical -ceq $source -or !$names.Contains($physical) -or !$targets.Add($physical)) {
                throw "Invalid or conflicting MSIX file name: $source"
            }
            $moves.Add($source, $physical)
            $source = $physical
        }
    }
    return $moves
}

function Expand-DevPackageLayout([string] $Archive, [string] $Destination) {
    Expand-DevArchive $Archive $Destination -PackageLayout
}

function Get-DevSdkDownload($Metadata, [version] $Required, [string] $Platform) {
    $rid = 'win-' + $Platform.ToLowerInvariant()
    $sdks = @($Metadata.releases | ForEach-Object { $_.sdks; $_.sdk })
    $sdk = $sdks | Where-Object {
        $_.version -match '^\d+\.\d+\.\d+$' -and
        ([version]$_.version).Major -eq $Required.Major -and ([version]$_.version).Minor -eq $Required.Minor -and
        [math]::Floor(([version]$_.version).Build / 100) -eq [math]::Floor($Required.Build / 100) -and
        [version]$_.version -ge $Required
    } | Sort-Object { [version]$_.version } -Descending | Select-Object -First 1
    $file = @($sdk.files | Where-Object { $_.rid -eq $rid -and $_.url -match '\.zip$' })
    if ($file.Count -ne 1 -or $file[0].hash -notmatch '^[0-9a-fA-F]{128}$') {
        throw "No verified $rid SDK download in the required $Required feature band."
    }
    return [pscustomobject]@{ Version = $sdk.version; Url = $file[0].url; Hash = $file[0].hash }
}

function Get-DevBinaryPlatform([string] $Path) {
    $stream = [IO.File]::OpenRead($Path)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw 'Not a Windows executable.' }
        $stream.Position = 60
        $stream.Position = $reader.ReadUInt32()
        if ($reader.ReadUInt32() -ne 0x4550) { throw 'Missing PE signature.' }
        switch ($reader.ReadUInt16()) {
            0xaa64 { return 'ARM64' }
            0x8664 { return 'x64' }
            0x014c { return 'x86' }
            default { throw 'Unsupported executable architecture.' }
        }
    } finally { $reader.Dispose() }
}

function Find-DevDotnet([string] $Repo, [string] $ToolsRoot) {
    $hostPlatform = Get-DevHostPlatform
    $command = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    $candidates = @()
    if (Test-Path -LiteralPath ('FileSystem::' + $ToolsRoot)) {
        $candidates += @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $ToolsRoot) -Directory -Filter 'dotnet-*' |
            ForEach-Object { Join-Path $_.FullName 'dotnet.exe' })
    }
    if ($command) { $candidates += $command.Source }
    $candidates += Join-Path $env:ProgramFiles 'dotnet/dotnet.exe'
    foreach ($candidate in $candidates | Select-Object -Unique) {
        if (!(Test-Path -LiteralPath ('FileSystem::' + $candidate) -PathType Leaf)) { continue }
        try {
            # MSBuild and the AOT compiler must use the native host SDK, even when
            # an emulated dotnet.exe happens to be first on PATH.
            if ((Get-DevBinaryPlatform $candidate) -ne $hostPlatform) { continue }
            $version = Get-DevDotnetSdkVersion $Repo $candidate
            if ($version -match '^\d+\.\d+\.\d+$') {
                return [pscustomobject]@{ Path = $candidate; Version = $version }
            }
        } catch { Write-Verbose "SDK at $candidate is not usable: $_" }
    }
    return $null
}

function Install-DevDotnet([string] $Repo, [string] $ToolsRoot, [string] $Platform) {
    $required = (Get-Content -LiteralPath ('FileSystem::' + (Join-Path $Repo 'global.json')) -Raw | ConvertFrom-Json).sdk
    if ($required.rollForward -ne 'latestPatch' -or $required.allowPrerelease) {
        throw 'The automatic SDK installer expects the repository stable/latestPatch global.json policy.'
    }
    $version = [version]$required.version
    $metadata = Invoke-RestMethod -Uri "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$($version.Major).$($version.Minor)/releases.json"
    $download = Get-DevSdkDownload $metadata $version $Platform
    $archive = Join-Path $ToolsRoot "dotnet-$($download.Version)-$Platform.zip"
    Save-DevDownload $download.Url $archive
    if ((Get-FileHash -LiteralPath ('FileSystem::' + $archive) -Algorithm SHA512).Hash -ine $download.Hash) { throw '.NET SDK SHA-512 verification failed.' }
    $destination = Join-Path $ToolsRoot ("dotnet-$($download.Version)-$Platform-" + [Guid]::NewGuid().ToString('N'))
    Expand-DevArchive $archive $destination
    return Find-DevDotnet $Repo $ToolsRoot
}

function Get-DevUwpCppComponentGroup([string] $ProductId) {
    if ($ProductId -eq 'Microsoft.VisualStudio.Product.BuildTools') {
        return 'Microsoft.VisualStudio.ComponentGroup.UWP.VC.BuildTools'
    }
    return 'Microsoft.VisualStudio.ComponentGroup.UWP.VC'
}

function Get-DevBuildComponents([string] $Platform) {
    @('Microsoft.VisualStudio.Workload.UniversalBuildTools',
        (Get-DevUwpCppComponentGroup 'Microsoft.VisualStudio.Product.BuildTools'),
        'Microsoft.VisualStudio.Component.VC.Tools.x86.x64',
        'Microsoft.VisualStudio.Component.Windows11SDK.26100')
    if ($Platform -eq 'ARM64') {
        'Microsoft.VisualStudio.Component.VC.Tools.ARM64'
        'Microsoft.VisualStudio.Component.UWP.VC.ARM64'
    }
}

function Get-DevVSInstances {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (!(Test-Path -LiteralPath ('FileSystem::' + $vswhere) -PathType Leaf)) { return @() }
    # Include existing instances so installation can add components in place.
    $result = Invoke-DevNativeCapture $vswhere @('-all', '-products', '*', '-version', '[18.0,19.0)', '-format', 'json')
    if ($result.ExitCode -ne 0) { throw "Visual Studio Installer discovery failed: $($result.Stderr)" }
    # Assign before enumeration: PS5.1 emits a JSON array as one pipeline item.
    $instances = $result.Stdout | ConvertFrom-Json
    return @($instances)
}

function Find-DevMSBuild([string] $Repo, [string] $Platform, [string] $HostPlatform, [switch] $ProbePendingReboot) {
    # Preview builds may recheck a complete instance after Setup returned 3010.
    # Prefer ready instances and apply the same tool and SDK checks to every candidate.
    foreach ($instance in Get-DevVSInstances | Where-Object { $_.isComplete -and (!$_.isRebootRequired -or $ProbePendingReboot) } |
        Sort-Object { [bool]$_.isRebootRequired }, { $_.productId -ne 'Microsoft.VisualStudio.Product.BuildTools' }) {
        $root = $instance.installationPath
        $hostFolder = if ($HostPlatform -eq 'ARM64') { 'arm64/' } else { '' }
        $msbuild = Join-Path $root "MSBuild/Current/Bin/${hostFolder}MSBuild.exe"
        if (!(Test-Path -LiteralPath ('FileSystem::' + $msbuild) -PathType Leaf)) { continue }
        $nativePlatform = if ($Platform -eq 'x86') { 'Win32' } else { $Platform }
        try {
            $result = Invoke-DevNativeCapture $msbuild @((Join-Path $Repo 'src/Notepads.Editor/WinUIEditor/Notepads.Editor.vcxproj'),
                '/nologo', '/v:q', '/p:Configuration=Release', "/p:Platform=$nativePlatform",
                '/getProperty:MSBuildVersion,PlatformToolset,VCToolsInstallDir,VCTargetsPath,WindowsSdkDir,WindowsTargetPlatformVersion,VCToolArchitecture') $Repo
            if ($result.ExitCode -ne 0) { throw "MSBuild discovery failed ($($result.ExitCode)): $($result.Stdout) $($result.Stderr)" }
            $properties = ($result.Stdout | ConvertFrom-Json).Properties
            # SDK 10.0.404's minimumMSBuildVersion is 18.0.0.
            if ([version]$properties.MSBuildVersion -lt [version]'18.0.0') {
                throw '.NET SDK 10.0.404 requires MSBuild 18.0 or later. Update Visual Studio / Build Tools 2026.'
            }
            $installationRoot = [IO.Path]::GetFullPath($root).TrimEnd('\') + '\'
            foreach ($directory in @($properties.VCToolsInstallDir, $properties.VCTargetsPath)) {
                if (!$directory -or ![IO.Path]::GetFullPath($directory).StartsWith($installationRoot, [StringComparison]::OrdinalIgnoreCase)) {
                    throw 'Native targets and compiler must belong to the selected installation.'
                }
            }
            if ($properties.PlatformToolset -ne 'v145') { throw 'The v145 toolset is required.' }
            $compilerHost = Resolve-DevCppCompilerHost $properties.VCToolArchitecture
            $target = $Platform.ToLowerInvariant()
            $sdk = $properties.WindowsTargetPlatformVersion
            $required = @(
                (Join-Path $root 'MSBuild/Microsoft/WindowsXaml/v18.0/Microsoft.Windows.UI.Xaml.CSharp.targets'),
                (Join-Path $root 'MSBuild/Microsoft/VisualStudio/v18.0/AppxPackage/Microsoft.AppXPackage.Targets'),
                (Join-Path $properties.VCToolsInstallDir "bin/Host$compilerHost/$target/cl.exe"),
                (Join-Path $properties.VCToolsInstallDir "lib/$target/uwp/vccorlib.lib"),
                (Join-Path $properties.WindowsSdkDir "Include/$sdk/um/Windows.h"),
                (Join-Path $properties.WindowsSdkDir "Lib/$sdk/um/$target/kernel32.lib"))
            foreach ($file in $required) { if (!(Test-Path -LiteralPath ('FileSystem::' + $file) -PathType Leaf)) { throw "Missing $file" } }
            return [pscustomobject]@{ Path = $msbuild; Installation = $root; Version = $instance.installationVersion }
        } catch { Write-Host "Incomplete build tools at ${root}: $_" }
    }
    return $null
}

function Install-DevBuildTools([string] $ToolsRoot, [string] $Platform) {
    $bootstrapper = Join-Path $ToolsRoot 'vs_BuildTools.exe'
    Save-DevDownload 'https://aka.ms/vs/18/stable/vs_BuildTools.exe' $bootstrapper
    # Security performs another provider lookup after resolving LiteralPath.
    # Canonicalize ordinary aliases before using an extended physical spelling,
    # so both lookups verify the same file that native execution will open.
    $bootstrapper = Resolve-DevFileSystemPath ('FileSystem::' + $bootstrapper)
    $signaturePath = if ($bootstrapper.StartsWith('\\', [StringComparison]::Ordinal)) {
        '\\?\UNC\' + $bootstrapper.Substring(2)
    } else { '\\?\' + $bootstrapper }
    $signature = Get-AuthenticodeSignature -LiteralPath ('FileSystem::' + $signaturePath)
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|,\s*)O=Microsoft Corporation(,|$)') {
        throw 'Build Tools bootstrapper does not have a valid Microsoft signature.'
    }
    $existing = @(Get-DevVSInstances | Where-Object productId -eq 'Microsoft.VisualStudio.Product.BuildTools')
    if ($existing.Count -and $existing[0].isRebootRequired) { throw 'Build Tools requires a Windows restart. Restart, then run Run-Dev.ps1 again.' }
    $arguments = @('--quiet', '--wait', '--norestart')
    if ($existing.Count) { $arguments = @('modify', '--installPath', $existing[0].installationPath) + $arguments }
    foreach ($component in Get-DevBuildComponents $Platform) { $arguments += @('--add', $component) }
    Write-Host 'Installing Build Tools 2026. Windows may request administrator approval; no Visual Studio IDE is installed.'
    Write-Host 'Microsoft terms: https://visualstudio.microsoft.com/license-terms/vs2026-ga-diagnostic-buildtools/'
    Invoke-DevElevatedProcess $bootstrapper $arguments
}

function Read-DevPackageManifest([string] $Package, [switch] $FrameworkOnly) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Package)
    try {
        $entry = $zip.GetEntry('AppxManifest.xml')
        if (!$entry) { throw "Missing package manifest: $Package" }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $manifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
        # Structural preflight only. Windows checks signature trust during deployment.
        if ($FrameworkOnly) {
            $identity = $manifest.DocumentElement.SelectSingleNode("*[local-name()='Identity']")
            $framework = $manifest.DocumentElement.SelectSingleNode("*[local-name()='Properties']/*[local-name()='Framework']")
            $signature = $zip.GetEntry('AppxSignature.p7x')
            if (!$identity -or !$framework -or $framework.InnerText.Trim() -notin @('true', '1') -or
                $identity.GetAttribute('ResourceId') -or !$signature -or !$signature.Length) { return }
            if (!$identity.HasAttribute('ProcessorArchitecture')) {
                $identity.SetAttribute('ProcessorArchitecture', 'neutral')
            }
        }
        return $manifest
    } finally { $zip.Dispose() }
}

function Assert-DevManifest([xml] $Manifest, [string] $Platform,
    [ValidateSet('Notepads-Dev', '19282JackieLiu.Notepads-Beta')][string] $Name = 'Notepads-Dev') {
    $identity = $Manifest.Package.Identity
    $apps = @($Manifest.Package.Applications.Application)
    if ($identity.Name -ne $Name -or $identity.Publisher -ne 'CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804' -or
        $identity.ProcessorArchitecture -ine $Platform -or $apps.Count -ne 1 -or $apps[0].Id -ne 'App' -or
        $apps[0].Executable -ne 'Notepads.exe' -or $apps[0].EntryPoint -ne 'Notepads.App') {
        throw "Only the matching $Name application may be deployed."
    }
}

function Invoke-DevNativeLogged([string] $Executable, [string[]] $Arguments, [string] $Log) {
    # Windows PowerShell 5.1 wraps redirected stderr as ErrorRecords.
    # Log them and let the native exit code decide whether the build failed.
    $ErrorActionPreference = 'Continue'
    $previousExitCode = Get-Variable LASTEXITCODE -Scope Global -ValueOnly -ErrorAction Ignore
    try {
        $global:LASTEXITCODE = $null
        & $Executable @Arguments 2>&1 | Out-File -LiteralPath ('FileSystem::' + $Log) -ErrorAction Stop
        if ($null -eq $global:LASTEXITCODE) { throw "No native exit code from $Executable. See $Log" }
        return $global:LASTEXITCODE
    }
    finally { $global:LASTEXITCODE = $previousExitCode }
}

function Build-DevDocumentAssetBroker([string] $MSBuild, [string] $Repo, [string] $Platform, [string] $Output) {
    $nativePlatform = if ($Platform -eq 'x86') { 'Win32' } else { $Platform }
    $directory = [IO.Path]::GetFullPath($Output).TrimEnd('\') + '\'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $directory) -Force
    $log = Join-Path $directory 'desktop-bridge.log'
    $project = Join-Path $Repo 'src/Notepads.DocumentAssets/Notepads.DocumentAssets.vcxproj'
    # A forward slash preserves the directory suffix through PS5's native quoting.
    $outputArgument = $directory.TrimEnd('\') + '/'
    $code = Invoke-DevNativeLogged $MSBuild @($project, '/nologo', '/v:minimal', '/t:Build',
        '/p:Configuration=Release', "/p:Platform=$nativePlatform", "/p:OutDir=$outputArgument") $log
    if ($code -ne 0) { throw "Desktop bridge build failed ($code). See $log" }
    $exe = Join-Path $directory 'Notepads.DocumentAssets.exe'
    if (!(Test-Path -LiteralPath ('FileSystem::' + $exe) -PathType Leaf)) { throw "Desktop bridge executable is missing: $exe" }
    return $exe
}

function Assert-DevNativeImage([IO.Stream] $Stream, [string] $Name, [string] $Architecture) {
    $reader = [IO.BinaryReader]::new($Stream)
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw "Invalid PE image: $Name" }
        $null = $reader.ReadBytes(58)
        $offset = $reader.ReadUInt32()
        if ($offset -lt 64 -or $offset -gt 1048576) { throw 'Invalid PE header offset.' }
        $null = $reader.ReadBytes($offset - 64)
        if ($reader.ReadUInt32() -ne 0x4550) { throw 'Invalid PE signature.' }
        $machine = $reader.ReadUInt16()
        $expectedMachine = switch ($Architecture) {
            'x86' { 0x014c }
            'x64' { 0x8664 }
            'arm64' { 0xaa64 }
            default { throw "Unsupported package architecture: $Architecture" }
        }
        if ($machine -ne $expectedMachine) {
            throw "Native image architecture does not match ${Architecture}: $Name"
        }
        $null = $reader.ReadBytes(18)
        $magic = $reader.ReadUInt16()
        $expectedMagic = if ($Architecture -eq 'x86') { 0x10B } else { 0x20B }
        if ($magic -ne $expectedMagic) { throw "Invalid optional header for ${Architecture}: $Name" }
        $directoryOffset = switch ($magic) { 0x10B { 96 } 0x20B { 112 } default { throw 'Invalid optional header.' } }
        $null = $reader.ReadBytes($directoryOffset - 2 + 14 * 8)
        if ($reader.ReadUInt32() -ne 0) { throw "Managed image in Native AOT package: $Name" }
    } finally { $reader.Dispose() }
}

function Add-DevDocumentAssetBroker([string] $Layout, [string] $Executable) {
    $name = 'Notepads.DocumentAssets.exe'
    if (!(Test-Path -LiteralPath ('FileSystem::' + $Executable) -PathType Leaf)) { throw "Desktop bridge executable is missing: $Executable" }
    $manifestPath = Join-Path $Layout 'AppxManifest.xml'
    [xml]$manifest = Get-Content -LiteralPath ('FileSystem::' + $manifestPath) -Raw
    $package = $manifest.DocumentElement
    Assert-DevNativeImage ([IO.File]::OpenRead($Executable)) $name $package.Identity.ProcessorArchitecture
    # The loose layout is outside the Store and uses the author credit.
    $package.Properties.PublisherDisplayName = 'Jiaqi (0x7c13) Liu'
    $application = $package.Applications.Application
    $extensions = $application.Extensions
    $capabilities = $package.Capabilities
    if (!$extensions -or !$capabilities -or
        @($extensions.ChildNodes | Where-Object Category -eq 'windows.fullTrustProcess').Count -or
        @($capabilities.ChildNodes | Where-Object Name -eq 'runFullTrust').Count) {
        throw 'The loose layout must have an unmodified Notepads application manifest.'
    }
    $desktop = 'http://schemas.microsoft.com/appx/manifest/desktop/windows10'
    $restricted = 'http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities'
    $extension = $manifest.CreateElement('desktop', 'Extension', $desktop)
    $extension.SetAttribute('Category', 'windows.fullTrustProcess')
    $extension.SetAttribute('Executable', $name)
    $null = $extensions.AppendChild($extension)
    $capability = $manifest.CreateElement('rescap', 'Capability', $restricted)
    $capability.SetAttribute('Name', 'runFullTrust')
    $null = $capabilities.AppendChild($capability)
    if (($package.GetAttribute('IgnorableNamespaces') -split '\s+') -notcontains 'desktop') {
        $package.SetAttribute('xmlns:desktop', $desktop)
        $package.SetAttribute('IgnorableNamespaces', ($package.GetAttribute('IgnorableNamespaces') + ' desktop').Trim())
    }
    Copy-Item -LiteralPath ('FileSystem::' + $Executable) -Destination ('FileSystem::' + (Join-Path $Layout $name))
    $manifest.Save($manifestPath)
}

function Get-DevRegistrationSetting {
    # Windows checks the native view even when the caller is a 32-bit shell.
    $machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
    try {
        $key = $machine.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock')
        if ($key) {
            try { return $key.GetValue('AllowDevelopmentWithoutDevLicense') }
            finally { $key.Dispose() }
        }
    } finally { $machine.Dispose() }
}

function Test-DevRegistrationEnabled {
    return (Get-DevRegistrationSetting) -eq 1
}

function Enable-DevRegistration {
    if (Test-DevRegistrationEnabled) { return }
    Write-Host 'Windows Developer Mode is disabled. Requesting administrator approval to enable development package registration.'
    $command = @'
$ErrorActionPreference = 'Stop'
try {
    $machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
    try {
        # Open an existing key without replacing its other settings.
        $key = $machine.CreateSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock')
        try { $key.SetValue('AllowDevelopmentWithoutDevLicense', 1, 'DWord') }
        finally { $key.Dispose() }
    } finally { $machine.Dispose() }
} catch { Write-Error $_; exit 1 }
'@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    Invoke-DevElevatedProcess (Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe') @('-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded)
    if (!(Test-DevRegistrationEnabled)) {
        throw 'Windows development package registration is still disabled.'
    }
}

# Frameworks may omit the entire Dependencies element, or only declare
# TargetDeviceFamily. Query the optional children without relying on null member access.
function Get-DevPackageDependencies([xml] $Manifest) {
    $Manifest.DocumentElement.SelectNodes("*[local-name()='Dependencies']/*[local-name()='PackageDependency']")
}

function Find-DevFrameworkPackage($Dependency, [string] $PackageRoot, [string] $Platform, [switch] $Highest) {
    $best = $null
    foreach ($file in Get-ChildItem -LiteralPath ('FileSystem::' + $PackageRoot) -Recurse -File -Force -Filter '*.appx') {
        $candidate = Read-DevPackageManifest $file.FullName -FrameworkOnly
        if (!$candidate) { continue }
        $identity = $candidate.Package.Identity
        if ($identity.Name -eq $Dependency.Name -and $identity.Publisher -eq $Dependency.Publisher -and
            $identity.ProcessorArchitecture -in @($Platform, 'neutral') -and
            [version]$identity.Version -ge [version]$Dependency.MinVersion) {
            if (!$Highest) { return $file.FullName }
            if (!$best -or [version]$identity.Version -gt $bestVersion) {
                $best = $file.FullName
                $bestVersion = [version]$identity.Version
            }
        }
    }
    if ($best) { return $best }
    throw "Missing framework package $($Dependency.Name). See $PackageRoot."
}

function Get-OfflineInstallRoot {
    $local = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    if (!$local) { throw 'The current user has no LocalAppData folder.' }
    [IO.Path]::Combine($local, 'Programs\Notepads')
}

# Offline ZIPs must contain the entire framework graph even on a provisioned host.
# Resolve it at export and again before deployment. Never add unrelated siblings.
function Get-OfflineFrameworks($Manifest, [string] $PackageRoot, [string] $Platform, [hashtable] $Included) {
    $selected = @{}
    $visiting = @{}
    function Resolve-OfflineDependency($Dependency) {
        $name = $Dependency.Name
        if (!$name -or !$Dependency.Publisher) { throw 'Incomplete framework identity.' }
        if ($visiting[$name]) { throw "Circular framework dependency: $name" }
        if ($selected[$name]) {
            $identity = $selected[$name]
            if ($identity.Publisher -ne $Dependency.Publisher -or [version]$identity.Version -lt [version]$Dependency.MinVersion) {
                throw "Conflicting framework requirements: $name"
            }
            return
        }
        $visiting[$name] = $true
        if ($null -ne $Included) {
            $path = $Included[$name]
            if (!$path) { throw "Missing $Platform installer dependency: $name" }
        } else {
            $path = Find-DevFrameworkPackage $Dependency $PackageRoot $Platform -Highest
        }
        $candidate = Read-DevPackageManifest $path -FrameworkOnly
        if (!$candidate) { throw "Invalid offline framework: $path" }
        $identity = $candidate.Package.Identity
        if ($identity.Name -ine $name -or $identity.Publisher -ine $Dependency.Publisher -or
            $identity.ProcessorArchitecture -notin @($Platform, 'neutral') -or
            [version]$identity.Version -lt [version]$Dependency.MinVersion) { throw "Invalid offline framework: $path" }
        foreach ($child in Get-DevPackageDependencies $candidate) { Resolve-OfflineDependency $child }
        $visiting[$name] = $false
        $selected[$name] = $identity
        [pscustomobject]@{ Path = $path; Identity = $identity }
    }
    foreach ($item in Get-DevPackageDependencies $Manifest) { Resolve-OfflineDependency $item }
}

function Get-MissingOfflineFrameworkPaths($Manifest, [string] $PackageRoot, [string] $Platform) {
    foreach ($framework in Get-OfflineFrameworks $Manifest $PackageRoot $Platform) {
        $id = $framework.Identity
        $installed = @(Get-AppxPackage -Name $id.Name -ErrorAction Stop | Where-Object {
            $_.Publisher -eq $id.Publisher -and $_.Architecture -in @($Platform, 'Neutral') -and
            [version]$_.Version -ge [version]$id.Version -and [string]$_.Status -eq 'Ok'
        })
        if (!$installed.Count) { $framework.Path }
    }
}

function Register-DevLayout([string] $Layout, [string] $PackageRoot, [string] $Platform,
    [ValidateSet('Notepads-Dev', '19282JackieLiu.Notepads-Beta')][string] $Name = 'Notepads-Dev',
    [scriptblock] $BeforeRegister) {
    $manifestPath = Join-Path $Layout 'AppxManifest.xml'
    [xml]$manifest = Get-Content -LiteralPath ('FileSystem::' + $manifestPath) -Raw
    Assert-DevManifest $manifest $Platform $Name
    if (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $Layout 'Notepads.exe')) -PathType Leaf)) { throw 'The development layout is missing Notepads.exe.' }
    $dependencyPaths = @()
    $offline = $Name -eq '19282JackieLiu.Notepads-Beta'
    if ($offline) {
        $dependencyPaths = @(Get-MissingOfflineFrameworkPaths $manifest $PackageRoot $Platform)
    }
    else {
        foreach ($dependency in Get-DevPackageDependencies $manifest) {
            $installed = @(Get-AppxPackage -Name $dependency.Name | Where-Object {
                $_.Publisher -eq $dependency.Publisher -and $_.Architecture -in @($Platform, 'Neutral') -and
                [version]$_.Version -ge [version]$dependency.MinVersion -and [string]$_.Status -eq 'Ok'
            })
            if ($installed.Count) { continue }
            $dependencyPaths += Find-DevFrameworkPackage $dependency $PackageRoot $Platform
        }
    }
    if ($BeforeRegister) { & $BeforeRegister }
    Enable-DevRegistration
    # Never uninstall a package, force-close an app, or reset its application data.
    # Packaged, signed frameworks use normal deployment. DependencyPath on a
    # Register call requires DisableDevelopmentMode, which is incompatible with
    # our loose development layout. AppX rejects unrelated sibling frameworks:
    # only supply packages that this framework actually declares as dependencies.
    foreach ($path in $dependencyPaths) {
        $siblings = @()
        if (!$offline) {
            $required = @(Get-DevPackageDependencies (Read-DevPackageManifest $path) | ForEach-Object Name)
            $siblings = @($dependencyPaths | Where-Object {
                $_ -ne $path -and (Read-DevPackageManifest $_).Package.Identity.Name -in $required
            })
        }
        if ($siblings.Count) { Add-AppxPackage -Path (ConvertTo-DevAppxPath $path) -DependencyPath @($siblings | ForEach-Object { ConvertTo-DevAppxPath $_ }) }
        else { Add-AppxPackage -Path (ConvertTo-DevAppxPath $path) }
    }
    if ($BeforeRegister) { & $BeforeRegister }
    Add-AppxPackage -Register (ConvertTo-DevAppxPath $manifestPath)
    $registered = Get-AppxPackage -Name $Name | Where-Object {
        $_.Publisher -eq $manifest.Package.Identity.Publisher -and $_.Architecture -ieq $Platform -and
        [IO.Path]::GetFullPath($_.InstallLocation).TrimEnd('\') -ieq [IO.Path]::GetFullPath($Layout).TrimEnd('\')
    }
    if (@($registered).Count -ne 1) { throw 'The development registration does not match the built layout.' }
    return $registered
}
