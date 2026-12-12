#requires -Version 7.4
[CmdletBinding()]
param(
    [string] $DependencyCache = (Join-Path $PSScriptRoot '.local/input-download'),
    [string] $SevenZip
)

$ErrorActionPreference = 'Stop'
$lab = Join-Path (Split-Path -Parent $PSScriptRoot) 'weasel-lab'
. (Join-Path $lab 'Enable-WeaselTone.ps1')

$mintRevision = '402bd08f78e624b592c6eaadf56c7d57e5110f9a'
$mintHash = 'F99640F908E7CAA449A4E9890426D2C4AA57D5BF29B8AF0CCEABCEBB94A1DF90'
$weaselHash = 'CF509534A8F5F8AF9C98ED7CBB8F135439F145A8CBE7E50EDE42BB5B5AB45C29'
$rimeVersion = '1.18.0'
$rimeArchiveName = "rime-$rimeVersion-Windows-msvc-x64.7z"
$rimeArchiveHash = 'A10F0ADABBE4AFF889CE9555F9EBEA9857D2CE565E25246EFE9C9D878D3CBAD7'
$rimeHash = '61F5793A3DFFD532B06CD9AEF4DB0314C4ABCBF75D007E4B4DA813BD910C7E62'
$mintFiles = @(
    'LICENSE', 'default.yaml', 'weasel.yaml', 'symbols.yaml',
    'double_pinyin_flypy.schema.yaml', 'rime_mint.dict.yaml',
    'melt_eng.dict.yaml', 'melt_eng.schema.yaml',
    'radical_pinyin.dict.yaml', 'radical_pinyin_flypy.schema.yaml',
    'stroke.dict.yaml', 'stroke.schema.yaml', 'wubi98_mint.dict.yaml', 'wubi98_mint.schema.yaml',
    'dicts/rime_mint.chars.dict.yaml', 'dicts/rime_mint.base.dict.yaml',
    'dicts/rime_mint.compatible.dict.yaml', 'dicts/rime_mint.correlation.dict.yaml',
    'dicts/rime_mint.ext.dict.yaml', 'dicts/other_kaomoji.dict.yaml', 'dicts/rime_ice.others.dict.yaml',
    'dicts/rime_ice.en.dict.yaml', 'dicts/rime_ice.en_ext.dict.yaml', 'dicts/rime_ice.cn_en_flypy.txt',
    'dicts/wubi98_base.dict.yaml',
    'lua/auxCode_filter.lua', 'lua/autocap_filter.lua',
    'lua/chineseLunarCalendar_translator.lua', 'lua/codeLengthLimit_processor.lua', 'lua/corrector_filter.lua',
    'lua/force_gc.lua', 'lua/mint_calculator_translator.lua', 'lua/number_translator.lua',
    'lua/reduce_english_filter.lua', 'lua/select_character.lua', 'lua/shijian.lua', 'lua/super_preedit.lua',
    'opencc/emoji.json', 'opencc/emoji.txt', 'opencc/spoken.txt', 'opencc/others.txt'
)
$sharedFiles = @(
    'essay.txt', 'key_bindings.yaml', 'punctuation.yaml', 'opencc/s2t.json',
    'opencc/STPhrases.ocd2', 'opencc/STCharacters.ocd2'
)
$local = Join-Path $lab '.local'
$tone = Join-Path $local 'tone'
[void][IO.Directory]::CreateDirectory($local)
if (Test-Path -LiteralPath $tone) {
    throw '已存在 weasel-lab/.local/tone。请在干净的 RAMREMPad 源码目录中准备公开输入资源。'
}

if (!$SevenZip) {
    $SevenZip = (Get-Command 7z.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (!$SevenZip) {
        $candidate = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) '7-Zip/7z.exe'
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $SevenZip = $candidate }
    }
}
if (!$SevenZip) { throw '请先安装 7-Zip，或用 -SevenZip 指定 7z.exe 的完整路径。' }

