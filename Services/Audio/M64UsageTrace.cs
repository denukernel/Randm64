using System.IO;

namespace Sm64DecompLevelViewer.Services;

internal sealed record SampleNoteUse(int Bank, int Instrument, int Pitch, string Evidence, bool Certain);

// A bounded, read-only control-flow walker. This is deliberately independent of
// the preview parser: an incomplete preview must never prove a sample unused.
internal sealed class M64UsageTrace
{
    internal sealed record Instruction(string Op, int[] Args, int Next);
    internal readonly record struct Frame(int Address, int Remaining); // -1: call return
    private sealed record State(int Pc, string Kind, int Bank = 0, int Instrument = -1,
        int InstrumentBank = 0, int SequenceTranspose = 0, int ChannelTranspose = 0,
        int LayerTranspose = 0, bool Large = false, int? Value = null, int Portamento = -1,
        int PortamentoMode = 0, int Velocity = 0, bool Certain = true, bool Started = false,
        string Stack = "", string Launches = "", bool ChannelDrums = false);

    public List<SampleNoteUse> Notes { get; } = new();
    public List<string> Problems { get; } = new();
    private readonly Func<int, string, bool, Instruction> _read;
    private readonly string _source;
    private readonly Queue<State> _pending = new();
    private readonly HashSet<State> _entries = new();
    private readonly Dictionary<int, State> _channels = new();
    private readonly Dictionary<State, State> _channelResults = new();
    private int _steps;

    public M64UsageTrace(Func<int, string, bool, Instruction> read, string source)
    {
        _read = read;
        _source = source;
    }

