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

-- The current candidate excludes any prefix the user has already selected.
-- Use character positions, not byte offsets in a particular pinyin scheme.
local function learned_word_mask(ctx, original)
    local candidate = ctx:get_selected_candidate()
    local genuine = candidate and candidate:get_genuine()
    if not genuine or genuine._end ~= #ctx.input or
        genuine.start ~= ctx.composition:toSegmentation():get_confirmed_position() then return '' end
    local parts, position = {}, 1
    local function append(entry)
        local count = utf8.len(entry.text)
        local next_pos = utf8.offset(original, count + 1, position)
        if not next_pos then return false end
        local protect = count >= 2 and entry.commit_count >= 2 and entry.remaining_code_length == 0
            and original:sub(position, next_pos - 1) == entry.text
        parts[#parts + 1] = string.rep(protect and '1' or '0', count)
        position = next_pos
        return true
    end
    if genuine.type == 'user_phrase' or genuine.type == 'phrase' then
        local phrase = genuine:to_phrase()
        if not phrase or not append(phrase.entry) then return '' end
    else
        local sentence = genuine:to_sentence()
        if not sentence then return '' end
        for _, entry in ipairs(sentence.entrys) do
            if not append(entry) then return '' end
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

local function init(env)
    local context = env.engine.context
    env.learning_connection = context.commit_notifier:connect(limit_learning)
    env.user_candidate_connection = context.property_update_notifier:connect(function(ctx, name)
        if name == 'ramrempad_probe_confirmed' then
            -- Selection offsets in the C API count UTF-8 preedit bytes, not keystrokes.
            local pos = ctx.composition:toSegmentation():get_confirmed_position()
            ctx:set_property('ramrempad_confirmed_keys', tostring(pos))
            ctx:set_property('ramrempad_caret_pos', tostring(ctx.caret_pos))
        elseif name == 'ramrempad_probe_review_terms' then
            ctx:set_property('ramrempad_review_terms', review_terms(ctx))
        elseif name == 'ramrempad_probe_learned_words' then
            ctx:set_property('ramrempad_learned_word_mask', learned_word_mask(ctx, ctx:get_property(name)))
        elseif name == 'ramrempad_probe_candidate' then
            local index = tonumber(ctx:get_property(name))
            local segment = ctx.composition:back()
            local candidate = segment and index and segment:get_candidate_at(index)
            if candidate and is_user_candidate(candidate:get_genuine()) then
                ctx:set_property('ramrempad_user_candidate', '1')
            else
                ctx:set_property('ramrempad_user_candidate', '0')
            end
        elseif name == 'ramrempad_probe_lexical' then
            local index = tonumber(ctx:get_property(name))
            local segment = ctx.composition:back()
            local candidate = segment and index and segment:get_candidate_at(index)
            ctx:set_property('ramrempad_lexical_candidate', is_lexical_candidate(candidate, ctx.input) and '1' or '0')
        end
    end)
end

local function fini(env)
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

return { init = init, fini = fini, filter = filter }
