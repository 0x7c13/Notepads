# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 7.4
param([string[]] $Workflow = @())
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot '../src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
. (Join-Path $PSScriptRoot 'DevBuildTools.ps1')
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
$platform = switch ($architecture) {
    'Arm64' { 'arm64' }
    'X64' { 'amd64' }
    default { throw "Workflow validation requires Windows x64 or ARM64; found $architecture." }
}
if ($null -ne $Workflow -and $Workflow.Count -gt 0) {
    $Workflow = @($Workflow | ForEach-Object {
        Resolve-FileSystemLeafPath $_ 'Workflow requires an existing filesystem file.'
    })
}
else {
    $workflowRoot = Join-Path $repo '.github/workflows'
    if (Test-Path -LiteralPath ('FileSystem::' + $workflowRoot) -PathType Container) {
        $Workflow = @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $workflowRoot) -File |
            Where-Object Extension -in '.yml', '.yaml' | ForEach-Object FullName)
    }
}
if (!$Workflow.Count) { throw 'No workflows selected.' }
$version = '1.7.12'
$expectedHash = if ($platform -eq 'arm64') { 'cadcf7ea4efe3a68728893813643cebe1185e5b1d4be5b96245f65c9a4d5ea41' }
    else { '6e7241b51e6817ea6a047693d8e6fed13b31819c9a0dd6c5a726e1592d22f6e9' }
$toolRoot = Join-Path $repo ".tools/actionlint/$version/$platform"
$archive = Join-Path $toolRoot 'actionlint.zip'
$executable = Join-Path $toolRoot 'actionlint.exe'
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $toolRoot) -Force
$archiveUri = "https://github.com/rhysd/actionlint/releases/download/v$version/actionlint_${version}_windows_$platform.zip"
$archiveValid = (Test-Path -LiteralPath ('FileSystem::' + $archive) -PathType Leaf) -and
    ((Get-FileHash -LiteralPath ('FileSystem::' + $archive) -Algorithm SHA256).Hash -ieq $expectedHash)
if (!$archiveValid) {
    $stagedArchive = Join-Path $toolRoot ('actionlint.' + [Guid]::NewGuid().ToString('N') + '.tmp')
    if ([IO.File]::Exists($stagedArchive)) {
        throw "Refusing to reuse existing actionlint staging file: $stagedArchive"
    }
    $ownedStagedArchive = $true
    try {
        Save-DevDownload $archiveUri ('FileSystem::' + $stagedArchive)
        if ((Get-FileHash -LiteralPath ('FileSystem::' + $stagedArchive) -Algorithm SHA256).Hash -ine $expectedHash) {
            throw "actionlint download checksum mismatch: $archive"
        }
        if ([IO.File]::Exists($archive)) {
            [IO.File]::Replace($stagedArchive, $archive, [NullString]::Value)
        }
        else {
            [IO.File]::Move($stagedArchive, $archive)
        }
        $ownedStagedArchive = $false
    }
    finally {
        if ($ownedStagedArchive) {
            try {
                if ([IO.File]::Exists($stagedArchive)) { [IO.File]::Delete($stagedArchive) }
            }
            catch { Write-Warning "Could not remove temporary actionlint archive: $_" }
        }
    }
}
if (!(Test-Path -LiteralPath ('FileSystem::' + $archive) -PathType Leaf) -or
    (Get-FileHash -LiteralPath ('FileSystem::' + $archive) -Algorithm SHA256).Hash -ine $expectedHash) {
    throw "actionlint download checksum mismatch: $archive"
}
# Re-extract the verified archive so a stale or modified executable is never trusted.
if (Test-Path -LiteralPath ('FileSystem::' + $executable) -PathType Leaf) {
    Remove-Item -LiteralPath ('FileSystem::' + $executable) -Force
}
$extractRoot = Join-Path $toolRoot ('extract-' + [Guid]::NewGuid().ToString('N'))
try {
    $extractPrimaryFailure = $null
    Expand-DevArchive $archive $extractRoot
    $stagedExecutable = Join-Path $extractRoot 'actionlint.exe'
    if (!(Test-Path -LiteralPath ('FileSystem::' + $stagedExecutable) -PathType Leaf)) {
        throw "Verified actionlint archive is missing actionlint.exe: $archive"
    }
    [IO.File]::Move($stagedExecutable, $executable, $true)
}
catch {
    $extractPrimaryFailure = $_
    throw
}
finally {
    if (Test-Path -LiteralPath ('FileSystem::' + $extractRoot)) {
        try {
            Remove-Item -LiteralPath ('FileSystem::' + $extractRoot) -Recurse -Force
        }
        catch {
            if (!$extractPrimaryFailure) { throw }
            Write-Warning "Could not remove temporary actionlint extraction directory: $_"
        }
    }
}
& $executable -shellcheck= -pyflakes= @Workflow
if ($LASTEXITCODE -ne 0) { throw "Workflow validation failed (exit $LASTEXITCODE)." }
Write-Output "PASS: actionlint validated $($Workflow.Count) workflow(s)."
