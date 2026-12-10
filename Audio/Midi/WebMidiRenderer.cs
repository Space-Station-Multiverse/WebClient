using System;
using System.Collections;
using System.Diagnostics;
using Robust.Client.Audio.Midi;
using Robust.Shared.Audio.Midi;
using Robust.Shared.Audio.Sources;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Utility;
using SSMV.WebClient.Audio;

namespace SSMV.WebClient.Audio.Midi;

/// <summary>
/// Web MIDI renderer: implements <see cref="IMidiRenderer"/> against the browser soft-synth
/// (<c>ssmv.audio.js</c>). MIDI files are parsed and scheduled in C# (<see cref="SmfParser"/>); note
/// and control events are forwarded to the JS synth as they become due. Live note input
/// (<see cref="SendMidiEvent"/>) is forwarded immediately for minimal latency. The <see cref="Source"/>
/// buffered-audio path is not used for actual sound on the web; it exists only to satisfy the engine
/// contract (see <see cref="WebBufferedAudioSource"/>).
/// </summary>
internal sealed class WebMidiRenderer : IMidiRenderer
{
    private const int MidiSizeLimit = 2000000;
    private const int ChannelCount = RobustMidiEvent.MaxChannels;

    private readonly string _sinkKey;
    private readonly WebBufferedAudioSource _source;

    private MidiRendererStatus _status;
    private bool _disposed;
    private bool _loopMidi;
    private byte _midiProgram = 0;
    private byte _midiBank = 0;
    private uint _midiSoundfont;
    private bool _mono;
    private IMidiRenderer? _master;
    private bool _finishedRaised;

    private SmfParser.Song? _song;
    private int _cursor;
    private long _lastTick;
    private long _totalTicks;
    private long _baseTimestamp;
    private bool _seekDirty = true;

    private MidiRendererState _rendererState = new();

    public IBufferedAudioSource Source => _source;

    public bool Disposed => _disposed;

    public bool LoopMidi
    {
        get => _loopMidi;
        set => _loopMidi = value;
    }

    public byte MidiProgram
    {
        get => _midiProgram;
        set
        {
            _midiProgram = value;
            if (_disposed || _sinkKey == null)
                return;
            for (var i = 0; i < ChannelCount; i++)
            {
                if (i != RobustMidiEvent.PercussionChannel)
                    WebAudioBridge.MidiProgramChange(_sinkKey, i, value);
            }
        }
    }

    public byte MidiBank
    {
        get => _midiBank;
        set
        {
            _midiBank = value;
            if (_disposed || _sinkKey == null)
                return;
            for (var i = 0; i < ChannelCount; i++)
            {
                if (i != RobustMidiEvent.PercussionChannel)
                    WebAudioBridge.MidiProgramChange(_sinkKey, i, _midiProgram);
            }
        }
    }

    public uint MidiSoundfont
    {
        get => _midiSoundfont;
        set => _midiSoundfont = value; // no soundfonts on the web
    }

    public MidiRendererStatus Status => _status;

    public bool Mono
    {
        get => _mono;
        set => _mono = value;
    }

    public bool DisablePercussionChannel
    {
        get => FilteredChannels[RobustMidiEvent.PercussionChannel];
        set => FilteredChannels[RobustMidiEvent.PercussionChannel] = value;
    }

    public bool DisableProgramChangeEvent { get; set; } = true;

    public int PlayerTotalTick => (int)_totalTicks;

    public int PlayerTick
    {
        get => (int)_lastTick;
        set => SeekToTick(value);
    }

    public uint SequencerTick => (uint)_lastTick;

    public double SequencerTimeScale => 1000.0;

    public BitArray FilteredChannels { get; } = new(RobustMidiEvent.MaxChannels);

    public byte MinVolume { get; set; }

    public byte? VelocityOverride { get; set; }

