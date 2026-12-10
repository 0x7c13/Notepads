# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 7.4
param(
    [Parameter(Mandatory)][string] $ArtifactRoot,
    [Parameter(Mandatory)][string] $OutputPath
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression

function Get-EvidenceNativePath([string] $Value) {
    $provider = $null; $drive = $null
    $native = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Value, [ref]$provider, [ref]$drive)
    if ($provider.Name -ne 'FileSystem') { throw 'Release evidence requires filesystem paths.' }
    return $native
}

foreach ($name in @('CHECKS', 'NATIVE', 'PACKAGE', 'UI')) {
    if ([Environment]::GetEnvironmentVariable($name) -cne 'success') {
        throw "Cannot produce release evidence: CI job $name did not succeed."
    }
}
foreach ($name in @('GITHUB_SHA', 'GITHUB_WORKFLOW', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'GITHUB_SERVER_URL', 'GITHUB_REPOSITORY')) {
    if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) {
        throw "Required GitHub run metadata is missing: $name"
    }
}

$artifactRoot = (Resolve-Path -LiteralPath ('FileSystem::' + (Get-EvidenceNativePath $ArtifactRoot)) -ErrorAction Stop).ProviderPath
$OutputPath = Get-EvidenceNativePath $OutputPath
$testEvidenceArtifacts = @('test-results', 'native-test-results', 'ui-test-results', 'native-fault-results')
foreach ($name in $testEvidenceArtifacts) {
    if (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $artifactRoot $name)) -PathType Container)) {
        throw "Required test evidence artifact is missing: $name"
    }
}
$uploadPackages = @(Get-ChildItem -LiteralPath ('FileSystem::' + $artifactRoot) -Recurse -File -Filter '*.msixupload' | Sort-Object FullName)
if ($uploadPackages.Count -ne 3) {
    throw "Expected one x86, x64 and ARM64 upload package from this run; found $($uploadPackages.Count)."
}

$packages = foreach ($path in $uploadPackages) {
    $artifactName = [IO.Path]::GetRelativePath($artifactRoot, $path.FullName).Split([IO.Path]::DirectorySeparatorChar)[0]
    if ($artifactName -notmatch '^native-aot-(x86|x64|ARM64)$') {
        throw "Upload package $($path.FullName) came from unexpected artifact $artifactName."
    }
    $platform = $Matches[1]
    $symbols = [Collections.Generic.List[object]]::new()
    $uploadStream = [IO.File]::OpenRead($path.FullName)
    try {
        $upload = [IO.Compression.ZipArchive]::new($uploadStream, [IO.Compression.ZipArchiveMode]::Read, $false)
        try {
            foreach ($entry in $upload.Entries | Where-Object { $_.Name -match '\.(appxsym|msixsym)$' }) {
                $symbolStream = $entry.Open()
                $symbolBytes = [IO.MemoryStream]::new()
                try { $symbolStream.CopyTo($symbolBytes) }
                finally { $symbolStream.Dispose() }
                $payload = $symbolBytes.ToArray()
                $pdbs = [Collections.Generic.List[object]]::new()
                try {
                    $symbolBytes.Position = 0
                    $symbolArchive = [IO.Compression.ZipArchive]::new($symbolBytes, [IO.Compression.ZipArchiveMode]::Read, $true)
                    try {
                        foreach ($pdb in $symbolArchive.Entries | Where-Object Name -match '\.pdb$') {
                            $pdbStream = $pdb.Open()
                            $hash = [Security.Cryptography.SHA256]::Create()
                            try { $pdbHash = [Convert]::ToHexString($hash.ComputeHash($pdbStream)) }
                            finally { $hash.Dispose(); $pdbStream.Dispose() }
                            $pdbs.Add([ordered]@{ Name = $pdb.FullName; FileName = $pdb.Name; Sha256 = $pdbHash; Length = $pdb.Length })
                        }
                    }
                    finally { $symbolArchive.Dispose() }
                }
                finally { $symbolBytes.Dispose() }
                foreach ($requiredPdb in @('Notepads.pdb', 'WinUIEditor.pdb', 'Notepads.Markdown.pdb')) {
                    $required = @($pdbs | Where-Object { $_.FileName -ieq $requiredPdb })
                    if ($required.Count -ne 1 -or $required[0].Length -eq 0) {
                        throw "Symbol archive $($entry.FullName) is missing or duplicates $requiredPdb, or contains an empty PDB."
                    }
                }
                $symbolHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($payload))
                $symbols.Add([ordered]@{ Name = $entry.FullName; Sha256 = $symbolHash; Pdbs = @($pdbs) })
            }
        }
        finally { $upload.Dispose() }
    }
    finally { $uploadStream.Dispose() }
    if (!$symbols.Count) { throw "Upload package $($path.Name) contains no publishing symbol archives." }
    [ordered]@{
        Platform = $platform
        Name = $path.Name
        Artifact = $artifactName
        Sha256 = (Get-FileHash -LiteralPath ('FileSystem::' + $path.FullName) -Algorithm SHA256).Hash
        Symbols = @($symbols)
    }
}
$platforms = @($packages | ForEach-Object Platform | Sort-Object -Unique)
if (@($platforms) -join ',' -cne 'ARM64,x64,x86') {
    throw "Expected unique x86, x64 and ARM64 package artifacts; found $($platforms -join ', ')."
}

$runId = $env:GITHUB_RUN_ID
$manifest = [ordered]@{
    FormatVersion = 1
    Commit = $env:GITHUB_SHA
    Workflow = $env:GITHUB_WORKFLOW
    RunId = $runId
    RunAttempt = $env:GITHUB_RUN_ATTEMPT
    RunUrl = "$env:GITHUB_SERVER_URL/$env:GITHUB_REPOSITORY/actions/runs/$runId"
    Checks = [ordered]@{ Managed = $env:CHECKS; Native = $env:NATIVE; Packages = $env:PACKAGE; UI = $env:UI }
    TestEvidenceArtifacts = $testEvidenceArtifacts
    Packages = @($packages)
}
$outputDirectory = Split-Path -Parent $OutputPath
if ($outputDirectory) { $null = New-Item -ItemType Directory -Path ('FileSystem::' + $outputDirectory) -Force }
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath ('FileSystem::' + $OutputPath) -Encoding utf8NoBOM
Write-Output "PASS: release evidence binds $($uploadPackages.Count) architecture packages, symbols and CI results to $($env:GITHUB_SHA)."
