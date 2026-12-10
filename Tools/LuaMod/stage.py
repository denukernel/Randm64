"""Stage a KernelN64 Lua mod with the initialized sections from a linked N64 ELF."""

import argparse
import hashlib
import json
import os
import re
import shutil
import struct
import tempfile
import uuid
from io import BytesIO
from pathlib import Path

from rom_mixin import write_rom_mixin


MAX_ENTRIES = 4096
MAX_SOURCE = 262144
MAX_BINARY = 4 * 1024 * 1024
MAX_TOTAL = 16 * 1024 * 1024
MAX_RAM_PATCH = 4096
MAX_RAM_PATCH_TOTAL = 64 * 1024
VANILLA_US = "17ce077343c6133f8c9f2d6d6d9a4ab62c8cd2aa57c40aea1f490b4c8bb21d91"
VANILLA_SEQUENCE_TABLE = 0x7b0860


def snapshot(source, staged):
    pending = [source]
    entries = 1
    size = 0
    while pending:
        for path in pending.pop().iterdir():
            entries += 1
            if entries > MAX_ENTRIES:
                raise ValueError(f"Lua mod folder exceeds {MAX_ENTRIES} filesystem entries.")
            if path.is_symlink():
                continue
            if path.is_dir():
                pending.append(path)
                continue
            lua = path.suffix.lower() == ".lua"
            if not path.is_file() or not (lua or path.suffix.lower() == ".bin"):
                continue
            name = path.relative_to(source)
            if any(":" in part or "\\" in part for part in name.parts):
                raise ValueError(f"Invalid mod-relative path: {name}")
            limit = min(4 * MAX_SOURCE if lua else MAX_BINARY, MAX_TOTAL - size)
            with path.open("rb") as file:
                data = file.read(limit + 1)
            if len(data) > limit:
                raise ValueError(f"Mod asset exceeds its size limit: {name}")
            if lua and len(data.decode("utf-8-sig").encode("utf-16-le")) // 2 > MAX_SOURCE:
                raise ValueError(f"Lua source exceeds its size limit: {name}")
            target = staged / name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
            size += len(data)


def lua_string(value):
    return '"' + ''.join(chr(byte) if 32 <= byte < 127 and byte not in (34, 92) else f"\\{byte:03d}"
                         for byte in value.encode("utf-8")) + '"'


def elf_sections(stream):
    header = stream.read(52)
    if (len(header) != 52 or header[:7] != b"\x7fELF\x01\x02\x01"
            or struct.unpack_from(">HH", header, 16) != (2, 8)):
        raise ValueError("Expected a linked big-endian MIPS32 executable ELF.")
    section_table = struct.unpack_from(">I", header, 32)[0]
    entry_size, count, names_index = struct.unpack_from(">HHH", header, 46)
    file_size = os.fstat(stream.fileno()).st_size
    if entry_size != 40 or not 0 < count < MAX_ENTRIES or names_index >= count:
        raise ValueError("Invalid ELF section table.")
    if section_table == 0 or section_table + entry_size * count > file_size:
        raise ValueError("Truncated ELF section table.")
    stream.seek(section_table)
    sections = list(struct.iter_unpack(">10I", stream.read(entry_size * count)))
    names_offset, names_size = sections[names_index][4:6]
    if names_size > 1024 * 1024 or names_offset + names_size > file_size:
        raise ValueError("Invalid ELF section name table.")
    stream.seek(names_offset)
    names = stream.read(names_size)
    for name, kind, flags, address, offset, size, *_ in sections:
        if flags & 2 == 0 or kind == 8 or size == 0:
            continue
        end = names.find(b"\0", name)
        if end <= name or offset + size > file_size:
            raise ValueError("Invalid initialized ELF section.")
        yield names[name:end].decode("utf-8"), address, offset, size


def sequence_entries(data, base=0):
    if len(data) < base + 4:
        raise ValueError("Truncated M64 sequence table.")
    revision, count = struct.unpack_from(">HH", data, base)
    header_size = 4 + count * 8
    if revision != 3 or not 0 < count <= 256 or base + header_size > len(data):
        raise ValueError("Expected a big-endian US M64 sequence table.")
    entries = {}
    for sequence_id in range(count):
        offset, size = struct.unpack_from(">II", data, base + 4 + sequence_id * 8)
        if size == 0:
            continue
        if offset < header_size or base + offset + size > len(data):
            raise ValueError(f"Invalid M64 sequence table entry {sequence_id:02x}.")
        entries[sequence_id] = (base + offset, size)
    return entries