    public IMidiRenderer? Master
    {
        get => _master;
        set
        {
            if (_master == value)
                return;

            if (_master is { Disposed: false })
            {
                try { _master.OnMidiEvent -= OnMasterEvent; } catch { }
            }

            _master = value;
            if (_master == null)
                return;

            _master.OnMidiEvent += OnMasterEvent;
            ApplyState(_master.RendererState, true);
        }
    }

    private void OnMasterEvent(RobustMidiEvent midiEvent)
    {
        SendMidiEvent(midiEvent);
    }

    public event Action<RobustMidiEvent>? OnMidiEvent;
    public event Action? OnMidiPlayerFinished;

    public EntityUid? TrackingEntity { get; set; }

    public MapCoordinates? TrackingCoordinates { get; set; }

    public MidiRendererState RendererState => _rendererState;

    internal WebMidiRenderer(bool mono)
    {
        _mono = mono;
        _source = new WebBufferedAudioSource();
        _sinkKey = WebAudioBridge.NextSinkKey();
        WebAudioBridge.MidiCreateSink(_sinkKey, mono, global: !mono);
        WebAudioBridge.MidiSetGain(_sinkKey, 0.5f);
    }

    public bool OpenInput()
    {
        // Web MIDI device input is not implemented; just advertise a valid (no-op) state so content
        // never errors. Live note input works entirely through SendMidiEvent.
        if (_disposed)
            return false;

        if (_status != MidiRendererStatus.File)
        {
            _status = MidiRendererStatus.Input;
            StopAllNotes();
        }

        return true;
    }

    public bool OpenMidi(ReadOnlySpan<byte> buffer)
    {
        if (_disposed)
            return false;

        if (_status == MidiRendererStatus.Input)
            CloseInput();

        StopAllNotes();

        if (buffer.Length > MidiSizeLimit)
        {
            _status = MidiRendererStatus.None;
            return false;
        }

        var song = SmfParser.Parse(buffer);
        if (song == null)
        {
            _status = MidiRendererStatus.None;
            return false;
        }

        _status = MidiRendererStatus.File;
        _song = song;
        _cursor = 0;
        _lastTick = 0;
        _totalTicks = song.TotalTicks;
        _finishedRaised = false;
        _seekDirty = true;
        ResetClock();
        return true;
    }

    public bool CloseInput()
    {
        if (_status != MidiRendererStatus.Input)
            return false;

        _status = MidiRendererStatus.None;
        StopAllNotes();
        return true;
    }

    public bool CloseMidi()
    {
        if (_status != MidiRendererStatus.File)
            return false;

        _status = MidiRendererStatus.None;
        _song = null;
        _cursor = 0;
        _lastTick = 0;
        StopAllNotes();
        return true;
    }

    public void StopAllNotes()
    {
        if (_sinkKey == null)
            return;
        for (byte i = 0; i < ChannelCount; i++)
            WebAudioBridge.MidiAllNotesOff(_sinkKey, i);
    }

    public void SystemReset()
    {
        if (_sinkKey != null)
            WebAudioBridge.MidiSystemReset(_sinkKey);
    }

    public void ClearAllEvents()
    {
        StopAllNotes();
    }

    public void ScheduleMidiEvent(RobustMidiEvent midiEvent, uint time, bool absolute = false)
    {
        // The web soft-synth is real-time; scheduled events are fired immediately (best-effort for
        // the rare content that schedules into the future, e.g. decoupled instrument chains).
        SendMidiEvent(midiEvent);
    }

    public void Render()
    {
        // The soft-synth lives in the browser; no PCM rendering is required on the web.
    }

    public void ApplyState(MidiRendererState state, bool filterChannels = false)
    {
        if (_sinkKey == null)
            return;

        WebAudioBridge.MidiSystemReset(_sinkKey);
        _rendererState = state;

        for (var channel = 0; channel < ChannelCount; channel++)
        {
            if (filterChannels && !FilteredChannels[channel])
                continue;

            var pitchBend = state.PitchBend.AsSpan[channel];
            if (pitchBend != 8192)
                WebAudioBridge.MidiPitchBend(_sinkKey, channel, pitchBend);

            var program = DisableProgramChangeEvent ? MidiProgram : state.Program.AsSpan[channel];
            WebAudioBridge.MidiProgramChange(_sinkKey, channel, program);

            var velocities = state.NoteVelocities.AsSpan[channel].AsSpan;
            for (var key = 0; key < velocities.Length; key++)
            {
                if (velocities[key] > 0)
                    WebAudioBridge.MidiNoteOn(_sinkKey, channel, key, velocities[key]);
            }
        }
    }

