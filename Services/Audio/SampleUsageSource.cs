using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Sm64DecompLevelViewer.Services;

internal sealed class SampleUsageScript
{
    public Dictionary<string, int> Labels { get; } = new(StringComparer.Ordinal);
    public List<(string Op, string[] Args)> Lines { get; } = new();

    public SampleUsageScript(string text, string region)
    {
        foreach (string raw in SampleUsageSource.ForRegion(text, region, requireKnown: true).Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.EndsWith(':')) { Labels.Add(line[..^1], Lines.Count); continue; }
            int space = line.IndexOfAny([' ', '\t']);
            string op = space < 0 ? line : line[..space];
            string[] args = space < 0 ? [] : line[(space + 1)..].Split(',').Select(a => a.Trim()).ToArray();
            Lines.Add((op, args));
        }
    }

    public M64UsageTrace.Instruction Read(int pc, string kind, bool large)
    {
        if (pc < 0 || pc >= Lines.Count) throw new InvalidDataException("script address outside source");
        var (name, args) = Lines[pc];
        string prefix = kind == "chan" ? "chan_" : kind == "layer" ? "layer_" : "seq_";
        if (!name.StartsWith(prefix)) throw new InvalidDataException("unexpected script command " + name);
        string op = name[prefix.Length..];
        if (op.EndsWith("_long")) op = op[..^5];
        int[] values = args.Select(a => Labels.TryGetValue(a, out int target) ? target :
            SampleUsageSource.Number(a)).ToArray();
        return new(op, values, pc + 1);
    }
}

internal static class SampleUsageSource
{
    public static int Number(string text)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return int.Parse(text[2..], NumberStyles.HexNumber);
        if (int.TryParse(text, out int number)) return number;
        throw new InvalidDataException("unresolved script expression: " + text);
    }

    public static string StripComments(string source) => Regex.Replace(source,
        @"/\*[\s\S]*?\*/|//[^\r\n]*|""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'",
        m => m.Value.StartsWith('/') ? Regex.Replace(m.Value, @"[^\r\n]", " ") : m.Value);

    // Unknown build switches retain both sides. They cannot justify a negative
    // result about triggers; their references are evidence of possible use only.
    public static string ForRegion(string source, string region, bool retainUnknown = true, bool requireKnown = false)
    {
        source = StripComments(source);
        var output = new System.Text.StringBuilder();
        var stack = new Stack<(bool Parent, bool? Matched)>();
        bool active = true;
        foreach (string line in source.Split('\n'))
        {
            string trimmed = line.Trim();
            var directive = Regex.Match(trimmed, @"^#\s*(if|ifdef|ifndef|elif|else|endif)\b(.*)");
            if (!directive.Success) { if (active) output.AppendLine(line); continue; }
            string op = directive.Groups[1].Value;
            string expression = directive.Groups[2].Value.Trim();
            if (op is "if" or "ifdef" or "ifndef")
            {
                bool? condition = Condition(expression, region);
                if (condition == null && requireKnown) throw new InvalidDataException("unresolved script build condition: " + expression);
                if (op == "ifndef") condition = condition.HasValue ? !condition.Value : null;
                stack.Push((active, condition));
                active = active && (condition == true || retainUnknown && condition == null);
            }
            else if (op == "endif")
            {
                if (stack.Count == 0) throw new InvalidDataException("unbalanced source conditional");
                active = stack.Pop().Parent;
            }
            else
            {
                if (stack.Count == 0) throw new InvalidDataException("unbalanced source alternative");
                var state = stack.Pop();
                bool? condition = op == "else" ? true : Condition(expression, region);
                if (condition == null && requireKnown) throw new InvalidDataException("unresolved script build alternative: " + expression);
                active = state.Parent && (retainUnknown ? state.Matched != true && condition != false : state.Matched == false && condition == true);
                stack.Push((state.Parent, state.Matched == true || condition == true ? true :
                    state.Matched == null || condition == null ? null : false));
            }
        }
        if (stack.Count != 0) throw new InvalidDataException("unterminated source conditional");
        return output.ToString();
    }

    private static bool? Condition(string expression, string region)
    {
        // Source audio scripts use conjunctions/disjunctions of VERSION_* defines.
        expression = Regex.Replace(expression, @"defined\s*\(\s*(\w+)\s*\)|defined\s+(\w+)",
            m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        if (Regex.IsMatch(expression, @"\b(?!VERSION_)([A-Za-z_]\w*)\b")) return null;
        expression = Regex.Replace(expression, @"\bVERSION_(\w+)\b", m =>
            string.Equals(m.Groups[1].Value, region, StringComparison.OrdinalIgnoreCase) ? "1" : "0");
        expression = Regex.Replace(expression, @"\s+", "");
        if (!Regex.IsMatch(expression, @"^[01!()&|]+$")) return null;
        string[] tokens = Regex.Matches(expression, @"&&|\|\||[01!()]").Select(m => m.Value).ToArray();
        if (string.Concat(tokens) != expression) return null;
        int position = 0;
        string Next() => position < tokens.Length ? tokens[position++] : throw new InvalidDataException("incomplete region expression");
        bool Atom()
        {
            string token = Next();
            if (token == "!") return !Atom();
            if (token == "(") { bool value = Or(); if (Next() != ")") throw new InvalidDataException("unbalanced region expression"); return value; }
            if (token is "0" or "1") return token == "1";
            throw new InvalidDataException("unsupported region expression");
        }
        bool And()
        {
            bool value = Atom();
            while (position < tokens.Length && tokens[position] == "&&") { position++; value &= Atom(); }
            return value;
        }
        bool Or()
        {
            bool value = And();
            while (position < tokens.Length && tokens[position] == "||") { position++; value |= And(); }
            return value;
        }
        try { bool value = Or(); return position == tokens.Length ? value : null; }
        catch (InvalidDataException) { return null; }
    }

    public static Dictionary<string, string> FindRequests(string root, string region)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string folder in new[] { "src", "levels", "actors" })
        {
            string directory = Path.Combine(root, folder);
            if (!Directory.Exists(directory)) continue;
            foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Where(p => Path.GetExtension(p) is ".c" or ".h" or ".s" or ".inc"))
            {
                string text = ForRegion(File.ReadAllText(path), region, retainUnknown: false);
                // Exclude definitions, string literals and include names. A token
                // elsewhere is a source request/reference, not runtime observation.
                text = Regex.Replace(text, @"(?m)^\s*#.*$|""(?:\\.|[^""\\])*""", "");
                var calls = new Stack<string>();
                string previous = "";
                foreach (Match token in Regex.Matches(text, @"[A-Za-z_]\w*|[(){};]"))
                {
                    string name = token.Value;
                    if (name == "(") calls.Push(previous);
                    else if (name == ")") { if (calls.Count > 0) calls.Pop(); }
                    else if (name is "{" or "}" or ";") calls.Clear();
                    else if (Regex.IsMatch(name, @"^(?:SOUND|SEQ)_[A-Z0-9_]+$") && calls.Any(c =>
                        Regex.IsMatch(c, @"play.*(?:sound|music)|(?:sound|music).*play|set_background_music", RegexOptions.IgnoreCase)))
                    {
                        result.TryAdd(name, Path.GetRelativePath(root, path).Replace('\\', '/') + ":"
                            + (1 + text[..token.Index].Count(c => c == '\n')) + " / " + name);
                    }
                    previous = name;
                }
            }
        }
        return result;
    }
}
