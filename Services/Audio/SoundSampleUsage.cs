using System.IO;
using System.Text.Json;

namespace Sm64DecompLevelViewer.Services;

public sealed record SoundSampleUsage(string Label, string Details, string Color);

// A bank reference alone is never evidence that a note selects this sample.
public sealed class SoundSampleUsageIndex
{
    private readonly Dictionary<string, List<string>> _references = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _errors = new();
    private readonly string _samplesRoot;
    private readonly string _region;
    private readonly Dictionary<string, JsonElement> _banks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _used = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _possible = new(StringComparer.OrdinalIgnoreCase);
    private SampleGameplayUsage _gameplay = new();

    private SoundSampleUsageIndex(string root, string region)
    {
        _samplesRoot = Path.GetFullPath(Path.Combine(root, "sound", "samples"));
        _region = region;
    }

    public static SoundSampleUsageIndex Load(string root, string region)
    {
        if (region is not ("us" or "jp" or "eu" or "sh" or "cn"))
            throw new ArgumentException("Unsupported sound bank region", nameof(region));
        var index = new SoundSampleUsageIndex(root, region);
        try
        {
            string[] banks = Directory.GetFiles(Path.Combine(root, "sound", "sound_banks"), "*.json");
            if (banks.Length == 0) index._errors.Add("no sound bank json files found");
            foreach (string bank in banks.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(bank), new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip
                    });
                    JsonElement resolved = Resolve(document.RootElement, "VERSION_" + region.ToUpperInvariant());
                    index._banks[Path.GetFileNameWithoutExtension(bank)] = resolved;
                    string sampleBank = resolved.GetProperty("sample_bank").GetString()
                        ?? throw new InvalidDataException("missing sample bank");
                    if (string.IsNullOrWhiteSpace(sampleBank)) throw new InvalidDataException("empty sample bank");
                    var instruments = resolved.GetProperty("instruments");
                    foreach (var instrument in instruments.EnumerateObject())
                    {
                        string source = Path.GetFileName(bank) + " / " + instrument.Name;
                        if (instrument.Value.ValueKind == JsonValueKind.Array)
                        {
                            int drum = 0;
                            foreach (var entry in instrument.Value.EnumerateArray())
                                index.AddInstrument(entry, sampleBank, source + "[" + drum++ + "]");
                        }
                        else index.AddInstrument(instrument.Value, sampleBank, source);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                    or InvalidOperationException or KeyNotFoundException or ArgumentException)
                {
                    index._errors.Add(Path.GetFileName(bank) + ": " + ex.Message);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            index._errors.Add(ex.Message);
        }
        index._gameplay = SampleGameplayUsage.Scan(root, region);
        foreach (var note in index._gameplay.Notes)
        {
            try
            {
                string? key = index.SampleForNote(note);
                if (key == null) continue;
                var target = note.Certain ? index._used : index._possible;
                if (!target.TryGetValue(key, out var evidence)) target[key] = evidence = new();
                if (evidence.Count < 12 && !evidence.Contains(note.Evidence)) evidence.Add(note.Evidence);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or KeyNotFoundException or ArgumentException)
            {
                if (!index._gameplay.IncompleteBanks.TryGetValue(note.Bank, out var errors))
                    index._gameplay.IncompleteBanks[note.Bank] = errors = new();
                if (errors.Count < 20) errors.Add(note.Evidence + ": " + ex.Message);
            }
        }
        return index;
    }

    public SoundSampleUsage Describe(string samplePath)
    {
        // Match the complete sample-bank-relative name, never just a basename.
        string relative = Path.GetRelativePath(_samplesRoot, Path.GetFullPath(samplePath));
        string key = Path.ChangeExtension(relative, null)!.Replace('\\', '/');
        _references.TryGetValue(key, out var references);
        string banks = references == null ? "no bank references" : "bank references:\n" + string.Join("\n", references.Distinct());
        string basis = $"region: {_region}\n";
        if (_used.TryGetValue(key, out var uses))
            return new("used (game script trace)", basis + "notes selecting this sample:\n" + string.Join("\n", uses)
                + "\n\n" + banks + "\n\nsource analysis, not a recorded playthrough. the listed game source requests the sequence or sound, and traced notes select this sample.", "#8ED49A");
        var problems = _errors.Concat(_gameplay.GlobalProblems).ToList();
        if (references != null)
            foreach (string bank in references.Select(r => r[..r.IndexOf(".json", StringComparison.Ordinal)]).Distinct())
                if (_gameplay.IncompleteBanks.TryGetValue(bank, out var errors)) problems.AddRange(errors);
        if (_possible.TryGetValue(key, out var possible))
            return new("unconfirmed", basis + "possible note paths:\n" + string.Join("\n", possible)
                + "\n\nthese paths have an unresolved gameplay trigger, runtime branch or dynamic script state. this sample is not classified as unused."
                + "\n\n" + banks + (problems.Count > 0 ? "\n\nanalysis gaps:\n" + string.Join("\n", problems.Distinct().Take(8)) : ""), "#DCDCAA");
        if (problems.Count > 0)
            return new("unconfirmed", basis + "usage analysis incomplete:\n" + string.Join("\n", problems.Distinct().Take(8))
                + "\n\n" + banks + "\n\nunused status cannot be established.", "#DCDCAA");
        return new("unused (no game note path)", basis + (references == null
            ? "no sound bank references this sample."
            : "no traced sequence or sound effect note selects this sample, including possible sound effect dispatch entries. bank membership alone does not count as use.")
            + "\n\n" + banks + "\n\nthis conclusion applies to the selected region and the standard audio scripts in this project. it does not establish the historical reason the sample remains.", "#CE9178");
    }

