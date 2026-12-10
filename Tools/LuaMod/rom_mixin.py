"""Generate a KernelN64 cartridge mixin from a rebuilt N64 image."""

import hashlib


TRANSFER_LIMIT = 4 * 1024 * 1024
PACKAGE_LIMIT = 16 * 1024 * 1024
CARTRIDGE_LIMIT = 64 * 1024 * 1024
PAGE_SIZE = 4096
BIG_ENDIAN_HEADER = bytes.fromhex("80371240")


def read_cartridge(path):
    size = path.stat().st_size
    if size < 0x1000 or size > CARTRIDGE_LIMIT or size % 4:
        raise ValueError(f"Expected a word-aligned N64 cartridge up to 64 MiB: {path}")
    with path.open("rb") as stream:
        data = stream.read(size + 1)
    if len(data) != size or not data.startswith(BIG_ENDIAN_HEADER):
        raise ValueError(f"Expected a stable big-endian .z64 cartridge: {path}")
    return data


def changed_ranges(base, rebuilt):
    start = None
    # Page comparisons keep sparse changes small and bound the number of Lua operations.
    for offset in range(0, len(base), PAGE_SIZE):
        end = min(offset + PAGE_SIZE, len(base))
        if base[offset:end] != rebuilt[offset:end]:
            if start is None:
                start = max(4, offset)
            if end - start >= TRANSFER_LIMIT:
                yield start, TRANSFER_LIMIT
                start += TRANSFER_LIMIT
        elif start is not None:
            if offset > start:
                yield start, offset - start
            start = None
    if start is not None and len(base) > start:
        yield start, len(base) - start


def asset_name(index):
    return f"rom-{index:03d}.bin"


def portable_script(base, rebuilt):
    spans = [(offset, min(TRANSFER_LIMIT, len(rebuilt) - offset))
             for offset in range(4, len(rebuilt), TRANSFER_LIMIT)]
    cart_id = ", ".join(str(byte) for byte in base[0x3b:0x3f])
    lines = [
        "mixin.onrom(function(rom)",
        f'    assert(rom.read(0x3b, 4) == string.char({cart_id}), "Open a compatible SM64 US cartridge.")',
        "    local size = rom.size()",
        '    assert(size >= 0x1000 and size % 4 == 0, "Expected a word-aligned cartridge.")',
        "    local offset = 4",
        "    for _, path in ipairs({",
    ]
    lines.extend(f'        "{asset_name(index)}",' for index in range(len(spans)))
    lines.extend((
        "    }) do",
        "        local data = mod.read_bin(path)",
        "        local count = math.min(#data, math.max(0, size - offset))",
        "        if count > 0 then rom.write(offset, data:sub(1, count)) end",
        "        if count < #data then",
        '            assert(rom.append(data:sub(count + 1), 4) == offset + count, "Unexpected cartridge offset.")',
        "            size = offset + #data",
        "        end",
        "        offset = offset + #data",
        "    end",
        "end)",
    ))
    return lines, spans


def delta_script(base, rebuilt):
    base_hash = hashlib.sha256(base).hexdigest()
    writes = list(changed_ranges(base[:len(rebuilt)], rebuilt))
    appends = [(offset, min(TRANSFER_LIMIT, len(rebuilt) - offset))
               for offset in range(len(base), len(rebuilt), TRANSFER_LIMIT)]
    changes = writes + appends
    lines = [
        "mixin.onrom(function(rom)",
        f'    assert(rom.basehash() == "{base_hash}", "This large build requires its exact reference ROM.")',
        f'    assert(rom.size() == {len(base)}, "Run the Randm64 mixin on the original cartridge.")',
    ]
    for index, (offset, _) in enumerate(changes):
        name = asset_name(index)
        if offset < len(base):
            lines.append(f'    rom.write({offset}, mod.read_bin("{name}"))')
        else:
            lines.append(f'    assert(rom.append(mod.read_bin("{name}"), 4) == {offset}, "Unexpected cartridge offset.")')
    lines.append("end)")
    return lines, changes


def write_rom_mixin(base_path, rebuilt_path, staged):
    base = read_cartridge(base_path)
    rebuilt = read_cartridge(rebuilt_path)
    rebuilt_hash = hashlib.sha256(rebuilt).hexdigest()
    header = ["-- @mixin", f"-- Randm64 rebuilt cartridge SHA-256: {rebuilt_hash}"]
    portable = True
    lines, changes = portable_script(base, rebuilt)
    script = "\n".join(header + lines + [""]).encode("ascii")
    total = len(rebuilt) - 4
    if total + len(script) > PACKAGE_LIMIT:
        portable = False
        lines, changes = delta_script(base, rebuilt)
        script = "\n".join(header + lines + [""]).encode("ascii")
        total = sum(size for _, size in changes)
    if total + len(script) > PACKAGE_LIMIT:
        raise ValueError("The ROM mixin and its delta exceed KernelN64's 16 MiB mod folder limit.")

    for index, (offset, size) in enumerate(changes):
        (staged / asset_name(index)).write_bytes(rebuilt[offset:offset + size])
    (staged / "mixin.lua").write_bytes(script)
    return rebuilt_hash, total, portable
