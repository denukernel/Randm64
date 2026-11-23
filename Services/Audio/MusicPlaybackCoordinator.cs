namespace Sm64DecompLevelViewer.Services.Audio;
internal sealed class MusicPlaybackCoordinator
{
    private readonly MidiPlayer _midiPlayer;
    private readonly MusicVoiceCoordinator _voices;
    private readonly MusicInstrumentResolver _instrumentResolver;
    private readonly Func<SampleSynthPlayer?> _getSamples;
    private SampleSynthPlayer? _samplePlayer => _getSamples();
    public List<ActivePlayingNote> ActiveNotes { get; } = new();
    private List<ActivePlayingNote> _activePlayingNotesList => ActiveNotes;
    private long? _timelineFrame;
    private double _timelineSeconds;
    internal void BeginSampleTimeline(double tick, M64TempoMap tempoMap)
    {
        _timelineFrame = _samplePlayer?.CurrentFrame;
        _timelineSeconds = tempoMap.TickToSeconds(tick);
    }
    public MusicPlaybackCoordinator(MidiPlayer midi, MusicVoiceCoordinator voices, MusicInstrumentResolver resolver, Func<SampleSynthPlayer?> samples)
    { _midiPlayer = midi; _voices = voices; _instrumentResolver = resolver; _getSamples = samples; }
    public void Advance(List<M64Track> tracks, M64TempoMap tempoMap, string sequencePath, double currentTick, double nextTick, bool forceMidi, Func<byte, bool> isAudible, Func<byte, byte, byte> channelVolume, double? scheduleEndTick = null)
    {
            // 1. Process active notes for note-offs
            for (int i = _activePlayingNotesList.Count - 1; i >= 0; i--)
            {
                var note = _activePlayingNotesList[i];
                var source = note.Source!;
                bool exists = tracks.Any(t => t.ChannelIndex == note.Channel && t.Notes.Contains(source));
                bool samples = !forceMidi &&
                    _instrumentResolver.ResolveInstrument(sequencePath, source.Instrument, source.Pitch) != null;
                bool invalidated = !exists || !isAudible(note.Channel) ||
                    samples != note.UsesSamples || !MusicVoiceCoordinator.SamePlayback(source, note.Snapshot!);
                if (note.EndTick <= currentTick || invalidated)
                {
                    _activePlayingNotesList.RemoveAt(i);
                    // Sample notes already release on the mixer frame clock. A UI callback
                    // may pass a short note's end before its first buffer is rendered; a
                    // second, wall-clock release would silence its attack completely.
                    // Edits, deletes, mutes and preview-mode changes still release early.
                    if (!note.UsesSamples || invalidated) _voices.ReleaseVoice(note);
                }
            }

            // 2. Read the current model so live inserts, deletes and moves take effect.
            foreach (var track in tracks)
            {
                byte targetChannel = track.ChannelIndex;

                bool shouldPlay = isAudible(targetChannel);

                double horizon = _timelineFrame.HasValue ? tempoMap.Advance(nextTick, 0.2) : nextTick;
                if (scheduleEndTick.HasValue) horizon = Math.Min(horizon, scheduleEndTick.Value);
                foreach (var note in M64PreviewSchedule.GetNotes(track.Notes, currentTick, horizon, includeSustained: true, includeAtCursor: horizon == currentTick))
                {
                    if (shouldPlay && note.Velocity > 0 && !_activePlayingNotesList.Any(v => ReferenceEquals(v.Source, note) && v.Channel == targetChannel))
                    {

                        var instrument = forceMidi ? null : _instrumentResolver.ResolveInstrument(sequencePath, note.Instrument, note.Pitch);
                        if (instrument == null && !forceMidi && _instrumentResolver.PreviewBankId != null) continue;
                        // MIDI has no sample-frame scheduler; keep it on the current timer interval.
                        if (instrument == null && note.StartTick >= nextTick && nextTick != currentTick) continue;
                        if (instrument == null && nextTick == currentTick && note.StartTick > currentTick) continue;
                        byte previewVolume = channelVolume(targetChannel, note.ChannelVolume);
                        if (instrument != null)
                        {
                            _samplePlayer?.PlayNote(targetChannel, note.Pitch, instrument.SamplePath, note.Velocity, previewVolume,
                                note.ChannelPan, instrument.Tuning, instrument, _voices.GetPreviewVoiceId(note),
                                tempoMap.GetDurationSeconds(Math.Max(note.StartTick, currentTick),
                                    note.StartTick + Sm64NoteTiming.GetDurationTicks(note.DurationTicks, note.Gate, note.CommandType)
                                        - Math.Max(note.StartTick, currentTick)), note.Reverb,
                                track.GetPitchFrames(Math.Max(note.StartTick, currentTick),
                                    note.StartTick + Sm64NoteTiming.GetDurationTicks(note.DurationTicks, note.Gate, note.CommandType),
                                    tempoMap, 44100),
                                _timelineFrame.HasValue ? _timelineFrame.Value + SampleSynthPlayer.SecondsToFrames(
                                    tempoMap.TickToSeconds(Math.Max(note.StartTick, currentTick)) - _timelineSeconds) : null);
                        }
                        else
                        {
                            byte gmPatch = _instrumentResolver.MapSm64InstrumentToGm(sequencePath, targetChannel, note.Instrument);
                            _midiPlayer.ProgramChange(targetChannel, gmPatch);
                            _midiPlayer.ControlChange(targetChannel, 7, previewVolume);
                            _midiPlayer.ControlChange(targetChannel, 10, note.ChannelPan);
                            _midiPlayer.ControlChange(targetChannel, 91, note.Reverb);
                            _midiPlayer.SetPitchScale(targetChannel, track.GetPitchScale(Math.Max(note.StartTick, currentTick)));
                            _voices.AcquireMidi(targetChannel, note.Pitch, note.Velocity);
                        }
                        
                        int playTicks = Sm64NoteTiming.GetDurationTicks(note.DurationTicks, note.Gate, note.CommandType);

                        _activePlayingNotesList.Add(new ActivePlayingNote
                        {
                            Source = note, Snapshot = note.Clone(), VoiceId = _voices.GetPreviewVoiceId(note),
                            Channel = targetChannel,
                            Pitch = note.Pitch,
                            EndTick = note.StartTick + playTicks,
                            UsesSamples = instrument != null
                        });
                    }
                }
            }

            for (int i = _activePlayingNotesList.Count - 1; i >= 0; i--)
                if (!_activePlayingNotesList[i].UsesSamples && _activePlayingNotesList[i].EndTick <= nextTick)
                {
                    var ended = _activePlayingNotesList[i];
                    _activePlayingNotesList.RemoveAt(i);
                    _voices.ReleaseVoice(ended);
                }

            foreach (var track in tracks)
                if (_activePlayingNotesList.Any(note => note.Channel == track.ChannelIndex && !note.UsesSamples))
                    _midiPlayer.SetPitchScale(track.ChannelIndex, track.GetPitchScale(nextTick));

    }
}