def stock_sequences(reference):
    if reference is None or not reference.is_file() or reference.stat().st_size != 8 * 1024 * 1024:
        return {}
    rom = reference.read_bytes()
    if hashlib.sha256(rom).hexdigest() != VANILLA_US:
        return {}
    return {sequence_id: rom[offset:offset + size]
            for sequence_id, (offset, size) in sequence_entries(rom, VANILLA_SEQUENCE_TABLE).items()}


def add_build(elf, staged, sequences_path=None, reference=None):
    output = staged / "randm64_build"
    if output.exists():
        raise ValueError("The Lua source folder already uses the reserved randm64_build directory.")
    existing = list(staged.rglob("*"))
    total = sum(path.stat().st_size for path in existing if path.is_file())
    sections = {}
    sequences = {}
    asset_count = 0

    def write_assets(stream, size, stem):
        nonlocal total, asset_count
        total += size
        if total > MAX_TOTAL:
            raise ValueError("The compiled Lua payload exceeds KernelN64's 16 MiB mod limit.")
        files = []
        for part, start in enumerate(range(0, size, MAX_BINARY)):
            name = f"{stem}-{part:02d}.bin"
            remaining = min(MAX_BINARY, size - start)
            data = stream.read(remaining)
            if len(data) != remaining:
                raise ValueError("A compiled input changed during Lua packaging.")
            (output / name).write_bytes(data)
            files.append("randm64_build/" + name)
        asset_count += len(files)
        return files

    output.mkdir()
    with elf.open("rb") as stream:
        for index, (name, address, offset, size) in enumerate(elf_sections(stream)):
            if name in sections:
                raise ValueError(f"Duplicate ELF section name: {name}")
            stream.seek(offset)
            sections[name] = (address, size, write_assets(stream, size, f"section-{index:03d}"))
    if not sections:
        raise ValueError("The linked ELF has no initialized sections.")

    if sequences_path is not None and sequences_path.is_file():
        if sequences_path.stat().st_size > MAX_TOTAL:
            raise ValueError("The compiled M64 bank is larger than KernelN64's mod limit.")
        data = sequences_path.read_bytes()
        stock = stock_sequences(reference)
        files_by_entry = {}
        stream = BytesIO(data)
        for sequence_id, (offset, size) in sequence_entries(data).items():
            existing_files = files_by_entry.get((offset, size))
            if existing_files is None:
                stream.seek(offset)
                existing_files = write_assets(stream, size, f"m64-{sequence_id:02x}")
                files_by_entry[offset, size] = existing_files
            original = stock.get(sequence_id)
            rebuilt = data[offset:offset + size]
            changed = None if original is None else original != rebuilt
            marker = next((i for i, (old, new) in enumerate(zip(original, rebuilt)) if old != new), None) if changed else None
            sequences[sequence_id] = (size, existing_files, changed, len(original) if original is not None else None, marker)

    lines = ["local sections = {"]
    for name, (address, size, files) in sections.items():
        files = ",".join(map(lua_string, files))
        lines.append(f"    [{lua_string(name)}] = {{address={address}, size={size}, files={{{files}}}}},")
    lines.extend(("}", "local sequences = {"))
    for sequence_id, (size, files, changed, original_size, marker) in sequences.items():
        files = ",".join(map(lua_string, files))
        state = "nil" if changed is None else str(changed).lower()
        original = "nil" if original_size is None else str(original_size)
        sentinel = "nil" if marker is None else str(marker)
        lines.append(f"    [{sequence_id}] = {{size={size}, files={{{files}}}, changed={state},"
                     f" original_size={original}, marker={sentinel}}},")
    lines.extend(("}", SECTION_API))
    module = "\n".join(lines)
    if len(module) > MAX_SOURCE or total + len(module.encode("utf-8")) > MAX_TOTAL:
        raise ValueError("The Lua mod would exceed KernelN64's source or folder limit.")
    if 4 + len(existing) + asset_count > MAX_ENTRIES:
        raise ValueError("The Lua mod would exceed KernelN64's filesystem entry limit.")
    (output / "sections.lua").write_text(module, encoding="utf-8")
    return sections, sequences


