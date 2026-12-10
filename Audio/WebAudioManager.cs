using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Robust.Client.Audio;
using Robust.Client.Graphics;
using Robust.Shared;
using Robust.Shared.Audio;
using Robust.Shared.Audio.AudioLoading;
using Robust.Shared.Audio.Sources;
using Robust.Shared.Configuration;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Maths;

namespace SSMV.WebClient.Audio;

/// <summary>
/// Browser Web Audio implementation of the engine's <see cref="IAudioInternal"/> seam (the audio
/// interface that <c>Robust.Client.Audio.AudioSystem</c> and the game's sound effects, music,
/// ambience and lobby tracks go through). Replaces the no-op <c>HeadlessAudioManager</c> that the
/// web boot otherwise registers.
///
/// Audio streams are loaded by the engine's own managed decoders for metadata; the PCM itself is
/// handed to the browser Web Audio context (native <c>decodeAudioData</c> for ogg/wav, direct PCM
/// for raw streams) and played back through real Web Audio nodes. Everything is best-effort and
/// never throws, so a silent/missing audio path cannot take the game down.
/// </summary>
internal sealed class WebAudioManager : IAudioInternal
{
    [Dependency] private readonly Robust.Shared.Configuration.IConfigurationManager _cfg = default!;
    [Dependency] private readonly ILogManager _logMan = default!;

    private ISawmill _sawmill = default!;

    private readonly List<WeakReference<WebAudioSource>> _sources = new();
    private int _nextBufferId;

    private Attenuation _attenuation = Attenuation.LinearDistanceClamped;

    private readonly IReadOnlyList<string> _devices = new[]
    {
        "Web Audio (browser default)"
    };

    public float BaseGain { get; private set; } = 1f;

    public float FadeGain { get; private set; } = 1f;

    /// <inheritdoc />
    public void InitializePostWindowing()
    {
        _sawmill = _logMan.GetSawmill("clyde.oal");

        // Fire-and-forget: create the AudioContext (suspended until the first user gesture) and
        // apply the master-volume / mute-on-blur / attenuation config. Existing-future sources are
        // unaffected if JS is not reachable yet.
        _ = InitializeAudioAsync();

        // Follow the master-volume cvar like the desktop AudioManager does.
        try
        {
            _cfg.OnValueChanged(CVars.AudioMasterVolume, SetMasterGain);
        }
        catch (Exception e)
        {
            _sawmill.Warning($"Unable to subscribe to {nameof(CVars.AudioMasterVolume)}: {e.Message}");
        }
    }

