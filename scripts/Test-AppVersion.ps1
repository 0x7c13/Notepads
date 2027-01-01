# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$projectPath = Join-Path $repo 'src/Notepads.App/Notepads.App.csproj'
$manifestPath = Join-Path $repo 'src/Notepads.App/Package.appxmanifest'
[xml]$project = Get-Content -LiteralPath ('FileSystem::' + $projectPath) -Raw
[xml]$manifest = Get-Content -LiteralPath ('FileSystem::' + $manifestPath) -Raw

function ConvertTo-FourPartVersion([string] $Value, [string] $Name) {
    if (!$Value -or $Value -notmatch '^\d+(\.\d+){0,3}$') {
        throw "Missing or invalid ${Name}: '$Value'."
    }
    $parts = @($Value -split '\.')
    while ($parts.Count -lt 4) { $parts += '0' }
    return $parts -join '.'
}

$propertyGroups = @($project.Project.PropertyGroup)
$version = $propertyGroups | ForEach-Object Version | Where-Object { $_ } | Select-Object -First 1
$assemblyVersion = $propertyGroups | ForEach-Object AssemblyVersion | Where-Object { $_ } | Select-Object -First 1
$fileVersion = $propertyGroups | ForEach-Object FileVersion | Where-Object { $_ } | Select-Object -First 1
$projectVersion = ConvertTo-FourPartVersion $version 'project Version'
foreach ($item in @(@{ Name = 'AssemblyVersion'; Value = $assemblyVersion }, @{ Name = 'FileVersion'; Value = $fileVersion })) {
    if ((ConvertTo-FourPartVersion $item.Value $item.Name) -cne $projectVersion) {
        throw "$($item.Name) $($item.Value) does not match project Version $version ($projectVersion)."
    }
}
$identity = $manifest.SelectSingleNode("/*[local-name()='Package']/*[local-name()='Identity']")
if (!$identity -or $identity.GetAttribute('Version') -cne $projectVersion) {
    $manifestVersion = if ($identity) { $identity.GetAttribute('Version') } else { '<missing>' }
    throw "Package.appxmanifest version $manifestVersion does not match project Version $version ($projectVersion)."
}
Write-Output "PASS: project, assembly, file and source package versions agree at $projectVersion."
