namespace Sm64DecompLevelViewer.Services.Audio;

internal readonly record struct SequencerNoteEdit(M64Note Source, M64Note Result, bool Add = false);

internal enum SequencerScale { Chromatic, Major, NaturalMinor }

internal readonly record struct SequencerRandomizerSettings(
    int Seed, int PitchRange, int TimingRange, int VelocityRange, int LengthPercent,
    SequencerScale Scale, int Root);

internal static class SequencerNoteEffects
{
    internal const int LastVisibleTick = 60000;
    private const int MaxDuration = 32767;

    internal static IEnumerable<SequencerNoteEdit> Legato(List<M64Note> notes, M64Track track)
    {
        var nextStarts = new Dictionary<(byte Layer, int Tick), int>();
        foreach (var layer in track.Notes.GroupBy(note => note.LayerIndex))
        {
            var starts = layer.Select(note => note.StartTick).Distinct().Order().ToArray();
            for (int i = 0; i < starts.Length - 1; i++)
                nextStarts.Add((layer.Key, starts[i]), starts[i + 1]);
        }

        foreach (var note in notes)
        {
            if (!nextStarts.TryGetValue((note.LayerIndex, note.StartTick), out int next)) continue;
            int duration = Math.Min(MaxDuration, next - note.StartTick);
            if (duration <= note.DurationTicks) continue;
            var result = note.Clone();
            result.DurationTicks = duration;
            result.Gate = 0;
            yield return new(note, result);
        }
    }

    internal static IEnumerable<SequencerNoteEdit> Arpeggiate(List<M64Note> notes, int interval, bool descending)
    {
        foreach (var chord in notes.GroupBy(note => note.StartTick))
        {
            var ordered = (descending ? chord.OrderByDescending(note => note.Pitch) :
                chord.OrderBy(note => note.Pitch)).ToArray();
            if (chord.Key + (long)(ordered.Length - 1) * interval > LastVisibleTick) continue;

            for (int i = 1; i < ordered.Length; i++)
            {
                var note = ordered[i];
                var result = note.Clone();
                result.StartTick += i * interval;
                yield return new(note, result);
            }
        }
    }

    internal static IEnumerable<SequencerNoteEdit> Repeat(List<M64Note> notes, int hits)
    {
        foreach (var note in notes)
        {
            if (note.DurationTicks < hits || note.StartTick + (long)note.DurationTicks * (hits - 1) / hits > LastVisibleTick)
                continue;

            int startOffset = 0;
            for (int i = 0; i < hits; i++)
            {
                int endOffset = (int)((long)note.DurationTicks * (i + 1) / hits);
                var result = note.Clone();
                result.StartTick += startOffset;
                result.DurationTicks = endOffset - startOffset;
                yield return new(note, result, Add: i > 0);
                startOffset = endOffset;
            }
        }
    }

    internal static IEnumerable<SequencerNoteEdit> DoubleOctave(List<M64Note> notes, int offset)
    {
        foreach (var note in notes)
        {
            int pitch = note.Pitch + offset;
            if (note.Instrument == 127 || pitch is < 0 or > 127) continue;
            var result = note.Clone();
            result.Pitch = (byte)pitch;
            yield return new(note, result, Add: true);
        }
    }

    internal static IEnumerable<SequencerNoteEdit> Echo(List<M64Note> notes, int repeats, int interval, int decayPercent)
    {
        foreach (var note in notes)
        {
            double gain = 1 - decayPercent / 100.0;
            for (int i = 1; i <= repeats; i++)
            {
                int velocity = (int)Math.Round(note.Velocity * Math.Pow(gain, i), MidpointRounding.AwayFromZero);
                long start = note.StartTick + (long)i * interval;
                if (velocity == 0 || start > LastVisibleTick) break;
                var result = note.Clone();
                result.StartTick = (int)start;
                result.Velocity = (byte)velocity;
                yield return new(note, result, Add: true);
            }
        }
    }

    internal static IEnumerable<SequencerNoteEdit> Accent(List<M64Note> notes, int beatTicks, bool[] beats, int boost)
    {
        foreach (var note in notes)
        {
            if (note.Velocity is 0 or >= 127 || note.StartTick < 0 || note.StartTick % beatTicks != 0 ||
                !beats[note.StartTick / beatTicks % beats.Length]) continue;
            var result = note.Clone();
            result.Velocity = (byte)Math.Min(127, note.Velocity + boost);
            yield return new(note, result);
        }
    }

    internal static IEnumerable<SequencerNoteEdit> RotatePitches(List<M64Note> notes)
    {
        var melodic = notes.Where(note => note.Instrument != 127).OrderBy(note => note.StartTick).ToArray();
        for (int i = 0; i < melodic.Length; i++)
        {
            var note = melodic[i];
            byte pitch = melodic[(i + melodic.Length - 1) % melodic.Length].Pitch;
            if (pitch == note.Pitch) continue;
            var result = note.Clone();
            result.Pitch = pitch;
            yield return new(note, result);
        }
    }

    internal static List<SequencerNoteEdit> Randomize(List<M64Note> notes, SequencerRandomizerSettings settings)
    {
        var edits = new List<SequencerNoteEdit>();
        var random = new Random(settings.Seed);
        foreach (var note in notes)
        {
            var result = note.Clone();
            if (settings.PitchRange > 0 && note.Instrument != 127)
                result.Pitch = RandomPitch(note.Pitch, settings, random);
            if (settings.TimingRange > 0)
                result.StartTick = (int)Math.Clamp(note.StartTick + (long)Offset(random, settings.TimingRange),
                    0, Math.Max(note.StartTick, LastVisibleTick));
            if (settings.VelocityRange > 0 && note.Velocity > 0)
                result.Velocity = (byte)Math.Clamp(note.Velocity + Offset(random, settings.VelocityRange), 1, 127);
            if (settings.LengthPercent > 0)
                result.DurationTicks = (int)Math.Clamp(Math.Round(note.DurationTicks *
                    (1 + Offset(random, settings.LengthPercent) / 100.0), MidpointRounding.AwayFromZero), 1, MaxDuration);
            result.DurationTicks = Math.Min(result.DurationTicks, int.MaxValue - result.StartTick);

            if (result.StartTick != note.StartTick || result.DurationTicks != note.DurationTicks ||
                result.Pitch != note.Pitch || result.Velocity != note.Velocity)
                edits.Add(new(note, result));
        }
        return edits;
    }

    private static int Offset(Random random, int range) => random.Next(-range, range + 1);

    private static byte RandomPitch(byte pitch, SequencerRandomizerSettings settings, Random random)
    {
        int lowest = Math.Max(0, pitch - settings.PitchRange);
        int highest = Math.Min(127, pitch + settings.PitchRange);
        var candidates = new List<int>();
        for (int candidate = lowest; candidate <= highest; candidate++)
        {
            int degree = (candidate - settings.Root + 12) % 12;
            bool inScale = settings.Scale switch
            {
                SequencerScale.Major => degree is 0 or 2 or 4 or 5 or 7 or 9 or 11,
                SequencerScale.NaturalMinor => degree is 0 or 2 or 3 or 5 or 7 or 8 or 10,
                _ => true,
            };
            if (inScale) candidates.Add(candidate);
        }
        return candidates.Count == 0 ? pitch : (byte)candidates[random.Next(candidates.Count)];
    }
}
