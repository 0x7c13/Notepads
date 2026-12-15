# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

#requires -Version 7.4
param([Parameter(Mandatory)][ValidateSet('x86', 'x64', 'ARM64')][string] $Platform)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestBuildIdentity.ps1')
. (Join-Path $PSScriptRoot 'DevBuildTools.ps1')
$repo = Split-Path $PSScriptRoot -Parent
$runRoot = Join-Path $repo ("artifacts/ci/$Platform/" + [Guid]::NewGuid().ToString('N'))
$packageRoot = Join-Path $runRoot 'packages'
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $packageRoot) -Force
$report = [ordered]@{ Platform = $Platform; Configuration = 'Production'; Status = 'RUNNING'; Error = $null; Packages = @() }
$priorPath = $env:PATH
$primaryFailure = $null
$cleanupErrors = [Collections.Generic.List[string]]::new()

function Invoke-BuildStep([string] $Name, [string] $Executable, [string[]] $Arguments) {
    $log = Join-Path $runRoot "$Name.log"
    Write-Host "$Name ($Platform): $log"
    & $Executable @Arguments *>&1 | Out-File -LiteralPath ('FileSystem::' + $log)
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath ('FileSystem::' + $log) -Tail 60 | Write-Host
        throw "$Name failed with exit code $LASTEXITCODE. See $log"
    }
}

try {
    $before = Get-TestSourceHashes Product
    $before | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $runRoot 'sources.json'))
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    $installation = & $vswhere -latest -products '*' -version '[18.0,19.0)' -property installationPath
    if ($LASTEXITCODE -ne 0 -or !$installation) { throw 'Visual Studio 2026 18.0 or later with UWP/native tools is required by .NET SDK 10.0.404.' }
    $hostDirectory = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64/' } else { '' }
    $msbuild = Join-Path $installation "MSBuild/Current/Bin/${hostDirectory}MSBuild.exe"
    $env:PATH = (Split-Path $vswhere -Parent) + ';' + $priorPath
    $solutionDirectory = [IO.Path]::GetFullPath((Join-Path $repo 'src/'))
    $common = @('/nologo', '/v:minimal', '/p:Configuration=Production', "/p:Platform=$Platform", "/p:SolutionDir=$solutionDirectory")

    # Solution restore also restores the native packages.config into src/packages.
    Invoke-BuildStep Restore $msbuild (@((Join-Path $repo 'src/Notepads.sln'), '/t:Restore', '/p:RestorePackagesConfig=true') + $common)
    Invoke-BuildStep Publish $msbuild (@((Join-Path $repo 'src/Notepads.App/Notepads.App.csproj'), '/restore', '/t:Publish',
        "/p:CustomAfterMicrosoftCommonTargets=$(Join-Path $PSScriptRoot 'OfflinePackage.targets')",
        "/p:OfflineFrameworkOutput=$packageRoot\Dependencies\",
        '/p:GenerateAppxPackageOnBuild=true', '/p:PublishAppxPackage=false',
        '/p:IncludePublishItemsOutputGroup=true', '/p:UapAppxPackageBuildMode=StoreUpload',
        # Keep every scale/language resource in the application payload so the
        # same package can also be registered as a complete offline layout.
        '/p:AppxBundleAutoResourcePackageQualifiers=DXFeatureLevel',
        '/p:AppxBundle=Always', "/p:AppxBundlePlatforms=$Platform",
        '/p:AppxPackageSigningEnabled=false', '/p:AppxSymbolPackageEnabled=true',
        "/p:AppxPackageDir=$packageRoot\", "/bl:$(Join-Path $runRoot 'publish.binlog')") + $common)
    $null = Write-TestBuildIdentity Product Production $Platform $before
    $assembly = @(Get-TestArtifactFiles Product Production $Platform)
    Invoke-BuildStep BuildArchitectureTests dotnet @('build', (Join-Path $repo 'tests/IntegrationTests/IntegrationTests.csproj'),
        '-c', 'Release', '/p:IntegrationHost=Headless', '--nologo')
    Invoke-BuildStep Architecture dotnet @((Join-Path $repo 'tests/IntegrationTests/bin/Headless/Release/net10.0/NotepadsIntegrationTests.Headless.dll'),
        '--architecture', $assembly[0])

    $uploads = @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $packageRoot) -Recurse -File | Where-Object Extension -in '.msixupload', '.appxupload')
    if ($uploads.Count -ne 1) { throw "Expected exactly one fresh upload package; found $($uploads.Count)." }
    [xml]$appProject = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'src/Notepads.App/Notepads.App.csproj')) -Raw
    $expectedVersion = $appProject.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    if (!$expectedVersion) { throw 'Application project Version is missing.' }
    & (Join-Path $PSScriptRoot 'Test-AppPackage.ps1') -Path ('FileSystem::' + $uploads[0].FullName) -ExpectedArchitectures @($Platform) -ExpectedVersion $expectedVersion |
        Tee-Object -LiteralPath ('FileSystem::' + (Join-Path $runRoot 'Package.log'))
    $report.Packages = @($uploads | ForEach-Object {
        [ordered]@{ Name = $_.Name; Length = $_.Length; Sha256 = (Get-FileHash -LiteralPath ('FileSystem::' + $_.FullName) -Algorithm SHA256).Hash }
    })
    $null = Build-DevDocumentAssetBroker $msbuild $repo $Platform (Join-Path $packageRoot 'DocumentAssets')
    $offline = & (Join-Path $PSScriptRoot 'New-OfflinePackage.ps1') -PackageRoot ('FileSystem::' + $packageRoot) -Platform $Platform `
        -OutputDirectory ('FileSystem::' + (Join-Path $runRoot 'offline')) -AsDirectory
    & (Join-Path $repo 'src/Notepads.Markdown/scripts/Test-FixedAssets.ps1') -Check Licenses -DeploymentRoot ('FileSystem::' + (Join-Path $offline "App/$Platform")) |
        Tee-Object -LiteralPath ('FileSystem::' + (Join-Path $runRoot 'MarkdownLicenses.log'))
    $report['OfflineDirectory'] = $offline
    if ($env:GITHUB_OUTPUT) { "offline-path=$offline" | Add-Content -LiteralPath ('FileSystem::' + $env:GITHUB_OUTPUT) }
    $report.Status = 'PASS'
}
catch {
    $primaryFailure = $_
    $report.Status = 'FAIL'
    $report.Error = $primaryFailure.ToString()
}
finally {
    $env:PATH = $priorPath
    try {
        $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $runRoot 'results.json'))
    }
    catch {
        $cleanupErrors.Add("Writing results.json failed: $_")
        if (!$primaryFailure) {
            $report.Status = 'FAIL'
            $report.Error = $_.ToString()
        }
    }
    if ($env:GITHUB_STEP_SUMMARY) {
        try {
            "Native AOT / ${Platform}: $($report.Status). Production upload package and ready-to-install offline artifact; no publication." |
                Add-Content -LiteralPath ('FileSystem::' + $env:GITHUB_STEP_SUMMARY)
        }
        catch { $cleanupErrors.Add("Writing GITHUB_STEP_SUMMARY failed: $_") }
    }
    Write-Host "Build report: $runRoot"
}
if ($primaryFailure) {
    foreach ($cleanupError in $cleanupErrors) {
        Write-Warning "Additional CI build report failure: $cleanupError"
    }
    throw $primaryFailure
}
if ($cleanupErrors.Count) { throw ($cleanupErrors -join "`n") }