    private async System.Threading.Tasks.Task InitializeAudioAsync()
    {
        try
        {
            var master = 1f;
            var muteUnfocused = false;
            var model = AttenuationModel(_attenuation);
            try
            {
                master = _cfg.GetCVar(CVars.AudioMasterVolume);
                muteUnfocused = _cfg.GetCVar(CVars.AudioMuteUnfocused);
                model = AttenuationModel((Attenuation)_cfg.GetCVar(CVars.AudioAttenuation));
            }
            catch
            {
                // cvars not registered yet (fast test paths); keep defaults
            }

            await WebAudioBridge.EnsureInitAsync(master, muteUnfocused, model);
            WebAudioBridge.SetMasterGain(master);
        }
        catch (Exception e)
        {
            _sawmill?.Warning($"Web audio init failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static string AttenuationModel(Attenuation attenuation) => attenuation switch
    {
        Attenuation.NoAttenuation => "none",
        Attenuation.InverseDistance or Attenuation.InverseDistanceClamped => "inverse",
        Attenuation.ExponentDistance or Attenuation.ExponentDistanceClamped => "exponential",
        _ => "linear",
    };

    /// <inheritdoc />
    public void Shutdown()
    {
        StopAllAudio();
    }

    /// <inheritdoc />
    public void FlushALDisposeQueues()
    {
        // Web Audio has no cross-thread disposal queues to flush.
    }

    /// <inheritdoc />
    public void FrameUpdate(float frameTime)
    {
        // The desktop performs a short fade of the master gain here while (un)focusing; the browser
        // side handles mute-on-blur directly, and master gain is applied immediately on set.
    }

    /// <inheritdoc />
    public IAudioSource CreateAudioSource(AudioStream stream)
    {
        try
        {
            var source = new WebAudioSource(this, stream);
            _sources.Add(new WeakReference<WebAudioSource>(source));
            return source;
        }
        catch (Exception e)
        {
            _sawmill?.Error($"Failed to create web audio source: {e.Message}");
            return DummyAudioSource.Instance;
        }
    }

    /// <inheritdoc />
    public IBufferedAudioSource? CreateBufferedAudioSource(int buffers, bool floatAudio = false)
    {
        return new WebBufferedAudioSource();
    }

    public IReadOnlyList<string> GetAudioDevices()
    {
        return _devices;
    }

    public string? GetDefaultAudioDevice()
    {
        return _devices[0];
    }

    /// <inheritdoc />
    public AudioStream LoadAudioOggVorbis(Stream stream, string? name = null)
    {
        var raw = ReadAll(stream);
        using var ms = new MemoryStream(raw, writable: false);
        var metadata = AudioLoaderOgg.LoadAudioMetadata(ms);
        var id = _nextBufferId++;
        WebAudioBridge.DecodeBuffer(id, raw);
        return new AudioStream(this, id, new ClydeHandle(id), metadata.Length, metadata.ChannelCount, name,
            metadata.Title, metadata.Artist);
    }

    /// <inheritdoc />
    public AudioStream LoadAudioWav(Stream stream, string? name = null)
    {
        var raw = ReadAll(stream);
        using var ms = new MemoryStream(raw, writable: false);
        var metadata = AudioLoaderWav.LoadAudioMetadata(ms);
        var id = _nextBufferId++;
        WebAudioBridge.DecodeBuffer(id, raw);
        return new AudioStream(this, id, new ClydeHandle(id), metadata.Length, metadata.ChannelCount, name,
            metadata.Title, metadata.Artist);
    }

    /// <inheritdoc />
    public AudioStream LoadAudioRaw(ReadOnlySpan<short> samples, int channels, int sampleRate, string? name = null)
    {
        var id = _nextBufferId++;
        var length = TimeSpan.FromSeconds((double)samples.Length / channels / sampleRate);
        WebAudioBridge.AttachPcm(id, channels, sampleRate, samples.ToArray());
        return new AudioStream(this, id, new ClydeHandle(id), length, channels, name);
    }

    private static byte[] ReadAll(Stream stream)
    {
        if (stream is MemoryStream mem && mem.TryGetBuffer(out var segment))
            return segment.ToArray();

        using var dst = new MemoryStream((int)Math.Min(stream.Length, int.MaxValue));
        stream.CopyTo(dst);
        return dst.ToArray();
    }

    /// <inheritdoc />
    void IAudioInternal.Remove(AudioStream stream)
    {
        WebAudioBridge.ReleaseBuffer(stream.BufferId);
    }

    /// <inheritdoc />
    public void StopAllAudio()
    {
        foreach (var reference in _sources)
        {
            if (reference.TryGetTarget(out var source))
                source.StopPlaying();
        }
    }

    internal void RemoveSource(WebAudioSource source)
    {
        _sources.RemoveAll(reference => !reference.TryGetTarget(out var target) || ReferenceEquals(target, source));
    }

    /// <inheritdoc />
    public void SetVelocity(Vector2 velocity)
    {
        // Web Audio PannerNode pages per-source velocity; the listener has none. Nothing to do.
    }

    /// <inheritdoc />
    public void SetPosition(Vector2 position)
    {
        LastListenerPosition = position;
        WebAudioBridge.ListenerSetPos(position.X, position.Y, _zOffset);
    }

    private float _zOffset;

    /// <inheritdoc />
    public void SetRotation(Angle angle)
    {
        WebAudioBridge.ListenerSetRotation((float)angle.Theta);
    }

    /// <inheritdoc />
    public void SetAttenuation(Attenuation attenuation)
    {
        _attenuation = attenuation;
        WebAudioBridge.SetAttenuation(AttenuationModel(attenuation));
    }

    /// <inheritdoc />
    public void SetDopplerFactor(float factor)
    {
        // Not implemented on the Web Audio path.
    }

    /// <inheritdoc />
    public void SetZOffset(float f)
    {
        _zOffset = f;
        WebAudioBridge.ListenerSetPos(LastListenerPosition.X, LastListenerPosition.Y, _zOffset);
    }

    public Vector2 LastListenerPosition { get; private set; }

    /// <inheritdoc />
    public void _checkAlError(string callerMember = "", int callerLineNumber = -1)
    {
    }

    /// <inheritdoc />
    public float GetAttenuationGain(float distance, float rolloffFactor, float referenceDistance, float maxDistance)
    {
        switch (_attenuation)
        {
            case Attenuation.LinearDistance:
                return 1 - rolloffFactor * (distance - referenceDistance) / (maxDistance - referenceDistance);
            case Attenuation.LinearDistanceClamped:
                distance = MathF.Max(referenceDistance, MathF.Min(distance, maxDistance));
                return 1 - rolloffFactor * (distance - referenceDistance) / (maxDistance - referenceDistance);
            default:
                return 1f;
        }
    }

    /// <inheritdoc />
    public void SetMasterGain(float newGain)
    {
        if (newGain < 0f)
            newGain = 0f;

        BaseGain = newGain;
        WebAudioBridge.SetMasterGain(newGain);
    }
}
