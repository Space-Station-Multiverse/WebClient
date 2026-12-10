using Microsoft.JSInterop;

namespace SSMV.WebClient.Audio;

/// <summary>
/// C# interop bridge to the browser Web Audio module (<c>window.SSMVWebAudio</c>, implemented in
/// <c>wwwroot/ssmv.audio.js</c>). This is the audio-side counterpart of <c>WebGlBridge</c>: it owns
/// the JS-interop surface for audio buffers, playback sources, the listener and the MIDI soft-synth
/// that <see cref="WebAudioManager"/> / <see cref="WebMidiManager"/> drive.
///
/// All interop is defensive: any live JS runtime is required, and every call degrades to a no-op
/// (never an exception) so a missing/broken audio path can never take the game down. High-frequency
/// updates (listener pose, per-source gains/positions) are fire-and-forget; one-shot creations are
/// awaited only where a return value is needed.
/// </summary>
internal static class WebAudioBridge
{
    private static IJSRuntime? _js;

    public static bool IsReady => _js != null;

    public static void SetRuntime(IJSRuntime js)
    {
        _js = js;
    }

    private static void InvokeVoid(string method, params object?[] args)
    {
        if (_js is IJSInProcessRuntime sync)
            sync.InvokeVoid("SSMVWebAudio." + method, args);
        else
            _ = _js?.InvokeVoidAsync("SSMVWebAudio." + method, args);
    }

