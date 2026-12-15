# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

param([Parameter(Mandatory)][string] $Path, [string[]] $ExpectedArchitectures, [string] $ExpectedVersion = '')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$architectures = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

. (Join-Path $PSScriptRoot 'DevBuildTools.ps1')
if ($ExpectedVersion) {
    if ($ExpectedVersion -notmatch '^\d+(\.\d+){0,3}$') { throw 'ExpectedVersion must contain one to four numeric components.' }
    $ExpectedVersion = (($ExpectedVersion -split '\.') + @('0', '0', '0'))[0..3] -join '.'
}

function Test-Package($Archive, [string] $Name, [bool] $StoreUpload, $SymbolPackages) {
    $entry = $Archive.GetEntry('AppxManifest.xml')
    if (!$entry) { throw "Missing manifest: $Name" }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
    if ($StoreUpload -and (($Archive.Entries | Where-Object Name -ieq 'Notepads.DocumentAssets.exe' | Select-Object -First 1) -or
        $manifest.SelectNodes("//*[local-name()='Extension' and @Category='windows.fullTrustProcess']").Count -or
        $manifest.SelectNodes("//*[local-name()='Capability' and @Name='runFullTrust']").Count)) {
        throw "DocumentAssets/full-trust declarations are forbidden in Store uploads: $Name"
    }
    $applications = $manifest.SelectNodes("/*[local-name()='Package']/*[local-name()='Applications']/*[local-name()='Application']")
    if ($applications.Count -eq 0) { return } # Resource package.
    $identity = $manifest.SelectSingleNode("/*[local-name()='Package']/*[local-name()='Identity']")
    $architecture = $identity.GetAttribute('ProcessorArchitecture')
    $null = $architectures.Add($architecture)
    if ($Archive.GetEntry('Notepads.exe')) {
        # The validator is also distributed without a source checkout. CI passes
        # its checked project version explicitly; resource/other-app packages
        # must not be mistaken for the Notepads application.
        if ($ExpectedVersion -and $identity.GetAttribute('Version') -cne $ExpectedVersion) {
            throw "Package version $($identity.GetAttribute('Version')) does not match expected version ${ExpectedVersion}: $Name"
        }
        if ($null -ne $SymbolPackages) { $SymbolPackages.Add([IO.Path]::GetFileNameWithoutExtension($Name)) }
        $dependencies = @($manifest.Package.Dependencies.PackageDependency.Name)
        $hasVCLibs = 'Microsoft.VCLibs.140.00' -in $dependencies -or 'Microsoft.VCLibs.140.00.Debug' -in $dependencies
        if ('Microsoft.UI.Xaml.2.8' -notin $dependencies -or
            'Microsoft.Services.Store.Engagement' -notin $dependencies -or !$hasVCLibs) {
            throw "Missing native framework dependency: $Name"
        }
        $families = @($manifest.Package.Dependencies.TargetDeviceFamily)
        if ($families.Count -ne 1 -or $families[0].Name -ne 'Windows.Desktop' -or
            $families[0].MinVersion -ne '10.0.22000.0') {
            throw "Unexpected minimum Windows version: $Name"
        }
        foreach ($required in @('Notepads.Markdown.dll', 'Notepads.Markdown.winmd', 'Notepads.Markdown.pri',
            'Notepads.Markdown/Themes/Generic.xaml', 'ThirdPartyNotices/Notepads.Markdown/LICENSE')) {
            if (!$Archive.GetEntry($required)) { throw "Missing Markdown package asset ${required}: $Name" }
        }
        if (!@($Archive.Entries | Where-Object {
            $_.FullName -like 'ThirdPartyNotices/Notepads.Markdown/*/*' -and $_.Name -like '*LICENSE*'
        }).Count) { throw "Missing Markdown third-party notices: $Name" }
        foreach ($required in @('README.txt', 'Inventory.json',
            'Microsoft.Windows.CsWinRT/LICENSE', 'Microsoft.Windows.CsWinRT/NOTICE.txt',
            'Microsoft.UI.Xaml/license.txt', 'Microsoft.Web.WebView2/LICENSE.txt', 'Microsoft.Web.WebView2/NOTICE.txt',
            'CommunityToolkit.Common/License.md', 'CommunityToolkit.Common/ThirdPartyNotices.txt',
            'Microsoft.Services.Store.Engagement/License.rtf', 'Microsoft.Services.Store.Engagement/Redist.txt',
            'UTF.Unknown/README.md', 'UTF.Unknown/MPL-1.1.txt', 'UTF.Unknown/gpl-2.0.txt', 'UTF.Unknown/lgpl-2.1.txt',
            'Win2D.uwp/win2d.uwp.nuspec', 'Win2D.uwp/Win2d.githash.txt', 'Win2D.uwp/BINARY-LICENSE-STATUS.txt',
            'Win2D.uwp/Microsoft-Win2D-EULA-2014.html',
            'CommunityToolkit.Uwp.Extensions/License.md', 'CommunityToolkit.Uwp.Converters/License.md',
            'CommunityToolkit.Uwp.Helpers/License.md', 'WindowsCommunityToolkit.Source/License.md')) {
            $notice = $Archive.GetEntry('ThirdPartyNotices/App/' + $required)
            if (!$notice -or $notice.Length -eq 0) {
                throw "Missing or empty application third-party notice ${required}: $Name"
            }
        }
        $metadata = [IO.MemoryStream]::new()
        try {
            $input = $Archive.GetEntry('Notepads.Markdown.winmd').Open()
            try { $input.CopyTo($metadata) }
            finally { $input.Dispose() }
            if ([Text.Encoding]::UTF8.GetString($metadata.ToArray()).Contains('CoreValidation')) {
                throw "Markdown diagnostics leaked into a product package: $Name"
            }
        } finally { $metadata.Dispose() }
    }
    foreach ($app in $applications) {
        if (!$Archive.GetEntry($app.GetAttribute('Executable'))) { throw "Missing executable: $Name" }
    }
    foreach ($file in $Archive.Entries) {
        if ($file.Name -match '^(coreclr|clrjit)\.dll$') { throw "Managed runtime in Native AOT package: $Name" }
        if ($file.Name -match '\.(exe|dll)$') { Assert-DevNativeImage ($file.Open()) $file.FullName $architecture }
    }
    Write-Output "PASS: $Name contains native executables and libraries without managed assemblies or CoreCLR."
}

