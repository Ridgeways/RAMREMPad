[CmdletBinding()]
param(
    [switch] $Deploy,
    [switch] $Tone,
    [string] $Keys,
    [string] $ContextKeys,
    [string] $DataDirectory,
    [ValidateSet(',', '.', 'space')]
    [string] $CommitWith
)

$ErrorActionPreference = 'Stop'
$localRoot = Join-Path $PSScriptRoot '.local'
if ($Tone) { $localRoot = Join-Path $localRoot 'tone' }
if ($DataDirectory) { $localRoot = [IO.Path]::GetFullPath($DataDirectory) }
$user = Join-Path $localRoot 'user'
$shared = Join-Path $localRoot 'shared'
$build = Join-Path $user 'build'
$logs = Join-Path $localRoot 'logs'
$temp = Join-Path $localRoot 'tmp'
$dll = Join-Path $localRoot 'runtime/rime.dll'
if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
    throw 'Prepare the isolated Rime data first. For RAMREMPad, run ramrempad/Prepare-Input.ps1.'
}
if (-not $Deploy -and -not (Test-Path -LiteralPath (Join-Path $build 'double_pinyin_flypy.prism.bin'))) {
    throw 'Run Test-WeaselLab.ps1 -Deploy to compile the isolated configuration.'
}

$scopedEnvironment = @{
    TEMP = $temp
    TMP = $temp
    TMPDIR = $temp
    DOTNET_CLI_HOME = (Join-Path $localRoot 'dotnet')
}
$savedEnvironment = @{}
$lab = $null
foreach ($path in @($localRoot, $user, $shared, $build, $logs, $temp)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band 'ReparsePoint')) {
        throw "Runtime locations must use project-local directories: $path"
    }
    [void] [IO.Directory]::CreateDirectory($path)
}

function Invoke-Keys([string] $Name, [string] $Sequence, [string] $EndKey) {
    $lab.Clear()
    [void] $lab.TakeCommit()
    $unhandled = 0
    $early = [System.Text.StringBuilder]::new()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    foreach ($key in $Sequence.ToCharArray()) {
        if (-not $lab.Press($key)) { $unhandled++ }
        [void] $early.Append($lab.TakeCommit())
    }
    $candidate = $lab.Candidates()
    $timer.Stop()
    $typed = $lab.Input()
    $committed = ''
    if ($EndKey) {
        $key = if ($EndKey -eq 'space') { [char] ' ' } else { [char] $EndKey }
        [void] $lab.Press($key)
        $committed = $lab.TakeCommit()
    }
    [pscustomobject] @{
        name = $Name
        keys = $Sequence.Length
        raw_keys = $typed.Length
        unhandled_keys = $unhandled
        early_commit = $early.ToString()
        candidates = @($candidate)
        punctuation = $EndKey
        commit = $committed
        elapsed_ms = [math]::Round($timer.Elapsed.TotalMilliseconds, 2)
    }
}

