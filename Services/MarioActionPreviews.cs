using System.IO;
using System.Text.RegularExpressions;

namespace Sm64DecompLevelViewer.Services;

// Connected, in-place pose previews. The source actions also drive physics, inputs, facial
// expressions and sounds, which are outside this animation viewer.
public static class MarioActionPreviews
{
    private sealed record Phase(string Name, int Repeat = 1, int TrimEnd = 0, int? Limit = null, bool LoopFromHere = false);

    public static List<MarioAnimation> Build(string projectRoot, IReadOnlyList<MarioAnimation> clips)
    {
        var result = new List<MarioAnimation>();
        string idsPath = Path.Combine(projectRoot, "include", "mario_animation_ids.h");
        if (!File.Exists(idsPath)) return result;
        var ids = Regex.Matches(File.ReadAllText(idsPath), @"/\*\s*0x([\da-fA-F]+)\s*\*/\s*MARIO_ANIM_(\w+)")
            .ToDictionary(m => m.Groups[2].Value, m => Convert.ToInt32(m.Groups[1].Value, 16));
        var byId = clips.GroupBy(c => c.AnimationId).ToDictionary(g => g.Key, g => g.First());
        var parser = new AnimationParser();
        var loaded = new HashSet<MarioAnimation>();

        void Add(string name, bool loopLastPhase, params Phase[] phases)
        {
            var segments = new List<MarioAnimationSegment>();
            int length = 0, loopStart = 0;
            int? explicitLoopStart = null;
            foreach (var phase in phases)
            {
                // A modified decomp may omit clips. Never connect across a missing phase.
                if (!ids.TryGetValue(phase.Name, out int id) || !byId.TryGetValue(id, out var clip)) return;
                if (loaded.Add(clip)) parser.LoadAnimationData(clip);
                if (phase.LoopFromHere) explicitLoopStart = length;
                int start = Math.Clamp(clip.StartFrame, 0, clip.FrameCount - 1);
                int count = Math.Max(1, clip.FrameCount - start - phase.TrimEnd);
                // Timer-driven actions can outlive their clip, which then holds or loops
                // according to the original header flags until the action timer expires.
                if (phase.Limit.HasValue) count = phase.Limit.Value;
                int direction = (clip.Flags & 2) != 0 ? -1 : 1;
                int first = direction > 0 ? start : clip.FrameCount - 1;
                for (int repeat = 0; repeat < phase.Repeat; repeat++)
                {
                    int repeatedFirst = repeat == 0 ? first : direction > 0 ? Math.Max(start, clip.LoopStart) : first;
                    int repeatedCount = repeat == 0 ? count : Math.Max(1, count - Math.Abs(repeatedFirst - first));
                    segments.Add(new(clip, length, repeatedFirst, repeatedCount, direction, phase.Limit.HasValue));
                    loopStart = length + (direction > 0 ? Math.Clamp(clip.LoopStart - repeatedFirst, 0, repeatedCount - 1) : 0);
                    length = checked(length + repeatedCount);
                }
            }
            if (segments.Count == 0) return;
            result.Add(new MarioAnimation
            {
                Name = name, Symbol = "action:" + name, FrameCount = length,
                LoopStart = explicitLoopStart ?? (loopLastPhase ? loopStart : 0), Flags = 1, Segments = segments
            });
        }

        Phase[] heads = [new("IDLE_HEAD_LEFT"), new("IDLE_HEAD_RIGHT"), new("IDLE_HEAD_CENTER")];
        Phase[] recoveryHeads = [new("IDLE_HEAD_LEFT", LoopFromHere: true), new("IDLE_HEAD_RIGHT"), new("IDLE_HEAD_CENTER")];
        Phase[] sleep = [new("START_SLEEP_IDLE"), new("START_SLEEP_SCRATCH"), new("START_SLEEP_YAWN"),
            new("START_SLEEP_SITTING"), new("SLEEP_IDLE", Repeat: 46), new("SLEEP_START_LYING"), new("SLEEP_LYING")];
        // mario_actions_stationary.c: act_idle advances three head phases ten times,
        // then act_start_sleeping / act_sleeping advance into the lying sleep loop.
        Add("Idle and falling asleep", true, Enumerable.Range(0, 10).SelectMany(_ => heads).Concat(sleep).ToArray());
        Add("Idle head cycle", false, heads);
        Add("Fall asleep", true, sleep);
        // is_anim_past_end transitions at loopEnd - 2 in the crouch/crawl/shiver actions.
        Add("Crouch", true, new("START_CROUCHING", TrimEnd: 1), new("CROUCHING"));
        Add("Crawl", true, new("START_CROUCHING", TrimEnd: 1), new("START_CRAWLING", TrimEnd: 1), new("CRAWLING"));
        Add("Stop crawling", true, new("STOP_CRAWLING", TrimEnd: 1), new("CROUCHING"));
        Add("Stand up", false, new[] { new Phase("STOP_CROUCHING", TrimEnd: 1) }.Concat(recoveryHeads).ToArray());
        Add("Shiver", true, new("SHIVERING_WARMING_HAND", TrimEnd: 1), new("SHIVERING"));
        Add("Stop shivering", false, new[] { new Phase("SHIVERING_RETURN_TO_IDLE", TrimEnd: 1) }.Concat(recoveryHeads).ToArray());
        Add("Wake from sitting sleep", false, new[] { new Phase("WAKE_FROM_SLEEP", Limit: 20) }.Concat(recoveryHeads).ToArray());
        Add("Wake from lying sleep", false, new[] { new Phase("WAKE_FROM_LYING", Limit: 20) }.Concat(recoveryHeads).ToArray());
        // mario_actions_object.c: demonstrate B presses at the first frame of each
        // fast recovery window, then return to idle after the ground kick.
        Add("Punch, punch, kick", false, new[] { new Phase("FIRST_PUNCH", TrimEnd: 1),
            new("FIRST_PUNCH_FAST", Limit: 1), new("SECOND_PUNCH", TrimEnd: 1),
            new("SECOND_PUNCH_FAST", Limit: 1), new("GROUND_KICK") }.Concat(recoveryHeads).ToArray());
        Add("Punch and recover", false, new[] { new Phase("FIRST_PUNCH", TrimEnd: 1), new("FIRST_PUNCH_FAST") }
            .Concat(recoveryHeads).ToArray());
        // mario_actions_moving.c switches START_TIPTOE after passing frame 23.
        Add("Tiptoe", true, new("START_TIPTOE", Limit: 24), new("TIPTOE"));
        Add("Walk", true, new Phase("WALKING"));
        Add("Run", true, new Phase("RUNNING"));
        // mario_actions_airborne.c selects these airborne clips; the matching
        // landing-stop actions in mario_actions_stationary.c recover to idle
        // or crouching. Air time in the game depends on velocity and collision.
        // These in-place previews show one complete pass of each airborne clip.
        Add("Single jump", false, new[] { new Phase("SINGLE_JUMP"), new("LAND_FROM_SINGLE_JUMP") }
            .Concat(recoveryHeads).ToArray());
        Add("Double jump", false, new[] { new Phase("DOUBLE_JUMP_RISE"), new("DOUBLE_JUMP_FALL"), new("LAND_FROM_DOUBLE_JUMP") }
            .Concat(recoveryHeads).ToArray());
        Add("Triple jump", false, new[] { new Phase("TRIPLE_JUMP"), new("TRIPLE_JUMP_LAND") }
            .Concat(recoveryHeads).ToArray());
        Add("Long jump (fast)", true, new("FAST_LONGJUMP"), new("CROUCH_FROM_FAST_LONGJUMP"), new("CROUCHING"));
        Add("Long jump (slow)", true, new("SLOW_LONGJUMP"), new("CROUCH_FROM_SLOW_LONGJUMP"), new("CROUCHING"));
        Add("Swim flutter kick", true, new Phase("FLUTTERKICK"));
        // mario_actions_submerged.c: A released after the 13-frame breaststroke
        // leads into 15 swimming-end ticks, then water action end and water idle.
        Add("Swim stroke and recover", true, new("SWIM_PART1", Limit: 13), new("SWIM_PART2", Limit: 15),
            new("WATER_ACTION_END"), new("WATER_IDLE"));
        Add("Water idle", true, new Phase("WATER_IDLE"));
        return result;
    }
}
