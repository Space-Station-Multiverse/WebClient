#!/usr/bin/env python3
"""Smoke-test the web-client audio stack over CDP against a running Tools/serve.py instance.

Validates:
  1. The page boots with the audio overrides registered (no fatal wasm crash).
  2. window.SSMVWebAudio is present and functional (init, PCM buffer, source, MIDI sink).
  3. No captured page errors related to audio/boot.

Usage:
    python3 Tools/audio_smoke.py --web-url https://127.0.0.1:8891 [--query ?rendertest=1]
"""
import argparse, json, subprocess, sys, time, os, signal

sys.path.insert(0, os.path.dirname(os.path.realpath(__file__)))
from test_rendering import Browser  # noqa: E402

CAPTURE_SNIPPET = r"""
window.__smokeErrors = [];
(function () {
    var push = function (s) { try { window.__smokeErrors.push(String(s)); } catch (e) {} };
    window.addEventListener('error', function (e) { push('window.onerror: ' + (e && e.message)); });
    window.onunhandledrejection = function (e) { push('unhandledrejection: ' + (e && e.reason)); };
    var origErr = console.error;
    console.error = function () {
        var msg = Array.prototype.map.call(arguments, function (a) { return (a && a.stack) ? a.stack : String(a); }).join(' ');
        push('console.error: ' + msg.slice(0, 400));
        return origErr.apply(console, arguments);
    };
})();
"""


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--web-url", default="https://127.0.0.1:8891")
    ap.add_argument("--query", default="?rendertest=1")
    ap.add_argument("--timeout", type=int, default=240)
    args = ap.parse_args()

    port = 9222
    chrome = subprocess.Popen([
        "google-chrome",
        "--headless=new", "--no-sandbox", "--disable-gpu", "--disable-dev-shm-usage",
        "--ignore-certificate-errors", "--remote-debugging-port=%d" % port,
        "--remote-allow-origins=*",
        "about:blank",
    ], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(1.5)

    try:
        browser = Browser(port)
        browser.connect()
        browser.call("Page.enable", {"enabled": True})
        browser.call("Page.addScriptToEvaluateOnNewDocument", {"source": CAPTURE_SNIPPET})

        url = args.web_url.rstrip("/") + "/" + args.query
        print("[audio-smoke] navigating to", url)
        browser.call("Page.navigate", {"url": url})

        t0 = time.time()
        ok = False
        while time.time() - t0 < args.timeout:
            try:
                if browser.evaluate("!!window.DotNet && !!window.SSMVWebAudio"):
                    time.sleep(15.0)  # allow a boot/render cycle
                    ok = True
                    break
            except Exception:
                pass
            time.sleep(2)

        if not ok:
            print("[audio-smoke] FAIL: never saw window.DotNet + SSMVWebAudio ready")
            print("[audio-smoke] captured errors:", browser.evaluate("window.__smokeErrors"))
            return 2

        # 1) audio module state
        st = browser.evaluate("window.SSMVWebAudio.state()")
        print("[audio-smoke] audio state:", st)

        # 2) exercise the whole SFX path in-process
        ex = browser.evaluate("""(async () => {
            try {
                const ok = window.SSMVWebAudio.init({masterGain: 0.5, muteUnfocused: false, distanceModel: 'linear'});
                const avail = window.SSMVWebAudio.available();
                const sr = 44100, n = 441;
                const s = new Int16Array(n);
                for (let i = 0; i < n; i++) s[i] = (i % 441) < 40 ? 1000 : 0;
                const pa = window.SSMVWebAudio.attachPcm('smoketest', 1, sr, s);
                const cs = window.SSMVWebAudio.createSource('smokesrc', 'smoketest', false);
                const ss = window.SSMVWebAudio.startSource('smokesrc', 0, 0.1);
                window.SSMVWebAudio.sourceSetGain('smokesrc', 0.9);
                window.SSMVWebAudio.sourceSetPos('smokesrc', 1, 2);
                const done = await new Promise(r => setTimeout(r, 260));
                window.SSMVWebAudio.disposeSource('smokesrc');
                return {ok: ok && avail && pa && cs && ss, state: window.SSMVWebAudio.state()};
            } catch (e) { return {error: String(e)}; }
        })()""")
        print("[audio-smoke] SFX self-test:", ex)

        # 3) exercise the MIDI sink
        ex2 = browser.evaluate("""(() => {
            try {
                const mk = window.SSMVWebAudio.midiCreateSink('smokesink', false, true);
                const on = window.SSMVWebAudio.midiNoteOn('smokesink', 0, 60, 100);
                const bend = window.SSMVWebAudio.midiPitchBend('smokesink', 0, 8192);
                const off = window.SSMVWebAudio.midiNoteOff('smokesink', 0, 60);
                const stats = window.SSMVWebAudio.getStats();
                window.SSMVWebAudio.midiDisposeSink('smokesink');
                return {ok: mk && on && bend && off, stats: stats};
            } catch (e) { return {error: String(e)}; }
        })()""")
        print("[audio-smoke] MIDI self-test:", ex2)

        # 4) captured errors
        errors = browser.evaluate("window.__smokeErrors")
        print("[audio-smoke] captured errors (%d):" % len(errors or []))
        for e in errors or []:
            print("[audio-smoke]   -", e[:300])

        # 5) If this was a connect/full boot, wait briefly for the game to load audio (buffers or
        #    MIDI sinks) and report; this catches the engine WebAudioManager init path in action.
        if "--wait-audio" in sys.argv or args.query.startswith("?autoconnect"):
            t1 = time.time()
            last = ""
            while time.time() - t1 < 90:
                st = browser.evaluate("window.SSMVWebAudio.state()")
                if st != last:
                    print("[audio-smoke] audio activity:", st)
                    last = st
                stj = {}
                try:
                    stj = json.loads(st or "{}")
                except Exception:
                    pass
                if stj.get("buffers", 0) > 0 or stj.get("sinks", 0) > 0:
                    break
                time.sleep(3)

        relevant = [e for e in (errors or []) if any(k in e.lower() for k in
                    ("ssmvwebaudio", "web audio", "midi", "sawmill", "audio", "unhandled"))]
        return 0 if not relevant else 1
    finally:
        try:
            chrome.send_signal(signal.SIGTERM)
        except Exception:
            pass


if __name__ == "__main__":
    sys.exit(main())
