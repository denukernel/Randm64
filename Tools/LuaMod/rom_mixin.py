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


def write_rom_mixin(base_path, rebuilt_path, staged):
    base = read_cartridge(base_path)
    rebuilt = read_cartridge(rebuilt_path)
    if len(rebuilt) < len(base):
        raise ValueError("KernelN64 cannot shrink a cartridge. Build with padding to at least the base ROM size.")

    base_hash = hashlib.sha256(base).hexdigest()
    rebuilt_hash = hashlib.sha256(rebuilt).hexdigest()
    writes = list(changed_ranges(base, rebuilt))
    appends = [(offset, min(TRANSFER_LIMIT, len(rebuilt) - offset))
               for offset in range(len(base), len(rebuilt), TRANSFER_LIMIT)]
    changes = writes + appends
    total = sum(size for _, size in changes)
    if total > PACKAGE_LIMIT:
        raise ValueError("The rebuilt ROM delta exceeds KernelN64's 16 MiB transfer limit.")

    lines = [
        "-- @mixin",
        f"-- Randm64 rebuilt cartridge SHA-256: {rebuilt_hash}",
        "mixin.onrom(function(rom)",
        f'    assert(rom.basehash() == "{base_hash}", "Open the exact base ROM used by Randm64.")',
        f'    assert(rom.size() == {len(base)}, "Run the Randm64 mixin on the original cartridge.")',
    ]
    for index, (offset, _) in enumerate(changes):
        name = f"rom-{index:03d}.bin"
        if offset < len(base):
            lines.append(f'    rom.write({offset}, mod.read_bin("{name}"))')
        else:
            lines.append(f'    assert(rom.append(mod.read_bin("{name}"), 4) == {offset}, "Unexpected cartridge offset.")')
    lines.extend(("end)", ""))
    script = "\n".join(lines).encode("ascii")
    if total + len(script) > PACKAGE_LIMIT:
        raise ValueError("The ROM mixin and its delta exceed KernelN64's 16 MiB mod folder limit.")

    for index, (offset, size) in enumerate(changes):
        (staged / f"rom-{index:03d}.bin").write_bytes(rebuilt[offset:offset + size])
    (staged / "mixin.lua").write_bytes(script)
    return rebuilt_hash, total
