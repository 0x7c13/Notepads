# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Build unsigned launchers. Compile against the final signed bundle for real installation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Payload,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [switch] $Preview
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'DevBuildTools.ps1')
$source = Resolve-DevFileSystemPath $Payload
if (![IO.Path]::GetDirectoryName($source)) { throw 'Use a payload subdirectory, not a drive or share root.' }
$source = $source.TrimEnd('\')
$output = Resolve-DevFileSystemPath $OutputDirectory
# The VC targets can decode %xx a second time when passing objects to LINK,
# even if the /p: argument is escaped. Reject ambiguous paths before writing.
if ($output -match '%[0-9a-f]{2}') { throw 'Choose an installer build directory without percent-encoded sequences.' }
if ([IO.Directory]::Exists($output)) { throw 'Select a new installer build directory.' }
if ($output.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Build the installer outside the payload directory.'
}
# Resolve existing directories by handle so a junction, short name or alternate
# drive spelling cannot put compiler outputs in the versioned payload.
if (!('Notepads.InstallerPaths' -as [type])) {
    Add-Type -Namespace Notepads -Name InstallerPaths -MemberDefinition @'
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
        string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file,
        System.Text.StringBuilder path, uint capacity, uint flags);

    public static string DirectoryPath(string path)
    {
        // OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, VOLUME_NAME_NT
        using (var file = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
        {
            if (file.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var name = new System.Text.StringBuilder(32768);
            uint length = GetFinalPathNameByHandle(file, name, (uint)name.Capacity, 2);
            if (length == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (length >= name.Capacity) throw new System.IO.PathTooLongException();
            return name.ToString().TrimEnd('\\') + "\\";
        }
    }
'@
}
$ancestor = [IO.Path]::GetDirectoryName($output.TrimEnd('\'))
while ($ancestor -and ![IO.Directory]::Exists($ancestor)) { $ancestor = [IO.Path]::GetDirectoryName($ancestor) }
if (!$ancestor) { throw 'Cannot locate the installer output parent directory.' }
$payloadPath = [Notepads.InstallerPaths]::DirectoryPath($source)
if ([Notepads.InstallerPaths]::DirectoryPath($ancestor).StartsWith($payloadPath, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Build the installer outside the payload directory.'
}
$bundle = @([IO.Directory]::GetFiles($source, '*.msixbundle'))
if ($bundle.Count -ne 1 -or [IO.Path]::GetFileName($bundle[0]) -cnotmatch '^Notepads\.GitHub_2\.\d+\.\d+\.0(_unsigned)?\.msixbundle$') {
    throw 'Expected one GitHub-channel bundle.'
}
if (!$Preview -and $bundle[0].EndsWith('_unsigned.msixbundle')) { throw 'Unsigned bundles require -Preview.' }
$receiptPath = if ($Preview) { Join-Path $source 'plan.json' }
else { Join-Path ([IO.Path]::GetDirectoryName($source)) 'installer-input.json' }
$receipt = [IO.File]::ReadAllText($receiptPath) | ConvertFrom-Json
if ($receipt.bundle -cne [IO.Path]::GetFileName($bundle[0]) -or (!$Preview -and $receipt.name -cne 'Notepads.GitHub')) {
    throw 'Unexpected installer input. Use the verified output of the channel tooling.'
}
$inputs = @{}
foreach ($entry in $receipt.files.PSObject.Properties) {
    if ($entry.Name -cne $receipt.bundle -and $entry.Name -cnotmatch '^Dependencies/(x64|x86|arm64|neutral)/[A-Za-z0-9.-]+\.appx$') {
        throw 'Unexpected entry in the installer receipt.'
    }
    $inputs.Add($entry.Name, $entry.Value)
}
$physical = @([IO.Directory]::GetFiles($source, '*', 'AllDirectories') | Where-Object {
    !$Preview -or $_.Substring($source.Length + 1) -cnotin @('plan.json', 'Notepads.appinstaller.preview.xml')
})
if ($physical.Count -ne $inputs.Count) { throw 'The payload files differ from the installer receipt.' }
foreach ($file in $physical) {
    $key = $file.Substring($source.Length + 1).Replace('\', '/')
    if (!$inputs.ContainsKey($key) -or (Get-FileHash -LiteralPath ('FileSystem::' + $file)).Hash -ine $inputs[$key]) {
        throw "Modified installer input: $key"
    }
}
$used = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($arch in 'x86', 'x64', 'arm64') {
    $paths = $receipt.dependencies.$arch
    if ($paths -isnot [array] -or !$paths.Count) { throw "Regenerate the offline plan with dependencies for $arch." }
    $names = @{}
    foreach ($key in $paths) {
        if ($key -isnot [string] -or $key -cnotmatch "^Dependencies/($arch|neutral)/([A-Za-z0-9.-]+)\.appx$" -or
            !$inputs.ContainsKey($key) -or $names.ContainsKey($Matches[2])) { throw "Invalid dependency for $arch." }
        $names.Add($Matches[2], $true)
        [void]$used.Add($key)
    }
}
if ($used.Count -ne $inputs.Count - 1) { throw 'Dependency lists differ from the installer receipt.' }
$hostPlatform = Get-DevHostPlatform
$sdk = [IO.Path]::Combine([Environment]::GetFolderPath('ProgramFilesX86'), "Windows Kits\10\bin\10.0.26100.0\$hostPlatform")
function New-PayloadRow([string] $Path) {
    $relative = $Path.Substring($source.Length + 1).Replace('\', '/')
    if ($relative -cnotmatch '^[a-zA-Z0-9_./-]+$') { throw "Unexpected file name: $relative" }
    if (!$Preview) {
        $verify = @('verify', '/pa', '/all')
        if ($Path -eq $bundle[0]) { $verify += '/tw' }
        & (Join-Path $sdk 'signtool.exe') @verify $Path | Out-Host
        if ($LASTEXITCODE) { throw "Signature verification failed: $relative" }
    }
    $digest = (Get-FileHash -LiteralPath ('FileSystem::' + $Path) -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($inputs[$relative] -ine $digest) { throw "Changed during verification: $relative" }
    return '{ L"' + $relative + '", "' + $digest + '" }'
}
$main = New-PayloadRow $bundle[0]
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($bundle[0])
try {
    $reader = [IO.StreamReader]::new($zip.GetEntry('AppxMetadata/AppxBundleManifest.xml').Open())
    try { $manifest = ([xml]$reader.ReadToEnd()).Bundle } finally { $reader.Dispose() }
    $identity = $manifest.Identity
    if ($identity.Name -cne 'Notepads.GitHub' -or $identity.Version -cne $receipt.version -or
        $identity.Publisher -cne $receipt.publisher -or $identity.Publisher -eq 'CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804' -or
        (!$Preview -and $identity.Publisher -eq 'CN=Notepads Offline Preview')) { throw 'Unexpected bundle identity.' }
    # A neutral framework used by two applications can be missing from one
    # architecture's receipt even though the union of all paths is complete.
    foreach ($arch in 'x86', 'x64', 'arm64') {
        $entries = @($manifest.Packages.Package | Where-Object { $_.Type -eq 'application' -and $_.Architecture -eq $arch })
        if ($entries.Count -ne 1) { throw "Expected one $arch application." }
        $stream = $zip.GetEntry($entries[0].FileName).Open()
        try {
            $inner = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
            try {
                $reader = [IO.StreamReader]::new($inner.GetEntry('AppxManifest.xml').Open())
                try { $app = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
            } finally { $inner.Dispose() }
        } finally { $stream.Dispose() }
        if ($app.Package.Identity.ProcessorArchitecture -ine $arch) { throw "Wrong inner architecture for $arch." }
        $included = @{}
        foreach ($key in $receipt.dependencies.$arch) {
            $included.Add([IO.Path]::GetFileNameWithoutExtension($key), [IO.Path]::Combine($source, $key))
        }
        $graph = @(Get-OfflineFrameworks -Manifest $app -Platform $arch -Included $included)
        if ($graph.Count -ne $included.Count) { throw "Unexpected installer dependencies for $arch." }
    }
} finally { $zip.Dispose() }
$project = Join-Path $PSScriptRoot 'OfflineInstaller/OfflineInstaller.vcxproj'
$repo = Split-Path -Parent $PSScriptRoot
# MSBuild decodes %xx escapes and splits /p: values at commas and semicolons.
# Keep its output paths identical to the directory we checked above.
$buildRoot = $output.Replace('%', '%25').Replace(',', '%2C').Replace(';', '%3B')
foreach ($arch in 'x86', 'x64', 'ARM64') {
    $build = Find-DevMSBuild $repo $arch $hostPlatform -ProbePendingReboot:$Preview
    if (!$build) { throw "Missing VS 2026 v145 tools for $arch." }
    $platform = if ($arch -eq 'x86') { 'Win32' } else { $arch }
    $machine = @{ x86='I386'; x64='AMD64'; ARM64='ARM64' }[$arch]
    $directory = [IO.Path]::Combine($output, $platform)
    $rows = foreach ($key in $receipt.dependencies.$arch) {
        $file = [IO.Path]::GetFullPath([IO.Path]::Combine($source, $key))
        $id = (Read-DevPackageManifest $file -FrameworkOnly).Package.Identity
        if ($id.ProcessorArchitecture -ine $key.Split('/')[1] -or $id.Name -cne [IO.Path]::GetFileNameWithoutExtension($file)) {
            throw "Framework mismatch: $file"
        }
        New-PayloadRow $file
    }
    if (!$rows) { throw "Missing dependencies for $arch" }
    [void][IO.Directory]::CreateDirectory($directory)
    $header = @(
        "constexpr WORD TargetArchitecture = IMAGE_FILE_MACHINE_$machine;"
        "constexpr bool PreviewBuild = $($Preview.IsPresent.ToString().ToLowerInvariant());"
        "constexpr Payload MainBundle = $main;"
        'constexpr Payload Dependencies[] = {'
        ($rows -join ", ")
        '};'
    )
    [IO.File]::WriteAllLines((Join-Path $directory 'Payload.h'), $header, [Text.Encoding]::ASCII)
    & $build.Path $project /nologo /v:minimal /p:Configuration=Release "/p:Platform=$platform" "/p:InstallerBuildRoot=$buildRoot"
    if ($LASTEXITCODE) { throw "Installer compilation failed for $arch." }
    $exe = [IO.Path]::Combine($directory, 'bin', 'Install.exe')
    Assert-DevNativeImage ([IO.File]::OpenRead($exe)) 'Install.exe' $arch
    Write-Output "Built $arch unsigned installer: $exe"
}
