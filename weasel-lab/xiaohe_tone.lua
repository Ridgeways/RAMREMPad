local tones = '7890'

-- Home and the arrow keys can park just before the first pending pair.
-- Keep the code on that pair, outside any already selected prefix.
local function pending_caret(ctx, input, caret)
    if caret == #input then return caret end
    local boundary = ctx.composition:toSegmentation():get_confirmed_position()
    if caret > boundary or (boundary == 0 and not input:find(';', 2, true)) then return caret end
    local next_pair = input:match('^[ `]*[a-z][a-z][7890]?', boundary + 1)
    if next_pair then return boundary + #next_pair end
end

local function phonetic_slot(input, caret, widths)
    local separator = input:find(';', 1, true)
    if separator and caret >= separator then return end
    while caret > 0 and input:sub(caret, caret):match('[ `]') do caret = caret - 1 end
    local start = input:find('[^ `]') or #input + 1
    local index = 0
    while start + 1 <= caret do
        if not input:sub(start, start + 1):match('^[a-z][a-z]$') then return end
        local pair_end = start + 1
        local tone_end = pair_end + (input:sub(pair_end + 1, pair_end + 1):match('[7890]') and 1 or 0)
        local slash = input:sub(tone_end + 1, tone_end + 1) == '/'
        local last = tone_end
        if slash then
            index = index + 1
            local width = tonumber(widths:sub(index, index)) or 2
            last = tone_end + 1 + math.min(width, #input:match('^[a-z]?[a-z]?', tone_end + 2))
        end
        if caret <= last then return pair_end, tone_end, slash, last end
        start = last + 1
        while input:sub(start, start):match('[ `]') do start = start + 1 end
    end
end

-- A slash inserted before an existing syllable can take zero, one or two
-- letters. Keep its right boundary even after Tab moves past that syllable.
local function insert_shape(ctx, input, caret)
    local _, before = input:sub(1, caret):gsub('/', '')
    local _, after = input:sub(caret + 1):gsub('/', '')
    local widths = ctx:get_property('ramrempad_inline_widths') or ''
    if before + after == 0 then
        ctx:set_property('ramrempad_inline_pins', '')
    else
        require('xiaohe_inline_aux').edit_pin(ctx, before + 1, 'insert')
    end
    widths = (widths .. string.rep('2', before + after)):sub(1, before + after)
    local width = input:sub(caret + 1, caret + 1):match('[a-z]') and '0' or '2'
    ctx:set_property('ramrempad_inline_widths', widths:sub(1, before) .. width .. widths:sub(before + 1))
    ctx:push_input('/')
    -- Match the native speller: subsequent Backspace edits the new input
    -- before it can reopen the already selected prefix.
    ctx:confirm_previous_selection()
end

local function edit_shape(ctx, key)
    local widths = ctx:get_property('ramrempad_inline_widths')
    if not widths or widths == '' then return end
    local deleting = key == 0xff08 or key == 0xffff
    local input = ctx.input
    if not input:find('/', 1, true) then
        ctx:set_property('ramrempad_inline_widths', '')
        ctx:set_property('ramrempad_inline_pins', '')
        return
    end
    local pos = ctx.caret_pos + (key == 0xff08 and 0 or 1)
    if deleting and (pos < 1 or pos > #input) then return end
    local prefix = input:sub(1, pos - 1)
    local _, index = prefix:gsub('/', '')
    if deleting and input:sub(pos, pos) == '/' then
        require('xiaohe_inline_aux').edit_pin(ctx, index + 1, 'remove')
        ctx:set_property('ramrempad_inline_widths', widths:sub(1, index) .. widths:sub(index + 2))
        return
    end
    -- Changing the pinned syllable itself releases that choice. Editing an
    -- earlier pair or continuing after a complete shape leaves it intact.
    if input:sub(pos):match('^[a-z]?[a-z]?[7890]?/') and
        (deleting or not input:sub(pos):match('^[a-z][a-z][7890]?/')) then
        require('xiaohe_inline_aux').edit_pin(ctx, index + 1)
    end
    local code = prefix:match('/([a-z]?)$')
    if not code then return end
    -- A deleted suffix can leave an already resolved short shape at the end.
    -- The next letters start a new syllable, not another shape filter.
    if not deleting and pos > #input and require('xiaohe_inline_aux').pinned(ctx, index) then return end
    local width = tonumber(widths:sub(index, index)) or 2
    if deleting and input:sub(pos, pos):match('[a-z]') and #code < width then
        width = width - 1
    elseif not deleting and #code <= width and width < 2 then
        width = width + 1
    else
        return
    end
    require('xiaohe_inline_aux').edit_pin(ctx, index)
    ctx:set_property('ramrempad_inline_widths', widths:sub(1, index - 1) .. width .. widths:sub(index + 1))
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

local learning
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
    local pin = env.last_inline_pin
    if pin and not key:release() then
        local ctx = env.engine.context
        local plain = not key:ctrl() and not key:alt() and not key:super() and not key:shift()
        -- Keep the tail choice reachable when a newly typed suffix is erased.
        -- An interior choice has its own suffix, so only undo it immediately.
        local extending = plain and pin.caret == #pin.input and ctx.caret_pos == #ctx.input and
            ctx.input:sub(1, pin.caret) == pin.input and
            ((code >= 0x61 and code <= 0x7a) or (code == 0xff08 and #ctx.input > pin.caret))
        if not extending then env.last_inline_pin = nil end
        if plain and code == 0xff08 and not extending and
            require('xiaohe_inline_aux').undo_pin(ctx, pin) then return 1 end
    end
    -- A tone typed after an inline shape is stored *before* the slash.
    -- Only an immediate Backspace at that same caret should undo that tone.
    local tone = env.last_inline_tone
    if tone and not key:release() then
        env.last_inline_tone = nil
        if code == 0xff08 and not key:ctrl() and not key:alt() and not key:super() and not key:shift() then
            local ctx = env.engine.context
            if ctx.input == tone.input and ctx.caret_pos == tone.caret and
                ctx.composition:toSegmentation():get_confirmed_position() == tone.confirmed then
                ctx.input = tone.before
                ctx.caret_pos = tone.before_caret
                ctx:confirm_previous_selection()
                return 1
            end
        end
    end
    if code == 0xff08 and learning and learning.partial_key(key, env) then return 1 end
    if ((code >= 0x61 and code <= 0x7a) or code == 0xff08 or code == 0xffff) and
        not key:release() and not key:ctrl() and not key:alt() and not key:super() then
        edit_shape(env.engine.context, code)
        return 2
    end
    if (code == 0xff09 or code == 0xfe20) and not key:release() and
        not key:ctrl() and not key:alt() and not key:super() then
        local ctx = env.engine.context
        if ctx:is_composing() and not ctx:get_option('ascii_mode') then
            local raw = ctx.input
            local inline = raw:find('/', 2, true) and not ctx:get_option('ramrempad_no_inline_aux')
            local rear = raw:find(';', 2, true) and not ctx:get_option('ramrempad_no_shape_codes')
            if inline and pin and code == 0xff09 and not key:shift() then
                local next_pos = require('xiaohe_inline_aux').next_unpinned(ctx, pin)
                if next_pos then ctx.caret_pos = next_pos; return 1 end
            end
            if not inline and not rear and learning and learning.partial_key(key, env) then return 1 end
            if (inline or rear) and require('xiaohe_inline_aux').move_caret(ctx, key:shift() or code == 0xfe20) then
                return 1
            end
        end
        return 2
    end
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
        -- Only Tab resumes after a pin. A shape always edits the visible caret.
        -- The suffix belongs to the whole input, never to the spelling.
        local pos = input:find(';', 2, true)
        if pos and caret >= pos then caret = pos - 1 end
        caret = pending_caret(ctx, input, caret)
        if not caret then return 1 end
        local widths = ctx:get_property('ramrempad_inline_widths') or ''
        local _, tone_end, slash, last = phonetic_slot(input, caret, widths)
        if slash and caret >= tone_end then
            -- Reopen the same in-place picker. A second slash must never
            -- become punctuation or consume the next syllable as a filter.
            local _, before = input:sub(1, tone_end):gsub('/', '')
            require('xiaohe_inline_aux').edit_pin(ctx, before + 1)
            ctx:set_property('ramrempad_inline_widths', widths:sub(1, before) .. '0' .. widths:sub(before + 2))
            ctx.input = input:sub(1, tone_end + 1) .. input:sub(last + 1)
            ctx.caret_pos = tone_end + 1
            ctx:confirm_previous_selection()
            return 1
        end
        if tone_end == caret and not slash and (not limit or #input < limit) then
            if caret ~= ctx.caret_pos then ctx.caret_pos = caret end
            insert_shape(ctx, input, caret)
            return 1
        end
    end
    local rear = binding(ctx, 'ramrempad_rear_aux_trigger', ';')
    local rear_enabled = not ctx:get_option('ramrempad_no_shape_codes')
    if rear_enabled and character == rear then
        if caret < #input then ctx.caret_pos = #input end
        if input:find(';', 2, true) then return 1 end
        if rear == ';' then return 2 end
        if limit and #input >= limit then return 0 end
        ctx:push_input(';')
        ctx:confirm_previous_selection()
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
        caret = pending_caret(ctx, input, caret)
        if not caret then return 1 end
        local pair_end, tone_end, slash = phonetic_slot(input, caret, ctx:get_property('ramrempad_inline_widths') or '')
        if pair_end then
            local extra = pair_end + 1 - tone_end
            if limit and #input + extra > limit then return 0 end
            local digit = tones:sub(tone_index, tone_index)
            if slash and extra == 0 and input:sub(tone_end, tone_end) == digit then
                -- Key repeat is not a new edit. Keep the pin and its undo step.
                env.last_inline_pin, env.last_inline_tone = pin, tone
                return 1
            end
            if slash then
                local _, before = input:sub(1, pair_end):gsub('/', '')
                require('xiaohe_inline_aux').edit_pin(ctx, before + 1)
            end
            ctx.input = input:sub(1, pair_end) .. digit .. input:sub(tone_end + 1)
            ctx.caret_pos = caret + extra
            ctx:confirm_previous_selection()
            if slash and caret > tone_end then
                local confirmed = ctx.composition:toSegmentation():get_confirmed_position()
                if pair_end > confirmed then
                    env.last_inline_tone = { input = ctx.input, caret = ctx.caret_pos, confirmed = confirmed,
                        before = input, before_caret = caret }
                end
            end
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
    learning = require('ramrempad_learning')
    return { init = learning.init, fini = learning.fini, func = process }
end

return process
