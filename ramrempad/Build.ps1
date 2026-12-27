#requires -Version 7.4
[CmdletBinding()]
param([switch] $Smoke, [switch] $SideBySide, [switch] $InputSmoke, [switch] $CheckSource)

$ErrorActionPreference = 'Stop'
if ($CheckSource -and ($Smoke -or $SideBySide -or $InputSmoke)) {
    throw '-CheckSource 只检查源码，请与构建和自检参数分开使用。'
}
$project = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $PSScriptRoot $(if ($SideBySide) { 'bin-next' } else { 'bin' })
$runtimeDirectory = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) 'dotnet'
$appName = 'RAMREMPad'
$iconPath = Join-Path $PSScriptRoot "$appName.ico"
$markdownIconPath = Join-Path $PSScriptRoot "$appName-Markdown.ico"
$packageCache = Join-Path $PSScriptRoot '.local/apphost-download'

function Get-PadBuildInputs {
    $files = @(Get-ChildItem -LiteralPath (Join-Path $project 'weasel-lab') -Filter '*.cs' -File)
    $files += Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'system-input') -File |
        Where-Object Extension -In '.cs', '.h', '.cpp', '.rc', '.def', '.ps1', '.manifest'
    $files += Get-Item -LiteralPath $PSCommandPath, (Join-Path $PSScriptRoot 'Test-Interface.ps1'), $iconPath, $markdownIconPath,
        (Join-Path $PSScriptRoot 'AssemblyInfo.cs'), (Join-Path $PSScriptRoot 'Program.cs')
    foreach ($file in $files) { $file.FullName + '=' + (Get-FileHash -LiteralPath $file.FullName).Hash }
}

function Publish-PadBinary([string] $Source, [string] $Target) {
    if ([IO.File]::Exists($Target) -and
        (Get-FileHash -LiteralPath $Target).Hash -eq (Get-FileHash -LiteralPath $Source).Hash) { return }
    try { [IO.File]::Move($Source, $Target, $true) }
    catch [UnauthorizedAccessException], [IO.IOException] {
        if (![IO.File]::Exists($Target) -or ![IO.File]::Exists($Source)) { throw }
        # Windows can keep a mapped image alive under a temporary name.
        # Do not end a resident IME or close documents during a rebuild.
        $mapped = Join-Path $bin ('.RAMREM-loaded-' + [guid]::NewGuid().ToString('N') + '.tmp')
        [IO.File]::Replace($Source, $Target, $mapped)
    }
}

function Get-RuntimeFolder([string] $Name) {
    $shared = Join-Path $runtimeDirectory "shared/$Name"
    Get-ChildItem -LiteralPath $shared -Filter '8.0.*' -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^8\.0\.\d+$' } |
        Sort-Object { [version] $_.Name } -Descending | Select-Object -First 1
}

function Get-AppHostAsset([string] $PackageId, [string] $Version, [string] $Sha256, [string] $Entry) {
    [void][IO.Directory]::CreateDirectory($packageCache)
    $name = "$PackageId.$Version.nupkg"
    $package = Join-Path $packageCache $name
    $asset = Join-Path $packageCache "$Version/$([IO.Path]::GetFileName($Entry))"
    if (!(Test-Path -LiteralPath $package -PathType Leaf)) {
        $download = "$package.$([guid]::NewGuid().ToString('N')).tmp"
        try {
            Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/$PackageId/$Version/$name" -OutFile $download -TimeoutSec 45
            if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $Sha256) { throw "构建组件校验失败：$name" }
            [IO.File]::Move($download, $package, $true)
        }
        finally {
            if ([IO.File]::Exists($download)) { [IO.File]::Delete($download) }
        }
    }
    if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $Sha256) { throw "构建组件校验失败：$name" }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($asset))
    $staging = "$asset.$([guid]::NewGuid().ToString('N')).tmp"
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        $entryFile = $archive.GetEntry($Entry)
        if (!$entryFile) { throw "构建组件缺少 $Entry" }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entryFile, $staging)
        # Another build may already have the verified HostModel DLL loaded.
        if (![IO.File]::Exists($asset) -or (Get-FileHash -LiteralPath $asset).Hash -ne (Get-FileHash -LiteralPath $staging).Hash) {
            [IO.File]::Move($staging, $asset, $true)
        }
    }
    finally {
        $archive.Dispose()
        if ([IO.File]::Exists($staging)) { [IO.File]::Delete($staging) }
    }
    return $asset
}

$desktop = Get-RuntimeFolder 'Microsoft.WindowsDesktop.App'
$core = Get-RuntimeFolder 'Microsoft.NETCore.App'
if (!$desktop -or !$core) {
    throw '构建 RAMREMPad 需要 64 位 .NET 8 Windows 桌面运行时。'
}

Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')

