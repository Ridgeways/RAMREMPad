local tones = '7890'

local function phonetic_slot(input, caret)
    local separator = input:find(';', 1, true)
    if separator and caret >= separator then return end
    while caret > 0 and input:sub(caret, caret):match('[ `]') do caret = caret - 1 end
    local start = input:find('[^ `]') or #input + 1
    while start + 1 <= caret do
        if not input:sub(start, start + 1):match('^[a-z][a-z]$') then return end
        local pair_end = start + 1
        local tone_end = pair_end + (input:sub(pair_end + 1, pair_end + 1):match('[7890]') and 1 or 0)
        local slash = input:sub(tone_end + 1, tone_end + 1) == '/'
        local last = slash and (tone_end + 1 + #input:match('^[a-z]?[a-z]?', tone_end + 2)) or tone_end
        if caret <= last then return pair_end, tone_end, slash end
        start = last + 1
        while input:sub(start, start):match('[ `]') do start = start + 1 end
    end
end

local function binding(context, name, fallback)
    local value = context:get_property(name)
    return value and value ~= '' and value or fallback
end

local function learned_phrases(candidate)
    if not candidate then return '' end
    local genuine = candidate:get_genuine()
    if genuine.start ~= 0 then return '' end
    local spans = {}
    local function add(entry, start, length)
        if entry and entry.commit_count >= 2 and length >= 4 then
            spans[#spans + 1] = start .. ':' .. length
        end
    end
    if genuine.type == 'user_phrase' then
        local phrase = genuine:to_phrase()
        add(phrase and phrase.entry, 0, genuine._end)
    else
        local sentence = genuine:to_sentence()
        if sentence then
            local entries = sentence.entrys
            local start = 0
            for i, length in ipairs(sentence.word_lengths) do
                add(entries[i], start, length)
                start = start + length
            end
        end
    end
    return table.concat(spans, ',')
end

local function process(key, env)
    if key.keycode == 0xffdf and not key:release() then
        local ctx = env.engine.context
        local text = ctx:get_property('ramrempad_reverse_text')
        if text and text ~= '' and ReverseLookup then
            env.ramrempad_reverse_dictionary = env.ramrempad_reverse_dictionary or ReverseLookup('rime_mint')
            if not env.ramrempad_reverse_dictionary then return 1 end
            local readings = {}
            for _, codepoint in utf8.codes(text) do
                readings[#readings + 1] = env.ramrempad_reverse_dictionary:lookup(utf8.char(codepoint)) or ''
            end
            ctx:set_property('ramrempad_reverse_readings', table.concat(readings, '\n'))
        end
        return 1
    end
    -- 用 F35 查询原生首选是否来自用户词库，保持组词内容不变。
    if key.keycode == 0xffe0 and not key:release() then
        local ctx = env.engine.context
        ctx:set_property('ramrempad_learned_phrases', learned_phrases(ctx:get_selected_candidate()))
        return 1
    end
    local code = key.keycode
    if code < 0x20 or code > 0x7e or (code >= 0x41 and code <= 0x5a) or
        (code >= 0x61 and code <= 0x7a) or (code >= 0x31 and code <= 0x36) or
        key:release() or key:ctrl() or key:alt() or key:shift() or key:super() then return 2 end

    local ctx = env.engine.context
    if not ctx:is_composing() or ctx:get_option('ascii_mode') then return 2 end
    local character = string.char(code)
    local input, caret = ctx.input, ctx.caret_pos
    local limit = env.engine.schema.config:get_int('codeLengthLimit_processor')
    local inline_enabled = not ctx:get_option('ramrempad_no_inline_aux')
    if inline_enabled and character == binding(ctx, 'ramrempad_inline_aux_trigger', '/') then
        local _, tone_end, slash = phonetic_slot(input, caret)
        if tone_end == caret and not slash and (not limit or #input < limit) then
            ctx:push_input('/')
            return 1
        end
    end
    local rear = binding(ctx, 'ramrempad_rear_aux_trigger', ';')
    local rear_enabled = not ctx:get_option('ramrempad_no_shape_codes')
    if rear_enabled and character == rear then
        if rear == ';' then return 2 end
        if limit and #input >= limit then return 0 end
        ctx:push_input(';')
        return 1
    end
    local inline_input = inline_enabled and input:find('/', 2, true)
    if character:match('^[ .,!%?]$') then
        if inline_input and not ctx:has_menu() then return 1 end
        -- Choose the shape-filtered candidate before the punctuator handles the mark.
        if character ~= ' ' and caret == #input and ctx:has_menu() and
            (inline_input or input:match('^[a-z7890]+;[a-z][a-z]?$')) then
            env.engine:process_key(KeyEvent('space'))
        end
        return 2
    end
    local triggers = binding(ctx, 'ramrempad_tone_triggers', tones)
    local tone_index = not ctx:get_option('ramrempad_no_tone_keys') and triggers:find(character, 1, true)
    if tone_index then
        local pair_end, tone_end = phonetic_slot(input, caret)
        if pair_end then
            local extra = pair_end + 1 - tone_end
            if limit and #input + extra > limit then return 0 end
            ctx.input = input:sub(1, pair_end) .. tones:sub(tone_index, tone_index) .. input:sub(tone_end + 1)
            ctx.caret_pos = caret + extra
            return 1
        end
    end
    if tones:find(character, 1, true) then
        -- Keypad events bypass the speller's tone alphabet.
        return env.engine:process_key(KeyEvent('KP_' .. character)) and 1 or 0
    end
    if character == ';' then
        ctx:commit()
        env.engine:commit_text(ctx:get_option('ascii_punct') and ';' or '；')
        return 1
    end
    return 2
end

-- The standalone tone experiment loads this processor without the editor's learning policy.
if package.searchpath('ramrempad_learning', package.path) then
    local learning = require('ramrempad_learning')
    return { init = learning.init, fini = learning.fini, func = process }
end

return process