    public void Run(int start = 0, string kind = "seq", bool certain = true, bool large = false, int bank = 0, int instrument = -1)
    {
        _pending.Enqueue(new(start, kind, Bank: bank, Instrument: instrument, InstrumentBank: bank, Certain: certain, Large: large));
        while (_pending.TryDequeue(out var state))
        {
            if (!_entries.Add(state)) continue;
            try { Walk(state); }
            catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException or KeyNotFoundException or OverflowException)
            { Problems.Add(_source + ": " + ex.Message); }
            if (_steps > 200000) { Problems.Add(_source + ": analysis state limit reached"); break; }
        }
        // A parent can change state while a previously launched layer is running.
        // Without a temporal simulation those notes cannot establish positive use.
        if (Problems.Count > 0)
            for (int i = 0; i < Notes.Count; i++) Notes[i] = Notes[i] with { Certain = false };
    }

    private State Walk(State s)
    {
        var seen = new HashSet<State>();
        while (seen.Add(s))
        {
            if (++_steps > 200000) return s;
            var command = _read(s.Pc, s.Kind, s.Large);
            int address = s.Pc;
            s = s with { Pc = command.Next };
            int A(int n = 0) => command.Args[n];
            string op = command.Op;
            switch (op)
            {
                case "end":
                    if (s.Stack.Length == 0) return Flush(s);
                    var ret = Pop(ref s);
                    if (ret.Remaining != -1) throw new InvalidDataException("end inside an unterminated loop");
                    s = s with { Pc = ret.Address }; break;
                case "hang": return Flush(s);
                case "delay": case "delay1": s = Flush(s); break;
                case "jump": s = s with { Pc = A() }; break;
                case "call": s = Push(s, new(s.Pc, -1)) with { Pc = A() }; break;
                case "loop": s = Push(s, new(s.Pc, A() == 0 ? 256 : A())); break;
                case "loopend":
                    var loop = Pop(ref s);
                    if (loop.Remaining <= 0) throw new InvalidDataException("loopend without loop");
                    if (loop.Remaining > 1) s = Push(s, loop with { Remaining = loop.Remaining - 1 }) with { Pc = loop.Address };
                    break;
                case "break": Pop(ref s); break;
                case "beqz": case "bltz": case "bgez":
                    if (s.Value is int value)
                    {
                        bool take = op == "beqz" ? value == 0 : op == "bltz" ? value < 0 : value >= 0;
                        if (take) s = s with { Pc = A() };
                    }
                    else
                    {
                        if (!Problems.Contains(_source + ": runtime-dependent conditional branch"))
                            Problems.Add(_source + ": runtime-dependent conditional branch");
                        _pending.Enqueue(s with { Pc = A(), Certain = false });
                        s = s with { Certain = false };
                    }
                    break;
                case "setval": s = s with { Value = s.Kind == "seq" ? A() : (sbyte)A() }; break;
                case "subtract": s = s with { Value = !s.Value.HasValue ? null : s.Kind == "seq" ? s.Value.Value - A() : (sbyte)(s.Value.Value - A()) }; break;
                case "bitand": s = s with { Value = !s.Value.HasValue ? null : s.Kind == "seq" ? s.Value.Value & A() : (sbyte)(s.Value.Value & A()) }; break;
                case "getvariation": case "subvariation": case "testchdisabled": case "testlayerfinished":
                case "ioreadval": case "ioreadval2": case "ioreadvalsub": case "readseq":
                    s = s with { Value = null }; break;
                case "setvariation": break;
                case "startchannel":
                    if (s.Kind != "seq") throw new InvalidDataException("cross-channel start requires shared channel state");
                    s = Launch(s, A(), A(1)); break;
                case "initchannels": case "disablechannels":
                    for (int channel = 0; channel < 16; channel++)
                        if ((A() & (1 << channel)) != 0)
                        {
                            _channels.Remove(channel);
                            s = RemoveLaunch(s, channel);
                        }
                    break;
                case "disablechannel":
                    throw new InvalidDataException("cross-channel stop requires shared transport timing");
                case "freelayer":
                    if (s.Started) throw new InvalidDataException("layer stop after a yield requires shared transport timing");
                    s = RemoveLaunch(s, A()); break;
                case "setlayer":
                    s = Launch(s, A(), A(1)); break;
                case "setbank":
                    if (s.Started && s.Bank != A()) throw new InvalidDataException("bank changes while layers may be active");
                    s = s with { Bank = A() }; break;
                case "setinstr":
                    if (s.Kind == "layer" && A() >= 127) throw new InvalidDataException("regional layer instrument override requires runtime validation");
                    if (s.Started && s.Instrument != A()) throw new InvalidDataException("instrument changes while layers may be active");
                    s = s with { Instrument = A(), InstrumentBank = s.Bank }; break;
                case "transpose": case "transposerel":
                    if (s.Kind != "layer" && s.Started) throw new InvalidDataException("parent transposition changes while child scripts may be active");
                    int transpose = (sbyte)A();
                    s = s.Kind == "seq" ? s with { SequenceTranspose = (sbyte)((op == "transposerel" ? s.SequenceTranspose : 0) + transpose) }
                        : s.Kind == "chan" ? s with { ChannelTranspose = transpose } : s with { LayerTranspose = A() };
                    break;
                case "largenoteson": case "largenotesoff":
                    bool large = op == "largenoteson";
                    if (s.Started && s.Large != large) throw new InvalidDataException("note format changes while layers may be active");
                    s = s with { Large = large }; break;
                case "portamento":
                    int targetPitch = (A(1) + s.SequenceTranspose + s.ChannelTranspose + s.LayerTranspose) & 255;
                    s = s with { Portamento = targetPitch < 128 ? targetPitch : 0, PortamentoMode = A() & 127 }; break;
                case "disableportamento": s = s with { Portamento = -1, PortamentoMode = 0 }; break;
                case "setshortnotevelocity": s = s with { Velocity = A() }; break;
                case "setshortnotevelocityfromtable":
                    // A nonzero table velocity is possible; preserve uncertainty.
                    s = s with { Velocity = 127, Certain = false }; break;
                case "note0": case "note1": case "note2": case "smallnote0": case "smallnote1": case "smallnote2":
                    int velocity = op.StartsWith("small") ? s.Velocity : A(op == "note2" ? 1 : 2);
                    if (A() < 0 || A() > 63) throw new InvalidDataException("note semitone outside six-bit encoding");
                    int instrument = s.ChannelDrums ? 127 : s.Instrument;
                    int pitch = (A() + s.ChannelTranspose + s.LayerTranspose + (instrument == 127 ? 0 : s.SequenceTranspose)) & 255;
                    if (instrument != 127 && pitch >= 128) break;
                    // The engine selects the melodic sound at the higher endpoint
                    // of a portamento, rather than sampling every crossed range.
                    if (s.PortamentoMode != 0 && instrument != 127)
                    {
                        int originalPitch = pitch;
                        pitch = Math.Max(pitch, s.Portamento);
                        if (s.PortamentoMode == 5) s = s with { Portamento = originalPitch };
                    }
                    pitch &= 255;
                    if (velocity > 0)
                    {
                        if (instrument < 0) throw new InvalidDataException("note without resolved instrument");
                        Notes.Add(new(instrument == 127 ? s.Bank : s.InstrumentBank, instrument, pitch,
                            _source + $" / {s.Kind} at {address:X} / instrument {instrument} / pitch {pitch}", s.Certain));
                    }
                    break;
                case "dyncall": case "dynsetlayer": case "dynsetdyntable": case "writeseq": case "writeseq_nextinstr":
                    throw new InvalidDataException("dynamic or self-modifying command: " + op);
                default:
                    if (!SafeCommands.Contains(op)) throw new InvalidDataException("unsupported command: " + op);
                    break;
            }
        }
        return s;
    }

    private static State Launch(State s, int slot, int address)
    {
        var entries = s.Launches.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(e => !e.StartsWith(slot + "="));
        return s with { Launches = string.Join(';', entries.Append(slot + "=" + address)) + ";" };
    }

    private static State RemoveLaunch(State s, int slot)
    {
        string[] entries = s.Launches.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(e => !e.StartsWith(slot + "=")).ToArray();
        return s with { Launches = entries.Length == 0 ? "" : string.Join(';', entries) + ";" };
    }

    private State Flush(State s)
    {
        foreach (string entry in s.Launches.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int pc = int.Parse(entry.Split('=')[1]);
            if (s.Kind == "seq")
            {
                int channel = int.Parse(entry.Split('=')[0]);
                // sequence_channel_enable restarts the script and frees layers,
                // but retains the channel's bank/program/large-note settings.
                var previous = _channels.GetValueOrDefault(channel) ?? new State(pc, "chan");
                var initial = previous with { Pc = pc, SequenceTranspose = s.SequenceTranspose,
                    Certain = previous.Certain && s.Certain, Stack = "", Launches = "", Started = false };
                if (!_channelResults.TryGetValue(initial, out var final))
                {
                    final = Walk(initial);
                    _channelResults[initial] = final;
                }
                _channels[channel] = final;
            }
            else
                _pending.Enqueue(s with { Pc = pc, Kind = "layer", LayerTranspose = 0,
                    Portamento = -1, PortamentoMode = 0, Velocity = 0, Stack = "", Started = false, Launches = "", ChannelDrums = s.Instrument == 127 });
        }
        return s with { Started = s.Started || s.Launches.Length > 0, Launches = "" };
    }

    private static State Push(State s, Frame f)
    {
        if (s.Stack.Count(c => c == ';') >= 8) throw new InvalidDataException("script stack limit reached");
        return s with { Stack = s.Stack + f.Address + "," + f.Remaining + ";" };
    }

    private static Frame Pop(ref State s)
    {
        if (s.Stack.Length == 0) throw new InvalidDataException("script stack underflow");
        int start = s.Stack.LastIndexOf(';', s.Stack.Length - 2) + 1;
        var parts = s.Stack[start..^1].Split(',');
        var f = new Frame(int.Parse(parts[0]), int.Parse(parts[1]));
        s = s with { Stack = s.Stack[..start] };
        return f;
    }

    private static readonly HashSet<string> SafeCommands = new(("delay delay1 settempo addtempo setvol changevol initchannels disablechannels " +
        "setmutescale mute setmutebhv setshortnotevelocitytable setshortnotedurationtable setnoteallocationpolicy " +
        "reservenotes unreservenotes setvibratodelay setvibratoextentlinear setvibratoratelinear setvolscale " +
        "freqscale setpan setpanmix setenvelope setdecayrelease setvibratoextent setvibratorate setupdatesperframe_unimplemented " +
        "setreverb pitchbend setsustain stereoheadseteffects setdyntable iowriteval iowriteval2 " +
        "disablechannel setnotepriority freelayer setshortnotedefaultplaypercentage somethingon somethingoff " +
        "setshortnoteduration setshortnotedurationfromtable").Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public static M64UsageTrace Binary(byte[] data, string source, string region)
    {
        // US/JP opcodes match seq_decoder.py. Other engines add/reassign commands;
        // until covered, fail closed instead of decoding a different instruction.
        if (region is not ("us" or "jp")) throw new InvalidDataException("binary usage tracing is currently supported for us/jp; regional scripts remain unconfirmed");
        Instruction Read(int pc, string kind, bool large)
        {
            int pos = pc;
            int Byte() => pos < data.Length && pos >= 0 ? data[pos++] : throw new InvalidDataException("truncated sequence");
            int Word() => (Byte() << 8) | Byte();
            int Var() { int a = Byte(); return a < 128 ? a : ((a & 127) << 8) | Byte(); }
            int cmd = Byte();
            if (kind == "layer" && cmd < 0xc0)
            {
                int form = cmd >> 6;
                var a = new List<int> { cmd & 63 };
                if (large) { if (form != 2) a.Add(Var()); a.Add(Byte()); if (form != 1) a.Add(Byte()); }
                else if (form == 0) a.Add(Var());
                return new((large ? "note" : "smallnote") + form, a.ToArray(), pos);
            }
            string? spec = null;
            if (kind == "seq")
            {
                if ((cmd & 0xf0) == 0x90) return new("startchannel", new[] { cmd & 15, Word() }, pos);
                if (cmd < 0x10) return new("testchdisabled", new[] { cmd & 15 }, pos);
                if ((cmd & 0xf0) is 0x50 or 0x70 or 0x80) return new(cmd < 0x70 ? "subvariation" : cmd < 0x80 ? "setvariation" : "getvariation", [], pos);
                Seq.TryGetValue(cmd, out spec);
            }
            else if (kind == "chan")
            {
                if (cmd < 0xc0)
                {
                    string[] ops = { "testlayerfinished", "startchannel", "disablechannel", "iowriteval2", "ioreadval2", "ioreadvalsub", "setnotepriority", "iowriteval", "ioreadval", "setlayer", "freelayer", "dynsetlayer" };
                    var a = new List<int> { cmd & 15 };
                    if ((cmd & 0xf0) is 0x10 or 0x90) a.Add(Word());
                    if ((cmd & 0xf0) is 0x30 or 0x40) a.Add(Byte());
                    return new(ops[cmd >> 4], a.ToArray(), pos);
                }
                Chan.TryGetValue(cmd, out spec);
            }
            else
            {
                if (cmd is >= 0xd0 and <= 0xef) return new(cmd < 0xe0 ? "setshortnotevelocityfromtable" : "setshortnotedurationfromtable", new[] { cmd & 15 }, pos);
                Layer.TryGetValue(cmd, out spec);
            }
            if (spec == null) throw new InvalidDataException($"unsupported {kind} opcode {cmd:X2} at {pc:X}");
            var parts = spec.Split(' ');
            var args = new List<int>();
            foreach (string arg in parts.Skip(1)) args.Add(arg == "w" ? Word() : arg == "v" ? Var() : Byte());
            if (parts[0] == "portamento") args.Add((args[0] & 128) != 0 ? Byte() : Var());
            return new(parts[0], args.ToArray(), pos);
        }
        return new(Read, source);
    }

    private static Dictionary<int, string> Table(string rows) => rows.Split(';').ToDictionary(r => Convert.ToInt32(r.Trim()[..2], 16), r => r.Trim()[3..]);
    private const string Flow = "ff end;fe delay1;fd delay v;fc call w;fb jump w;fa beqz w;f9 bltz w;f8 loop b;f7 loopend;f5 bgez w";
    private static readonly Dictionary<int, string> Seq = Table(Flow + ";f2 reservenotes b;f1 unreservenotes;df transpose b;de transposerel b;dd settempo b;dc addtempo b;db setvol b;da changevol b;d7 initchannels w;d6 disablechannels w;d5 setmutescale b;d4 mute;d3 setmutebhv b;d2 setshortnotevelocitytable w;d1 setshortnotedurationtable w;d0 setnoteallocationpolicy b;cc setval b;c9 bitand b;c8 subtract b");
    private static readonly Dictionary<int, string> Chan = Table(Flow + ";f6 break;f3 hang;f2 reservenotes b;f1 unreservenotes;e4 dyncall;e3 setvibratodelay b;e2 setvibratoextentlinear b b b;e1 setvibratoratelinear b b b;e0 setvolscale b;df setvol b;de freqscale w;dd setpan b;dc setpanmix b;db transpose b;da setenvelope w;d9 setdecayrelease b;d8 setvibratoextent b;d7 setvibratorate b;d6 setupdatesperframe_unimplemented b;d4 setreverb b;d3 pitchbend b;d2 setsustain b;d1 setnoteallocationpolicy b;d0 stereoheadseteffects b;cc setval b;cb readseq w;ca setmutebhv b;c9 bitand b;c8 subtract b;c7 writeseq b w;c6 setbank b;c5 dynsetdyntable;c4 largenoteson;c3 largenotesoff;c2 setdyntable w;c1 setinstr b");
    private static readonly Dictionary<int, string> Layer = Table("ff end;fc call w;fb jump w;f8 loop b;f7 loopend;c0 delay v;c1 setshortnotevelocity b;c2 transpose b;c3 setshortnotedefaultplaypercentage v;c4 somethingon;c5 somethingoff;c6 setinstr b;c7 portamento b b;c8 disableportamento;c9 setshortnoteduration b;ca setpan b");
}
