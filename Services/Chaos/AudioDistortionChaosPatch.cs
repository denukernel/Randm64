using System.IO;

namespace Sm64DecompLevelViewer.Services.Chaos;

internal static class AudioDistortionChaosPatch
{
    internal static void Apply(string root)
    {
        AlienSoundGamesharkPatch.Apply(root);
        const string hook = "            note_set_frequency(note, frequency);";
        const string guard = "#if defined(CHAOS_AUDIO_DISTORTION_MASK) && (CHAOS_AUDIO_DISTORTION_MASK & 0x3BE)";
        const string call = guard + "\n            chaos_distort_note(i, &frequency, &velocity, &pan, &reverbVol);\n#endif\n" + hook;
        const string loop = "    for (i = 0; i < gMaxSimultaneousNotes; i++) {";
        string path = Path.Combine(root, "src/audio/playback.c");
        if (!File.Exists(path)) throw new InvalidDataException("audio distortion requires src/audio/playback.c");
        string source = File.ReadAllText(path).Replace("\r\n", "\n");
        if (!source.Contains(hook) || !source.Contains(loop) || !source.Contains("#include \"playback.h\""))
            throw new InvalidDataException("audio distortion hook does not match this source version");
        string original = source;
        // Upgrade the previously installed approximation in place, including its guards.
        int helper = source.IndexOf("static u32 sChaosAudioTicks = 0;", StringComparison.Ordinal);
        if (helper >= 0)
        {
            int start = source.LastIndexOf("#include \"chaos_config.h\"\n", helper, StringComparison.Ordinal);
            int end = source.IndexOf("\n}\n#endif", helper, StringComparison.Ordinal);
            if (start < 0 || end < 0) throw new InvalidDataException("unrecognized existing audio distortion helper");
            start += "#include \"chaos_config.h\"\n".Length;
            end += "\n}\n#endif".Length;
            source = source[..start] + Helper.TrimEnd() + source[end..];
        }
        else
            source = source.Replace("#include \"playback.h\"", "#include \"playback.h\"\n#include \"chaos_config.h\"\n" + Helper);
        source = source.Replace("#ifdef CHAOS_AUDIO_DISTORTION_MASK\n            chaos_distort_note", guard + "\n            chaos_distort_note")
            .Replace("#ifdef CHAOS_AUDIO_DISTORTION_MASK\n    sChaosAudioTicks++;", guard + "\n    sChaosAudioTicks++;");
        if (!source.Contains(call)) source = source.Replace(hook, call);
        string clock = guard + "\n    sChaosAudioTicks++;\n#endif\n" + loop;
        if (!source.Contains(clock)) source = source.Replace(loop, clock);
        if (source != original)
        {
            if (!File.Exists(path + ".bak")) File.Copy(path, path + ".bak");
            File.WriteAllText(path, source);
        }
    }

    // Mutate local mix inputs only, preserving instrument data, envelopes and voice ownership.
    internal const string Helper = """
#if defined(CHAOS_AUDIO_DISTORTION_MASK) && (CHAOS_AUDIO_DISTORTION_MASK & 0x3BE)
#if defined(VERSION_EU) || defined(VERSION_SH) || defined(VERSION_CN)
#error Audio distortion patches currently require the US or JP audio engine
#endif
static u32 sChaosAudioTicks = 0;
static void chaos_distort_note(s32 voice, f32 *frequency, f32 *velocity, f32 *pan, u8 *reverbVol) {
    u32 ticks = sChaosAudioTicks;
    u32 seed;
    u32 phase;
    f32 wave;
    f32 depth;

    seed = CHAOS_AUDIO_DISTORTION_SEED + (u32) voice * 747796405u;
    seed = seed * 1664525u + 1013904223u;
    phase = (ticks / (2 + ((seed >> 16) & 3)) + voice * 7) & 31;
    wave = (phase < 16 ? (f32) phase : (f32) (31 - phase)) / 15.0f;
    depth = 0.15f + (f32) ((seed >> 8) & 15) / 40.0f;
#if CHAOS_AUDIO_DISTORTION_MASK & 2
    *frequency = (f32) ((s32) (*frequency * 8.0f)) / 8.0f + 0.0625f;
#endif
#if CHAOS_AUDIO_DISTORTION_MASK & 4
    if (((ticks / 4 + seed) & 7) == 0) {
        *velocity = 0.0f;
    } else {
        *velocity *= (f32) (1 + ((seed ^ (ticks / 3)) & 3)) / 4.0f;
    }
#endif
#if CHAOS_AUDIO_DISTORTION_MASK & 8
    *velocity *= 1.0f - depth + depth * wave;
#endif
#if CHAOS_AUDIO_DISTORTION_MASK & 16
    *frequency *= 1.0f - depth + 2.0f * depth * wave;
#endif
#if CHAOS_AUDIO_DISTORTION_MASK & 32
    *pan = (f32) ((seed ^ (ticks / 8 * 1103515245u)) & 127) / 127.0f;
#endif
#if CHAOS_AUDIO_DISTORTION_MASK & 128
    *reverbVol = 80 + ((seed >> 12) & 47);
#endif
#if CHAOS_AUDIO_DISTORTION_MASK & 256
    *frequency *= 0.5f;
    *velocity *= 0.65f;
#endif
#if CHAOS_AUDIO_DISTORTION_MASK & 512
    switch ((seed >> 20) % 3) {
        case 0: *frequency *= 0.5f; break;
        case 2: *frequency *= 2.0f; break;
    }
#endif
    if (*frequency < 0.01f) *frequency = 0.01f;
    if (*frequency > 3.99992f) *frequency = 3.99992f;
}
#endif

""";
}
