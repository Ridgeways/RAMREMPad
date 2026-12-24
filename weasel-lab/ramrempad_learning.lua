-- Keep ordinary, single dictionary entries separate from arbitrary strings
-- synthesized by the sentence translator or by joining selected segments.
local automatic_sentence_limit = 4
local dictionary_word_limit = 8

local function without_learning(candidate)
    local copy = Candidate(candidate.type, candidate.start, candidate._end, candidate.text, candidate.comment)
    copy.preedit = candidate.preedit
    copy.quality = candidate.quality
    local menu = Menu()
    menu:add_translation(Translation(function() yield(copy) end))
    return menu
end

local function limit_learning(context)
    -- The commit has been delivered to the editor. Rime's translators learn from
    -- the selected segments after this callback, combining each unconfirmed group.
    local previous_segment
    local group_length = 0
    for _, segment in ipairs(context.composition:toSegmentation():get_segments()) do
        local candidate = segment:get_selected_candidate()
        local genuine = candidate and candidate:get_genuine()
        local phrase = genuine and genuine:to_phrase()
        local length = phrase and utf8.len(genuine.text)
        local lexical = genuine and (genuine.type == 'phrase' or genuine.type == 'user_phrase')
        local blocked = length and length > (lexical and dictionary_word_limit or automatic_sentence_limit)
        if blocked then
            segment.menu = without_learning(candidate)
            segment.selected_index = 0
        elseif length and group_length > 0 and group_length + length > automatic_sentence_limit then
            -- Close the previous learning group while keeping both short phrases.
            previous_segment.status = 'kConfirmed'
            group_length = 0
        end

        if not length or blocked or segment.status == 'kConfirmed' then
            group_length = 0
        else
            group_length = group_length + length
        end
        previous_segment = segment
    end
end

local function is_user_candidate(genuine)
    if not genuine then return false end
    if genuine.type == 'user_phrase' then return true end
    if genuine.type == 'completion' then
        -- Rime uses the same type for system and user dictionary predictions.
        local phrase = genuine:to_phrase()
        return phrase and phrase.entry.commit_count > 0
    end
    return false
end

local function is_lexical_candidate(candidate, input)
    if not candidate then return false end
    local genuine = candidate:get_genuine()
    if not genuine or (genuine.type ~= 'phrase' and genuine.type ~= 'user_phrase') or
        genuine.start ~= 0 or genuine._end ~= #input then return false end
    local phrase = genuine:to_phrase()
    return phrase and phrase.entry.remaining_code_length == 0
end

