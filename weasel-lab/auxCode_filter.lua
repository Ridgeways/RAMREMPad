-- Rear shape selection for the editor and its input host. Keep the schema's
-- existing module name and the user's own table, also used by inline shapes.
local inline = require('xiaohe_inline_aux')
local filter = {}

local function marker(ctx, trigger)
    if not trigger or ctx:get_option('ramrempad_no_shape_codes') then return end
    return ctx.input:find(trigger, 2, true)
end

function filter.init(env)
    local ctx = env.engine.context
    if not inline.has_shape_codes() then
        ctx:set_option('ramrempad_no_shape_codes', true)
        ctx:set_option('ramrempad_no_inline_aux', true)
        return
    end
    env.trigger = env.engine.schema.config:get_string('aux_code/trigger_word') or ';'
    -- Selecting a prefix consumes this filter only. Keep the trigger on the
    -- remaining spelling, and never commit the trigger or its letters.
    env.selection = ctx.select_notifier:connect(function(context)
        local pos = marker(context, env.trigger)
        if not pos then return end
        local end_key = context.composition:toSegmentation():get_confirmed_position()
        local keys = context.input:sub(1, pos - 1)
        local partial = end_key > 0 and end_key < #keys and not inline.fully_pinned(context, end_key)
        context.input = keys
        if partial then
            context.input = keys .. env.trigger
        else
            context:commit()
        end
    end)
end

function filter.fini(env)
    if env.selection then env.selection:disconnect() end
end

function filter.tags_match(segment, env)
    -- The inline translator already has the exact pin positions and applies
    -- the same predicate before ranking partial and complete candidates.
    if segment:has_tag('xiaohe_inline_aux') then return false end
    -- An interior caret translates just the left part. A filter to its right
    -- cannot apply until the user returns to the end of the spelling.
    local ctx = env.engine.context
    local pos = marker(ctx, env.trigger)
    return pos ~= nil and ctx.caret_pos >= pos
end

function filter.func(input, env)
    local ctx = env.engine.context
    local pos = marker(ctx, env.trigger)
    local code = pos and ctx.input:sub(pos + 1) or ''
    for candidate in input:iter() do
        if inline.matches_rear(candidate.text, code) then yield(candidate) end
    end
end

return filter