SECTION_API = f"""
local chunk = {MAX_BINARY}
local function patch_payload(section, address, offset, count)
    assert(type(offset) == "number" and offset % 1 == 0 and offset >= 0, "invalid section offset")
    assert(type(count) == "number" and count % 1 == 0 and count >= 1 and count <= 4096
        and offset + count <= section.size, "select 1 to 4096 bytes inside the section")
    local first = math.floor(offset / chunk) + 1
    local within = offset % chunk
    local length = math.min(count, chunk - within)
    mod.patch_bin(address, section.files[first], within, length)
    if length < count then
        mod.patch_bin(address + length, section.files[first + 1], 0, count - length)
    end
    return count
end
return {{
    sections = sections,
    sequences = sequences,
    patch = function(name, address, offset, count)
        return patch_payload(assert(sections[name], "unknown rebuilt section"), address, offset, count)
    end,
    patch_sequence = function(id, address, offset, count)
        return patch_payload(assert(sequences[id], "unknown rebuilt sequence"), address, offset, count)
    end,
}}
"""

def ram_address(value):
    if isinstance(value, str) and re.fullmatch(r"0x[0-9a-fA-F]+", value):
        value = int(value, 16)
    if type(value) is not int or not (0 <= value < 0x04000000 or
            0x80000000 <= value < 0x84000000 or 0xa0000000 <= value < 0xa4000000):
        raise ValueError("Expected a physical, KSEG0, or KSEG1 RDRAM address in ram-mod.json.")
    return value


