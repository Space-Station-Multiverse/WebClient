using System;
using System.Collections.Generic;
using NFluidsynth;
using Robust.Client.Audio.Midi;
using Robust.Client.Graphics;
using Robust.Shared;
using Robust.Shared.Audio.Midi;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Map;
using System.Numerics;

namespace SSMV.WebClient.Audio.Midi;
/// <summary>
/// Browser <see cref="IMidiManager"/>: creates <see cref="WebMidiRenderer"/>s whose audio is produced
/// by the JS soft-synth, and drives their per-frame scheduler + spatial updates (on the main thread,
/// so no extra wasm worker is consumed — the desktop implementation runs a dedicated Fluidsynth
/// thread which the browser cannot afford).
/// </summary>
internal sealed class WebMidiManager : IMidiManager
{
    [Dependency] private readonly Robust.Shared.Configuration.IConfigurationManager _cfg = default!;
    [Dependency] private readonly ILogManager _logMan = default!;

    private readonly List<WebMidiRenderer> _renderers = new();
    private ISawmill _sawmill = default!;
    private bool _gainCvarSubscribed;
    private float _gain = 1f;

    // Cached Fluidsynth event/sequencer types cannot be constructed on WASM (DllNotFoundException);
    // these are only used by the desktop MidiRenderer pipeline which the web path never runs.
    private static SequencerEvent? _sequencerEventStub;

    public IReadOnlyList<IMidiRenderer> Renderers
    {
        get
        {
            lock (_renderers)
                return _renderers.ToArray();
        }
    }

    public bool IsAvailable => true;

