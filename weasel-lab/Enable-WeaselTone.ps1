function Add-WeaselLearningFilter([string] $Schema) {
    $learning = 'lua_filter@*ramrempad_learning*filter'
    $shapes = 'lua_filter@*ramrempad_learning*shape_choices'
    $emoji = [regex] '(?m)^(    - ("?)simplifier@emoji_suggestion\2[ \t]*(?:#[^\r\n]*)?)(\r?)$'
    if ($emoji.Matches($Schema).Count -ne 1) { throw '找不到小鹤方案的候选过滤器。' }
    return $emoji.Replace($Schema, {
        param($match)
        $quote = $match.Groups[2].Value
        $line = $match.Groups[1].Value
        $eol = $match.Groups[3].Value + "`n"
        if (!$Schema.Contains($learning)) { $line = "    - $quote$learning$quote$eol$line" }
        if (!$Schema.Contains($shapes)) { $line += "$eol    - $quote$shapes$quote" }
        $line + $match.Groups[3].Value
    })
}

function Remove-WeaselChaifenFilter([string] $Schema) {
    # Keep the separate Uu radical lookup. Only the optional OpenCC comment filter uses this table.
    $schema = [regex]::Replace($Schema, '(?m)^  - name: chaifen\b[^\r\n]*\r?\n(?:    [^\r\n]*\r?\n)+', '')
    $schema = [regex]::Replace($schema, '(?m)^    - "?simplifier@chaifen_cc\b[^\r\n]*\r?\n', '')
    $schema = [regex]::Replace($schema, '(?m)^    - \{[^\r\n]*toggle: chaifen\b[^\r\n]*\r?\n', '')
    $schema = [regex]::Replace($schema, '(?m)^(?:# 鹤形拆字辅助滤镜\r?\n)?chaifen_cc:\r?\n(?:  [^\r\n]*\r?\n)+', '')
    if ($schema -match 'chaifen') { throw '小鹤方案仍引用拆字滤镜，请检查上游配置。' }
    return $schema
}

function Set-WeaselOptionalAuxiliaryFilter([string] $Path) {
    $filter = [IO.File]::ReadAllText($Path)
    if ($filter.Contains('-- RAMREMPad: optional user dictionary')) { return }
    $openFile = [regex] "(?ms)^    local defaultFile = .*?(?=^    local auxCodes = \{\})"
    $initialize = '    AuxFilter.aux_code = AuxFilter.readAuxTxt(env.name_space)'
    $condition = 'if not string.find(inputCode, env.trigger_key_string) and env.show_aux_notice ~= "always" then'
    if ($openFile.Matches($filter).Count -ne 1 -or !$filter.Contains($initialize) -or !$filter.Contains($condition)) {
        throw '薄荷辅助码滤镜与预期不符。'
    }
    $filter = $openFile.Replace($filter, @'
    -- RAMREMPad: optional user dictionary, with no shared or alternate fallback.
    local path = rime_api.get_user_data_dir() .. "/lua/aux_code/" .. txtpath .. ".txt"
    local file = io.open(path, "r")
    if not file then return {} end

'@)
    $filter = $filter.Replace($initialize, @'
    AuxFilter.aux_code = AuxFilter.readAuxTxt(env.name_space)
    if not next(AuxFilter.aux_code) then
        env.engine.context:set_option("ramrempad_no_shape_codes", true)
        env.engine.context:set_option("ramrempad_no_inline_aux", true)
        return
    end
'@)
    $filter = $filter.Replace($condition, 'if not env.trigger_key or (not string.find(inputCode, env.trigger_key_string) and env.show_aux_notice ~= "always") then')
    $filter = $filter.Replace('    env.notifier:disconnect()', '    if env.notifier then env.notifier:disconnect() end')
    $filter = $filter.Replace('clean_line:match(', '(clean_line or ""):match(')
    [IO.File]::WriteAllText($Path, $filter)
}

function Enable-WeaselTone([string] $SchemaPath) {
    $schema = Remove-WeaselChaifenFilter ([IO.File]::ReadAllText($SchemaPath))
    $processor = [regex] '(?m)^(    - key_binder[^\r\n]*)'
    $segmentor = [regex] '(?m)^(    - abc_segmentor[ \t]*(?:#[^\r\n]*)?\r?)$'
    $translator = [regex] '(?m)^(    - script_translator[ \t]*(?:#[^\r\n]*)?)(\r?)$'
    $alphabet = [regex] '(?m)^(  alphabet: [a-zA-Z;]+)([ \t]*\r?)$'
    $algebra = [regex] '(?m)(^  algebra:\r?\n)((?:^    - [^\r\n]*\r?\n)+)'
    if ($processor.Matches($schema).Count -ne 1 -or $segmentor.Matches($schema).Count -ne 1 -or
        $translator.Matches($schema).Count -ne 1 -or $alphabet.Matches($schema).Count -ne 1 -or
        $algebra.Matches($schema).Count -ne 1) {
        throw '小鹤方案的处理器、字符表或拼写规则与预期不符。'
    }
    $schema = $processor.Replace($schema, ('    - lua_processor@*xiaohe_tone' + "`n" + '$1'))
    $schema = $segmentor.Replace($schema, ('    - lua_segmentor@*xiaohe_inline_aux*segmentor' + "`n" + '$1'))
    $schema = $translator.Replace($schema, ('$1' + "`n" + '    - lua_translator@*xiaohe_inline_aux*translator$2'))
    $schema = $alphabet.Replace($schema, '${1}7890$2')

    # Keep bare spellings and add a spelling ending in the corresponding tone key.
    $toneRules = @('    - derive/^((?:[a-z]|ü)+)$/$1④/')
    $vowels = [ordered] @{ a = 'āáǎà'; o = 'ōóǒò'; e = 'ēéěè'; i = 'īíǐì'; u = 'ūúǔù'; v = 'ǖǘǚǜ' }
    foreach ($base in $vowels.Keys) {
        for ($i = 0; $i -lt 4; $i++) {
            $toneRules += '    - derive/{0}([a-z]*)$/{1}$1{2}/' -f $vowels[$base][$i], $base, '①②③④'[$i]
        }
    }
    $toneRules += '    - derive/ń([a-z]*)$/ń$1②/', '    - derive/ň([a-z]*)$/ň$1③/',
        '    - derive/ǹ([a-z]*)$/ǹ$1④/', '    - derive/ḿ([a-z]*)$/m$1②/', '    - derive/m̀([a-z]*)$/m$1④/',
        '    - xlit/①②③④/7890/'
    $schema = $algebra.Replace($schema, {
        param($block)
        # The shared ing|uai key has an end anchor on each branch.
        $rules = [regex]::Replace($block.Groups[2].Value, '\$(?=[/|])', '(?=[7890]?$$)')
        $block.Groups[1].Value + ($toneRules -join "`n") + "`n" + $rules
    })
    $schema += "`nxiaohe_inline_aux_lookup:`n  __include: translator`n  enable_user_dict: false`n"
    [IO.File]::WriteAllText($SchemaPath, (Add-WeaselLearningFilter $schema))
}
