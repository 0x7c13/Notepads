# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Build identity uses content, not mtimes: -NoBuild must never run a stale binary.
. (Join-Path $PSScriptRoot 'DevBuildTools.ps1')

function Get-TestSourceFiles {
    param([string] $Profile)
    $repo = Split-Path $PSScriptRoot -Parent
    $roots = switch ($Profile) {
        'Unit' { @('tests/UnitTests', 'src/Notepads.App/Features/Documents', 'src/Notepads.App/Features/Sessions/Contracts',
            'src/Notepads.App/Features/Sessions/Validation', 'src/Notepads.App/Features/WebSearch', 'src/Notepads.App/Controls/SetsView',
            'src/Notepads.App/Presentation/Controls/Markdown', 'src/Notepads.App/Presentation/Controls/TextEditor') }
        'Headless' { @('tests/IntegrationTests/Headless', 'src/Notepads.App/Features/Documents', 'src/Notepads.App/Features/Sessions',
            'src/Notepads.App/Infrastructure/Diagnostics') }
        'App' { @('src', 'tests/IntegrationTests/App', 'tests/Shared') }
        'Lifecycle' { @('src', 'tests/IntegrationTests/App', 'tests/IntegrationTests/Lifecycle', 'tests/Shared') }
        'Product' { @('src') }
        'NativeDiff' { @('tests/IntegrationTests/Support/NativeDiff.Tests', 'src/Notepads.Editor') }
        'NativeBidi' { @('tests/IntegrationTests/Support/NativeBidi.Tests', 'src/Notepads.Editor') }
        'RegexText' { @('tests/IntegrationTests/Support/RegexText.Tests', 'src/Notepads.Editor') }
        'DragPeer' { @('tests/IntegrationTests/Support/DragDrop.Peer') }
        default { throw "Unknown build profile: $Profile" }
    }
    $files = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $generatedDirectories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    # Legacy VC builds wrote beside the solution/project before _buildUwp was
    # introduced. Scope these paths: architecture folders can also hold real
    # platform sources or assets and must not be excluded by name alone.
    foreach ($relative in @('src', 'src/Notepads.Editor/WinUIEditor')) {
        foreach ($configuration in @('Debug', 'Release', 'Production')) {
            $null = $generatedDirectories.Add([IO.Path]::GetFullPath((Join-Path $repo "$relative/$configuration")))
            foreach ($architecture in @('ARM', 'ARM64', 'x64', 'x86', 'Win32')) {
                $null = $generatedDirectories.Add([IO.Path]::GetFullPath((Join-Path $repo "$relative/$architecture/$configuration")))
            }
        }
    }
    foreach ($relative in @('src/Notepads.Markdown/target',
        'src/Notepads.Markdown/crates/markdown-math/target',
        'src/Notepads.Markdown/scripts/code-syntax-pack/target', 'src/Notepads.Markdown/artifacts',
        'src/Notepads.Markdown/.tools')) {
        $null = $generatedDirectories.Add([IO.Path]::GetFullPath((Join-Path $repo $relative)))
    }
    $markdownSourceRoot = [IO.Path]::GetFullPath((Join-Path $repo 'src/Notepads.Markdown')).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    $generatedNames = @('bin', 'obj', '.git', '.vs', 'packages', '__pycache__', 'TestResults',
        '_buildUwp', '_buildWinUI3', 'Generated Files', 'AppPackages', 'BundleArtifacts')
    $projectInputs = if ($Profile -in @('Headless', 'App', 'Lifecycle')) { @('tests/IntegrationTests/IntegrationTests.csproj', 'tests/IntegrationTests/Directory.Build.props') } else { @() }
    if ($Profile -eq 'Unit') {
        $projectInputs += @('tests/Shared/TestProcessLifetime.cs',
            'src/Notepads.App/Composition/PendingWindowMove.cs',
            'src/Notepads.App/Features/Preferences/EditorFontLocaleResolver.cs',
            'src/Notepads.App/Presentation/Controls/Dialog/DialogQueue.cs',
            'src/Notepads.App/Infrastructure/Diagnostics/ErrorEventName.cs',
            'src/Notepads.App/Infrastructure/Settings/SessionSnapshotSettingStore.cs',
            'src/Notepads.App/Infrastructure/Settings/SearchTemplateValidator.cs')
    }
    if ($Profile -in @('App', 'Lifecycle', 'Product')) { $projectInputs += 'scripts/NativeAot.targets' }
    if ($Profile -in @('App', 'Lifecycle')) { $projectInputs += 'tests/IntegrationTests/Package.appxmanifest' }
    foreach ($relative in (@('Directory.Packages.props', 'global.json', '.editorconfig', 'scripts/TestBuildIdentity.ps1', 'scripts/DevBuildTools.ps1') + $projectInputs)) {
        $path = Join-Path $repo $relative
        if (Test-Path -LiteralPath ('FileSystem::' + $path) -PathType Leaf) { $null = $files.Add([IO.Path]::GetFullPath($path)) }
    }
    $pending = [Collections.Generic.Stack[string]]::new()
    foreach ($relative in $roots) { $pending.Push((Join-Path $repo $relative)) }
    while ($pending.Count) {
        $directory = $pending.Pop()
        if (!(Test-Path -LiteralPath ('FileSystem::' + $directory) -PathType Container)) { throw "Missing source directory: $directory" }
        foreach ($entry in Get-ChildItem -LiteralPath ('FileSystem::' + $directory) -Force) {
            # Cargo src/bin directories contain checked-in binary entry points.
            # Keep them while still omitting generated bin outputs elsewhere.
            $sourceBin = $entry.PSIsContainer -and $entry.Name -eq 'bin' -and
                [IO.Path]::GetFileName($directory) -eq 'src' -and
                $entry.FullName.StartsWith($markdownSourceRoot, [StringComparison]::OrdinalIgnoreCase)
            if ($entry.PSIsContainer -and (($entry.Name -in $generatedNames -and !$sourceBin) -or $generatedDirectories.Contains($entry.FullName))) { continue }
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Source fingerprint refuses a reparse point: $($entry.FullName)" }
            if ($entry.PSIsContainer) { $pending.Push($entry.FullName) }
            elseif ($entry.Name -notin @('.git', '.DS_Store')) { $null = $files.Add($entry.FullName) }
        }
    }
    return @($files | Sort-Object)
}

