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

-- Both manual and unique selections finish this filter at the actual caret.
-- A zero/one-letter filter must never take a letter from the next spelling.
local function pin_choice(ctx, glyph, automatic)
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
    if caret < #input then
        ctx.caret_pos = #input
    else
        ctx:refresh_non_confirmed_composition()
    end
    return {input = input, caret = caret, index = index, automatic = automatic,
            confirmed = ctx.composition:toSegmentation():get_confirmed_position()}
end

-- A manual pick restores the very same filter. For a unique match also
-- undo the letter that narrowed it to one choice, leaving the slash intact.
local function undo_pin(ctx, pin)
    if ctx.input ~= pin.input or ctx.caret_pos ~= #pin.input or not pinned(ctx, pin.index) or
        ctx.composition:toSegmentation():get_confirmed_position() ~= pin.confirmed then return false end
    local caret, index = pin.caret, pin.index
    edit_pin(ctx, index)
    if pin.automatic then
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
    local previous, following = 0, slots[1].last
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
        local glyph, shapes = line:match('^([^=]+)=(.+)$')
        if glyph then
            local glyph_codes = codes[glyph] or {}
            for shape in shapes:gmatch('[a-z][a-z]') do
                glyph_codes[shape] = true
                glyph_codes[shape:sub(1, 1)] = true
            end
            codes[glyph] = glyph_codes
        end
    end
    file:close()
    return codes
end

local function matches(glyph, aux)
    if aux == '' then return true end
    local glyph_codes = codes_by_glyph[glyph]
    return glyph_codes and glyph_codes[aux]
end

local function query(reader, input)
    local segment = Segment(0, #input)
    segment.tags = Set({ 'abc' })
    return reader:query(input, segment)
end

local function matches_whole(text, slots, tail)
    local position = 0
    for _, codepoint in utf8.codes(text) do
        position = position + 1
        local slot = slots[position]
        if slot and slot.aux and (slot.fixed and utf8.char(codepoint) ~= slot.fixed or
                                   not matches(utf8.char(codepoint), slot.aux)) then return false end
    end
    return position == #slots + (tail:match('[a-z]$') and 1 or 0)
end

local function show_shapes(preedit, slots)
    local position = 0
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

local function first_choices(reader, spelling, aux, threshold, fixed, limit, keep_codes)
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
            (not fixed or fixed == text) and (not aux or matches(text, aux)) then
            local preedit = candidate.preedit .. (aux and '/' .. aux or '')
            -- A tail pick may commit a learnable phrase. Only those picks
            -- need dictionary codes for the individual alternatives.
            if limit and not keep_codes then
                choices[#choices + 1] = {text = text, preedit = preedit, mask = '0'}
            else
                choices[#choices + 1] = read_choice(candidate, preedit, threshold)
            end
            if fixed or #choices >= (limit or max_shape_choices) then break end
        end
    end
    return choices
end

local function fragment_choices(reader, slots, tail, threshold, active)
    -- A native sentence translation may only offer one full-length choice.
    -- Query each constrained syllable independently and keep native phrase
    -- prediction for the uninterrupted phonetic runs between them.
    local choices = {}
    local run = ''
    for _, slot in ipairs(slots) do
        if slot.aux then
            if run ~= '' then
                choices[#choices + 1] = first_choices(reader, run, nil, threshold)
                run = ''
            end
            choices[#choices + 1] = first_choices(reader, slot.spelling, slot.aux, threshold,
                slot.fixed, slot == active and max_picker_choices or nil, slot.keep_codes)
        else
            run = run .. slot.spelling
        end
    end
    run = run .. tail
    if run:find('[a-z]') then choices[#choices + 1] = first_choices(reader, run, nil, threshold) end
    for _, items in ipairs(choices) do
        if #items == 0 then return end
    end
    return choices
end

local function lookup_choices(reader, normalized, slots, tail, threshold, active)
    local whole = {}
    local translation = query(reader, normalized)
    if translation then
        local scanned = 0
        for candidate in translation:iter() do
            if candidate._end == #normalized and matches_whole(candidate.text, slots, tail) then
                whole[#whole + 1] = read_choice(candidate, show_shapes(candidate.preedit, slots), threshold)
            end
            scanned = scanned + 1
            if scanned >= max_whole_candidates then break end
        end
    end
    return whole, fragment_choices(reader, slots, tail, threshold, active)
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
    -- The rear-shape filter accepts phrase and user_phrase candidates only.
    return Phrase(memory, item.user and 'user_phrase' or kind, seg.start, seg._end, entry):toCandidate()
end

local function translate(input, seg, env)
    if not seg:has_tag(tag) then return end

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
    if active then active.keep_codes = complete and #slots <= 4 end
    -- Query the regular translator (including the shared user dictionary).
    -- Detach before yielding: only the main translator may start a commit
    -- transaction, learn, delete, or undo. The phrase owner has no user DB.
    env.memory = env.memory or Memory(env.engine, env.engine.schema, lookup)
    local reader = Component.ScriptTranslator(env.engine, private and lookup or 'translator', 'script_translator')
    if not reader then return end
    local ok, whole, fragments = pcall(lookup_choices, reader, normalized, slots, tail,
        complete and #slots <= 4 and 1 or 2, active)
    reader:disconnect()
    if not ok then error(whole) end
    local seen = {}

    local function emit(item)
        -- A shape picker shows one glyph per choice while retaining the
        -- native phrase and preedit. Different prefixes must not fill a page.
        local key = active and item.text:sub(utf8.offset(item.text, -1)) or item.text
        if seen[key] then return end
        if not next(seen) then
            env.engine.context:set_property('ramrempad_inline_word_mask', complete and item.mask or '')
        end
        seen[key] = true
        local candidate = complete and #slots <= 4 and as_phrase(env.memory, item, seg, #slots, kind)
            or Candidate(kind, seg.start, seg._end, item.text, item.comment)
        candidate.preedit = item.preedit .. terminal .. (interior and active and ' ' or '')
        candidate.quality = item.quality
        yield(candidate)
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
    if not joined then return end
    emit(joined)
    if active then
        local last = #fragments
        for j = 2, #fragments[last] do emit(sentence(last, j)) end
        return
    end
    for i, items in ipairs(fragments) do
        for j = 2, #items do emit(sentence(i, j)) end
    end
end

return {
    edit_pin = edit_pin,
    pin_choice = pin_choice,
    undo_pin = undo_pin,
    pinned = pinned,
    move_caret = move_caret,
    segmentor = segmentor,
    translator = translate,
}
