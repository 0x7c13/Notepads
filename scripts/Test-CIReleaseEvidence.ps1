# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 7.4
param([switch] $KeepEvidence)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
$writer = Join-Path $PSScriptRoot 'Write-CIReleaseEvidence.ps1'
$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixtureRoot = Join-Path $temporaryRoot ('NotepadsEvidenceTest-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $fixtureRoot)
$environment = [ordered]@{
    CHECKS='success'; NATIVE='success'; PACKAGE='success'; UI='success'
    GITHUB_SHA=('a' * 40); GITHUB_WORKFLOW='Evidence fixture'; GITHUB_RUN_ID='12345'
    GITHUB_RUN_ATTEMPT='2'; GITHUB_SERVER_URL='https://github.com'; GITHUB_REPOSITORY='fixture/notepads'
}
$priorEnvironment = @{}
foreach ($entry in $environment.GetEnumerator()) {
    $priorEnvironment[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key)
    [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
}
$script:passed = 0
$primaryFailure = $null

function Get-BytesHash([byte[]] $Bytes) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes))
}

function New-ZipBytes($Entries) {
    $buffer = [IO.MemoryStream]::new()
    try {
        $archive = [IO.Compression.ZipArchive]::new($buffer, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($entry in $Entries) {
                $stream = $archive.CreateEntry($entry.Name).Open()
                try { $stream.Write($entry.Bytes, 0, $entry.Bytes.Length) }
                finally { $stream.Dispose() }
            }
        }
        finally { $archive.Dispose() }
        return ,$buffer.ToArray()
    }
    finally { $buffer.Dispose() }
}

function Invoke-Case([string] $Name, [hashtable] $Options = @{}, [string] $ExpectedFailure = '') {
    $caseRoot = Join-Path $fixtureRoot $Name
    $artifactRoot = Join-Path $caseRoot 'artifacts'
    $output = Join-Path $caseRoot 'release-evidence.json'
    if ($Options.NestedOutput) { $output = Join-Path $caseRoot 'new-parent/nested/release-evidence.json' }
    foreach ($artifact in @('test-results','native-test-results','ui-test-results','native-fault-results')) {
        if ($artifact -ne $Options.MissingEvidence) {
            $null = New-Item -ItemType Directory -Path ('FileSystem::' + (Join-Path $artifactRoot $artifact)) -Force
        }
    }
    if ($Options.FixtureUpload) {
        $fixtureDirectory = Join-Path $artifactRoot 'test-results/runner/offline-package'
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + $fixtureDirectory) -Force
        [IO.File]::WriteAllBytes((Join-Path $fixtureDirectory 'fixture.msixupload'), [byte[]]@(1,2,3))
    }
    $expected = @{}
    $platforms = if ($Options.Platforms) { $Options.Platforms } else { @('x86','x64','ARM64') }
    $number = 0
    foreach ($platform in $platforms) {
        $artifact = if ($Options.ForeignArtifact -and $platform -eq 'ARM64') { 'foreign-ARM64' } else { "native-aot-$platform" }
        $directory = Join-Path $artifactRoot "$artifact/artifacts/ci/$platform/run/packages"
        $null = New-Item -ItemType Directory -Path ('FileSystem::' + $directory) -Force
        $pdbEntries = @()
        foreach ($pdb in @('Notepads.pdb','WinUIEditor.pdb','Notepads.Markdown.pdb')) {
            if ($Options.MissingPdb -and $platform -eq 'ARM64' -and $pdb -eq 'Notepads.Markdown.pdb') { continue }
            $bytes = [Text.Encoding]::UTF8.GetBytes("fixture:$platform/$pdb")
            if ($Options.EmptyPdb -and $platform -eq 'ARM64' -and $pdb -eq 'Notepads.Markdown.pdb') { $bytes = [byte[]]@() }
            $entryName = if ($Options.NestedPdbs) { "symbols/$pdb" } else { $pdb }
            $pdbEntries += @{Name=$entryName; Bytes=$bytes}
        }
        if ($Options.DuplicatePdb -and $platform -eq 'ARM64') {
            $pdbEntries += @{Name='NOTEPADS.MARKDOWN.PDB';Bytes=[byte[]]@(1,2,3)}
        }
        $symbolBytes = New-ZipBytes $pdbEntries
        $symbolName = "Notepads_$platform.appxsym"
        $uploadEntries = @(@{Name="Notepads_$platform.msix";Bytes=[byte[]]@(4,5,6)})
        if (!($Options.NoSymbols -and $platform -eq 'ARM64')) {
            $uploadEntries += @{Name=$symbolName;Bytes=$symbolBytes}
        }
        $uploadBytes = New-ZipBytes $uploadEntries
        $path = Join-Path $directory "Notepads_$platform-$number.msixupload"
        if (!($Options.MissingUpload -and $platform -eq 'ARM64')) {
            [IO.File]::WriteAllBytes($path, $uploadBytes)
        }
        $expected[$platform] = @{Path=$path;SymbolName=$symbolName;SymbolBytes=$symbolBytes;Pdbs=$pdbEntries}
        $number++
    }
    $originalNative = $env:NATIVE; $originalSha = $env:GITHUB_SHA
    $failureRecord = $null
    try {
        if ($Options.FailedJob) { $env:NATIVE = 'failure' }
        if ($Options.MissingMetadata) { $env:GITHUB_SHA = '' }
        try {
            if ($Options.BareOutput) {
                Push-Location -LiteralPath ('FileSystem::' + $caseRoot)
                try { & $writer -ArtifactRoot $artifactRoot -OutputPath 'release-evidence.json' | Out-Null }
                finally { Pop-Location }
            }
            else { & $writer -ArtifactRoot $artifactRoot -OutputPath $output | Out-Null }
        }
        catch { $failureRecord = $_ }
    }
    finally { $env:NATIVE=$originalNative; $env:GITHUB_SHA=$originalSha }
    if ($ExpectedFailure) {
        if (!$failureRecord -or $failureRecord.ToString() -notmatch $ExpectedFailure) {
            throw "$Name did not reject its invalid contract as expected: $failureRecord"
        }
        if (Test-Path -LiteralPath ('FileSystem::' + $output)) { throw "$Name published success evidence despite failure" }
    }
    else {
        if ($failureRecord) { throw $failureRecord }
        $manifest = Get-Content -LiteralPath ('FileSystem::' + $output) -Raw | ConvertFrom-Json
        if ($manifest.FormatVersion -ne 1 -or $manifest.Commit -cne $env:GITHUB_SHA -or $manifest.RunAttempt -cne '2' -or
            $manifest.RunUrl -cne 'https://github.com/fixture/notepads/actions/runs/12345' -or
            $manifest.Packages.Count -ne 3 -or $manifest.TestEvidenceArtifacts.Count -ne 4 -or
            $manifest.Checks.Managed -cne 'success' -or $manifest.Checks.Native -cne 'success' -or
            $manifest.Checks.Packages -cne 'success' -or $manifest.Checks.UI -cne 'success') {
            throw 'Valid fixture lost its commit, run or artifact binding'
        }
        foreach ($package in $manifest.Packages) {
            $fixture = $expected[$package.Platform]
            if ($package.Sha256 -cne (Get-FileHash -LiteralPath ('FileSystem::' + $fixture.Path)).Hash -or
                $package.Artifact -cne "native-aot-$($package.Platform)" -or $package.Symbols.Count -ne 1 -or
                $package.Symbols[0].Sha256 -cne (Get-BytesHash $fixture.SymbolBytes) -or
                $package.Symbols[0].Name -cne $fixture.SymbolName -or $package.Symbols[0].Pdbs.Count -ne 3) {
                throw "Valid fixture lost package/symbol identity: $($package.Platform)"
            }
            foreach ($pdb in $package.Symbols[0].Pdbs) {
                $source = $fixture.Pdbs | Where-Object { $_.Name -ceq $pdb.Name }
                if (!$source -or $pdb.Sha256 -cne (Get-BytesHash $source.Bytes)) { throw 'PDB hash mismatch' }
            }
        }
    }
    $script:passed++
    Write-Output "PASS release evidence: $Name"
}