$referenceFiles = @{}
foreach ($folder in $core, $desktop) {
    foreach ($file in Get-ChildItem -LiteralPath $folder.FullName -Filter '*.dll' -File) {
        try { [void][Reflection.AssemblyName]::GetAssemblyName($file.FullName) }
        catch [BadImageFormatException] { continue }
        $referenceFiles[$file.Name] = $file.FullName
    }
}
[Microsoft.CodeAnalysis.MetadataReference[]] $references = @(
    foreach ($path in $referenceFiles.Values) { [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($path) }
)
$startedWith = @(Get-PadBuildInputs)
$sources = @(Get-ChildItem -LiteralPath (Join-Path $project 'weasel-lab') -Filter '*.cs' -File | Select-Object -ExpandProperty FullName)
$sources += Join-Path $PSScriptRoot 'Program.cs'
$sources += Join-Path $PSScriptRoot 'AssemblyInfo.cs'
$sources += Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'system-input') -Filter '*.cs' -File | Select-Object -ExpandProperty FullName
$compilerOptions = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::WindowsApplication)
$compilerOptions = $compilerOptions.WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release).WithPlatform([Microsoft.CodeAnalysis.Platform]::X64)
$options = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default.WithLanguageVersion([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Latest)
$inputText = [ordered]@{}
foreach ($path in $sources) { $inputText[$path] = [IO.File]::ReadAllText($path) }
$variants = @('default')
# Detect references to local diagnostics that will be stripped during export.
# The check only binds C# in memory. No download, native build or output write.
if ($CheckSource -and ($inputText.Values -cmatch '#if\s+!?\s*PUBLIC_RELEASE\b')) { $variants += 'PUBLIC_RELEASE' }
foreach ($variant in $variants) {
    if ($variant -ne 'default') { $options = $options.WithPreprocessorSymbols([string[]]@($variant)) }
    [Microsoft.CodeAnalysis.SyntaxTree[]] $trees = @(
        foreach ($path in $sources) {
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($inputText[$path], $options, $path)
        }
    )
    & (Join-Path $PSScriptRoot 'Test-Interface.ps1') -Trees $trees
    $compilation = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($appName, $trees, $references, $compilerOptions)
    if ($CheckSource) {
        $errors = @($compilation.GetDiagnostics() | Where-Object Severity -eq 'Error')
        if ($errors.Count) {
            $errors | ForEach-Object { Write-Host $_.ToString() }
            throw "C# 源码检查失败 ($variant)"
        }
        Write-Host "C# 界面和编译检查通过 ($variant)，共 $($trees.Count) 个文件。"
    }
}
if ($CheckSource) {
    if (Compare-Object $startedWith @(Get-PadBuildInputs)) { throw '检查期间源码发生变化，请重新检查。' }
    return
}

$appHostTemplate = Get-AppHostAsset 'microsoft.netcore.app.host.win-x64' '8.0.34' `
    '8CE8729F8ACAD25EC331E810A31FD54761CC76D9C073BCD65BC2CBE4EB4E9EEE' 'runtimes/win-x64/native/apphost.exe'
$hostModel = Get-AppHostAsset 'microsoft.net.hostmodel' '3.1.16' `
    'E36705B5A645CCCF772348198EE0DB7046163393E577E931D8C916BB427AEB0C' 'lib/netstandard2.0/Microsoft.NET.HostModel.dll'
Add-Type -Path $hostModel
& (Join-Path $PSScriptRoot 'system-input/Build-Native.ps1') -Probes:($Smoke -or $InputSmoke)
# Keep the two Windows architectures inside the same DLL updated by every Pad build.
$setup = Get-Item -LiteralPath (Join-Path $PSScriptRoot '.local/input-probes/InputSetup.exe')
$readSetup = [IO.FileInfo].GetMethod('OpenRead').CreateDelegate([Func[IO.Stream]], $setup)
[Microsoft.CodeAnalysis.ResourceDescription[]] $embedded = @(
    [Microsoft.CodeAnalysis.ResourceDescription]::new('RAMREMPad.InputSetup.exe', $readSetup, $false)
)
[void](Get-Item -LiteralPath $markdownIconPath -ErrorAction Stop)
[void][IO.Directory]::CreateDirectory($bin)
$managed = Join-Path $bin "$appName.dll"
$appHost = Join-Path $bin "$appName.exe"
$stagedManaged = Join-Path $bin (".$appName." + [guid]::NewGuid().ToString('N') + '.dll')
$stagedAppHost = Join-Path $bin (".$appName." + [guid]::NewGuid().ToString('N') + '.exe')
$stagedInput = Join-Path $bin ('.RAMREM.' + [guid]::NewGuid().ToString('N') + '.exe')
$inputLauncher = Join-Path $bin 'RAMREM.exe'
try {
    # Both launchers use this one managed implementation. The input launcher
    # has its own version resource so Windows identifies it as RAMREM.
    $stamp = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'AssemblyInfo.cs')).Replace('"RAMREMPad"', '"RAMREM"')
    $stamp += [Environment]::NewLine + 'internal static class Stamp { public static void Main() {} }'
    $inputTree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($stamp)
    $inputInfo = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('RAMREM',
        [Microsoft.CodeAnalysis.SyntaxTree[]]@($inputTree), $references, $compilerOptions)
    $versionFile = [IO.Path]::ChangeExtension($stagedInput, 'version.dll')
    $icon = [IO.File]::OpenRead($iconPath)
    try {
        $resources = $inputInfo.CreateDefaultWin32Resources($true, $false, $null, $icon)
        try {
            $output = [IO.File]::Create($versionFile)
            try { $result = $inputInfo.Emit($output, $null, $null, $resources, $null) }
            finally { $output.Dispose() }
            if (!$result.Success) { throw '无法生成 RAMREM 的版本信息。' }
        } finally { $resources.Dispose() }
        [Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost($appHostTemplate, $stagedInput,
            [IO.Path]::GetFileName($managed), $true, $versionFile)
    } finally { $icon.Dispose() }
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($stagedInput).FileDescription -ne 'RAMREM') {
        throw '输入法名称写入失败。'
    }
    # The v0.3/v0.4 portable updater accepts only the original archive paths.
    $readInput = [IO.FileInfo].GetMethod('OpenRead').CreateDelegate([Func[IO.Stream]], (Get-Item -LiteralPath $stagedInput -Force))
    $embedded += [Microsoft.CodeAnalysis.ResourceDescription]::new('RAMREMPad.RAMREM.exe', $readInput, $false)
    $icon = [IO.File]::OpenRead($iconPath)
    try {
        $resources = $compilation.CreateDefaultWin32Resources($true, $false, $null, $icon)
        try {
            $output = [IO.File]::Create($stagedManaged)
            try { $result = $compilation.Emit($output, $null, $null, $resources, $embedded) }
            finally { $output.Dispose() }
        }
        finally { $resources.Dispose() }
    }
    finally { $icon.Dispose() }
    if (!$result.Success) {
        $result.Diagnostics | Where-Object Severity -eq 'Error' | ForEach-Object { Write-Host $_.ToString() }
        throw 'RAMREMPad 编译失败。'
    }

    [Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost($appHostTemplate, $stagedAppHost,
        [IO.Path]::GetFileName($managed), $true, $stagedManaged)
    $metadata = [Diagnostics.FileVersionInfo]::GetVersionInfo($stagedAppHost)
    if ($metadata.FileDescription -ne $appName -or $metadata.ProductName -ne $appName -or
        $metadata.InternalName -ne "$appName.exe" -or $metadata.OriginalFilename -ne "$appName.exe") {
        throw "无法写入 $appName 应用名称。"
    }
    $guard = [IO.FileStream]::new((Join-Path $bin '.RAMREM-publish.lock'), [IO.FileMode]::OpenOrCreate,
        [IO.FileAccess]::ReadWrite, [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose)
    try {
        if (Compare-Object $startedWith @(Get-PadBuildInputs)) { throw '编译期间源码有变动，已保留现有程序。请重新构建。' }
        $config = '{"runtimeOptions":{"tfm":"net8.0","framework":{"name":"Microsoft.WindowsDesktop.App","version":"8.0.0"}}}'
        $runtime = Join-Path $bin "$appName.runtimeconfig.json"
        if (![IO.File]::Exists($runtime) -or [IO.File]::ReadAllText($runtime) -ne $config) {
            [IO.File]::WriteAllText($runtime, $config)
        }
        Publish-PadBinary $stagedInput $inputLauncher
        Publish-PadBinary $stagedAppHost $appHost
        Publish-PadBinary $stagedManaged $managed
        [IO.File]::Copy($markdownIconPath, (Join-Path $bin "$appName-Markdown.ico"), $true)
        foreach ($old in Get-ChildItem -LiteralPath $bin -Filter '.RAMREM-loaded-*.tmp' -File -Force) {
            if ($old.Name -cnotmatch '^\.RAMREM-loaded-[a-f0-9]{32}\.tmp$' -or $old.LinkType) { continue }
            try { [IO.File]::Delete($old.FullName) }
            catch [UnauthorizedAccessException], [IO.IOException] { } # Still in use.
        }
    } finally { $guard.Dispose() }
}
finally {
    foreach ($staged in $stagedManaged, $stagedAppHost, $stagedInput, $versionFile) {
        if ($staged -and (Test-Path -LiteralPath $staged -PathType Leaf)) { Remove-Item -LiteralPath $staged -Force }
    }
}

Write-Host "RAMREMPad 应用已生成：$appHost"
if ($Smoke -or $InputSmoke) {
    $test = Start-Process -FilePath $appHost -ArgumentList '--input-smoke' -WindowStyle Hidden -Wait -PassThru
    if ($test.ExitCode -ne 0) { throw "系统输入验收失败，见 $(Join-Path $PSScriptRoot '.local/system-input-smoke.log')。" }
}
if ($Smoke) {
    $test = Start-Process -FilePath $appHost -ArgumentList '--smoke' -WindowStyle Hidden -Wait -PassThru
    if ($test.ExitCode -ne 0) { throw "RAMREMPad 验收失败，见 $(Join-Path $PSScriptRoot '.local/smoke.log')。" }
}