    private static async Task<bool> InvokeBoolAsync(string method, params object?[] args)
    {
        if (_js == null)
            return false;
        try
        {
            return await _js.InvokeAsync<bool>("SSMVWebAudio." + method, args);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<T?> InvokeValueAsync<T>(string method, params object?[] args)
    {
        if (_js == null)
            return default;
        try
        {
            return await _js.InvokeAsync<T>("SSMVWebAudio." + method, args);
        }
        catch
        {
            return default;
        }
    }

    internal static string StreamKey(int bufferId) => "s" + bufferId;
    private static int _nextSourceKey;
    internal static string NextSourceKey() => "src" + (++_nextSourceKey);
    private static int _nextSinkKey;
    internal static string NextSinkKey() => "midi" + (++_nextSinkKey);

    /// <summary>Idempotent: creates the AudioContext + master gain in JS (suspended until the first
    /// user gesture) with the configured master gain / mute-on-blur behaviour.</summary>
    public static async Task<bool> EnsureInitAsync(float masterGain, bool muteUnfocused, string distanceModel)
    {
        return await InvokeBoolAsync("init", new { masterGain, muteUnfocused, distanceModel });
    }

    public static Task<bool> ResumeAsync() => InvokeBoolAsync("resume");

    public static Task<bool> AvailableAsync() => InvokeBoolAsync("available");

    public static void SetMasterGain(float gain) => InvokeVoid("setMasterGain", gain);

    public static void SetMuteOnBlur(bool value) => InvokeVoid("setMuteOnBlur", value);

    public static void SetAttenuation(string mode) => InvokeVoid("setAttenuation", mode);

    public static void ListenerSetPos(float x, float y, float z) => InvokeVoid("listenerSetPos", x, y, z);
    public static void ListenerSetRotation(float angle) => InvokeVoid("listenerSetRotation", angle);

    /// <summary>Register a stream from C#-decoded interleaved PCM samples (raw audio only).</summary>
    public static void AttachPcm(int bufferId, int channels, int sampleRate, short[] samples)
        => InvokeVoid("attachPcm", StreamKey(bufferId), channels, sampleRate, samples);

    /// <summary>Register a stream from raw file bytes (ogg/wav), decoded by the browser.</summary>
    public static void DecodeBuffer(int bufferId, byte[] data)
        => InvokeVoid("decodeBuffer", StreamKey(bufferId), data);

    public static void ReleaseBuffer(int bufferId)
        => InvokeVoid("releaseBuffer", StreamKey(bufferId));

    public static void CreateSource(string sourceKey, int bufferId, bool global)
        => InvokeVoid("createSource", sourceKey, StreamKey(bufferId), global);

    public static void StartSource(string sourceKey, double offsetSeconds, double durationSeconds)
        => InvokeVoid("startSource", sourceKey, offsetSeconds, durationSeconds);

    public static void StopSource(string sourceKey) => InvokeVoid("stopSource", sourceKey);

    public static void DisposeSource(string sourceKey) => InvokeVoid("disposeSource", sourceKey);

    public static void SourceSetPitch(string sourceKey, float pitch) => InvokeVoid("sourceSetPitch", sourceKey, pitch);
    public static void SourceSetGain(string sourceKey, float gain) => InvokeVoid("sourceSetGain", sourceKey, gain);
    public static void SourceSetLoop(string sourceKey, bool loop) => InvokeVoid("sourceSetLoop", sourceKey, loop);
    public static void SourceSetGlobal(string sourceKey, bool global) => InvokeVoid("sourceSetGlobal", sourceKey, global);
    public static void SourceSetPos(string sourceKey, float x, float y) => InvokeVoid("sourceSetPos", sourceKey, x, y);
    public static void SourceSetVelocity(string sourceKey, float x, float y) => InvokeVoid("sourceSetVelocity", sourceKey, x, y);
    public static void SourceSetDistance(string sourceKey, float refD, float maxD, float rolloff) => InvokeVoid("sourceSetDistance", sourceKey, refD, maxD, rolloff);
    public static void SourceSetOcclusion(string sourceKey, float occl) => InvokeVoid("sourceSetOcclusion", sourceKey, occl);
    public static void SourceSetPlaybackPosition(string sourceKey, double seconds) => InvokeVoid("sourceSetPlaybackPosition", sourceKey, seconds);

    public static async Task<double> SourcePlaybackPositionAsync(string sourceKey)
    {
        if (_js == null)
            return 0d;
        try
        {
            return await _js.InvokeAsync<double>("SSMVWebAudio.sourcePlaybackPosition", sourceKey);
        }
        catch
        {
            return 0d;
        }
    }

    // ---- MIDI soft-synth sink ----

    public static void MidiCreateSink(string sinkKey, bool mono, bool global) => InvokeVoid("midiCreateSink", sinkKey, mono, global);
    public static void MidiDisposeSink(string sinkKey) => InvokeVoid("midiDisposeSink", sinkKey);
    public static void MidiNoteOn(string sinkKey, int channel, int key, int velocity) => InvokeVoid("midiNoteOn", sinkKey, channel, key, velocity);
    public static void MidiNoteOff(string sinkKey, int channel, int key) => InvokeVoid("midiNoteOff", sinkKey, channel, key);
    public static void MidiAllNotesOff(string sinkKey, int channel) => InvokeVoid("midiAllNotesOff", sinkKey, channel);
    public static void MidiControlChange(string sinkKey, int channel, int control, int value) => InvokeVoid("midiControlChange", sinkKey, channel, control, value);
    public static void MidiProgramChange(string sinkKey, int channel, int program) => InvokeVoid("midiProgramChange", sinkKey, channel, program);
    public static void MidiPitchBend(string sinkKey, int channel, int value) => InvokeVoid("midiPitchBend", sinkKey, channel, value);
    public static void MidiSystemReset(string sinkKey) => InvokeVoid("midiSystemReset", sinkKey);
    public static void MidiSetGain(string sinkKey, float gain) => InvokeVoid("midiSetGain", sinkKey, gain);
    public static void MidiSetPos(string sinkKey, float x, float y) => InvokeVoid("midiSetPos", sinkKey, x, y);
    public static void MidiSetDistance(string sinkKey, float refD, float maxD, float rolloff) => InvokeVoid("midiSetDistance", sinkKey, refD, maxD, rolloff);
    public static void MidiSetGlobal(string sinkKey, bool global) => InvokeVoid("midiSetGlobal", sinkKey, global);

    public static async Task<string> GetStateAsync()
    {
        var s = await InvokeValueAsync<string>("state");
        return s ?? "no-runtime";
    }
}
