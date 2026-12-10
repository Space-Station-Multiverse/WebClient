using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.Audio.Effects;
using Robust.Shared.Audio.Sources;
using Robust.Shared.Audio.Systems;

namespace SSMV.WebClient.Audio;

/// <summary>
/// Web Audio <see cref="IBufferedAudioSource"/>. The desktop MIDI renderer streams synthesized PCM
/// into a buffered OpenAL source; on the web the MIDI renderer's soft-synth lives in the browser
/// and is driven directly (no PCM round-trip), so this type exists only to satisfy the engine's
/// <see cref="IMidiRenderer.Source"/> contract: it stores the spatial/gain parameters the engine
/// manipulates and holds written PCM chunks in memory. It is intentionally harmless and never
/// sounds on its own.
/// </summary>
internal sealed class WebBufferedAudioSource : IBufferedAudioSource
{
    public int SampleRate { get; set; } = 44100;

    private bool _disposed;
    private bool _playing;
    private bool _global;
    private bool _looping;
    private float _gain = 1f;
    private float _pitch = 1f;
    private float _offset;
    private float _maxDistance = 100f;
    private float _referenceDistance = 6f;
    private float _rolloffFactor = 1f;
    private float _occlusion;
    private Vector2 _position;
    private Vector2 _velocity;

    private readonly List<Array> _chunks = new();

    /// <inheritdoc />
    public void Pause() => _playing = false;

    /// <inheritdoc />
    public void StartPlaying() => _playing = true;

    /// <inheritdoc />
    public void StopPlaying() => _playing = false;

    /// <inheritdoc />
    public void Restart() => _playing = true;

    /// <inheritdoc />
    public bool Playing
    {
        get => _playing;
        set => _playing = value;
    }

    /// <inheritdoc />
    public bool Looping
    {
        get => _looping;
        set => _looping = value;
    }

    /// <inheritdoc />
    public bool Global
    {
        get => _global;
        set => _global = value;
    }

    /// <inheritdoc />
    public Vector2 Position
    {
        get => _position;
        set => _position = value;
    }

    /// <inheritdoc />
    public float Pitch
    {
        get => _pitch;
        set => _pitch = value;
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
        set => _gain = Math.Max(0f, value);
    }

    /// <inheritdoc />
    public float MaxDistance
    {
        get => _maxDistance;
        set => _maxDistance = value;
    }

    /// <inheritdoc />
    public float RolloffFactor
    {
        get => _rolloffFactor;
        set => _rolloffFactor = value;
    }

    /// <inheritdoc />
    public float ReferenceDistance
    {
        get => _referenceDistance;
        set => _referenceDistance = value;
    }

    /// <inheritdoc />
    public float Occlusion
    {
        get => _occlusion;
        set => _occlusion = value;
    }

    /// <inheritdoc />
    public float PlaybackPosition
    {
        get => _offset;
        set => _offset = value;
    }

    /// <inheritdoc />
    public Vector2 Velocity
    {
        get => _velocity;
        set => _velocity = value;
    }

    /// <inheritdoc />
    public void SetAuxiliary(IAuxiliaryAudio? audio)
    {
    }

    public int GetNumberOfBuffersProcessed()
    {
        return 0;
    }

    public void GetBuffersProcessed(Span<int> handles)
    {
        if (handles.Length > 0)
            handles[0] = 0;
    }

    public void WriteBuffer(int handle, ReadOnlySpan<ushort> data)
    {
        _chunks.Add(data.ToArray());
    }

    public void WriteBuffer(int handle, ReadOnlySpan<float> data)
    {
        _chunks.Add(data.ToArray());
    }

    public void QueueBuffers(ReadOnlySpan<int> handles)
    {
    }

    public void EmptyBuffers()
    {
        _chunks.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _chunks.Clear();
    }
}
