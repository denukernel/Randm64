using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Sm64DecompLevelViewer.Services;
using Sm64DecompLevelViewer.Services.Audio;

namespace Sm64DecompLevelViewer;

public partial class MusicEditorWindow
{
    private sealed record EffectPreview(List<M64Track> Tracks, double EndTick, double PreviousTick,
        Visibility PreviousCursorVisibility);

    private EffectPreview? _effectPreview;

    private void AdditionalNoteEffect_Click(object sender, RoutedEventArgs e)
    {
        if (_isNoteEditingDisabled || _currentTrack == null || sender is not MenuItem item) return;

        var track = _currentTrack;
        var notes = _selectedNotes.Count == 0 ? track.Notes : track.Notes.Where(_selectedNotes.Contains).ToList();
        if (notes.Count == 0) return;

        switch (item.Name)
        {
            case nameof(LegatoEffect):
                CommitNoteEdits(track, SequencerNoteEffects.Legato(notes, track));
                break;
            case nameof(ArpeggiateEffect):
            {
                int interval = SnapTicks == 1 ? (int)_ticksPerBeat / 4 : SnapTicks;
                var dialog = new SequencerEffectDialog(this, "Arpeggiate", $"Space simultaneous notes {interval} ticks apart.");
                var direction = dialog.AddChoice("Pitch order", ["Low to high", "High to low"]);
                dialog.AddApplyAndCancel();
                if (dialog.ShowDialog() == true)
                    CommitNoteEdits(track, SequencerNoteEffects.Arpeggiate(notes, interval, direction.SelectedIndex == 1));
                break;
            }
            case nameof(RepeatEffect):
            {
                var dialog = new SequencerEffectDialog(this, "Note repeat", "Split each note within its original length.");
                var hits = dialog.AddChoice("Hits per note", ["2", "3", "4"]);
                dialog.AddApplyAndCancel();
                if (dialog.ShowDialog() == true)
                    CommitNoteEdits(track, SequencerNoteEffects.Repeat(notes, hits.SelectedIndex + 2));
                break;
            }
            case nameof(OctaveDoubleEffect):
            {
                var dialog = new SequencerEffectDialog(this, "Octave double", "Add an octave copy of each melodic note.");
                var direction = dialog.AddChoice("Copy position", ["One octave above", "One octave below"]);
                dialog.AddApplyAndCancel();
                if (dialog.ShowDialog() == true)
                    CommitNoteEdits(track, SequencerNoteEffects.DoubleOctave(notes, direction.SelectedIndex == 0 ? 12 : -12));
                break;
            }
            case nameof(EchoEffect):
            {
                var dialog = new SequencerEffectDialog(this, "Note echo", "Add quieter copies at regular intervals.");
                var repeats = dialog.AddChoice("Repeats", ["1", "2", "3", "4"], index: 1);
                var spacing = dialog.AddChoice("Spacing", ["1/32 note", "1/16 note", "1/8 note", "1/4 note"], index: 2);
                var decay = dialog.AddAmount("Velocity reduction per repeat", 1, 100, 50, "%");
                dialog.AddApplyAndCancel();
                int[] subdivisions = [8, 4, 2, 1];
                if (dialog.ShowDialog() == true)
                    CommitNoteEdits(track, SequencerNoteEffects.Echo(notes, repeats.SelectedIndex + 1,
                        (int)_ticksPerBeat / subdivisions[spacing.SelectedIndex], (int)decay.Value));
                break;
            }
            case nameof(AccentEffect):
            {
                var dialog = new SequencerEffectDialog(this, "Beat accent", "Boost notes that start exactly on the chosen beats.");
                var beats = new[] { dialog.AddToggle("Beat 1", false), dialog.AddToggle("Beat 2", true),
                    dialog.AddToggle("Beat 3", false), dialog.AddToggle("Beat 4", true) };
                var boost = dialog.AddAmount("Velocity boost", 1, 127, 16);
                dialog.AddApplyAndCancel();
                if (dialog.ShowDialog() == true)
                    CommitNoteEdits(track, SequencerNoteEffects.Accent(notes, (int)_ticksPerBeat,
                        beats.Select(beat => beat.IsChecked == true).ToArray(), (int)boost.Value));
                break;
            }
            case nameof(RotatePitchesEffect):
                CommitNoteEdits(track, SequencerNoteEffects.RotatePitches(notes));
                break;
            case nameof(RandomizerEffect):
                ShowRandomizer(track, notes);
                break;
        }
    }

