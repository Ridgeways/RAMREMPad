#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Source,
    [Parameter(Mandatory)] [string] $Output,
    [Parameter(Mandatory)] [string] $ProductVersion
)

$ErrorActionPreference = 'Stop'
if ($ProductVersion -notmatch '^\d{1,3}\.\d{1,3}\.\d{1,5}$') { throw '安装版需要三段版本号。' }
$version = [version]$ProductVersion
if ($version.Major -gt 255 -or $version.Minor -gt 255 -or $version.Build -gt 65535) { throw '版本号超出 MSI 范围。' }
$sourceDirectory = Get-Item -LiteralPath $Source -Force
if (!$sourceDirectory.PSIsContainer -or ($sourceDirectory.Attributes -band 'ReparsePoint')) { throw '安装源必须是普通目录。' }
$destination = [IO.Path]::GetFullPath($Output)
if ([IO.Path]::GetExtension($destination) -ne '.msi') { throw '安装版文件必须使用 .msi 扩展名。' }
$buildParent = [IO.Path]::GetDirectoryName($destination)
[void][IO.Directory]::CreateDirectory($buildParent)
$build = Join-Path $buildParent ('.msi-build-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($build)

if (!('RamRemPadMsiDatabase' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public sealed class RamRemPadMsiDatabase : IDisposable
{
    private uint database;

    public RamRemPadMsiDatabase(string path)
    {
        Check(MsiOpenDatabaseW(path, new IntPtr(3), out database), "create installer");
    }

    public void Execute(string query, object[] values = null)
    {
        Check(MsiDatabaseOpenViewW(database, query, out uint view), query);
        uint record = 0;
        try
        {
            if (values != null)
            {
                record = MsiCreateRecord((uint)values.Length);
                if (record == 0) throw new InvalidOperationException("Cannot create an installer record.");
                for (int i = 0; i < values.Length; i++)
                {
                    uint field = (uint)i + 1;
                    object value = values[i];
                    if (value?.GetType().FullName == "System.Management.Automation.PSObject")
                        value = value.GetType().GetProperty("BaseObject").GetValue(value);
                    if (value is int number) Check(MsiRecordSetInteger(record, field, number), query);
                    else if (value is BinaryFile binary) Check(MsiRecordSetStreamW(record, field, binary.Path), query);
                    else if (value is string text) Check(MsiRecordSetStringW(record, field, text), query);
                    else if (value != null) throw new InvalidOperationException($"Unsupported value {value.GetType().FullName} for field {field}: {query}");
                }
            }
            Check(MsiViewExecute(view, record), query);
        }
        finally
        {
            if (record != 0) MsiCloseHandle(record);
            MsiViewClose(view);
            MsiCloseHandle(view);
        }
    }

    public void WriteSummary(string packageCode)
    {
        Check(MsiGetSummaryInformationW(database, null, 12, out uint summary), "open installer summary");
        try
        {
            SetText(2, "Installation Database");
            SetText(3, "RAMREMPad");
            SetText(4, "RAMREMPad");
            SetText(5, "RAMREMPad, installer");
            SetText(7, "x64;1033");
            SetText(9, packageCode);
            SetInteger(14, 200);
            SetInteger(15, 10); // Embedded compression and no elevated privileges.
            SetInteger(19, 2);
            Check(MsiSummaryInfoPersist(summary), "save installer summary");
        }
        finally { MsiCloseHandle(summary); }

        void SetText(uint field, string value) =>
            Check(MsiSummaryInfoSetPropertyW(summary, field, 30, 0, IntPtr.Zero, value), "write installer summary");
        void SetInteger(uint field, int value) =>
            Check(MsiSummaryInfoSetPropertyW(summary, field, 3, value, IntPtr.Zero, null), "write installer summary");
    }

    public void Commit() => Check(MsiDatabaseCommit(database), "save installer");

    public void Dispose()
    {
        if (database != 0) MsiCloseHandle(database);
        database = 0;
    }

    private static void Check(uint result, string operation)
    {
        if (result != 0) throw new InvalidOperationException($"Windows Installer returned {result}: {operation}");
    }

    public sealed class BinaryFile
    {
        public string Path { get; }
        public BinaryFile(string path) { Path = path; }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint MsiOpenDatabaseW(string path, IntPtr mode, out uint handle);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint MsiDatabaseOpenViewW(uint database, string query, out uint handle);
    [DllImport("msi.dll")] private static extern uint MsiCreateRecord(uint fields);
    [DllImport("msi.dll")] private static extern uint MsiRecordSetInteger(uint record, uint field, int value);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint MsiRecordSetStringW(uint record, uint field, string value);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint MsiRecordSetStreamW(uint record, uint field, string value);
    [DllImport("msi.dll")] private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")] private static extern uint MsiViewClose(uint view);
    [DllImport("msi.dll")] private static extern uint MsiDatabaseCommit(uint database);
    [DllImport("msi.dll")] private static extern uint MsiCloseHandle(uint handle);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint MsiGetSummaryInformationW(uint database, string path, uint updates, out uint handle);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint MsiSummaryInfoSetPropertyW(uint summary, uint field, uint type, int number, IntPtr fileTime, string text);
    [DllImport("msi.dll")] private static extern uint MsiSummaryInfoPersist(uint summary);
}
'@
}

function Get-InstallerGuid([string] $Key) {
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Key))
    [guid]::new([byte[]]$hash[0..15]).ToString('B').ToUpperInvariant()
}

function Get-InstallerKey([string] $Prefix, [string] $Name) {
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Name.ToLowerInvariant()))
    $Prefix + [Convert]::ToHexString($hash).Substring(0, 20)
}

