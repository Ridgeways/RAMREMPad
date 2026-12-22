local learning = require('ramrempad_learning')
local tones = '7890'
local marks = {}
for letter, vowels in pairs({
    a = 'āáǎà', o = 'ōóǒò', e = 'ēéěè', i = 'īíǐì',
    u = 'ūúǔù', v = 'ǖǘǚǜü', n = 'ńňǹ', m = 'ḿ'
}) do
    for _, point in utf8.codes(vowels) do marks[utf8.char(point)] = letter end
end

local function skip_delimiters(input, position)
    while input:sub(position, position):match("[ ']") do position = position + 1 end
    return position
end

local function full_slot(context, input, caret)
    local selected = context:get_selected_candidate()
    if not selected then return end
    selected = selected:get_genuine()
    local start = selected.start + 1
    for syllable in selected.preedit:gmatch("[^ ']+") do
        start = skip_delimiters(input, start)
        local last = start + #syllable - 1
        if not syllable:match('^[a-z]+[7890]?$') or input:sub(start, last) ~= syllable then return end
        if last >= caret then
            local tone = syllable:match('[7890]$')
            local letters_end = last - (tone and 1 or 0)
            if caret >= letters_end then return letters_end, last end
            return
        end
        start = last + 1
    end
end

local function double_slot(input, caret)
    local start = skip_delimiters(input, 1)
    while start + 1 <= caret do
        local letters_end = start + 1
        if not input:sub(start, letters_end):match('^[a-z][a-z;]$') then return end
        local has_tone = input:sub(letters_end + 1, letters_end + 1):match('[7890]')
        local last = letters_end + (has_tone and 1 or 0)
        if caret <= last then return letters_end, last end
        start = skip_delimiters(input, last + 1)
    end
end

local function process_input(key, env)
    if learning.partial_key(key, env) then return 1 end
    local code = key.keycode
    if code < 0x21 or code > 0x7e or (code >= 0x41 and code <= 0x5a) or
        (code >= 0x61 and code <= 0x7a) or (code >= 0x31 and code <= 0x36) or
        key:release() or key:ctrl() or key:alt() or key:shift() or key:super() then return 2 end
    local context = env.engine.context
    if not context:is_composing() or context:get_option('ascii_mode') then return 2 end
    local character = string.char(code)
    local config = env.engine.schema.config
    local shape_trigger = config:get_string('aux_code/trigger_word')
    local rear = context:get_property('ramrempad_rear_aux_trigger')
    if not rear or rear == '' then rear = shape_trigger end
    local input, caret = context.input, context.caret_pos
    local shape_start = shape_trigger and input:find(shape_trigger, 1, true)
    local limit = config:get_int('codeLengthLimit_processor')
    if shape_trigger and rear == character and not context:get_option('ramrempad_no_shape_codes') then
        if rear == shape_trigger then return 2 end
        if limit and #input >= limit then return 0 end
        context:push_input(shape_trigger)
        context:confirm_previous_selection()
        return 1
    end
    if character == ',' or character == '.' then
        if shape_start and caret == #input and input:sub(shape_start + 1):match('^[a-z][a-z]?$') and context:has_menu() then
            env.engine:process_key(KeyEvent('space'))
        end
        return 2
    end
    local triggers = context:get_property('ramrempad_tone_triggers')
    if not triggers or triggers == '' then triggers = tones end
    local tone_index = not context:get_option('ramrempad_no_tone_keys') and triggers:find(character, 1, true)
    if tone_index and (not shape_start or caret < shape_start) then
        local boundary = caret
        while boundary > 0 and input:sub(boundary, boundary):match("[ ']") do boundary = boundary - 1 end
        local letters_end, last
        if config:get_bool('ramrempad_full_pinyin') then
            letters_end, last = full_slot(context, input, boundary)
        else
            letters_end, last = double_slot(input, boundary)
        end
        if letters_end then
            local extra = letters_end + 1 - last
            if limit and #input + extra > limit then return 0 end
            context.input = input:sub(1, letters_end) .. tones:sub(tone_index, tone_index) .. input:sub(last + 1)
            context.caret_pos = caret + extra
            -- The native speller marks a selected prefix when input is edited.
            context:confirm_previous_selection()
            return 1
        end
    end
    if tones:find(character, 1, true) then
        return env.engine:process_key(KeyEvent('KP_' .. character)) and 1 or 0
    end
    if character == shape_trigger then context:commit() end
    return 2
end

local function show_pinyin(translation)
    for candidate in translation:iter() do
        local original = candidate:get_genuine()
        if original.preedit ~= '' and original.comment ~= '' then
            local syllables = {}
            for spelling in original.comment:gmatch("[^ ']+") do
                local clean = {}
                for _, point in utf8.codes(spelling) do
                    local letter = utf8.char(point)
                    if point ~= 0x300 then clean[#clean + 1] = marks[letter] or letter end
                end
                syllables[#syllables + 1] = table.concat(clean)
            end
            local count = 0
            local preedit = original.preedit:gsub("[^ ']+", function(code)
                count = count + 1
                local suffix = code:match('^[a-z][a-z;]([7890]?)$')
                local spelling = syllables[count]
                return suffix and spelling and spelling:match('^[a-z]+$') and spelling .. suffix or code
            end)
            if count == #syllables then original.preedit = preedit end
        end
        yield(candidate)
    end
end

return { tone = { init = learning.init, fini = learning.fini, func = process_input }, preedit = show_pinyin }
