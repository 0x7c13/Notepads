# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

param([string] $NuGetExe = 'nuget.exe')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$editor = Join-Path $repo 'src\Notepads.Editor'
$packageFile = Join-Path $editor 'WinUIEditor\packages.config'
if (!(Test-Path -LiteralPath ('FileSystem::' + $packageFile) -PathType Leaf)) { throw 'Internal editor source is missing from this checkout.' }
[xml] $packages = Get-Content -LiteralPath ('FileSystem::' + $packageFile) -Raw
foreach ($dependency in $packages.packages.package) {
    & $NuGetExe install $dependency.id -Version $dependency.version -OutputDirectory (Join-Path $repo 'src\packages') -NonInteractive -Source 'https://api.nuget.org/v3/index.json'
    if ($LASTEXITCODE) { throw "Could not restore $($dependency.id)." }
}
Write-Output 'Internal UWP editor dependencies are ready. Before building src/Notepads.sln, verify the pinned Rust toolchain as described in CONTRIBUTING.md.'