try {
    Invoke-Case 'valid-three-architectures'
    Invoke-Case 'ignore-test-fixture-upload' @{FixtureUpload=$true}
    Invoke-Case 'nested-pdb-paths' @{NestedPdbs=$true}
    Invoke-Case 'nested-output-directory' @{NestedOutput=$true}
    Invoke-Case 'bare-output-file' @{BareOutput=$true}
    Invoke-Case 'failed-job' @{FailedJob=$true} 'did not succeed'
    Invoke-Case 'missing-run-metadata' @{MissingMetadata=$true} 'metadata is missing'
    Invoke-Case 'missing-architecture' @{Platforms=@('x86','x64');FixtureUpload=$true} 'production package artifact is missing: native-aot-ARM64'
    Invoke-Case 'missing-upload' @{MissingUpload=$true;FixtureUpload=$true} 'native-aot-ARM64, found 0'
    Invoke-Case 'duplicate-production-upload' @{Platforms=@('x86','x64','ARM64','ARM64')} 'native-aot-ARM64, found 2'
    Invoke-Case 'unexpected-artifact' @{ForeignArtifact=$true} 'production package artifact is missing: native-aot-ARM64'
    Invoke-Case 'missing-pdb' @{MissingPdb=$true} 'missing or duplicates Notepads.Markdown.pdb'
    Invoke-Case 'duplicate-pdb' @{DuplicatePdb=$true} 'missing or duplicates Notepads.Markdown.pdb'
    Invoke-Case 'empty-pdb' @{EmptyPdb=$true} 'empty PDB'
    Invoke-Case 'missing-symbol-archive' @{NoSymbols=$true} 'no publishing symbol archives'
    Invoke-Case 'missing-test-evidence' @{MissingEvidence='ui-test-results'} 'test evidence artifact is missing'
    Write-Output "PASS: $script:passed release evidence contract cases (synthetic nested archives; no package deployment)."
}
catch { $primaryFailure = $_; throw }
finally {
    foreach ($entry in $priorEnvironment.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
    if ($KeepEvidence) { Write-Output "Evidence retained: $fixtureRoot" }
    else {
        $resolved = [IO.Path]::GetFullPath($fixtureRoot)
        if (!$resolved.StartsWith($temporaryRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar,
            [StringComparison]::OrdinalIgnoreCase) -or ((Get-Item -LiteralPath ('FileSystem::' + $resolved)).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Refusing fixture cleanup outside its ordinary temporary directory'
        }
        try { Remove-Item -LiteralPath ('FileSystem::' + $resolved) -Recurse -Force }
        catch { if (!$primaryFailure) { throw }; Write-Warning "Fixture cleanup failed: $_" }
    }
}
