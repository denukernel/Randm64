using System.IO;

namespace Sm64DecompLevelViewer.Services.Chaos;

internal static class AlienSoundGamesharkPatch
{
    internal static void Apply(string root)
    {
        const string init = "void init_sequence_players(void) {";
        const string loop = "    for (i = 0; i < ARRAY_COUNT(gSequenceChannels); i++) {";
        string path = Path.Combine(root, "src/audio/seqplayer.c");
        if (!File.Exists(path)) throw new InvalidDataException("alien sounds requires the original sequence interpreter");
        string source = File.ReadAllText(path).Replace("\r\n", "\n");
        string original = source;
        if (!source.Contains(init) || !source.Contains(loop) || !source.Contains("#include \"seqplayer.h\""))
            throw new InvalidDataException("alien sounds initialization does not match this audio source");
        if (!source.Contains("#include \"chaos_config.h\""))
            source = source.Replace("#include \"seqplayer.h\"", "#include \"seqplayer.h\"\n#include \"chaos_config.h\"");
        if (!source.Contains("#include <ultra64.h>"))
            source = source.Replace("#include <PR/ultratypes.h>", "#include <PR/ultratypes.h>\n#include <ultra64.h>");
        int previous = source.IndexOf("static u32 *chaos_find_alien_instruction", StringComparison.Ordinal);
        if (previous >= 0)
        {
            int start = source.LastIndexOf("#if defined(CHAOS_AUDIO_DISTORTION_MASK)", previous, StringComparison.Ordinal);
            int end = source.IndexOf(init, previous, StringComparison.Ordinal);
            if (start < 0 || end < 0) throw new InvalidDataException("unrecognized existing alien interpreter patch");
            source = source[..start] + Helper + "\n" + source[end..];
        }
        else source = source.Replace(init, Helper + "\n" + init);
        const string oldGuard = "#if defined(CHAOS_AUDIO_DISTORTION_MASK) && (CHAOS_AUDIO_DISTORTION_MASK & 1)";
        const string guard = "#if defined(CHAOS_AUDIO_DISTORTION_MASK) && (CHAOS_AUDIO_DISTORTION_MASK & 0x3FC01)";
        source = source.Replace(oldGuard + "\n    chaos_install_alien_sound();", guard + "\n    chaos_install_alien_sound();");
        string call = guard + "\n    chaos_install_alien_sound();\n#endif\n\n";
        int index = source.IndexOf(loop, source.IndexOf(init, StringComparison.Ordinal), StringComparison.Ordinal);
        if (index < 0) throw new InvalidDataException("alien sounds initialization loop is missing");
        if (!source.Contains(call)) source = source.Insert(index, call);
        if (source != original)
        {
            if (!File.Exists(path + ".bak")) File.Copy(path, path + ".bak");
            File.WriteAllText(path, source);
        }
    }

    // US retail SHA-1 9bef1128717f958171a4afac3ed78ee2bb4e86ce:
    // ROM 0xD71AC / RAM 0x8031C1AC is 0x00802825 (move a1,a0).
    // A0 is an 8-bit write: DDDD writes DD, making the exact word 0x008028DD.
    internal const string PatternHelper = """
static u32 *chaos_find_alien_instruction(u32 *code, s32 count) {
    u32 *target = NULL;
    s32 i;

    for (i = 0; i + 6 < count; i++) {
        if (code[i] == 0x90440000 && code[i + 1] == 0x288100C1
            && (code[i + 2] & 0xFFFF0000) == 0x14200000
            && (code[i + 3] == 0x00802825 || code[i + 3] == 0x008028DD)
            && code[i + 4] == 0x288100CB
            && (code[i + 5] & 0xFFFF0000) == 0x14200000
            && (code[i + 6] & 0xFFE0FFFF) == 0x24A0FF3F) {
            if (target != NULL) {
                return NULL;
            }
            target = &code[i + 3];
        }
    }
    return target;
}
""";

    internal const string Helper = """
#if defined(CHAOS_AUDIO_DISTORTION_MASK) && (CHAOS_AUDIO_DISTORTION_MASK & 0x3FC01)
#if !defined(TARGET_N64) || (!defined(VERSION_US) && !defined(VERSION_JP))
#error Alien sounds requires the US/JP N64 sequence interpreter
#endif

""" + PatternHelper + "\n" + AlienDistortionVariants.Helper + """

/* 1 = installed; -1 = unsupported compiled interpreter; visible to debuggers. */
s32 gChaosAlienPatchStatus = 0;
static void chaos_install_alien_sound(void) {
    u32 *code = (u32 *) seq_channel_layer_process_script;
    u32 *target;
    u32 size;

    /* Only search this function, with an additional small scan limit. */
    size = (u32) get_instrument - (u32) code;
    if (size == 0 || size > 0x4000) {
        gChaosAlienPatchStatus = -1;
        return;
    }
    target = chaos_find_alien_instruction(code, size < 0x400 ? size / 4 : 256);
    if (target == NULL) {
        gChaosAlienPatchStatus = -1;
        stubbed_printf("Alien sounds: unsupported compiled sequence interpreter\n");
        return;
    }
    if (!chaos_apply_alien_variants(code, size / 4, CHAOS_AUDIO_DISTORTION_MASK)) {
        gChaosAlienPatchStatus = -1;
        stubbed_printf("Alien variants: unsupported compiled sequence interpreter\n");
        return;
    }
    /* Exact original corruption remains independently selectable as mode zero. */
#if CHAOS_AUDIO_DISTORTION_MASK & 1
    *target = 0x008028DD;
#endif
    osWritebackDCache(code, size);
    osInvalICache(code, size);
    gChaosAlienPatchStatus = 1;
}
#endif

""";
}