function Get-InstallerFileName([string] $Name, [string] $Key) {
    if ($Name -match '^[a-z0-9_~-]{1,8}(\.[a-z0-9_~-]{1,3})?$') { return $Name }
    $shortName = $Key.Substring(0, 8)
    $extension = [IO.Path]::GetExtension($Name)
    if ($extension -match '^\.[a-z0-9_~-]{1,3}$') { $shortName += $extension.ToUpperInvariant() }
    "${shortName}|$Name"
}

try {
    $payload = Join-Path $build 'payload'
    [void][IO.Directory]::CreateDirectory($payload)
    $allFiles = @(Get-ChildItem -LiteralPath $sourceDirectory.FullName -Recurse -Force | Sort-Object FullName)
    $files = @($allFiles | Where-Object { !$_.PSIsContainer })
    if ($allFiles | Where-Object { $_.Attributes -band 'ReparsePoint' }) { throw '安装源不能包含符号链接。' }
    if (!(Test-Path -LiteralPath (Join-Path $sourceDirectory.FullName 'RAMREMPad.exe') -PathType Leaf)) { throw '安装源缺少 RAMREMPad.exe。' }
    $entries = foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($sourceDirectory.FullName, $file.FullName).Replace('\', '/')
        if ($relative -match '(^|/)(\.local|\.git|profile|aux_code|.*\.userdb[^/]*|\.env[^/]*)(/|$)' -or
            $relative -match '(^|/)(fly_Chaifen\..*|flypy_full\.txt.*|.*\.custom\.yaml|.*\.dpapi|.*\.pending|.*\.log)$' -or
            $relative -match '[^ -~]') {
            throw "安装源包含不适合发布的路径：$relative"
        }
        $fileKey = Get-InstallerKey 'F' $relative
        [IO.File]::Copy($file.FullName, (Join-Path $payload $fileKey))
        [pscustomobject]@{ File = $file; Relative = $relative; Key = $fileKey; Hash = (Get-FileHash -LiteralPath $file.FullName).Hash }
    }

    $directive = @(
        '.OPTION EXPLICIT', '.Set CabinetNameTemplate=payload.cab', '.Set DiskDirectoryTemplate=.',
        '.Set Cabinet=on', '.Set Compress=on', '.Set CompressionType=MSZIP', '.Set MaxDiskSize=0',
        '.Set MaxCabinetSize=0', '.Set InfFileName=payload.inf', '.Set RptFileName=payload.rpt'
    ) + @($entries | ForEach-Object { 'payload\{0} {0}' -f $_.Key })
    [IO.File]::WriteAllLines((Join-Path $build 'payload.ddf'), [string[]]$directive, [Text.Encoding]::ASCII)
    Push-Location -LiteralPath $build
    try {
        & (Join-Path $env:SystemRoot 'System32/makecab.exe') /F payload.ddf | Out-Null
        if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists((Join-Path $build 'payload.cab'))) { throw '无法生成安装包的数据文件。' }
    } finally { Pop-Location }

    $installerPath = Join-Path $build 'RAMREMPad.msi'
    $msi = [RamRemPadMsiDatabase]::new($installerPath)
    try {
        foreach ($query in @(
            'CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) NOT NULL LOCALIZABLE PRIMARY KEY `Property`)',
            'CREATE TABLE `Directory` (`Directory` CHAR(72) NOT NULL, `Directory_Parent` CHAR(72), `DefaultDir` CHAR(255) NOT NULL LOCALIZABLE PRIMARY KEY `Directory`)',
            'CREATE TABLE `Component` (`Component` CHAR(72) NOT NULL, `ComponentId` CHAR(38), `Directory_` CHAR(72) NOT NULL, `Attributes` SHORT NOT NULL, `Condition` CHAR(255), `KeyPath` CHAR(72) PRIMARY KEY `Component`)',
            'CREATE TABLE `Feature` (`Feature` CHAR(38) NOT NULL, `Feature_Parent` CHAR(38), `Title` CHAR(64) LOCALIZABLE, `Description` CHAR(255) LOCALIZABLE, `Display` SHORT, `Level` SHORT NOT NULL, `Directory_` CHAR(72), `Attributes` SHORT NOT NULL PRIMARY KEY `Feature`)',
            'CREATE TABLE `FeatureComponents` (`Feature_` CHAR(38) NOT NULL, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Feature_`, `Component_`)',
            'CREATE TABLE `File` (`File` CHAR(72) NOT NULL, `Component_` CHAR(72) NOT NULL, `FileName` CHAR(255) NOT NULL LOCALIZABLE, `FileSize` LONG NOT NULL, `Version` CHAR(72), `Language` CHAR(20), `Attributes` SHORT, `Sequence` SHORT NOT NULL PRIMARY KEY `File`)',
            'CREATE TABLE `Media` (`DiskId` SHORT NOT NULL, `LastSequence` SHORT NOT NULL, `DiskPrompt` CHAR(64) LOCALIZABLE, `Cabinet` CHAR(255), `VolumeLabel` CHAR(32), `Source` CHAR(72) PRIMARY KEY `DiskId`)',
            'CREATE TABLE `Registry` (`Registry` CHAR(72) NOT NULL, `Root` SHORT NOT NULL, `Key` CHAR(255) NOT NULL LOCALIZABLE, `Name` CHAR(255) LOCALIZABLE, `Value` CHAR(0) LOCALIZABLE, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Registry`)',
            'CREATE TABLE `Shortcut` (`Shortcut` CHAR(72) NOT NULL, `Directory_` CHAR(72) NOT NULL, `Name` CHAR(128) NOT NULL LOCALIZABLE, `Component_` CHAR(72) NOT NULL, `Target` CHAR(72) NOT NULL, `Arguments` CHAR(255), `Description` CHAR(255) LOCALIZABLE, `Hotkey` SHORT, `Icon_` CHAR(72), `IconIndex` SHORT, `ShowCmd` SHORT, `WkDir` CHAR(72) PRIMARY KEY `Shortcut`)',
            'CREATE TABLE `Icon` (`Name` CHAR(72) NOT NULL, `Data` OBJECT NOT NULL PRIMARY KEY `Name`)',
            'CREATE TABLE `Upgrade` (`UpgradeCode` CHAR(38) NOT NULL, `VersionMin` CHAR(20), `VersionMax` CHAR(20), `Language` CHAR(255), `Attributes` LONG NOT NULL, `Remove` CHAR(255), `ActionProperty` CHAR(72) NOT NULL PRIMARY KEY `UpgradeCode`, `VersionMin`, `VersionMax`, `Language`, `Attributes`)',
            'CREATE TABLE `LaunchCondition` (`Condition` CHAR(255) NOT NULL, `Description` CHAR(255) NOT NULL LOCALIZABLE PRIMARY KEY `Condition`)'
        )) { $msi.Execute($query) }

        foreach ($table in 'InstallExecuteSequence', 'AdminExecuteSequence') {
            $msi.Execute(('CREATE TABLE `{0}` (`Action` CHAR(72) NOT NULL, `Condition` CHAR(255), `Sequence` SHORT PRIMARY KEY `Action`)' -f $table))
        }

        $upgradeCode = '{4C7EB35A-9C20-421A-A286-292D7D6B83EB}'
        $payloadManifest = @($entries | ForEach-Object { $_.Relative + ':' + $_.Hash }) -join "`n"
        $productCode = Get-InstallerGuid "RAMREMPad.MSI/$ProductVersion`n$payloadManifest"
        $iconPath = Join-Path $PSScriptRoot 'RAMREMPad.ico'
        $properties = [ordered]@{
            ProductName = 'RAMREMPad'; Manufacturer = 'RAMREMPad'; ProductCode = $productCode
            ProductVersion = $ProductVersion; ProductLanguage = '1033'; UpgradeCode = $upgradeCode
            INSTALLLEVEL = '1'; LIMITUI = '1'; ARPNOMODIFY = '1'; ARPNOREPAIR = '1'
            SecureCustomProperties = 'RAMREMPAD_OLD;RAMREMPAD_NEWER'
        }
        if (Test-Path -LiteralPath $iconPath -PathType Leaf) {
            $properties.ARPPRODUCTICON = 'RAMREMPad.ico'
            $msi.Execute('INSERT INTO `Icon` (`Name`, `Data`) VALUES (?, ?)',
                @('RAMREMPad.ico', [RamRemPadMsiDatabase+BinaryFile]::new($iconPath)))
        }
        foreach ($property in $properties.GetEnumerator()) {
            $msi.Execute('INSERT INTO `Property` (`Property`, `Value`) VALUES (?, ?)', @($property.Key, $property.Value))
        }

        function Add-InstallerDirectory([string] $Key, [string] $Parent, [string] $Name) {
            $parentKey = if ($Parent) { $Parent } else { $null }
            $msi.Execute('INSERT INTO `Directory` (`Directory`, `Directory_Parent`, `DefaultDir`) VALUES (?, ?, ?)',
                @($Key, $parentKey, $Name))
        }
        Add-InstallerDirectory 'TARGETDIR' '' 'SourceDir'
        Add-InstallerDirectory 'LocalAppDataFolder' 'TARGETDIR' '.'
        Add-InstallerDirectory 'LocalPrograms' 'LocalAppDataFolder' 'Programs'
        Add-InstallerDirectory 'INSTALLDIR' 'LocalPrograms' 'RAMREM~1|RAMREMPad'
        Add-InstallerDirectory 'DesktopFolder' 'TARGETDIR' '.'
        Add-InstallerDirectory 'ProgramMenuFolder' 'TARGETDIR' '.'

        $directoryKeys = @{ '' = 'INSTALLDIR' }
        function Get-InstallerDirectory([string] $Relative) {
            if ($directoryKeys.ContainsKey($Relative)) { return $directoryKeys[$Relative] }
            $slash = $Relative.LastIndexOf('/')
            $name = $Relative.Substring($slash + 1)
            $parent = if ($slash -lt 0) { '' } else { $Relative.Substring(0, $slash) }
            $key = Get-InstallerKey 'D' $Relative
            Add-InstallerDirectory $key (Get-InstallerDirectory $parent) (Get-InstallerFileName $name $key)
            $directoryKeys[$Relative] = $key
            $key
        }

        $msi.Execute('INSERT INTO `Feature` (`Feature`, `Title`, `Display`, `Level`, `Directory_`, `Attributes`) VALUES (?, ?, ?, ?, ?, ?)',
            @('Application', 'RAMREMPad', 1, 1, 'INSTALLDIR', 0))
        function Add-InstallerComponent([string] $Key, [string] $Directory, [string] $Identity) {
            $registryKey = 'R' + $Key
            $guid = Get-InstallerGuid "RAMREMPad.MSI.component/$Identity"
            $msi.Execute('INSERT INTO `Component` (`Component`, `ComponentId`, `Directory_`, `Attributes`, `KeyPath`) VALUES (?, ?, ?, ?, ?)',
                @($Key, $guid, $Directory, 260, $registryKey))
            $msi.Execute('INSERT INTO `FeatureComponents` (`Feature_`, `Component_`) VALUES (?, ?)', @('Application', $Key))
            $msi.Execute('INSERT INTO `Registry` (`Registry`, `Root`, `Key`, `Name`, `Value`, `Component_`) VALUES (?, ?, ?, ?, ?, ?)',
                @($registryKey, 1, 'Software\RAMREMPad\Installer', $Key, '#1', $Key))
        }

        $sequence = 0
        foreach ($entry in $entries) {
            $key = 'C' + $entry.Key
            $split = $entry.Relative.LastIndexOf('/')
            $directory = if ($split -lt 0) { '' } else { $entry.Relative.Substring(0, $split) }
            Add-InstallerComponent $key (Get-InstallerDirectory $directory) $entry.Relative
            $msi.Execute('INSERT INTO `File` (`File`, `Component_`, `FileName`, `FileSize`, `Attributes`, `Sequence`) VALUES (?, ?, ?, ?, ?, ?)',
                @($entry.Key, $key, (Get-InstallerFileName $entry.File.Name $entry.Key), [int]$entry.File.Length, 16384, (++$sequence)))
        }
        $msi.Execute('INSERT INTO `Media` (`DiskId`, `LastSequence`, `Cabinet`) VALUES (?, ?, ?)', @(1, $sequence, '#payload.cab'))
        $msi.Execute('INSERT INTO `_Streams` (`Name`, `Data`) VALUES (?, ?)',
            @('payload.cab', [RamRemPadMsiDatabase+BinaryFile]::new((Join-Path $build 'payload.cab'))))

        Add-InstallerComponent 'Shortcuts' 'INSTALLDIR' 'shortcuts'
        $msi.Execute('INSERT INTO `Registry` (`Registry`, `Root`, `Key`, `Name`, `Value`, `Component_`) VALUES (?, ?, ?, ?, ?, ?)',
            @('RInstallDirectory', 1, 'Software\RAMREMPad\Installer', 'InstallDirectory', '[INSTALLDIR]', 'Shortcuts'))
        $exe = Get-InstallerKey 'F' 'RAMREMPad.exe'
        foreach ($directory in 'DesktopFolder', 'ProgramMenuFolder') {
            $msi.Execute('INSERT INTO `Shortcut` (`Shortcut`, `Directory_`, `Name`, `Component_`, `Target`, `Description`, `WkDir`) VALUES (?, ?, ?, ?, ?, ?, ?)',
                @(('Link' + $directory), $directory, 'RAMREM~1|RAMREMPad', 'Shortcuts', ('[#{0}]' -f $exe), 'RAMREMPad', 'INSTALLDIR'))
        }

        $msi.Execute('INSERT INTO `Upgrade` (`UpgradeCode`, `VersionMax`, `Attributes`, `ActionProperty`) VALUES (?, ?, ?, ?)',
            @($upgradeCode, $ProductVersion, 512, 'RAMREMPAD_OLD'))
        $msi.Execute('INSERT INTO `Upgrade` (`UpgradeCode`, `VersionMin`, `Attributes`, `ActionProperty`) VALUES (?, ?, ?, ?)',
            @($upgradeCode, $ProductVersion, 2, 'RAMREMPAD_NEWER'))
        $msi.Execute('INSERT INTO `LaunchCondition` (`Condition`, `Description`) VALUES (?, ?)',
            @('Installed OR NOT RAMREMPAD_NEWER', 'A newer version of RAMREMPad is already installed.'))

        $installSequence = [ordered]@{
            FindRelatedProducts = 25; LaunchConditions = 100; CostInitialize = 800; FileCost = 900; CostFinalize = 1000
            InstallValidate = 1400; InstallInitialize = 1500; RemoveExistingProducts = 1501; ProcessComponents = 1600
            UnpublishFeatures = 1800; RemoveRegistryValues = 2600; RemoveShortcuts = 3200; RemoveFiles = 3500
            RemoveFolders = 3600; CreateFolders = 3700; InstallFiles = 4000; CreateShortcuts = 4500
            WriteRegistryValues = 5000; RegisterUser = 6000; RegisterProduct = 6100
            PublishFeatures = 6300; PublishProduct = 6400; InstallFinalize = 6600
        }
        $adminSequence = [ordered]@{
            CostInitialize = 800; FileCost = 900; CostFinalize = 1000; InstallValidate = 1400
            InstallInitialize = 1500; InstallFiles = 4000; InstallAdminPackage = 3900; InstallFinalize = 6600
        }
        foreach ($action in $installSequence.GetEnumerator()) {
            $msi.Execute('INSERT INTO `InstallExecuteSequence` (`Action`, `Sequence`) VALUES (?, ?)', @($action.Key, $action.Value))
        }
        foreach ($action in $adminSequence.GetEnumerator()) {
            $msi.Execute('INSERT INTO `AdminExecuteSequence` (`Action`, `Sequence`) VALUES (?, ?)', @($action.Key, $action.Value))
        }
        $msi.WriteSummary([guid]::NewGuid().ToString('B').ToUpperInvariant())
        $msi.Commit()
    } finally { $msi.Dispose() }

    [IO.File]::Move($installerPath, $destination, $true)
    Write-Output $destination
} finally {
    $verified = Get-Item -LiteralPath $build -Force
    if ($verified.Parent.FullName -eq $buildParent -and $verified.Name -match '^\.msi-build-[a-f0-9]{32}$' -and
        !($verified.Attributes -band 'ReparsePoint')) {
        Remove-Item -LiteralPath $verified.FullName -Recurse -Force
    }
}