    public float Gain
    {
        get => _gain;
        set
        {
            var clamped = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(_gain - clamped) < 0.0001f)
                return;
            _gain = clamped;
        }
    }

    public IMidiRenderer? GetNewRenderer(bool mono = true)
    {
        var renderer = new WebMidiRenderer(mono);
        lock (_renderers)
            _renderers.Add(renderer);

        SubscribeGain();
        renderer.SetSinkGain(Gain);
        return renderer;
    }

    private void SubscribeGain()
    {
        if (_gainCvarSubscribed)
            return;
        _gainCvarSubscribed = true;
        _sawmill = _logMan.GetSawmill("midi");
        try
        {
            _gain = Math.Clamp(_cfg.GetCVar(CVars.MidiVolume), 0f, 1f);
            _cfg.OnValueChanged(CVars.MidiVolume, value =>
            {
                _gain = Math.Clamp(value, 0f, 1f);
            });
        }
        catch (Exception e)
        {
            _sawmill.Warning($"Unable to subscribe to {nameof(CVars.MidiVolume)}: {e.Message}");
        }
    }

    public RobustMidiEvent FromFluidEvent(MidiEvent midiEvent, uint tick)
    {
        try
        {
            var channel = (byte)midiEvent.Channel;
            var type = (byte)midiEvent.Type;
            var data1 = (byte)midiEvent.Control;
            var data2 = (byte)midiEvent.Value;

            if (midiEvent.Type == (int)RobustMidiCommand.PitchBend)
            {
                var pitch = (ushort)midiEvent.Pitch;
                data1 = (byte)pitch;
                data2 = (byte)(pitch >> 8);
            }

            return new RobustMidiEvent(RobustMidiEvent.MakeStatus(channel, type), data1, data2, tick);
        }
        catch
        {
            return default;
        }
    }

    public SequencerEvent ToSequencerEvent(RobustMidiEvent midiEvent)
    {
        try
        {
            if (_sequencerEventStub == null)
                _sequencerEventStub = new SequencerEvent();
            return _sequencerEventStub;
        }
        catch
        {
            return _sequencerEventStub!;
        }
    }

    public RobustMidiEvent FromSequencerEvent(SequencerEvent midiEvent, uint tick)
    {
        try
        {
            var channel = (byte)midiEvent.Channel;
            byte data1 = 0;
            byte data2 = 0;
            RobustMidiCommand command = 0;

            switch (midiEvent.Type)
            {
                case FluidSequencerEventType.NoteOn:
                    command = RobustMidiCommand.NoteOn;
                    data1 = (byte)midiEvent.Key;
                    data2 = (byte)midiEvent.Velocity;
                    break;
                case FluidSequencerEventType.NoteOff:
                    command = RobustMidiCommand.NoteOff;
                    data1 = (byte)midiEvent.Key;
                    break;
                case FluidSequencerEventType.PitchBend:
                    command = RobustMidiCommand.PitchBend;
                    var pitch = (ushort)midiEvent.Pitch;
                    data1 = (byte)pitch;
                    data2 = (byte)(pitch >> 8);
                    break;
                case FluidSequencerEventType.ProgramChange:
                    command = RobustMidiCommand.ProgramChange;
                    data1 = (byte)midiEvent.Program;
                    break;
                case FluidSequencerEventType.ControlChange:
                    command = RobustMidiCommand.ControlChange;
                    data1 = (byte)midiEvent.Control;
                    data2 = (byte)midiEvent.Value;
                    break;
                case FluidSequencerEventType.KeyPressure:
                    command = RobustMidiCommand.AfterTouch;
                    data1 = (byte)midiEvent.Key;
                    data2 = (byte)midiEvent.Value;
                    break;
                case FluidSequencerEventType.ChannelPressure:
                    command = RobustMidiCommand.ChannelPressure;
                    data1 = (byte)midiEvent.Value;
                    break;
                case FluidSequencerEventType.AllNotesOff:
                    command = RobustMidiCommand.SystemMessage;
                    data1 = 0x0B;
                    break;
                case FluidSequencerEventType.SystemReset:
                    command = RobustMidiCommand.SystemMessage;
                    channel = 0x0F;
                    break;
            }

            return new RobustMidiEvent(RobustMidiEvent.MakeStatus(channel, command), data1, data2, tick);
        }
        catch
        {
            return default;
        }
    }

    public void FrameUpdate(float frameTime)
    {
        try
        {
            lock (_renderers)
            {
                for (var i = _renderers.Count - 1; i >= 0; i--)
                {
                    var renderer = _renderers[i];
                    if (renderer.Disposed)
                    {
                        renderer.InternalDispose();
                        _renderers.RemoveAt(i);
                        continue;
                    }

                    // Drop master links to disposed renderers, mirroring the desktop manager.
                    if (renderer.Master is { Disposed: true })
                        renderer.Master = null;

                    renderer.FrameUpdate();
                    UpdateRenderer(renderer);
                }
            }
        }
        catch (Exception e)
        {
            // Never let MIDI bookkeeping take the game down.
            try { _sawmill?.Debug($"MIDI frame update failed: {e.Message}"); } catch { }
        }
    }

    private void UpdateRenderer(WebMidiRenderer renderer)
    {
        if (renderer.Disposed)
            return;

        // Non-mono (stereo) renderers are treated as global, like the desktop manager.
        if (!renderer.Mono)
            renderer.Source.Global = true;

        if (renderer.Source.Global)
        {
            renderer.SetSinkGain(_gain);
            return;
        }

        UpdateLocalRenderer(renderer);
    }

    private void UpdateLocalRenderer(WebMidiRenderer renderer)
    {
        MapCoordinates mapCoords;
        var entMan = IoCManager.Resolve<IEntityManager>();

        if (renderer.TrackingEntity is { } entity)
        {
            if (entMan.Deleted(entity))
            {
                renderer.Source.Gain = 0f;
                renderer.SetSinkGain(0f);
                return;
            }

            mapCoords = entMan.System<SharedTransformSystem>().GetMapCoordinates(entity);
            renderer.TrackingCoordinates = mapCoords;
        }
        else if (renderer.TrackingCoordinates is { } coordinates)
        {
            mapCoords = coordinates;
        }
        else
        {
            // No tracking: keep playing at whatever pose was last set.
            renderer.SetSinkPose(renderer.TrackingCoordinates ?? new MapCoordinates(System.Numerics.Vector2.Zero, MapId.Nullspace),
                renderer.Source.MaxDistance, false);
            return;
        }

        if (mapCoords.MapId == MapId.Nullspace)
        {
            renderer.Source.Gain = 0f;
            renderer.SetSinkGain(0f);
            return;
        }

        var eye = IoCManager.Resolve<IEyeManager>().CurrentEye;
        if (eye == null || eye.Position.MapId != mapCoords.MapId)
        {
            renderer.Source.Gain = 0f;
            renderer.SetSinkGain(0f);
            return;
        }

        var listenerPos = eye.Position.Position;
        var delta = mapCoords.Position - listenerPos;
        var distance = delta.Length();

        if (distance > renderer.Source.MaxDistance)
        {
            renderer.Source.Gain = 0f;
            renderer.SetSinkGain(0f);
            return;
        }

        renderer.Source.Gain = _gain;
        renderer.SetSinkGain(_gain);
        renderer.Source.Position = mapCoords.Position;
        renderer.SetSinkPose(mapCoords, renderer.Source.MaxDistance, true);
    }

    public void Shutdown()
    {
        lock (_renderers)
        {
            foreach (var renderer in _renderers)
                renderer.InternalDispose();
            _renderers.Clear();
        }
    }
}
