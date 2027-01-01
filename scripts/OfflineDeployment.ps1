# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Loaded by Install.ps1 after ZIP verification. Never remove a registration or write to LocalState.
function Select-OfflinePlatform([string] $Native, [int] $Build, [string[]] $Available, [string] $Registered) {
    if ($Registered -and $Registered -in $Available) { return $Registered }
    if ($Native -in $Available) { return $Native }
    if ($Native -eq 'ARM64' -and $Build -ge 22000 -and 'x64' -in $Available) { return 'x64' }
    if ('x86' -in $Available) { return 'x86' }
    return $Native # The caller reports the missing architecture.
}

function Get-OfflineRegistration([string] $Platform, [string] $Publisher) {
    $apps = @(Get-AppxPackage -Name '19282JackieLiu.Notepads-Beta' -ErrorAction Stop)
    if (!$apps.Count) { return }
    $app = $apps[0]
    if ($apps.Count -ne 1 -or $app.Publisher -ne $Publisher -or $app.IsDevelopmentMode -ne $true -or
        [string]$app.SignatureKind -notin @('None', 'Developer') -or !$app.Version -or !$app.InstallLocation) {
        throw 'A Store, signed or unknown Notepads installation exists. Use its original update channel.'
    }
    if ($Platform -and $app.Architecture -ine $Platform) { throw 'Cannot change architecture during an offline upgrade.' }
    return $app
}

function Assert-OfflineHealthy($Package) {
    if ([string]$Package.Status -ne 'Ok') {
        throw "Windows reports an unhealthy Notepads package ($($Package.Status)). Keep previous files. Restore dependencies or use a higher version to repair the installation."
    }
}

function Read-OfflineReceipt([string] $Folder, [version] $Version, [string] $Platform, [string] $Publisher,
    [switch] $Cleanup, [hashtable] $Expected) {
    $receipt = [IO.Path]::Combine($Folder, 'offline-install.json')
    $pending = [IO.Path]::Combine($Folder, 'offline-cleanup.json')
    Assert-OfflinePath $receipt
    Assert-OfflinePath $pending
    $resuming = [IO.File]::Exists($pending)
    if ($resuming) {
        if (!$Cleanup -or [IO.File]::Exists($receipt)) { throw "Unfinished or conflicting maintenance in $Folder." }
        $receipt = $pending
    }
    if ([IO.File]::Exists($receipt)) {
        $record = [IO.File]::ReadAllText($receipt) | ConvertFrom-Json
        if (($record.Format -is [int] -or $record.Format -is [long]) -and $record.Format -eq 1 -and
            $record.Version -is [string] -and $record.Version -ceq $Version.ToString() -and
            $record.Platform -is [string] -and $record.Platform -ieq $Platform -and
            $record.Publisher -is [string] -and $record.Publisher -ceq $Publisher -and
            $record.Files -is [pscustomobject]) {
            $files = @{}
            foreach ($entry in $record.Files.PSObject.Properties) {
                if ($entry.Value -isnot [string] -or $entry.Value -notmatch '^[0-9a-f]{64}$' -or
                    ($null -ne $Expected -and $Expected[$entry.Name] -ine $entry.Value)) {
                    throw "Invalid or different installation receipt in $Folder."
                }
                $files.Add($entry.Name, $entry.Value)
            }
            if ($files.ContainsKey('Notepads.exe') -and $files.ContainsKey('AppxManifest.xml') -and
                ($null -eq $Expected -or $files.Count -eq $Expected.Count)) {
                return [pscustomobject]@{ Files = $files; Path = $receipt; Resuming = $resuming }
            }
        }
    } elseif ($Cleanup) {
        # Unknown directories have no receipt. A present but invalid receipt is a maintenance error.
        return
    }
    throw "Missing or invalid installation receipt in $Folder. Keep the directory intact."
}

function Assert-OfflineCopy([string] $Directory, [hashtable] $Expected, [switch] $ResumingCleanup) {
    Assert-OfflinePath $Directory
    $count = 0
    foreach ($path in Get-OfflineFiles $Directory) {
        $key = $path.Substring($Directory.Length + 1)
        if (!$Expected.ContainsKey($key) -or (Get-FileHash -LiteralPath ('FileSystem::' + $path) -Algorithm SHA256).Hash -ine $Expected[$key]) {
            throw "Different or damaged files in $Directory. Preserve the folder."
        }
        $count++
    }
    if (!$ResumingCleanup -and $count -ne $Expected.Count) { throw "Incomplete installation in $Directory. Preserve the folder." }
}

