# ---------------------------------------------------------------------------------------------
#  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
#  See LICENSE.txt in the project root for license information.
# ---------------------------------------------------------------------------------------------

# Exact source admission/IO boundaries only; no package registration, tool launch or UI.
param([Parameter(Mandatory)][string] $EvidenceRoot, [string] $SourceRoot = '', [string] $BaselineRoot = '')
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 6) {
    Import-Module ('FileSystem::' + ((Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1') -replace '([`*?\[\]])', '`$1')) -Force
}
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
. (Join-Path $repo 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
$EvidenceRoot = Resolve-OrdinaryFileSystemPath $EvidenceRoot
if (!$SourceRoot) { $SourceRoot = 'FileSystem::' + $repo }
if (!$BaselineRoot) { $BaselineRoot = 'FileSystem::' + $repo }
$SourceRoot = Resolve-OrdinaryFileSystemPath $SourceRoot
$BaselineRoot = Resolve-OrdinaryFileSystemPath $BaselineRoot
function Get-AdmissionSource([string] $Relative) {
    $candidate = [IO.Path]::Combine($SourceRoot, $Relative)
    if ([IO.File]::Exists($candidate)) { return $candidate }
    return [IO.Path]::Combine($BaselineRoot, $Relative)
}
. (Get-AdmissionSource 'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
$checks = [Collections.Generic.List[object]]::new()
$sources = [Collections.Generic.List[object]]::new()
function Add-AdmissionCheck([bool] $Condition, [string] $Description, $Details = $null) {
    if (!$Condition) { throw $Description }
    $checks.Add([pscustomobject]@{ Name=$Description;Details=$Details })
}
$normalizerFunctions=@()
foreach($definition in @(
    @{File='scripts/DevBuildTools.ps1';Function='Resolve-DevFileSystemPath'},
    @{File='scripts/Backup-Source.ps1';Function='Resolve-BackupFileSystemPath'},
    @{File='src/Notepads.Markdown/scripts/Test-FixedAssets.ps1';Function='Resolve-FixedAssetFileSystemPath'}
)){
    $normalizerSource=Get-AdmissionSource $definition.File
    $normalizerAst=[Management.Automation.Language.Parser]::ParseFile($normalizerSource,[ref]$null,[ref]$null)
    $normalizerFunction=$normalizerAst.Find({param($node)$node-is[Management.Automation.Language.FunctionDefinitionAst]-and$node.Name-ceq$definition.Function},$false)
    if(!$normalizerFunction){throw 'Missing standalone ordinary-namespace resolver.'}
    . ([scriptblock]::Create($normalizerFunction.Extent.Text))
    $normalizerFunctions+=$definition.Function
    $sources.Add([pscustomobject]@{Path=$definition.File;Actual=$normalizerSource;SHA256=(Get-FileHash -LiteralPath ('FileSystem::'+$normalizerSource)).Hash})
}
$capsules = @()
foreach ($definition in @(
    @{File='src/Notepads.Markdown/scripts/RustToolchain.ps1';Owner='RustPolicy';Parameter='ModuleRoot'},
    @{File='scripts/Test-Localization.ps1';Owner='Localization';Parameter='StringsRoot'},
    @{File='scripts/IsolatedTestPackage.ps1';Owner='IsolatedLayout';Parameter='SourceLayout'},
    @{File='scripts/Test-EditorDragDrop.ps1';Owner='DragDropLayout';Parameter='SourceLayout'}
)) {
    $sourcePath=Get-AdmissionSource $definition.File
    $sources.Add([pscustomobject]@{Path=$definition.File;Actual=$sourcePath;SHA256=(Get-FileHash -LiteralPath ('FileSystem::'+$sourcePath)).Hash})
    $ast=[Management.Automation.Language.Parser]::ParseFile($sourcePath,[ref]$null,[ref]$null)
    switch($definition.Owner) {
        RustPolicy {
            $function=$ast.Find({param($node)$node-is[Management.Automation.Language.FunctionDefinitionAst]-and$node.Name-ceq'Read-MarkdownRustPolicy'},$false)
            . ([scriptblock]::Create($function.Extent.Text))
            $statement=@($function.Body.EndBlock.Statements|Where-Object{$_-is[Management.Automation.Language.AssignmentStatementAst]-and$_.Left.Extent.Text-ceq'$nativeRoot'})
            $body=$statement[0].Extent.Text;$result='$nativeRoot'
        }
        Localization {
            $statement=@($ast.EndBlock.Statements|Where-Object{$_-is[Management.Automation.Language.AssignmentStatementAst]-and$_.Left.Extent.Text-ceq'$StringsRoot'-and$_.Right.Extent.Text.Contains('Resolve-FileSystemDirectoryPath')})
            $body=$statement[0].Extent.Text;$result='$StringsRoot'
        }
        IsolatedLayout {
            $function=$ast.Find({param($node)$node-is[Management.Automation.Language.FunctionDefinitionAst]-and$node.Name-ceq'Start-IsolatedTestPackage'},$false)
            $statement=@($function.Body.EndBlock.Statements|Where-Object{$_-is[Management.Automation.Language.IfStatementAst]-and$_.Extent.Text.Contains('Resolve-FileSystemDirectoryPath $SourceLayout')})
            $body=$statement[0].Extent.Text;$result='$SourceLayout'
        }
        DragDropLayout {
            $statement=@($ast.FindAll({param($node)$node-is[Management.Automation.Language.AssignmentStatementAst]-and$node.Left.Extent.Text-ceq'$sourceDirectory'-and$node.Right.Extent.Text.Contains('Resolve-FileSystemDirectoryPath')},$true))
            $body=$statement[0].Extent.Text;$result='$sourceDirectory'
        }
    }
    if($statement.Count-ne1){throw ('Missing unique actual admission: '+$definition.Owner)}
    $capsules += [pscustomobject]@{Owner=$definition.Owner;Block=[scriptblock]::Create('param([string] $'+$definition.Parameter+')'+[Environment]::NewLine+$body+[Environment]::NewLine+$result)}
}
$root=[IO.Path]::GetFullPath($EvidenceRoot)
[void][IO.Directory]::CreateDirectory($root)
$processRoot=[IO.Path]::Combine($root,'process')
[void][IO.Directory]::CreateDirectory([IO.Path]::Combine($processRoot,'module'))
[IO.File]::WriteAllText([IO.Path]::Combine($processRoot,'module/marker.txt'),'PROCESS')
[IO.File]::WriteAllText([IO.Path]::Combine($processRoot,'module/rust-toolchain.toml'),'channel = "9.8.7"')
$oldLocation=Get-Location;$oldProcess=[Environment]::CurrentDirectory
try {
    foreach($context in @('ordinary','direct','ordinary[1]','direct[1]','extended','extended[1]','registry','shadow[1]')) {
        & {
            $locationRoot=[IO.Path]::Combine($root,$context)
            $module=[IO.Path]::Combine($locationRoot,'module')
            $tickDirectory=[IO.Path]::Combine($locationRoot,'tick`[1]')
            $plainDirectory=[IO.Path]::Combine($locationRoot,'tick[1]')
            foreach($directory in @($module,$tickDirectory,$plainDirectory)) {
                [void][IO.Directory]::CreateDirectory($directory)
                [IO.File]::WriteAllText([IO.Path]::Combine($directory,'marker.txt'),$(if($directory-ceq$plainDirectory){'WRONG-SIBLING'}else{'CURRENT'}))
                [IO.File]::WriteAllText([IO.Path]::Combine($directory,'rust-toolchain.toml'),'channel = "1.2.3"')
            }
            [IO.File]::WriteAllText([IO.Path]::Combine($locationRoot,'marker.txt'),'PARENT')
            $driveName='AdmissionFixture'+[Guid]::NewGuid().ToString('N').Substring(0,6)
            New-PSDrive -Name $driveName -PSProvider FileSystem -Root $locationRoot -Scope Local|Out-Null
            Set-Location -LiteralPath ($driveName+':\')
            if($context.StartsWith('direct',[StringComparison]::Ordinal)-or$context-eq'shadow[1]'){Set-Location -LiteralPath ('FileSystem::'+$locationRoot)}
            elseif($context.StartsWith('extended',[StringComparison]::Ordinal)){Set-Location -LiteralPath ('FileSystem::\\?\'+$locationRoot)}
            elseif($context-eq'registry'){Set-Location -LiteralPath 'HKLM:\SOFTWARE'}
            # The newly created fixture drive always represents its root here.
            (Get-PSDrive -Name $driveName).CurrentLocation = ''
            [Environment]::CurrentDirectory=$processRoot
            $shadowCreated=$false
            try {
                if($context-eq'shadow[1]'){
                    $shadowRoot=[IO.Path]::Combine($locationRoot,'shadow')
                    [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($shadowRoot,'module'))
                    [IO.File]::WriteAllText([IO.Path]::Combine($shadowRoot,'module/marker.txt'),'SHADOW')
                    New-PSDrive -Name C -PSProvider FileSystem -Root $shadowRoot -Scope Local|Out-Null
                    $shadowCreated=$true
                }
                $moduleNativeRoot=[IO.Path]::GetPathRoot($module)
                $rootRelativeModule='\'+$module.Substring($moduleNativeRoot.Length)
                $forms=@('FileSystem::module','FileSystem::.\module','Microsoft.PowerShell.Core\FileSystem::module',
                    ('FileSystem::'+$driveName+':module'),('FileSystem::'+$driveName+':\module'),
                    ('FileSystem::'+$module),($driveName+':\module'),('FileSystem::'+$rootRelativeModule))
                if($context-ne'registry'){$forms=@('module','.\module')+$forms}
                foreach($capsule in $capsules){
                    foreach($inputPath in $forms){
                        $actual=&$capsule.Block $inputPath
                        $marker=[IO.File]::ReadAllText([IO.Path]::Combine($actual,'marker.txt'))
                        Add-AdmissionCheck ([IO.Path]::GetFullPath($actual)-ieq[IO.Path]::GetFullPath($module)-and$marker-ceq'CURRENT') ('Exact directory identity '+$context+'/'+$capsule.Owner+'/'+$inputPath) $actual
                        if($capsule.Owner-eq'RustPolicy'){
                            Add-AdmissionCheck ((Read-MarkdownRustPolicy $inputPath).Channel-ceq'1.2.3') ('Actual policy file '+$context+'/'+$inputPath)
                            foreach($normalizerFunctionName in $normalizerFunctions){
                                $standaloneNative=&$normalizerFunctionName $inputPath
                                Add-AdmissionCheck ([IO.Path]::GetFullPath($standaloneNative)-ieq[IO.Path]::GetFullPath($actual)) ('Standalone canonical parity '+$context+'/'+$normalizerFunctionName+'/'+$inputPath)
                            }
                        }
                    }
                    $actual=&$capsule.Block ('FileSystem::'+$tickDirectory)
                    Add-AdmissionCheck ($actual-ceq$tickDirectory-and[IO.File]::ReadAllText([IO.Path]::Combine($actual,'marker.txt'))-ceq'CURRENT') ('Literal backtick identity '+$context+'/'+$capsule.Owner)
                }
                if($context.StartsWith('extended',[StringComparison]::Ordinal)){
                    Set-Location -LiteralPath ('FileSystem::\\?\'+$module)
                    foreach($capsule in $capsules){foreach($inputPath in @('..','FileSystem::..')){
                        $actual=&$capsule.Block $inputPath
                        Add-AdmissionCheck ([IO.Path]::GetFullPath($actual)-ieq[IO.Path]::GetFullPath($locationRoot)) ('Extended direct parent '+$capsule.Owner+'/'+$inputPath)
                    }}
                }
                if($shadowCreated){foreach($capsule in $capsules){
                    $actual=&$capsule.Block 'C:\module'
                    Add-AdmissionCheck ([IO.File]::ReadAllText([IO.Path]::Combine($actual,'marker.txt'))-ceq'SHADOW') ('User C drive maps once '+$capsule.Owner)
                }}
            }
            finally{if($shadowCreated){Remove-PSDrive -Name C -Scope Local -Force};Remove-PSDrive -Name $driveName -Scope Local -Force}
        }
    }
    Set-Location -LiteralPath ('FileSystem::'+$root)
    foreach($capsule in $capsules){
        foreach($invalidPath in @('   ','FileSystem::','FileSystem::   ','Microsoft.PowerShell.Core\FileSystem::',
            'Microsoft.PowerShell.Core\FileSystem::   ','\\','\\server','\\server\','FileSystem::\\server','\\.\C:\fixture',
            'FileSystem::\\.\C:\fixture','\\?\GLOBALROOT\Device\fixture')){
            & {
                $ioProbe=[pscustomobject]@{Hits=0}
                function Get-Item {[CmdletBinding()]param([string]$LiteralPath,[switch]$Force)$ioProbe.Hits++;throw 'Unexpected native directory IO'}
                if($invalidPath-ceq'   '){
                    try{Resolve-FileSystemDirectoryPath ('FileSystem::'+$root)|Out-Null}catch{}
                    Add-AdmissionCheck ($ioProbe.Hits-eq1) ('Positive no-IO seam control '+$capsule.Owner)
                    $ioProbe.Hits=0
                }
                $failure=$null
                try{&$capsule.Block $invalidPath|Out-Null}catch{$failure=$_}
                Add-AdmissionCheck ($failure-and$failure.Exception.Message-like'*requires a filesystem directory*'-and$ioProbe.Hits-eq0) ('Early namespace rejection '+$capsule.Owner+'/'+$invalidPath) $failure.Exception.Message
            }
        }
    }
    foreach($capsule in @($capsules|Where-Object{$_.Owner-in@('RustPolicy','Localization')})){
        $failure=$null;try{&$capsule.Block ''|Out-Null}catch{$failure=$_}
        Add-AdmissionCheck ($failure-and$failure.Exception.Message-like'*requires a filesystem directory*') ('Explicit empty required directory rejects '+$capsule.Owner)
    }
    $optionalLayout=@($capsules|Where-Object Owner -eq 'IsolatedLayout')[0]
    Add-AdmissionCheck ([string]::IsNullOrEmpty((&$optionalLayout.Block ''))) 'Optional empty SourceLayout keeps the default package-layout branch'
    $dragAst=[Management.Automation.Language.Parser]::ParseFile((Get-AdmissionSource 'scripts/Test-EditorDragDrop.ps1'),[ref]$null,[ref]$null)
    $dragGuard=@($dragAst.FindAll({param($node)$node-is[Management.Automation.Language.IfStatementAst]-and$node.Clauses[0].Item1.Extent.Text-ceq'$SourceLayout'-and$node.Extent.Text.Contains('Resolve-FileSystemDirectoryPath $SourceLayout')},$true))
    if($dragGuard.Count-ne1){throw 'Missing optional explicit source-layout guard.'}
    & {$SourceLayout='';$condition=. ([scriptblock]::Create($dragGuard[0].Clauses[0].Item1.Extent.Text));Add-AdmissionCheck (!$condition) 'Optional empty drag source skips explicit directory admission'}
    $providerHomePath=Resolve-FileSystemDirectoryPath '~'
    Add-AdmissionCheck ([IO.Path]::GetFullPath($providerHomePath)-ieq[IO.Path]::GetFullPath((Get-PSProvider FileSystem).Home)) 'Provider Home directory metadata preserves expansion'

    # The policy helper stays independently usable with its adjacent module files.
    & {
        $standaloneModule=[IO.Path]::Combine($root,'standalone-module[1]')
        $standaloneScripts=[IO.Path]::Combine($standaloneModule,'scripts')
        [void][IO.Directory]::CreateDirectory($standaloneScripts)
        foreach($filename in @('RustToolchain.ps1','FileSystemPaths.ps1')){
            [IO.File]::Copy((Get-AdmissionSource ('src/Notepads.Markdown/scripts/'+$filename)),[IO.Path]::Combine($standaloneScripts,$filename))
        }
        [IO.File]::WriteAllText([IO.Path]::Combine($standaloneModule,'rust-toolchain.toml'),'channel = "4.5.6"')
        . ([IO.Path]::Combine($standaloneScripts,'RustToolchain.ps1'))
        Add-AdmissionCheck ((Read-MarkdownRustPolicy ('FileSystem::'+$standaloneModule)).Channel-ceq'4.5.6') 'Copied module-local Rust policy/helper work without DevBuildTools or a repository parent'
    }
    # Preserve the existing engine's ADS capability; no new blanket colon ban.
    $adsSpelling='FileSystem::'+[IO.Path]::Combine($root,'owned.txt')+':stream'
    $sharedAds=$null;$sharedAdsError=$null
    try{$sharedAds=Resolve-OrdinaryFileSystemPath $adsSpelling}catch{$sharedAdsError=$_.Exception.GetType().FullName}
    foreach($normalizerFunctionName in $normalizerFunctions){
        $standaloneAds=$null;$standaloneAdsError=$null
        try{$standaloneAds=&$normalizerFunctionName $adsSpelling}catch{$standaloneAdsError=$_.Exception.GetType().FullName}
        Add-AdmissionCheck ($sharedAds-ceq$standaloneAds-and$sharedAdsError-ceq$standaloneAdsError) ('ADS lexical capability parity without native stream IO '+$normalizerFunctionName)
    }

    # Exercise the real leaf admissions without invoking hosted registration or builds.
    $leafCapsules=@()
    foreach($definition in @(
        @{File='scripts/Test-PackagedApp.ps1';Owner='Package';Parameter='PackagePath'},
        @{File='scripts/Test.ps1';Owner='LongLineRunner';Parameter='LongLineInputPath'},
        @{File='scripts/Test-IsolatedUwp.ps1';Owner='LongLineIsolated';Parameter='LongLineInputPath'}
    )){
        $leafSource=Get-AdmissionSource $definition.File
        $leafAst=[Management.Automation.Language.Parser]::ParseFile($leafSource,[ref]$null,[ref]$null)
        if($definition.Owner-eq'Package'){
            $statement=@($leafAst.EndBlock.Statements|Where-Object{$_-is[Management.Automation.Language.AssignmentStatementAst]-and$_.Left.Extent.Text-ceq'$sourcePackage'-and$_.Right.Extent.Text.Contains('Resolve-FileSystemLeafPath')})
            $leafResult='$sourcePackage'
            $artifactAssignment=@($leafAst.EndBlock.Statements|Where-Object{$_-is[Management.Automation.Language.AssignmentStatementAst]-and$_.Left.Extent.Text-ceq'$root'})
            Add-AdmissionCheck ($statement.Count-eq1-and$artifactAssignment.Count-eq1-and$statement[0].Extent.EndOffset-lt$artifactAssignment[0].Extent.StartOffset) 'Package leaf admission precedes artifact creation'
        }else{
            $statement=@($leafAst.EndBlock.Statements|Where-Object{$_-is[Management.Automation.Language.IfStatementAst]-and$_.Clauses[0].Item1.Extent.Text-ceq'$LongLineInputPath'-and$_.Extent.Text.Contains('Resolve-FileSystemLeafPath')})
            $leafResult='$LongLineInputPath'
        }
        if($statement.Count-ne1){throw 'Missing exact owning leaf admission.'}
        $leafCapsules += [pscustomobject]@{Owner=$definition.Owner;Block=[scriptblock]::Create('param([string] $'+$definition.Parameter+')'+[Environment]::NewLine+$statement[0].Extent.Text+[Environment]::NewLine+$leafResult)}
        $sources.Add([pscustomobject]@{Path=$definition.File;Actual=$leafSource;SHA256=(Get-FileHash -LiteralPath ('FileSystem::'+$leafSource)).Hash})
    }
    $leafLocation=[IO.Path]::Combine($root,'leaf-location[1]')
    $leafProcess=[IO.Path]::Combine($root,'leaf-process')
    foreach($directory in @($leafLocation,$leafProcess)){[void][IO.Directory]::CreateDirectory($directory)}
    foreach($directory in @($leafLocation,$leafProcess)){
        [IO.File]::WriteAllText([IO.Path]::Combine($directory,'input.html'),$(if($directory-ceq$leafLocation){'CURRENT'}else{'PROCESS'}))
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    foreach($directory in @($leafLocation,$leafProcess)){
        $fixtureZip=[IO.Compression.ZipFile]::Open([IO.Path]::Combine($directory,'input.msixupload'),'Create')
        try{$entry=$fixtureZip.CreateEntry('marker.txt');$writer=[IO.StreamWriter]::new($entry.Open());try{$writer.Write($(if($directory-ceq$leafLocation){'CURRENT'}else{'PROCESS'}))}finally{$writer.Dispose()}}finally{$fixtureZip.Dispose()}
    }
    $Suite='Integration';$selected=@('LongLinePerformance');$LeaseProbe=$false;$TestArguments=@('--long-line-scroll')
    Set-Location -LiteralPath ('FileSystem::'+$leafLocation)
    [Environment]::CurrentDirectory=$leafProcess
    $leafDrive='AdmissionLeaf'+[Guid]::NewGuid().ToString('N').Substring(0,6)
    New-PSDrive -Name $leafDrive -PSProvider FileSystem -Root $leafLocation -Scope Local|Out-Null
    try{
        foreach($capsule in $leafCapsules){
            $filename=if($capsule.Owner-eq'Package'){'input.msixupload'}else{'input.html'}
            $expectedFile=[IO.Path]::Combine($leafLocation,$filename)
            foreach($inputPath in @($filename,('FileSystem::'+$filename),('FileSystem::.\'+$filename),('Microsoft.PowerShell.Core\FileSystem::'+$filename),('FileSystem::'+$leafDrive+':'+$filename),('FileSystem::'+$expectedFile),($leafDrive+':\'+$filename))){
                $actual=&$capsule.Block $inputPath
                Add-AdmissionCheck ($actual-ceq$expectedFile) ('Exact leaf identity '+$capsule.Owner+'/'+$inputPath)
                if($capsule.Owner-eq'Package'){
                    $sourcePackage=$actual
                    $packageAst=[Management.Automation.Language.Parser]::ParseFile((Get-AdmissionSource 'scripts/Test-PackagedApp.ps1'),[ref]$null,[ref]$null)
                    $hashCommand=@($packageAst.FindAll({param($node)$node-is[Management.Automation.Language.CommandAst]-and$node.GetCommandName()-ceq'Get-FileHash'-and$node.Extent.Text.Contains('$sourcePackage')},$true))
                    $openCommand=@($packageAst.FindAll({param($node)$node-is[Management.Automation.Language.AssignmentStatementAst]-and$node.Left.Extent.Text-ceq'$archive'-and$node.Right.Extent.Text.Contains('OpenRead($sourcePackage)')},$true))
                    if($hashCommand.Count-ne1-or$openCommand.Count-ne1){throw 'Missing actual package hash/open boundaries.'}
                    $actualHash=(. ([scriptblock]::Create($hashCommand[0].Extent.Text))).Hash
                    . ([scriptblock]::Create($openCommand[0].Extent.Text))
                    try{$reader=[IO.StreamReader]::new($archive.GetEntry('marker.txt').Open());try{$zipMarker=$reader.ReadToEnd()}finally{$reader.Dispose()}}finally{$archive.Dispose()}
                    $validatorPath='FileSystem::'+$sourcePackage
                    Add-AdmissionCheck ($actualHash-ceq(Get-FileHash -LiteralPath ('FileSystem::'+$expectedFile)).Hash-and$zipMarker-ceq'CURRENT'-and(Resolve-DevFileSystemPath $validatorPath)-ceq$expectedFile) ('Actual package hash/validator/open share one native archive '+$inputPath)
                }
            }
            $directoryInput=[IO.Path]::Combine($leafLocation,'directory.msixupload')
            [void][IO.Directory]::CreateDirectory($directoryInput)
            foreach($badLeaf in @('Env:\TEMP',('FileSystem::'+$directoryInput),('FileSystem::'+[IO.Path]::Combine($leafLocation,'missing')))){
                $failure=$null;try{&$capsule.Block $badLeaf|Out-Null}catch{$failure=$_}
                Add-AdmissionCheck ([bool]$failure) ('Leaf rejects directory/missing/provider '+$capsule.Owner+'/'+$badLeaf) $failure.Exception.Message
            }
        }
        & {
            $leafShadow=[IO.Path]::Combine($leafLocation,'shadow')
            [void][IO.Directory]::CreateDirectory($leafShadow)
            New-PSDrive -Name C -PSProvider FileSystem -Root $leafShadow -Scope Local|Out-Null
            try{
                $runnerLeaf=@($leafCapsules|Where-Object Owner -eq 'LongLineRunner')[0]
                $isolatedLeaf=@($leafCapsules|Where-Object Owner -eq 'LongLineIsolated')[0]
                $runnerAst=[Management.Automation.Language.Parser]::ParseFile((Get-AdmissionSource 'scripts/Test.ps1'),[ref]$null,[ref]$null)
                $caller=@($runnerAst.FindAll({param($node)$node-is[Management.Automation.Language.AssignmentStatementAst]-and$node.Left.Extent.Text-ceq'$parameters.LongLineInputPath'},$true))
                if($caller.Count-ne1){throw 'Missing actual internal long-line argument producer.'}
                $LongLineInputPath=&$runnerLeaf.Block ('FileSystem::'+[IO.Path]::Combine($leafLocation,'input.html'))
                $parameters=@{}
                . ([scriptblock]::Create($caller[0].Extent.Text))
                $actual=&$isolatedLeaf.Block $parameters.LongLineInputPath
                Add-AdmissionCheck ($actual-ceq$LongLineInputPath-and$parameters.LongLineInputPath-ceq('FileSystem::'+$LongLineInputPath)) 'Internal long-line native argument is not mapped through C again'
                $isolatedAst=[Management.Automation.Language.Parser]::ParseFile((Get-AdmissionSource 'scripts/Test-IsolatedUwp.ps1'),[ref]$null,[ref]$null)
                $hashAssignments=@($isolatedAst.FindAll({param($node)$node-is[Management.Automation.Language.AssignmentStatementAst]-and$node.Left.Extent.Text-in@('$sourceHash','$stagedHash')},$true))
                $copyCommand=@($isolatedAst.FindAll({param($node)$node-is[Management.Automation.Language.CommandAst]-and$node.GetCommandName()-ceq'Copy-Item'-and$node.Extent.Text.Contains('$LongLineInputPath')},$true))
                if($hashAssignments.Count-ne2-or$copyCommand.Count-ne1){throw 'Missing actual long-line staging IO boundaries.'}
                $stagedInput=[IO.Path]::Combine($leafLocation,'copied-input.html')
                . ([scriptblock]::Create($hashAssignments[0].Extent.Text))
                . ([scriptblock]::Create($copyCommand[0].Extent.Text))
                . ([scriptblock]::Create($hashAssignments[1].Extent.Text))
                Add-AdmissionCheck ($sourceHash-ceq$stagedHash-and[IO.File]::ReadAllText($stagedInput)-ceq'CURRENT'-and[IO.Directory]::GetFileSystemEntries($leafShadow).Length-eq0) 'Actual long-line copy and both hashes retain the native file under shadow C'
            }finally{Remove-PSDrive -Name C -Scope Local -Force}
        }
    }finally{Remove-PSDrive -Name $leafDrive -Scope Local -Force}

    # Physical tool/assembly/reference producers keep native paths at cmdlet sinks.
    & {
        $lookupRoot=[IO.Path]::Combine($root,'native-lookup[1]')
        $lookupShadow=[IO.Path]::Combine($lookupRoot,'shadow')
        [void][IO.Directory]::CreateDirectory($lookupShadow)
        $fixtureNativeFile=[IO.Path]::Combine($lookupRoot,'owned-tool.exe')
        [IO.File]::WriteAllText($fixtureNativeFile,'inert, never executed')
        Set-Location -LiteralPath ('FileSystem::'+$root)
        New-PSDrive -Name C -PSProvider FileSystem -Root $lookupShadow -Scope Local|Out-Null
        try{
            foreach($definition in @(
                @{File='scripts/Initialize-BuildTools.ps1';Variable='nativeMSBuild'},
                @{File='scripts/Initialize-BuildTools.ps1';Variable='file'},
                @{File='src/Notepads.Markdown/scripts/Build-Rust.ps1';Variable='path'},
                @{File='scripts/Test.ps1';Variable='build'}
            )){
                $lookupAst=[Management.Automation.Language.Parser]::ParseFile((Get-AdmissionSource $definition.File),[ref]$null,[ref]$null)
                $lookup=@($lookupAst.FindAll({param($node)$node-is[Management.Automation.Language.CommandAst]-and$node.GetCommandName()-ceq'Test-Path'-and$node.Extent.Text.Contains('$'+$definition.Variable)},$true))
                if($lookup.Count-ne1){throw 'Missing unique actual native tool check.'}
                Set-Variable -Name $definition.Variable -Value $fixtureNativeFile -Scope Local
                $exists=. ([scriptblock]::Create($lookup[0].Extent.Text))
                Add-AdmissionCheck ([bool]$exists) ('Actual native tool/assembly lookup under shadow C '+$definition.File+'/'+$definition.Variable)
            }
            $cargoAst=[Management.Automation.Language.Parser]::ParseFile((Get-AdmissionSource 'src/Notepads.Markdown/scripts/RustToolchain.ps1'),[ref]$null,[ref]$null)
            $cargoFunction=$cargoAst.Find({param($node)$node-is[Management.Automation.Language.FunctionDefinitionAst]-and$node.Name-ceq'Find-MarkdownCargo'},$false)
            . ([scriptblock]::Create($cargoFunction.Extent.Text))
            $profileBefore=$env:USERPROFILE
            try{
                $env:USERPROFILE=[IO.Path]::Combine($lookupRoot,'owned-profile')
                $cargoFile=[IO.Path]::Combine($env:USERPROFILE,'.cargo/bin/cargo.exe')
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($cargoFile))
                [IO.File]::WriteAllText($cargoFile,'inert, never executed')
                & {
                    function Get-Command {[CmdletBinding()]param([Alias('Name')][string]$CommandName)if($CommandName-cne'cargo.exe'){throw 'Unexpected discovery command in owned fallback fixture.'};return $null}
                    Add-AdmissionCheck ([IO.Path]::GetFullPath((Find-MarkdownCargo))-ieq[IO.Path]::GetFullPath($cargoFile)) 'Actual Cargo fallback retains the native USERPROFILE path under shadow C'
                }
            }finally{$env:USERPROFILE=$profileBefore}
            $FixturePowerShellRoot=[IO.Path]::Combine($lookupRoot,'powershell[1]')
            $matchingPowerShellRoot=[IO.Path]::Combine($lookupRoot,'powershell1')
            foreach($directory in @($FixturePowerShellRoot,$matchingPowerShellRoot)){[void][IO.Directory]::CreateDirectory([IO.Path]::Combine($directory,'ref'))}
            foreach($filename in @('first.dll','second.dll')){[IO.File]::WriteAllText([IO.Path]::Combine($FixturePowerShellRoot,'ref',$filename),'owned reference marker')}
            [IO.File]::WriteAllText([IO.Path]::Combine($FixturePowerShellRoot,'ref','exclude.txt'),'excluded')
            [IO.File]::WriteAllText([IO.Path]::Combine($matchingPowerShellRoot,'ref','wrong.dll'),'wrong sibling')
            foreach($relative in @('scripts/Test-TabDragging.ps1','tests/IntegrationTests/Support/TabDragRasterContracts.ps1')){
                $referenceAst=[Management.Automation.Language.Parser]::ParseFile((Get-AdmissionSource $relative),[ref]$null,[ref]$null)
                $enumeration=@($referenceAst.FindAll({param($node)$node-is[Management.Automation.Language.CommandAst]-and$node.GetCommandName()-ceq'Get-ChildItem'-and$node.Extent.Text.Contains('$PSHOME')},$true))
                if($enumeration.Count-ne1){throw 'Missing actual native reference enumeration.'}
                # Substitute only the readonly native producer with an owned stand-in.
                $referenceCommand=$enumeration[0].Extent.Text.Replace('$PSHOME','$FixturePowerShellRoot')
                $references=@(. ([scriptblock]::Create($referenceCommand)))
                Add-AdmissionCheck ($references.Count-eq2-and@($references|Where-Object{[IO.Path]::GetDirectoryName($_.FullName)-cne[IO.Path]::Combine($FixturePowerShellRoot,'ref')}).Count-eq0) ('Actual reference enumeration uses literal bracketed native parent plus DLL filter '+$relative)
            }
        }finally{Remove-PSDrive -Name C -Scope Local -Force}
    }
}
finally{Set-Location -LiteralPath $oldLocation.Path;[Environment]::CurrentDirectory=$oldProcess}
# Run the actual public entry against a private copied helper closure. Package
# validation is inert; invalid inputs must fail before reports or earlier groups.
if ($PSVersionTable.PSVersion.Major -ge 7) {
    $entryRoot = [IO.Path]::Combine($root, 'package-entry')
    foreach ($relative in @('scripts/Test.ps1','scripts/Test-AppPackage.ps1','scripts/TestBuildIdentity.ps1','scripts/DevBuildTools.ps1',
        'src/Notepads.Markdown/scripts/FileSystemPaths.ps1')) {
        $target = [IO.Path]::Combine($entryRoot, $relative)
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.File]::Copy((Get-AdmissionSource $relative), $target)
    }
    $entry = [IO.Path]::Combine($entryRoot, 'scripts/Test.ps1')
    $runs = [IO.Path]::Combine($entryRoot, 'artifacts/test-runs')
    foreach ($case in @(
        @{ Suite='Integration'; Groups=@('Package'); Path='Env:\TEMP'; Error='*filesystem*' },
        @{ Suite='Integration'; Groups=@('Package'); Path=([IO.Path]::Combine($entryRoot,'missing.msix')); Error='*filesystem package file*' },
        @{ Suite='Integration'; Groups=@('Storage'); Path='Env:\TEMP'; Error='*PackagePath requires*' },
        @{ Suite='Integration'; Groups=@('Storage','Package'); Path=([IO.Path]::Combine($entryRoot,'missing.msix')); Error='*filesystem package file*' },
        @{ Suite='All'; Groups=@('Package'); Path='Env:\TEMP'; Error='*filesystem*' },
        @{ Suite='Unit'; Groups=@(); Path='Env:\TEMP'; Error='*PackagePath requires*' }
    )) {
        $failure = $null
        try { & $entry -Suite $case.Suite -Group $case.Groups -PackagePath $case.Path -NoBuild | Out-Null } catch { $failure = $_ }
        Add-AdmissionCheck ($failure -and $failure.ToString() -like $case.Error -and ![IO.Directory]::Exists($runs)) 'Actual PackagePath rejects before output, Unit or earlier integration groups' @{ Suite=$case.Suite; Groups=$case.Groups; Input=$case.Path; Error=$failure.ToString() }
    }
    $package = [IO.Path]::Combine($entryRoot, 'package[1]`tick.msix')
    [IO.File]::WriteAllText($package, 'PRIVATE PACKAGE BYTES')
    $receiptPath = [IO.Path]::Combine($entryRoot, 'forwarded.json')
    $validator = @'
param([string] $Path)
. (Join-Path $PSScriptRoot '../src/Notepads.Markdown/scripts/FileSystemPaths.ps1')
$native = Resolve-FileSystemLeafPath $Path
[IO.File]::WriteAllText((Join-Path $PSScriptRoot '../forwarded.json'), (@{ Argument=$Path; Native=$native; Bytes=[IO.File]::ReadAllText($native) } | ConvertTo-Json))
'@
    [IO.File]::WriteAllText([IO.Path]::Combine($entryRoot, 'scripts/Test-AppPackage.ps1'), $validator)
    $drive = 'PackageAdmission' + [Guid]::NewGuid().ToString('N').Substring(0,8)
    $shadow = [IO.Path]::Combine($entryRoot, 'shadow'); [void][IO.Directory]::CreateDirectory($shadow)
    & {
        New-PSDrive -Name C -PSProvider FileSystem -Root $shadow -Scope Local | Out-Null
        New-PSDrive -Name $drive -PSProvider FileSystem -Root $entryRoot -Scope Local | Out-Null
        try {
            & $entry -Suite Integration -Group Package -PackagePath ($drive + ':\package[1]`tick.msix') -NoBuild | Out-Null
            $receipt = [IO.File]::ReadAllText($receiptPath) | ConvertFrom-Json
            Add-AdmissionCheck ($receipt.Argument -ceq ('FileSystem::' + $package) -and $receipt.Native -ceq $package -and
                $receipt.Bytes -ceq 'PRIVATE PACKAGE BYTES' -and [IO.Directory]::GetFileSystemEntries($shadow).Length -eq 0) 'Actual PackagePath admission and child forwarding map the named caller drive once and retain literal physical bytes'
        }
        finally { Remove-PSDrive -Name $drive -Scope Local -Force; Remove-PSDrive -Name C -Scope Local -Force }
    }
    $hostedBefore = $env:RUNNER_ENVIRONMENT
    try {
        $env:RUNNER_ENVIRONMENT = 'owned-private-local'
        $countBefore = @([IO.Directory]::EnumerateDirectories($runs)).Count
        $failure = $null
        try { & $entry -Suite Integration -Group PackagedApp -Platform x64 -PackagePath 'Env:\TEMP' -NoBuild | Out-Null } catch { $failure = $_ }
        Add-AdmissionCheck ($failure -and $failure.ToString() -like '*disposable GitHub-hosted runner*' -and @([IO.Directory]::EnumerateDirectories($runs)).Count -eq $countBefore) 'PackagedApp retains its hosted precheck before package admission or output'
    }
    finally { $env:RUNNER_ENVIRONMENT = $hostedBefore }
}

# Actual Test-Rust.ps1 -TargetDirectory parameter vs native CARGO_TARGET_DIR env admission.
& {
    $cargoTestSource = Get-AdmissionSource 'src/Notepads.Markdown/scripts/Test-Rust.ps1'
    $sources.Add([pscustomobject]@{ Path = 'src/Notepads.Markdown/scripts/Test-Rust.ps1'; Actual = $cargoTestSource; SHA256 = (Get-FileHash -LiteralPath ('FileSystem::' + $cargoTestSource)).Hash })
    $cargoTestAst = [Management.Automation.Language.Parser]::ParseFile($cargoTestSource, [ref]$null, [ref]$null)
    $cargoAdmissionNodes = @($cargoTestAst.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Clauses[0].Item1.Extent.Text -ceq '$TargetDirectory'
    })
    if ($cargoAdmissionNodes.Count -ne 1) { throw 'Missing unique actual Test-Rust TargetDirectory/CARGO_TARGET_DIR admission statement.' }
    $cargoAdmissionBlock = [scriptblock]::Create("param([string] `$TargetDirectory, [string] `$previousTarget)`n" + $cargoAdmissionNodes[0].Extent.Text + "`n`$TargetDirectory")

    $cargoBase = [IO.Path]::Combine($root, 'test-rust-admission')
    $cargoLocRoot = [IO.Path]::Combine($cargoBase, 'ps-location[1]')
    $cargoProcRoot = [IO.Path]::Combine($cargoBase, 'process-cwd')
    $cargoShadow = [IO.Path]::Combine($cargoBase, 'shadow')
    foreach ($dir in @($cargoLocRoot, $cargoProcRoot, $cargoShadow)) { [void][IO.Directory]::CreateDirectory($dir) }
    $cargoAbsTarget = [IO.Path]::Combine($cargoBase, 'abs-target[2]`tick')
    $cargoProcDriveRoot = [IO.Path]::GetPathRoot($cargoProcRoot)
    $cargoProcDriveLetter = $cargoProcDriveRoot.Substring(0, 1)
    $cargoDrive = 'CargoAdmission' + [Guid]::NewGuid().ToString('N').Substring(0, 6)
    $cargoOldLoc = Get-Location
    $cargoOldProc = [Environment]::CurrentDirectory
    $cargoDriveMade = $false
    $cargoShadowMade = $false
    try {
        New-PSDrive -Name $cargoDrive -PSProvider FileSystem -Root $cargoLocRoot -Scope Local | Out-Null
        $cargoDriveMade = $true
        New-PSDrive -Name C -PSProvider FileSystem -Root $cargoShadow -Scope Local | Out-Null
        $cargoShadowMade = $true
        [Environment]::CurrentDirectory = $cargoProcRoot

        foreach ($psContext in @(('FileSystem::' + $cargoLocRoot), 'HKLM:\SOFTWARE')) {
            Set-Location -LiteralPath $psContext
            foreach ($badEnv in @(
                '//?/C:/target',
                '//?/C:/foo/../bar',
                '\/?\C:\target',
                '\\?\C:\foo\..\bar',
                '\\?\C:\foo/bar',
                '\\?\C:\foo\\bar',
                '\\?\C:\trailing.',
                '\\.\C:\target',
                '\\?\GLOBALROOT\Device\HarddiskVolume1\target',
                '  //?/C:/target',
                '  //?/C:/foo/../bar',
                '  \/?\C:\target',
                '  \\?\C:\foo\..\bar',
                '  \\?\C:\foo/bar',
                '  \\?\C:\trailing.',
                '  \\?\UNC\server\share\a\..\b',
                '  \\.\C:\target',
                "`t//?/C:/foo/../bar",
                '  \\server\share\target',
                '\\server',
                '//server/',
                '   ',
                'Env:\TEMP',
                'HKLM:\SOFTWARE',
                'FileSystem::C:\target',
                ($cargoDrive + ':\target'),
                'NUL',
                '.\CON.txt',
                'C:NUL'
            )) {
                $cargoErr = $null
                try { & $cargoAdmissionBlock '' $badEnv | Out-Null } catch { $cargoErr = $_ }
                Add-AdmissionCheck ($cargoErr -and $cargoErr.Exception.Message -like '*CARGO_TARGET_DIR requires a native filesystem path*') ("Test-Rust rejects invalid native CARGO_TARGET_DIR from $psContext`: $badEnv") $(if ($cargoErr) { $cargoErr.Exception.Message } else { $null })
            }

            foreach ($validEnv in @(
                @{ Label = 'process-relative'; Input = 'rel-target'; Expected = [IO.Path]::Combine($cargoProcRoot, 'rel-target') },
                @{ Label = 'process-leading-space-relative'; Input = '  leading-space-target'; Expected = [IO.Path]::Combine($cargoProcRoot, '  leading-space-target') },
                @{ Label = 'process-leading-space-nested'; Input = ' leading-space-target\sub'; Expected = [IO.Path]::Combine($cargoProcRoot, ' leading-space-target', 'sub') },
                @{ Label = 'process-dot-relative'; Input = '.\rel-target'; Expected = [IO.Path]::Combine($cargoProcRoot, 'rel-target') },
                @{ Label = 'process-parent-relative'; Input = '..\sibling-target'; Expected = [IO.Path]::Combine($cargoBase, 'sibling-target') },
                @{ Label = 'process-literal-tilde'; Input = '~'; Expected = [IO.Path]::Combine($cargoProcRoot, '~') },
                @{ Label = 'root-relative-backslash'; Input = '\root-rel-target'; Expected = ($cargoProcDriveRoot + 'root-rel-target') },
                @{ Label = 'root-relative-slash'; Input = '/root-rel-target'; Expected = ($cargoProcDriveRoot + 'root-rel-target') },
                @{ Label = 'drive-relative'; Input = ($cargoProcDriveLetter + ':drive-rel-target'); Expected = [IO.Path]::Combine($cargoProcRoot, 'drive-rel-target') },
                @{ Label = 'absolute-dos'; Input = $cargoAbsTarget; Expected = $cargoAbsTarget },
                @{ Label = 'extended-dos'; Input = ('\\?\' + $cargoAbsTarget); Expected = $cargoAbsTarget },
                @{ Label = 'ordinary-unc'; Input = '\\notepads-invalid-fixture\share\target'; Expected = '\\notepads-invalid-fixture\share\target' },
                @{ Label = 'forward-unc'; Input = '//notepads-invalid-fixture/share/target'; Expected = '\\notepads-invalid-fixture\share\target' },
                @{ Label = 'extended-unc'; Input = '\\?\UNC\notepads-invalid-fixture\share\target'; Expected = '\\notepads-invalid-fixture\share\target' }
            )) {
                $actualEnvTarget = & $cargoAdmissionBlock '' $validEnv.Input
                Add-AdmissionCheck ($actualEnvTarget -ceq $validEnv.Expected) ("Test-Rust resolves valid native CARGO_TARGET_DIR ($($validEnv.Label)) from $psContext") @{ Input = $validEnv.Input; Expected = $validEnv.Expected; Actual = $actualEnvTarget }
            }
        }

        Set-Location -LiteralPath ('FileSystem::' + $cargoLocRoot)
        $explicitNamed = & $cargoAdmissionBlock ($cargoDrive + ':\explicit-target') '//?/C:/ignored-bad-env'
        Add-AdmissionCheck ($explicitNamed -ceq [IO.Path]::Combine($cargoLocRoot, 'explicit-target')) 'Test-Rust explicit -TargetDirectory preserves named PSDrive resolution and overrides CARGO_TARGET_DIR'
        $explicitRel = & $cargoAdmissionBlock 'explicit-rel' ''
        Add-AdmissionCheck ($explicitRel -ceq [IO.Path]::Combine($cargoLocRoot, 'explicit-rel')) 'Test-Rust explicit -TargetDirectory preserves PowerShell location relative semantics'
        $explicitLeadingSpace = & $cargoAdmissionBlock '  explicit-leading-space' ''
        Add-AdmissionCheck ($explicitLeadingSpace -ceq [IO.Path]::Combine($cargoLocRoot, '  explicit-leading-space')) 'Test-Rust explicit -TargetDirectory preserves leading-space relative paths under PS location'
        foreach ($badParam in @('   ', '//?/C:/foo/../bar', 'Env:\TEMP')) {
            $paramErr = $null
            try { & $cargoAdmissionBlock $badParam '' | Out-Null } catch { $paramErr = $_ }
            Add-AdmissionCheck ($paramErr -and $paramErr.Exception.Message -like '*TargetDirectory requires a filesystem path*') ("Test-Rust explicit -TargetDirectory rejects invalid path: $badParam")
        }
    }
    finally {
        if ($cargoShadowMade) { Remove-PSDrive -Name C -Scope Local -Force }
        if ($cargoDriveMade) { Remove-PSDrive -Name $cargoDrive -Scope Local -Force }
        Set-Location -LiteralPath $cargoOldLoc.Path
        [Environment]::CurrentDirectory = $cargoOldProc
    }
}
$checks|ConvertTo-Json -Depth 7|Set-Content -LiteralPath ('FileSystem::' + [IO.Path]::Combine($root,'checks.json')) -Encoding UTF8
$sources|ConvertTo-Json -Depth 4|Set-Content -LiteralPath ('FileSystem::' + [IO.Path]::Combine($root,'sources.json')) -Encoding UTF8
Write-Output ('PASS path admission contracts: '+$checks.Count+' checks; '+$PSVersionTable.PSVersion+'; evidence '+$root)