function Get-TestSourceHashes {
    param([string] $Profile)
    $repo = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent)).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    $hashes = [ordered]@{}
    foreach ($path in Get-TestSourceFiles $Profile) {
        $hashes[$path.Substring($repo.Length).Replace('\', '/')] = (Get-FileHash -LiteralPath ('FileSystem::' + $path) -Algorithm SHA256).Hash
    }
    return $hashes
}

function Assert-TestMarkdownRecipe {
    param([object[]] $Payload)
    $required = @('Notepads.Markdown.dll', 'Notepads.Markdown.winmd', 'Notepads.Markdown.pri',
        'Notepads.Markdown/Themes/Generic.xaml')
    # Debug Build recipes retain the managed projection; published AOT recipes
    # compile it into the host. Both use the same native component and template.
    $allowed = @($required) + @('Notepads.Markdown.Projection.dll')
    $packagePaths = [Collections.Generic.List[string]]::new()
    foreach ($item in $Payload) {
        $relative = ([string]$item.PackagePath).Replace('\', '/')
        # The staging copy uses Windows paths. Refuse traversal, rooted paths,
        # invalid characters and aliases before they can hide a module asset.
        if ([string]::IsNullOrWhiteSpace($relative) -or
            $relative -match '^/|[\x00-\x1f:"<>|?*]|//|(^|/)[.]{1,2}(/|$)|(^|/)[^/]*[. ](/|$)|/$') {
            throw "Invalid app recipe package path: $relative."
        }
        $packagePaths.Add($relative)
    }
    foreach ($relative in $required) {
        $matchingAssets = @($packagePaths | Where-Object { $_ -ieq $relative })
        if ($matchingAssets.Count -ne 1) { throw "The source Markdown recipe requires one $relative; found $($matchingAssets.Count)." }
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($relative in $packagePaths) {
        if (!$seen.Add($relative)) { throw "Duplicate app recipe package path: $relative." }
        if ($relative -match '^Notepads[.]Markdown([./]|$)' -and $relative -notin $allowed) {
            throw "Unexpected source Markdown recipe asset: $relative. Update the module deployment contract before packaging new assets."
        }
    }
}

function Get-TestArtifactFiles {
    param([string] $Profile, [string] $Configuration, [string] $Platform)
    $repo = Split-Path $PSScriptRoot -Parent
    $runtime = 'win-' + $Platform.ToLowerInvariant()
    $root = switch ($Profile) {
        'Unit' { Join-Path $repo "tests/UnitTests/bin/$Configuration/net10.0" }
        'Headless' { Join-Path $repo "tests/IntegrationTests/bin/Headless/$Configuration/net10.0" }
        'App' { Join-Path $repo "tests/IntegrationTests/bin/App/$Platform/$Configuration/net10.0-windows10.0.26100.0/$runtime" }
        'Lifecycle' { Join-Path $repo "tests/IntegrationTests/bin/Lifecycle/$Platform/$Configuration/net10.0-windows10.0.26100.0/$runtime" }
        'Product' { Join-Path $repo "src/Notepads.App/obj/$Platform/$Configuration/net10.0-windows10.0.26100.0/$runtime" }
        'NativeDiff' { Join-Path $repo "tests/IntegrationTests/Support/NativeDiff.Tests/bin/x64/$Configuration" }
        'NativeBidi' { Join-Path $repo "tests/IntegrationTests/Support/NativeBidi.Tests/bin/x64/$Configuration" }
        'RegexText' { Join-Path $repo "tests/IntegrationTests/Support/RegexText.Tests/bin/x64/$Configuration" }
        'DragPeer' { Join-Path $repo "tests/IntegrationTests/Support/DragDrop.Peer/bin/$Configuration/net10.0-windows/$runtime" }
        default { throw "Unknown artifact profile: $Profile" }
    }
    if ($Profile -eq 'Product') {
        $assembly = Join-Path $root 'Notepads.dll'
        if (!(Test-Path -LiteralPath ('FileSystem::' + $assembly))) { throw "Missing compiled product assembly: $assembly" }
        return @($assembly)
    }
    if ($Profile -in @('App', 'Lifecycle')) {
        $recipePath = Join-Path $root 'IntegrationTests.build.appxrecipe'
        if (!(Test-Path -LiteralPath ('FileSystem::' + $recipePath))) { throw "Missing app recipe: $recipePath" }
        [xml] $recipe = Get-Content -LiteralPath ('FileSystem::' + $recipePath)
        $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $null = $paths.Add($recipePath)
        $payload = [Collections.Generic.List[object]]::new()
        foreach ($group in $recipe.Project.ItemGroup) {
            foreach ($file in $group.ChildNodes) {
                if (!$file.PackagePath -or !$file.Include) { continue }
                $path = [IO.Path]::GetFullPath([Uri]::UnescapeDataString($file.Include))
                if (!(Test-Path -LiteralPath ('FileSystem::' + $path) -PathType Leaf)) { throw "Missing packaged artifact: $path" }
                $null = $paths.Add($path)
                $payload.Add([pscustomobject]@{ PackagePath = ([string]$file.PackagePath).Replace('\', '/'); FullPath = $path })
            }
        }
        Assert-TestMarkdownRecipe $payload.ToArray()
        if ($paths.Count -lt 2) { throw 'The app recipe has no package payload.' }
        return @($paths | Sort-Object)
    }
    if (!(Test-Path -LiteralPath ('FileSystem::' + $root) -PathType Container)) { throw "Missing built output: $root" }
    $files = @(Get-ChildItem -Force -LiteralPath ('FileSystem::' + $root) -File -Recurse | ForEach-Object FullName | Sort-Object)
    if (!$files.Count) { throw "Empty built output: $root" }
    return $files
}

function Get-TestIdentityPath {
    param([string] $Profile, [string] $Configuration, [string] $Platform)
    $repo = Split-Path $PSScriptRoot -Parent
    return Join-Path $repo "artifacts/test-builds/$Profile-$Configuration-$Platform.json"
}

function Write-TestBuildIdentity {
    param([string] $Profile, [string] $Configuration, [string] $Platform, $BeforeSources)
    $sources = Get-TestSourceHashes $Profile
    if (!$BeforeSources -or ($BeforeSources | ConvertTo-Json -Compress -Depth 3) -cne ($sources | ConvertTo-Json -Compress -Depth 3)) {
        throw 'Source inputs changed during the build; no reusable build identity was published. Rebuild after edits finish.'
    }
    $artifacts = [ordered]@{}
    foreach ($file in Get-TestArtifactFiles $Profile $Configuration $Platform) {
        $artifacts[[IO.Path]::GetFullPath($file)] = (Get-FileHash -LiteralPath ('FileSystem::' + $file) -Algorithm SHA256).Hash
    }
    $runtime = if ($Profile -in @('App', 'Lifecycle', 'Product', 'DragPeer')) { 'win-' + $Platform.ToLowerInvariant() } else { 'portable-or-x64-helper' }
    $repo = Split-Path $PSScriptRoot -Parent
    $sdk = Get-DevDotnetSdkVersion $repo
    $document = [ordered]@{
        Schema = 2; Profile = $Profile; Configuration = $Configuration; Platform = $Platform; Runtime = $runtime
        Sdk = $sdk; CreatedUtc = [DateTime]::UtcNow.ToString('O'); Sources = $sources; Artifacts = $artifacts
    }
    $path = Get-TestIdentityPath $Profile $Configuration $Platform
    New-Item -ItemType Directory -Path ('FileSystem::' + (Split-Path $path)) -Force | Out-Null
    $temporary = $path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $document | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath ('FileSystem::' + $temporary) -Encoding utf8
    Move-Item -LiteralPath ('FileSystem::' + $temporary) -Destination ('FileSystem::' + $path) -Force
    return $path
}

function Assert-TestBuildIdentity {
    param([string] $Profile, [string] $Configuration, [string] $Platform)
    $path = Get-TestIdentityPath $Profile $Configuration $Platform
    if (!(Test-Path -LiteralPath ('FileSystem::' + $path))) { throw "No verified build identity exists. Run scripts/Test.ps1 without -NoBuild first: $path" }
    $identity = Get-Content -LiteralPath ('FileSystem::' + $path) -Raw | ConvertFrom-Json
    $repo = Split-Path $PSScriptRoot -Parent
    $sdk = Get-DevDotnetSdkVersion $repo
    if ($identity.Schema -ne 2 -or $identity.Profile -ne $Profile -or $identity.Configuration -ne $Configuration -or $identity.Platform -ne $Platform -or
        $identity.Sdk -ne $sdk) { throw 'Build profile, configuration, platform or SDK does not match the reusable output.' }
    $sources = Get-TestSourceHashes $Profile
    $saved = @($identity.Sources.PSObject.Properties)
    if ($saved.Count -ne $sources.Count) { throw 'The source file set changed since the build; rebuild before testing.' }
    foreach ($entry in $saved) {
        if (!$sources.Contains($entry.Name) -or $sources[$entry.Name] -cne $entry.Value) { throw "Source changed since build: $($entry.Name)" }
    }
    $files = @(Get-TestArtifactFiles $Profile $Configuration $Platform)
    $artifacts = @($identity.Artifacts.PSObject.Properties)
    if ($files.Count -ne $artifacts.Count) { throw 'The built artifact set changed; rebuild before testing.' }
    $current = [Collections.Generic.HashSet[string]]::new([string[]]$files, [StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $artifacts) {
        if (!$current.Contains($entry.Name) -or !(Test-Path -LiteralPath ('FileSystem::' + $entry.Name) -PathType Leaf) -or
            (Get-FileHash -LiteralPath ('FileSystem::' + $entry.Name) -Algorithm SHA256).Hash -cne $entry.Value) { throw "Built artifact changed: $($entry.Name)" }
    }
    return $path
}
