#requires -Version 7.4
[CmdletBinding()]
param([switch] $Smoke, [switch] $SideBySide)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $PSScriptRoot $(if ($SideBySide) { 'bin-next' } else { 'bin' })
$runtimeDirectory = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) 'dotnet'
$appName = 'RAMREMPad'
$iconPath = Join-Path $PSScriptRoot "$appName.ico"
$markdownIconPath = Join-Path $PSScriptRoot "$appName-Markdown.ico"
$packageCache = Join-Path $PSScriptRoot '.local/apphost-download'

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
        [IO.File]::Move($staging, $asset, $true)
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

$appHostTemplate = Get-AppHostAsset 'microsoft.netcore.app.host.win-x64' '8.0.34' `
    '8CE8729F8ACAD25EC331E810A31FD54761CC76D9C073BCD65BC2CBE4EB4E9EEE' 'runtimes/win-x64/native/apphost.exe'
$hostModel = Get-AppHostAsset 'microsoft.net.hostmodel' '3.1.16' `
    'E36705B5A645CCCF772348198EE0DB7046163393E577E931D8C916BB427AEB0C' 'lib/netstandard2.0/Microsoft.NET.HostModel.dll'

Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll')
Add-Type -Path (Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll')
Add-Type -Path $hostModel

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
$sources = @(Get-ChildItem -LiteralPath (Join-Path $project 'weasel-lab') -Filter '*.cs' -File | Select-Object -ExpandProperty FullName)
$sources += Join-Path $PSScriptRoot 'Program.cs'
$sources += Join-Path $PSScriptRoot 'AssemblyInfo.cs'
[Microsoft.CodeAnalysis.SyntaxTree[]] $trees = @(
    foreach ($path in $sources) {
        $options = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default.WithLanguageVersion([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Latest)
        [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($path), $options, $path)
    }
)
$compilerOptions = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::WindowsApplication)
$compilerOptions = $compilerOptions.WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release).WithPlatform([Microsoft.CodeAnalysis.Platform]::X64)
$compilation = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($appName, $trees, $references, $compilerOptions)
[void](Get-Item -LiteralPath $markdownIconPath -ErrorAction Stop)
[void][IO.Directory]::CreateDirectory($bin)
$managed = Join-Path $bin "$appName.dll"
$appHost = Join-Path $bin "$appName.exe"
$stagedManaged = Join-Path $bin (".$appName." + [guid]::NewGuid().ToString('N') + '.dll')
$stagedAppHost = Join-Path $bin (".$appName." + [guid]::NewGuid().ToString('N') + '.exe')
try {
    $icon = [IO.File]::OpenRead($iconPath)
    try {
        $resources = $compilation.CreateDefaultWin32Resources($true, $false, $null, $icon)
        try {
            $output = [IO.File]::Create($stagedManaged)
            try { $result = $compilation.Emit($output, $null, $null, $resources) }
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

    $config = '{"runtimeOptions":{"tfm":"net8.0","framework":{"name":"Microsoft.WindowsDesktop.App","version":"8.0.0"}}}'
    [IO.File]::WriteAllText((Join-Path $bin "$appName.runtimeconfig.json"), $config)
    [IO.File]::Move($stagedManaged, $managed, $true)
    [IO.File]::Move($stagedAppHost, $appHost, $true)
    [IO.File]::Copy($markdownIconPath, (Join-Path $bin "$appName-Markdown.ico"), $true)
}
finally {
    foreach ($staged in $stagedManaged, $stagedAppHost) {
        if (Test-Path -LiteralPath $staged -PathType Leaf) { Remove-Item -LiteralPath $staged -Force }
    }
}

Write-Host "RAMREMPad 应用已生成：$appHost"
if ($Smoke) {
    $test = Start-Process -FilePath $appHost -ArgumentList '--smoke' -WindowStyle Hidden -Wait -PassThru
    if ($test.ExitCode -ne 0) { throw "RAMREMPad 验收失败，见 $(Join-Path $PSScriptRoot '.local/smoke.log')。" }
}
