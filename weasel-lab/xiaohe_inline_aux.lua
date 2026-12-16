local tag = 'xiaohe_inline_aux'
local lookup = 'xiaohe_inline_aux_lookup'
local max_whole_candidates = 48
local max_shape_choices = 6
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

local function query(env, input)
    local segment = Segment(0, #input)
    segment.tags = Set({ 'abc' })
    return env.base:query(input, segment)
end

local function matches_whole(text, slots, tail)
    local position = 0
    for _, codepoint in utf8.codes(text) do
        position = position + 1
        local slot = slots[position]
        if slot and slot.aux and not matches(utf8.char(codepoint), slot.aux) then return false end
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

local function first_choices(env, spelling, aux)
    spelling = spelling:gsub('^[ `]+', '')
    local choices = {}
    local translation = query(env, spelling)
    if not translation then return choices end
    for candidate in translation:iter() do
        local text = candidate.text
        if candidate._end == #spelling and (not aux or (utf8.len(text) == 1 and matches(text, aux))) then
            local preedit = candidate.preedit .. (aux and '/' .. aux or '')
            choices[#choices + 1] = { text = text, preedit = preedit }
            if not aux or #choices >= max_shape_choices then break end
        end
    end
    return choices
end

local function fragment_choices(env, slots, tail)
    -- A native sentence translation may only offer one full-length choice.
    -- Query each constrained syllable independently and keep native phrase
    -- prediction for the uninterrupted phonetic runs between them.
    local choices = {}
    local run = ''
    for _, slot in ipairs(slots) do
        if slot.aux then
            if run ~= '' then
                choices[#choices + 1] = first_choices(env, run)
                run = ''
            end
            choices[#choices + 1] = first_choices(env, slot.spelling, slot.aux)
        else
            run = run .. slot.spelling
        end
    end
    run = run .. tail
    if run:find('[a-z]') then choices[#choices + 1] = first_choices(env, run) end
    for _, items in ipairs(choices) do
        if #items == 0 then return end
    end
    return choices
end

local function translate(input, seg, env)
    if not seg:has_tag(tag) then return end

    local slots, tail, terminal = parse(input, shape_widths(env.engine.context, seg.start))
    if not slots then return end
    env.base = env.base or Component.Translator(env.engine, lookup, 'script_translator')
    if not env.base then return end
    codes_by_glyph = codes_by_glyph or load_shape_codes()
    local parts = {}
    for i, slot in ipairs(slots) do parts[i] = slot.spelling end
    local normalized = table.concat(parts) .. tail
    local kind = terminal == '' and 'inline_aux' or 'phrase'
    local seen = {}

    local function emit(text, preedit, comment, quality)
        if seen[text] then return end
        seen[text] = true
        local candidate = Candidate(kind, seg.start, seg._end, text, comment)
        candidate.preedit = preedit .. terminal
        candidate.quality = quality
        yield(candidate)
    end

    local whole = query(env, normalized)
    if whole then
        local scanned = 0
        for candidate in whole:iter() do
            if candidate._end == #normalized and matches_whole(candidate.text, slots, tail) then
                emit(candidate.text, show_shapes(candidate.preedit, slots), candidate.comment, candidate.quality)
            end
            scanned = scanned + 1
            if scanned >= max_whole_candidates then break end
        end
    end

    local fragments = fragment_choices(env, slots, tail)
    if not fragments then return end
    local function emit_sentence(changed_fragment, changed_choice)
        local text, preedit = {}, {}
        for i, items in ipairs(fragments) do
            local choice = items[i == changed_fragment and changed_choice or 1]
            text[i], preedit[i] = choice.text, choice.preedit
        end
        emit(table.concat(text), table.concat(preedit, ' '), '', 1)
    end
    emit_sentence()
    for i, items in ipairs(fragments) do
        for j = 2, #items do emit_sentence(i, j) end
    end
end

return {
    move_caret = move_caret,
    segmentor = segmentor,
    translator = translate,
}