function Get-VerifiedDownload([string] $Name, [string] $Url, [string] $Hash) {
    $path = Join-Path $DependencyCache $Name
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($DependencyCache))
        $temp = "$path.$([guid]::NewGuid().ToString('N')).part"
        try {
            Invoke-WebRequest -Uri $Url -OutFile $temp -TimeoutSec 180
            if ((Get-FileHash -LiteralPath $temp).Hash -ne $Hash) { throw "下载校验失败：$Name" }
            [IO.File]::Move($temp, $path, $true)
        } finally {
            [IO.File]::Delete($temp)
        }
    }
    if ((Get-FileHash -LiteralPath $path).Hash -ne $Hash) { throw "缓存校验失败：$path" }
    return $path
}

$mintZip = Get-VerifiedDownload 'oh-my-rime-402bd08.zip' `
    "https://codeload.github.com/Mintimate/oh-my-rime/zip/$mintRevision" $mintHash
$weaselInstaller = Get-VerifiedDownload 'weasel-0.17.4.0-installer.exe' `
    'https://github.com/rime/weasel/releases/download/0.17.4/weasel-0.17.4.0-installer.exe' $weaselHash
$rimeArchive = Get-VerifiedDownload $rimeArchiveName `
    "https://github.com/rime/librime/releases/download/$rimeVersion/$rimeArchiveName" $rimeArchiveHash

$staging = Join-Path $local ('.prepare-' + [guid]::NewGuid().ToString('N'))
$data = Join-Path $staging 'tone'
$user = Join-Path $data 'user'
$shared = Join-Path $data 'shared'
$runtime = Join-Path $data 'runtime'
$extracted = Join-Path $staging 'weasel'
$rimeExtracted = Join-Path $staging 'librime'
[void][IO.Directory]::CreateDirectory($data)
try {
    $archive = [IO.Compression.ZipFile]::OpenRead($mintZip)
    try {
        foreach ($file in $mintFiles) {
            $entry = $archive.GetEntry("oh-my-rime-$mintRevision/$file")
            if (!$entry) { throw "公开薄荷快照缺少 $file。" }
            $path = Join-Path $user $file
            [void][IO.Directory]::CreateDirectory((Split-Path -Parent $path))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path)
        }
    } finally {
        $archive.Dispose()
    }

    $archivePaths = @('LICENSE.txt') + @($sharedFiles | ForEach-Object { "data/$_" })
    & $SevenZip x $weaselInstaller "-o$extracted" -aou -y @archivePaths | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7-Zip 提取小狼毫失败，退出码 $LASTEXITCODE。" }
    & $SevenZip x $rimeArchive "-o$rimeExtracted" -y 'dist/lib/rime.dll' 'version-info.txt' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7-Zip 提取 librime 失败，退出码 $LASTEXITCODE。" }
    $rimeDll = Join-Path $rimeExtracted 'dist/lib/rime.dll'
    if (!(Test-Path -LiteralPath $rimeDll -PathType Leaf) -or (Get-FileHash -LiteralPath $rimeDll).Hash -ne $rimeHash) {
        throw "官方发布包中的 x64 librime $rimeVersion 校验失败。"
    }
    [void][IO.Directory]::CreateDirectory($runtime)
    Copy-Item -LiteralPath $rimeDll, (Join-Path $rimeExtracted 'version-info.txt') -Destination $runtime
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'librime.LICENSE') -Destination $runtime
    Copy-Item -LiteralPath (Join-Path $extracted 'LICENSE.txt') -Destination (Join-Path $runtime 'weasel-data.LICENSE')
    foreach ($file in $sharedFiles) {
        $destination = Join-Path $shared $file
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
        Copy-Item -LiteralPath (Join-Path $extracted "data/$file") -Destination $destination
    }

    # OpenCC 1.4 requires an explicit match policy for grouped dictionaries. Older configs already use short_circuit by default.
    foreach ($path in (Join-Path $shared 'opencc/s2t.json'), (Join-Path $user 'opencc/emoji.json')) {
        $config = [IO.File]::ReadAllText($path) | ConvertFrom-Json -AsHashtable
        $group = $config.conversion_chain[0].dict
        if ($group.type -eq 'group' -and !$group.Contains('match_policy')) {
            $group['match_policy'] = 'short_circuit'
            [IO.File]::WriteAllText($path, ($config | ConvertTo-Json -Depth 20) + "`n")
        }
    }

    $dictionaryPath = Join-Path $user 'rime_mint.dict.yaml'
    $dictionary = [regex]::Replace([IO.File]::ReadAllText($dictionaryPath),
        '(?m)^[ \t]+- dicts/custom_simple\b[^\r\n]*\r?\n', '')
    [IO.File]::WriteAllText($dictionaryPath, $dictionary)

    $defaultPath = Join-Path $user 'default.yaml'
    $default = [IO.File]::ReadAllText($defaultPath)
    $default = [regex]::Replace($default, '(?m)^schema_list:\r?\n(?:[ \t]+-[^\r\n]*\r?\n)+',
        "schema_list:`n  - schema: double_pinyin_flypy`n")
    $default = [regex]::Replace($default, '(?m)^[ \t]*- \{[^\r\n]*accept: (?:comma|period), send: Page_(?:Up|Down) \}[^\r\n]*\r?\n', '')
    [IO.File]::WriteAllText($defaultPath, $default)
    Copy-Item -LiteralPath $defaultPath, (Join-Path $user 'weasel.yaml') -Destination $shared

    Set-Content -LiteralPath (Join-Path $user 'double_pinyin_flypy.custom.yaml') -Encoding utf8 -Value @'
