using System.IO;
using Sm64DecompLevelViewer.Services.Audio;

namespace Sm64DecompLevelViewer.Services.Chaos;

// Encode an additive edit through the same layer and channel planner as the editor.
internal static class HarmonyBuilder
{
    // Each retry encodes and may decode the entire sequence.
    private const int MaxPartialEncodeAttempts = 64;

    internal static byte[] ApplyPartial(byte[] source, string region, double intensity, Random random, M64MutationSettings settings, int[] offsets, List<string> diagnostics, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string identity = Path.Combine(region, "preview.m64");
        var parser = new M64SequenceParser();
        var tracks = parser.LoadM64(identity, source, strict: true);
        var candidates = new List<(M64Track Track, M64Note Note)>();
        foreach (var track in tracks.Where(t => settings.Channels.Contains(t.ChannelIndex)))
        {
            int outsidePitchLimit = 0;
            foreach (var note in track.Notes)
            {
                token.ThrowIfCancellationRequested();
                if (settings.ProtectPercussion && (track.Instrument == 127 || note.Instrument == 127)) continue;
                foreach (int offset in offsets)
                {
                    if (random.NextDouble() >= intensity / 100) continue;
                    int pitch = note.Pitch + offset;
                    if (pitch < 0 || pitch > 127 || settings.MaxPitchDisplacement is < 3)
                    {
                        outsidePitchLimit++;
                        continue;
                    }
                    var copy = note.Clone();
                    copy.Pitch = (byte)pitch;
                    candidates.Add((track, copy));
                }
            }
            if (outsidePitchLimit > 0)
                diagnostics.Add($"harmony skipped: channel {track.ChannelIndex}, {outsidePitchLimit} note(s) (pitch limit)");
        }
        var groups = candidates.GroupBy(c => c.Track).ToArray();
        if (parser.LoadWarnings.Count != 0 || tracks.Count == 0 || M64CommandScanner.Scan(source, region).Any(v => v.Kind == M64ValueKind.Pitch && (!v.Large || v.Shared)))
        {
            foreach (var group in groups)
                diagnostics.Add($"harmony skipped: channel {group.Key.ChannelIndex}, {group.Count()} note(s) (unsupported script)");
            if (tracks.Count == 0 || parser.LoadWarnings.Count != 0)
                diagnostics.Add("harmony skipped: sequence could not be parsed completely; note counts are unavailable");
            return source;
        }

        byte[] output = source;
        bool TryEncode(out byte[] encoded)
        {
            encoded = source;
            var result = parser.EncodeM64(tracks, out byte[]? bytes, allowInheritedLarge: true);
            token.ThrowIfCancellationRequested();
            if (!result.Success || bytes == null) return false;
            if (!NotesRoundTrip(identity, bytes, tracks, token)) return false;
            encoded = bytes;
            return true;
        }
        void AddGroup(M64Track track, M64Note[] notes, int start, int count, ref int attemptsLeft, ref int untriedNotes)
        {
            token.ThrowIfCancellationRequested();
            if (attemptsLeft == 0)
            {
                untriedNotes += count;
                return;
            }
            attemptsLeft--;
            int originalCount = track.Notes.Count;
            track.Notes.AddRange(notes.AsSpan(start, count));
            if (TryEncode(out var all)) { output = all; return; }
            track.Notes.RemoveRange(originalCount, count);
            if (count == 1)
            {
                var note = notes[start];
                diagnostics.Add($"harmony skipped: channel {track.ChannelIndex}, tick {note.StartTick}, pitch {note.Pitch} (no safe layer or encoding)");
                return;
            }
            int left = count / 2;
            AddGroup(track, notes, start, left, ref attemptsLeft, ref untriedNotes);
            AddGroup(track, notes, start + left, count - left, ref attemptsLeft, ref untriedNotes);
        }
        int remainingBudget = MaxPartialEncodeAttempts;
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            var notes = group.Select(c => c.Note).ToArray();
            // Reserve retries for later channels so one difficult channel cannot use them all.
            int budget = remainingBudget / (groups.Length - i);
            int attemptsLeft = budget;
            int untriedNotes = 0;
            AddGroup(group.Key, notes, 0, notes.Length, ref attemptsLeft, ref untriedNotes);
            remainingBudget -= budget - attemptsLeft;
            if (untriedNotes > 0)
                diagnostics.Add($"harmony skipped: channel {group.Key.ChannelIndex}, {untriedNotes} note(s) (partial encoding retry limit)");
        }
        return output;
    }
    internal static byte[] Apply(byte[] source, string region, double intensity, Random random, M64MutationSettings settings, int[] offsets)
        => Apply(source, region, intensity, random, settings, offsets, CancellationToken.None);

    internal static byte[] Apply(byte[] source, string region, double intensity, Random random, M64MutationSettings settings, int[] offsets, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (settings.MaxPitchDisplacement is < 3)
            throw new InvalidDataException("Minor third harmony needs a pitch displacement limit of at least 3 semitones.");
        var values = M64CommandScanner.Scan(source, region);
        if (values.Any(v => v.Kind == M64ValueKind.Pitch && (!v.Large || v.Shared)))
            throw new InvalidDataException("Cannot safely add harmony to short-note or ambiguously shared scripts.");
        string identity = Path.Combine(region, "preview.m64");
        var parser = new M64SequenceParser();
        var tracks = parser.LoadM64(identity, source, strict: true);
        if (parser.LoadWarnings.Count != 0)
            throw new InvalidDataException("Cannot safely add harmony: " + parser.LoadWarnings[0]);
        if (tracks.Count == 0)
            throw new InvalidDataException("Cannot safely add harmony: no playable channels were parsed.");

        int added = 0;
        foreach (var track in tracks.Where(t => settings.Channels.Contains(t.ChannelIndex)))
        {
            foreach (var note in track.Notes.ToArray())
            {
                token.ThrowIfCancellationRequested();
                if (settings.ProtectPercussion && (track.Instrument == 127 || note.Instrument == 127)) continue;
                foreach (int offset in offsets)
                {
                    if (random.NextDouble() >= intensity / 100) continue;
                    int pitch = note.Pitch + offset;
                    if (pitch < 0 || pitch > 127)
                        throw new InvalidDataException($"Cannot add a {offset:+0;-0} harmony outside pitches 0–127; the sequence was left unchanged.");
                    var copy = note.Clone();
                    copy.Pitch = (byte)pitch;
                    track.Notes.Add(copy);
                    added++;
                }
            }
        }
        if (added == 0) return source;
        var result = parser.EncodeM64(tracks, out byte[]? encoded, allowInheritedLarge: true);
        token.ThrowIfCancellationRequested();
        if (!result.Success || encoded == null)
            throw new InvalidDataException("Cannot safely add harmony: " + result.Error);

        if (!NotesRoundTrip(identity, encoded, tracks, token))
            throw new InvalidDataException("Cannot safely add harmony: encoded notes did not round-trip correctly.");
        return encoded;
    }

    // Overflow channels may legitimately change note ownership.
    private static bool NotesRoundTrip(string identity, byte[] encoded, List<M64Track> tracks, CancellationToken token)
    {
        var check = new M64SequenceParser();
        var decoded = check.LoadM64(identity, encoded, strict: true);
        token.ThrowIfCancellationRequested();
        static (int, int, byte, byte, byte, byte) Key(M64Note n) =>
            (n.StartTick, n.DurationTicks, n.Pitch, n.Velocity, n.Instrument, n.Gate);
        return check.LoadWarnings.Count == 0 && tracks.SelectMany(t => t.Notes).Select(Key).Order()
            .SequenceEqual(decoded.SelectMany(t => t.Notes).Select(Key).Order());
    }
}
