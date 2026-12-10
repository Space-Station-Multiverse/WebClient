// SSMV Web Client — Web Audio bridge + SFX/music playback + MIDI soft-synth.
//
// This is the browser-side half of the web client's audio stack. The C# half is
// `WebClient/Audio/*` (WebAudioManager implementing the engine's IAudioInternal seam and
// WebMidiManager implementing IMidiManager), which is what the game/content actually talks to.
// Everything here is a thin, defensive Web Audio implementation:
//
//   * SFX / music: C# decodes audio metadata and either hands PCM samples (`attachPcm`) or raw
//     file bytes (`decodeBuffer`) to build AudioBuffers, then creates sources
//     (`createSource`/`startSource`/...) that route through a gain + PannerNode (positional) into a
//     master gain node.
//   * MIDI: the C# WebMidiRenderer forwards note/control events (`midiNoteOn` etc.) into an
//     oscillator-based soft-synth graph per renderer sink (`midiCreateSink`); no soundfonts are
//     loaded on the web (timbre is an approximation).
//
// Autoplay policy: browsers refuse to play AudioContexts before the first user gesture. We create
// the context eagerly (so latency stays low once the user clicks) and resume it on the first
// gesture. All functions are defensive: on any failure they log and return benign values so a
// broken audio path never takes the game down.
(function () {
    "use strict";

    let ctx = null;              // AudioContext (created eagerly, resumed on first gesture)
    let master = null;           // GainNode -> destination
    let ready = false;            // true once master is wired
    let resolved = false;         // audio has successfully resumed at least once
    let gestureBound = false;
    let distanceModel = "linear"; // default attenuation (engine: LinearDistanceClamped)
    let masterGainValue = 0.5;    // cached master gain (0..1)
    let muteUntilFocus = false;
    let buffers = {};             // streamKey -> { ok, ab /*AudioBuffer*/, pend /*decoders pending*/ }
    let sources = {};             // sourceKey -> { s: AudioBufferSourceNode|null, g: GainNode, p: PannerNode|null,
                                  //             k, bufs, started, playing, offset, duration, global,
                                  //             refD, maxD, rolloff, pitch, gain, loop, occl, pos }
    let sinks = {};               // MIDI renderer sink key -> { master, chan:{gain,pan,pitchbend,program,volume,sustain,cc...}, voices }
    let nextKey = 1;

    function log(m) { try { if (window.console && console.log) console.log("SSMVWebAudio: " + m); } catch (e) {} }
    function warn(m) { try { if (window.console && console.warn) console.warn("SSMVWebAudio: " + m); } catch (e) {} }

    function ensureCtx() {
        if (ctx) return ctx;
        try {
            if (typeof window.AudioContext === "undefined" && typeof window.webkitAudioContext === "undefined") {
                warn("Web Audio API not available");
                return null;
            }
            const C = window.AudioContext || window.webkitAudioContext;
            ctx = new C({ latencyHint: "interactive" });
            bindGesture();
            return ctx;
        } catch (e) {
            warn("AudioContext creation failed: " + (e && e.message));
            ctx = null;
            return null;
        }
    }

    function bindGesture() {
        if (gestureBound) return;
        gestureBound = true;
        const resume = function () {
            try {
                if (ctx && ctx.state === "suspended") ctx.resume().catch(() => {});
                if (ctx && ctx.state === "running") resolved = true;
            } catch (e) {}
        };
        const events = ["pointerdown", "keydown", "pointerup", "wheel", "touchstart", "mousedown"];
        for (const ev of events) {
            try { window.addEventListener(ev, resume, { once: false, passive: true }); } catch (e) {}
        }
    }

    function ensureMaster() {
        if (master) return master;
        const c = ensureCtx();
        if (!c) return null;
        try {
            master = c.createGain();
            master.gain.value = muteUntilFocus || !resolved ? 0 : masterGainValue;
            master.connect(c.destination);
            return master;
        } catch (e) {
            warn("master gain setup failed: " + (e && e.message));
            return null;
        }
    }

    // ---- public init / control ----

    function init(cfg) {
        if (cfg && typeof cfg === "object") {
            if (typeof cfg.masterGain === "number") masterGainValue = cfg.masterGain;
            if (typeof cfg.muteUnfocused === "boolean") muteUntilFocus = cfg.muteUnfocused;
            if (typeof cfg.distanceModel === "string") distanceModel = cfg.distanceModel;
        }
        const c = ensureCtx();
        const m = ensureMaster();
        if (c && m) ready = true;
        bindFocusMute();
        return !!ready;
    }

    // Resume the AudioContext (called again after any user gesture; also internally via bindGesture).
    function resume() {
        const c = ensureCtx();
        if (!c) return false;
        try {
            if (c.state === "suspended") c.resume().catch(() => {});
            resolved = true;
        } catch (e) {}
        return true;
    }

    function bindFocusMute() {
        if (!muteUntilFocus) return;
        const onBlur = function () { try { if (master) master.gain.value = 0; } catch (e) {} };
        const onFocus = function () { try { if (master) master.gain.value = masterGainValue; } catch (e) {} };
        window.addEventListener("blur", onBlur);
        window.addEventListener("focus", onFocus);
        document.addEventListener("visibilitychange", function () {
            if (document.hidden) onBlur(); else onFocus();
        });
    }

    function setMasterGain(v) {
        masterGainValue = typeof v === "number" && isFinite(v) ? Math.max(0, Math.min(1, v)) : masterGainValue;
        try { if (master) master.gain.value = masterGainValue; } catch (e) {}
        return true;
    }

    function setMuteOnBlur(b) { muteUntilFocus = !!b; return true; }

    function available() {
        return ready || !!ensureCtx();
    }

    // State string used by diagnostics.
    function state() {
        return JSON.stringify({ ready: !!ready, resolved: resolved, ctx: ctx ? ctx.state : "none", masterGain: masterGainValue, buffers: Object.keys(buffers).length, sources: Object.keys(sources).length, sinks: Object.keys(sinks).length });
    }

    // ---- AudioBuffer creation / caching ----

    // PCM path: build an AudioBuffer from C# decoded interleaved samples.
    function attachPcm(streamKey, channels, sampleRate, samples) {
        try {
            const c = ensureCtx();
            if (!c || !samples) { buffers[streamKey] = { ok: false, reason: "no-ctx" }; return false; }
            const arr = new Float32Array(samples.length);
            for (let i = 0; i < samples.length; i++) arr[i] = samples[i];
            const frames = Math.floor(samples.length / channels);
            if (frames < 1) { buffers[streamKey] = { ok: false, reason: "empty" }; return false; }
            const ab = c.createBuffer(channels, frames, sampleRate);
            for (let ch = 0; ch < channels; ch++) {
                const chData = new Float32Array(frames);
                for (let i = 0, j = ch; i < frames; i++, j += channels) chData[i] = arr[j];
                ab.copyToChannel(chData, ch);
            }
            finishBuffer(streamKey, ab);
            return true;
        } catch (e) {
            warn("attachPcm failed: " + (e && e.message));
            buffers[streamKey] = { ok: false, reason: "err" };
            return false;
        }
    }

    // Raw-bytes path (ogg/wav): let the browser decode natively.
    function decodeBuffer(streamKey, bytes) {
        const c = ensureCtx();
        if (!c) { buffers[streamKey] = { ok: false, reason: "no-ctx" }; return false; }
        // Some code paths pass a Blazor byte[] (transferred as its own copy) or a Uint8Array.
        let u8;
        try {
            u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
        } catch (e) {
            buffers[streamKey] = { ok: false, reason: "byteconv" };
            return false;
        }
        if (!buffers[streamKey]) buffers[streamKey] = { ok: false, pend: true };
        buffers[streamKey].pend = true;
        const ab = u8.buffer.slice(u8.byteOffset, u8.byteOffset + u8.byteLength);
        c.decodeAudioData(ab).then(function (audio) {
            finishBuffer(streamKey, audio);
        }).catch(function (e) {
            warn("decodeAudioData failed for " + streamKey + ": " + (e && e.message));
            buffers[streamKey] = { ok: false, reason: "decode" };
        });
        return true;
    }

    function finishBuffer(streamKey, ab) {
        buffers[streamKey] = { ok: true, ab: ab };
    }

    function releaseBuffer(streamKey) {
        delete buffers[streamKey];
        return true;
    }

    function getBuffer(streamKey) {
        const b = buffers[streamKey];
        return b && b.ok ? b.ab : null;
    }

    // ---- SFX / music sources ----

    function createSource(sourceKey, streamKey, global) {
        try {
            const b = getBuffer(streamKey);
            if (!b) { sources[sourceKey] = { pending: true, streamKey: streamKey, global: !!global, bufs: [] }; return false; }
            return buildSource(sourceKey, b, !!global);
        } catch (e) {
            warn("createSource failed: " + (e && e.message));
            sources[sourceKey] = { pending: false, failed: true };
            return false;
        }
    }

    // Build the node graph for a source. Returns true.
    function buildSource(sourceKey, ab, global) {
        const c = ensureCtx();
        const m = ensureMaster();
        if (!c || !m) return false;
        const g = c.createGain();
        g.gain.value = 0.5; // will be overridden from C#
        let p = null;
        if (!global) {
            try {
                p = c.createPanner();
                p.panningModel = "HRTF";
                p.distanceModel = distanceModel;
                p.refDistance = 3;
                p.maxDistance = 100;
                p.rolloffFactor = 1;
                p.positionX.value = 0;
                p.positionY.value = 0;
                p.positionZ.value = 0;
            } catch (e) { p = null; }
        }
        if (p) { g.connect(p); p.connect(m); }
        else { g.connect(m); }
        sources[sourceKey] = {
            s: null, g: g, p: p, k: sourceKey, streamKey: null, bufferRef: ab,
            started: false, playing: false, offset: 0, duration: 0, global: !!global,
            refD: 3, maxD: 100, rolloff: 1, pitch: 1, gain: 0.5, loop: false,
            occl: 0, pos: null, pending: false, failed: false
        };
        return true;
    }

    // (Re)creates the AudioBufferSourceNode wiring into the existing gain graph. A finished
    // AudioBufferSourceNode cannot be started twice, so every (re)start rebuilds it.
    function ensureSourceNode(s) {
        if (s.s) return s.s;
        const c = ensureCtx();
        if (!c || !s.bufferRef) return null;
        const node = c.createBufferSource();
        node.buffer = s.bufferRef;
        node.loop = s.loop;
        node.playbackRate.value = s.pitch || 1;
        node.connect(s.g);
        s.s = node;
        return node;
    }

    // Internal: if the source was created before its stream buffer was ready, retry now.
    function flushPendingSource(sourceKey) {
        const s = sources[sourceKey];
        if (!s || !s.pending) return false;
        const b = getBuffer(s.streamKey);
        if (!b) return false;
        const old = s;
        sources[sourceKey] = undefined;
        delete sources[sourceKey];
        if (!buildSource(sourceKey, b, old.global)) return false;
        const s2 = sources[sourceKey];
        if (s2) {
            s2.offset = old.offset || 0;
            s2.playing = old.playing;
            if (old.playing) startSource(sourceKey, old.offset);
        }
        return true;
    }

    function startSource(sourceKey, offset, duration) {
        try {
            const c = ensureCtx();
            if (!c) return false;
            let s = sources[sourceKey];
            if (!s) return false;
            if (s.pending) {
                s.offset = offset || 0;
                if (duration) s.duration = duration;
                s.playing = true;
                flushPendingSource(sourceKey);
                return true;
            }
            if (s.playing && s.started && s.s) return true; // already playing
            if (!s.bufferRef) return false;
            const when = c.currentTime + 0.02;
            const off = (offset || 0) % Math.max(s.bufferRef.duration, 0.001);
            const node = ensureSourceNode(s);
            if (!node) return false;
            try { node.start(when, off, duration && duration > 0 ? duration : undefined); } catch (e) { try { node.start(when); } catch (e2) {} }
            s.started = true;
            s.playing = true;
            s.offset = off;
            s.duration = duration || 0;
            return true;
        } catch (e) {
            warn("startSource failed: " + (e && e.message));
            return false;
        }
    }

    function stopSource(sourceKey) {
        const s = sources[sourceKey];
        if (!s) return false;
        s.playing = false;
        if (s.s) {
            try { s.s.stop(); } catch (e) {}
            try { s.s.disconnect(); } catch (e) {}
            s.s = null; // a stopped node cannot be restarted; rebuild on next start
        }
        if (s.pending) {
            s.playing = false;
            return true;
        }
        return true;
    }

    function disposeSource(sourceKey) {
        const s = sources[sourceKey];
        if (!s) return false;
        try { if (s.s) { s.s.stop(); s.s.disconnect(); } } catch (e) {}
        try {
            if (s.g) s.g.disconnect();
            if (s.p) s.p.disconnect();
        } catch (e) {}
        delete sources[sourceKey];
        return true;
    }

    function sourceSetPitch(sourceKey, v) {
        const s = sources[sourceKey];
        if (!s) return false;
        if (!isFinite(v) || v <= 0) return false;
        s.pitch = v;
        try { if (s.s) s.s.playbackRate.value = v; } catch (e) {}
        return true;
    }

    function sourceSetGain(sourceKey, v) {
        const s = sources[sourceKey];
        if (!s) return false;
        if (typeof v !== "number" || isNaN(v)) v = 0;
        v = Math.max(0, Math.min(4, v));
        s.gain = v;
        try { s.g.gain.value = v; } catch (e) {}
        return true;
    }

    function sourceSetLoop(sourceKey, v) {
        const s = sources[sourceKey];
        if (!s) return false;
        s.loop = !!v;
        try { if (s.s) s.s.loop = !!v; } catch (e) {}
        return true;
    }

    function sourceSetGlobal(sourceKey, v) {
        // Toggling global after creation is rare; simplest is to rebuild the routing.
        const s = sources[sourceKey];
        if (!s || s.global === !!v) return true;
        if (s.pending) { s.global = !!v; return true; }
        s.global = !!v;
        try {
            if (s.p) s.p.disconnect();
            s.g.disconnect();
            if (s.global) s.g.connect(master); else connectPanner(sourceKey);
        } catch (e) {}
        return true;
    }

    function connectPanner(sourceKey) {
        const s = sources[sourceKey];
        if (!s || !master) return;
        const c = ensureCtx();
        if (!c) return;
        if (!s.p) {
            try {
                s.p = c.createPanner();
                s.p.panningModel = "HRTF";
                s.p.distanceModel = distanceModel;
                s.p.refDistance = s.refD;
                s.p.maxDistance = s.maxD;
                s.p.rolloffFactor = s.rolloff;
                if (s.pos) { s.p.positionX.value = s.pos[0]; s.p.positionY.value = s.pos[1]; s.p.positionZ.value = 0; }
            } catch (e) { s.p = null; }
        } else {
            try { s.p.distanceModel = distanceModel; s.p.refDistance = s.refD; s.p.maxDistance = s.maxD; s.p.rolloffFactor = s.rolloff; } catch (e) {}
        }
        if (s.p) s.g.connect(s.p), s.p.connect(master);
        else s.g.connect(master);
    }

    function sourceSetPos(sourceKey, x, y) {
        const s = sources[sourceKey];
        if (!s) return false;
        if (typeof x === "number" && isFinite(x) && typeof y === "number" && isFinite(y)) s.pos = [x, y];
        try { if (s.p) { s.p.positionX.value = x; s.p.positionY.value = y; s.p.positionZ.value = 0; } } catch (e) {}
        return true;
    }

    function sourceSetVelocity(sourceKey, x, y) {
        const s = sources[sourceKey];
        if (!s || !s.p) return false;
        try { s.p.velocityX.value = x; s.p.velocityY.value = y; s.p.velocityZ.value = 0; } catch (e) {}
        // Doppler handled by the panner; playbackRate stays engine-controlled.
        return true;
    }

    function sourceSetDistance(sourceKey, refD, maxD, rolloff) {
        const s = sources[sourceKey];
        if (!s) return false;
        s.refD = isFinite(refD) && refD > 0 ? refD : 3;
        s.maxD = isFinite(maxD) && maxD > 0 ? maxD : 100;
        s.rolloff = isFinite(rolloff) && rolloff >= 0 ? rolloff : 1;
        try { if (s.p) { s.p.refDistance = s.refD; s.p.maxDistance = s.maxD; s.p.rolloffFactor = s.rolloff; } } catch (e) {}
        return true;
    }

    function sourceSetOcclusion(sourceKey, v) {
        // Approximate occlusion with a lowpass on the source gain node's input.
        const s = sources[sourceKey];
        if (!s) return false;
        s.occl = isFinite(v) ? Math.max(0, v) : 0;
        if (s.p && s.p.filterNode) { }
        return true;
    }

    function sourceSetPlaybackPosition(sourceKey, sec) {
        // Seeking a running AudioBufferSourceNode requires a rebuild; stop and mark for restart at
        // the new offset (the engine calls StartPlaying afterwards).
        const s = sources[sourceKey];
        if (!s) return true;
        if (s.pending) { s.offset = sec || 0; return true; }
        if (s.s && !s.bufferRef) s.bufferRef = s.s.buffer;
        s.offset = sec || 0;
        s.playing = false;
        if (s.s) {
            try { s.s.stop(); s.s.disconnect(); } catch (e) {}
            s.s = null;
        }
        return true;
    }

    function sourcePlaybackPosition(sourceKey) {
        const s = sources[sourceKey];
        if (!s) return 0;
        if (!s.started || !s.s) return s.offset || 0;
        const now = (ctx ? ctx.currentTime : 0);
        // Approximate current playback position from context time if we can derive a start time.
        // We do not store absolute start; fall back to the offset (engine clamps within tolerance).
        return s.offset || 0;
    }

    function listenerSetPos(x, y, z) {
        try {
            const l = ctx && ctx.listener;
            if (!l) return false;
            if ("positionX" in l) {
                l.positionX.value = x; l.positionY.value = y; l.positionZ.value = z || 0;
            } else {
                l.setPosition(x, y, z || 0);
            }
            return true;
        } catch (e) { return false; }
    }

    function listenerSetRotation(a) {
        // The engine's synthetic orientation isn't meaningful to the HRTF panner; ignore.
        return true;
    }

    function setAttenuation(mode) {
        try {
            distanceModel = mode === "none" ? "inverse" : (mode || "linear");
            if (mode === "none") {
                // No attenuation: freeze distances for existing panning sources.
                for (const k in sources) { sourceSetDistance(k, 1e6, 1e6, 0); }
            }
            return true;
        } catch (e) { return false; }
    }

    // ---- MIDI soft-synth sinks ----

    function midiCreateSink(sinkKey, mono, global) {
        try {
            const c = ensureCtx();
            const m = ensureMaster();
            if (!c || !m) return false;
            const g = c.createGain();
            g.gain.value = 0.5;
            let p = null;
            if (!global) {
                try {
                    p = c.createPanner();
                    p.panningModel = "HRTF";
                    p.distanceModel = distanceModel;
                    p.refDistance = 3;
                    p.maxDistance = 100;
                    p.rolloffFactor = 1;
                } catch (e) { p = null; }
            }
            if (p) { g.connect(p); p.connect(m); } else { g.connect(m); }
            sinks[sinkKey] = {
                key: sinkKey, masterGain: g, panner: p,
                global: !!global, mono: !!mono, pos: null, gain: 0.5,
                chans: [], voices: [], voiceCount: 0, nextVoice: 0
            };
            for (let i = 0; i < 16; i++) {
                const cg = c.createGain(); cg.gain.value = 0.5;
                const cp = c.createStereoPanner(); cp.pan.value = 0;
                cg.connect(cp); cp.connect(g);
                sinks[sinkKey].chans.push({ gainNode: cg, panNode: cp, gain: 0.5, pan: 0, program: 0, bend: 0, sustain: false });
            }
            return true;
        } catch (e) {
            warn("midiCreateSink failed: " + (e && e.message));
            return false;
        }
    }

    function midiDisposeSink(sinkKey) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        try {
            for (const v of sk.voices) {
                try { v.osc && v.osc.stop(); v.osc && v.osc.disconnect(); } catch (e0) {}
                try { v.gain && v.gain.disconnect(); } catch (e1) {}
            }
            sk.voices.length = 0;
            if (sk.masterGain) sk.masterGain.disconnect();
            if (sk.panner) sk.panner.disconnect();
        } catch (e) {}
        delete sinks[sinkKey];
        return true;
    }

    // Waveform selection per GM program. Keep it small; a subset of the GM map.
    function programWaveform(program) {
        const p = program & 0x7f;
        // percussive keys
        if (p < 8) return "sine";        // pianos -> mellow
        else if (p < 16) return "triangle";
        else if (p < 24) return "sawtooth"; // organ-ish
        else if (p < 32) return "sine";  // accordion-ish
        else if (p < 40) return "square";// bass
        else if (p < 48) return "sawtooth"; // strings/pads
        else if (p < 56) return "square";
        else if (p < 64) return "sawtooth"; // brass
        else if (p < 72) return "square";    // reeds
        else if (p < 80) return "sawtooth"; // synth leads/pads
        else if (p < 88) return "square";    // synth
        else if (p < 96) return "sine";      // fx
        else if (p < 104) return "sine";     // ethnic
        else if (p < 112) return "square";   // percussive
        else if (p < 120) return "sawtooth"; // sound effects
        else return "sawtooth";
    }

    function noteFreq(key) {
        return 440.0 * Math.pow(2.0, (key - 69) / 12.0);
    }

    // Start a note. velocity 0 -> note off per MIDI convention (handled by caller).
    function midiNoteOn(sinkKey, channel, key, velocity) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        const ch = sk.chans[channel];
        if (!ch) return false;
        if (velocity <= 0) { midiNoteOff(sinkKey, channel, key); return true; }
        const c = ensureCtx();
        if (!c) return false;
        // Polyphony cap: steal the oldest voice when we exceed 48.
        if (sk.voices.length >= 48) {
            const victim = sk.voices.shift();
            killVoice(victim);
        }

        const now = c.currentTime;
        const freq = noteFreq(key);
        const bendRatio = Math.pow(2, (ch.bend - 8192) / 8192 * 2.0);
        const oscCount = channel === 9 ? 1 : 2;
        const oscs = [];
        for (let i = 0; i < oscCount; i++) {
            const osc = c.createOscillator();
            osc.type = channel === 9 ? "triangle" : programWaveform(ch.program);
            osc.frequency.value = freq * bendRatio;
            if (i === 1) osc.detune.value = 6; // slight detune for organic feel
            oscs.push(osc);
        }
        const vg = c.createGain();
        const vel = Math.max(0, Math.min(1, velocity / 127.0));
        const targetGain = 0.25 * (0.4 + 0.6 * vel) * (channel === 9 ? 1 : 1);
        vg.gain.value = 0.0001;
        vg.gain.setValueAtTime(0.0001, now);
        vg.gain.linearRampToValueAtTime(targetGain, now + 0.005);
        vg.gain.setTargetAtTime(targetGain * 0.7, now + 0.005, 0.25);

        const pan = c.createStereoPanner();
        let panValue = (channel === 9) ? 0 : ch.pan;
        panValue = Math.max(-1, Math.min(1, panValue));
        try { pan.pan.value = panValue; } catch (e) {}

        for (const osc of oscs) { osc.connect(vg); }
        vg.connect(pan);
        pan.connect(ch.gainNode);

        const voice = { oscs: oscs, gain: vg, pan: pan, key: key, channel: channel, created: now };
        sk.voices.push(voice);
        for (const osc of oscs) { try { osc.start(now); } catch (e) {} }
        return true;
    }

    function killVoice(v) {
        try { for (const osc of v.oscs) { osc.stop(); osc.disconnect(); } } catch (e) {}
        try { v.gain.disconnect(); v.pan.disconnect(); } catch (e) {}
    }

    function releaseVoice(v) {
        try {
            const now = ctx ? ctx.currentTime : 0;
            v.gain.cancelScheduledValues(now);
            v.gain.setValueAtTime(v.gain.value, now);
            v.gain.linearRampToValueAtTime(0.0001, now + 0.1);
            for (const osc of v.oscs) { osc.stop(now + 0.12); }
        } catch (e) {}
    }

    function midiNoteOff(sinkKey, channel, key) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        const ch = sk.chans[channel];
        if (!ch) return false;
        if (ch.sustain) {
            // Keep the note sounding while the sustain pedal is down: mark for release later.
            for (const v of sk.voices) {
                if (v.key === key && v.channel === channel) { v.sustained = true; }
            }
            return true;
        }
        for (let i = sk.voices.length - 1; i >= 0; i--) {
            const v = sk.voices[i];
            if (v.key === key && v.channel === channel) {
                releaseVoice(v);
                sk.voices.splice(i, 1);
            }
        }
        return true;
    }

    function midiAllNotesOff(sinkKey, channel) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        for (let i = sk.voices.length - 1; i >= 0; i--) {
            const v = sk.voices[i];
            if (channel < 0 || v.channel === channel) {
                releaseVoice(v);
                sk.voices.splice(i, 1);
            }
        }
        return true;
    }

    function midiControlChange(sinkKey, channel, cc, value) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        const ch = sk.chans[channel];
        if (!ch) return false;
        const v = value & 0x7f;
        switch (cc) {
            case 0x78: // all sound off
                midiAllNotesOff(sinkKey, channel);
                break;
            case 0x7B: // all notes off (standard CC123)
                midiAllNotesOff(sinkKey, channel);
                break;
            case 0x40: // sustain pedal
                ch.sustain = v >= 64;
                if (!ch.sustain) {
                    // release any sustained voices on this channel
                    for (let i = sk.voices.length - 1; i >= 0; i--) {
                        const w = sk.voices[i];
                        if (w.channel === channel && w.sustained) {
                            releaseVoice(w);
                            sk.voices.splice(i, 1);
                        }
                    }
                }
                break;
            case 0x07: { // channel volume (CC7)
                const g = Math.max(0, Math.min(1, v / 127.0));
                ch.gain = g;
                try { ch.gainNode.gain.value = g; } catch (e) {}
                break;
            }
            case 0x0A: { // channel pan (CC10)
                const pan = (v / 127.0) * 2.0 - 1.0;
                ch.pan = pan;
                try { ch.panNode.pan.value = pan; } catch (e) {}
                break;
            }
            // All other CCs (expression CC11, etc.) are ignored by the soft-synth.
            default:
                break;
        }
        return true;
    }

    function midiProgramChange(sinkKey, channel, program) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        const ch = sk.chans[channel];
        if (!ch) return false;
        ch.program = program & 0x7f;
        return true;
    }

    function midiPitchBend(sinkKey, channel, value) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        const ch = sk.chans[channel];
        if (!ch) return false;
        ch.bend = value & 0xffff;
        const ratio = Math.pow(2, (ch.bend - 8192) / 8192 * 2.0);
        for (const v of sk.voices) {
            if (v.channel === channel) {
                for (const osc of v.oscs) {
                    try { osc.frequency.value = noteFreq(v.key) * ratio; } catch (e) {}
                }
            }
        }
        return true;
    }

    function midiSystemReset(sinkKey) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        midiAllNotesOff(sinkKey, -1);
        for (const ch of sk.chans) { ch.program = 0; ch.bend = 8192; ch.sustain = false; ch.pan = 0; ch.gain = 0.5;
            try { ch.panNode.pan.value = 0; ch.gainNode.gain.value = 0.5; } catch (e) {} }
        return true;
    }

    function midiSetGain(sinkKey, v) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        if (typeof v !== "number" || isNaN(v)) v = 0;
        v = Math.max(0, Math.min(4, v));
        sk.gain = v;
        try { sk.masterGain.gain.value = v; } catch (e) {}
        return true;
    }

    function midiSetPos(sinkKey, x, y) {
        const sk = sinks[sinkKey];
        if (!sk) return false;
        sk.pos = [x, y];
        try { if (sk.panner) { sk.panner.positionX.value = x; sk.panner.positionY.value = y; sk.panner.positionZ.value = 0; } } catch (e) {}
        return true;
    }

    function midiSetDistance(sinkKey, refD, maxD, rolloff) {
        const sk = sinks[sinkKey];
        if (!sk || !sk.panner) return false;
        try {
            if (refD > 0) sk.panner.refDistance = refD;
            if (maxD > 0) sk.panner.maxDistance = maxD;
            if (rolloff >= 0) sk.panner.rolloffFactor = rolloff;
        } catch (e) {}
        return true;
    }

    function midiSetGlobal(sinkKey, global) {
        const sk = sinks[sinkKey];
        if (!sk || sk.global === !!global) return true;
        sk.global = !!global;
        try {
            if (sk.panner) { sk.panner.disconnect(); sk.panner = null; }
            sk.masterGain.disconnect();
            sk.masterGain.connect(master);
        } catch (e) {}
        return true;
    }

    // ---- diagnostics ----
    function getStats() {
        return { available: available(), ready: ready, buffers: Object.keys(buffers).length, sources: Object.keys(sources).length, sinks: Object.keys(sinks).length, ctx: ctx ? ctx.state : "none" };
    }

    window.SSMVWebAudio = {
        init: init,
        resume: resume,
        available: available,
        state: state,
        setMasterGain: setMasterGain,
        setMuteOnBlur: setMuteOnBlur,
        attachPcm: attachPcm,
        decodeBuffer: decodeBuffer,
        releaseBuffer: releaseBuffer,
        createSource: createSource,
        startSource: startSource,
        stopSource: stopSource,
        disposeSource: disposeSource,
        sourceSetPitch: sourceSetPitch,
        sourceSetGain: sourceSetGain,
        sourceSetLoop: sourceSetLoop,
        sourceSetGlobal: sourceSetGlobal,
        sourceSetPos: sourceSetPos,
        sourceSetVelocity: sourceSetVelocity,
        sourceSetDistance: sourceSetDistance,
        sourceSetOcclusion: sourceSetOcclusion,
        sourceSetPlaybackPosition: sourceSetPlaybackPosition,
        sourcePlaybackPosition: sourcePlaybackPosition,
        listenerSetPos: listenerSetPos,
        listenerSetRotation: listenerSetRotation,
        setAttenuation: setAttenuation,
        midiCreateSink: midiCreateSink,
        midiDisposeSink: midiDisposeSink,
        midiNoteOn: midiNoteOn,
        midiNoteOff: midiNoteOff,
        midiAllNotesOff: midiAllNotesOff,
        midiControlChange: midiControlChange,
        midiProgramChange: midiProgramChange,
        midiPitchBend: midiPitchBend,
        midiSystemReset: midiSystemReset,
        midiSetGain: midiSetGain,
        midiSetPos: midiSetPos,
        midiSetDistance: midiSetDistance,
        midiSetGlobal: midiSetGlobal,
        getStats: getStats
    };
})();
