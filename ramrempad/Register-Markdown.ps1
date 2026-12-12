#requires -Version 7.4
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$directory = $PSScriptRoot
if (!(Test-Path -LiteralPath (Join-Path $directory 'RAMREMPad.exe') -PathType Leaf)) {
    $directory = Join-Path $directory 'bin'
}
$launcher = (Get-Item -LiteralPath (Join-Path $directory 'RAMREMPad.exe')).FullName
$fileIcon = (Get-Item -LiteralPath (Join-Path $directory 'RAMREMPad-Markdown.ico')).FullName
$appIconValue = "`"$launcher`",0"
$command = "`"$launcher`" `"%1`""
$progId = 'RAMREMPad.Markdown'
$applications = 'Software\Classes\Applications\RAMREMPad.exe'
$documentClass = "Software\Classes\$progId"
$capabilities = 'Software\RAMREMPad\Capabilities'
$registry = [Microsoft.Win32.Registry]::CurrentUser

function Set-RegistryValue([string] $Path, [string] $Name, $Value,
    [Microsoft.Win32.RegistryValueKind] $Kind = [Microsoft.Win32.RegistryValueKind]::String) {
    $key = $registry.CreateSubKey($Path)
    try { $key.SetValue($Name, $Value, $Kind) }
    finally { $key.Dispose() }
}

Set-RegistryValue $applications 'FriendlyAppName' 'RAMREMPad'
Set-RegistryValue "$applications\DefaultIcon" '' $appIconValue
Set-RegistryValue "$applications\shell\open\command" '' $command
Set-RegistryValue $documentClass '' 'RAMREMPad Markdown 文档'
Set-RegistryValue "$documentClass\DefaultIcon" '' "`"$fileIcon`",0"
Set-RegistryValue "$documentClass\shell\open\command" '' $command
Set-RegistryValue $capabilities 'ApplicationName' 'RAMREMPad'
Set-RegistryValue $capabilities 'ApplicationDescription' 'RAMREMPad，内嵌 Rime 的 Markdown 编辑器。'
Set-RegistryValue $capabilities 'ApplicationIcon' $appIconValue
foreach ($extension in '.md', '.markdown') {
    Set-RegistryValue "$applications\SupportedTypes" $extension ''
    Set-RegistryValue "$capabilities\FileAssociations" $extension $progId
    Set-RegistryValue "Software\Classes\$extension\OpenWithProgIDs" $progId ([byte[]]@()) None
}
Set-RegistryValue 'Software\RegisteredApplications' 'RAMREMPad' $capabilities

if (!('RAMREMPadShellNotifications' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RAMREMPadShellNotifications {
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(uint eventId, uint flags, IntPtr first, IntPtr second);
}
'@
}
[RAMREMPadShellNotifications]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
Write-Output '已登记 RAMREMPad 的 Markdown 打开方式和文件图标。'
