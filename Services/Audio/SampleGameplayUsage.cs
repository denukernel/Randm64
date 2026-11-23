using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sm64DecompLevelViewer.Services;

internal sealed record GameplaySampleNote(string Bank, int Instrument, int Pitch, string Evidence, bool Certain);

internal sealed class SampleGameplayUsage
{
    public List<GameplaySampleNote> Notes { get; } = new();
    public Dictionary<string, List<string>> IncompleteBanks { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> GlobalProblems { get; } = new();

    public static SampleGameplayUsage Scan(string root, string region)
    {
        var result = new SampleGameplayUsage();
        try
        {
            var requests = SampleUsageSource.FindRequests(root, region);
            var sequenceSymbols = SequenceSymbols(root);
            using var mappings = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "sound", "sequences.json")),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            foreach (var mapping in mappings.RootElement.EnumerateObject())
            {
                if (mapping.Name == "comment") continue;
                JsonElement value = mapping.Value;
                if (value.ValueKind == JsonValueKind.Object)
                {
                    if (value.TryGetProperty("ifdef", out var conditions) && !conditions.EnumerateArray()
                        .Any(c => c.GetString() == "VERSION_" + region.ToUpperInvariant())) continue;
                    value = value.GetProperty("banks");
                }
                string[] banks = value.EnumerateArray().Select(b => b.GetString() ?? throw new InvalidDataException("unresolved sequence bank")).ToArray();
                if (banks.Length == 0) throw new InvalidDataException("sequence has no banks: " + mapping.Name);
                try
                {
                    string path = FindSequence(root, mapping.Name, region);
                    if (mapping.Name.StartsWith("00_"))
                    {
                        if (Path.GetExtension(path) != ".s") throw new InvalidDataException("sound player requires source dispatch tables for gameplay usage tracing");
                        result.SoundEffects(root, region, path, banks, requests);
                    }
                    else
                    {
                        string? request = null;
                        if (int.TryParse(mapping.Name.Split('_')[0], System.Globalization.NumberStyles.HexNumber, null, out int id)
                            && sequenceSymbols.TryGetValue(id, out string? symbol)) requests.TryGetValue(symbol, out request);
                        string evidence = Path.GetRelativePath(root, path).Replace('\\', '/')
                            + (request == null ? " / no gameplay request established" : " / requested at " + request);
                        M64UsageTrace trace;
                        int start = 0;
                        if (Path.GetExtension(path) == ".s")
                        {
                            var script = new SampleUsageScript(File.ReadAllText(path), region);
                            start = script.Labels["sequence_start"];
                            trace = new(script.Read, evidence);
                        }
                        else trace = M64UsageTrace.Binary(File.ReadAllBytes(path), evidence, region);
                        trace.Run(start, certain: request != null);
                        result.Add(trace, banks);
                    }
                }
                catch (Exception ex) when (Expected(ex)) { result.Incomplete(banks, mapping.Name + ": " + ex.Message); }
            }
        }
        catch (Exception ex) when (Expected(ex)) { result.GlobalProblems.Add(ex.Message); }
        return result;
    }

    private void Add(M64UsageTrace trace, string[] banks)
    {
        foreach (var note in trace.Notes)
        {
            if (note.Bank < 0 || note.Bank >= banks.Length)
            { Incomplete(banks, note.Evidence + " / unresolved bank selection"); continue; }
            Notes.Add(new(banks[note.Bank], note.Instrument, note.Pitch, note.Evidence, note.Certain));
        }
        foreach (string problem in trace.Problems) Incomplete(banks, problem);
    }

    private void Incomplete(IEnumerable<string> banks, string problem)
    {
        foreach (string bank in banks)
        {
            if (!IncompleteBanks.TryGetValue(bank, out var errors)) IncompleteBanks[bank] = errors = new();
            if (!errors.Contains(problem)) errors.Add(problem);
        }
    }

    private static string FindSequence(string root, string name, string region)
    {
        foreach (string folder in new[] { Path.Combine(root, "sound", "sequences", region), Path.Combine(root, "sound", "sequences") })
        {
            string[] paths = new[] { Path.Combine(folder, name + ".m64"), Path.Combine(folder, name + ".s") }.Where(File.Exists).ToArray();
            if (paths.Length > 1) throw new InvalidDataException("ambiguous binary/source sequence inputs");
            if (paths.Length == 1) return paths[0];
        }
        throw new FileNotFoundException("sequence data missing for " + region + ": " + name);
    }

    private void SoundEffects(string root, string region, string path, string[] banks, Dictionary<string, string> requests)
    {
        var script = new SampleUsageScript(File.ReadAllText(path), region);
        var sounds = SoundSymbols(root, region);
        var tables = new Dictionary<int, int>();
        foreach (var line in script.Lines.Where(l => l.Op == "seq_startchannel"))
        {
            int channel = SampleUsageSource.Number(line.Args[0]);
            int start = script.Labels[line.Args[1]];
            for (int i = start; i < Math.Min(start + 32, script.Lines.Count); i++)
            {
                var command = script.Lines[i];
                if (command.Op == "chan_setdyntable") { tables[channel] = script.Labels[command.Args[0]]; break; }
                if (command.Op is "chan_end" or "chan_jump") break;
            }
        }
        if (tables.Count != 10 || Enumerable.Range(0, 10).Any(i => !tables.ContainsKey(i)))
            throw new InvalidDataException("unresolved sound player channel dispatch layout");
        foreach (var table in tables)
        {
            int id = 0;
            for (int i = table.Value; i < script.Lines.Count && script.Lines[i].Op == "sound_ref"; i++, id++)
            {
                string target = script.Lines[i].Args[0];
                var aliases = sounds.Where(s => s.Value.Bank == table.Key && s.Value.Id == id).Select(s => s.Key).ToArray();
                string? request = aliases.Select(a => requests.GetValueOrDefault(a)).FirstOrDefault(r => r != null);
                string evidence = "sound/sequences/" + Path.GetFileName(path) + " / sound bank " + table.Key
                    + $" / id {id:X2} / " + target + (request == null ? " / gameplay trigger unconfirmed" : " / request " + request);
                var trace = new M64UsageTrace(script.Read, evidence);
                // Initial dispatch channels use large notes and instrument zero.
                // The bank is inherited from the previous sound until explicitly set.
                trace.Run(script.Labels[target], "chan", request != null, large: true, bank: -1, instrument: 0);
                Add(trace, banks);
            }
        }
    }

    private static Dictionary<string, (int Bank, int Id)> SoundSymbols(string root, string region)
    {
        string source = SampleUsageSource.ForRegion(File.ReadAllText(Path.Combine(root, "include", "sounds.h")), region);
        var bankIds = Regex.Matches(source, @"(?m)^\s*#define\s+(SOUND_BANK_\w+)\s+(\d+)\s*$")
            .ToDictionary(m => m.Groups[1].Value, m => int.Parse(m.Groups[2].Value));
        var result = new Dictionary<string, (int Bank, int Id)>();
        foreach (Match match in Regex.Matches(source, @"#define\s+(SOUND_\w+)\s+SOUND_ARG_LOAD\(\s*(\w+)\s*,\s*(0x[0-9a-fA-F]+|\d+)\s*,"))
        {
            string bank = match.Groups[2].Value;
            int bankId = bankIds.TryGetValue(bank, out int known) ? known : SampleUsageSource.Number(bank);
            result[match.Groups[1].Value] = (bankId, SampleUsageSource.Number(match.Groups[3].Value));
        }
        if (result.Count == 0) throw new InvalidDataException("no sound id definitions resolved");
        return result;
    }

    private static Dictionary<int, string> SequenceSymbols(string root)
    {
        string source = SampleUsageSource.StripComments(File.ReadAllText(Path.Combine(root, "include", "seq_ids.h")));
        string body = Regex.Match(source, @"enum\s+SeqId\s*\{([\s\S]*?)\}").Groups[1].Value;
        var result = new Dictionary<int, string>();
        int id = 0;
        foreach (string entry in body.Split(','))
        {
            var parts = entry.Trim().Split('=');
            if (!Regex.IsMatch(parts[0].Trim(), @"^SEQ_\w+$")) continue;
            if (parts.Length > 1) id = SampleUsageSource.Number(parts[1]);
            result[id++] = parts[0].Trim();
        }
        return result;
    }

    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException
        or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException;
}