-- Query the stock lexicon without involving the user dictionary or committing.
-- An inconclusive scan must neither classify a term as new nor displace it.
local function stock_words(env, input, text, alternative)
    local reader = env.stock_reader
    if not reader then
        local lookup = 'xiaohe_inline_aux_lookup'
        local config = env.engine.schema.config
        if config:get_string(lookup .. '/dictionary') ~= 'rime_mint' or
            config:get_bool(lookup .. '/enable_user_dict') ~= false then return nil end
        reader = Component.ScriptTranslator(env.engine, lookup, 'script_translator')
        if not reader then return nil end
        env.stock_reader = reader
    end
    input = input:gsub("^[ '`]+", ""):gsub("[ '`]+$", "")
    if input == '' then return nil end
    local ok, known, competing = pcall(function()
        local segment = Segment(0, #input)
        segment.tags = Set({ 'abc' })
        local translation = reader:query(input, segment)
        if not translation then return nil end
        local scanned, found, other = 0, false, false
        for candidate in translation:iter() do
            if candidate._end < #input then break end
            if (candidate.text == text or candidate.text == alternative) and is_lexical_candidate(candidate, input) then
                if candidate.text == text then found = true else other = true end
                if found and (not alternative or other) then return true, other end
            end
            scanned = scanned + 1
            if scanned >= 64 then return nil end
        end
        if scanned > 0 then return found, other end
    end)
    if ok then return known, competing end
end

-- The current candidate excludes any prefix the user has already selected.
-- Use character positions, not byte offsets in a particular pinyin scheme.
local function learned_word_mask(ctx, original, env)
    local candidate = ctx:get_selected_candidate()
    local genuine = candidate and candidate:get_genuine()
    if not genuine or genuine._end ~= #ctx.input or
        genuine.start ~= ctx.composition:toSegmentation():get_confirmed_position() then return '' end
    -- Inline assembly keeps a mask for the first full, shape-checked choice.
    -- No candidate text is retained in properties or copied to the model.
    if ctx.input:find('/', genuine.start + 1, true) then
        local segment = ctx.composition:back()
        if not segment or segment.selected_index ~= 0 or genuine.text ~= original then return '' end
        local mask = ctx:get_property('ramrempad_inline_word_mask') or ''
        return #mask == utf8.len(original) and mask or ''
    end
    local alternative = ctx:get_property('ramrempad_context_choice') or ''
    if utf8.len(alternative) ~= utf8.len(original) then alternative = nil end
    local recent = ctx:get_property('ramrempad_recent_pins') or ''
    local alternative_pos = 1
    local parts, position, key_start = {}, 1, genuine.start
    local function append(entry, key_length)
        local count = utf8.len(entry.text)
        local next_pos = utf8.offset(original, count + 1, position)
        if not next_pos then return false end
        local other
        if alternative then
            local ending = utf8.offset(alternative, count + 1, alternative_pos)
            if not ending then return false end
            other = alternative:sub(alternative_pos, ending - 1)
            alternative_pos = ending
        end
        local protect = count >= 2 and entry.remaining_code_length == 0
            and original:sub(position, next_pos - 1) == entry.text and entry.commit_count >= 1
        if protect then
            -- A learned stock word wins in isolation. In a sentence the model may
            -- choose another complete dictionary word covering exactly these keys.
            local compare = other and other ~= entry.text and entry.text ~= original
            local input = key_length and ctx.input:sub(key_start + 1, key_start + key_length)
            local confirmed = input and recent ~= '' and recent:find(' ' .. input:gsub('[^a-z]', '') .. entry.text .. ' ', 1, true)
            local first_use = entry.commit_count == 1 and not confirmed
            local known, competing
            if input and count <= automatic_sentence_limit and not ctx:get_option('private_mode')
                and (first_use or compare) then
                known, competing = stock_words(env, input, entry.text, compare and other or nil)
            end
            if first_use then protect = known == false
            elseif known and competing then protect = false end
        end
        parts[#parts + 1] = string.rep(protect and '1' or '0', count)
        position = next_pos
        key_start = key_start + (key_length or 0)
        return true
    end
    if genuine.type == 'user_phrase' or genuine.type == 'phrase' then
        local phrase = genuine:to_phrase()
        if not phrase or not append(phrase.entry, genuine._end - genuine.start) then return '' end
    else
        local sentence = genuine:to_sentence()
        if not sentence then return '' end
        local lengths = sentence.word_lengths
        for i, entry in ipairs(sentence.entrys) do
            if not append(entry, lengths[i]) then return '' end
        end
    end
    return position == #original + 1 and table.concat(parts) or ''
end

-- Queried only from the scratch full-pinyin session. A personal ranking
-- of zero can be a component of a sentence, not a word the user committed.
local function review_terms(ctx)
    local segment = ctx.composition:back()
    if not segment then return '' end
    local terms = {}
    for index = 0, 23 do
        local candidate = segment:get_candidate_at(index)
        if not candidate then break end
        local word = candidate:get_genuine()
        if word and word.type == 'user_phrase' and word.start == 0 then
            local phrase = word:to_phrase()
            local count = utf8.len(word.text)
            if phrase and phrase.entry.commit_count > 0 and phrase.entry.remaining_code_length == 0
                and count and count >= 2 and count <= 4 then
                -- The apostrophe after a matched prefix belongs to the segment.
                local keys = ctx.input:sub(1, word._end):gsub("'$", '')
                local _, breaks = keys:gsub("'", '')
                if breaks + 1 == count and (word._end == #ctx.input or ctx.input:sub(word._end, word._end) == "'") then
                    terms[#terms + 1] = word.text
                end
            end
        end
    end
    return table.concat(terms, '\n')
end

-- Remember the exact unfinished input at a partial choice, not the spelling
-- displayed by the translator. Edits after it still have their own Backspace.
local function remember_choice(ctx, env)
    local input = ctx.input
    local boundary = ctx.composition:toSegmentation():get_confirmed_position()
    if boundary == 0 or boundary >= #input then
        env.partial_choice = nil
        return
    end
    -- Selecting a rear-filtered prefix consumes the code, keeping only the
    -- trigger. Typing that same code again must not undo the previous choice.
    local pos = env.rear_trigger and input:find(env.rear_trigger, 2, true)
    if pos and boundary < pos - 1 then input = input:sub(1, pos) end
    local previous = env.partial_choice
    while previous and previous.boundary >= boundary do previous = previous.previous end
    env.partial_choice = { input = input, boundary = boundary, previous = previous }
end

local function partial_key(key, env)
    local code = key.keycode
    local choice = env.partial_choice
    if not choice or (code ~= 0xff08 and code ~= 0xff09 and code ~= 0xfe20) or
        key:release() or key:ctrl() or key:alt() or key:super() then return false end
    local ctx = env.engine.context
    local raw = ctx.input
    local segments = ctx.composition:toSegmentation()
    local boundary = segments:get_confirmed_position()
    while choice and choice.boundary > boundary do choice = choice.previous end
    env.partial_choice = choice
    if not choice or boundary ~= choice.boundary or boundary >= #raw then return false end
    local caret = ctx.caret_pos
    if code == 0xff08 then
        if key:shift() then return false end
        if caret ~= boundary and (caret ~= #raw or raw ~= choice.input) then
            if caret > boundary and caret < #raw then ctx:confirm_previous_selection() end
            return false
        end
        for _, segment in ipairs(segments:get_segments()) do
            if segment._end == boundary and segment.status == 'kSelected' then
                -- Undo the native edit guard only after the added keys are gone.
                local tags = segment.tags
                tags.selected_before_editing = nil
                segment.tags = tags
                if not ctx:reopen_previous_selection() then return false end
                env.partial_choice = choice.previous
                return true
            end
        end
        return false
    end

    -- If the remaining spelling has no translation, the native navigator has
    -- no stops. Keep a stop after the choice, then visit the raw syllables.
    local full = env.engine.schema.config:get_bool('ramrempad_full_pinyin')
    local tail = raw:sub(boundary + 1)
    local current = ctx:get_selected_candidate()
    if choice.navigating ~= raw and current then
        if caret == boundary then ctx.caret_pos = #raw; return true end
        local single = full and current._end == #raw and not current:get_genuine().preedit:find("[ ']") or
            not full and tail:match('^[a-z][a-z;]?[7890]?$')
        if not single then return false end
        ctx.caret_pos = caret == #raw and boundary or #raw
        return true
    end
    choice.navigating = raw
    local pattern = full and "^[a-z][7890]?" or "^[a-z][a-z]?[7890]?"
    local previous, following = #raw, boundary
    local pos = boundary
    while pos <= #raw do
        if pos < caret then previous = pos end
        if pos > caret then following = pos; break end
        local chunk = raw:match(pattern, pos + 1)
        pos = pos + (chunk and #chunk or 1)
    end
    ctx.caret_pos = (key:shift() or code == 0xfe20) and previous or following
    return true
end

local function init(env)
    local context = env.engine.context
    env.rear_trigger = env.engine.schema.config:get_string('aux_code/trigger_word')
    env.partial_selection = context.select_notifier:connect(function(ctx) remember_choice(ctx, env) end)
    env.partial_reset = context.update_notifier:connect(function(ctx)
        if env.partial_choice and not ctx:is_composing() then env.partial_choice = nil end
    end)
    env.learning_connection = context.commit_notifier:connect(limit_learning)
    env.user_candidate_connection = context.property_update_notifier:connect(function(ctx, name)
        if name == 'ramrempad_probe_confirmed' then
            -- Selection offsets in the C API count UTF-8 preedit bytes, not keystrokes.
            local pos = ctx.composition:toSegmentation():get_confirmed_position()
            ctx:set_property('ramrempad_confirmed_keys', tostring(pos))
            ctx:set_property('ramrempad_caret_pos', tostring(ctx.caret_pos))
        elseif name == 'ramrempad_probe_coverage' then
            -- Text length cannot tell a partial conversion from an emoji,
            -- a full syllable or an English word. Check the consumed keys.
            local count, highlight = ctx:get_property(name):match('^(%d+):(%d+)$')
            local segment = ctx.composition:back()
            if not segment or not count then return end
            local first = segment.selected_index - tonumber(highlight)
            local mask = {}
            for i = 1, tonumber(count) do
                local item = segment:get_candidate_at(first + i - 1)
                mask[i] = item and item._end == #ctx.input and '1' or '0'
            end
            ctx:set_property('ramrempad_coverage', table.concat(mask))
        elseif name == 'ramrempad_pin_choice' or name == 'ramrempad_auto_pin_choice' then
            local tone = env.last_inline_tone
            env.last_inline_tone = nil
            env.last_inline_pin = require('xiaohe_inline_aux').pin_choice(ctx, ctx:get_property(name),
                name == 'ramrempad_auto_pin_choice', tone)
        elseif name == 'ramrempad_probe_review_terms' then
            ctx:set_property('ramrempad_review_terms', review_terms(ctx))
        elseif name == 'ramrempad_probe_word_starts' then
            -- Expose boundaries only. No other part of the sentence is learned.
            local candidate = ctx:get_selected_candidate()
            local genuine = candidate and candidate:get_genuine()
            local sentence = genuine and genuine.start == 0 and genuine._end == #ctx.input and genuine:to_sentence()
            local parts = {}
            if sentence then
                for i, entry in ipairs(sentence.entrys) do
                    if entry.remaining_code_length ~= 0 then return end
                    parts[i] = '1' .. string.rep('0', utf8.len(entry.text) - 1)
                end
            end
            ctx:set_property('ramrempad_word_starts', table.concat(parts))
        elseif name == 'ramrempad_probe_learned_words' then
            ctx:set_property('ramrempad_learned_word_mask', learned_word_mask(ctx, ctx:get_property(name), env))
        elseif name == 'ramrempad_probe_candidate' or name == 'ramrempad_probe_commits' then
            local index = tonumber(ctx:get_property(name))
            local segment = ctx.composition:back()
            local candidate = segment and index and segment:get_candidate_at(index)
            local genuine = candidate and candidate:get_genuine()
            if name == 'ramrempad_probe_commits' then
                local phrase = genuine and genuine.type == 'user_phrase' and genuine:to_phrase()
                local n = phrase and phrase.entry.remaining_code_length == 0 and phrase.entry.commit_count or 0
                ctx:set_property('ramrempad_commits', tostring(n))
            elseif is_user_candidate(genuine) then
                ctx:set_property('ramrempad_user_candidate', '1')
            else
                ctx:set_property('ramrempad_user_candidate', '0')
            end
        elseif name == 'ramrempad_probe_lexical' then
            local index = tonumber(ctx:get_property(name))
            local segment = ctx.composition:back()
            local candidate = segment and index and segment:get_candidate_at(index)
            local status = '0'
            if is_lexical_candidate(candidate, ctx.input) then
                local genuine = candidate:get_genuine()
                status = genuine.type == 'user_phrase' and genuine:to_phrase().entry.commit_count > 0 and '2' or '1'
            end
            ctx:set_property('ramrempad_lexical_candidate', status)
        end
    end)
end

local function fini(env)
    if env.stock_reader then env.stock_reader:disconnect(); env.stock_reader = nil end
    env.partial_selection:disconnect()
    env.partial_reset:disconnect()
    env.learning_connection:disconnect()
    env.user_candidate_connection:disconnect()
end

local function filter(input)
    for candidate in input:iter() do
        -- Suppress old long personal completions without deleting any data.
        -- Fully typed entries and system dictionary completions remain available.
        if candidate.type ~= 'completion' or (utf8.len(candidate.text) or 0) <= automatic_sentence_limit
            or not is_user_candidate(candidate:get_genuine()) then
            yield(candidate)
        end
    end
end

-- Run immediately after emoji_suggestion and before script conversion and
-- paging. An emoji derived from a matching word has no shape code of its own.
local shape_choices = {}

function shape_choices.init(env)
    local config = env.engine.schema.config
    env.rear_trigger = config:get_string('aux_code/trigger_word')
    env.has_inline = config:get_string('xiaohe_inline_aux_lookup/dictionary') ~= nil
end

function shape_choices.tags_match(segment, env)
    if segment:has_tag('xiaohe_inline_aux') then return true end
    -- Tab can leave a coded syllable to the right of the active segment.
    -- Check the full input, using the engine's normalized trigger keys.
    local ctx = env.engine.context
    local raw = ctx.input
    if env.has_inline and raw:find('/', 2, true) and not ctx:get_option('ramrempad_no_inline_aux') then
        return true
    end
    return env.rear_trigger ~= nil and raw:find(env.rear_trigger, 2, true) ~= nil
        and not ctx:get_option('ramrempad_no_shape_codes')
end

function shape_choices.func(input)
    for candidate in input:iter() do
        if candidate.type ~= 'simplified' or candidate.text == candidate:get_genuine().text then
            yield(candidate)
        end
    end
end

-- Run after the normal word-wide shape filter. Keep its best match and bring
-- the first pending syllable's glyphs onto the same page. Moving the native
-- candidates (including their ranges) keeps selection, paging and undo intact.
local rear_choices = { init = shape_choices.init }

function rear_choices.tags_match(segment, env)
    local ctx = env.engine.context
    local pos = env.rear_trigger and ctx.input:find(env.rear_trigger, 2, true)
    return pos ~= nil and ctx.caret_pos >= pos
        and not ctx:get_option('ramrempad_no_shape_codes') and not segment:has_tag('xiaohe_inline_aux')
end

function rear_choices.func(input)
    local first, slots, waiting = true, 3, {}
    for candidate in input:iter() do
        if slots == 0 then
            yield(candidate)
        elseif first then
            first = false
            if utf8.len(candidate.text) == 1 then slots = 0 end
            yield(candidate)
        else
            if utf8.len(candidate.text) == 1 and candidate:get_genuine():to_phrase() then
                yield(candidate)
                slots = slots - 1
            else
                waiting[#waiting + 1] = candidate
            end
            -- Bound lookahead for abbreviated input with many matching phrases.
            if slots == 0 or #waiting >= 64 then
                for _, item in ipairs(waiting) do yield(item) end
                slots, waiting = 0, {}
            end
        end
    end
    for _, item in ipairs(waiting) do yield(item) end
end

return { init = init, fini = fini, filter = filter, shape_choices = shape_choices,
    rear_choices = rear_choices, partial_key = partial_key }