function Test-PublishingSymbols($Entry) {
    $stream = $Entry.Open()
    try { $symbols = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read) }
    catch {
        $stream.Dispose()
        throw "Invalid publishing symbols archive $($Entry.FullName): $_"
    }
    try {
        foreach ($required in @('Notepads.pdb', 'WinUIEditor.pdb', 'Notepads.Markdown.pdb')) {
            $matches = @($symbols.Entries | Where-Object Name -ieq $required)
            if ($matches.Count -ne 1 -or $matches[0].Length -eq 0) {
                throw "Missing, empty or ambiguous publishing symbol ${required}: $($Entry.FullName)"
            }
        }
    } finally { $symbols.Dispose() }
    Write-Output "PASS: $($Entry.FullName) contains application, editor and Markdown publishing symbols."
}

function Test-Archive($Archive, [string] $Name, [bool] $StoreUpload = $false, $SymbolPackages = $null) {
    $publishing = $Name -match '\.(msixupload|appxupload)$'
    $StoreUpload = $StoreUpload -or $publishing
    if ($publishing) { $SymbolPackages = [Collections.Generic.List[string]]::new() }
    if ($publishing -and $Archive.GetEntry('AppxManifest.xml')) {
        throw "Publishing upload must contain nested packages, not a root AppxManifest.xml: $Name"
    }
    if ($Archive.GetEntry('AppxManifest.xml')) { Test-Package $Archive $Name $StoreUpload $SymbolPackages }
    else {
        $packages = @($Archive.Entries | Where-Object { $_.Name -match '\.(msixbundle|appxbundle|msix|appx)$' })
        if (!$packages.Count) { throw "No packages found in $Name." }
        $symbolArchives = @($Archive.Entries | Where-Object { $_.Name -match '\.(appxsym|msixsym)$' })
        if ($publishing -and !$symbolArchives.Count) {
            throw "Missing publishing symbols: $Name"
        }
        foreach ($entry in $packages) {
            $package = [IO.Compression.ZipArchive]::new($entry.Open(), [IO.Compression.ZipArchiveMode]::Read)
            try { Test-Archive $package $entry.Name $StoreUpload $SymbolPackages } finally { $package.Dispose() }
        }
        if ($publishing) {
            if ($SymbolPackages.Count -eq 0) { throw "No Notepads application package found in publishing upload: $Name" }
            # The SDK names each architecture's symbol archive after its main
            # application package. Never combine PDB names across architectures.
            foreach ($stem in $SymbolPackages) {
                $matches = @($symbolArchives | Where-Object { [IO.Path]::GetFileNameWithoutExtension($_.Name) -ieq $stem })
                if ($matches.Count -ne 1) { throw "Missing or ambiguous publishing symbols for ${stem}: $Name" }
                Test-PublishingSymbols $matches[0]
            }
        }
    }
}

$resolvedPackage = Resolve-DevFileSystemPath $Path
$archive = [IO.Compression.ZipFile]::OpenRead($resolvedPackage)
try {
    Test-Archive $archive ([IO.Path]::GetFileName($resolvedPackage))
} finally { $archive.Dispose() }

if ($ExpectedArchitectures -and !$architectures.SetEquals($ExpectedArchitectures)) {
    throw "Package architectures ($($architectures -join ', ')) do not match the requested platforms ($($ExpectedArchitectures -join ', '))."
}