try {
    foreach ($name in $scopedEnvironment.Keys) {
        $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $scopedEnvironment[$name], 'Process')
    }
    if (-not ('RimeLab' -as [type])) {
        Add-Type -LiteralPath @(
            (Join-Path $PSScriptRoot 'RimeLab.cs')
            (Join-Path $PSScriptRoot 'RimeLab.English.cs')
        )
    }
    $lab = [RimeLab]::new($dll, $shared, $user, $build, $logs, [bool] $Deploy)
    if ($PSBoundParameters.ContainsKey('Keys')) {
        $context = ''
        if ($ContextKeys) { $context = (Invoke-Keys 'context' $ContextKeys 'space').commit }
        $result = Invoke-Keys 'custom' $Keys $CommitWith
        $result | Add-Member -NotePropertyName context_committed -NotePropertyValue $context
        $result | ConvertTo-Json -Depth 4 -Compress
        return
    }

    $schemas = $lab.Schemas()
    if ($schemas.Count -ne 1 -or $schemas[0] -ne 'double_pinyin_flypy') {
        throw "Expected the sole selectable scheme to be Xiaohe. Found: $($schemas -join ', ')"
    }

    $leadIn = Invoke-Keys '你好' 'nihc' 'space'
    $short = Invoke-Keys '世界' 'uijp' '.'
    $short | Add-Member -NotePropertyName context_committed -NotePropertyValue $leadIn.commit
    $comma = Invoke-Keys '小鹤/逗号' 'xnhe' ','
    $shapePath = Join-Path $user 'lua/aux_code/flypy_full.txt'
    $hasAuxiliary = Test-Path -LiteralPath $shapePath -PathType Leaf
    $shapes = @{}
    if ($hasAuxiliary) {
        foreach ($line in [IO.File]::ReadLines($shapePath)) {
            if ($line -cmatch '^([几网])=([a-z]{2})$') { $shapes[$Matches[1]] = $Matches[2] }
            if ($shapes.Count -eq 2) { break }
        }
    }
    $wubi = Invoke-Keys 'Uw 五笔反查' 'Uwggll' ''
    $radical = Invoke-Keys 'Uu 部件反查' 'Uuhg' ''
    $stroke = Invoke-Keys 'Ui 笔画反查' 'Uih' ''
    $english = Invoke-Keys '英语混输' 'hello' ''
    $longKeys = 'woxiji' * 40
    $long = Invoke-Keys '240 连续键与句号' $longKeys '.'

    $cases = @($short, $comma, $wubi, $radical, $stroke, $english, $long)
    $tests = [ordered] @{
        period_commits = $short.commit.EndsWith('。')
        lead_in_commits = ($leadIn.commit -eq '你好')
        comma_commits = $comma.commit.EndsWith('，')
        wubi_returns_yi = ($wubi.candidates -contains '一')
        components_return_yi = ($radical.candidates -contains '一')
        strokes_return_yi = ($stroke.candidates -contains '一')
        english_returns_hello = ($english.candidates -contains 'hello')
        holds_240_keys = ($long.raw_keys -eq 240 -and -not $long.early_commit -and $long.unhandled_keys -eq 0)
        commits_long_with_period = ($long.commit.EndsWith('。') -and $long.commit.Length -eq 121)
    }
    if ($shapes.ContainsKey('几')) {
        $aux = Invoke-Keys '；形码' ('ji;' + $shapes['几']) ''
        $cases += $aux
        $tests.aux_returns_ji = ($aux.candidates -contains '几')
    } elseif ($Tone -and !$hasAuxiliary) {
        $aux = Invoke-Keys '未导入形码表时分号上屏' 'xnhe;' ''
        $slash = Invoke-Keys '未导入形码表时斜线标点' 'xnhe/' ''
        $cases += $aux, $slash
        $tests.no_table_semicolon_commits = ($aux.early_commit.EndsWith('；') -and $aux.raw_keys -eq 0)
        $tests.no_table_slash_punctuation = ($slash.candidates -contains '/')
    }
    if ($Tone) {
        $midTone = Invoke-Keys '带声调的 ing 后续打' 'jkjk0xlgr' '.'
        $cases += $midTone
        $tests.toned_ing_continues_to_commit = ($midTone.raw_keys -eq 9 -and !$midTone.early_commit -and
            $midTone.unhandled_keys -eq 0 -and $midTone.commit.EndsWith('相关。') -and $midTone.commit.Length -eq 5)
    }
    if ($Tone -and $shapes.ContainsKey('网')) {
        $code = $shapes['网']
        $inline = @("wh9/$($code)ye", "wh/$($code)9ye", "wh/$($code[0])9$($code[1])ye") |
            ForEach-Object { Invoke-Keys '带声调的间接辅后续打' $_ '.' }
        $cases += $inline
        $tests.inline_aux_tone_placements_commit = @($inline | Where-Object {
            $_.raw_keys -eq 8 -and !$_.early_commit -and $_.unhandled_keys -eq 0 -and $_.commit -eq '网页。'
        }).Count -eq 3
    }
    $result = [pscustomobject] @{ schemas = $schemas; checks = $tests; cases = $cases }
    $result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $localRoot 'smoke.json') -Encoding utf8
    $result.checks
    if ($tests.Values -contains $false) { throw 'An isolated Rime smoke check failed. See .local/smoke.json.' }
}
finally {
    if ($null -ne $lab) { $lab.Dispose() }
    foreach ($name in $savedEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name], 'Process')
    }
}
