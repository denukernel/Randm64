-- SM64 US synchronous sequence loader. New bytes belong to the audio heap.
local function install(build, patches)
    local selected = {}
    local explicit = {}
    for _, patch in ipairs(patches) do
        if patch.sequence then explicit[patch.sequence] = true end
    end
    for id, sequence in pairs(build.sequences) do
        if id > 0 and sequence.changed and not explicit[id] and #sequence.files == 1 and sequence.size <= 65536 then
            if sequence.marker then
                sequence.marker_byte = mod.read_bin(sequence.files[1]):byte(sequence.marker + 1)
            end
            selected[id] = sequence
        end
    end
    if not next(selected) then return end
    if not mod.load_bin or not event.oninstruction then
        print("Automatic M64 loading requires a KernelN64 build with mod.load_bin.")
        return
    end

    local hash = emu.romhash()
    if hash ~= "17ce077343c6133f8c9f2d6d6d9a4ab62c8cd2aa57c40aea1f490b4c8bb21d91"
        and hash ~= "5cd3a174dede8bd9dc1cac671a7a5459600db1dc6d2c556a09de11f1374bc5a0" then
        print("Automatic M64 loading requires the verified vanilla US or extended US ROM.")
        return
    end

    local lookup, use_cache = 0x8031946c, 0x80319474
    local choose_pool, allocate, copied = 0x80318e18, 0x80318e1c, 0x80318e44
    local hooks = {
        [lookup] = 0x0c0c5e0b, [use_cache] = 0x14400014,
        [choose_pool] = 0xafaf0010, [allocate] = 0x0c0c5cff, [copied] = 0x8fca0048,
    }
    for pc, word in pairs(hooks) do
        if memory.read_u32(pc) ~= word then
            print("The SM64 US audio loader is unavailable. Start the script after the game boots.")
            return
        end
    end

    -- gSeqLoadedPool.temporary, which owns and evicts the replacement sequences.
    local pool = 0x802210bc
    local installed, pending, too_large = {}, {}, {}
    local ram_end = 0x80000000 + emu.ram_size()

    local function align_dma(size)
        return math.floor((size + 30) / 16) * 16
    end

    local function replacement(id)
        local sequence = selected[id]
        if not sequence then return end
        local size = align_dma(math.max(sequence.size, sequence.original_size))
        local capacity = memory.read_u32(pool + 0x0c)
        if size > capacity then
            if capacity > 0 and not too_large[id] then
                too_large[id] = true
                print(string.format("M64 %02x needs %d bytes; the current audio pool has %d.", id, size, capacity))
            end
            return
        end
        return sequence, size
    end

    local function owns(id, pointer, size)
        if pointer < 0x80000000 or pointer > ram_end - size then return false end
        for offset = 0x14, 0x20, 0x0c do
            local slot = pool + offset
            if memory.read_u32(slot) == pointer and memory.read_u32(slot + 4) >= size
                and memory.read_u32(slot + 8) == id then return true end
        end
        return false
    end

    event.oninstruction(lookup, hooks[lookup], function()
        local id = emu.getregister("r6")
        local frame = emu.getregister("r30")
        if memory.read_u32(frame + 0x58) == 0 and replacement(id) then
            -- Skip the persistent stock cache; get_bank_or_seq updates the
            -- temporary pool's eviction order when it finds our buffer.
            return 0
        end
    end, 5)

    event.oninstruction(use_cache, hooks[use_cache], function()
        local frame = emu.getregister("r30")
        local id = memory.read_u32(frame + 0x54)
        local sequence, size = replacement(id)
        if not size or memory.read_u32(frame + 0x58) ~= 0 then return end
        local pointer = emu.getregister("r2")
        if pointer ~= 0 and (installed[id] ~= pointer or not owns(id, pointer, size)
            or (sequence.marker and memory.read_u8(pointer + sequence.marker) ~= sequence.marker_byte)) then return 0 end
    end, 2)

    event.oninstruction(choose_pool, hooks[choose_pool], function()
        local frame = emu.getregister("r30")
        local id = emu.getregister("r15")
        local sequence, size = replacement(id)
        pending[frame] = nil
        if sequence then
            pending[frame] = {id = id, file = sequence.files[1], length = sequence.size, size = size}
            return 0
        end
    end, 7)

    event.oninstruction(allocate, hooks[allocate], function()
        local work = pending[emu.getregister("r30")]
        if work then return work.size end
    end, 6)

    event.oninstruction(copied, hooks[copied], function()
        local frame = emu.getregister("r30")
        local work = pending[frame]
        pending[frame] = nil
        if not work or memory.read_u32(frame + 0x48) ~= work.id then return end
        local pointer = memory.read_u32(frame + 0x40)
        if not owns(work.id, pointer, work.size) then return end
        mod.load_bin(pointer, work.file, 0, work.length)
        installed[work.id] = pointer
        print(string.format("Loaded rebuilt M64 %02x (%d bytes).", work.id, work.length))
    end)

    event.onloadstate(function()
        installed, pending, too_large = {}, {}, {}
    end)
    local ids = {}
    for id in pairs(selected) do ids[#ids + 1] = string.format("%02x", id) end
    table.sort(ids)
    print("Waiting for M64 " .. table.concat(ids, ", ") .. " to load. Re-enter the area to restart its music.")
end

return install
