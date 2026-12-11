function Add-WeaselLearningFilter([string] $Schema) {
    $filter = '    - lua_filter@*ramrempad_learning*filter'
    if ($Schema.Contains($filter)) { return $Schema }
    $emoji = [regex] '(?m)^(    - simplifier@emoji_suggestion[ \t]*(?:#[^\r\n]*)?\r?)$'
    if ($emoji.Matches($Schema).Count -ne 1) { throw '找不到小鹤方案的候选过滤器。' }
    return $emoji.Replace($Schema, ($filter + "`n" + '$1'))
}

function Enable-WeaselTone([string] $SchemaPath) {
    $schema = [IO.File]::ReadAllText($SchemaPath)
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