def stage_runtime(source, staged, sections, sequences):
    manifest = source / "ram-mod.json"
    if manifest.is_file():
        if manifest.stat().st_size > MAX_SOURCE:
            raise ValueError("ram-mod.json exceeds the source size limit.")
        options = json.loads(manifest.read_text(encoding="utf-8-sig"))
        if not isinstance(options, dict) or options.keys() - {"includes", "patches"}:
            raise ValueError("ram-mod.json must contain an includes array, a patches array, or both.")
    else:
        entry = next((name for name in ("entry.lua", "actor.lua") if (source / name).is_file()), None)
        options = {"includes": [entry]} if entry else {}
    includes = options.get("includes", [])
    patches = options.get("patches", [])
    if not isinstance(includes, list) or not isinstance(patches, list):
        raise ValueError("ram-mod.json includes and patches must be arrays.")

    mixin_source = source / "mixin.lua"
    has_mixin = False
    if not mixin_source.is_symlink() and mixin_source.is_file():
        with mixin_source.open("rb") as script:
            has_mixin = script.readline(32).rstrip(b"\r\n") == b"-- @mixin"

    lines = ["local includes = {"]
    if includes or has_mixin:
        target = staged / "randm64_includes"
        snapshot(source.resolve(strict=True), target)
        if has_mixin:
            if "mixin.lua" in includes:
                raise ValueError("Select mixin.lua separately in KernelN64. Remove it from the RAM includes.")
            (target / "mixin.lua").rename(staged / "mixin.lua")
            if not any(target.iterdir()):
                target.rmdir()
        seen = set()
        for name in includes:
            if (not isinstance(name, str) or ":" in name or "\\" in name or
                    any(part in ("", ".", "..") for part in name.split("/")) or
                    not name.lower().endswith(".lua") or not (target / name).is_file()):
                raise ValueError(f"Cannot include Lua script inside the repository lua folder: {name}")
            if name in seen:
                raise ValueError(f"Duplicate Lua include: {name}")
            seen.add(name)
            lines.append(f"    {lua_string('randm64_includes/' + name)},")
    lines.extend(("}", "local patches = {"))

    expected_data = bytearray()
    ranges = []
    total = 0
    for index, patch in enumerate(patches, 1):
        if (not isinstance(patch, dict) or ("section" in patch) == ("sequence" in patch) or
                patch.keys() - {"section", "sequence", "address", "offset", "expected"}):
            raise ValueError(f"RAM patch {index} must name one compiled section or sequence.")
        if "section" in patch:
            name = patch["section"]
            if not isinstance(name, str) or name not in sections:
                raise ValueError(f"RAM patch {index} refers to an unknown linked section.")
            size = sections[name][1]
            target = f"section={lua_string(name)}"
        else:
            sequence_id = patch["sequence"]
            if type(sequence_id) is not int or sequence_id not in sequences:
                raise ValueError(f"RAM patch {index} refers to an unknown compiled M64 sequence.")
            size = sequences[sequence_id][0]
            target = f"sequence={sequence_id}"
        address = ram_address(patch.get("address"))
        offset = patch.get("offset", 0)
        expected = patch.get("expected")
        if not isinstance(expected, str):
            raise ValueError(f"RAM patch {index} requires the original bytes as a hex string.")
        original = bytes.fromhex(expected)
        count = len(original)
        if (type(offset) is not int or offset < 0 or not 1 <= count <= MAX_RAM_PATCH or offset + count > size):
            raise ValueError(f"RAM patch {index} must cover 1 to {MAX_RAM_PATCH} bytes inside the compiled asset.")
        physical = address & 0x1fffffff
        if physical + count > 0x04000000 or any(physical < end and start < physical + count for start, end in ranges):
            raise ValueError(f"RAM patch {index} exceeds RDRAM or overlaps another selected patch.")
        ranges.append((physical, physical + count))
        total += count
        if total > MAX_RAM_PATCH_TOTAL:
            raise ValueError("The selected RAM patches exceed KernelN64's 64 KiB patch limit.")
        guard = ",".join(map(str, original)).encode("ascii")
        start = len(expected_data) + 1
        expected_data.extend(guard)
        lines.append(f"    {{{target}, address={address}, offset={offset}, count={count},"
                     f" guard_start={start}, guard_end={len(expected_data)}}},")

    lines.extend(("}", "return {includes = includes, patches = patches}"))
    output = staged / "randm64_build"
    module = "\n".join(lines)
    if len(module) > MAX_SOURCE:
        raise ValueError("The generated runtime manifest exceeds KernelN64's Lua source limit.")
    (output / "runtime.lua").write_text(module, encoding="utf-8")
    shutil.copyfile(Path(__file__).with_name("m64_runtime.lua"), output / "m64_runtime.lua")
    if expected_data:
        (output / "expected.bin").write_bytes(expected_data)
    (staged / "entry.lua").write_text(ENTRY, encoding="utf-8")
    # KernelN64 preselects actor.lua in its mod-folder chooser.
    launcher = 'return mod.require("entry.lua")\n'
    (staged / "actor.lua").write_text(launcher, encoding="utf-8")
    files = list(staged.rglob("*"))
    if len(files) + 1 > MAX_ENTRIES or sum(path.stat().st_size for path in files if path.is_file()) > MAX_TOTAL:
        raise ValueError("The finished Lua bundle exceeds KernelN64's folder limits.")


ENTRY = """-- Generated by the Randm64 Lua Folder (RAM) target.
local build = mod.require("randm64_build/sections.lua")
local runtime = mod.require("randm64_build/runtime.lua")
if #runtime.patches > 0 then
    local original = mod.read_bin("randm64_build/expected.bin")
    for index, patch in ipairs(runtime.patches) do
        local expected = original:sub(patch.guard_start, patch.guard_end)
        local actual = table.concat(memory.read_bytes(patch.address, patch.count), ",")
        assert(expected == actual,
            string.format("RAM patch %d expected different bytes at 0x%08x; checked patches were not applied.",
                index, patch.address))
    end
    for _, patch in ipairs(runtime.patches) do
        if patch.section then
            build.patch(patch.section, patch.address, patch.offset, patch.count)
        else
            build.patch_sequence(patch.sequence, patch.address, patch.offset, patch.count)
        end
    end
end
mod.require("randm64_build/m64_runtime.lua")(build, runtime.patches)
for _, include in ipairs(runtime.includes) do mod.require(include) end
local sections, sequences, compared, edited = 0, 0, 0, 0
for _ in pairs(build.sections) do sections = sections + 1 end
for _, sequence in pairs(build.sequences) do
    sequences = sequences + 1
    if sequence.changed ~= nil then compared = compared + 1 end
    if sequence.changed then edited = edited + 1 end
end
print(string.format("Loaded %d linked sections and %d M64 sequences.", sections, sequences))
if compared > 0 then
    print(string.format("%d of %d compared M64 sequences differ from vanilla US.", edited, compared))
end
if #runtime.patches > 0 or #runtime.includes > 0 then
    print(string.format("Applied %d checked RAM patches and ran %d Lua includes.", #runtime.patches, #runtime.includes))
end
return build
"""