patch:
  codeLengthLimit_processor: 256
  "translator/contextual_suggestions": true
  "translator/max_homophones": 7
  "translator/max_homographs": 7
  "punctuator/half_shape/,": {commit: "，"}
  "punctuator/half_shape/.": {commit: "。"}
  "punctuator/full_shape/,": {commit: "，"}
  "punctuator/full_shape/.": {commit: "。"}
'@
    Set-Content -LiteralPath (Join-Path $user 'wubi98_mint.custom.yaml') -Encoding utf8 -Value @'
patch:
  "schema/dependencies": [melt_eng]
  "rime_mint/prism": double_pinyin_flypy
'@
    Set-Content -LiteralPath (Join-Path $user 'stroke.custom.yaml') -Encoding utf8 -Value @'
patch:
  "schema/dependencies": []
  "reverse_lookup/dictionary": rime_mint
  "reverse_lookup/prism": double_pinyin_flypy
'@
    Enable-WeaselTone (Join-Path $user 'double_pinyin_flypy.schema.yaml')
    Set-WeaselOptionalAuxiliaryFilter (Join-Path $user 'lua/auxCode_filter.lua')
    Copy-Item -LiteralPath (Join-Path $lab 'xiaohe_tone.lua') -Destination (Join-Path $user 'lua')
    Copy-Item -LiteralPath (Join-Path $lab 'xiaohe_inline_aux.lua') -Destination (Join-Path $user 'lua')
    Copy-Item -LiteralPath (Join-Path $lab 'ramrempad_learning.lua') -Destination (Join-Path $user 'lua')
    # Wait for librime to release its log files before moving the deployed directory.
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NonInteractive -File (Join-Path $lab 'Test-WeaselLab.ps1') -Tone -Deploy -DataDirectory $data
    if ($LASTEXITCODE -ne 0) { throw "librime 输入资源部署失败，退出码 $LASTEXITCODE。" }
    [IO.Directory]::Move($data, $tone)
} catch {
    $logs = Join-Path $data 'logs'
    if (Test-Path -LiteralPath $logs -PathType Container) {
        Move-Item -LiteralPath $logs -Destination (Join-Path $local ('input-setup-logs-' + [Guid]::NewGuid().ToString('N')))
    }
    throw
} finally {
    if (Test-Path -LiteralPath $staging -PathType Container) {
        $resolvedStaging = (Resolve-Path -LiteralPath $staging).Path
        $resolvedLocal = (Resolve-Path -LiteralPath $local).Path
        if ((Split-Path -Parent $resolvedStaging) -ne $resolvedLocal) { throw "临时路径无效：$resolvedStaging" }
        Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
    }
}