    private string? SampleForNote(GameplaySampleNote note)
    {
        if (note.Instrument >= 128) return null; // generated waveform, not an AIFF
        var root = _banks[note.Bank];
        var instruments = root.GetProperty("instruments");
        JsonElement instrument;
        if (note.Instrument == 127)
        {
            var drums = instruments.GetProperty("percussion");
            if (drums.GetArrayLength() == 0) return null;
            instrument = drums[Math.Min(note.Pitch, drums.GetArrayLength() - 1)];
        }
        else
        {
            var names = root.GetProperty("instrument_list").EnumerateArray().Where(n =>
                n.ValueKind != JsonValueKind.String || !instruments.TryGetProperty(n.GetString()!, out var value)
                || !value.TryGetProperty("ifdef", out var conditions) || conditions.EnumerateArray()
                    .Any(c => c.GetString() == "VERSION_" + _region.ToUpperInvariant())).ToArray();
            if (names.Length == 0) return null;
            int id = Math.Min(note.Instrument, names.Length - 1);
            // US/JP get_instrument walks backwards through null program slots.
            while (id >= 0 && names[id].ValueKind == JsonValueKind.Null) id--;
            if (id < 0) return null;
            instrument = instruments.GetProperty(names[id].GetString()!);
        }
        if (instrument.ValueKind == JsonValueKind.Null) return null;
        int low = instrument.TryGetProperty("normal_range_lo", out var lo) ? lo.GetInt32() : 0;
        int high = instrument.TryGetProperty("normal_range_hi", out var hi) ? hi.GetInt32() : 127;
        string range = note.Instrument != 127 && note.Pitch < low ? "sound_lo" :
            note.Instrument != 127 && note.Pitch > high ? "sound_hi" : "sound";
        var sound = instrument.GetProperty(range);
        string? sample = sound.ValueKind == JsonValueKind.String ? sound.GetString() : sound.GetProperty("sample").GetString();
        if (string.IsNullOrEmpty(sample)) throw new InvalidDataException("note has unresolved sample assignment");
        return (root.GetProperty("sample_bank").GetString() + "/" + sample).Replace('\\', '/');
    }

    private void AddInstrument(JsonElement instrument, string sampleBank, string source)
    {
        if (instrument.ValueKind == JsonValueKind.Null) return;
        // assemble_sound.py's apply_version_diffs removes ifdef-only instruments.
        if (instrument.ValueKind == JsonValueKind.Object && instrument.TryGetProperty("ifdef", out var conditions)
            && !conditions.EnumerateArray().Any(c => c.GetString() == "VERSION_" + _region.ToUpperInvariant())) return;
        if (!instrument.TryGetProperty("sound", out _))
            throw new InvalidDataException("instrument has no sound assignment");
        foreach (string range in new[] { "sound_lo", "sound", "sound_hi" })
        {
            if (!instrument.TryGetProperty(range, out var sound) || sound.ValueKind == JsonValueKind.Null) continue;
            string? sample = sound.ValueKind == JsonValueKind.String ? sound.GetString() : sound.GetProperty("sample").GetString();
            if (string.IsNullOrWhiteSpace(sample)) throw new InvalidDataException("empty sample reference");
            string key = (sampleBank + "/" + sample).Replace('\\', '/');
            if (!_references.TryGetValue(key, out var references)) _references[key] = references = new();
            references.Add(source + " / " + range);
        }
    }

    private static JsonElement Resolve(JsonElement value, string define)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) Write(value, define, writer);
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void Write(JsonElement value, string define, Utf8JsonWriter writer)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("ifdef", out var conditions)
            && value.TryGetProperty("then", out _) && value.TryGetProperty("else", out _))
        {
            // assemble_sound.py selects then if any supplied define matches.
            bool matches = conditions.EnumerateArray().Any(c => c.GetString() == define);
            Write(value.GetProperty(matches ? "then" : "else"), define, writer);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                Write(property.Value, define, writer);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray()) Write(item, define, writer);
            writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }
}