def publish_package(staged, destination):
    if destination.is_symlink() or (destination.exists() and not destination.is_dir()):
        raise ValueError("The Lua package destination must be a regular directory.")
    previous = None
    if destination.exists():
        previous = destination.with_name(f".{destination.name}-previous-{uuid.uuid4().hex[:12]}")
        os.rename(destination, previous)
    try:
        os.rename(staged, destination)
    except OSError:
        if previous is not None and not destination.exists():
            os.rename(previous, destination)
        raise
    if previous is not None:
        print(f"Previous Lua output preserved at: {previous.as_posix()}")


def stage(folder, entry, elf, output_root, sequences=None, reference=None, rom=None):
    source = folder.resolve(strict=True) if folder is not None else None
    if source is None:
        output_root.parent.mkdir(parents=True, exist_ok=True)
        staged = Path(tempfile.mkdtemp(prefix=".lua-staging-", dir=output_root.parent))
        try:
            if rom is None:
                sections, compiled_sequences = add_build(elf, staged, sequences, reference)
                stage_runtime(Path("lua"), staged, sections, compiled_sequences)
            else:
                digest, size, portable = write_rom_mixin(reference, rom, staged)
            publish_package(staged, output_root)
            if rom is not None:
                mode = "vanilla and extended" if portable else "exact reference cartridge"
                print(f"ROM mixin: {size} payload bytes ({mode}). Rebuilt cartridge SHA-256: {digest}")
        finally:
            if staged.exists():
                shutil.rmtree(staged)
        return output_root

    entry_path = Path(entry)
    if entry_path.is_absolute() or ".." in entry_path.parts or entry_path.suffix.lower() != ".lua":
        raise ValueError("The Lua entry must be a script inside the mod folder.")
    output_path = output_root.resolve()
    if source == output_path or source in output_path.parents:
        raise ValueError("Choose a Lua folder that does not contain the repository's build/lua directory.")
    output_root.mkdir(parents=True, exist_ok=True)
    label = re.sub(r"[^A-Za-z0-9_-]", "-", source.name)[:40].strip("-") or "mod"
    destination = output_root / f"{label}-{uuid.uuid4().hex[:12]}"
    staged = Path(tempfile.mkdtemp(prefix=".staging-", dir=output_root))
    try:
        snapshot(source, staged)
        if not (staged / entry_path).is_file():
            raise ValueError("The selected Lua entry script is missing from the mod folder.")
        if elf is not None:
            add_build(elf, staged, sequences, reference)
        os.rename(staged, destination)
    finally:
        if staged.exists():
            shutil.rmtree(staged)
    return destination


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path, nargs="?")
    parser.add_argument("entry", nargs="?")
    image = parser.add_mutually_exclusive_group()
    image.add_argument("--elf", type=Path)
    image.add_argument("--rom", type=Path)
    parser.add_argument("--sequences", type=Path)
    parser.add_argument("--reference", type=Path)
    parser.add_argument("--output", type=Path, default=Path("build/lua"))
    args = parser.parse_args()
    if args.rom is not None:
        if args.reference is None or args.folder is not None or args.entry is not None or args.sequences is not None:
            parser.error("--rom requires --reference and a compiled cartridge.")
    elif (args.folder is None) != (args.entry is None) or args.folder is None and args.elf is None:
        parser.error("Provide a linked ELF, a rebuilt ROM and its reference, or both the legacy Lua folder and entry script.")
    try:
        destination = stage(args.folder, args.entry, args.elf, args.output, args.sequences, args.reference, args.rom)
    except (OSError, ValueError) as error:
        parser.exit(1, f"Lua mod: {error}\n")
    print(f"Randm64 Lua folder: {destination.as_posix()}")


if __name__ == "__main__":
    main()
