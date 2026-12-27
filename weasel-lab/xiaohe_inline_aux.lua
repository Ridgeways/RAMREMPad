local tag = 'xiaohe_inline_aux'
local lookup = 'xiaohe_inline_aux_lookup'
local max_whole_candidates = 48
local max_shape_choices = 6
local max_picker_choices = 512
local codes_by_glyph

local function parse(input, widths)
    local phonetic, terminal = input:match('^([^;]+)(;[a-z]?[a-z]?)$')
    phonetic = phonetic or input
    terminal = terminal or ''
    local slots = {}
    local offset = 1
    local constrained = false
    local tail = ''
    local index = 0

    while offset <= #phonetic do
        local delimiter = phonetic:match('^[ `]*', offset)
        offset = offset + #delimiter
        local pair = phonetic:match('^[a-z][a-z]', offset)
        if not pair then
            tail = delimiter .. phonetic:sub(offset)
            if not tail:match('^[ `]*[a-z]?$') then return end
            break
        end
        offset = offset + 2
        local tone = phonetic:match('^[7890]', offset)
        if tone then offset = offset + 1 end
        local aux
        if phonetic:sub(offset, offset) == '/' then
            index = index + 1
            aux = phonetic:match('^[a-z]?[a-z]?', offset + 1)
            local width = tonumber(widths:sub(index, index))
            if width then aux = aux:sub(1, width) end
            offset = offset + #aux + 1
            if not tone then
                tone = phonetic:match('^[7890]', offset)
                if tone then offset = offset + 1 end
            end
            constrained = true
        end
        slots[#slots + 1] = { spelling = delimiter .. pair .. (tone or ''), aux = aux, last = offset - 1 }
    end

    if constrained or terminal ~= '' then return slots, tail, terminal end
end

-- Widths are local to this composition. Only the length of each shape code
-- is recorded. Never insert synthetic delimiters into the user's keystrokes.
local function shape_widths(ctx, start)
    local widths = ctx:get_property('ramrempad_inline_widths') or ''
    if widths == '' or start == 0 then return widths end
    local _, count = ctx.input:sub(1, start):gsub('/', '')
    return widths:sub(count + 1)
end

-- A pin belongs to a slash, never to an absolute character offset. Inserting
-- or deleting earlier phonetic pairs must not move it to a neighbour.
local function pins(ctx)
    local result = {}
    for _, value in utf8.codes(ctx:get_property('ramrempad_inline_pins') or '') do
        result[#result + 1] = utf8.char(value)
    end
    return result
end

local function edit_pin(ctx, index, action)
    local current = pins(ctx)
    if #current == 0 then return end
    if action == 'insert' then
        if index > #current then return end
        table.insert(current, index, '-')
    elseif index > #current then return
    elseif action == 'remove' then table.remove(current, index)
    else current[index] = '-' end
    ctx:set_property('ramrempad_inline_pins', (table.concat(current):gsub('%-+$', '')))
end

local function pinned(ctx, index)
    local value = pins(ctx)[index]
    return value and value ~= '-'
end

local function apply_pins(ctx, start, slots, active)
    local current = pins(ctx)
    if #current == 0 then return end
    local _, index = ctx.input:sub(1, start):gsub('/', '')
    for _, slot in ipairs(slots) do
        if slot.aux then
            index = index + 1
            local fixed = current[index]
            if fixed and fixed ~= '-' and slot ~= active then slot.fixed = fixed end
        end
    end
end

-- A final positive pick can leave only pinned syllables after a selected
-- prefix. In that case there is nothing left for a rear filter to select.
local function fully_pinned(ctx, start)
    local input = ctx.input:sub(start + 1)
    if not input:find('/', 1, true) then return false end
    local slots, tail = parse(input, shape_widths(ctx, start))
    if not slots or #slots == 0 or tail ~= '' then return false end
    apply_pins(ctx, start, slots)
    for _, slot in ipairs(slots) do
        if not slot.fixed then return false end
    end
    return true
end

-- Both manual and unique selections finish this filter at the actual caret.
-- A zero/one-letter filter must never take a letter from the next spelling.
local function pin_choice(ctx, glyph, automatic, tone)
    local input, caret = ctx.input, ctx.caret_pos
    local left = input:sub(1, caret)
    local code = left:match('/([a-z]?[a-z]?)$')
    if not code or not glyph or utf8.len(glyph) ~= 1 then return end
    local _, index = left:gsub('/', '')
    local widths = ctx:get_property('ramrempad_inline_widths') or ''
    if #widths < index then return end
    local current = pins(ctx)
    for i = #current + 1, index - 1 do current[i] = '-' end
    current[index] = glyph
    ctx:set_property('ramrempad_inline_widths', widths:sub(1, index - 1) .. #code .. widths:sub(index + 1))
    ctx:set_property('ramrempad_inline_pins', table.concat(current))
    local terminal = input:find(';', 2, true)
    if terminal and fully_pinned(ctx, ctx.composition:toSegmentation():get_confirmed_position()) then
        input = input:sub(1, terminal - 1)
        ctx.input = input
        ctx.caret_pos = #input
    elseif caret < #input then
        ctx.caret_pos = #input
    else
        ctx:refresh_non_confirmed_composition()
    end
    if tone and (not automatic or tone.input ~= input or tone.caret ~= caret) then tone = nil end
    return {input = input, caret = caret, index = index, automatic = automatic, tone = tone,
            confirmed = ctx.composition:toSegmentation():get_confirmed_position()}
end

-- A manual pick restores the entire filter. An automatic pick undoes only
-- the shape letter or tone edit that narrowed the choices to one.
local function undo_pin(ctx, pin)
    if ctx.input ~= pin.input or ctx.caret_pos ~= #pin.input or not pinned(ctx, pin.index) or
        ctx.composition:toSegmentation():get_confirmed_position() ~= pin.confirmed then return false end
    local caret, index = pin.caret, pin.index
    edit_pin(ctx, index)
    if pin.tone then
        ctx.input = pin.tone.before
        caret = pin.tone.before_caret
    elseif pin.automatic then
        local widths = ctx:get_property('ramrempad_inline_widths')
        local width = tonumber(widths:sub(index, index))
        ctx:set_property('ramrempad_inline_widths', widths:sub(1, index - 1) .. (width - 1) .. widths:sub(index + 1))
        ctx.input = pin.input:sub(1, caret - 1) .. pin.input:sub(caret + 1)
        caret = caret - 1
    end
    if ctx.caret_pos ~= caret then ctx.caret_pos = caret
    else ctx:refresh_non_confirmed_composition() end
    ctx:confirm_previous_selection()
    return true
end

-- Keep the engine at the end for whole-sentence ranking and appending text.
-- Only the first forward Tab resumes after the last pick, wrapping at the end.
local function next_unpinned(ctx, pin)
    if not pin or ctx.input ~= pin.input or ctx.caret_pos ~= #pin.input or
        ctx.composition:toSegmentation():get_confirmed_position() ~= pin.confirmed then return end
    local start = pin.confirmed
    local slots = parse(pin.input:sub(start + 1), shape_widths(ctx, start))
    if not slots or not pinned(ctx, pin.index) then return end
    apply_pins(ctx, start, slots)
    local first
    for _, slot in ipairs(slots) do
        if not slot.fixed then
            local pos = start + slot.last
            if pos > pin.caret then return pos end
            first = first or pos
        end
    end
    return first
end

-- Inline translation emits one candidate for the whole segment. Its native
-- navigation has no syllable boundaries, so use the same raw offsets as parse.
local function move_caret(ctx, backwards)
    local raw = ctx.input
    local start = ctx.composition:toSegmentation():get_confirmed_position()
    local input = raw:sub(start + 1)
    local slots, tail, terminal = parse(input, shape_widths(ctx, start))
    if not slots or #slots == 0 then return false end

    if tail ~= '' then slots[#slots + 1] = { last = #input - #terminal } end
    if terminal ~= '' then slots[#slots + 1] = { last = #input } end
    local caret = ctx.caret_pos - start
    if backwards and caret <= 0 then caret = #input end
    -- Home + Backspace can still reopen a prefix. The start of the pending
    -- spelling is not a syllable, so reverse Tab wraps to the rear filter.
    local previous, following = terminal ~= '' and #input or 0, slots[1].last
    for _, slot in ipairs(slots) do
        if slot.last < caret then previous = slot.last end
        if slot.last > caret then following = slot.last; break end
    end
    ctx.caret_pos = start + (backwards and previous or following)
    return true
end

local function segmentor(segmentation, env)
    if env.engine.context:get_option('ramrempad_no_inline_aux') then return true end
    local start = segmentation:get_current_start_position()
    local input = segmentation.input:sub(start + 1)
    if not input:find('/', 1, true) or not parse(input, shape_widths(env.engine.context, start)) then return true end
    local segment = Segment(start, #segmentation.input)
    segment.tags = Set({ tag })
    segmentation:add_segment(segment)
    return false
end

local function load_shape_codes()
    local file_name = '/lua/aux_code/flypy_full.txt'
    local file = io.open(rime_api.get_user_data_dir() .. file_name, 'r')
    local codes = {}
    if not file then return codes end
    for line in file:lines() do
        local glyph, shape = line:gsub('^\239\187\191', ''):match('^%s*([^%s=]+)%s*=%s*([a-z][a-z])%s*$')
        if glyph and utf8.len(glyph) == 1 then
            local glyph_codes = codes[glyph] or {}
            glyph_codes[shape] = true
            glyph_codes[shape:sub(1, 1)] = true
            codes[glyph] = glyph_codes
        end
    end
    file:close()
    return codes
end

local function has_shape_codes()
    if not codes_by_glyph or not next(codes_by_glyph) then codes_by_glyph = load_shape_codes() end
    return next(codes_by_glyph) ~= nil
end

local function matches(glyph, aux)
    if aux == '' then return true end
    local glyph_codes = codes_by_glyph[glyph]
    return glyph_codes and glyph_codes[aux]
end

-- Both keys must belong to one code at one eligible position. Another
-- occurrence of the same character can still match elsewhere in the text.
local function matches_rear(text, code, slots, offset)
    if code == '' then return true end
    local index = offset or 0
    for _, point in utf8.codes(text) do
        index = index + 1
        local slot = slots and slots[index]
        if not (slot and slot.fixed) and matches(utf8.char(point), code) then return true end
    end
    return false
end

local function query(reader, input)
    local segment = Segment(0, #input)
    segment.tags = Set({ 'abc' })
    return reader:query(input, segment)
end

local function matches_slots(text, slots, offset)
    local position = offset or 0
    for _, codepoint in utf8.codes(text) do
        position = position + 1
        local slot = slots[position]
        if slot and slot.aux and (slot.fixed and utf8.char(codepoint) ~= slot.fixed or
                                   not matches(utf8.char(codepoint), slot.aux)) then return nil end
    end
    return position
end

local function show_shapes(preedit, slots, offset)
    local position = offset or 0
    return (preedit:gsub('[^ `]+', function(spelling)
        position = position + 1
        local slot = slots[position]
        return slot and slot.aux and (spelling .. '/' .. slot.aux) or spelling
    end))
end

-- Save values, never a pointer into the temporary translator. Two characters
-- with the same toneless spelling may have different Rime syllable ids.
local function read_choice(candidate, preedit, threshold)
    local genuine = candidate:get_genuine()
    local phrase = genuine:to_phrase()
    local entry = phrase and phrase.entry
    local text = candidate.text
    local item = { text = text, preedit = preedit, comment = candidate.comment,
                   quality = candidate.quality, mask = string.rep('0', utf8.len(text)) }
    if not entry or entry.remaining_code_length ~= 0 or entry.text ~= text then return item end
    item.ids = entry.code:print()
    item.user = genuine.type == 'user_phrase' and entry.commit_count > 0
    local function word_mask(word)
        local n = utf8.len(word.text)
        return string.rep(n >= 2 and word.commit_count >= threshold and
            word.remaining_code_length == 0 and '1' or '0', n)
    end
    local sentence = genuine:to_sentence()
    if sentence then
        local parts = {}
        for i, word in ipairs(sentence.entrys) do parts[i] = word_mask(word) end
        local mask = table.concat(parts)
        if #mask == utf8.len(text) then item.mask = mask end
    elseif item.user then
        item.mask = word_mask(entry)
        item.commits = entry.commit_count
    end
    return item
end

local function first_choices(reader, spelling, threshold, slot, limit, rear)
    local aux, fixed = slot and slot.aux, slot and slot.fixed
    spelling = spelling:gsub('^[ `]+', '')
    local choices = {}
    local translation = query(reader, spelling)
    if not translation then return choices end
    local _, letters = spelling:gsub('[a-z]', '')
    local length = math.ceil(letters / 2)
    for candidate in translation:iter() do
        local text = candidate.text
        if candidate._end < #spelling then break end
        if candidate._end == #spelling and utf8.len(text) == length and
            (not fixed or fixed == text) and (not aux or matches(text, aux)) and
            (not rear or matches(text, rear)) then
            local preedit = candidate.preedit .. (aux and '/' .. aux or '')
            -- A tail pick may commit a learnable phrase. Only those picks
            -- need dictionary codes for the individual alternatives.
            if limit and not slot.keep_codes then
                choices[#choices + 1] = {text = text, preedit = preedit, mask = '0'}
            else
                choices[#choices + 1] = read_choice(candidate, preedit, threshold)
            end
            if fixed or #choices >= (limit or max_shape_choices) then break end
        end
    end
    return choices
end

local function fragment_choices(reader, slots, tail, threshold, picker)
    -- A native sentence translation may only offer one full-length choice.
    -- Query each constrained syllable independently and keep native phrase
    -- prediction for the uninterrupted phonetic runs between them.
    local choices = {}
    local run = ''
    for _, slot in ipairs(slots) do
        if slot.aux or slot == picker then
            if run ~= '' then
                choices[#choices + 1] = first_choices(reader, run, threshold)
                run = ''
            end
            choices[#choices + 1] = first_choices(reader, slot.spelling, threshold, slot,
                slot == picker and max_picker_choices or nil, slot.rear)
        else
            run = run .. slot.spelling
        end
    end
    run = run .. tail
    if run:find('[a-z]') then choices[#choices + 1] = first_choices(reader, run, threshold) end
    for _, items in ipairs(choices) do
        if #items == 0 then return end
    end
    return choices
end

-- A rear filter can select a shorter native word or one character. Rime
-- must consume the original key range (including slash codes), not the
-- length of the normalized spelling used to look it up.
local function rear_prefixes(reader, slots, tail, threshold, code)
    local first, head, reading = 1, '', ''
    for i, slot in ipairs(slots) do
        if not slot.fixed then break end
        first = i + 1
        head = head .. slot.fixed
        reading = reading .. slot.spelling .. '/' .. slot.aux .. ' '
    end
    local total = #slots + (tail:match('[a-z]$') and 1 or 0)
    if first >= total then return end

    local front, rest, seen = {}, {}, {}
    local function add(last, text, preedit, promote)
        if seen[text] or not matches_rear(text, code, slots, first - 1) then return end
        seen[text] = true
        local list = promote and front or rest
        list[#list + 1] = { text = head .. text, preedit = reading .. preedit, last = slots[last].last }
    end
    local slot = slots[first]
    local glyphs = first_choices(reader, slot.spelling, threshold, slot, max_picker_choices, code)
    for _, item in ipairs(glyphs) do
        add(first, item.text, item.preedit, #front < 3)
    end

    if first + 1 < total then
        local spelling, ends = '', {}
        for i = first, #slots do
            local part = slots[i].spelling
            spelling = spelling .. (i == first and part:gsub('^[ `]+', '') or part)
            ends[#spelling] = i
        end
        local translation = query(reader, spelling .. tail)
        if translation then
            local scanned, before = 0, #front
            for candidate in translation:iter() do
                local last = ends[candidate._end]
                if last and last > first and last < total and
                   matches_slots(candidate.text, slots, first - 1) == last then
                    add(last, candidate.text, show_shapes(candidate.preedit, slots, first - 1), #front < before + 2)
                end
                scanned = scanned + 1
                if scanned >= max_whole_candidates then break end
            end
        end
    end
    return front, rest
end

local function lookup_choices(reader, normalized, slots, tail, threshold, picker, rear)
    local count = #slots + (tail:match('[a-z]$') and 1 or 0)
    local whole = {}
    local translation = query(reader, normalized)
    if translation then
        local scanned = 0
        for candidate in translation:iter() do
            if candidate._end == #normalized and matches_slots(candidate.text, slots) == count then
                whole[#whole + 1] = read_choice(candidate, show_shapes(candidate.preedit, slots), threshold)
            end
            scanned = scanned + 1
            if scanned >= max_whole_candidates then break end
        end
    end
    local fragments = fragment_choices(reader, slots, tail, threshold, picker)
    if rear then return whole, fragments, rear_prefixes(reader, slots, tail, threshold, rear) end
    return whole, fragments
end

local function as_phrase(memory, item, seg, count, kind)
    if not item.ids or utf8.len(item.text) ~= count then return end
    -- Use the entry's value-type Code. librime-lua's standalone Code()
    -- is a shared pointer, incompatible with the DictEntry.code setter.
    local entry = DictEntry()
    local code, size = entry.code, 0
    for id in item.ids:gmatch('%d+') do
        code:push(tonumber(id))
        size = size + 1
    end
    if size ~= count then return end
    entry.text = item.text
    entry.code = code
    entry.commit_count = item.commits or 0
    return Phrase(memory, item.user and 'user_phrase' or kind, seg.start, seg._end, entry):toCandidate()
end

-- English words can look just like a sequence of double-pinyin keys. Use
-- the installed English dictionary at a syllable boundary. The last
-- syllable may still be in progress. This translator never commits or learns.
local function english_word(dictionary, raw)
    if #raw == 3 then
        local upper = raw:upper()
        if dictionary:lookup(upper) ~= '' then return upper end
        return
    end
    if #raw < 4 then return end
    if dictionary:lookup(raw) ~= '' then return raw end
    local lower = raw:lower()
    local title = lower:sub(1, 1):upper() .. lower:sub(2)
    if title ~= raw and dictionary:lookup(title) ~= '' then return title end
    if lower ~= raw and dictionary:lookup(lower) ~= '' then return raw end
    if #raw <= 6 and dictionary:lookup(raw:upper()) ~= '' then return raw:upper() end
end

local function chinese_part(reader, keys)
    if keys == '' then return '', '' end
    if not keys:match('^[a-z]+$') then return end
    local list = query(reader, keys)
    if not list then return end
    for item in list:iter() do
        if item._end ~= #keys or utf8.len(item.text) ~= math.ceil(#keys / 2) then return end
        return item.text, item.preedit
    end
end

-- Double-pinyin pairs can spell a word by chance, even across two Chinese
-- words. Prefer a real phrase or an uninterrupted run of Chinese words over
-- that split. A chain of unrelated single characters is weaker evidence.
local function prefer_chinese(reader, input, first, last, strong)
    if not input:match('^[a-z]+$') then return false end
    local odd = (last - first + 1) % 2 == 1
    if not (strong and odd) then
        return chinese_part(reader, input:sub(1, #input - #input % 2)) ~= nil
    end
    local list = query(reader, input)
    if not list then return false end
    for item in list:iter() do
        if item._end ~= #input or utf8.len(item.text) ~= math.ceil(#input / 2) then return false end
        local sentence = item:get_genuine():to_sentence()
        if not sentence then return true end
        local pos = 1
        for _, part in ipairs(sentence.entrys) do
            local n = utf8.len(part.text)
            if n == 1 and pos + 1 >= first and pos <= last then return false end
            pos = pos + n * 2
            if pos > last then return true end
        end
        return false
    end
    return false
end

local function mixed_choice(input, reader, words)
    -- Each word restarts double-pinyin pairing. Cache each possible suffix
    -- once so overlapping dictionary entries cannot multiply the search.
    local cache = {}
    local function choose(start)
        if cache[start] ~= nil then return cache[start] end
        local alternative
        for _, span in ipairs(words) do
            local first, last, word = span[1], span[2], span[3]
            if (first == 1 and start == 1 or first >= start + 2) and (first - start) % 2 == 0 then
                local left, before = chinese_part(reader, input:sub(start, first - 1))
                if left then
                    local raw = input:sub(first, last)
                    local strong = span[4] or #word >= 5 or raw:find('%u')
                    local primary = (strong or word == word:upper()) and
                        not prefer_chinese(reader, input:sub(start), first - start + 1, last - start + 1, strong)
                    if primary or start == 1 and not alternative then
                        local rest = primary and choose(last + 1)
                        local right, after
                        if rest then right, after = rest[1], rest[2]
                        else right, after = chinese_part(reader, input:sub(last + 1)) end
                        if right then
                            local spelling = (before ~= '' and before .. ' ' or '') .. '‘' .. raw .. '’' ..
                                (after ~= '' and ' ' .. after or '')
                            alternative = { left .. word .. right, spelling, primary }
                            if primary then break end
                        end
                    end
                end
            end
        end
        cache[start] = alternative or false
        return alternative
    end
    local result = choose(1)
    if result then return table.unpack(result) end
end

local function english_candidate(input, seg, env)
    local ctx = env.engine.context
    if not seg:has_tag('abc') or not ctx:get_option('ramrempad_mixed_english') or
        seg._end ~= #ctx.input or #input < 2 or #input > 128 or not input:match('^%a+$') then
        env.english_prefix, env.english_matches = nil, nil
        return
    end
    local private = ctx:get_option('private_mode')
    local version = private and 'off' or ctx:get_property('ramrempad_english_revision') or ''
    if env.english_revision ~= version then
        env.english_revision, env.english_prefix = version, nil
        env.user_english = {}
        local snapshot = not private and ctx:get_property('ramrempad_english_words') or ''
        for word in snapshot:gmatch('%a+') do
            env.user_english[word:lower()] = word
        end
    end
    local learned = env.user_english[input:lower()]
    if learned then
        local choice = Candidate('user_english', seg.start, seg._end, learned, '')
        choice.preedit = '‘' .. input .. '’'
        choice.quality = 100
        yield(choice)
        return
    end
    if #input < 4 then return end
    env.english_dictionary = env.english_dictionary or ReverseLookup('melt_eng')
    local dict = env.english_dictionary
    -- Only test spans ending at the new key. Keep the previous matches while
    -- the user is typing the Chinese suffix. Re-scan on cursor edits or undo.
    local old = env.english_prefix
    local from = 2
    if old and input:sub(1, #old) == old then
        from = #old + 1
    else
        env.english_matches, env.english_shifted = {}, nil
    end
    local matches = env.english_matches
    for last = from, #input do
        for first = math.max(1, last - 31), last - 1 do
            -- An even start is possible only after an odd-length word
            -- followed by at least one complete Chinese syllable.
            if first % 2 == 0 and (not env.english_shifted or first < env.english_shifted) then goto continue end
            local raw = input:sub(first, last)
            local personal = env.user_english[raw:lower()]
            local word = personal or english_word(dict, raw)
            if word then
                matches[#matches + 1] = {first, last, word, personal ~= nil}
                if last % 2 == 1 and not env.english_shifted then env.english_shifted = last + 3 end
            end
            ::continue::
        end
    end
    env.english_prefix, env.english_matches = input, matches
    if #matches == 0 then return end
    local words = {}
    for _, span in ipairs(matches) do
        if span[1] == 1 and span[2] == #input then return end
        if (#input - span[2]) % 2 == 0 or span[4] or #span[3] >= 5 or span[3] == span[3]:upper() then
            words[#words + 1] = span
        end
    end
    if #words == 0 then return end
    table.sort(words, function(a, b)
        -- Do not cut a complete word at a shorter learned abbreviation.
        if a[1] ~= b[1] then return a[1] < b[1] end
        return a[2] > b[2]
    end)
    local reader = Component.ScriptTranslator(env.engine, private and lookup or 'translator',
        'script_translator')
    if not reader then return end
    local ok, text, spelling, primary = pcall(mixed_choice, input, reader, words)
    reader:disconnect()
    if not ok then error(text) end
    if not text then return end
    local candidate = Candidate('mixed_english', seg.start, seg._end, text, '')
    candidate.preedit = spelling
    candidate.quality = primary and 100 or -1
    yield(candidate)
end

local function translate(input, seg, env)
    if not seg:has_tag(tag) then return english_candidate(input, seg, env) end

    local slots, tail, terminal = parse(input, shape_widths(env.engine.context, seg.start))
    if not slots then return end
    local ctx = env.engine.context
    local interior = seg._end < #ctx.input
    local active = ctx.caret_pos == seg._end and
        terminal == '' and tail == '' and slots[#slots] and slots[#slots].aux and slots[#slots] or nil
    -- Both positions list distinct glyphs. Only an interior pick reopens a
    -- pin. Deleting the suffix after a pin must leave that pin in effect.
    apply_pins(ctx, seg.start, slots, interior and active)
    if active and active.fixed then active = nil end
    codes_by_glyph = codes_by_glyph or load_shape_codes()
    local parts = {}
    local shaped = false
    for i, slot in ipairs(slots) do
        parts[i] = slot.spelling
        if slot.aux and slot.aux ~= '' then shaped = true end
    end
    local normalized = table.concat(parts) .. tail
    local kind = terminal == '' and 'inline_aux' or 'phrase'
    local private = env.engine.context:get_option('private_mode')
    local complete = not interior and not private and shaped and tail == ''
    -- With just one unpinned syllable the ordinary six sentence variants
    -- would discard perfectly valid glyphs before applying the rear code.
    local rear = terminal ~= '' and terminal:sub(2) or nil
    local picker = active
    if rear and tail == '' then
        for _, slot in ipairs(slots) do
            if not slot.fixed then
                if picker then picker = nil; break end
                picker = slot
            end
        end
    end
    if picker then
        picker.keep_codes = complete and #slots <= 4
        picker.rear = rear
    end
    -- Query the regular translator (including the shared user dictionary).
    -- Detach before yielding: only the main translator may start a commit
    -- transaction, learn, delete, or undo. The phrase owner has no user DB.
    env.memory = env.memory or Memory(env.engine, env.engine.schema, lookup)
    local reader = Component.ScriptTranslator(env.engine, private and lookup or 'translator', 'script_translator')
    if not reader then return end
    local ok, whole, fragments, front, rest = pcall(lookup_choices, reader, normalized, slots, tail,
        complete and #slots <= 4 and 1 or 2, picker, rear)
    reader:disconnect()
    if not ok then error(whole) end
    local seen = {}
    local function emit_prefixes(items)
        for _, item in ipairs(items) do
            local candidate = Candidate('phrase', seg.start, seg.start + item.last, item.text, '')
            candidate.preedit = item.preedit
            candidate.quality = 1
            yield(candidate)
        end
    end

    local function emit(item)
        -- A shape picker shows one glyph per choice while retaining the
        -- native phrase and preedit. Different prefixes must not fill a page.
        local key = active and item.text:sub(utf8.offset(item.text, -1)) or item.text
        if seen[key] or rear and not matches_rear(item.text, rear, slots) then return end
        if not next(seen) then
            env.engine.context:set_property('ramrempad_inline_word_mask', complete and item.mask or '')
        end
        seen[key] = true
        local candidate = complete and #slots <= 4 and as_phrase(env.memory, item, seg, #slots, kind)
            or Candidate(kind, seg.start, seg._end, item.text, item.comment)
        candidate.preedit = item.preedit .. terminal .. (interior and active and ' ' or '')
        candidate.quality = item.quality
        yield(candidate)
        -- Keep the best matching sentence first and reserve space on its
        -- page for the next syllable and shorter words.
        if front then emit_prefixes(front); front = nil end
    end

    local function sentence(changed_fragment, changed_choice)
        local text, preedit, masks, codes = {}, {}, {}, {}
        for i, items in ipairs(fragments) do
            local choice = items[i == changed_fragment and changed_choice or 1]
            text[i], preedit[i] = choice.text, choice.preedit
            masks[i], codes[i] = choice.mask, choice.ids or ''
        end
        return { text = table.concat(text), preedit = table.concat(preedit, ' '),
                 mask = table.concat(masks), ids = table.concat(codes, ','), comment = '', quality = 1 }
    end
    local joined = fragments and sentence()
    if joined and complete and joined.mask:find('1') and not (whole[1] and whole[1].user) then emit(joined) end
    for _, item in ipairs(whole) do emit(item) end
    if joined then
        emit(joined)
        local first = active and #fragments or 1
        for i = first, #fragments do
            for j = 2, #fragments[i] do emit(sentence(i, j)) end
        end
    end
    if front then emit_prefixes(front) end
    if rest then emit_prefixes(rest) end
end

return {
    has_shape_codes = has_shape_codes,
    matches_rear = matches_rear,
    fully_pinned = fully_pinned,
    edit_pin = edit_pin,
    pin_choice = pin_choice,
    undo_pin = undo_pin,
    next_unpinned = next_unpinned,
    pinned = pinned,
    move_caret = move_caret,
    segmentor = segmentor,
    translator = translate,
}
