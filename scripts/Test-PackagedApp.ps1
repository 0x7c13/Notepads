# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Installs the actual Production bundle on a disposable hosted VM. Never use a
# developer's registered app/data as a fixture. No identity or payload rewriting.
#requires -Version 7.4
param([Parameter(Mandatory)][string] $PackagePath)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Packaged app tests require a disposable GitHub-hosted runner.'
}
if (![Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -eq 0 -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Packaged app tests require an interactive x64 Windows desktop.'
}
$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot '../src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
$sourcePackage = Resolve-FileSystemLeafPath $PackagePath 'Packaged app tests require a filesystem package file.'
if ([IO.Path]::GetExtension($sourcePackage) -notin '.msixupload', '.appxupload') {
    throw 'Supply the Production upload package from Build-CI.ps1.'
}
$root = Join-Path $repo ('artifacts/packaged-app/' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $root)
$report = [ordered]@{
    Status = 'RUNNING'; Source = $sourcePackage
    SourceSha256 = (Get-FileHash -LiteralPath ('FileSystem::' + $sourcePackage) -Algorithm SHA256).Hash
    Package = $null; Cases = [Collections.Generic.List[object]]::new()
    Error = $null; CleanupErrors = [Collections.Generic.List[string]]::new()
}
$certificate = $null
$trusted = $null
$installed = $null
$driver = $null
$registeredByTest = $false
$primaryFailure = $null
Start-Transcript -LiteralPath ('FileSystem::' + (Join-Path $root 'driver.log')) | Out-Null

function Read-ZipXml($Archive, [string] $Name) {
    $entry = $Archive.GetEntry($Name)
    if (!$entry) { throw "Missing archive XML: $Name" }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { return [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Get-EntryHash($Entry) {
    $stream = $Entry.Open()
    try { return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
}

function Get-PayloadHashes($Archive) {
    $hashes = @{}
    foreach ($entry in $Archive.Entries) {
        # SignTool writes these three package footprint files. Everything else,
        # including AppxManifest.xml, the block map and all resources, must match.
        if ($entry.FullName -in '[Content_Types].xml', 'AppxSignature.p7x', 'AppxMetadata/CodeIntegrity.cat') { continue }
        $hashes.Add($entry.FullName, (Get-EntryHash $entry))
    }
    return $hashes
}

try {
    & (Join-Path $PSScriptRoot 'Test-AppPackage.ps1') -Path ('FileSystem::' + $sourcePackage) -ExpectedArchitectures x64
    $archive = [IO.Compression.ZipFile]::OpenRead($sourcePackage)
    try {
        $bundles = @($archive.Entries | Where-Object Name -Match '\.(msixbundle|appxbundle)$')
        if ($bundles.Count -ne 1) { throw 'Expected exactly one bundle in the upload package.' }
        $bundle = Join-Path $root 'installed.msixbundle'
        [IO.Compression.ZipFileExtensions]::ExtractToFile($bundles[0], $bundle)
    }
    finally { $archive.Dispose() }

    $archive = [IO.Compression.ZipFile]::OpenRead($bundle)
    try {
        $bundleManifest = Read-ZipXml $archive 'AppxMetadata/AppxBundleManifest.xml'
        $payloads = @($bundleManifest.Bundle.Packages.Package | Where-Object { $_.Type -eq 'application' -and $_.Architecture -eq 'x64' })
        if ($payloads.Count -ne 1) { throw 'Expected one x64 application payload.' }
        $payloadName = $payloads[0].FileName
        $payload = [IO.Compression.ZipArchive]::new($archive.GetEntry($payloadName).Open(), [IO.Compression.ZipArchiveMode]::Read)
        try {
            $manifest = Read-ZipXml $payload 'AppxManifest.xml'
            $exeHash = Get-EntryHash $payload.GetEntry('Notepads.exe')
            $payloadHashes = Get-PayloadHashes $payload
        }
        finally { $payload.Dispose() }
    }
    finally { $archive.Dispose() }
    [xml]$sourceManifest = Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'src/Notepads.App/Package.appxmanifest'))
    $identity = $manifest.Package.Identity
    if ($identity.Name -ne $sourceManifest.Package.Identity.Name -or
        $identity.Publisher -ne $sourceManifest.Package.Identity.Publisher -or
        @($manifest.Package.Applications.Application).Count -ne 1) {
        throw 'The test requires the unchanged Production identity and application manifest.'
    }
    if (@(Get-AppxPackage -AllUsers -Name $identity.Name).Count -or @(Get-Process Notepads -ErrorAction SilentlyContinue).Count) {
        throw 'A pre-existing Notepads package/process must never be used or removed by this test.'
    }
    $priorData = @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + (Join-Path $env:LOCALAPPDATA 'Packages')) -Directory |
        Where-Object Name -Like ($identity.Name + '_*'))
    if ($priorData.Count) { throw 'Pre-existing Notepads package data must never be used as a fixture.' }

    # Trust a short-lived public certificate only on this disposable VM. The
    # private key stays in its certificate store and is never uploaded as evidence.
    $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject $identity.Publisher `
        -KeyExportPolicy NonExportable -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddDays(2)
    $publicCertificate = Join-Path $root 'test-signing.cer'
    $null = Export-Certificate -Cert $certificate -FilePath ('FileSystem::' + $publicCertificate)
    $trusted = Import-Certificate -FilePath ('FileSystem::' + $publicCertificate) -CertStoreLocation Cert:\LocalMachine\TrustedPeople
    $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin/10.0.26100.0/x64'
    & (Join-Path $sdkBin 'signtool.exe') sign /fd SHA256 /sha1 $certificate.Thumbprint /s My $bundle
    if ($LASTEXITCODE -ne 0) { throw "Bundle signing failed: $LASTEXITCODE" }
    & (Join-Path $sdkBin 'signtool.exe') verify /pa $bundle
    if ($LASTEXITCODE -ne 0) { throw "Bundle signature verification failed: $LASTEXITCODE" }
    $archive = [IO.Compression.ZipFile]::OpenRead($bundle)
    try {
        $payload = [IO.Compression.ZipArchive]::new($archive.GetEntry($payloadName).Open(), [IO.Compression.ZipArchiveMode]::Read)
        try { $signedHashes = Get-PayloadHashes $payload }
        finally { $payload.Dispose() }
        if ($signedHashes.Count -ne $payloadHashes.Count) { throw 'Signing changed payload membership.' }
        foreach ($name in $payloadHashes.Keys) {
            if ($signedHashes[$name] -cne $payloadHashes[$name]) { throw "Signing changed application content: $name" }
        }
    }
    finally { $archive.Dispose() }
    Add-AppxPackage -Path (ConvertTo-FileSystemAppxPath $bundle)
    $registeredByTest = $true
    $registrations = @(Get-AppxPackage -Name $identity.Name)
    if ($registrations.Count -ne 1) { throw 'Expected one installed Production package.' }
    $installed = $registrations[0]
    if ($installed.IsDevelopmentMode -or $installed.Publisher -ne $identity.Publisher -or
        (Get-FileHash -LiteralPath ('FileSystem::' + (Join-Path $installed.InstallLocation 'Notepads.exe'))).Hash -ne $exeHash) {
        throw 'The installed executable is not the original packaged Production executable.'
    }
    $report.Package = $installed.PackageFullName
    $report.ExecutableSha256 = $exeHash
    $localState = Join-Path $env:LOCALAPPDATA "Packages/$($installed.PackageFamilyName)/LocalState"
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $localState) -Force
    Add-Type -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'PackagedAppDriver.cs'))
    Add-Type -LiteralPath ('FileSystem::' + (Join-Path $PSScriptRoot 'IsolatedTestProcess.cs'))
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $appId = $installed.PackageFamilyName + '!' + $manifest.Package.Applications.Application.Id
    $driver = [PackagedAppDriver]::new($appId, $installed.PackageFullName)
    & (Join-Path $repo 'tests/IntegrationTests/PackagedApp/Scenarios.ps1') `
        -Driver $driver -Installed $installed -LocalState $localState -EvidenceRoot $root -Cases $report.Cases
    $report.Status = 'PASS'
}
catch {
    $primaryFailure = $_
    $report.Status = 'FAIL'
    $report.Error = $primaryFailure.ToString() + "`n" + $primaryFailure.ScriptStackTrace
    try {
        Add-Type -AssemblyName System.Windows.Forms, System.Drawing
        $bounds = [Windows.Forms.SystemInformation]::VirtualScreen
        $bitmap = [Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
        try {
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try { $graphics.CopyFromScreen($bounds.Location, [Drawing.Point]::Empty, $bounds.Size) }
            finally { $graphics.Dispose() }
            $bitmap.Save((Join-Path $root 'failure.png'))
        }
        finally { $bitmap.Dispose() }
    }
    catch { Write-Warning "Screenshot unavailable: $_" }
}
finally {
    if ($driver) {
        try { $driver.Terminate() } catch { $report.CleanupErrors.Add("Terminate: $_") }
        try { $driver.Dispose() } catch { $report.CleanupErrors.Add("Dispose: $_") }
    }
    if ($registeredByTest) {
        try {
            # The identity was absent before our install. Resolve it even when
            # validation failed before the installed object could be assigned.
            foreach ($package in @(Get-AppxPackage -Name $identity.Name)) { Remove-AppxPackage -Package $package.PackageFullName }
            if (@(Get-AppxPackage -Name $identity.Name).Count) { throw 'Test package remains registered.' }
        }
        catch { $report.CleanupErrors.Add("Uninstall: $_") }
    }
    foreach ($cert in @($trusted, $certificate)) {
        if ($cert) {
            try { Remove-Item -LiteralPath $cert.PSPath -Force }
            catch { $report.CleanupErrors.Add("Certificate: $_") }
        }
    }
    if ($primaryFailure -or $report.CleanupErrors.Count) { $report.Status = 'FAIL' }
    try {
        $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $root 'results.json'))
    }
    catch {
        $report.Status = 'FAIL'
        $report.CleanupErrors.Add("Results: $_")
    }
    try { Stop-Transcript | Out-Null }
    catch {
        $report.Status = 'FAIL'
        $report.CleanupErrors.Add("Transcript: $_")
    }
    Write-Host "Packaged application report: $root"
}
if ($primaryFailure) {
    foreach ($cleanupError in $report.CleanupErrors) {
        Write-Warning "Additional packaged-app cleanup failure: $cleanupError"
    }
    throw $primaryFailure
}
if ($report.CleanupErrors.Count) { throw ($report.CleanupErrors -join "`n") }
