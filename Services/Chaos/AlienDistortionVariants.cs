namespace Sm64DecompLevelViewer.Services.Chaos;

internal static class AlienDistortionVariants
{
    // These operate on decoded values inside the original MIPS script interpreter.
    // They never redirect script pointers, branches, or memory stores.
    internal const string Helper = """
static s32 chaos_is_gate_load(u32 *code, s32 count, s32 i) {
    u32 load;
    if (i < 0 || i + 2 >= count) return FALSE;
    load = code[i] & 0xFFE0FFFF;
    return (load == 0x92000002 || load == 0x92000003)
        && (code[i + 1] & 0xFFE0FFFF) == 0xA600003C
        && (code[i + 2] & 0xFC00FFFF) == 0x00000019;
}

static s32 chaos_variant_word(u32 *code, s32 count, s32 i, s32 mode, u32 *result) {
    u32 word = code[i];
    u32 field = word & 0xFFE0FFFF;
    u32 rs = (word >> 21) & 31;
    u32 rt = (word >> 16) & 31;
    u32 next;
    s32 j;

    *result = word;
    switch (mode) {
        case 0: /* Fold the decoded note into a 32-note range. */
            if (word != 0x00A91823 && word != 0x30A3001F) return FALSE;
            *result = 0x30A3001F;
            return TRUE;
        case 1: /* Read the portamento target byte as the note gate. */
            if (!chaos_is_gate_load(code, count, i)) return FALSE;
            *result = (word & 0xFFFF0000) | 3;
            return TRUE;
        case 2: /* Multiply velocity by the command register rather than itself. */
            if (i + 2 >= count || (word & 0xFC00FFFF) != 0x19) return FALSE;
            next = code[i + 1];
            if (next != 0x00A91823 && next != 0x30A3001F) return FALSE;
            if (rt != rs && rt != 5) return FALSE;
            if ((code[i + 2] & 0xFFFF07FF) != 0x12) return FALSE;
            *result = (word & 0xFFE0FFFF) | (5 << 16);
            return TRUE;
        case 3: /* Read the note delay as layer transposition. */
            if (field != 0x8600001E && field != 0x8600003C) return FALSE;
            for (j = i - 3; j < i; j++) {
                if (j < 0) continue;
                next = code[j] & 0xFFE0FFFF;
                if (next == 0x85A0001A || next == 0x85A00018) {
                    *result = (word & 0xFFFF0000) | 0x3C;
                    return TRUE;
                }
            }
            return FALSE;
        case 4: /* Read the instrument selector as channel transposition. */
            if (field != 0x85A0001A && field != 0x85A00018) return FALSE;
            for (j = i + 1; j <= i + 3 && j < count; j++) {
                next = code[j] & 0xFFE0FFFF;
                if (next == 0x8600001E || next == 0x8600003C) {
                    *result = (word & 0xFFFF0000) | 0x18;
                    return TRUE;
                }
            }
            return FALSE;
        case 5: /* Crosswire command bits into the portamento target (0..63). */
            if (field != 0x92000003 && field != 0x30A0003F) return FALSE;
            if (chaos_is_gate_load(code, count, i)) return FALSE;
            *result = 0x30A0003F | (rt << 16);
            return TRUE;
        case 6: /* Collapse low sample selection into the normal sample range. */
            if (field != 0x90600001 && field != 0x34000000) return FALSE;
            for (j = i + 1; j <= i + 2 && j < count; j++) {
                if (code[j] == (0x0040082A | (rt << 16))) {
                    *result = 0x34000000 | (rt << 16);
                    return TRUE;
                }
            }
            return FALSE;
        case 7: /* Square the gate byte instead of multiplying it by delay. */
            if (i < 2 || !chaos_is_gate_load(code, count, i - 2)) return FALSE;
            if (rs != ((code[i - 2] >> 16) & 31) || (rt != 4 && rt != rs)) return FALSE;
            *result = (word & 0xFFE0FFFF) | (rs << 16);
            return TRUE;
    }
    return FALSE;
}

static s32 chaos_apply_alien_variants(u32 *code, s32 count, u32 mask) {
    static const s32 expected[8] = { 2, 1, 1, 3, 3, 2, 2, 1 };
    s32 positions[16];
    u32 values[16];
    s32 planned = 0;
    s32 found;
    s32 i, mode, j;
    u32 value;

    /* Validate every selected operation before changing any instruction. */
    for (mode = 0; mode < 8; mode++) {
        if (!(mask & (1 << (10 + mode)))) continue;
        found = 0;
        for (i = 0; i < count; i++) {
            if (!chaos_variant_word(code, count, i, mode, &value)) continue;
            if (planned >= 16) return FALSE;
            for (j = 0; j < planned; j++) {
                if (positions[j] == i) return FALSE;
            }
            positions[planned] = i;
            values[planned++] = value;
            found++;
        }
        if (found != expected[mode]) return FALSE;
    }
    for (i = 0; i < planned; i++) code[positions[i]] = values[i];
    return TRUE;
}
""";
}