    private void CommitNoteEdits(M64Track track, IEnumerable<SequencerNoteEdit> edits)
    {
        if (_isNoteEditingDisabled || track != _currentTrack) return;
        var changes = edits.ToList();
        if (changes.Count == 0) return;

        PushUndoState();
        foreach (var change in changes)
        {
            if (change.Add)
            {
                track.Notes.Add(change.Result);
                if (_selectedNotes.Contains(change.Source)) _selectedNotes.Add(change.Result);
                continue;
            }

            change.Source.StartTick = change.Result.StartTick;
            change.Source.DurationTicks = change.Result.DurationTicks;
            change.Source.Pitch = change.Result.Pitch;
            change.Source.Velocity = change.Result.Velocity;
            change.Source.Gate = change.Result.Gate;
        }
        RenderNotes();
    }

    private void ShowRandomizer(M64Track track, List<M64Note> notes)
    {
        if (_isPlaying) PlayPauseButton_Click(this, new RoutedEventArgs());
        var dialog = new SequencerEffectDialog(this, "Randomizer",
            "Choose what to vary, then preview the passage or apply the variation.");
        var pitchEnabled = dialog.AddToggle("Vary pitch", false);
        var pitch = dialog.AddAmount("Pitch range (± semitones)", 1, 24, 2);
        var scale = dialog.AddChoice("Scale", ["Chromatic", "Major", "Natural minor"]);
        var root = dialog.AddChoice("Scale root", ["C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B"]);
        var timingEnabled = dialog.AddToggle("Vary timing", true);
        var timing = dialog.AddAmount("Timing range (± ticks)", 1, 96, 2);
        var velocityEnabled = dialog.AddToggle("Vary velocity", true);
        var velocity = dialog.AddAmount("Velocity range (± units)", 1, 127, 8);
        var lengthEnabled = dialog.AddToggle("Vary length", false);
        var length = dialog.AddAmount("Length range (± percent)", 1, 100, 10, "%");
        var seed = dialog.AddText("Seed", Random.Shared.Next().ToString(CultureInfo.InvariantCulture));
        var status = dialog.AddField("", new TextBlock { Margin = new Thickness(0, 8, 0, 0) });

        var variation = new List<SequencerNoteEdit>();
        var preview = dialog.AddButton("Preview", () => StartEffectPreview(track, notes, variation));
        dialog.AddButton("Stop", EndEffectPreview);
        dialog.AddButton("Reroll", () =>
        {
            int next = Random.Shared.Next();
            if (seed.Text == next.ToString(CultureInfo.InvariantCulture))
                next++;
            seed.Text = next.ToString(CultureInfo.InvariantCulture);
        });
        var apply = dialog.AddApplyAndCancel();

        void RefreshVariation()
        {
            EndEffectPreview();
            pitch.IsEnabled = scale.IsEnabled = pitchEnabled.IsChecked == true;
            root.IsEnabled = scale.IsEnabled && scale.SelectedIndex != 0;
            timing.IsEnabled = timingEnabled.IsChecked == true;
            velocity.IsEnabled = velocityEnabled.IsChecked == true;
            length.IsEnabled = lengthEnabled.IsChecked == true;
            bool valid = int.TryParse(seed.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value);
            variation = valid ? SequencerNoteEffects.Randomize(notes, new SequencerRandomizerSettings(value,
                pitch.IsEnabled ? (int)pitch.Value : 0, timing.IsEnabled ? (int)timing.Value : 0,
                velocity.IsEnabled ? (int)velocity.Value : 0, length.IsEnabled ? (int)length.Value : 0,
                (SequencerScale)scale.SelectedIndex, root.SelectedIndex)) : [];
            preview.IsEnabled = apply.IsEnabled = valid;
            status.Text = valid
                ? variation.Count == 1 ? "1 note changed" : $"{variation.Count} notes changed"
                : "Enter a whole-number seed from −2,147,483,648 to 2,147,483,647.";
        }

        foreach (var toggle in new[] { pitchEnabled, timingEnabled, velocityEnabled, lengthEnabled })
        {
            toggle.Checked += (_, _) => RefreshVariation();
            toggle.Unchecked += (_, _) => RefreshVariation();
        }
        foreach (var slider in new[] { pitch, timing, velocity, length })
            slider.ValueChanged += (_, _) => RefreshVariation();
        scale.SelectionChanged += (_, _) => RefreshVariation();
        root.SelectionChanged += (_, _) => RefreshVariation();
        seed.TextChanged += (_, _) => RefreshVariation();
        RefreshVariation();

        bool? accepted;
        try { accepted = dialog.ShowDialog(); }
        finally { EndEffectPreview(); }
        if (accepted == true) CommitNoteEdits(track, variation);
    }