# Older ZIPs have no managed receipt. Check the two identity-bearing files
# against their original bundle entries, without following paths from JSON.
function Test-OfflineLegacyFiles([string] $Directory, [string] $Platform, $Files) {
    if ($Files -isnot [array]) { return $false }
    foreach ($name in 'AppxManifest.xml', 'Notepads.exe') {
        $key = "App/$Platform/$name"
        $entries = @(foreach ($item in $Files) {
            if ($item.Path -is [string] -and $item.Path -ieq $key) { $item }
        })
        $path = [IO.Path]::Combine($Directory, $name)
        Assert-OfflinePath $path
        if ($entries.Count -ne 1 -or $entries[0].Sha256 -isnot [string] -or
            ![IO.File]::Exists($path) -or
            (Get-FileHash -LiteralPath ('FileSystem::' + $path) -Algorithm SHA256).Hash -ine $entries[0].Sha256) {
            return $false
        }
    }
    return $true
}

function Assert-OfflineClosed([string] $Location) {
    foreach ($process in Get-Process -Name 'Notepads','Notepads.DocumentAssets' -ErrorAction SilentlyContinue) {
        if (!$process.Path -or $process.Path.StartsWith($Location.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Save your work and close all Notepads windows before updating. Then try again.'
        }
    }
}

function Get-OfflineActive([string] $Versions, [version] $Version, [string] $Platform, [string] $Publisher,
    [switch] $ForDependencyRepair) {
    $active = Get-OfflineRegistration $Platform $Publisher
    $current = [IO.Path]::Combine($Versions, "$Version-$Platform", 'App')
    if (!$active -or $active.InstallLocation.TrimEnd('\') -ine $current -or [version]$active.Version -ne $Version) {
        throw 'Registration changed. Verify the active version and retry.'
    }
    if ($ForDependencyRepair -and [string]$active.Status -eq 'DependencyIssue') {
        Assert-OfflineClosed $current
    } else {
        Assert-OfflineHealthy $active
    }
    return $active
}

function Remove-OfflinePrevious {
    # Only on a later, explicit maintenance run against the verified active build.
    param([string] $Versions, [version] $ActiveVersion, [string] $Platform, [string] $Publisher)
    # Unlike an individual busy or damaged layout, a registration change
    # invalidates the entire operation, including any remaining versions.
    function Assert-CleanupActive {
        try { $null = Get-OfflineActive $Versions $ActiveVersion $Platform $Publisher }
        catch { throw [OperationCanceledException]::new($_.Exception.Message, $_.Exception) }
    }
    $failures = [Collections.Generic.List[string]]::new()
    foreach ($folder in [IO.Directory]::GetDirectories($Versions)) {
        $leaf = [IO.Path]::GetFileName($folder)
        if ($leaf -notmatch "^(\d+\.\d+\.\d+\.\d+)-$Platform$") { continue }
        $oldVersion = $null
        if (![version]::TryParse($Matches[1], [ref]$oldVersion)) { continue }
        if ($oldVersion -ge $ActiveVersion -or $leaf -ine "$oldVersion-$Platform") { continue }
        $app = [IO.Path]::Combine($folder, 'App')
        $pending = [IO.Path]::Combine($folder, 'offline-cleanup.json')
        try {
            $record = Read-OfflineReceipt $folder $oldVersion $Platform $Publisher -Cleanup
            if (!$record) { continue }
            $files = $record.Files
            $resuming = $record.Resuming
            $appRemoved = $resuming -and ![IO.Directory]::Exists($app)
            if ($appRemoved) {
                Assert-OfflinePath $app
                if ([IO.File]::Exists($app)) { throw "Expected a directory at $app." }
            } else {
                Assert-OfflineCopy $app $files -ResumingCleanup:$resuming
                Assert-OfflineClosed $app
                # A receipt covers files and their parent directories only.
                $parents = @{}
                foreach ($key in $files.Keys) {
                    for ($parent = [IO.Path]::GetDirectoryName($key); $parent; $parent = [IO.Path]::GetDirectoryName($parent)) {
                        $parents[$parent] = $true
                    }
                }
                $dirs = [IO.Directory]::GetDirectories($app, '*', 'AllDirectories') | Sort-Object Length -Descending
                foreach ($dir in $dirs) {
                    $relative = $dir.Substring($app.Length + 1)
                    if ($parents.ContainsKey($relative)) { continue }
                    # Loose registration can leave this empty hidden directory.
                    # Assert-OfflineCopy already rejected links and unlisted files.
                    if ($relative -ieq 'microsoft.system.package.metadata' -and
                        ([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::Hidden) -and
                        ![IO.Directory]::GetFileSystemEntries($dir).Length) { continue }
                    throw "Unexpected directory in old layout: $dir"
                }
                # Enumerate physical files, never use paths from the receipt as deletion targets.
                # Retire the manifest first so Windows cannot register this layout
                # during the much longer hash/delete pass over the other files.
                $manifest = [IO.Path]::Combine($app, 'AppxManifest.xml')
                $paths = @(Get-OfflineFiles $app | Sort-Object { $_ -ine $manifest })
            }
        } catch {
            $failures.Add("Skipped $folder. $($_.Exception.Message)")
            continue
        }

        Assert-CleanupActive
        try {
            if (!$appRemoved) {
                if (!$resuming) { [IO.File]::Move($record.Path, $pending) }
                foreach ($path in $paths) {
                    Assert-OfflinePath $path
                    $relative = $path.Substring($app.Length + 1)
                    if (!$files.ContainsKey($relative) -or (Get-FileHash -LiteralPath ('FileSystem::' + $path)).Hash -ine $files[$relative]) {
                        throw 'Old layout changed.'
                    }
                    if ($path -ieq $manifest) { Assert-CleanupActive }
                    [IO.File]::Delete($path)
                    if ($path -ieq $manifest) { Assert-CleanupActive }
                }
                foreach ($dir in $dirs) {
                    Assert-OfflinePath $dir
                    [IO.Directory]::Delete($dir, $false)
                }
                [IO.Directory]::Delete($app, $false)
            }
            Assert-CleanupActive
            [IO.File]::Delete($pending)
            if (![IO.Directory]::GetFileSystemEntries($folder).Length) { [IO.Directory]::Delete($folder, $false) }
            Write-Host "Removed previous managed version $oldVersion."
        } catch [OperationCanceledException] { throw }
        catch {
            $failures.Add("Cleanup incomplete in $folder. $($_.Exception.Message)")
        }
    }
    if ($failures.Count) { throw ($failures -join [Environment]::NewLine) }
}

function Install-OfflineLayout {
    param([string] $Layout, [string] $Dependencies, [string] $Platform, $Info, [xml] $Manifest,
        [switch] $Interactive, [switch] $MigrateLegacy, [switch] $CleanPrevious)

    $identity = $Manifest.Package.Identity
    $version = [version]$identity.Version
    if ($identity.Version -cne $version.ToString(4)) { throw 'Invalid offline package version.' }
    $Layout = [IO.Path]::GetFullPath($Layout).TrimEnd('\')
    $installRoot = [IO.Path]::GetFullPath((Get-OfflineInstallRoot)).TrimEnd('\')
    $versions = [IO.Path]::Combine($installRoot, 'versions')
    $target = [IO.Path]::Combine($versions, "$version-$Platform")
    $destination = [IO.Path]::Combine($target, 'App')
    $lockPath = [IO.Path]::Combine($installRoot, 'install.lock')
    $source = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') + '\'
    if (($installRoot + '\').StartsWith($source, [StringComparison]::OrdinalIgnoreCase) -or
        $source.StartsWith($installRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Extract the ZIP outside the managed Notepads installation folder.'
    }
    $expected = @{}
    foreach ($file in $Info.Files) {
        $path = [IO.Path]::GetFullPath([IO.Path]::Combine($source, $file.Path))
        if ($path.StartsWith($Layout + '\', [StringComparison]::OrdinalIgnoreCase)) {
            $expected.Add($path.Substring($Layout.Length + 1), $file.Sha256)
        }
    }
    if (!$expected.ContainsKey('Notepads.exe') -or !$expected.ContainsKey('AppxManifest.xml')) {
        throw 'Missing required offline application files.'
    }
    # Legacy testers could have picked the new managed root for their original extraction.
    # Even creating the lock inside that ZIP would invalidate its file inventory.
    $prior = Get-OfflineRegistration $Platform $identity.Publisher
    if ($prior) {
        $location = [IO.Path]::GetFullPath($prior.InstallLocation).TrimEnd('\')
        if ($location -ine [IO.Path]::Combine($versions, "$($prior.Version)-$Platform", 'App')) {
            $priorRoot = [IO.Path]::GetDirectoryName([IO.Path]::GetDirectoryName($location))
            if (!$priorRoot) { throw 'Unrecognized legacy registration path.' }
            $priorRoot = $priorRoot.TrimEnd('\') + '\'
            if (($installRoot + '\').StartsWith($priorRoot, [StringComparison]::OrdinalIgnoreCase) -or
                $priorRoot.StartsWith($versions + '\', [StringComparison]::OrdinalIgnoreCase) -or
                $priorRoot.StartsWith($lockPath + '\', [StringComparison]::OrdinalIgnoreCase)) {
                throw 'The original installation overlaps the managed directory. Leave the original folder intact.'
            }
        }
    }
    Assert-OfflinePath $lockPath
    [void][IO.Directory]::CreateDirectory($installRoot)
    $stage = $null
    $lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        $previous = Get-OfflineRegistration $Platform $identity.Publisher
        if ([bool]$previous -ne [bool]$prior -or ($previous -and
            ($previous.InstallLocation -ine $prior.InstallLocation -or $previous.Version -ne $prior.Version))) {
            throw 'The registered application changed. Please retry.'
        }
        Assert-OfflinePath $destination
        if ($CleanPrevious -and (!$previous -or [version]$previous.Version -ne $version)) {
            throw 'Run cleanup only from the currently installed ZIP after verifying your drafts.'
        }
        if ($previous) {
            $old = [IO.Path]::GetFullPath($previous.InstallLocation).TrimEnd('\')
            $oldVersion = [version]$previous.Version
            if ($oldVersion -gt $version) { throw 'Notepads is newer than this ZIP. Downgrades are disabled.' }
            if ($oldVersion -eq $version) {
                if ($old -ine $destination) { throw 'This version is already registered elsewhere. Use a higher version.' }
                $repair = !$CleanPrevious -and [string]$previous.Status -eq 'DependencyIssue'
                if (!$repair) { Assert-OfflineHealthy $previous }
                Assert-OfflineCopy $destination $expected
                $null = Read-OfflineReceipt $target $version $Platform $identity.Publisher -Expected $expected
                if ($repair) {
                    # Windows may already have switched registration. Repair frameworks only,
                    # rechecking the active build before each deployment and health afterwards.
                    foreach ($path in Get-MissingOfflineFrameworkPaths $Manifest $Dependencies $Platform) {
                        $current = Get-OfflineActive $versions $version $Platform $identity.Publisher -ForDependencyRepair
                        if ([string]$current.Status -eq 'Ok') { break }
                        Add-AppxPackage -Path (ConvertTo-DevAppxPath $path)
                    }
                }
                if ($CleanPrevious) { Remove-OfflinePrevious $versions $version $Platform $identity.Publisher }
                return Get-OfflineActive $versions $version $Platform $identity.Publisher
            }
            Assert-OfflinePath $old
            $managed = [IO.Path]::Combine($versions, "$oldVersion-$Platform", 'App')
            if ($old -ieq $managed) {
                $null = Read-OfflineReceipt ([IO.Path]::GetDirectoryName($managed)) $oldVersion $Platform $identity.Publisher
            } else {
                # Only accept the original offline ZIP layout, never a random developer checkout.
                $legacyRoot = [IO.Path]::GetDirectoryName([IO.Path]::GetDirectoryName($old))
                $receipt = [IO.Path]::Combine($legacyRoot, 'bundle.json')
                Assert-OfflinePath $receipt
                if ($old -ine [IO.Path]::Combine($legacyRoot, 'App', $Platform)) {
                    throw 'Unknown development registration. The current installation has been left in place.'
                }
                if (![IO.File]::Exists($receipt)) {
                    throw "Missing legacy bundle.json in $legacyRoot. Restore the original trusted ZIP there without overwriting files. Do not uninstall or reset Notepads."
                }
                $legacy = [IO.File]::ReadAllText($receipt) | ConvertFrom-Json
                if (($legacy.Format -isnot [int] -and $legacy.Format -isnot [long]) -or $legacy.Format -ne 1 -or
                    $legacy.Version -isnot [string] -or $legacy.Version -ne $oldVersion.ToString() -or
                    !(Test-OfflinePlatforms $legacy.Platforms) -or $Platform -notin $legacy.Platforms -or
                    !(Test-OfflineLegacyFiles $old $Platform $legacy.Files)) {
                    throw 'The original offline registration does not match its receipt. Keep the folder intact and check the original trusted ZIP.'
                }
                if (!$MigrateLegacy -and $Interactive) {
                    Write-Host "Legacy Notepads folder: $old"
                    $MigrateLegacy = (Read-Host 'Save and back up drafts first. Type YES to move registration to the new version') -ceq 'YES'
                }
                if (!$MigrateLegacy) { throw 'Legacy migration requires confirmation. Back up first, then run Start.cmd or use -MigrateLegacy.' }
            }
            Assert-OfflineClosed $old
        }

        if (![IO.Directory]::Exists($target)) {
            $stage = [IO.Path]::Combine($versions, '.staging-' + [guid]::NewGuid().ToString('N'))
            $copy = [IO.Path]::Combine($stage, 'App')
            Write-Host "Staging offline files in $stage"
            Assert-OfflinePath $copy
            [void][IO.Directory]::CreateDirectory($copy)
            foreach ($relative in $expected.Keys) {
                $from = [IO.Path]::Combine($Layout, $relative)
                $to = [IO.Path]::Combine($copy, $relative)
                Assert-OfflinePath $from
                Assert-OfflinePath $to
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
                [IO.File]::Copy($from, $to, $false)
            }
            Assert-OfflineCopy $copy $expected
            $record = @{ Format = 1; Version = $version.ToString(); Platform = $Platform; Publisher = $identity.Publisher; Files = $expected }
            [IO.File]::WriteAllText([IO.Path]::Combine($stage, 'offline-install.json'), ($record | ConvertTo-Json -Depth 4))
            Assert-OfflinePath $target
            [IO.Directory]::Move($stage, $target)
            $stage = $null
        }
        # An interrupted install may already have staged a complete copy. Never overwrite it.
        try {
            $null = Read-OfflineReceipt $target $version $Platform $identity.Publisher -Expected $expected
            Assert-OfflineCopy $destination $expected
        } catch {
            throw "$($_.Exception.Message) A copy of $version already exists at $target. Keep it intact. Retry with the exact original ZIP or use a higher version."
        }
        $beforeRegister = {
            # Keep the final registration and process checks after the potentially long hash pass.
            $null = Read-OfflineReceipt $target $version $Platform $identity.Publisher -Expected $expected
            Assert-OfflineCopy $destination $expected
            $current = Get-OfflineRegistration $Platform $identity.Publisher
            if ([bool]$current -ne [bool]$previous -or ($current -and
                ($current.InstallLocation -ine $previous.InstallLocation -or $current.Version -ne $previous.Version))) {
                throw 'The installed Notepads changed while preparing the update. Please try again.'
            }
            if ($current) { Assert-OfflineClosed $current.InstallLocation }
        }
        $null = Register-DevLayout $destination $Dependencies $Platform $identity.Name -BeforeRegister $beforeRegister
        $active = Get-OfflineRegistration $Platform $identity.Publisher
        if (!$active -or [version]$active.Version -ne $version -or $active.InstallLocation.TrimEnd('\') -ine $destination) {
            throw 'The new registration is not active. Keep all files and verify the installed version before retrying.'
        }
        Assert-OfflineHealthy $active
        if ($previous) { Write-Host "Previous files retained at $old. Check your drafts before cleaning up." }
        return $active
    } catch {
        if ($stage -and [IO.Directory]::Exists($stage)) {
            Write-Warning "The incomplete copy was not registered. Check free disk space. Staging folder: $stage"
        }
        throw
    } finally { $lock.Dispose() }
}
