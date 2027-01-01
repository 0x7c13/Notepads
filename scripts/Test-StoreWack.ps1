# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Use only the disposable desktop. The unsigned .msixupload is never signed or installed.
#requires -Version 7.4
param([Parameter(Mandatory)][string] $Bundle, [Parameter(Mandatory)][string] $Frameworks)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_ARCH -ne 'X64' -or
    ![Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -eq 0) {
    throw 'WACK requires an interactive, disposable GitHub-hosted x64 Windows runner.'
}
$kit = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/App Certification Kit/appcert.exe'
if (!(Test-Path -LiteralPath ('FileSystem::' + $kit))) { throw 'Windows App Certification Kit is missing on this runner.' }
$package = '19282JackieLiu.Notepads-Beta'
if (@(Get-AppxPackage -AllUsers -Name $package).Count) { throw 'Unexpected existing registration.' }
$report = Join-Path $env:GITHUB_WORKSPACE 'wack-report.xml'
if (Test-Path -LiteralPath ('FileSystem::' + $report)) { throw 'Refusing to reuse an existing report.' }
$signTool = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin/10.0.26100.0/x64/signtool.exe'
$copy = Join-Path $env:RUNNER_TEMP 'Notepads-Wack.msixbundle'
[IO.File]::Copy($Bundle, $copy)
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804' `
    -KeyExportPolicy NonExportable -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddDays(1)
try {
    $public = Join-Path $env:RUNNER_TEMP 'wack.cer'
    $null = Export-Certificate -Cert $cert -FilePath $public
    $null = Import-Certificate -FilePath $public -CertStoreLocation Cert:\LocalMachine\TrustedPeople
    & $signTool sign /fd SHA256 /sha1 $cert.Thumbprint /s My $copy
    if ($LASTEXITCODE) { throw 'Signing the WACK copy failed.' }
    & $signTool verify /pa $copy
    if ($LASTEXITCODE) { throw 'Signature verification failed.' }
    $dependencies = @(Get-ChildItem -LiteralPath ('FileSystem::' + $Frameworks) -File -Filter '*.appx')
    if ($dependencies.Count -ne 3) { throw 'Expected three x64 frameworks.' }
    Add-AppxPackage -Path $copy -DependencyPath $dependencies.FullName
    $installed = @(Get-AppxPackage -Name $package)
    if ($installed.Count -ne 1 -or $installed[0].Architecture -ine 'x64') { throw 'Expected one installed x64 application.' }
    Write-Host "WACK testing $($installed[0].PackageFullName)"
    $reset = Start-Process -FilePath $kit -ArgumentList 'reset' -WindowStyle Hidden -Wait -PassThru
    if ($reset.ExitCode) { throw "AppCert reset failed with $($reset.ExitCode)" }
    $argsForKit = "test -packagefullname $($installed[0].PackageFullName) -reportoutputpath `"$report`""
    $test = Start-Process -FilePath $kit -ArgumentList $argsForKit -WindowStyle Hidden -Wait -PassThru
    Write-Host "AppCert exited with $($test.ExitCode)"
    if (!(Test-Path -LiteralPath ('FileSystem::' + $report))) { throw 'AppCert produced no XML report.' }
    [xml]$result = [IO.File]::ReadAllText($report)
    $summary = "WACK x64: $($result.REPORT.OVERALL_RESULT), partial: $($result.REPORT.PARTIAL_RUN), kit: $($result.REPORT.VERSION)"
    Write-Host $summary
    Add-Content -LiteralPath ('FileSystem::' + $env:GITHUB_STEP_SUMMARY) -Value $summary
    if ($test.ExitCode -or $result.REPORT.OVERALL_RESULT -ne 'PASS' -or $result.REPORT.PARTIAL_RUN -ne 'FALSE') {
        throw 'WACK did not report a full pass. Inspect wack-report.xml.'
    }
}
finally {
    # The VM is discarded at job completion. Never export the private key.
    Remove-Item -LiteralPath ("Cert:\CurrentUser\My\" + $cert.Thumbprint) -DeleteKey -Force
}