    public void SendMidiEvent(RobustMidiEvent midiEvent, bool raiseEvent = true)
    {
        if (_disposed || _sinkKey == null)
            return;

        try
        {
            switch (midiEvent.MidiCommand)
            {
                case RobustMidiCommand.NoteOff:
                    _rendererState.NoteVelocities.AsSpan[midiEvent.Channel].AsSpan[midiEvent.Key] = 0;
                    WebAudioBridge.MidiNoteOff(_sinkKey, midiEvent.Channel, midiEvent.Key);
                    break;

                case RobustMidiCommand.NoteOn:
                {
                    var velocity = midiEvent.Velocity;
                    if (velocity == 0)
                    {
                        _rendererState.NoteVelocities.AsSpan[midiEvent.Channel].AsSpan[midiEvent.Key] = 0;
                        WebAudioBridge.MidiNoteOff(_sinkKey, midiEvent.Channel, midiEvent.Key);
                        break;
                    }

                    if (FilteredChannels[midiEvent.Channel])
                        break;

                    if (MinVolume > 0)
                        velocity = (byte)MathF.Floor(MathHelper.Lerp(MinVolume, 127, velocity / 127f));

                    velocity = VelocityOverride ?? velocity;
                    _rendererState.NoteVelocities.AsSpan[midiEvent.Channel].AsSpan[midiEvent.Key] = velocity;
                    WebAudioBridge.MidiNoteOn(_sinkKey, midiEvent.Channel, midiEvent.Key, velocity);
                    break;
                }

                case RobustMidiCommand.ControlChange:
                    if (midiEvent.Control == 0x0 && DisableProgramChangeEvent)
                        break; // bank select while program changes are disabled
                    _rendererState.Controllers.AsSpan[midiEvent.Channel].AsSpan[midiEvent.Control] = midiEvent.Value;
                    WebAudioBridge.MidiControlChange(_sinkKey, midiEvent.Channel, midiEvent.Control, midiEvent.Value);
                    break;

                case RobustMidiCommand.ProgramChange:
                    if (DisableProgramChangeEvent)
                        break;
                    _rendererState.Program.AsSpan[midiEvent.Channel] = midiEvent.Program;
                    WebAudioBridge.MidiProgramChange(_sinkKey, midiEvent.Channel, midiEvent.Program);
                    break;

                case RobustMidiCommand.AfterTouch:
                case RobustMidiCommand.ChannelPressure:
                    // Ignored by the soft-synth.
                    break;

                case RobustMidiCommand.PitchBend:
                    _rendererState.PitchBend.AsSpan[midiEvent.Channel] = (ushort)midiEvent.Pitch;
                    WebAudioBridge.MidiPitchBend(_sinkKey, midiEvent.Channel, midiEvent.Pitch);
                    break;

                case RobustMidiCommand.SystemMessage:
                    switch (midiEvent.Control)
                    {
                        case 0x0 when midiEvent.Status == 0xFF:
                            _rendererState = new MidiRendererState();
                            WebAudioBridge.MidiSystemReset(_sinkKey);
                            if (DisableProgramChangeEvent)
                            {
                                MidiBank = _midiBank;
                                MidiProgram = _midiProgram;
                            }
                            break;
                        case 0x0B:
                            _rendererState.NoteVelocities = default;
                            WebAudioBridge.MidiAllNotesOff(_sinkKey, midiEvent.Channel);
                            break;
                    }
                    break;

                default:
                    return;
            }
        }
        catch (IndexOutOfRangeException)
        {
            // Malformed events can overflow the fixed channel/key tables; ignore them.
        }
        catch (ArgumentOutOfRangeException)
        {
            // Malformed events can overflow the fixed channel/key tables; ignore them.
        }

        if (raiseEvent)
            OnMidiEvent?.Invoke(midiEvent);
    }

