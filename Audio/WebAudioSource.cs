using System;
using System.Diagnostics;
using System.Numerics;
using Robust.Shared.Audio.Effects;
using Robust.Shared.Audio.Sources;
using Robust.Shared.Audio.Systems;

namespace SSMV.WebClient.Audio;

/// <summary>
/// Web Audio implementation of <see cref="IAudioSource"/>: a single playable instance of an audio
/// stream backed by a browser <c>AudioBufferSourceNode</c> (routed through a gain and, for
/// positional sources, a PannerNode).
///
/// The engine sets source parameters (pitch/gain/position/distance) extremely frequently; every
/// setter forwards to the JS sink (fire-and-forget interop). Playback-state queries (Playing,
/// PlaybackPosition) are estimated from the wall clock, matching the engine's expectations without
/// an interop round-trip.
/// </summary>
internal sealed class WebAudioSource : IAudioSource
{
    private readonly WebAudioManager _manager;
    private readonly string _sourceKey;
    private readonly double _lengthSeconds;

    private bool _disposed;
    private bool _playing;
    private bool _global;
    private bool _looping;
    private float _gain = 1f;
    private float _pitch = 1f;
    private float _offset;
    private float _maxDistance = 100f;
    private float _referenceDistance = 3f;
    private float _rolloffFactor = 1f;
    private float _occlusion;
    private Vector2 _position;
    private Vector2 _velocity;

    private readonly Stopwatch _playClock = new();

    public WebAudioSource(WebAudioManager manager, Robust.Client.Audio.AudioStream stream)
    {
        _manager = manager;
        _lengthSeconds = Math.Max(stream.Length.TotalSeconds, 0.0);
        _sourceKey = WebAudioBridge.NextSourceKey();

        // Register the stream's decoded buffer with the browser (if not already), then create the
        // JS source graph (which either has the buffer or sits pending until the decode finishes).
        WebAudioBridge.CreateSource(_sourceKey, stream.BufferId, _global);
    }

    /// <inheritdoc />
    public void Pause()
    {
        _playing = false;
        // Persist the simulated position so a later StartPlaying resumes from here.
        _offset = PlaybackPosition;
        WebAudioBridge.StopSource(_sourceKey);
    }

    /// <inheritdoc />
    public void StartPlaying()
    {
        if (_disposed)
            return;

        _playing = true;
        _playClock.Restart();
        WebAudioBridge.StartSource(_sourceKey, _offset, 0);
    }

    /// <inheritdoc />
    public void StopPlaying()
    {
        _playing = false;
        WebAudioBridge.StopSource(_sourceKey);
    }

    /// <inheritdoc />
    public void Restart()
    {
        _offset = 0;
        StartPlaying();
    }

    /// <inheritdoc />
    public bool Playing
    {
        get
        {
            if (_disposed)
                return false;
            if (!_playing)
                return false;
            if (_looping)
                return true;
            return _clockSeconds() < _lengthSeconds + 0.15;
        }
        set
        {
            if (value)
                StartPlaying();
            else
                StopPlaying();
        }
    }

    private double _clockSeconds()
    {
        return _playClock.Elapsed.TotalSeconds;
    }

    /// <inheritdoc />
    public bool Looping
    {
        get => _looping;
        set
        {
            _looping = value;
            WebAudioBridge.SourceSetLoop(_sourceKey, value);
        }
    }

    /// <inheritdoc />
    public bool Global
    {
        get => _global;
        set
        {
            _global = value;
            WebAudioBridge.SourceSetGlobal(_sourceKey, value);
        }
    }

    /// <inheritdoc />
    public Vector2 Position
    {
        get => _position;
        set
        {
            if (float.IsNaN(value.X) || float.IsNaN(value.Y))
                return;
            if (value == _position)
                return;
            _position = value;
            WebAudioBridge.SourceSetPos(_sourceKey, value.X, value.Y);
        }
    }

    /// <inheritdoc />
    public float Pitch
    {
        get => _pitch;
        set
        {
            if (float.IsNaN(value) || value <= 0f)
                return;
            _pitch = value;
            WebAudioBridge.SourceSetPitch(_sourceKey, value);
        }
    }

    /// <inheritdoc />
    public float Volume
    {
        get => SharedAudioSystem.GainToVolume(Gain);
        set => Gain = SharedAudioSystem.VolumeToGain(value);
    }

    /// <inheritdoc />
    public float Gain
    {
        get => _gain;
        set
        {
            if (float.IsNaN(value))
                value = 0f;
            value = Math.Max(0f, value);
            if (Math.Abs(_gain - value) < 0.0001f)
                return;
            _gain = value;
            WebAudioBridge.SourceSetGain(_sourceKey, _gain);
        }
    }

    /// <inheritdoc />
    public float MaxDistance
    {
        get => _maxDistance;
        set
        {
            if (float.IsNaN(value) || value <= 0f)
                return;
            _maxDistance = value;
            PushDistance();
        }
    }

    /// <inheritdoc />
    public float RolloffFactor
    {
        get => _rolloffFactor;
        set
        {
            if (float.IsNaN(value) || value < 0f)
                return;
            _rolloffFactor = value;
            PushDistance();
        }
    }

    /// <inheritdoc />
    public float ReferenceDistance
    {
        get => _referenceDistance;
        set
        {
            if (float.IsNaN(value) || value < 0f)
                return;
            _referenceDistance = value;
            PushDistance();
        }
    }

    private void PushDistance()
    {
        WebAudioBridge.SourceSetDistance(_sourceKey, _referenceDistance, _maxDistance, _rolloffFactor);
    }

    /// <inheritdoc />
    public float Occlusion
    {
        get => _occlusion;
        set
        {
            if (float.IsNaN(value))
                return;
            if (Math.Abs(_occlusion - value) < 0.0001f)
                return;
            _occlusion = value;
            WebAudioBridge.SourceSetOcclusion(_sourceKey, value);
        }
    }

    /// <inheritdoc />
    public float PlaybackPosition
    {
        get
        {
            if (!_playing)
                return (float)Math.Clamp(_offset, 0, _lengthSeconds);
            var pos = _offset + _playClock.Elapsed.TotalSeconds;
            if (_looping && _lengthSeconds > 0)
                pos %= _lengthSeconds;
            else
                pos = Math.Min(pos, _lengthSeconds);
            return (float)pos;
        }
        set
        {
            value = Math.Max(0f, value);
            _offset = value;
            _playClock.Restart();
            if (_playing)
                WebAudioBridge.SourceSetPlaybackPosition(_sourceKey, value);
        }
    }

    /// <inheritdoc />
    public Vector2 Velocity
    {
        get => _velocity;
        set
        {
            if (float.IsNaN(value.X) || float.IsNaN(value.Y))
                return;
            if (value == _velocity)
                return;
            _velocity = value;
            WebAudioBridge.SourceSetVelocity(_sourceKey, value.X, value.Y);
        }
    }

    /// <inheritdoc />
    public void SetAuxiliary(IAuxiliaryAudio? audio)
    {
        // No EFX sends on the web path.
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        WebAudioBridge.DisposeSource(_sourceKey);
        _manager.RemoveSource(this);
    }
}
