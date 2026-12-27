#requires -Version 7.4
[CmdletBinding()]
param([switch] $Probes, [string] $CompilerDirectory = $env:RAMREMPAD_LLVM_MINGW, [switch] $ResolveCompiler)
$ErrorActionPreference = 'Stop'
$app = Split-Path -Parent $PSScriptRoot
$repo = Split-Path -Parent $app
$work = Join-Path $app '.local/input-probes'
if (!$CompilerDirectory) {
    $CompilerDirectory = Join-Path $repo '.local/ime-compiler/llvm-mingw-20261215-ucrt-x86_64/bin'
    if (!(Test-Path -LiteralPath $CompilerDirectory)) {
        $command = Get-Command 'x86_64-w64-mingw32-clang++.exe' -ErrorAction SilentlyContinue
        if (!$command) { throw '找不到 LLVM-MinGW，请参照 system-input/README.md 设置 RAMREMPAD_LLVM_MINGW。' }
        $CompilerDirectory = Split-Path -Parent $command.Source
    }
}
$tools = (Resolve-Path -LiteralPath $CompilerDirectory).Path
if ($ResolveCompiler) { return $tools }
[void][IO.Directory]::CreateDirectory($work)
$flags = @('-std=c++20','-DUNICODE','-D_UNICODE','-D_WIN32_WINNT=0x0A00','-O2',
    '-fno-rtti','-fno-exceptions','-Wall','-Wextra','-Werror','-static','-Wl,--kill-at',
    '-Wl,--dynamicbase','-Wl,--nxcompat','-Wl,--no-insert-timestamp','-s')
$libs = @('-lole32','-loleaut32','-luuid','-ladvapi32','-luser32','-lgdi32','-luserenv')
$includes = @('-I', $app, '-I', $PSScriptRoot, '-I', $work)
function Invoke-InputBuild([string] $Tool, [string[]] $Options) {
    & $Tool @Options
    if ($LASTEXITCODE) { throw "系统输入组件编译失败：$Tool ($LASTEXITCODE)" }
}
function Test-InputBuild([string] $Output, [string[]] $Inputs) {
    if (![IO.File]::Exists($Output)) { return $true }
    $stamp = [IO.File]::GetLastWriteTimeUtc($Output)
    foreach ($source in $Inputs) {
        if (![IO.File]::Exists($source) -or [IO.File]::GetLastWriteTimeUtc($source) -gt $stamp) { return $true }
    }
    return $false
}

$common = @($PSCommandPath, (Join-Path $app 'RAMREMPad.ico'), (Join-Path $PSScriptRoot 'protocol.h'))
$tipSources = $common + @('client.h','wake.h','search.h','searchview.h','keys.h','field.h','document.h','languagebar.h','candidateui.h','tip.cpp','tip.rc','tip.def' | ForEach-Object { Join-Path $PSScriptRoot $_ })
$setupSources = $common + @('setup.cpp','setup.rc','setup.manifest' | ForEach-Object { Join-Path $PSScriptRoot $_ })
$setup = Join-Path $work 'InputSetup.exe'
Push-Location -LiteralPath $work
try {
    foreach ($arch in @('x86_64','i686')) {
        $bits = if ($arch -eq 'i686') { 32 } else { 64 }
        $cc = Join-Path $tools "$arch-w64-mingw32-clang++.exe"
        $rc = Join-Path $tools "$arch-w64-mingw32-windres.exe"
        $dll = Join-Path $work "Tip$bits.dll"
        $tipObject = Join-Path $work "Tip$bits.res.o"
        if (Test-InputBuild $dll ($tipSources + $cc + $rc)) {
            Invoke-InputBuild $rc ($includes + @('-i', "$PSScriptRoot/tip.rc", '-o', $tipObject))
            Invoke-InputBuild $cc ($flags + @('-shared', "$PSScriptRoot/tip.cpp", "$PSScriptRoot/tip.def", $tipObject, '-o', $dll) + $libs)
        }
        $setupSources += $dll
        $probe = Join-Path $work "Probe$bits.exe"
        if ($Probes -and (Test-InputBuild $probe ($tipSources + "$PSScriptRoot/probe.cpp" + $cc))) {
            Invoke-InputBuild $cc ($flags + @('-municode', "$PSScriptRoot/probe.cpp", '-o', $probe) + $libs)
        }
    }
    $cc = Join-Path $tools 'x86_64-w64-mingw32-clang++.exe'
    $rc = Join-Path $tools 'x86_64-w64-mingw32-windres.exe'
    if (Test-InputBuild $setup ($setupSources + $cc + $rc)) {
        Invoke-InputBuild $rc ($includes + @('-i', "$PSScriptRoot/setup.rc", '-o', "$work/setup.res.o"))
        Invoke-InputBuild $cc ($flags + @('-municode', '-mwindows', "$PSScriptRoot/setup.cpp", "$work/setup.res.o",
            '-o', "$work/InputSetup.new.exe") + $libs + @('-lshell32'))
        $check = Start-Process -FilePath "$work/InputSetup.new.exe" -ArgumentList '--verify' -WindowStyle Hidden -Wait -PassThru
        if ($check.ExitCode) { throw "嵌入的输入组件架构校验失败，退出码 $($check.ExitCode)" }
        [IO.File]::Move("$work/InputSetup.new.exe", $setup, $true)
    }
}
finally { Pop-Location }
Write-Host "Windows 输入组件已就绪，将嵌入 RAMREMPad.dll。"