    private void StartEffectPreview(M64Track target, List<M64Note> notes, List<SequencerNoteEdit> edits)
    {
        EndEffectPreview();
        var replacements = edits.ToDictionary(edit => edit.Source, edit => edit.Result);
        var passage = notes.Concat(edits.Select(edit => edit.Result));
        int start = passage.Min(note => note.StartTick);
        long end = passage.Max(note => note.StartTick + (long)note.DurationTicks);
        var tracks = _sequenceTracks.Where(track => IsChannelAudible(track.ChannelIndex))
            .Select(track => new M64Track
            {
                ChannelIndex = track.ChannelIndex,
                PitchChanges = track.PitchChanges,
                Notes = track.Notes.Select(note => track == target ? replacements.GetValueOrDefault(note, note) : note)
                    .Where(note => note.Velocity > 0 && note.StartTick < end && AudibleEnd(note) > start)
                    .Select(note => ClipPreviewNote(note, end)).ToList()
            }).ToList();

        PreloadPreviewSamples(tracks);
        ResetPreviewVoices();
        _effectPreview = new(tracks, end, _playheadTick, TimelineCursor.Visibility);
        _playheadTick = start;
        TimelineCursor.Visibility = Visibility.Visible;
        _playback.BeginSampleTimeline(start, _m64Service.TempoMap);
        AdvanceEffectPreview(start);
        _playbackClock.Restart();
        _playbackTimer.Start();
    }

    private static long AudibleEnd(M64Note note) =>
        note.StartTick + (long)Sm64NoteTiming.GetDurationTicks(note.DurationTicks, note.Gate, note.CommandType);

    private static M64Note ClipPreviewNote(M64Note note, long end)
    {
        if (AudibleEnd(note) <= end) return note;
        var clipped = note.Clone();
        clipped.DurationTicks = (int)(end - note.StartTick);
        clipped.Gate = 0;
        return clipped;
    }

    private void AdvanceEffectPreview(double nextTick)
    {
        if (_effectPreview is not { } preview) return;
        nextTick = Math.Min(preview.EndTick, nextTick);
        _playback.Advance(preview.Tracks, _m64Service.TempoMap, _activeM64Path, _playheadTick, nextTick,
            UseSm64InstrumentsCheckBox.IsChecked != true, IsChannelAudible, GetPreviewChannelVolume, preview.EndTick);
        _playheadTick = nextTick;
        Canvas.SetLeft(TimelineCursor, _playheadTick * (BEAT_WIDTH / _ticksPerBeat));
        if (_playheadTick >= preview.EndTick) EndEffectPreview();
    }

    private void EndEffectPreview()
    {
        if (_effectPreview is not { } preview) return;
        _effectPreview = null;
        _playbackTimer.Stop();
        ResetPreviewVoices();
        _playbackClock.Stop();
        _playheadTick = preview.PreviousTick;
        Canvas.SetLeft(TimelineCursor, _playheadTick * (BEAT_WIDTH / _ticksPerBeat));
        TimelineCursor.Visibility = preview.PreviousCursorVisibility;
    }
}