    private void SeekToTick(int tick)
    {
        if (_song == null)
            return;

        tick = Math.Max(0, Math.Min(tick, PlayerTotalTick > 0 ? PlayerTotalTick - 1 : 0));

        // Find the first event at/after the requested tick.
        var idx = 0;
        for (var i = 0; i < _song.Events.Count; i++)
        {
            if (_song.Events[i].MidiEvent.Tick >= tick)
            {
                idx = i;
                break;
            }
        }

        _cursor = idx;
        _lastTick = tick;
        _finishedRaised = false;
        _seekDirty = true;
        ResetClock();
    }

    private void ResetClock()
    {
        _baseTimestamp = Stopwatch.GetTimestamp();
        _seekDirty = false;
    }

    private static long ElapsedUsSince(long baseTimestamp)
    {
        var now = Stopwatch.GetTimestamp();
        var delta = now - baseTimestamp;
        if (delta < 0)
            delta = 0;
        return delta * 1_000_000L / Stopwatch.Frequency;
    }

    /// <summary>Called from <see cref="WebMidiManager.FrameUpdate"/> (main thread) each frame: advances
    /// the MIDI-file scheduler, firing events whose due time has passed, and handles looping/finish.</summary>
    internal void FrameUpdate()
    {
        if (_disposed || _status != MidiRendererStatus.File || _song == null)
            return;

        if (_seekDirty)
            ResetClock();

        var elapsedUs = ElapsedUsSince(_baseTimestamp);

        while (_cursor < _song!.Events.Count && _song.Events[_cursor].TimeUs <= elapsedUs)
        {
            var ev = _song.Events[_cursor];
            _cursor++;
            _lastTick = ev.MidiEvent.Tick;
            SendMidiEvent(ev.MidiEvent);
        }

        if (_cursor >= _song.Events.Count)
        {
            if (LoopMidi)
            {
                _cursor = 0;
                _lastTick = 0;
                ResetClock();
            }
            else if (!_finishedRaised)
            {
                _finishedRaised = true;
                _status = MidiRendererStatus.None;
                OnMidiPlayerFinished?.Invoke();
            }
        }
    }

    /// <summary>Applies a master gain directly to the JS sink.</summary>
    internal void SetSinkGain(float gain)
    {
        if (_sinkKey != null)
            WebAudioBridge.MidiSetGain(_sinkKey, gain);
    }

    /// <summary>Positions the JS sink (used for mono/local renderers).</summary>
    internal void SetSinkPose(MapCoordinates coords, float maxDistance, bool local)
    {
        if (_sinkKey == null)
            return;

        // The panner applies distance attenuation; we just forward the pose and distance params.
        WebAudioBridge.MidiSetPos(_sinkKey, coords.Position.X, coords.Position.Y);
        if (local)
            WebAudioBridge.MidiSetDistance(_sinkKey, 1f, Math.Max(1f, maxDistance), 1f);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        switch (_status)
        {
            case MidiRendererStatus.Input:
                CloseInput();
                break;
            case MidiRendererStatus.File:
                CloseMidi();
                break;
        }
    }

    public void InternalDispose()
    {
        OnMidiEvent = null;
        OnMidiPlayerFinished = null;

        if (_sinkKey != null)
            WebAudioBridge.MidiDisposeSink(_sinkKey);

        _source.Dispose();
        _disposed = true;
    }

    // Soundfont loading is a no-op (the web uses an oscillator synth).
    public void LoadSoundfont(string filename, bool resetPresets = false) { }
    public void LoadSoundfontResource(ResPath path, bool resetPresets = false) { }
    public void LoadSoundfontUser(ResPath path, bool resetPresets = false) { }
}
