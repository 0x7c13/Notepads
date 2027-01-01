# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Inert installation/registration boundaries: never download, elevate or register.
# This suite also runs directly in Windows PowerShell 5.1, like Run-Dev.ps1.
param([string] $EvidenceRoot = '')
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $repo 'scripts/DevBuildTools.ps1')
if (!$EvidenceRoot) { $EvidenceRoot = 'FileSystem::' + (Join-Path $repo ('artifacts/dev-contracts/' + [Guid]::NewGuid().ToString('N'))) }
# Anchor explicit caller syntax before any fixture changes either working directory.
$EvidenceRoot = Resolve-DevFileSystemPath $EvidenceRoot
$null = New-Item -ItemType Directory -Path ('FileSystem::' + $EvidenceRoot) -Force
$checks = [Collections.Generic.List[string]]::new()
function Check([bool] $Condition, [string] $Name) {
    if (!$Condition) { throw $Name }
    $checks.Add($Name)
}
function Reject([string] $Name, [string] $Message, [scriptblock] $Action) {
    $failure = $null
    try { & $Action | Out-Null } catch { $failure = $_ }
    Check ($failure -and $failure.Exception.Message -like $Message) $Name
}
function Test-ContractDirectoryEqual([string] $Actual, [string] $Expected) {
    if (!$Actual -or !$Expected) { return $false }
    return [string]::Equals([IO.Path]::GetFullPath($Actual).TrimEnd([char[]]'\/'),
        [IO.Path]::GetFullPath($Expected).TrimEnd([char[]]'\/'), [StringComparison]::OrdinalIgnoreCase)
}
# All three standalone entry points must share provider/namespace semantics.
# Extract only their pure path functions; no backup or asset scan is invoked.
& {
    $pathLocation = Join-Path $EvidenceRoot 'path-location'
    $pathProcess = Join-Path $EvidenceRoot 'path-process'
    [void][IO.Directory]::CreateDirectory($pathLocation)
    [void][IO.Directory]::CreateDirectory($pathProcess)
    $oldLocation = Get-Location
    $oldProcess = [Environment]::CurrentDirectory
    $registryDrive = @('Q','R','S','T','U','V','W','X','Y','Z') |
        Where-Object { !(Get-PSDrive -Name $_ -ErrorAction SilentlyContinue) } | Select-Object -First 1
    if (!$registryDrive) { throw 'No vacant drive for the private Registry path fixture.' }
    $unknownDrive = @('Z','Y','X','W','V','U','T','S','R','Q') |
        Where-Object { $_ -ne $registryDrive -and !(Get-PSDrive -Name $_ -ErrorAction SilentlyContinue) -and
            ![IO.Directory]::Exists($_ + ':\') } | Select-Object -First 1
    if (!$unknownDrive) { throw 'No unmounted drive for the private path fixture.' }
    $letterFileDrive = @('Q','R','S','T','U','V','W','X','Y','Z') |
        Where-Object { $_ -ne $registryDrive -and $_ -ne $unknownDrive -and !(Get-PSDrive -Name $_ -ErrorAction SilentlyContinue) } | Select-Object -First 1
    if (!$letterFileDrive) { throw 'No vacant letter for the private filesystem PSDrive fixture.' }
    $fileDrive = 'NativePath' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $registryCreated = $false
    $fileCreated = $false
    $letterFileCreated = $false
    try {
        New-PSDrive -Name $registryDrive -PSProvider Registry -Root 'HKEY_LOCAL_MACHINE\SOFTWARE' | Out-Null
        $registryCreated = $true
        New-PSDrive -Name $fileDrive -PSProvider FileSystem -Root $pathLocation | Out-Null
        $fileCreated = $true
        New-PSDrive -Name $letterFileDrive -PSProvider FileSystem -Root $pathLocation | Out-Null
        $letterFileCreated = $true
        Set-Location -LiteralPath ('FileSystem::' + $pathLocation)
        [Environment]::CurrentDirectory = $pathProcess
        foreach ($definition in @(
            @{ File = 'scripts/DevBuildTools.ps1'; Name = 'Resolve-DevFileSystemPath' },
            @{ File = 'scripts/Backup-Source.ps1'; Name = 'Resolve-BackupFileSystemPath' },
            @{ File = 'src/Notepads.Markdown/scripts/Test-FixedAssets.ps1'; Name = 'Resolve-FixedAssetFileSystemPath' }
        )) {
            $parseErrors = $null
            $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $definition.File), [ref]$null, [ref]$parseErrors)
            if ($parseErrors.Count) { throw "Path helper did not parse: $($definition.File)" }
            $name = $definition.Name
            $function = $ast.Find({ param($node)
                $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
            }, $false)
            if (!$function) { throw "Missing path normalizer: $name" }
            & {
                . ([scriptblock]::Create($function.Extent.Text))
                foreach ($location in @(($fileDrive + ':\'), 'HKLM:\SOFTWARE')) {
                    Set-Location -LiteralPath $location
                    # This fixture-owned drive stays at its root. Some hosts cache
                    # a drive-qualified path here when another C drive is visible.
                    (Get-PSDrive -Name $fileDrive).CurrentLocation = ''
                    Check ((& $name ('\\?\' + $pathLocation)) -ceq $pathLocation) "$name normalizes an extended DOS root from $location"
                    Check ((& $name ('FileSystem::\\?\' + $pathLocation)) -ceq $pathLocation) "$name validates provider-qualified extended DOS roots from $location"
                    foreach ($incompleteUnc in @('\\', '\\server', '\\server\', '//', '//server', '//server/')) {
                        foreach ($qualification in @('', 'FileSystem::')) {
                            $uncPathHelper = $name
                            Reject "$name rejects an incomplete UNC authority before native IO from $location`: $qualification$incompleteUnc" '*requires a filesystem path*' {
                                & $uncPathHelper ($qualification + $incompleteUnc)
                            }
                        }
                    }
                    $unc = '\\notepads-invalid-fixture\share\folder'
                    Check ((& $name ($unc.Replace('\', '/'))) -ceq $unc) "$name treats forward-slash UNC as FileSystem without share access from $location"
                    Check ((& $name ('\\?\UNC\' + $unc.Substring(2))) -ceq $unc) "$name normalizes extended UNC without share access from $location"
                    Check ((& $name ('FileSystem::' + $fileDrive + ':leaf')) -ceq (Join-Path $pathLocation 'leaf')) "$name resolves a mounted filesystem PSDrive from $location"
                    Check ((& $name ('FileSystem::' + $fileDrive + ':\leaf')) -ceq (Join-Path $pathLocation 'leaf')) "$name resolves qualified rooted named filesystem PSDrives from $location"
                    # FileSystem::Q:\ is provider-native Q:\, not a virtual PSDrive.
                    Check ((& $name ('FileSystem::' + $letterFileDrive + ':\leaf')) -ceq ($letterFileDrive + ':\leaf')) "$name preserves qualified native DOS paths despite a virtual one-letter filesystem PSDrive from $location"
                    Check ((& $name ('FileSystem::' + $registryDrive + ':\leaf')) -ceq ($registryDrive + ':\leaf')) "$name preserves qualified native DOS paths despite a one-letter Registry PSDrive from $location"
                    Check ((& $name ('FileSystem::' + $unknownDrive + ':\leaf')) -ceq ($unknownDrive + ':\leaf')) "$name preserves qualified native DOS roots without requiring a mounted PSDrive from $location"
                    Check ((& $name ($letterFileDrive + ':\leaf')) -ceq (Join-Path $pathLocation 'leaf')) "$name preserves ordinary rooted filesystem PSDrives from $location"
                    Check ((& $name '\\NUL\COM1\safe') -ceq '\\NUL\COM1\safe') "$name preserves reserved-looking UNC server/share names without accessing them from $location"
                    foreach ($safeLeaf in @('NUL-safe','COM10','LPT10.txt','.NUL')) {
                        $safePath = Join-Path $pathLocation $safeLeaf
                        Check ((& $name ('\\?\' + $safePath)) -ceq $safePath) "$name preserves ordinary nondevice component $safeLeaf from $location"
                    }
                    $reserved = @('CON','PRN','AUX','NUL') + @(1..9 | ForEach-Object { 'COM' + $_; 'LPT' + $_ }) +
                        @(@(0x00B9,0x00B2,0x00B3) | ForEach-Object { 'COM' + [char]$_; 'LPT' + [char]$_ }) +
                        @('NUL.txt','NUL.tar.gz','COM1.log',('LPT' + [char]0x00B3 + '.txt'))
                    foreach ($device in $reserved) {
                        $devicePath = Join-Path $pathLocation $device
                        foreach ($spelling in @($devicePath, ('\\?\' + $devicePath), ('FileSystem::\\?\' + $devicePath))) {
                            $failure = $null
                            try { & $name $spelling | Out-Null } catch { $failure = $_ }
                            Check ([bool]$failure) "$name rejects documented DOS device alias '$spelling' before downstream I/O from $location"
                        }
                    }
                    $lowerNative = $pathLocation.Substring(0, 1).ToLowerInvariant() + $pathLocation.Substring(1)
                    Check ((& $name ('FileSystem::' + $lowerNative)) -ceq $lowerNative) "$name preserves lowercase ASCII native DOS input from $location"
                    Check ((& $name ('\\?\' + $lowerNative)) -ceq $lowerNative) "$name accepts lowercase ASCII extended DOS input from $location"
                    Check ((& $name ('filesystem::' + $pathLocation)) -ceq $pathLocation) "$name accepts ASCII lowercase provider qualification from $location"
                    Check ((& $name ('MICROSOFT.POWERSHELL.CORE\FILESYSTEM::' + $pathLocation)) -ceq $pathLocation) "$name accepts ASCII uppercase module provider qualification from $location"
                    $confusableProvider = 'F' + [char]0x0130 + 'leSystem::'
                    foreach ($bad in @('', ' ', 'FileSystem::', 'Microsoft.PowerShell.Core\FileSystem::',
                        ('FileSystem::' + $registryDrive + ':leaf'), ('FileSystem::' + $unknownDrive + ':leaf'),
                        ($registryDrive + ':\leaf'), 'FileSystem::HKLM:\SOFTWARE',
                        ($confusableProvider + $pathLocation), ('Microsoft.PowerShell.Core\' + $confusableProvider + $pathLocation),
                        ('\\?\' + [char]0x212A + ':\leaf'), ('\\?\' + [char]0x0130 + ':\leaf'),
                        ('\\.\' + $pathLocation), ('FileSystem::\\.\' + $pathLocation), '\\?\C:',
                        '\\?\Volume{00000000-0000-0000-0000-000000000000}\leaf', '\\?\GLOBALROOT\Device\HarddiskVolume1\leaf',
                        ('\\?\' + $pathLocation + '\..\ambiguous'), ('\\?\' + $pathLocation + '\trailing.'))) {
                        $failure = $null
                        try { & $name $bad | Out-Null } catch { $failure = $_ }
                        Check ([bool]$failure) "$name rejects ambiguous or non-filesystem path '$bad' from $location"
                    }
                }
                Set-Location -LiteralPath ('FileSystem::' + $pathLocation)
                Check ((& $name 'FileSystem::relative') -ceq (Join-Path $pathLocation 'relative')) "$name keeps provider-relative paths independent of process cwd"
                $nativeDrive = Get-PSDrive -Name ([IO.Path]::GetPathRoot($pathLocation).Substring(0, 1))
                $nativeDriveLocation = $nativeDrive.CurrentLocation
                $driveRelative = 'FileSystem::' + $nativeDrive.Name + ':drive-relative'
                # Provider-direct location, PSDrive current location and process
                # cwd are independent. This input explicitly uses its PSDrive.
                $driveExpected = [IO.Path]::GetFullPath([IO.Path]::Combine($nativeDrive.Root, $nativeDriveLocation, 'drive-relative'))
                Check ((& $name $driveRelative) -ceq $driveExpected) "$name keeps native drive-relative paths on their PowerShell drive"

                # Give only our private one-letter drive a known non-root cwd.
                # Its marker is distinct from the provider-direct/process roots.
                $ownedDriveLocation = Join-Path $pathLocation 'drive-location'
                [void][IO.Directory]::CreateDirectory($ownedDriveLocation)
                $ownedExpected = [IO.Path]::Combine($ownedDriveLocation, 'drive-relative')
                [IO.File]::WriteAllText($ownedExpected, 'OWNED DRIVE-RELATIVE')
                foreach ($context in @('owned drive', 'provider-direct', 'registry')) {
                    if ($context -eq 'owned drive') { Set-Location -LiteralPath ($letterFileDrive + ':\drive-location') }
                    elseif ($context -eq 'provider-direct') { Set-Location -LiteralPath ('FileSystem::' + $pathLocation) }
                    else { Set-Location HKLM:\SOFTWARE }
                    # This fixture owns this drive and its exact current location.
                    (Get-PSDrive -Name $letterFileDrive).CurrentLocation = 'drive-location'
                    $current = Get-Location
                    $correctContext = if ($context -eq 'owned drive') { $current.Drive.Name -ceq $letterFileDrive }
                        elseif ($context -eq 'provider-direct') { $null -eq $current.Drive -and $current.Provider.Name -eq 'FileSystem' }
                        else { $current.Provider.Name -eq 'Registry' }
                    Check $correctContext "$name establishes actual drive-relative context: $context"
                    foreach ($prefix in @('', 'FileSystem::', 'Microsoft.PowerShell.Core\FileSystem::')) {
                        $inputPath = $prefix + $letterFileDrive + ':drive-relative'
                        $actualPath = & $name $inputPath
                        Check ($actualPath -ceq $ownedExpected -and [IO.File]::ReadAllText($actualPath) -ceq 'OWNED DRIVE-RELATIVE') "$name retains a private drive's non-root cwd and marker from $context`: $prefix"
                    }
                }
                Check ((Get-PSDrive -Name $nativeDrive.Name).CurrentLocation -ceq $nativeDriveLocation) "$name leaves the caller native drive current location unchanged"
            }
        }
    }
    finally {
        Set-Location -LiteralPath $oldLocation.Path
        [Environment]::CurrentDirectory = $oldProcess
        if ($letterFileCreated) { Remove-PSDrive -Name $letterFileDrive -Force }
        if ($fileCreated) { Remove-PSDrive -Name $fileDrive -Force }
        if ($registryCreated) { Remove-PSDrive -Name $registryDrive -Force }
    }
}

& {
    # A private child shadows only its process-local PowerShell drive. This is
    # not an OS drive mapping, and no returned target is created or opened.
    $shadowRoot = Join-Path $EvidenceRoot 'native-drive-shadow'
    $physicalRoot = Join-Path $shadowRoot 'physical'
    $namedRoot = Join-Path $shadowRoot 'named'
    $locationRoot = Join-Path $shadowRoot 'location'
    $processRoot = Join-Path $shadowRoot 'process'
    foreach ($directory in @($physicalRoot, $namedRoot, $locationRoot, $processRoot)) { [void][IO.Directory]::CreateDirectory($directory) }
    $config = [ordered]@{
        PhysicalRoot = $physicalRoot; NamedRoot = $namedRoot; Location = $locationRoot; Process = $processRoot
        Helpers = @(
            @{ File = (Join-Path $repo 'scripts/DevBuildTools.ps1'); Name = 'Resolve-DevFileSystemPath' },
            @{ File = (Join-Path $repo 'scripts/Backup-Source.ps1'); Name = 'Resolve-BackupFileSystemPath' },
            @{ File = (Join-Path $repo 'src/Notepads.Markdown/scripts/Test-FixedAssets.ps1'); Name = 'Resolve-FixedAssetFileSystemPath' }
        )
    }
    $configPath = Join-Path $shadowRoot 'config.json'
    [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
    $childPath = Join-Path $shadowRoot 'shadow-drive.ps1'
    [IO.File]::WriteAllText($childPath, @'
param([Parameter(Mandatory)][string] $Configuration)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 6) {
    Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1') -replace '([`*?\[\]])', '`$1')) -Force
}
$config = [IO.File]::ReadAllText($Configuration) | ConvertFrom-Json
foreach ($helper in $config.Helpers) {
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($helper.File, [ref]$null, [ref]$errors)
    if ($errors.Count) { throw 'Shadow fixture helper failed to parse.' }
    $name = $helper.Name
    $function = $ast.Find({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false)
    if (!$function) { throw "Missing shadow fixture helper: $name" }
    . ([scriptblock]::Create($function.Extent.Text))
}
& {
$nativeRoot = [IO.Path]::GetPathRoot($config.PhysicalRoot)
$physicalLetter = $nativeRoot.Substring(0, 1)
$namedDrive = 'ShadowNative' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$oldLocation = Get-Location
$oldProcess = [Environment]::CurrentDirectory
$physicalCreated = $false
$namedCreated = $false
$rows = [Collections.Generic.List[object]]::new()
try {
    New-PSDrive -Name $physicalLetter -PSProvider FileSystem -Root $config.PhysicalRoot -Scope Local | Out-Null
    $physicalCreated = $true
    New-PSDrive -Name $namedDrive -PSProvider FileSystem -Root $config.NamedRoot -Scope Local | Out-Null
    $namedCreated = $true
    [Environment]::CurrentDirectory = $config.Process
    foreach ($location in @(('FileSystem::' + $config.Location), 'HKLM:\SOFTWARE')) {
        Set-Location -LiteralPath $location
        foreach ($helper in $config.Helpers) {
            foreach ($case in @(
                @{ Label = 'unqualified native letter maps once'; Input = $nativeRoot + 'leaf'; Expected = [IO.Path]::Combine($config.PhysicalRoot, 'leaf') },
                @{ Label = 'qualified native letter stays physical'; Input = 'FileSystem::' + $nativeRoot + 'leaf'; Expected = $nativeRoot + 'leaf' },
                @{ Label = 'qualified native fixture stays physical'; Input = 'FileSystem::' + [IO.Path]::Combine($config.PhysicalRoot, 'leaf'); Expected = [IO.Path]::Combine($config.PhysicalRoot, 'leaf') },
                @{ Label = 'raw extended native stays physical'; Input = '\\?\' + $nativeRoot + 'leaf'; Expected = $nativeRoot + 'leaf' },
                @{ Label = 'raw extended lowercase native stays physical'; Input = '\\?\' + $nativeRoot.ToLowerInvariant() + 'leaf'; Expected = $nativeRoot.ToLowerInvariant() + 'leaf' },
                @{ Label = 'unqualified named rooted maps once'; Input = $namedDrive + ':\leaf'; Expected = [IO.Path]::Combine($config.NamedRoot, 'leaf') },
                @{ Label = 'qualified named rooted maps once'; Input = 'FileSystem::' + $namedDrive + ':\leaf'; Expected = [IO.Path]::Combine($config.NamedRoot, 'leaf') },
                @{ Label = 'qualified native relative uses its mounted drive'; Input = 'FileSystem::' + $physicalLetter + ':relative'; Expected = [IO.Path]::Combine($config.PhysicalRoot, 'relative') },
                @{ Label = 'unqualified named relative maps once'; Input = $namedDrive + ':relative'; Expected = [IO.Path]::Combine($config.NamedRoot, 'relative') },
                @{ Label = 'qualified named relative maps once'; Input = 'FileSystem::' + $namedDrive + ':relative'; Expected = [IO.Path]::Combine($config.NamedRoot, 'relative') },
                @{ Label = 'qualified provider relative uses last filesystem location'; Input = 'FileSystem::relative'; Expected = [IO.Path]::Combine($config.Location, 'relative') },
                @{ Label = 'qualified root relative remains native'; Input = 'FileSystem::\leaf'; Expected = $nativeRoot + 'leaf' }
            )) {
                $actual = & $helper.Name $case.Input
                if ($actual -cne $case.Expected) { throw "$($helper.Name) $($case.Label): expected '$($case.Expected)', got '$actual'." }
                $rows.Add([pscustomobject]@{ Helper = $helper.Name; Case = $case.Label; Location = $location; Actual = $actual; Expected = $case.Expected })
            }
        }
    }
    # A non-DOS PSDrive name can be a single character. These five real
    # names are valid on both supported Windows PowerShell engines.
    $singleNames = @('_', '1', ([string][char]0x4E2D), ([string][char]0x212A), ([string][char]0x0130))
    foreach ($state in @('FileSystem', 'Registry', 'Missing')) {
        $singleCreated = [Collections.Generic.List[string]]::new()
        try {
            foreach ($single in $singleNames) {
                if ($state -ne 'Missing') {
                    $root = if ($state -eq 'FileSystem') { $config.NamedRoot } else { 'HKEY_LOCAL_MACHINE\SOFTWARE' }
                    New-PSDrive -Name $single -PSProvider $state -Root $root -Scope Local | Out-Null
                    $singleCreated.Add($single)
                }
            }
            foreach ($location in @(('FileSystem::' + $config.Location), 'HKLM:\SOFTWARE')) {
                Set-Location -LiteralPath $location
                foreach ($helper in $config.Helpers) {
                    foreach ($single in $singleNames) {
                        foreach ($form in @(
                            @{ Label = 'ordinary rooted'; Input = $single + ':\leaf' },
                            @{ Label = 'qualified rooted'; Input = 'FileSystem::' + $single + ':\leaf' },
                            @{ Label = 'ordinary relative'; Input = $single + ':leaf' },
                            @{ Label = 'qualified relative'; Input = 'FileSystem::' + $single + ':leaf' }
                        )) {
                            $failure = $null
                            $actual = $null
                            try { $actual = & $helper.Name $form.Input } catch { $failure = $_ }
                            if ($state -eq 'FileSystem') {
                                $expected = [IO.Path]::Combine($config.NamedRoot, 'leaf')
                                if ($failure -or $actual -cne $expected) { throw "$($helper.Name) failed $state $single $($form.Label): $failure / $actual" }
                            }
                            else {
                                if (!$failure -or ($state -eq 'Registry' -and $failure.Exception.Message -notlike '*requires a filesystem path*')) {
                                    throw "$($helper.Name) failed to reject $state $single $($form.Label): $failure / $actual"
                                }
                                $actual = 'REJECTED'
                                $expected = 'REJECTED'
                            }
                            $rows.Add([pscustomobject]@{ Helper = $helper.Name; Case = "$state single-character $single $($form.Label)"; Location = $location; Actual = $actual; Expected = $expected })
                        }
                    }
                }
            }
        }
        finally { foreach ($single in $singleCreated) { Remove-PSDrive -Name $single -Scope Local -Force } }
    }
}
finally {
    if ($namedCreated) { Remove-PSDrive -Name $namedDrive -Scope Local -Force }
    if ($physicalCreated) { Remove-PSDrive -Name $physicalLetter -Scope Local -Force }
    Set-Location -LiteralPath $oldLocation.Path
    [Environment]::CurrentDirectory = $oldProcess
}
ConvertTo-Json -InputObject $rows -Depth 5
}
'@, [Text.UTF8Encoding]::new($false))
    $engineName = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh.exe' } else { 'powershell.exe' }
    $shadow = Invoke-DevNativeCapture (Join-Path $PSHOME $engineName) @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $childPath, '-Configuration', $configPath)
    if ($shadow.ExitCode -ne 0) { throw "Native-drive shadow child failed: $($shadow.Stderr) $($shadow.Stdout)" }
    [IO.File]::WriteAllText((Join-Path $shadowRoot 'results.json'), $shadow.Stdout, [Text.UTF8Encoding]::new($false))
    $records = $shadow.Stdout | ConvertFrom-Json
    Check ($records.Count -eq 432) 'Private shadow-drive child completed every helper/provider/path and single-character drive expectation'
    foreach ($record in $records) {
        Check ($record.Actual -ceq $record.Expected) "$($record.Helper) child shadow-drive $($record.Case) from $($record.Location)"
    }
}

& {
    # Resolve before PowerShell can mangle a provider-direct namespace cwd.
    # Expected paths are fixed owned fixtures; no returned target is opened.
    $cwdRoot = Join-Path $EvidenceRoot 'namespace-cwd'
    $base = Join-Path $cwdRoot 'base'
    $sub = Join-Path $base 'sub'
    $process = Join-Path $cwdRoot 'process'
    foreach ($directory in @($sub, $process)) { [void][IO.Directory]::CreateDirectory($directory) }
    $nativeRoot = [IO.Path]::GetPathRoot($sub)
    $homePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath('FileSystem::~\namespace-home')
    $homeRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath('FileSystem::~')
    $oldLocation = Get-Location
    $oldProcess = [Environment]::CurrentDirectory
    $observations = [Collections.Generic.List[object]]::new()
    function Assert-NamespaceCwdPath([string] $FunctionName, [string] $Context, [string] $InputPath, [string] $Expected, [bool] $Reject = $false) {
        $actual = $null
        $failure = $null
        try { $actual = & $FunctionName $InputPath } catch { $failure = $_ }
        $correct = if ($Reject) { $failure -and $failure.Exception.Message -like '*requires a filesystem path*' } else { !$failure -and $actual -ceq $Expected }
        $observations.Add([pscustomobject]@{ Helper = $FunctionName; Context = $Context; Input = $InputPath; Expected = $Expected; Reject = $Reject; Actual = $actual; Error = $(if ($failure) { $failure.Exception.Message } else { $null }); Correct = [bool]$correct })
        Check ([bool]$correct) "$FunctionName namespace cwd $Context '$InputPath': $actual / $failure"
    }
    try {
        [Environment]::CurrentDirectory = $process
        foreach ($definition in @(
            @{ File = 'scripts/DevBuildTools.ps1'; Name = 'Resolve-DevFileSystemPath' },
            @{ File = 'scripts/Backup-Source.ps1'; Name = 'Resolve-BackupFileSystemPath' },
            @{ File = 'src/Notepads.Markdown/scripts/Test-FixedAssets.ps1'; Name = 'Resolve-FixedAssetFileSystemPath' }
        )) {
            $name = $definition.Name
            $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $definition.File), [ref]$null, [ref]$null)
            $function = $ast.Find({ param($node)
                $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
            }, $false)
            & {
                . ([scriptblock]::Create($function.Extent.Text))
                foreach ($prefix in @('', '\\?\', '\\.\')) {
                    Set-Location -LiteralPath ('FileSystem::' + $prefix + $sub)
                    $current = Get-Location
                    Check ($current.Provider.Name -eq 'FileSystem' -and $null -eq $current.Drive) "$name uses an actual provider-direct cwd '$prefix'"
                    Assert-NamespaceCwdPath $name ("module provider stays nonfilesystem " + $prefix) 'Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE\SOFTWARE' '' $true
                    $dependent = @(
                        @{ Input = 'child'; Expected = (Join-Path $sub 'child') },
                        @{ Input = '.\child'; Expected = (Join-Path $sub 'child') },
                        @{ Input = '~foo\child'; Expected = (Join-Path $sub '~foo\child') },
                        @{ Input = '~~\child'; Expected = (Join-Path $sub '~~\child') },
                        @{ Input = 'FileSystem::~foo\child'; Expected = (Join-Path $sub '~foo\child') },
                        @{ Input = 'FileSystem::~~\child'; Expected = (Join-Path $sub '~~\child') },
                        @{ Input = '..\child'; Expected = (Join-Path $base 'child') },
                        @{ Input = '\child'; Expected = ($nativeRoot + 'child') },
                        @{ Input = '.'; Expected = $sub }, @{ Input = '..'; Expected = $base },
                        @{ Input = 'FileSystem::child'; Expected = (Join-Path $sub 'child') },
                        @{ Input = 'FileSystem::..\child'; Expected = (Join-Path $base 'child') },
                        @{ Input = 'FileSystem::\child'; Expected = ($nativeRoot + 'child') },
                        @{ Input = 'FileSystem::..'; Expected = $base }, @{ Input = 'FileSystem::\'; Expected = $nativeRoot }
                    )
                    foreach ($case in $dependent) { Assert-NamespaceCwdPath $name ("direct " + $prefix) $case.Input $case.Expected ($prefix -eq '\\.\') }
                    foreach ($inputPath in @('~\namespace-home', 'FileSystem::~\namespace-home')) {
                        Assert-NamespaceCwdPath $name ("Home independent " + $prefix) $inputPath $homePath
                    }
                    Assert-NamespaceCwdPath $name ("bare Home independent " + $prefix) '~' $homeRoot
                    Assert-NamespaceCwdPath $name ("qualified bare Home independent " + $prefix) 'FileSystem::~' $homeRoot
                    $absolute = Join-Path $cwdRoot 'absolute-independent'
                    foreach ($inputPath in @($absolute, ('FileSystem::' + $absolute))) {
                        Assert-NamespaceCwdPath $name ("absolute independent " + $prefix) $inputPath $absolute
                    }
                    $unc = '\\notepads-invalid-fixture\share\child'
                    Assert-NamespaceCwdPath $name ("UNC independent " + $prefix) $unc $unc
                    Set-Location -LiteralPath 'HKLM:\SOFTWARE'
                    foreach ($case in $dependent) {
                        if ($case.Input.StartsWith('FileSystem::', [StringComparison]::Ordinal)) {
                            Assert-NamespaceCwdPath $name ("last FS from Registry " + $prefix) $case.Input $case.Expected ($prefix -eq '\\.\')
                        }
                    }
                    foreach ($inputPath in @('child', '\child', '..\child')) { Assert-NamespaceCwdPath $name ("Registry stays Registry " + $prefix) $inputPath '' $true }
                    Assert-NamespaceCwdPath $name ("qualified Home from Registry " + $prefix) 'FileSystem::~\namespace-home' $homePath
                    Assert-NamespaceCwdPath $name ("qualified bare Home from Registry " + $prefix) 'FileSystem::~' $homeRoot
                    Assert-NamespaceCwdPath $name ("absolute from Registry " + $prefix) ('FileSystem::' + $absolute) $absolute
                }
                Set-Location -LiteralPath ('FileSystem::' + $cwdRoot)
                foreach ($bad in @(
                    ('\\?\' + $sub + '/child'), ('FileSystem::\\?\' + $sub + '/child'),
                    ('\\?\' + $sub + '\\child'), ('FileSystem::\\?\' + $sub + '\\child'),
                    ('//?/' + $sub.Replace('\', '/') + '/child'), ('\/?\' + $sub),
                    '\\?\UNC\notepads-invalid-fixture\share\\child',
                    '\\\notepads-invalid-fixture\share\child', '///notepads-invalid-fixture/share/child'
                )) { Assert-NamespaceCwdPath $name 'noncanonical namespace' $bad '' $true }
                Assert-NamespaceCwdPath $name 'canonical extended control' ('\\?\' + $sub + '\child') (Join-Path $sub 'child')
                Assert-NamespaceCwdPath $name 'ordinary duplicate separator control' ($sub + '\\child') (Join-Path $sub 'child')
                Assert-NamespaceCwdPath $name 'ordinary forward UNC control' '//notepads-invalid-fixture/share/child' '\\notepads-invalid-fixture\share\child'
                $mountedName = 'NamespaceRoot' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
                $mounted = $false
                try {
                    New-PSDrive -Name $mountedName -PSProvider FileSystem -Root ('\\?\' + $base) -Scope Local | Out-Null
                    $mounted = $true
                    Set-Location -LiteralPath ($mountedName + ':\sub')
                    Check ((Get-Location).Drive.Name -ceq $mountedName) "$name uses an actual registered extended-root filesystem drive"
                    foreach ($case in @(
                        @{ Input = 'child'; Expected = (Join-Path $sub 'child') },
                        @{ Input = '\child'; Expected = (Join-Path $base 'child') },
                        @{ Input = '..\child'; Expected = (Join-Path $base 'child') },
                        @{ Input = ($mountedName + ':\child'); Expected = (Join-Path $base 'child') },
                        @{ Input = ('FileSystem::' + $mountedName + ':\child'); Expected = (Join-Path $base 'child') },
                        @{ Input = ($mountedName + ':child'); Expected = (Join-Path $sub 'child') },
                        @{ Input = ('FileSystem::' + $mountedName + ':child'); Expected = (Join-Path $sub 'child') },
                        @{ Input = 'FileSystem::child'; Expected = (Join-Path $sub 'child') },
                        @{ Input = 'FileSystem::\child'; Expected = ($nativeRoot + 'child') },
                        @{ Input = 'FileSystem::..\child'; Expected = (Join-Path $base 'child') }
                    )) { Assert-NamespaceCwdPath $name 'registered extended root' $case.Input $case.Expected }
                    Set-Location -LiteralPath 'HKLM:\SOFTWARE'
                    Assert-NamespaceCwdPath $name 'registered last FS from Registry' 'FileSystem::..\child' (Join-Path $base 'child')
                }
                finally {
                    Set-Location -LiteralPath ('FileSystem::' + $cwdRoot)
                    if ($mounted) { Remove-PSDrive -Name $mountedName -Scope Local -Force }
                }
            }
        }
    }
    finally { Set-Location -LiteralPath $oldLocation.Path; [Environment]::CurrentDirectory = $oldProcess }
    $observations | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $cwdRoot 'observations.json')) -Encoding utf8
}

& {
    # Exercise the actual installer signature policy with owned bytes. Only its
    # download/execution/VS-discovery boundaries are inert; Authenticode is real.
    Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Security/Microsoft.PowerShell.Security.psd1') -replace '([`*?\[\]])', '`$1')) -Force
    $signatureRoot = Join-Path $EvidenceRoot 'native-signature'
    $shadow = Join-Path $signatureRoot 'shadow'
    $tools = Join-Path $signatureRoot 'tools'
    foreach ($directory in @($shadow, $tools)) { [void][IO.Directory]::CreateDirectory($directory) }
    # A parent component ending in a space is a distinct existing directory.
    [void][IO.Directory]::CreateDirectory('\\?\' + $tools + ' ')
    $signed = Join-Path $signatureRoot 'signed.exe'
    [IO.File]::Copy((Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'), $signed)
    $unsigned = Join-Path $signatureRoot 'unsigned.ps1'
    [IO.File]::WriteAllText($unsigned, "Write-Output 'owned unsigned fixture'")
    $baseline = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath ('FileSystem::' + $signed)
    Check ($baseline.Status -eq 'Valid' -and $null -ne $baseline.SignerCertificate) 'Owned signed system-image copy supplies a real file-backed signature baseline'
    $selectedDownload = $signed
    $signatures = [Collections.Generic.List[object]]::new()
    $signatureInputs = [Collections.Generic.List[string]]::new()
    $executions = [Collections.Generic.List[string]]::new()
    function Save-DevDownload { param($Uri, $Path); [IO.File]::Copy($selectedDownload, $Path, $true) }
    function Get-DevVSInstances { return @() }
    function Invoke-DevElevatedProcess { param($Executable, $Arguments); $executions.Add($Executable) }
    function Get-AuthenticodeSignature {
        param($LiteralPath)
        $signatureInputs.Add($LiteralPath)
        $result = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $LiteralPath
        $signatures.Add($result)
        return $result
    }
    $oldLocation = Get-Location
    $created = $false
    try {
        Set-Location -LiteralPath ('FileSystem::' + $signatureRoot)
        New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local | Out-Null
        $created = $true
        foreach ($alias in @($tools, ($tools + '.'), ($tools + ' '), (Join-Path $tools '.'))) {
            $before = $executions.Count
            Install-DevBuildTools $alias (Get-DevHostPlatform)
            $actual = $signatures[$signatures.Count - 1]
            Check ($actual.Status -eq $baseline.Status -and
                $actual.SignerCertificate.Thumbprint -ceq $baseline.SignerCertificate.Thumbprint -and
                $actual.SignerCertificate.Subject -ceq $baseline.SignerCertificate.Subject -and
                $actual.SignatureType -eq $baseline.SignatureType -and $actual.IsOSBinary -eq $baseline.IsOSBinary) 'Native installer signature retains exact status/certificate/type across physical aliases under a shadowed drive'
            $signaturePrefix = 'FileSystem::\\?\'
            Check ($signatureInputs[$signatureInputs.Count - 1].StartsWith($signaturePrefix, [StringComparison]::Ordinal) -and
                $executions[$before] -ceq $signatureInputs[$signatureInputs.Count - 1].Substring($signaturePrefix.Length)) 'Signature verification and native execution receive exactly the same canonical physical file'
            Check ($executions.Count -eq $before + 1 -and
                [Convert]::ToBase64String([IO.File]::ReadAllBytes($executions[$before])) -ceq [Convert]::ToBase64String([IO.File]::ReadAllBytes($signed))) 'Installer policy admits exactly the verified physical file without running it'
        }
        $selectedDownload = $unsigned
        $before = $executions.Count
        $failure = $null
        try { Install-DevBuildTools $tools (Get-DevHostPlatform) } catch { $failure = $_ }
        Check ($failure -and $failure.Exception.Message -like '*valid Microsoft signature*' -and
            $executions.Count -eq $before -and $signatures[$signatures.Count - 1].Status -ne 'Valid') 'Real unsigned bytes remain rejected before the inert execution boundary under a shadowed drive'
    }
    finally {
        if ($created) { Remove-PSDrive -Name C -Scope Local -Force }
        Set-Location -LiteralPath $oldLocation.Path
    }
}

function New-Sdk([string] $Version, [string] $Rid = 'win-arm64', [string] $Hash = ('a' * 128)) {
    [pscustomobject]@{ version = $Version; files = @([pscustomobject]@{ rid = $Rid; url = "https://example.invalid/$Version.zip"; hash = $Hash }) }
}
$metadata = [pscustomobject]@{ releases = @([pscustomobject]@{ sdks = @(
    (New-Sdk '10.0.403'), (New-Sdk '10.0.404'), (New-Sdk '10.0.405'), (New-Sdk '10.0.406-preview.1'),
    (New-Sdk '10.0.500'), (New-Sdk '10.1.404')); sdk = $null }) }
$sdk = Get-DevSdkDownload $metadata ([version]'10.0.404') ARM64
Check ($sdk.Version -eq '10.0.405' -and $sdk.Hash -eq ('a' * 128)) 'SDK selection respects latestPatch and excludes previews, older patches and other feature bands'
Reject 'Missing SDK host architecture is rejected' '*No verified win-x64 SDK*' { Get-DevSdkDownload $metadata ([version]'10.0.404') x64 }
Reject 'No compatible SDK feature band is rejected' '*No verified*' { Get-DevSdkDownload $metadata ([version]'10.0.600') ARM64 }
$invalid = [pscustomobject]@{ releases = @([pscustomobject]@{ sdk = New-Sdk '10.0.404' 'win-arm64' 'bad'; sdks = @() }) }
Reject 'Missing SDK integrity hash is rejected' '*No verified*' { Get-DevSdkDownload $invalid ([version]'10.0.404') ARM64 }
Reject 'HTTP download is rejected before network or file writes' '*absolute HTTPS*' { Save-DevDownload 'http://example.invalid/a' (Join-Path $EvidenceRoot 'blocked') }
Reject 'Relative download is rejected before network or file writes' '*absolute HTTPS*' { Save-DevDownload 'relative.zip' (Join-Path $EvidenceRoot 'blocked') }

# Exercise actual Save-DevDownload streaming, atomic replacement, failure cleanup,
# and literal native path handling with a private in-memory HTTP client fixture.
& {
    $realClient = New-DevHttpClient
    try {
        Check ($realClient -is [Net.Http.HttpClient]) 'New-DevHttpClient returns a real System.Net.Http.HttpClient instance without network I/O'
        $invokerFlags = [Reflection.BindingFlags]'Instance,NonPublic'
        $handlerField = [Net.Http.HttpMessageInvoker].GetField('_handler', $invokerFlags)
        if ($null -eq $handlerField) { $handlerField = [Net.Http.HttpMessageInvoker].GetField('handler', $invokerFlags) }
        $realHandler = if ($handlerField) { $handlerField.GetValue($realClient) } else { $null }
        Check ($realHandler -is [Net.Http.HttpClientHandler] -and
            !$realHandler.AllowAutoRedirect -and
            $realHandler.UseProxy -and
            $realHandler.UseCookies -and
            $realHandler.AutomaticDecompression -eq [Net.DecompressionMethods]::None -and
            $realHandler.MaxAutomaticRedirections -eq 50 -and
            !$realHandler.UseDefaultCredentials) 'New-DevHttpClient disables automatic redirects while preserving default system proxy, cookies, decompression, redirect limit, and credentials semantics'
    }
    finally { $realClient.Dispose() }

    Add-Type -AssemblyName System.Net.Http
    $dlRoot = [IO.Path]::Combine([IO.Path]::GetFullPath($EvidenceRoot), 'save-download')
    $dlLiteralDir = [IO.Path]::Combine($dlRoot, 'r[1]`t')
    $dlDecoyDir = [IO.Path]::Combine($dlRoot, 'r1`t')
    $dlShadow = [IO.Path]::Combine($dlRoot, 'shadow')
    foreach ($dlDir in @($dlLiteralDir, $dlDecoyDir, $dlShadow)) { [void][IO.Directory]::CreateDirectory($dlDir) }
    $dlTarget = [IO.Path]::Combine($dlLiteralDir, 'sdk[2]`tick.bin')
    $dlDecoy = [IO.Path]::Combine($dlDecoyDir, 'sdk2`tick.bin')
    [IO.File]::WriteAllText($dlDecoy, 'DECOY-SIBLING-MUST-STAY-UNCHANGED')

    $dlPayload = [byte[]]::new(196608)
    for ($dlIdx = 0; $dlIdx -lt $dlPayload.Length; $dlIdx++) { $dlPayload[$dlIdx] = [byte]($dlIdx % 251) }
    $dlUpdatedPayload = [Text.Encoding]::UTF8.GetBytes('UPDATED-LITERAL-BINARY-PAYLOAD')
    $dlSha = [Security.Cryptography.SHA256]::Create()
    try {
        $dlExpectedHash = ([BitConverter]::ToString($dlSha.ComputeHash($dlPayload))).Replace('-', '')
        $dlUpdatedHash = ([BitConverter]::ToString($dlSha.ComputeHash($dlUpdatedPayload))).Replace('-', '')
    }
    finally { $dlSha.Dispose() }

    $dlState = @{
        Calls = 0
        Disposals = 0
        StatusCode = [Net.HttpStatusCode]::OK
        ResponseBytes = $dlPayload
        ResponseUri = $null
        FaultStream = $false
        LastRequestedUri = $null
        LastCompletionOption = $null
    }
    function New-DevHttpClient {
        $dlState.Calls++
        $fakeClient = [pscustomobject]@{}
        $fakeClient | Add-Member ScriptMethod GetAsync {
            param([uri] $RequestUri, [Net.Http.HttpCompletionOption] $CompletionOption)
            $dlState.LastRequestedUri = $RequestUri.AbsoluteUri
            $dlState.LastCompletionOption = $CompletionOption
            $msg = [Net.Http.HttpResponseMessage]::new($dlState.StatusCode)
            $effectiveUri = if ($dlState.ResponseUri) { [uri]$dlState.ResponseUri } else { $RequestUri }
            $msg.RequestMessage = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $effectiveUri)
            $stream = [IO.MemoryStream]::new([byte[]]$dlState.ResponseBytes)
            if ($dlState.FaultStream) { $stream.Dispose() }
            $msg.Content = [Net.Http.StreamContent]::new($stream)
            return [Threading.Tasks.Task[Net.Http.HttpResponseMessage]]::FromResult($msg)
        }
        $fakeClient | Add-Member ScriptMethod Dispose { $dlState.Disposals++ }
        return $fakeClient
    }

    $dlOldLocation = Get-Location
    $dlShadowCreated = $false
    try {
        Set-Location -LiteralPath ('FileSystem::' + $dlRoot)
        New-PSDrive -Name C -PSProvider FileSystem -Root $dlShadow -Scope Local | Out-Null
        $dlShadowCreated = $true

        $dlBeforeCalls = $dlState.Calls
        Reject 'HTTP URI is rejected before creating an HTTP client' '*absolute HTTPS*' { Save-DevDownload 'http://example.invalid/a.zip' $dlTarget }
        foreach ($badDest in @(
            '', '   ', 'HKLM:\SOFTWARE\bad.zip', 'Env:\TEMP',
            'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\bad.zip', 'Environment::TEMP',
            'Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE\SOFTWARE\bad.zip',
            'Microsoft.PowerShell.Core\Environment::TEMP',
            'Microsoft.PowerShell.Core/Registry::HKEY_LOCAL_MACHINE\SOFTWARE\bad.zip',
            '\\.\C:\bad.zip', '//?/C:/foo/../bar.zip'
        )) {
            $dlBadEmitted = [Collections.Generic.List[object]]::new()
            $dlBadFailure = $null
            try { Save-DevDownload 'https://example.invalid/a.zip' $badDest | ForEach-Object { $dlBadEmitted.Add($_) } } catch { $dlBadFailure = $_ }
            Check ($dlBadFailure -and $dlBadFailure.Exception.Message -like '*ordinary DOS/UNC namespace*' -and $dlBadEmitted.Count -eq 0) "Invalid download path is rejected before network I/O: $badDest"
        }
        $dlUnknownProvErr = $null
        try { Save-DevDownload 'https://example.invalid/a.zip' 'NonExistent.Module\FakeProvider::bad.zip' | Out-Null } catch { $dlUnknownProvErr = $_ }
        Check ([bool]$dlUnknownProvErr) 'Unknown module-qualified provider destination is rejected before network I/O'
        Check ($dlState.Calls -eq $dlBeforeCalls -and
            ![IO.Directory]::Exists([IO.Path]::Combine($dlRoot, 'Microsoft.PowerShell.Core')) -and
            ![IO.Directory]::Exists([IO.Path]::Combine($dlRoot, 'NonExistent.Module'))) 'Rejected download URIs and invalid destinations never instantiate an HTTP client or create provider-named directories'

        Save-DevDownload 'https://example.invalid/dotnet-sdk.zip' $dlTarget
        $dlActualHash = (Get-FileHash -LiteralPath ('FileSystem::' + $dlTarget) -Algorithm SHA256).Hash
        Check ($dlActualHash -ceq $dlExpectedHash -and
            $dlState.LastCompletionOption -eq [Net.Http.HttpCompletionOption]::ResponseHeadersRead -and
            $dlState.Disposals -eq $dlState.Calls) 'Save-DevDownload streams multi-chunk binary payload to literal bracket/backtick physical file under shadow C'
        Check ([IO.File]::ReadAllText($dlDecoy) -ceq 'DECOY-SIBLING-MUST-STAY-UNCHANGED' -and
            [IO.Directory]::GetFileSystemEntries($dlShadow).Length -eq 0 -and
            @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0) 'Save-DevDownload leaves wildcard sibling decoy and shadow C untouched with zero temp leftovers'

        $dlState.ResponseBytes = $dlUpdatedPayload
        Save-DevDownload 'https://example.invalid/dotnet-sdk-v2.zip' $dlTarget
        Check ((Get-FileHash -LiteralPath ('FileSystem::' + $dlTarget) -Algorithm SHA256).Hash -ceq $dlUpdatedHash) 'Save-DevDownload atomically replaces an existing literal target file'

        # Positive destination origins: FileSystem::, Microsoft.PowerShell.Core\FileSystem::,
        # extended DOS, named FileSystem PSDrive, and relative path from a non-FS location.
        & {
            $dlNamedDrive = 'SaveDest' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
            New-PSDrive -Name $dlNamedDrive -PSProvider FileSystem -Root $dlLiteralDir -Scope Local | Out-Null
            try {
                $dlPosCases = @(
                    @{ Label = 'FileSystem qualified literal'; Input = ('FileSystem::' + [IO.Path]::Combine($dlLiteralDir, 'fs-qual[5]`tick.bin')); Expected = [IO.Path]::Combine($dlLiteralDir, 'fs-qual[5]`tick.bin'); FromRegistry = $false },
                    @{ Label = 'Module FileSystem qualified literal'; Input = ('Microsoft.PowerShell.Core\FileSystem::' + [IO.Path]::Combine($dlLiteralDir, 'mod-qual[6]`tick.bin')); Expected = [IO.Path]::Combine($dlLiteralDir, 'mod-qual[6]`tick.bin'); FromRegistry = $false },
                    @{ Label = 'Extended DOS literal'; Input = ('\\?\' + [IO.Path]::Combine($dlLiteralDir, 'ext[7]`tick.bin')); Expected = [IO.Path]::Combine($dlLiteralDir, 'ext[7]`tick.bin'); FromRegistry = $false },
                    @{ Label = 'Named FileSystem PSDrive literal'; Input = ($dlNamedDrive + ':\named[8]`tick.bin'); Expected = [IO.Path]::Combine($dlLiteralDir, 'named[8]`tick.bin'); FromRegistry = $false },
                    @{ Label = 'Relative path from Registry location'; Input = 'r[1]`t\rel[9]`tick.bin'; Expected = [IO.Path]::Combine($dlLiteralDir, 'rel[9]`tick.bin'); FromRegistry = $true }
                )
                foreach ($dlPos in $dlPosCases) {
                    if ($dlPos.FromRegistry) { Set-Location -LiteralPath 'HKLM:\SOFTWARE' } else { Set-Location -LiteralPath ('FileSystem::' + $dlRoot) }
                    Save-DevDownload 'https://example.invalid/origin-positive.zip' $dlPos.Input
                    Check ([IO.File]::Exists($dlPos.Expected) -and
                        (Get-FileHash -LiteralPath ('FileSystem::' + $dlPos.Expected) -Algorithm SHA256).Hash -ceq $dlUpdatedHash -and
                        [IO.File]::ReadAllText($dlDecoy) -ceq 'DECOY-SIBLING-MUST-STAY-UNCHANGED' -and
                        [IO.Directory]::GetFileSystemEntries($dlShadow).Length -eq 0 -and
                        @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0) "Save-DevDownload admits valid destination origin: $($dlPos.Label)"
                }
            }
            finally {
                Set-Location -LiteralPath ('FileSystem::' + $dlRoot)
                Remove-PSDrive -Name $dlNamedDrive -Scope Local -Force
            }
        }

        $dlState.StatusCode = [Net.HttpStatusCode]::NotFound
        $dlState.ResponseBytes = [Text.Encoding]::UTF8.GetBytes('not found')
        $dlAbsent = [IO.Path]::Combine($dlLiteralDir, 'absent[3]`tick.bin')
        Reject 'HTTP 404 propagates error without creating a new target file' '*404*' { Save-DevDownload 'https://example.invalid/missing.zip' $dlAbsent }
        Check (![IO.File]::Exists($dlAbsent) -and @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0) 'HTTP 404 leaves no partial target or temp file'
        Reject 'HTTP 404 preserves an existing valid target file' '*404*' { Save-DevDownload 'https://example.invalid/missing.zip' $dlTarget }
        Check ((Get-FileHash -LiteralPath ('FileSystem::' + $dlTarget) -Algorithm SHA256).Hash -ceq $dlUpdatedHash) 'HTTP 404 keeps preexisting valid target bytes intact'

        $dlState.StatusCode = [Net.HttpStatusCode]::OK
        $dlState.ResponseUri = 'http://example.invalid/downgraded.zip'
        Reject 'HTTPS-to-HTTP redirect is rejected before writing bytes' '*absolute HTTPS*' { Save-DevDownload 'https://example.invalid/redirect.zip' $dlTarget }
        Check ((Get-FileHash -LiteralPath ('FileSystem::' + $dlTarget) -Algorithm SHA256).Hash -ceq $dlUpdatedHash -and
            @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0) 'HTTPS-to-HTTP redirect leaves preexisting valid target intact with zero temp leftovers'

        $dlState.ResponseUri = $null
        $dlState.FaultStream = $true
        $dlStreamFailure = $null
        try { Save-DevDownload 'https://example.invalid/interrupted.zip' $dlTarget } catch { $dlStreamFailure = $_ }
        Check ([bool]$dlStreamFailure -and
            (Get-FileHash -LiteralPath ('FileSystem::' + $dlTarget) -Algorithm SHA256).Hash -ceq $dlUpdatedHash -and
            @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0 -and
            $dlState.Disposals -eq $dlState.Calls) 'Stream copy failure propagates error, cleans up temp file, disposes client, and preserves preexisting target'

        # Exercise cleanup-fault isolation on actual Save-DevDownload without mocking
        # IO.File.Open or filling disk: CopyTo writes partial bytes to the real owned
        # .tmp FileStream then throws an original sentinel while Dispose() throws
        # separate cleanup faults.
        & {
            $cfState = @{
                LiteralDir = $dlLiteralDir
                ClientCalls = 0
                ClientDisposals = 0
                ResponseDisposals = 0
                SourceDisposals = 0
                ObservedTempCountDuringCopy = 0
                ObservedPartialBytes = 0
                HttpFault = $null
                CopyFault = $null
                CopyPartialBytes = [Text.Encoding]::UTF8.GetBytes('PARTIAL-CLEANUP-FAULT-BYTES')
                ThrowOnSourceDispose = $false
                ThrowOnResponseDispose = $false
                ThrowOnClientDispose = $false
            }
            function New-DevHttpClient {
                $cfState.ClientCalls++
                $cfClient = [pscustomobject]@{ State = $cfState }
                $cfClient | Add-Member ScriptMethod GetAsync {
                    param([uri] $RequestUri, [Net.Http.HttpCompletionOption] $CompletionOption)
                    $state = $this.State
                    $cfSource = [pscustomobject]@{ State = $state }
                    $cfSource | Add-Member ScriptMethod CopyTo {
                        param([IO.Stream] $Destination, [int] $BufferSize)
                        $bytes = [byte[]]$this.State.CopyPartialBytes
                        $Destination.Write($bytes, 0, $bytes.Length)
                        $Destination.Flush()
                        $this.State.ObservedPartialBytes = $Destination.Length
                        $this.State.ObservedTempCountDuringCopy = @([IO.Directory]::EnumerateFiles($this.State.LiteralDir, '*.tmp')).Count
                        if ($this.State.CopyFault) {
                            throw [IO.IOException]::new($this.State.CopyFault)
                        }
                    }
                    $cfSource | Add-Member ScriptMethod Dispose {
                        $this.State.SourceDisposals++
                        if ($this.State.ThrowOnSourceDispose) {
                            throw [InvalidOperationException]::new('SOURCE_DISPOSE_CLEANUP_FAULT')
                        }
                    }
                    $cfContent = [pscustomobject]@{ Source = $cfSource }
                    $cfContent | Add-Member ScriptMethod ReadAsStreamAsync {
                        return [Threading.Tasks.Task[object]]::FromResult($this.Source)
                    }
                    $cfResponse = [pscustomobject]@{
                        State = $state
                        Content = $cfContent
                        RequestMessage = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $RequestUri)
                    }
                    $cfResponse | Add-Member ScriptMethod EnsureSuccessStatusCode {
                        if ($this.State.HttpFault) {
                            throw [Net.Http.HttpRequestException]::new($this.State.HttpFault)
                        }
                        return $this
                    }
                    $cfResponse | Add-Member ScriptMethod Dispose {
                        $this.State.ResponseDisposals++
                        if ($this.State.ThrowOnResponseDispose) {
                            throw [InvalidOperationException]::new('RESPONSE_DISPOSE_CLEANUP_FAULT')
                        }
                    }
                    return [Threading.Tasks.Task[object]]::FromResult($cfResponse)
                }
                $cfClient | Add-Member ScriptMethod Dispose {
                    $this.State.ClientDisposals++
                    if ($this.State.ThrowOnClientDispose) {
                        throw [InvalidOperationException]::new('CLIENT_DISPOSE_CLEANUP_FAULT')
                    }
                }
                return $cfClient
            }

            $cfState.CopyFault = 'ORIGINAL_BODY_COPY_SENTINEL'
            $cfState.ThrowOnSourceDispose = $true
            $cfEmitted = [Collections.Generic.List[object]]::new()
            $cfFailure = $null
            try { Save-DevDownload 'https://example.invalid/body-cleanup-fault.bin' $dlTarget | ForEach-Object { $cfEmitted.Add($_) } } catch { $cfFailure = $_ }
            Check ([bool]$cfFailure -and
                $cfFailure.Exception.Message -like '*ORIGINAL_BODY_COPY_SENTINEL*' -and
                $cfFailure.Exception.GetBaseException().Message -ceq 'ORIGINAL_BODY_COPY_SENTINEL' -and
                $cfFailure.Exception.Message -notlike '*CLEANUP_FAULT*' -and
                $cfState.ObservedTempCountDuringCopy -eq 1 -and
                $cfState.ObservedPartialBytes -eq $cfState.CopyPartialBytes.Length -and
                $cfState.SourceDisposals -eq 1 -and
                $cfState.ResponseDisposals -eq 1 -and
                $cfState.ClientDisposals -eq 1 -and
                @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $dlTarget) -Algorithm SHA256).Hash -ceq $dlUpdatedHash -and
                [IO.File]::ReadAllText($dlDecoy) -ceq 'DECOY-SIBLING-MUST-STAY-UNCHANGED' -and
                [IO.Directory]::GetFileSystemEntries($dlShadow).Length -eq 0 -and
                $cfEmitted.Count -eq 0) 'Source stream Dispose fault after partial copy failure preserves original body error, completes response/client disposal, deletes temp file, and keeps target intact'

            $cfState.ClientCalls = 0
            $cfState.ClientDisposals = 0
            $cfState.ResponseDisposals = 0
            $cfState.SourceDisposals = 0
            $cfState.ObservedTempCountDuringCopy = 0
            $cfState.ObservedPartialBytes = 0
            $cfState.CopyFault = 'ORIGINAL_BODY_COPY_CASCADE_SENTINEL'
            $cfState.ThrowOnSourceDispose = $true
            $cfState.ThrowOnResponseDispose = $true
            $cfState.ThrowOnClientDispose = $true
            $cfEmitted = [Collections.Generic.List[object]]::new()
            $cfFailure = $null
            try { Save-DevDownload 'https://example.invalid/cascade-cleanup-fault.bin' $dlTarget | ForEach-Object { $cfEmitted.Add($_) } } catch { $cfFailure = $_ }
            Check ([bool]$cfFailure -and
                $cfFailure.Exception.Message -like '*ORIGINAL_BODY_COPY_CASCADE_SENTINEL*' -and
                $cfFailure.Exception.GetBaseException().Message -ceq 'ORIGINAL_BODY_COPY_CASCADE_SENTINEL' -and
                $cfFailure.Exception.Message -notlike '*CLEANUP_FAULT*' -and
                $cfState.ObservedTempCountDuringCopy -eq 1 -and
                $cfState.ObservedPartialBytes -eq $cfState.CopyPartialBytes.Length -and
                $cfState.SourceDisposals -eq 1 -and
                $cfState.ResponseDisposals -eq 1 -and
                $cfState.ClientDisposals -eq 1 -and
                @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $dlTarget) -Algorithm SHA256).Hash -ceq $dlUpdatedHash -and
                $cfEmitted.Count -eq 0) 'Cascading source, response, and client Dispose faults still preserve original copy error and delete partial temp file'

            $cfState.ClientCalls = 0
            $cfState.ClientDisposals = 0
            $cfState.ResponseDisposals = 0
            $cfState.SourceDisposals = 0
            $cfState.ObservedTempCountDuringCopy = 0
            $cfState.ObservedPartialBytes = 0
            $cfState.HttpFault = 'ORIGINAL_HTTP_STATUS_SENTINEL'
            $cfState.CopyFault = $null
            $cfState.ThrowOnSourceDispose = $false
            $cfState.ThrowOnResponseDispose = $true
            $cfState.ThrowOnClientDispose = $true
            $cfEmitted = [Collections.Generic.List[object]]::new()
            $cfFailure = $null
            try { Save-DevDownload 'https://example.invalid/http-cleanup-fault.bin' $dlTarget | ForEach-Object { $cfEmitted.Add($_) } } catch { $cfFailure = $_ }
            Check ([bool]$cfFailure -and
                $cfFailure.Exception.Message -like '*ORIGINAL_HTTP_STATUS_SENTINEL*' -and
                $cfFailure.Exception.GetBaseException().Message -ceq 'ORIGINAL_HTTP_STATUS_SENTINEL' -and
                $cfFailure.Exception.Message -notlike '*CLEANUP_FAULT*' -and
                $cfState.SourceDisposals -eq 0 -and
                $cfState.ResponseDisposals -eq 1 -and
                $cfState.ClientDisposals -eq 1 -and
                @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $dlTarget) -Algorithm SHA256).Hash -ceq $dlUpdatedHash -and
                $cfEmitted.Count -eq 0) 'Response and client Dispose faults after HTTP status error preserve original HTTP failure and run all disposals'

            $cfCommitBytes = [Text.Encoding]::UTF8.GetBytes('COMMITTED-BEFORE-FINALLY-DISPOSE-FAULTS')
            $cfSha = [Security.Cryptography.SHA256]::Create()
            try { $cfCommitExpectedHash = ([BitConverter]::ToString($cfSha.ComputeHash($cfCommitBytes))).Replace('-', '') } finally { $cfSha.Dispose() }
            $cfCommitTarget = [IO.Path]::Combine($dlLiteralDir, 'cleanup-ok[4]`tick.bin')
            $cfState.ClientCalls = 0
            $cfState.ClientDisposals = 0
            $cfState.ResponseDisposals = 0
            $cfState.SourceDisposals = 0
            $cfState.HttpFault = $null
            $cfState.CopyFault = $null
            $cfState.CopyPartialBytes = $cfCommitBytes
            $cfState.ThrowOnSourceDispose = $true
            $cfState.ThrowOnResponseDispose = $true
            $cfState.ThrowOnClientDispose = $true
            $cfEmitted = [Collections.Generic.List[object]]::new()
            Save-DevDownload 'https://example.invalid/commit-then-dispose-fault.bin' $cfCommitTarget | ForEach-Object { $cfEmitted.Add($_) }
            Check ((Get-FileHash -LiteralPath ('FileSystem::' + $cfCommitTarget) -Algorithm SHA256).Hash -ceq $cfCommitExpectedHash -and
                $cfState.SourceDisposals -eq 1 -and
                $cfState.ResponseDisposals -eq 1 -and
                $cfState.ClientDisposals -eq 1 -and
                @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0 -and
                $cfEmitted.Count -eq 0) 'Post-commit teardown Dispose faults still run remaining disposals without leaking temp files or extra output'
        }

        # Exercise bounded per-hop HTTPS-only redirect handling through a real HttpClient
        # backed by an in-memory HttpMessageHandler response chain (PS 5.1 + PS 7, zero network).
        & {
            . ([scriptblock]::Create(@'
class DevContractFaultStream : System.IO.Stream {
    [hashtable] $State
    [byte[]] $PartialBytes
    [string] $CopyFault
    [bool] $ThrowOnDispose
    [bool] $AlreadyDisposed
    DevContractFaultStream([hashtable] $state, [byte[]] $partialBytes, [string] $copyFault, [bool] $throwOnDispose) {
        $this.State = $state
        $this.PartialBytes = $partialBytes
        $this.CopyFault = $copyFault
        $this.ThrowOnDispose = $throwOnDispose
        $this.AlreadyDisposed = $false
    }
    [bool] get_CanRead() { return $true }
    [bool] get_CanSeek() { return $false }
    [bool] get_CanWrite() { return $false }
    [long] get_Length() { return [long]$this.PartialBytes.Length }
    [long] get_Position() { return 0 }
    [void] set_Position([long] $value) { throw [System.NotSupportedException]::new() }
    [void] Flush() {}
    [long] Seek([long] $offset, [System.IO.SeekOrigin] $origin) { throw [System.NotSupportedException]::new() }
    [void] SetLength([long] $value) { throw [System.NotSupportedException]::new() }
    [void] Write([byte[]] $buffer, [int] $offset, [int] $count) { throw [System.NotSupportedException]::new() }
    [int] Read([byte[]] $buffer, [int] $offset, [int] $count) {
        if ($this.State.StreamReadPhase -eq 0) {
            $this.State.StreamReadPhase = 1
            $toCopy = [Math]::Min($count, $this.PartialBytes.Length)
            [Array]::Copy($this.PartialBytes, 0, $buffer, $offset, $toCopy)
            return $toCopy
        }
        $this.State.ObservedTempCountDuringCopy = @([System.IO.Directory]::EnumerateFiles($this.State.LiteralDir, '*.tmp')).Count
        if ($this.CopyFault) {
            throw [System.IO.IOException]::new($this.CopyFault)
        }
        return 0
    }
    [void] Dispose([bool] $disposing) {
        if ($disposing -and !$this.AlreadyDisposed) {
            $this.AlreadyDisposed = $true
            $this.State.StreamDisposals++
            if ($this.ThrowOnDispose) {
                throw [System.InvalidOperationException]::new('HANDLER_STREAM_DISPOSE_FAULT')
            }
        }
        ([System.IO.Stream]$this).Dispose($disposing)
    }
}
class DevContractTrackedRequest : System.Net.Http.HttpRequestMessage {
    [hashtable] $State
    [bool] $ThrowOnDispose
    [bool] $AlreadyDisposed
    DevContractTrackedRequest([System.Net.Http.HttpMethod] $method, [uri] $uri, [hashtable] $state, [bool] $throwOnDispose) : base($method, $uri) {
        $this.State = $state
        $this.ThrowOnDispose = $throwOnDispose
        $this.AlreadyDisposed = $false
    }
    [void] Dispose([bool] $disposing) {
        if ($disposing -and !$this.AlreadyDisposed) {
            $this.AlreadyDisposed = $true
            $this.State.RequestDisposals++
            if ($this.ThrowOnDispose) {
                throw [System.InvalidOperationException]::new('HANDLER_REQUEST_DISPOSE_FAULT')
            }
        }
        ([System.Net.Http.HttpRequestMessage]$this).Dispose($disposing)
    }
}
class DevContractTrackedResponse : System.Net.Http.HttpResponseMessage {
    [hashtable] $State
    [bool] $ThrowOnDispose
    [bool] $AlreadyDisposed
    DevContractTrackedResponse([System.Net.HttpStatusCode] $statusCode, [hashtable] $state, [bool] $throwOnDispose) : base($statusCode) {
        $this.State = $state
        $this.ThrowOnDispose = $throwOnDispose
        $this.AlreadyDisposed = $false
    }
    [void] Dispose([bool] $disposing) {
        if ($disposing -and !$this.AlreadyDisposed) {
            $this.AlreadyDisposed = $true
            $this.State.ResponseDisposals++
            ([System.Net.Http.HttpResponseMessage]$this).Dispose($disposing)
            if ($this.ThrowOnDispose) {
                throw [System.InvalidOperationException]::new('HANDLER_RESPONSE_DISPOSE_FAULT')
            }
            return
        }
        ([System.Net.Http.HttpResponseMessage]$this).Dispose($disposing)
    }
}
class DevContractRedirectHandler : System.Net.Http.HttpMessageHandler {
    [hashtable] $State
    DevContractRedirectHandler([hashtable] $state) { $this.State = $state }
    [System.Threading.Tasks.Task[System.Net.Http.HttpResponseMessage]] SendAsync([System.Net.Http.HttpRequestMessage] $request, [System.Threading.CancellationToken] $cancellationToken) {
        $index = $this.State.Requests.Count
        $this.State.Requests.Add([pscustomobject]@{ Method = $request.Method.Method; Uri = $request.RequestUri.AbsoluteUri })
        $step = & $this.State.Respond $request $index
        $resp = [DevContractTrackedResponse]::new(([System.Enum]::ToObject([System.Net.HttpStatusCode], [int]$step.StatusCode)), $this.State, [bool]$step.ThrowOnResponseDispose)
        $trackedReq = [DevContractTrackedRequest]::new($request.Method, $request.RequestUri, $this.State, [bool]$step.ThrowOnRequestDispose)
        $resp.RequestMessage = $trackedReq
        if ($step.RawLocation) {
            [void]$resp.Headers.TryAddWithoutValidation('Location', [string]$step.RawLocation)
        }
        elseif ($step.Location) {
            $resp.Headers.Location = [uri]::new([string]$step.Location, [System.UriKind]::RelativeOrAbsolute)
        }
        if ($step.FaultStream) {
            $stream = [DevContractFaultStream]::new($this.State, [byte[]]$step.Bytes, [string]$step.CopyFault, [bool]$step.ThrowOnStreamDispose)
            $resp.Content = [System.Net.Http.StreamContent]::new($stream)
        }
        else {
            $mem = if ($null -ne $step.Bytes) { [System.IO.MemoryStream]::new([byte[]]$step.Bytes) } else { [System.IO.MemoryStream]::new() }
            $resp.Content = [System.Net.Http.StreamContent]::new($mem)
        }
        $tcs = [System.Threading.Tasks.TaskCompletionSource[System.Net.Http.HttpResponseMessage]]::new()
        $tcs.SetResult([System.Net.Http.HttpResponseMessage]$resp)
        return $tcs.Task
    }
    [void] Dispose([bool] $disposing) {
        if ($disposing) {
            $this.State.HandlerDisposals++
            if ($this.State.ThrowOnHandlerDispose) {
                throw [System.InvalidOperationException]::new('HANDLER_CLIENT_DISPOSE_FAULT')
            }
        }
        ([System.Net.Http.HttpMessageHandler]$this).Dispose($disposing)
    }
}
'@))

            $rhPayload = [Text.Encoding]::UTF8.GetBytes('REDIRECT-CHAIN-VERIFIED-BYTES-12345')
            $rhSha = [Security.Cryptography.SHA256]::Create()
            try { $rhExpectedHash = ([BitConverter]::ToString($rhSha.ComputeHash($rhPayload))).Replace('-', '') } finally { $rhSha.Dispose() }
            $rhTarget = [IO.Path]::Combine($dlLiteralDir, 'redirect-chain[5]`tick.bin')
            [IO.File]::WriteAllText($rhTarget, 'PREEXISTING-REDIRECT-BASELINE')
            $rhBaselineHash = (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash

            $rhState = @{
                LiteralDir = $dlLiteralDir
                Requests = [Collections.Generic.List[object]]::new()
                ResponseDisposals = 0
                RequestDisposals = 0
                StreamDisposals = 0
                HandlerDisposals = 0
                StreamReadPhase = 0
                ObservedTempCountDuringCopy = 0
                ThrowOnHandlerDispose = $false
                Respond = $null
            }
            function Reset-RedirectHandlerState([scriptblock] $Responder, [bool] $ThrowOnHandlerDispose = $false) {
                $rhState.Requests.Clear()
                $rhState.ResponseDisposals = 0
                $rhState.RequestDisposals = 0
                $rhState.StreamDisposals = 0
                $rhState.HandlerDisposals = 0
                $rhState.StreamReadPhase = 0
                $rhState.ObservedTempCountDuringCopy = 0
                $rhState.ThrowOnHandlerDispose = $ThrowOnHandlerDispose
                $rhState.Respond = $Responder
            }
            function New-DevHttpClient {
                return [Net.Http.HttpClient]::new([DevContractRedirectHandler]::new($rhState), $true)
            }

            # 1. Direct HTTPS -> HTTP downgrade must fail on hop 0 with ZERO 2nd request.
            Reset-RedirectHandlerState {
                param($req, $idx)
                if ($idx -eq 0) { return @{ StatusCode = 302; Location = 'http://downgrade.invalid/plain.zip' } }
                return @{ StatusCode = 200; Bytes = $rhPayload }
            }
            Reject 'Direct HTTPS-to-HTTP 302 is rejected before issuing a 2nd request' '*absolute HTTPS*' {
                Save-DevDownload 'https://example.invalid/direct-downgrade.zip' $rhTarget
            }
            Check ($rhState.Requests.Count -eq 1 -and
                $rhState.Requests[0].Method -ceq 'GET' -and
                $rhState.Requests[0].Uri -ceq 'https://example.invalid/direct-downgrade.zip' -and
                $rhState.ResponseDisposals -eq 1 -and
                $rhState.RequestDisposals -eq 1 -and
                $rhState.HandlerDisposals -eq 1 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash -ceq $rhBaselineHash -and
                @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0) 'Direct HTTPS-to-HTTP redirect stops after 1 request, disposes all handles, and leaves target intact'

            # 2. HTTPS -> HTTP -> HTTPS chain must fail on the first insecure hop with ZERO request to HTTP or final HTTPS.
            Reset-RedirectHandlerState {
                param($req, $idx)
                if ($idx -eq 0) { return @{ StatusCode = 302; Location = 'http://insecure-hop.invalid/step1' } }
                if ($idx -eq 1) { return @{ StatusCode = 302; Location = 'https://cdn.example.invalid/final.zip' } }
                return @{ StatusCode = 200; Bytes = $rhPayload }
            }
            Reject 'HTTPS-to-HTTP-to-HTTPS redirect chain is rejected on the first insecure hop' '*absolute HTTPS*' {
                Save-DevDownload 'https://example.invalid/chain-downgrade.zip' $rhTarget
            }
            Check ($rhState.Requests.Count -eq 1 -and
                $rhState.Requests[0].Uri -ceq 'https://example.invalid/chain-downgrade.zip' -and
                $rhState.ResponseDisposals -eq 1 -and
                $rhState.RequestDisposals -eq 1 -and
                $rhState.HandlerDisposals -eq 1 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash -ceq $rhBaselineHash -and
                @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0) 'HTTPS-to-HTTP-to-HTTPS chain sends zero plaintext or downstream requests and cleans up handles'

            # 3. Non-HTTPS schemes (ftp, file) and hostless protocol-relative Location reject with zero 2nd request.
            foreach ($badLoc in @('ftp://example.invalid/a.zip', 'file:///C:/Windows/win.ini', '//')) {
                Reset-RedirectHandlerState {
                    param($req, $idx)
                    return @{ StatusCode = 302; Location = $badLoc }
                }
                Reject "Insecure or hostless redirect Location is rejected before 2nd request: $badLoc" '*absolute HTTPS*' {
                    Save-DevDownload 'https://example.invalid/bad-scheme.zip' $rhTarget
                }
                Check ($rhState.Requests.Count -eq 1 -and $rhState.ResponseDisposals -eq 1 -and
                    $rhState.RequestDisposals -eq 1 -and $rhState.HandlerDisposals -eq 1) "Bad redirect Location '$badLoc' sends 1 request and disposes handles"
            }

            # 4. Valid multi-hop HTTPS + relative redirect chain across 301/302/303/307/308/300.
            $validChain = @(
                @{ StatusCode = 301; Location = '/v2/stage/start.zip' },
                @{ StatusCode = 302; Location = 'sub/next.zip' },
                @{ StatusCode = 303; Location = '../sibling/step.zip' },
                @{ StatusCode = 307; Location = '?mirror=2' },
                @{ StatusCode = 308; Location = '//cdn.example.invalid/releases/pkg.zip' },
                @{ StatusCode = 300; Location = 'https://downloads.example.invalid/final/sdk.zip' },
                @{ StatusCode = 200; Bytes = $rhPayload }
            )
            Reset-RedirectHandlerState { param($req, $idx); return $validChain[$idx] }
            $rhEmitted = [Collections.Generic.List[object]]::new()
            Save-DevDownload 'https://example.invalid/a/b/init.zip' $rhTarget | ForEach-Object { $rhEmitted.Add($_) }
            $expectedUris = @(
                'https://example.invalid/a/b/init.zip',
                'https://example.invalid/v2/stage/start.zip',
                'https://example.invalid/v2/stage/sub/next.zip',
                'https://example.invalid/v2/stage/sibling/step.zip',
                'https://example.invalid/v2/stage/sibling/step.zip?mirror=2',
                'https://cdn.example.invalid/releases/pkg.zip',
                'https://downloads.example.invalid/final/sdk.zip'
            )
            $actualUris = @($rhState.Requests | ForEach-Object { $_.Uri })
            $allGet = @($rhState.Requests | Where-Object { $_.Method -cne 'GET' }).Count -eq 0
            Check ($actualUris.Count -eq $expectedUris.Count -and
                (($actualUris -join '|') -ceq ($expectedUris -join '|')) -and
                $allGet -and
                $rhState.ResponseDisposals -eq 7 -and
                $rhState.RequestDisposals -eq 7 -and
                $rhState.HandlerDisposals -eq 1 -and
                $rhEmitted.Count -eq 0 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash -ceq $rhExpectedHash -and
                [IO.File]::ReadAllText($dlDecoy) -ceq 'DECOY-SIBLING-MUST-STAY-UNCHANGED' -and
                [IO.Directory]::GetFileSystemEntries($dlShadow).Length -eq 0 -and
                @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0) 'Valid multi-hop HTTPS and relative redirects follow exact GET chain, write payload, and dispose every intermediate and final response/request'

            # 5. Default 50-hop boundary succeeds; 51st redirect / 2-hop loop rejects without a 52nd request.
            $rhLimitPayload = [Text.Encoding]::UTF8.GetBytes('FIFTY-HOPS-SUCCESS-PAYLOAD')
            $rhSha2 = [Security.Cryptography.SHA256]::Create()
            try { $rhLimitHash = ([BitConverter]::ToString($rhSha2.ComputeHash($rhLimitPayload))).Replace('-', '') } finally { $rhSha2.Dispose() }
            Reset-RedirectHandlerState {
                param($req, $idx)
                if ($idx -lt 50) { return @{ StatusCode = 302; Location = "https://example.invalid/hop/$($idx + 1)" } }
                return @{ StatusCode = 200; Bytes = $rhLimitPayload }
            }
            Save-DevDownload 'https://example.invalid/hop/0' $rhTarget
            Check ($rhState.Requests.Count -eq 51 -and
                $rhState.ResponseDisposals -eq 51 -and
                $rhState.RequestDisposals -eq 51 -and
                $rhState.HandlerDisposals -eq 1 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash -ceq $rhLimitHash) 'Exactly 50 HTTPS redirects succeed and dispose all 51 responses and requests'

            Reset-RedirectHandlerState {
                param($req, $idx)
                $next = if (($idx % 2) -eq 0) { 'https://example.invalid/loop-b' } else { 'https://example.invalid/loop-a' }
                return @{ StatusCode = 302; Location = $next }
            }
            Reject 'Redirect loop is bounded at 50 hops without issuing a 52nd request' '*redirection*' {
                Save-DevDownload 'https://example.invalid/loop-a' $rhTarget
            }
            Check ($rhState.Requests.Count -eq 51 -and
                $rhState.ResponseDisposals -eq 51 -and
                $rhState.RequestDisposals -eq 51 -and
                $rhState.HandlerDisposals -eq 1 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash -ceq $rhLimitHash -and
                @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0) 'Redirect loop stops at 50 hops, disposes all 51 responses/requests, and preserves target'

            # 6. Missing Location, malformed Location, and non-redirect 304 preserve HTTP status error semantics with 1 request.
            foreach ($statusCase in @(
                @{ Label = '302 without Location'; Status = 302; RawLocation = $null; Pattern = '*302*' },
                @{ Label = '300 without Location'; Status = 300; RawLocation = $null; Pattern = '*300*' },
                @{ Label = '302 with malformed Location'; Status = 302; RawLocation = 'http://[bad'; Pattern = '*302*' },
                @{ Label = '304 NotModified'; Status = 304; RawLocation = 'https://example.invalid/ignored'; Pattern = '*304*' }
            )) {
                Reset-RedirectHandlerState {
                    param($req, $idx)
                    return @{ StatusCode = $statusCase.Status; RawLocation = $statusCase.RawLocation }
                }
                Reject "Non-followed redirect/status preserves HTTP error: $($statusCase.Label)" $statusCase.Pattern {
                    Save-DevDownload 'https://example.invalid/status-check.zip' $rhTarget
                }
                Check ($rhState.Requests.Count -eq 1 -and
                    $rhState.ResponseDisposals -eq 1 -and
                    $rhState.RequestDisposals -eq 1 -and
                    $rhState.HandlerDisposals -eq 1 -and
                    (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash -ceq $rhLimitHash -and
                    @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0) "Status case '$($statusCase.Label)' sends 1 request, disposes handles, and preserves target"
            }

            # 7. Cleanup faults across intermediate + final hops preserve original body, HTTP, and insecure-hop errors.
            Reset-RedirectHandlerState {
                param($req, $idx)
                if ($idx -eq 0) {
                    return @{ StatusCode = 302; Location = 'https://cdn.example.invalid/body-fault.bin'; ThrowOnResponseDispose = $true; ThrowOnRequestDispose = $true }
                }
                return @{
                    StatusCode = 200
                    FaultStream = $true
                    Bytes = [Text.Encoding]::UTF8.GetBytes('PARTIAL-REDIRECT-BODY-BYTES')
                    CopyFault = 'ORIGINAL_REDIRECT_BODY_SENTINEL'
                    ThrowOnStreamDispose = $true
                    ThrowOnResponseDispose = $true
                    ThrowOnRequestDispose = $true
                }
            } $true
            $rhBodyErr = $null
            $rhBodyOut = [Collections.Generic.List[object]]::new()
            try { Save-DevDownload 'https://example.invalid/redirect-body-fault.zip' $rhTarget | ForEach-Object { $rhBodyOut.Add($_) } } catch { $rhBodyErr = $_ }
            Check ([bool]$rhBodyErr -and
                $rhBodyErr.Exception.Message -like '*ORIGINAL_REDIRECT_BODY_SENTINEL*' -and
                $rhBodyErr.Exception.GetBaseException().Message -ceq 'ORIGINAL_REDIRECT_BODY_SENTINEL' -and
                $rhBodyErr.Exception.Message -notlike '*DISPOSE_FAULT*' -and
                $rhState.Requests.Count -eq 2 -and
                $rhState.ObservedTempCountDuringCopy -eq 1 -and
                $rhState.StreamDisposals -eq 1 -and
                $rhState.ResponseDisposals -eq 2 -and
                $rhState.RequestDisposals -eq 2 -and
                $rhState.HandlerDisposals -eq 1 -and
                @([IO.Directory]::EnumerateFiles($dlLiteralDir, '*.tmp')).Count -eq 0 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash -ceq $rhLimitHash -and
                $rhBodyOut.Count -eq 0) 'Intermediate and final Dispose faults across a redirect chain preserve original body copy error, attempt all disposals, delete temp file, and keep target intact'

            Reset-RedirectHandlerState {
                param($req, $idx)
                if ($idx -eq 0) {
                    return @{ StatusCode = 302; Location = 'https://cdn.example.invalid/missing.bin'; ThrowOnResponseDispose = $true; ThrowOnRequestDispose = $true }
                }
                return @{ StatusCode = 404; ThrowOnResponseDispose = $true; ThrowOnRequestDispose = $true }
            } $true
            $rhHttpErr = $null
            try { Save-DevDownload 'https://example.invalid/redirect-404-fault.zip' $rhTarget | Out-Null } catch { $rhHttpErr = $_ }
            Check ([bool]$rhHttpErr -and
                $rhHttpErr.Exception.Message -like '*404*' -and
                $rhHttpErr.Exception.Message -notlike '*DISPOSE_FAULT*' -and
                $rhState.Requests.Count -eq 2 -and
                $rhState.ResponseDisposals -eq 2 -and
                $rhState.RequestDisposals -eq 2 -and
                $rhState.HandlerDisposals -eq 1 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash -ceq $rhLimitHash) 'Redirect chain ending in HTTP 404 with cascading Dispose faults preserves original HTTP status error and disposes every hop'

            Reset-RedirectHandlerState {
                param($req, $idx)
                return @{ StatusCode = 302; Location = 'http://downgrade-fault.invalid/plain.bin'; ThrowOnResponseDispose = $true; ThrowOnRequestDispose = $true }
            } $true
            $rhDownErr = $null
            try { Save-DevDownload 'https://example.invalid/downgrade-dispose-fault.zip' $rhTarget | Out-Null } catch { $rhDownErr = $_ }
            Check ([bool]$rhDownErr -and
                $rhDownErr.Exception.Message -like '*absolute HTTPS*' -and
                $rhDownErr.Exception.Message -notlike '*DISPOSE_FAULT*' -and
                $rhState.Requests.Count -eq 1 -and
                $rhState.ResponseDisposals -eq 1 -and
                $rhState.RequestDisposals -eq 1 -and
                $rhState.HandlerDisposals -eq 1 -and
                (Get-FileHash -LiteralPath ('FileSystem::' + $rhTarget) -Algorithm SHA256).Hash -ceq $rhLimitHash) 'Insecure redirect hop with cascading Dispose faults preserves HTTPS error with zero 2nd request and runs all disposals'
        }
    }
    finally {
        if ($dlShadowCreated) { Remove-PSDrive -Name C -Scope Local -Force }
        Set-Location -LiteralPath $dlOldLocation.Path
    }
}

# Fake tool commands exercise discovery/selection without starting MSBuild or setup.
& {
    $toolRoot = Join-Path $EvidenceRoot 'msbuild-version'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $toolRoot) -Force
    $fakeInstallation = Join-Path $toolRoot 'BuildTools'
    $vswhereStub = Join-Path $toolRoot 'vswhere.ps1'
    $msbuildStub = Join-Path $toolRoot 'msbuild.ps1'
    [IO.File]::WriteAllText($vswhereStub, @'
param([switch] $all, [string] $products, [string] $version, [string] $format)
if ($version -ne '[18.0,19.0)') { throw 'Discovery must retain the Visual Studio 2026 range for in-place component updates.' }
$global:LASTEXITCODE = 0
ConvertTo-Json -InputObject @($fixtureInstances) -Depth 3
'@)
    function Invoke-DevNativeCapture {
        param($Executable, $Arguments, $WorkingDirectory)
        $previous = Get-Variable LASTEXITCODE -Scope Global -ValueOnly -ErrorAction Ignore
        try {
            $stdout = if ($Executable -eq $vswhereStub) {
                & $Executable -all -products '*' -version '[18.0,19.0)' -format json
            } else { & $Executable @Arguments }
            return [pscustomobject]@{ ExitCode = 0; Stdout = $stdout -join "`n"; Stderr = 'benign native discovery diagnostic' }
        } finally { $global:LASTEXITCODE = $previous }
    }
    [IO.File]::WriteAllText($msbuildStub, @'
$query = @($args | Where-Object { $_ -like '/getProperty:*' })
if ($query.Count -ne 1 -or $query[0] -cne '/getProperty:MSBuildVersion,PlatformToolset,VCToolsInstallDir,VCTargetsPath,WindowsSdkDir,WindowsTargetPlatformVersion,VCToolArchitecture') {
    throw 'Discovery must query the actual MSBuild compiler host together with its toolset and SDK.'
}
$selectedQueries.Add($query[0])
$global:LASTEXITCODE = 0
$properties = @{ MSBuildVersion = $fixtureVersion; PlatformToolset = 'v145'; VCToolArchitecture = $fixtureToolArchitecture;
    VCToolsInstallDir = $fakeInstallation + '\VC\'; VCTargetsPath = $fakeInstallation + '\Targets\';
    WindowsSdkDir = $fakeInstallation + '\SDK\'; WindowsTargetPlatformVersion = '10.0.26100.0' }
if ($omitToolArchitecture) { $properties.Remove('VCToolArchitecture') }
@{ Properties = $properties } | ConvertTo-Json
'@)
    function Join-Path {
        param($Path, $ChildPath)
        if ($ChildPath -eq 'Microsoft Visual Studio/Installer/vswhere.exe') { return $vswhereStub }
        if ($ChildPath -in @('MSBuild/Current/Bin/MSBuild.exe', 'MSBuild/Current/Bin/arm64/MSBuild.exe')) { return $msbuildStub }
        Microsoft.PowerShell.Management\Join-Path $Path $ChildPath
    }
    function Test-Path {
        param($LiteralPath, $PathType)
        $LiteralPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LiteralPath)
        if ($LiteralPath.StartsWith($fakeInstallation, [StringComparison]::OrdinalIgnoreCase)) {
            if ($LiteralPath.Replace('\', '/') -match '/bin/Host(arm64|x64|x86)/([^/]+)/cl\.exe$') {
                $requestedCompilers.Add("$($Matches[1])/$($Matches[2])")
                return $Matches[1] -in $compilerHosts
            }
            return $true
        }
        Microsoft.PowerShell.Management\Test-Path -LiteralPath ('FileSystem::' + $LiteralPath) -PathType Leaf
    }
    $fixtureToolArchitecture = 'Native64Bit'
    $omitToolArchitecture = $false
    $compilerHosts = @('arm64', 'x64', 'x86')
    $selectedQueries = [Collections.Generic.List[string]]::new()
    $requestedCompilers = [Collections.Generic.List[string]]::new()
    foreach ($fixtureVersion in @('17.14.0', '18.0.0', '18.12.2')) {
        $fixtureInstances = @([pscustomobject]@{ isComplete = $true; isRebootRequired = $false;
            installationVersion = $fixtureVersion; installationPath = $fakeInstallation;
            productId = 'Microsoft.VisualStudio.Product.BuildTools' })
        $selected = Find-DevMSBuild $repo x64 x64
        Check (($null -ne $selected) -eq ([version]$fixtureVersion -ge [version]'18.0.0')) "SDK 10 MSBuild boundary: $fixtureVersion"
    }
    Check ($selectedQueries.Count -eq 3) 'Discovery includes the actual compiler-host property in every version query'
    foreach ($case in @(
        @{ Name = 'ARM64 native compiler'; Host = 'ARM64'; Actual = 'NativeARM64'; Available = @('arm64'); Compiler = 'arm64'; Found = $true },
        @{ Name = 'ARM64 host selects x64 compiler'; Host = 'ARM64'; Actual = 'Native64Bit'; Available = @('x64'); Compiler = 'x64'; Found = $true },
        @{ Name = 'ARM64 host selects x86 compiler'; Host = 'ARM64'; Actual = 'Native32Bit'; Available = @('x86'); Compiler = 'x86'; Found = $true },
        @{ Name = 'x64 host selects x86 compiler'; Host = 'x64'; Actual = 'Native32Bit'; Available = @('x86'); Compiler = 'x86'; Found = $true },
        @{ Name = 'x64 native compiler'; Host = 'x64'; Actual = 'Native64Bit'; Available = @('x64'); Compiler = 'x64'; Found = $true },
        @{ Name = 'ARM64 compiler cannot fill missing selected x64'; Host = 'ARM64'; Actual = 'Native64Bit'; Available = @('arm64'); Compiler = 'x64'; Found = $false },
        @{ Name = 'x64 compiler cannot fill missing selected x86'; Host = 'x64'; Actual = 'Native32Bit'; Available = @('x64'); Compiler = 'x86'; Found = $false },
        @{ Name = 'unknown compiler host'; Host = 'ARM64'; Actual = 'Unknown'; Available = @('arm64', 'x64', 'x86'); Found = $false },
        @{ Name = 'empty compiler host'; Host = 'x64'; Actual = ''; Available = @('arm64', 'x64', 'x86'); Found = $false },
        @{ Name = 'missing compiler host'; Host = 'ARM64'; Omit = $true; Available = @('arm64', 'x64', 'x86'); Found = $false }
    )) {
        $fixtureToolArchitecture = $case.Actual
        $omitToolArchitecture = $case.Omit
        $compilerHosts = $case.Available
        $selectedQueries.Clear()
        $requestedCompilers.Clear()
        $selected = Find-DevMSBuild $repo x64 $case.Host
        Check ($selectedQueries.Count -eq 1 -and (($null -ne $selected) -eq $case.Found)) "Discovery uses the evaluated compiler host: $($case.Name)"
        $expected = if ($case.Compiler) { "$($case.Compiler)/x64" } else { '' }
        Check (($requestedCompilers -join ',') -ceq $expected) "Discovery never substitutes an OS-host compiler: $($case.Name)"
    }
    $fixtureInstances[0].installationVersion = '18.0.0'
    Check (@(Get-DevVSInstances)[0].installationVersion -eq '18.0.0') 'Discovery retains compatible Build Tools for component installation'
    $community = [pscustomobject]@{ isComplete = $true; isRebootRequired = $false;
        installationVersion = '18.0.0'; installationPath = $fakeInstallation;
        productId = 'Microsoft.VisualStudio.Product.Community' }
    $fixtureInstances = @($community, $fixtureInstances[0])
    $fixtureToolArchitecture = 'Native64Bit'
    $omitToolArchitecture = $false
    $compilerHosts = @('x64')
    Check (@(Get-DevVSInstances).Count -eq 2) 'Real vswhere array shape enumerates separate IDE and Build Tools records in PS5.1'
    Check ($null -ne (Find-DevMSBuild $repo x64 x64)) 'Multiple complete installations remain discoverable with benign stderr'
    function Save-DevDownload { param($Uri, $Path) }
    function Get-AuthenticodeSignature {
        param($LiteralPath)
        [pscustomobject]@{ Status = 'Valid'; SignerCertificate = [pscustomobject]@{ Subject = 'O=Microsoft Corporation' } }
    }
    $setupCalls = [Collections.Generic.List[object]]::new()
    function Invoke-DevElevatedProcess { param($Executable, $Arguments); $setupCalls.Add($Arguments) }
    Install-DevBuildTools $toolRoot x64
    Check ($setupCalls.Count -eq 1 -and $setupCalls[0][0] -eq 'modify' -and
        $setupCalls[0][2] -eq $fakeInstallation) 'Compatible Build Tools are augmented in place without a separate engine update'
    $fixtureInstances[1].isRebootRequired = $true
    Reject 'Reboot requirement survives multi-instance JSON discovery' '*requires a Windows restart*' { Install-DevBuildTools $toolRoot x64 }

    # Exercise only the installer discovery command, with the inert tools above.
    $installer = Join-Path $repo 'scripts/Build-OfflineInstaller.ps1'
    $ast = [Management.Automation.Language.Parser]::ParseFile($installer, [ref]$null, [ref]$null)
    $call = $ast.Find({ param($node) $node -is [Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -eq 'Find-DevMSBuild' }, $true)
    $discover = [scriptblock]::Create($call.Extent.Text)
    $fixtureInstances = @($fixtureInstances[1])
    $hostPlatform = 'x64'
    $arch = 'x86'
    [switch]$Preview = $false
    $selectedQueries.Clear()
    $requestedCompilers.Clear()
    Check ($null -eq (Find-DevMSBuild $repo $arch $hostPlatform) -and $null -eq (& $discover) -and
        !$selectedQueries.Count) 'Run-Dev and signed installer builds skip an instance pending restart'
    $Preview = $true
    $fixtureInstances[0].isComplete = $false
    Check ($null -eq (& $discover) -and !$selectedQueries.Count) 'Preview discovery still skips incomplete instances'
    $fixtureInstances[0].isComplete = $true
    foreach ($arch in 'x86', 'x64', 'ARM64') {
        Check ($null -ne (& $discover)) "Preview can use verified $arch tools pending restart"
    }
    Check ($selectedQueries.Count -eq 3 -and ($requestedCompilers -join ',') -ceq 'x64/x86,x64/x64,x64/arm64') 'Preview probes each target on the selected compiler host after a restart request'
    $compilerHosts = @('arm64')
    Check ($null -eq (& $discover) -and $selectedQueries.Count -eq 4) 'Preview rejects missing cross-compilers even after a restart request'
}

# Drive the actual preflight entry point against inert VS/MSBuild commands.
# Validate the compiler host selected by MSBuild, including on ARM64 systems
# with no Hostx64 tools. Available tools from another host cannot fill a gap.
& {
    $preflightRoot = Join-Path $EvidenceRoot 'preflight'
    $preflightScripts = Join-Path $preflightRoot 'scripts'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $preflightScripts) -Force
    Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'scripts/Initialize-BuildTools.ps1')) -Destination ('FileSystem::' + $preflightScripts)
    # Import the real shared resolver; override only host discovery at this
    # inert boundary so the two entry points cannot drift behind copied logic.
    $sharedTools = (Join-Path $repo 'scripts/DevBuildTools.ps1').Replace("'", "''")
    $captureShim = @'
function Get-DevHostPlatform { $fixtureHost }
function Get-DevVSInstances {
    if ($preflightTypedInstances) { return @($preflightTypedInstances) }
    & $actualVSDiscovery
}
function Invoke-DevNativeCapture {
    param($Executable, $Arguments, $WorkingDirectory)
    $previous = Get-Variable LASTEXITCODE -Scope Global -ValueOnly -ErrorAction Ignore
    try {
        $stdout = if ($Executable -eq $vswhereStub) {
            & $Executable -all -products '*' -version '[18.0,19.0)' -format json
        } else { & $Executable @Arguments }
        [pscustomobject]@{ ExitCode = 0; Stdout = $stdout -join "`n"; Stderr = 'benign preflight diagnostic' }
    } finally { $global:LASTEXITCODE = $previous }
}
function Invoke-DevElevatedProcess {
    param($Executable, $Arguments, [switch] $AllowRebootRequired, [string] $RestartScript)
    $installerCalls.Add($Arguments)
    & $actualElevated $Executable $Arguments -AllowRebootRequired:$AllowRebootRequired -RestartScript $RestartScript
}
function Start-Process {
    param($FilePath, $ArgumentList, $Verb, $WindowStyle, [switch] $Wait, [switch] $PassThru)
    Check ($Verb -ceq 'RunAs' -and $WindowStyle -ceq 'Hidden' -and $Wait -and $PassThru) 'Preflight uses the real shared elevation policy at an inert process boundary'
    $preflightState.Installed = $fixturePostInstallAvailable
    $process = [pscustomobject]@{ ExitCode = $fixtureSetupExitCode }
    $process | Add-Member ScriptMethod Dispose { $preflightState.Disposals++ }
    return $process
}
'@
    [IO.File]::WriteAllText((Join-Path $preflightScripts 'DevBuildTools.ps1'),
        (". '$sharedTools'`r`n" + '$actualElevated = (Get-Item Function:\Invoke-DevElevatedProcess).ScriptBlock' + "`r`n" +
            '$actualVSDiscovery = (Get-Item Function:\Get-DevVSInstances).ScriptBlock' + "`r`n" + $captureShim))
    $fakeInstallation = Join-Path $preflightRoot 'BuildTools'
    $vswhereStub = Join-Path $preflightRoot 'vswhere.ps1'
    $nativeMSBuildStub = Join-Path $preflightRoot 'native-msbuild.ps1'
    $fallbackMSBuildStub = Join-Path $preflightRoot 'fallback-msbuild.ps1'
    [IO.File]::WriteAllText($vswhereStub, @'
param([switch] $all, [string] $products, [string] $version, [string] $format)
if ($version -ne '[18.0,19.0)' -or $format -ne 'json') { throw 'Unexpected Visual Studio discovery.' }
$global:LASTEXITCODE = 0
if ($preflightInstances) { ConvertTo-Json -InputObject @($preflightInstances) }
else { ConvertTo-Json -InputObject @(@{ installationPath = $fakeInstallation; installationVersion = '18.12.0'; productId = $fixtureProduct; isComplete = $true; isRebootRequired = $fixtureReboot }) }
'@)
    $msbuildStub = @'
$selectedMSBuild.Add('HOST')
$query = @($args | Where-Object { $_ -like '/getProperty:*' })
if ($query.Count -ne 1 -or $query[0] -cne '/getProperty:PlatformToolset,VCToolsInstallDir,VCTargetsPath,VCToolsVersion,VCToolArchitecture') {
    throw 'Preflight must query the actual MSBuild compiler host together with the selected native toolset.'
}
$selectedQueries.Add($query[0])
$global:LASTEXITCODE = 0
$properties = @{ PlatformToolset = 'v145'; VCToolsVersion = '14.52'; VCToolArchitecture = $fixtureToolArchitecture;
    VCToolsInstallDir = $fakeInstallation + '\VC\'; VCTargetsPath = $fakeInstallation + '\Targets\' }
if ($omitToolArchitecture) { $properties.Remove('VCToolArchitecture') }
@{ Properties = $properties } | ConvertTo-Json
'@
    [IO.File]::WriteAllText($nativeMSBuildStub, $msbuildStub.Replace('HOST', 'arm64'))
    [IO.File]::WriteAllText($fallbackMSBuildStub, $msbuildStub.Replace('HOST', 'fallback'))
    function Join-Path {
        param($Path, $ChildPath)
        switch ($ChildPath.Replace('\', '/')) {
            'Microsoft Visual Studio/Installer/vswhere.exe' { return $vswhereStub }
            'MSBuild/Current/Bin/arm64/MSBuild.exe' { return $nativeMSBuildStub }
            'MSBuild/Current/Bin/MSBuild.exe' { return $fallbackMSBuildStub }
        }
        Microsoft.PowerShell.Management\Join-Path $Path $ChildPath
    }
    function Test-Path {
        param($LiteralPath, $PathType)
        $LiteralPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LiteralPath)
        if ($LiteralPath -eq $nativeMSBuildStub) { return $hasNativeMSBuild }
        if ($LiteralPath.StartsWith($fakeInstallation, [StringComparison]::OrdinalIgnoreCase)) {
            if ($LiteralPath.Replace('\', '/') -match '/bin/Host(arm64|x64|x86)/([^/]+)/cl\.exe$') {
                $hostName = $Matches[1]
                $target = $Matches[2]
                $requestedCompilers.Add("$hostName/$target")
                $exists = switch ($hostName) {
                    'arm64' { $target -in $nativeCompilers }
                    'x64' { $target -in $fallbackCompilers }
                    'x86' { $target -in $x86Compilers }
                }
                if ($exists) { $null = $selectedCompilers.Add("$hostName/$target") }
                return $exists
            }
            if ($missingUwp -and !$preflightState.Installed -and $LiteralPath.Replace('\', '/').EndsWith('/uwp/vccorlib.lib')) { return $false }
            return $true
        }
        Microsoft.PowerShell.Management\Test-Path -LiteralPath ('FileSystem::' + $LiteralPath) -PathType Leaf
    }
    $preflightInstances = $null
    $preflightTypedInstances = $null
    $fixtureSetupExitCode = 0
    $fixturePostInstallAvailable = $true
    foreach ($case in @(
        @{ Name = 'ARM64 native tools'; Host = 'ARM64'; ToolArchitecture = 'NativeARM64'; NativeMSBuild = $true; Native = @('x86', 'x64', 'arm64'); Fallback = @(); MSBuild = 'arm64'; CompilerHost = 'arm64' },
        @{ Name = 'ARM64 fallback MSBuild'; Host = 'ARM64'; ToolArchitecture = 'NativeARM64'; NativeMSBuild = $false; Native = @('x86', 'x64', 'arm64'); Fallback = @(); MSBuild = 'fallback'; CompilerHost = 'arm64' },
        @{ Name = 'ARM64 MSBuild selects x64 tools'; Host = 'ARM64'; ToolArchitecture = 'Native64Bit'; NativeMSBuild = $true; Native = @('x86', 'x64', 'arm64'); Fallback = @('x86', 'x64', 'arm64'); MSBuild = 'arm64'; CompilerHost = 'x64' },
        @{ Name = 'ARM64 mixed compilers'; Host = 'ARM64'; ToolArchitecture = 'NativeARM64'; NativeMSBuild = $true; Native = @('x86', 'arm64'); Fallback = @('x64'); MSBuild = 'arm64'; CompilerHost = 'arm64'; Error = $true },
        @{ Name = 'x64 retains existing tools'; Host = 'x64'; ToolArchitecture = 'Native64Bit'; NativeMSBuild = $true; Native = @('x86', 'x64', 'arm64'); Fallback = @('x86', 'x64', 'arm64'); MSBuild = 'fallback'; CompilerHost = 'x64' },
        @{ Name = 'MSBuild selects x86 tools'; Host = 'ARM64'; ToolArchitecture = 'Native32Bit'; NativeMSBuild = $true; Native = @(); Fallback = @('x86', 'x64', 'arm64'); X86 = @('x86', 'x64', 'arm64'); MSBuild = 'arm64'; CompilerHost = 'x86' },
        @{ Name = 'ARM64 missing compiler'; Host = 'ARM64'; ToolArchitecture = 'NativeARM64'; NativeMSBuild = $true; Native = @('x86', 'arm64'); Fallback = @(); MSBuild = 'arm64'; CompilerHost = 'arm64'; Error = $true },
        @{ Name = 'ARM64 missing UWP library'; Host = 'ARM64'; ToolArchitecture = 'NativeARM64'; NativeMSBuild = $true; Native = @('x86', 'x64', 'arm64'); Fallback = @(); MissingUwp = $true; MSBuild = 'arm64'; CompilerHost = 'arm64'; Error = $true },
        @{ Name = 'unknown MSBuild compiler host'; Host = 'ARM64'; ToolArchitecture = 'Unknown'; NativeMSBuild = $true; Native = @('x86', 'x64', 'arm64'); Fallback = @('x86', 'x64', 'arm64'); X86 = @('x86', 'x64', 'arm64'); MSBuild = 'arm64'; Error = $true },
        @{ Name = 'empty MSBuild compiler host'; Host = 'ARM64'; ToolArchitecture = ''; NativeMSBuild = $true; Native = @('x86', 'x64', 'arm64'); Fallback = @('x86', 'x64', 'arm64'); X86 = @('x86', 'x64', 'arm64'); MSBuild = 'arm64'; Error = $true },
        @{ Name = 'missing MSBuild compiler host'; Host = 'ARM64'; OmitToolArchitecture = $true; NativeMSBuild = $true; Native = @('x86', 'x64', 'arm64'); Fallback = @('x86', 'x64', 'arm64'); X86 = @('x86', 'x64', 'arm64'); MSBuild = 'arm64'; Error = $true }
    )) {
        $preflightState = @{ Installed = $false }
        $fixtureProduct = 'Microsoft.VisualStudio.Product.Community'
        $fixtureReboot = $false
        $fixtureHost = $case.Host
        $fixtureToolArchitecture = $case.ToolArchitecture
        $omitToolArchitecture = $case.OmitToolArchitecture
        $hasNativeMSBuild = $case.NativeMSBuild
        $nativeCompilers = $case.Native
        $fallbackCompilers = $case.Fallback
        $x86Compilers = $case.X86
        $missingUwp = $case.MissingUwp
        $selectedMSBuild = [Collections.Generic.List[string]]::new()
        $selectedQueries = [Collections.Generic.List[string]]::new()
        $requestedCompilers = [Collections.Generic.List[string]]::new()
        $selectedCompilers = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $failure = $null
        try { & (Join-Path $preflightScripts 'Initialize-BuildTools.ps1') | Out-Null } catch { $failure = $_ }
        Check ($selectedMSBuild.Count -eq 3 -and $selectedQueries.Count -eq 3 -and
            @($selectedMSBuild | Where-Object { $_ -ne $case.MSBuild }).Count -eq 0) "Preflight queries the selected MSBuild compiler host: $($case.Name)"
        $expectedCompilers = if ($case.CompilerHost) { @('x86', 'x64', 'arm64' | ForEach-Object { "$($case.CompilerHost)/$_" }) } else { @() }
        Check (($requestedCompilers -join ',') -ceq ($expectedCompilers -join ',')) "Preflight validates only the selected compiler host: $($case.Name)"
        if ($case.Error) {
            Check ($failure -and $failure.Exception.Message -like 'Install the latest x86, x64 and ARM64 C++ tools*') "Preflight rejects $($case.Name)"
        } else {
            Check (!$failure -and $selectedCompilers.SetEquals([string[]]$expectedCompilers)) "Preflight selects $($case.Name) ($failure)"
        }
    }
    $fixtureHost = 'ARM64'
    $fixtureToolArchitecture = 'NativeARM64'
    $omitToolArchitecture = $false
    $hasNativeMSBuild = $true
    $nativeCompilers = @('x86', 'x64', 'arm64')
    foreach ($case in @(
        @{ Name = 'higher incomplete and malformed versions'; Others = @(
            @{ installationVersion = '18.99.0'; isComplete = $false; installDate = '2030-01-01T00:00:00Z' },
            @{ installationVersion = 'broken-version'; isComplete = $true; installDate = 'invalid-date' },
            @{ isComplete = $true }) },
        @{ Name = 'complete wins over newer incomplete'; Others = @(
            @{ installationVersion = '18.99.0'; isComplete = $false; installDate = '2030-01-01T00:00:00Z' }) },
        @{ Name = 'valid version wins over malformed complete'; Others = @(
            @{ installationVersion = 'not-a-version'; isComplete = $true; installDate = '2030-01-01T00:00:00Z' }) },
        @{ Name = 'installation date breaks equal-version ties'; Others = @(
            @{ installationVersion = '18.12.0'; isComplete = $true; installDate = '2026-01-01T00:00:00Z' },
            @{ installationVersion = '18.12.0'; isComplete = $true; installDate = 'invalid-date' }) }
    )) {
        $wanted = [pscustomobject]@{ installationPath = $fakeInstallation; installationVersion = '18.12.0';
            productId = 'Microsoft.VisualStudio.Product.Community'; isComplete = $true; isRebootRequired = $false;
            installDate = '2026-12-01T00:00:00Z' }
        $preflightInstances = @($case.Others | ForEach-Object {
            [pscustomobject](@{ installationPath = 'INERT wrong installation'; productId = 'Microsoft.VisualStudio.Product.Community' } + $_)
        }) + @($wanted)
        $missingUwp = $false
        $preflightState = @{ Installed = $false; Disposals = 0 }
        $selectedQueries.Clear()
        & (Join-Path $preflightScripts 'Initialize-BuildTools.ps1') | Out-Null
        Check ($selectedQueries.Count -eq 3) "Preflight selects the usable instance despite mixed metadata: $($case.Name)"
    }
    # Keep raw discovery useful to component repair even when every installation
    # is incomplete: selection must prefer, rather than filter, complete records.
    $preflightInstances = @([pscustomobject]@{ installationPath = $fakeInstallation; installationVersion = 'malformed';
        productId = 'Microsoft.VisualStudio.Product.BuildTools'; isComplete = $false; installDate = 'bad-date' })
    & (Join-Path $preflightScripts 'Initialize-BuildTools.ps1') | Out-Null
    Check ($selectedQueries.Count -eq 6) 'Preflight retains an incomplete installation for actual validation and in-place repair'
    $preflightInstances = $null
    $cultureBefore = [Threading.Thread]::CurrentThread.CurrentCulture
    try {
        foreach ($culture in @('en-US', 'en-GB', 'de-DE', 'th-TH', 'ar-SA')) {
            [Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo($culture)
            foreach ($shape in @('native-json', 'string', 'utc', 'unspecified', 'offset')) {
                $olderDate = '2026-01-05T00:00:00Z'
                $newerDate = '2026-12-15T00:00:00Z'
                if ($shape -in @('utc', 'unspecified')) {
                    $kind = if ($shape -eq 'utc') { [DateTimeKind]::Utc } else { [DateTimeKind]::Unspecified }
                    $olderDate = [DateTime]::new(2026, 1, 5, 0, 0, 0, $kind)
                    $newerDate = [DateTime]::new(2026, 12, 15, 0, 0, 0, $kind)
                }
                elseif ($shape -eq 'offset') {
                    # Compare instants, rather than the larger local clock time.
                    $olderDate = [DateTimeOffset]::new(2026, 12, 15, 15, 0, 0, [TimeSpan]::FromHours(14))
                    $newerDate = [DateTimeOffset]::new(2026, 12, 15, 3, 0, 0, [TimeSpan]::Zero)
                }
                $instances = @(
                    [pscustomobject]@{ installationPath = 'INERT older installation'; installationVersion = '18.12.0';
                        productId = 'Microsoft.VisualStudio.Product.Community'; isComplete = $true; installDate = $olderDate },
                    [pscustomobject]@{ installationPath = $fakeInstallation; installationVersion = '18.12.0';
                        productId = 'Microsoft.VisualStudio.Product.Community'; isComplete = $true; installDate = $newerDate })
                if ($shape -eq 'native-json') {
                    $preflightInstances = $instances
                    $preflightTypedInstances = $null
                }
                else { $preflightTypedInstances = $instances }
                $selectedQueries.Clear()
                & (Join-Path $preflightScripts 'Initialize-BuildTools.ps1') | Out-Null
                Check ($selectedQueries.Count -eq 3) "Preflight orders equal-version installation dates independent of culture/type: $culture/$shape"
            }
        }
    }
    finally {
        [Threading.Thread]::CurrentThread.CurrentCulture = $cultureBefore
        $preflightInstances = $null
        $preflightTypedInstances = $null
    }
    foreach ($fixtureProduct in @('Microsoft.VisualStudio.Product.Community', 'Microsoft.VisualStudio.Product.BuildTools')) {
        $preflightState = @{ Installed = $false }
        $missingUwp = $true
        $installerCalls = [Collections.Generic.List[object]]::new()
        & (Join-Path $preflightScripts 'Initialize-BuildTools.ps1') -InstallMissing | Out-Null
        $group = Get-DevUwpCppComponentGroup $fixtureProduct
        Check ($installerCalls.Count -eq 1 -and $installerCalls[0] -contains $group -and
            $installerCalls[0][2] -ceq $fakeInstallation) "Preflight repairs the selected product with its UWP component group: $fixtureProduct"
    }
    $missingUwp = $true
    $preflightState.Installed = $false
    $fixtureReboot = $true
    $installerCalls.Clear()
    Reject 'Pending preflight restart prevents another setup' '*requires a Windows restart*' {
        & (Join-Path $preflightScripts 'Initialize-BuildTools.ps1') -InstallMissing
    }
    Check ($installerCalls.Count -eq 0) 'Pending preflight restart never reaches setup'

    $fixtureReboot = $false
    foreach ($case in @(
        @{ Code = 3010; Available = $true },
        @{ Code = 3010; Available = $false; Error = '*requires a Windows restart*Initialize-BuildTools.ps1*' },
        @{ Code = 1641; Available = $true; Error = '*requires a Windows restart*Initialize-BuildTools.ps1*' },
        @{ Code = 7; Available = $true; Error = '*exit code 7*' },
        @{ Code = 0; Available = $false; Error = '*Matching v145 compilers*' }
    )) {
        $preflightState = @{ Installed = $false; Disposals = 0 }
        $fixtureSetupExitCode = $case.Code
        $fixturePostInstallAvailable = $case.Available
        $installerCalls.Clear()
        $selectedQueries.Clear()
        $failure = $null
        try { & (Join-Path $preflightScripts 'Initialize-BuildTools.ps1') -InstallMissing | Out-Null } catch { $failure = $_ }
        if ($case.Error) { Check ($failure -and $failure.ToString() -like $case.Error) "Preflight setup $($case.Code) reports the accurate validation/restart outcome ($failure)" }
        else { Check (!$failure) 'Preflight accepts 3010 only after all actual compiler/UWP queries succeed' }
        $expectedQueries = if ($case.Code -in @(0, 3010)) { 6 } else { 3 }
        Check ($selectedQueries.Count -eq $expectedQueries -and $installerCalls.Count -eq 1 -and $preflightState.Disposals -eq 1) "Preflight setup $($case.Code) validates at the right boundary and disposes its process handle"
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
function New-Archive([string] $Path, [hashtable] $Entries) {
    $zip = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        foreach ($name in $Entries.Keys) {
            $writer = [IO.StreamWriter]::new($zip.CreateEntry($name).Open())
            try { $writer.Write($Entries[$name]) } finally { $writer.Dispose() }
        }
    } finally { $zip.Dispose() }
}
$archive = Join-Path $EvidenceRoot 'valid.zip'
New-Archive $archive @{ 'directory/file.txt' = 'verified' }
$expanded = Join-Path $EvidenceRoot 'expanded'
Expand-DevArchive $archive $expanded
Check ((Get-Content -LiteralPath ('FileSystem::' + (Join-Path $expanded 'directory/file.txt')) -Raw) -eq 'verified') 'Valid tool archive extracts intact'
foreach ($entry in @('../escaped.txt', '..\escaped.txt', 'C:/escaped.txt')) {
    $path = Join-Path $EvidenceRoot ([Guid]::NewGuid().ToString('N') + '.zip')
    New-Archive $path @{ $entry = 'blocked' }
    Reject "Archive traversal is rejected: $entry" '*escapes its destination*' { Expand-DevArchive $path (Join-Path $EvidenceRoot 'blocked-extraction') }
}
Check (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'escaped.txt')))) 'Unsafe archive never writes outside its destination'

& {
    $sdkRoot = Join-Path $EvidenceRoot 'sdk'
    $fixtureArchive = $archive
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $sdkRoot)
    [IO.File]::WriteAllText((Join-Path $sdkRoot 'global.json'), '{"sdk":{"version":"10.0.404","rollForward":"latestPatch","allowPrerelease":false}}')
    $sdkHash = (Get-FileHash -LiteralPath ('FileSystem::' + $archive) -Algorithm SHA512).Hash
    $response = [pscustomobject]@{ releases = @([pscustomobject]@{ sdk = New-Sdk '10.0.404' 'win-arm64' ('0' * 128) }) }
    function Invoke-RestMethod { param($Uri); return $response }
    function Save-DevDownload { param($Uri, $Path); Copy-Item -LiteralPath ('FileSystem::' + $fixtureArchive) -Destination ('FileSystem::' + $Path) }
    function Find-DevDotnet { return 'verified local SDK' }
    Reject 'SDK integrity failure prevents extraction' '*SHA-512 verification failed*' { Install-DevDotnet $sdkRoot $sdkRoot ARM64 }
    Check (@(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $sdkRoot) -Directory).Count -eq 0) 'A corrupt SDK never creates an executable tool directory'
    $response.releases[0].sdk.files[0].hash = $sdkHash
    Check ((Install-DevDotnet $sdkRoot $sdkRoot ARM64) -eq 'verified local SDK') 'Hash-verified SDK is extracted and rediscovered'
    $files = @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $sdkRoot) -Recurse -File -Filter file.txt)
    Check ($files.Count -eq 1 -and (Get-Content -LiteralPath ('FileSystem::' + $files[0].FullName) -Raw) -eq 'verified') 'SDK installation preserves the verified archive contents'
}

# Architecture is read from the PE header, independent of the host's emulation.
foreach ($machine in @(@(0xaa64, 'ARM64'), @(0x8664, 'x64'), @(0x014c, 'x86'))) {
    $path = Join-Path $EvidenceRoot ($machine[1] + '.exe')
    $writer = [IO.BinaryWriter]::new([IO.File]::Create($path))
    try {
        $writer.Write([uint16]0x5a4d)
        $writer.BaseStream.Position = 60
        $writer.Write([uint32]64)
        $writer.Write([uint32]0x4550)
        $writer.Write([uint16]$machine[0])
    } finally { $writer.Dispose() }
    Check ((Get-DevBinaryPlatform $path) -eq $machine[1]) "PE architecture detection: $($machine[1])"
}

# Compare the quoting helper against a real native argv parser, including an empty
# argument and a quoted executable path. The child only serializes its arguments.
$nativeSource = @'
using System;
using System.IO;
public class DevArgvFixture {
    public static void Main(string[] args) {
        if (args[0] == "sdk-query") {
            Console.Error.WriteLine("benign SDK diagnostic");
            var json = File.ReadAllText("global.json");
            Console.Out.WriteLine(System.Text.RegularExpressions.Regex.Match(json, "\"version\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value);
            Environment.Exit(int.Parse(args[1]));
        }
        if (args[0] == "logged") {
            Console.Out.WriteLine("DEV_NATIVE_LOG_STDOUT");
            Console.Error.WriteLine("DEV_NATIVE_LOG_STDERR");
            Environment.Exit(int.Parse(args[1]));
        }
        if (args[0] == "capture") {
            Console.Out.Write(new string('O', 131072));
            Console.Error.Write(new string('E', 131072));
            Console.Out.WriteLine(Directory.GetCurrentDirectory());
            Environment.Exit(int.Parse(args[1]));
        }
        using (var writer = new BinaryWriter(File.Create(args[0]))) {
            writer.Write(args.Length - 1);
            for (int i = 1; i < args.Length; i++) writer.Write(args[i]);
        }
    }
}
'@
$argvExe = Join-Path $EvidenceRoot 'argv fixture.exe'
# Framework csc produces a standalone Windows executable; no SDK/IDE required.
$source = Join-Path $EvidenceRoot 'argv.cs'
[IO.File]::WriteAllText($source, $nativeSource)
& (Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe') /nologo /target:exe "/out:$argvExe" $source
if ($LASTEXITCODE) { throw 'Cannot compile the inert argv fixture.' }
$argvOutput = Join-Path $EvidenceRoot 'argv.bin'
$arguments = @('', 'two words', 'plain', 'C:\path with spaces\', 'a"b', 'a\"b', 'quotes" and trailing\\')
$line = (@($argvOutput) + $arguments | ForEach-Object { ConvertTo-DevProcessArgument $_ }) -join ' '
$child = Start-Process -FilePath $argvExe -ArgumentList $line -WindowStyle Hidden -Wait -PassThru
try { Check ($child.ExitCode -eq 0) 'Quoted native argument fixture exits successfully' } finally { $child.Dispose() }
$reader = [IO.BinaryReader]::new([IO.File]::OpenRead($argvOutput))
try {
    Check ($reader.ReadInt32() -eq $arguments.Count) 'Quoted arguments preserve their count'
    foreach ($argument in $arguments) { Check ($reader.ReadString() -ceq $argument) "Native argv round-trip: [$argument]" }
} finally { $reader.Dispose() }

# Actual native logging must retain stderr, native exit and literal physical
# targets even when its parent path has wildcard characters and C is shadowed.
& {
    $loggingRoot = [IO.Path]::Combine([IO.Path]::GetFullPath($EvidenceRoot), 'native-log[literal]')
    $loggingShadow = [IO.Path]::Combine([IO.Path]::GetFullPath($EvidenceRoot), 'native-log-shadow')
    [void][IO.Directory]::CreateDirectory($loggingRoot)
    [void][IO.Directory]::CreateDirectory($loggingShadow)
    $loggingLocation = Get-Location
    $previousExitCode = Get-Variable LASTEXITCODE -Scope Global -ValueOnly -ErrorAction Ignore
    $driveCreated = $false
    try {
        Set-Location -LiteralPath ('FileSystem::' + [IO.Path]::GetFullPath($EvidenceRoot))
        $expectedLocation = (Get-Location).Path
        New-PSDrive -Name C -PSProvider FileSystem -Root $loggingShadow -Scope Local | Out-Null
        $driveCreated = $true
        foreach ($exitCode in @(0, 7)) {
            $log = [IO.Path]::Combine($loggingRoot, ('native-' + $exitCode + '.log'))
            $global:LASTEXITCODE = 2468
            $result = Invoke-DevNativeLogged $argvExe @('logged', [string]$exitCode) $log
            Check ($result -eq $exitCode) "Native logging returns the actual native exit despite benign stderr: $exitCode"
            $contents = [IO.File]::ReadAllText($log)
            Check ($contents.Contains('DEV_NATIVE_LOG_STDOUT') -and $contents.Contains('DEV_NATIVE_LOG_STDERR')) "Native logging writes both streams to the exact bracketed physical target under shadow C: $exitCode"
            Check ($global:LASTEXITCODE -eq 2468 -and $ErrorActionPreference -ceq 'Stop' -and
                (Get-Location).Path -ceq $expectedLocation) "Native logging preserves caller exit, preference and location on native success/failure: $exitCode"
        }
        Check ([IO.Directory]::GetFileSystemEntries($loggingShadow).Length -eq 0) 'Native logging never publishes a remapped file below the shadow drive'
    }
    finally {
        if ($driveCreated) { Remove-PSDrive -Name C -Scope Local -Force }
        Set-Location -LiteralPath $loggingLocation.Path
        $global:LASTEXITCODE = $previousExitCode
    }
}

& {
    $previousExitCode = Get-Variable LASTEXITCODE -Scope Global -ValueOnly -ErrorAction Ignore
    $previousLocation = (Get-Location).Path
    try {
        foreach ($exitCode in @(0, 7)) {
            $global:LASTEXITCODE = 2468
            $result = Invoke-DevNativeCapture $argvExe @('capture', [string]$exitCode) $EvidenceRoot
            $capturedDirectory = if ($result.Stdout.Length -ge 131072) { $result.Stdout.Substring(131072).TrimEnd() } else { '' }
            $sameDirectory = Test-ContractDirectoryEqual $capturedDirectory $EvidenceRoot
            Check ($result.ExitCode -eq $exitCode -and $result.Stdout.StartsWith('O' * 131072) -and
                $sameDirectory -and $result.Stderr -ceq ('E' * 131072)) "Capture drains separate large stdout/stderr pipes and retains native exit: $exitCode"
            Check ($global:LASTEXITCODE -eq 2468 -and $ErrorActionPreference -ceq 'Stop' -and
                (Get-Location).Path -ceq $previousLocation) "Capture preserves caller exit/preference/location state: $exitCode"
        }
        $captureOutput = Join-Path $EvidenceRoot 'capture-argv.bin'
        $null = Invoke-DevNativeCapture $argvExe (@($captureOutput) + $arguments) $EvidenceRoot
        $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($captureOutput))
        try {
            Check ($reader.ReadInt32() -eq $arguments.Count) 'Capture uses the shared Windows argument quoting policy'
            foreach ($argument in $arguments) { Check ($reader.ReadString() -ceq $argument) "Capture argv round-trip: [$argument]" }
        } finally { $reader.Dispose() }
        Reject 'Native start failure propagates' '*Exception calling "Start"*' { Invoke-DevNativeCapture (Join-Path $EvidenceRoot 'missing-native.exe') @() $EvidenceRoot }
        Check ($global:LASTEXITCODE -eq 2468 -and $ErrorActionPreference -ceq 'Stop' -and
            (Get-Location).Path -ceq $previousLocation) 'Native start failure preserves caller state'
    } finally { $global:LASTEXITCODE = $previousExitCode }
}

& {
    $sdkRoot = Join-Path $EvidenceRoot 'sdk-discovery'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $sdkRoot) -Force
    $sdkExe = Join-Path $sdkRoot 'dotnet.exe'
    [IO.File]::WriteAllText($sdkExe, 'inert SDK')
    $sdkCalls = [Collections.Generic.List[object]]::new()
    function Get-Command { param($Name, $ErrorAction); [pscustomobject]@{ Source = $sdkExe } }
    function Get-DevBinaryPlatform { param($Path); Get-DevHostPlatform }
    function Invoke-DevNativeCapture {
        param($Executable, $Arguments, $WorkingDirectory)
        $sdkCalls.Add(@{ Executable = $Executable; Arguments = $Arguments; Directory = $WorkingDirectory })
        [pscustomobject]@{ ExitCode = $sdkExit; Stdout = $sdkOutput; Stderr = 'benign SDK diagnostic' }
    }
    $sdkExit = 0
    $sdkOutput = "10.0.404`r`n"
    $selected = Find-DevDotnet $repo $sdkRoot
    Check ($selected.Path -ceq $sdkExe -and $selected.Version -ceq '10.0.404' -and
        $sdkCalls[0].Directory -ceq $repo) 'SDK discovery parses only stdout with repository working directory'
    foreach ($case in @(@{ Exit = 7; Output = '10.0.404' }, @{ Exit = 0; Output = '' }, @{ Exit = 0; Output = 'not a version' })) {
        $sdkExit = $case.Exit; $sdkOutput = $case.Output
        Reject 'SDK discovery rejects failed/empty/invalid version queries' '*Cannot determine the repository .NET SDK version*' { Get-DevDotnetSdkVersion $repo $sdkExe }
    }
}

& {
    . (Join-Path $repo 'scripts/TestBuildIdentity.ps1')
    $realCapture = ${function:Invoke-DevNativeCapture}
    $identityFixture = Join-Path $EvidenceRoot 'sdk-identity'
    $outside = Join-Path $identityFixture 'outside'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $outside) -Force
    [IO.File]::WriteAllText((Join-Path $outside 'global.json'), '{"sdk":{"version":"99.0.999"}}')
    $identityPath = Join-Path $identityFixture 'identity.json'
    $artifactPath = Join-Path $identityFixture 'fixture.dll'
    [IO.File]::WriteAllText($artifactPath, 'inert artifact')
    $sourceHashes = [ordered]@{ 'fixture.cs' = 'fixed-source-hash' }
    function Get-TestSourceHashes { param($Profile); return $sourceHashes }
    function Get-TestArtifactFiles { param($Profile, $Configuration, $Platform); return @($artifactPath) }
    function Get-TestIdentityPath { param($Profile, $Configuration, $Platform); return $identityPath }
    function Invoke-DevNativeCapture {
        param($Executable, $Arguments, $WorkingDirectory)
        Check ($Executable -ceq 'dotnet.exe' -and ($Arguments -join ',') -ceq '--version' -and
            $WorkingDirectory -ceq $repo) 'Build identity queries the SDK with the exact repository directory'
        & $realCapture $argvExe @('sdk-query', [string]$sdkFixtureExit) $WorkingDirectory
    }
    $previousExitCode = Get-Variable LASTEXITCODE -Scope Global -ValueOnly -ErrorAction Ignore
    Push-Location -LiteralPath ('FileSystem::' + $outside)
    try {
        $global:LASTEXITCODE = 2468
        $sdkFixtureExit = 0
        $null = Write-TestBuildIdentity Unit Release AnyCPU $sourceHashes
        $saved = Get-Content -LiteralPath ('FileSystem::' + $identityPath) -Raw | ConvertFrom-Json
        $expected = (Get-Content -LiteralPath ('FileSystem::' + (Join-Path $repo 'global.json')) -Raw | ConvertFrom-Json).sdk.version
        Check ($saved.Sdk -ceq $expected -and $saved.Sdk -cne '99.0.999') 'Build identity records the repository SDK even from a directory with another global.json'
        $null = Assert-TestBuildIdentity Unit Release AnyCPU
        $beforeIdentity = (Get-FileHash -LiteralPath ('FileSystem::' + $identityPath)).Hash
        $sdkFixtureExit = 7
        Reject 'Failed SDK query cannot publish an identity' '*Cannot determine the repository .NET SDK version*' { Write-TestBuildIdentity Unit Release AnyCPU $sourceHashes }
        Check ((Get-FileHash -LiteralPath ('FileSystem::' + $identityPath)).Hash -ceq $beforeIdentity) 'Failed SDK query preserves the last valid identity'
        Reject 'Failed SDK query cannot validate an identity' '*Cannot determine the repository .NET SDK version*' { Assert-TestBuildIdentity Unit Release AnyCPU }
        Check ((Test-ContractDirectoryEqual (Get-Location).ProviderPath $outside) -and $global:LASTEXITCODE -eq 2468 -and
            $ErrorActionPreference -ceq 'Stop') 'SDK identity success and failure preserve caller location/preference/exit state'
    } finally { Pop-Location; $global:LASTEXITCODE = $previousExitCode }
}

& {
    $setup = @{ ExitCode = 0; Disposals = 0; Calls = 0 }
    function Start-Process {
        param($FilePath, $ArgumentList, $Verb, $WindowStyle, [switch]$Wait, [switch]$PassThru)
        $setup.Calls++
        Check ($Verb -ceq 'RunAs' -and $WindowStyle -ceq 'Hidden' -and $Wait -and $PassThru) 'Setup retains the shared elevation/window/wait policy'
        $result = [pscustomobject]@{ ExitCode = $setup.ExitCode }
        $result | Add-Member ScriptMethod Dispose { $setup.Disposals++ }
        return $result
    }
    foreach ($exitCode in @(0, 1641, 3010, 7)) {
        $setup.ExitCode = $exitCode
        if ($exitCode -eq 0) { Invoke-DevElevatedProcess 'inert-setup.exe' @('path with spaces', 'trailing\') }
        elseif ($exitCode -in @(1641, 3010)) { Reject "Setup restart is required: $exitCode" '*requires a Windows restart*' { Invoke-DevElevatedProcess 'inert-setup.exe' @() } }
        else { Reject 'Setup failure retains its actual exit code' '*exit code 7*' { Invoke-DevElevatedProcess 'inert-setup.exe' @() } }
        Check ($setup.Disposals -eq $setup.Calls) "Setup handle is disposed after every outcome: $exitCode"
    }
    $setup.ExitCode = 3010
    Check ((Invoke-DevElevatedProcess 'inert-setup.exe' @() -AllowRebootRequired) -eq 3010) 'Opt-in preflight can inspect 3010 without weakening ordinary setup callers'
    $setup.ExitCode = 1641
    Reject 'An initiated reboot is never accepted by preflight' '*requires a Windows restart*Initialize-BuildTools.ps1*' {
        Invoke-DevElevatedProcess 'inert-setup.exe' @() -AllowRebootRequired -RestartScript 'Initialize-BuildTools.ps1'
    }
    Check ($setup.Disposals -eq $setup.Calls) 'Opt-in reboot outcomes still dispose every setup handle'
}

& {
    function Save-DevDownload { param($Uri, $Path); [IO.File]::WriteAllText($Path, 'inert setup') }
    function Get-AuthenticodeSignature { param($LiteralPath); return $signature }
    function Get-DevVSInstances { return $instances }
    function Invoke-DevElevatedProcess { param($Executable, $Arguments); $calls.Add(@{ Exe = $Executable; Arguments = $Arguments }) }
    $calls = [Collections.Generic.List[object]]::new()
    $instances = @()
    $signature = [pscustomobject]@{ Status = 'NotSigned'; SignerCertificate = $null }
    Reject 'Unsigned Build Tools setup never executes' '*valid Microsoft signature*' { Install-DevBuildTools $EvidenceRoot ARM64 }
    $signature = [pscustomobject]@{ Status = 'Valid'; SignerCertificate = [pscustomobject]@{ Subject = 'CN=Vendor, O=Other Company' } }
    Reject 'Non-Microsoft setup never executes' '*valid Microsoft signature*' { Install-DevBuildTools $EvidenceRoot ARM64 }
    Check ($calls.Count -eq 0) 'Rejected installers never reach the elevation boundary'
    $signature.SignerCertificate.Subject = 'CN=Microsoft Corporation, O=Microsoft Corporation, C=US'
    Install-DevBuildTools $EvidenceRoot ARM64
    $plan = $calls[0].Arguments
    Check ($plan -contains 'Microsoft.VisualStudio.Workload.UniversalBuildTools' -and
        $plan -contains 'Microsoft.VisualStudio.ComponentGroup.UWP.VC.BuildTools' -and
        $plan -contains 'Microsoft.VisualStudio.Component.UWP.VC.ARM64' -and
        $plan -contains 'Microsoft.VisualStudio.Component.Windows11SDK.26100' -and
        $plan -notcontains 'modify') 'New Build Tools setup requests managed/native UWP, ARM64 and pinned Windows SDK components'
    $instances = @([pscustomobject]@{ productId = 'Microsoft.VisualStudio.Product.Community'; installationPath = 'IDE must stay untouched' })
    Install-DevBuildTools $EvidenceRoot x64
    Check ($calls[1].Arguments -notcontains 'modify') 'Missing Build Tools never modifies an installed IDE'
    $instances += [pscustomobject]@{ productId = 'Microsoft.VisualStudio.Product.BuildTools'; installationPath = 'Existing Build Tools'; installationVersion = '18.12.0.0' }
    Install-DevBuildTools $EvidenceRoot x64
    Check ($calls[2].Arguments[0] -eq 'modify' -and $calls[2].Arguments[2] -eq 'Existing Build Tools') 'Existing Build Tools are augmented in place'
    $instances[1] | Add-Member NoteProperty isRebootRequired $true
    Reject 'Pending Build Tools restart prevents another setup' '*requires a Windows restart*' { Install-DevBuildTools $EvidenceRoot x64 }
    Check ($calls.Count -eq 3) 'Pending restart never reaches the setup execution boundary'
}

$publisher = 'CN=40E66D07-5A3A-4954-9CA3-A1EB15ED0804'
$reader = (Get-Command Get-DevRegistrationSetting -CommandType Function).Definition
Check ($reader.Contains("OpenBaseKey('LocalMachine', 'Registry64')") -and
    $reader.Contains("OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock')") -and
    $reader.Contains("GetValue('AllowDevelopmentWithoutDevLicense')")) 'Developer Mode reads the native registry view even from a 32-bit shell'
& {
    $mode = @{ Value = $null; Elevations = 0; EnableSucceeds = $true }
    function Get-DevRegistrationSetting { return $mode.Value }
    function Invoke-DevElevatedProcess {
        param($Executable, $Arguments)
        $mode.Elevations++
        $command = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($Arguments[-1]))
        Check ($command.Contains("OpenBaseKey('LocalMachine', 'Registry64')") -and
            $command.Contains("CreateSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock')") -and
            $command.Contains("SetValue('AllowDevelopmentWithoutDevLicense', 1, 'DWord')")) 'Developer Mode updates one value in the native registry view'
        if ($mode.EnableSucceeds) { $mode.Value = 1 }
    }
    Check (!(Test-DevRegistrationEnabled)) 'Missing Developer Mode registry value is detected'
    $mode.Value = 0
    Check (!(Test-DevRegistrationEnabled)) 'Disabled Developer Mode is detected'
    Enable-DevRegistration
    Check ((Test-DevRegistrationEnabled) -and $mode.Elevations -eq 1) 'Disabled Developer Mode requests elevation and rechecks the setting'
    Enable-DevRegistration
    Check ($mode.Elevations -eq 1) 'Enabled Developer Mode does not request elevation again'
    $mode.Value = 0
    $mode.EnableSucceeds = $false
    Reject 'Blocked Developer Mode fails before registration' '*registration is still disabled*' { Enable-DevRegistration }
}
$appManifest = @"
<Package><Identity Name="Notepads-Dev" Publisher="$publisher" Version="2.0.0.0" ProcessorArchitecture="arm64" />
<Dependencies><PackageDependency Name="Framework.Test" Publisher="CN=Microsoft" MinVersion="1.0.0.0" /></Dependencies>
<Applications><Application Id="App" Executable="Notepads.exe" EntryPoint="Notepads.App" /></Applications></Package>
"@
Assert-DevManifest ([xml]$appManifest) ARM64
foreach ($mutation in @(
    $appManifest.Replace('Notepads-Dev', 'Notepads'), $appManifest.Replace($publisher, 'CN=Unexpected'),
    $appManifest.Replace('arm64', 'x64'), $appManifest.Replace('Notepads.exe', 'Unexpected.exe'))) {
    Reject 'Foreign identity/architecture/entry point is refused' '*Only the matching Notepads-Dev*' { Assert-DevManifest ([xml]$mutation) ARM64 }
}
& {
    $layout = Join-Path $EvidenceRoot 'layout'
    $packages = Join-Path $EvidenceRoot 'packages'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $layout), ('FileSystem::' + $packages) -Force
    [IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $appManifest)
    [IO.File]::WriteAllText((Join-Path $layout 'Notepads.exe'), 'inert executable')
    function New-DevTestFramework([string] $Path, [string] $Xml) {
        $properties = '<Properties><Framework>true</Framework></Properties>'
        New-Archive $Path @{ 'AppxManifest.xml' = $Xml.Replace('</Package>', $properties + '</Package>'); 'AppxSignature.p7x' = 'fixture' }
    }
    foreach ($framework in @(
        @{ File = 'wrong-publisher'; Publisher = 'CN=Other'; Arch = 'arm64'; Version = '9.0.0.0' },
        @{ File = 'wrong-arch'; Publisher = 'CN=Microsoft'; Arch = 'x64'; Version = '9.0.0.0' },
        @{ File = 'too-old'; Publisher = 'CN=Microsoft'; Arch = 'arm64'; Version = '0.9.0.0' },
        @{ File = 'matching'; Publisher = 'CN=Microsoft'; Arch = 'arm64'; Version = '1.0.0.0' })) {
        $xml = '<Package><Identity Name="Framework.Test" Publisher="{0}" ProcessorArchitecture="{1}" Version="{2}" /></Package>' -f $framework.Publisher, $framework.Arch, $framework.Version
        New-DevTestFramework (Join-Path $packages ($framework.File + '.appx')) $xml
    }
    $calls = [Collections.Generic.List[object]]::new()
    $state = @{ Enabled = $false; Registered = $false; Installed = $false }
    function Enable-DevRegistration { $state.Enabled = $true }
    function Add-AppxPackage {
        param($Register, $Path, [string[]] $DependencyPath = @())
        foreach ($argument in @($Register, $Path) + @($DependencyPath)) {
            if ($argument -and !$argument.StartsWith('FileSystem::', [StringComparison]::Ordinal)) { throw 'Deployment arguments must retain the physical filesystem provider.' }
        }
        $rawArguments = @($Register, $Path) + @($DependencyPath)
        if ($Register) { $Register = $ExecutionContext.SessionState.Path.GetResolvedProviderPathFromPSPath($Register, [ref]([Management.Automation.ProviderInfo]$null))[0] }
        if ($Path) { $Path = $ExecutionContext.SessionState.Path.GetResolvedProviderPathFromPSPath($Path, [ref]([Management.Automation.ProviderInfo]$null))[0] }
        $DependencyPath = @($DependencyPath | Where-Object { $_ } | ForEach-Object { $ExecutionContext.SessionState.Path.GetResolvedProviderPathFromPSPath($_, [ref]([Management.Automation.ProviderInfo]$null))[0] })
        if ($Register -and $DependencyPath.Count) { throw 'Dependency packages cannot accompany loose development registration.' }
        if ($Path) {
            $declared = @((Read-DevPackageManifest $Path).Package.Dependencies.PackageDependency | ForEach-Object Name)
            foreach ($dependency in $DependencyPath) {
                if ((Read-DevPackageManifest $dependency).Package.Identity.Name -notin $declared) {
                    throw 'Windows rejects an unrelated framework supplied through DependencyPath.'
                }
            }
        }
        if ($Register) { $state.Registered = $true }
        $calls.Add(@{ Manifest = $Register; Path = $Path; Dependencies = @($DependencyPath); RawArguments = $rawArguments })
    }
    function Get-AppxPackage {
        param($Name)
        if ($Name -eq 'Framework.Test' -and $state.Installed) {
            return [pscustomobject]@{ Publisher = 'CN=Microsoft'; Architecture = 'Arm64'; Version = '1.0.0.0'; Status = 'Ok' }
        }
        if ($Name -eq 'Notepads-Dev' -and $state.Registered) {
            return [pscustomobject]@{ Publisher = $publisher; Architecture = 'Arm64'; InstallLocation = $layout; PackageFamilyName = 'fixture' }
        }
    }
    $null = Register-DevLayout $layout $packages ARM64
    Check ($calls.Count -eq 2 -and $calls[0].Path -eq (Join-Path $packages 'matching.appx') -and
        !$calls[0].Manifest -and $calls[1].Manifest -eq (Join-Path $layout 'AppxManifest.xml') -and
        $calls[1].Dependencies.Count -eq 0) 'Only the matching framework is deployed before separate loose application registration'
    $state.Installed = $true
    $null = Register-DevLayout $layout $packages ARM64
    Check ($calls.Count -eq 3 -and !$calls[2].Path -and $calls[2].Dependencies.Count -eq 0) 'An installed compatible framework is reused'
    $state.Installed = $false
    $second = Join-Path $packages 'second.appx'
    New-DevTestFramework $second '<Package><Identity Name="Framework.Second" Publisher="CN=Microsoft" ProcessorArchitecture="arm64" Version="1.0.0.0" /></Package>'
    [IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'),
        $appManifest.Replace('</Dependencies>', '<PackageDependency Name="Framework.Second" Publisher="CN=Microsoft" MinVersion="1.0.0.0" /></Dependencies>'))
    $null = Register-DevLayout $layout $packages ARM64
    Check ($calls.Count -eq 6 -and $calls[3].Path -eq (Join-Path $packages 'matching.appx') -and
        $calls[3].Dependencies.Count -eq 0 -and $calls[4].Path -eq $second -and $calls[4].Dependencies.Count -eq 0 -and
        $calls[5].Manifest -and $calls[5].Dependencies.Count -eq 0) 'Independent frameworks are installed without unrelated sibling packages'
    $dependent = '<Package><Identity Name="Framework.Test" Publisher="CN=Microsoft" ProcessorArchitecture="arm64" Version="1.0.0.0" /><Dependencies><PackageDependency Name="Framework.Second" Publisher="CN=Microsoft" MinVersion="1.0.0.0" /></Dependencies></Package>'
    Remove-Item -Force -LiteralPath ('FileSystem::' + (Join-Path $packages 'matching.appx'))
    New-DevTestFramework (Join-Path $packages 'matching.appx') $dependent
    $null = Register-DevLayout $layout $packages ARM64
    Check ($calls.Count -eq 9 -and $calls[6].Dependencies.Count -eq 1 -and $calls[6].Dependencies[0] -eq $second -and
        $calls[7].Dependencies.Count -eq 0 -and $calls[8].Manifest) 'A declared framework dependency is supplied without creating a reverse dependency'
    [IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $appManifest)
    $empty = Join-Path $EvidenceRoot 'no-frameworks'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $empty)
    $state.Enabled = $false
    Reject 'Missing framework fails before system settings or registration change' '*Missing framework package*' { Register-DevLayout $layout $empty ARM64 }
    Check (!$state.Enabled -and $calls.Count -eq 9) 'Missing dependencies leave OS boundaries untouched'
}

# Execute the actual entry script against inert tool discovery. CheckOnly must
# never acquire a build lock, create artifacts, install tools or register an app.
& {
    $fixture = Join-Path $EvidenceRoot 'entry'
    $scripts = Join-Path $fixture 'scripts'
    $null = New-Item -ItemType Directory -Path ('FileSystem::' + $scripts) -Force
    Copy-Item -LiteralPath ('FileSystem::' + (Join-Path $repo 'scripts/Run-Dev.ps1')) -Destination ('FileSystem::' + $scripts)
    [IO.File]::WriteAllText((Join-Path $fixture 'global.json'), '{"sdk":{"version":"10.0.404"}}')
    $stubs = @'
function Get-DevHostPlatform { 'ARM64' }
function Find-DevDotnet { if (!$env:NOTEPADS_CONTRACT_MISSING) { [pscustomobject]@{ Path = 'inert dotnet'; Version = '10.0.404' } } }
function Find-DevMSBuild { if (!$env:NOTEPADS_CONTRACT_MISSING) { [pscustomobject]@{ Path = 'inert MSBuild'; Version = '18.0' } } }
function Test-DevRegistrationEnabled { $false }
function Install-DevDotnet { throw 'UNEXPECTED installation' }
function Install-DevBuildTools { throw 'UNEXPECTED installation' }
function Register-DevLayout { throw 'UNEXPECTED registration' }
function Invoke-DevNativeLogged($Executable, $Arguments, $Log) {
    if ($Arguments -contains '/t:Publish') {
        $packageDir = ($Arguments | Where-Object { $_ -like '/p:AppxPackageDir=*' }).Substring('/p:AppxPackageDir='.Length)
        New-Archive (Join-Path $packageDir 'dev.msix') @{
            'AppxManifest.xml' = $appManifest
            'AppxBlockMap.xml' = '<BlockMap><File Name="Resource\Text Document.txt"/></BlockMap>'
            'Resource/Text%20Document.txt' = 'template'
        }
    }
    return 0
}
'@
    [IO.File]::WriteAllText((Join-Path $scripts 'DevBuildTools.ps1'), $stubs)
    [IO.File]::WriteAllText((Join-Path $scripts 'Initialize-RustToolchain.ps1'), @'
param([switch] $InstallMissing)
if ($InstallMissing) { throw 'UNEXPECTED Rust installation' }
if ($env:NOTEPADS_CONTRACT_MISSING_RUST) { throw 'Pinned Rust fixture is missing.' }
$env:NOTEPADS_CONTRACT_RUST_CHECKED = 'true'
Write-Output 'Verified fixture Rust toolchain.'
'@)
    $oldPin = $env:MSBuildSDKsPath
    $oldMissing = $env:NOTEPADS_CONTRACT_MISSING
    $oldMissingRust = $env:NOTEPADS_CONTRACT_MISSING_RUST
    $oldRustChecked = $env:NOTEPADS_CONTRACT_RUST_CHECKED
    try {
        $env:MSBuildSDKsPath = 'inherited SDK pin'
        $env:NOTEPADS_CONTRACT_MISSING = $null
        $env:NOTEPADS_CONTRACT_MISSING_RUST = $null
        $env:NOTEPADS_CONTRACT_RUST_CHECKED = $null
        $result = & (Join-Path $scripts 'Run-Dev.ps1') -CheckOnly
        Check ($result -like 'READY:*' -and $env:NOTEPADS_CONTRACT_RUST_CHECKED -eq 'true') 'CheckOnly verifies the pinned Rust toolchain before READY without installing it'
        $env:NOTEPADS_CONTRACT_MISSING_RUST = '1'
        Reject 'CheckOnly refuses READY when the pinned Rust toolchain is missing' '*Pinned Rust fixture is missing*' { & (Join-Path $scripts 'Run-Dev.ps1') -CheckOnly }
        $env:NOTEPADS_CONTRACT_MISSING_RUST = $null
        $env:NOTEPADS_CONTRACT_MISSING = '1'
        Reject 'CheckOnly does not install a missing toolchain' '*Toolchain is incomplete*' { & (Join-Path $scripts 'Run-Dev.ps1') -CheckOnly }
        Check ($env:MSBuildSDKsPath -eq 'inherited SDK pin') 'Entry script restores inherited SDK environment after success and failure'
        Check (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $fixture '.tools'))) -and !(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $fixture 'artifacts')))) 'CheckOnly creates no tool or build directories'
        Reject 'NoInstall never invokes a missing tool installer' '*Toolchain is incomplete*' { & (Join-Path $scripts 'Run-Dev.ps1') -NoInstall -BuildOnly }
        $lockPath = Join-Path $fixture '.tools/notepads-dev/run.lock'
        $held = [IO.File]::Open($lockPath, 'Open', 'ReadWrite', 'None')
        try {
            Reject 'Concurrent invocation cannot take over the checkout' '*Another Run-Dev invocation*' { & (Join-Path $scripts 'Run-Dev.ps1') -NoInstall -BuildOnly }
        } finally { $held.Dispose() }
        Check (!(Test-Path -LiteralPath ('FileSystem::' + (Join-Path $fixture 'artifacts')))) 'Failed tool discovery never starts a build'
        $env:NOTEPADS_CONTRACT_MISSING = $null
        $built = & (Join-Path $scripts 'Run-Dev.ps1') -NoInstall -BuildOnly -PassThru
        Check ([IO.File]::ReadAllText((Join-Path $built.Layout 'Resource/Text Document.txt')) -ceq 'template' -and
            ![IO.File]::Exists((Join-Path $built.Layout 'Resource/Text%20Document.txt'))) 'Run-Dev restores the ShellNew template name in the loose layout'
    } finally {
        $env:MSBuildSDKsPath = $oldPin
        $env:NOTEPADS_CONTRACT_MISSING = $oldMissing
        $env:NOTEPADS_CONTRACT_MISSING_RUST = $oldMissingRust
        $env:NOTEPADS_CONTRACT_RUST_CHECKED = $oldRustChecked
    }
}
# Exercise the actual engine bootstrap with PS7 modules deliberately preferred.
# The installer bootstrap is parsed before bundle validation. Only module loading
# and read-only hash/signature verification run; no install or registration is performed.
& {
    $probeScript = Join-Path $EvidenceRoot 'engine-module-probe.ps1'
    [IO.File]::WriteAllText($probeScript, @'
param([string] $Mode, [string] $Repository, [string] $ModulePath7, [string] $ReadPath, [string] $SignedPath)
$ErrorActionPreference = 'Stop'
$engineModules = Join-Path $PSHOME 'Modules'
$env:PSModulePath = $ModulePath7 + ';' + $engineModules
if ($Mode -eq 'Shared') {
    . (Join-Path $Repository 'scripts/DevBuildTools.ps1')
} else {
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $Repository 'scripts/Install-Offline.ps1'), [ref]$null, [ref]$null)
    $bootstrap = $ast.Find({ param($node)
        $node -is [Management.Automation.Language.IfStatementAst] -and
        $node.Extent.Text.Contains('Modules/Microsoft.PowerShell.Utility/') -and
        $node.Extent.Text.Contains('Modules/Microsoft.PowerShell.Security/')
    }, $false)
    if (!$bootstrap) { throw 'The installer has no engine bootstrap before bundle validation.' }
    $firstUntrustedOffset = [int]::MaxValue
    foreach ($command in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] }, $true)) {
        $name = $command.GetCommandName()
        if ($name -in @('ConvertFrom-Json', 'Get-FileHash') -or
            ($command.InvocationOperator -eq [Management.Automation.Language.TokenKind]::Dot -and $command.Extent.Text.Contains('DevBuildTools.ps1'))) {
            $firstUntrustedOffset = [Math]::Min($firstUntrustedOffset, $command.Extent.StartOffset)
        }
    }
    if ($firstUntrustedOffset -eq [int]::MaxValue -or $bootstrap.Extent.EndOffset -ge $firstUntrustedOffset) {
        throw 'The installer engine bootstrap must precede bundle parsing, hashing and copied helper execution.'
    }
    . ([scriptblock]::Create($bootstrap.Extent.Text))
}
function Get-OwnedByteHash([byte[]] $Bytes) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($algorithm.ComputeHash($Bytes)).Replace('-', '') }
    finally { $algorithm.Dispose() }
}
$hashCommand = Get-Command Get-FileHash
$hashNative = [IO.Path]::GetFullPath([IO.Path]::Combine($PSHOME, 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psm1'))
if ($hashCommand.CommandType -ne 'Function' -or
    ![string]::Equals($hashCommand.ScriptBlock.File, $hashNative, [StringComparison]::OrdinalIgnoreCase)) { throw 'The child must use its actual native PS5 hash function.' }
$hashAst = [Management.Automation.Language.Parser]::ParseFile($hashNative, [ref]$null, [ref]$null)
$definitions = @($hashAst.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Get-FileHash' }, $true))
$hashDefinitionMatches = $definitions.Count -eq 1 -and $hashCommand.ScriptBlock.Ast.Extent.Text -ceq $definitions[0].Extent.Text
if (!$hashDefinitionMatches) { throw 'The active PS5 hash function differs from the native engine definition.' }
$signatureCommand = Get-Command Get-AuthenticodeSignature
$signatureType = $signatureCommand.ImplementingType
$signatureAssembly = $signatureType.Assembly.GetName()
$engineAssembly = [PSObject].Assembly.GetName()
$signatureOwned = $signatureCommand.CommandType -eq 'Cmdlet' -and
    $signatureType.FullName -ceq 'Microsoft.PowerShell.Commands.GetAuthenticodeSignatureCommand' -and
    $signatureAssembly.Name -ceq 'Microsoft.PowerShell.Security' -and
    $signatureAssembly.Version -eq $engineAssembly.Version -and
    [BitConverter]::ToString($signatureAssembly.GetPublicKeyToken()) -ceq [BitConverter]::ToString($engineAssembly.GetPublicKeyToken())
if (!$signatureOwned) { throw 'The child must use its actual engine Authenticode cmdlet.' }
$hash = Get-FileHash -LiteralPath ('FileSystem::' + $ReadPath) -Algorithm SHA256
$signature = Get-AuthenticodeSignature -LiteralPath ('FileSystem::' + $ReadPath)
$signedSignature = Get-AuthenticodeSignature -LiteralPath ('FileSystem::' + $SignedPath)
$actualBytes = Get-OwnedByteHash ([IO.File]::ReadAllBytes($ReadPath))
if ($hash.Hash -cne $actualBytes -or $signature.Status -ne 'NotSigned' -or $signature.SignerCertificate -or
    $signedSignature.Status -ne 'Valid' -or !$signedSignature.SignerCertificate) { throw 'Actual child hash/signature behavior differs from owned unsigned/signed controls.' }
[Console]::Error.WriteLine('ENGINE_BOOTSTRAP_STDERR')
[pscustomobject]@{ Engine = $PSVersionTable.PSVersion.Major; Hash = $hash.Hash; HashExpected = $actualBytes;
    HashDefinitionMatches = $hashDefinitionMatches; HashSource = $hashNative;
    HashSourceSHA256 = (Get-OwnedByteHash ([IO.File]::ReadAllBytes($hashNative)));
    HashDefinitionSHA256 = (Get-OwnedByteHash ([Text.Encoding]::UTF8.GetBytes($hashCommand.ScriptBlock.Ast.Extent.Text)));
    SignatureOwned = $signatureOwned; SignatureType = $signatureType.FullName;
    SignatureAssembly = $signatureType.Assembly.FullName; SignatureAssemblyFile = $signatureType.Assembly.Location;
    SignatureAssemblySHA256 = (Get-OwnedByteHash ([IO.File]::ReadAllBytes($signatureType.Assembly.Location)));
    UnsignedStatus = [string]$signature.Status; SignedStatus = [string]$signedSignature.Status;
    SignedThumbprint = $signedSignature.SignerCertificate.Thumbprint;
    ModulesRoot = $engineModules; HashOwnerMetadata = $hashCommand.Module.Path;
    SignatureOwnerMetadata = $signatureCommand.Module.Path } | ConvertTo-Json -Compress
'@)
    $nativePowerShell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
    $modernModulePath = if ($PSVersionTable.PSVersion.Major -ge 7) { Join-Path $PSHOME 'Modules' } else {
        $modernShell = Get-Command pwsh.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
        $modernHome = & $modernShell.Source -NoProfile -Command '[Console]::WriteLine($PSHOME)'
        if ($LASTEXITCODE) { throw 'Cannot inspect the installed PS7 engine for module contamination.' }
        Join-Path ([string]$modernHome).Trim() 'Modules'
    }
    Check (Test-Path -LiteralPath ('FileSystem::' + (Join-Path $modernModulePath 'Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1'))) 'The contamination fixture uses an actual PS7 module manifest'
    $readPath = Join-Path $EvidenceRoot 'owned-bootstrap-unsigned.ps1'
    [IO.File]::WriteAllText($readPath, "# Owned unsigned bootstrap bytes; never executed.")
    $signedPath = Join-Path $EvidenceRoot 'owned-bootstrap-signed.exe'
    [IO.File]::Copy((Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'), $signedPath)
    $signedBaseline = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath ('FileSystem::' + $signedPath)
    Check ($signedBaseline.Status -eq 'Valid' -and $signedBaseline.SignerCertificate) 'Owned signed bootstrap copy supplies a real signature behavior baseline'
    foreach ($mode in @('Shared', 'Installer')) {
        $probeArguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $probeScript,
            '-Mode', $mode, '-Repository', $repo, '-ModulePath7', $modernModulePath, '-ReadPath', $readPath, '-SignedPath', $signedPath)
        $probe = Invoke-DevNativeCapture $nativePowerShell $probeArguments $repo
        [IO.File]::WriteAllText((Join-Path $EvidenceRoot ('engine-modules-' + $mode + '.log')), $probe.Stdout + $probe.Stderr)
        Check ($probe.ExitCode -eq 0) ('Actual Windows PowerShell loads verification commands despite preferred PS7 modules: ' + $mode)
        Check ($probe.Stderr.Contains('ENGINE_BOOTSTRAP_STDERR')) ('Engine bootstrap capture preserves benign stderr separately: ' + $mode)
        $result = $probe.Stdout | ConvertFrom-Json
        Check ($result.Engine -eq 5 -and $result.HashDefinitionMatches -and $result.SignatureOwned -and
            $result.Hash -ceq $result.HashExpected -and $result.Hash -ceq (Get-FileHash -LiteralPath ('FileSystem::' + $readPath)).Hash -and
            $result.UnsignedStatus -ceq 'NotSigned' -and $result.SignedStatus -ceq 'Valid' -and
            $result.SignedThumbprint -ceq $signedBaseline.SignerCertificate.Thumbprint) ('Actual hash/signature implementation and owned-byte behavior belong to the child engine: ' + $mode)
    }
    $installerSource = [IO.File]::ReadAllText((Join-Path $repo 'scripts/Install-Offline.ps1'))
    $installerAst = [Management.Automation.Language.Parser]::ParseInput($installerSource, [ref]$null, [ref]$null)
    $installerBootstrap = $installerAst.Find({ param($node)
        $node -is [Management.Automation.Language.IfStatementAst] -and $node.Extent.Text.Contains('Modules/Microsoft.PowerShell.Utility/')
    }, $false)
    $movedRoot = Join-Path $EvidenceRoot 'moved-bootstrap'
    $null = [IO.Directory]::CreateDirectory((Join-Path $movedRoot 'scripts'))
    $movedSource = $installerSource.Remove($installerBootstrap.Extent.StartOffset,
        $installerBootstrap.Extent.EndOffset - $installerBootstrap.Extent.StartOffset) + "`r`n" + $installerBootstrap.Extent.Text
    [IO.File]::WriteAllText((Join-Path $movedRoot 'scripts/Install-Offline.ps1'), $movedSource)
    $moved = Invoke-DevNativeCapture $nativePowerShell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $probeScript,
        '-Mode', 'Installer', '-Repository', $movedRoot, '-ModulePath7', $modernModulePath, '-ReadPath', $readPath, '-SignedPath', $signedPath) $repo
    [IO.File]::WriteAllText((Join-Path $EvidenceRoot 'engine-modules-moved-bootstrap.log'), $moved.Stdout + $moved.Stderr)
    Check ($moved.ExitCode -ne 0 -and $moved.Stderr -match 'bootstrap must precede bundle parsing') 'The actual installer probe rejects an engine bootstrap relocated after untrusted operations'
    $oldErrorAction = $ErrorActionPreference
    try {
        # PS5 turns expected redirected native stderr into ErrorRecords.
        $ErrorActionPreference = 'Continue'
        $oldEngineOutput = & $nativePowerShell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'scripts/Test.ps1') -List 2>&1
        $oldEngineExit = $LASTEXITCODE
    } finally { $ErrorActionPreference = $oldErrorAction }
    $oldEngineOutput | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'test-entry-old-engine.log'))
    Check ($oldEngineExit -ne 0 -and ($oldEngineOutput -join "`n") -match 'ScriptRequiresUnmatchedPSVersion') 'A PS7 test entry rejects the old engine before executing even List'
    $fileSystemLocation = $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath
    Push-Location HKLM:\
    try {
        $providerResult = Invoke-DevNativeCapture $nativePowerShell @('-NoProfile', '-Command', '[Console]::WriteLine([Environment]::CurrentDirectory)')
    } finally { Pop-Location }
    Check ($providerResult.ExitCode -eq 0 -and (Test-ContractDirectoryEqual $providerResult.Stdout.Trim() $fileSystemLocation)) 'Native discovery uses the last FileSystem location from a registry provider'
}
$checks | ConvertTo-Json | Set-Content -LiteralPath ('FileSystem::' + (Join-Path $EvidenceRoot 'checks.json')) -Encoding utf8
Write-Output "PASS: Developer build contracts ($($checks.Count) checks); evidence: $EvidenceRoot"
