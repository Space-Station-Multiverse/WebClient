#!/usr/bin/env python3
"""GPU rendering checks. Requires Chrome and Python's websocket-client package.

Usage: python3 WebClient/Tools/test_rendering.py --web-url https://127.0.0.1:8891
The published app must be served with Tools/serve.py. Without --web-url, only the JS bridge is tested.
Add --movement to also join the game and check repeated nine-tile southward trips from spawn.
"""
import argparse
import functools
import http.server
import json
from pathlib import Path
import subprocess
import tempfile
import threading
import time
import urllib.request

import websocket


class Browser:
    def __init__(self, port):
        self.port = port
        self.ws = None
        self.sequence = 0

    def connect(self):
        targets = json.load(urllib.request.urlopen(f"http://127.0.0.1:{self.port}/json"))
        page = next(t for t in targets if t["type"] == "page")
        self.ws = websocket.create_connection(page["webSocketDebuggerUrl"], timeout=120)

    def call(self, method, params=None):
        self.sequence += 1
        self.ws.send(json.dumps({"id": self.sequence, "method": method, "params": params or {}}))
        while True:
            reply = json.loads(self.ws.recv())
            if reply.get("id") == self.sequence:
                if "error" in reply:
                    raise RuntimeError(reply["error"])
                return reply.get("result", {})

    def evaluate(self, expression):
        result = self.call("Runtime.evaluate", {
            "expression": expression, "returnByValue": True, "awaitPromise": True,
        })
        if "exceptionDetails" in result:
            raise RuntimeError(result["exceptionDetails"])
        return result["result"].get("value")

    def wait_for(self, expression, timeout=90):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            if self.evaluate(expression):
                return
            time.sleep(0.25)
        raise TimeoutError(expression)


class QuietHandler(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *args):
        pass


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--web-url", help="URL of the published WebClient")
    parser.add_argument("--chrome", default="google-chrome")
    parser.add_argument("--debug-port", type=int, default=9236)
    parser.add_argument("--movement", action="store_true", help="Join a live game and check the southward floor-flash route")
    args = parser.parse_args()
    if args.movement and not args.web_url:
        parser.error("--movement requires --web-url and a running game server")

    root = Path(__file__).resolve().parent.parent
    handler = functools.partial(QuietHandler, directory=str(root))
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        with tempfile.TemporaryDirectory(prefix="ssmv-render-check-") as profile:
            chrome = subprocess.Popen([
                args.chrome, "--headless=new", "--no-sandbox", "--disable-dev-shm-usage",
                "--enable-gpu", "--ignore-gpu-blocklist", "--ignore-certificate-errors",
                "--remote-allow-origins=*", f"--remote-debugging-port={args.debug_port}",
                f"--user-data-dir={profile}", "--window-size=1280,720", "about:blank",
            ], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            browser = Browser(args.debug_port)
            try:
                for attempt in range(100):
                    try:
                        browser.connect()
                        break
                    except (OSError, StopIteration):
                        time.sleep(0.1)
                else:
                    raise RuntimeError("Chrome's debugging endpoint did not start")

                browser.call("Page.enable")
                browser.call("Emulation.setDeviceMetricsOverride", {
                    "width": 1280, "height": 720, "deviceScaleFactor": 1, "mobile": False,
                })
                browser.call("Page.navigate", {
                    "url": f"http://127.0.0.1:{server.server_port}/Tools/render_regression.html",
                })
                browser.wait_for("typeof renderRegression !== 'undefined'")
                renderer = browser.evaluate("""(() => {
                    const g = document.getElementById('ssmv-canvas').getContext('webgl2');
                    return g.getParameter(g.getExtension('WEBGL_debug_renderer_info').UNMASKED_RENDERER_WEBGL);
                })()""")
                print("GPU:", renderer)
                assert "SwiftShader" not in renderer, "Hardware GPU acceleration is required"
                result = browser.evaluate("renderRegression")
                for check in result["results"]:
                    print(("PASS" if check["pass"] else "FAIL"), check["name"], check["actual"])
                assert result["pass"], "WebGL bridge rendering regression"

                if args.web_url:
                    browser.call("Page.navigate", {"url": args.web_url.rstrip("/") + "/?rendertest=1&bare=1"})
                    browser.wait_for("typeof SSMVWebGL !== 'undefined' && SSMVWebGL.isRunning()")
                    browser.evaluate("window.SSMV_PAUSE = true")
                    time.sleep(0.25)
                    result = browser.evaluate("""(async () => {
                        const g = document.getElementById('ssmv-canvas').getContext('webgl2');
                        const draw = g.drawArrays.bind(g);
                        let colors = [], sentinels = [], badFrames = 0;
                        g.drawArrays = function (...args) {
                            const result = draw(...args);
                            const program = g.getParameter(g.CURRENT_PROGRAM);
                            const lightOn = g.getUniformLocation(program, 'uLightOn');
                            // Sample the completed canvas, including draws after the lit floor span.
                            // Offscreen stencil-mask leakage happens after the floor itself is drawn.
                            if (lightOn && g.getParameter(g.FRAMEBUFFER_BINDING) === null) {
                                colors = Array.from({length: 8}, (_, row) => {
                                    const p = new Uint8Array(4);
                                    g.readPixels(64, g.drawingBufferHeight - (138 + row * 32),
                                        1, 1, g.RGBA, g.UNSIGNED_BYTE, p);
                                    return Array.from(p).slice(0, 3);
                                });
                                sentinels = [350, 374].map(x => {
                                    const p = new Uint8Array(4);
                                    g.readPixels(x, g.drawingBufferHeight - 140, 1, 1, g.RGBA, g.UNSIGNED_BYTE, p);
                                    return Array.from(p).slice(0, 3);
                                });
                            }
                            return result;
                        };
                        try {
                            // Enough iterations to exercise the warmed-up WASM rendering path.
                            for (let frame = 0; frame < 160; frame++) {
                                await DotNet.invokeMethodAsync('SSMV.WebClient', 'OnFrame', 1 / 60);
                                if (colors.length !== 8 || colors.some((c, row) => {
                                    const expected = row % 4 === 3 ? [128,64,191] : [32,32,48];
                                    return c.some((v, i) => Math.abs(v - expected[i]) > 2);
                                }) || sentinels.length !== 2 || sentinels.some((c, index) => {
                                    const expected = index === 0 ? [128,96,64] : [64,128,191];
                                    return c.some((v, i) => Math.abs(v - expected[i]) > 2);
                                })) badFrames++;
                            }
                            return {badFrames, colors, sentinels, error: g.getError()};
                        } finally {
                            delete g.drawArrays;
                        }
                    })()""")
                    print("WASM colors and offscreen-target isolation:", result)
                    assert result["badFrames"] == 0 and result["error"] == 0, "WASM rendering regression"

                    if args.movement:
                        browser.ws.settimeout(360)
                        browser.call("Page.navigate", {"url": args.web_url.rstrip("/") + "/?autoconnect=1&bare=1"})
                        browser.wait_for("""(async () => {
                            if (typeof SSMVWebGL === 'undefined' || !SSMVWebGL.isRunning()) return false;
                            try {
                                const pos = await DotNet.invokeMethodAsync('SSMV.WebClient', 'GetPlayerPosDiag');
                                return pos.includes('pos=(');
                            } catch { return false; }
                        })()""", timeout=360)
                        result = browser.evaluate("""(async () => {
                            const g = document.getElementById('ssmv-canvas').getContext('webgl2');
                            const draw = g.drawArrays.bind(g);
                            const width = 600, height = 400;
                            const pixels = new Uint8Array(width * height * 4);
                            const audit = {frames: 0, whiteFrames: 0, maxWhiteFraction: 0, route: []};
                            let scheduled = false;
                            g.drawArrays = function (...args) {
                                const result = draw(...args);
                                if (g.getParameter(g.FRAMEBUFFER_BINDING) === null && !scheduled) {
                                    scheduled = true;
                                    queueMicrotask(() => {
                                        scheduled = false;
                                        audit.frames++;
                                        g.readPixels((g.drawingBufferWidth - width) >> 1,
                                            (g.drawingBufferHeight - height) >> 1, width, height,
                                            g.RGBA, g.UNSIGNED_BYTE, pixels);
                                        let white = 0;
                                        for (let i = 0; i < pixels.length; i += 32) {
                                            if (pixels[i] > 250 && pixels[i+1] > 250 && pixels[i+2] > 250) white++;
                                        }
                                        const fraction = white / (pixels.length / 32);
                                        audit.maxWhiteFraction = Math.max(audit.maxWhiteFraction, fraction);
                                        if (fraction > 0.3) audit.whiteFrames++;
                                    });
                                }
                                return result;
                            };
                            const position = async () => {
                                const text = await DotNet.invokeMethodAsync('SSMV.WebClient', 'GetPlayerPosDiag');
                                const m = /pos=\\(([-.0-9]+),([-.0-9]+)\\)/.exec(text);
                                if (!m) throw new Error(text);
                                return {x: +m[1], y: +m[2]};
                            };
                            const keyEvent = (key, up) => DotNet.invokeMethodAsync('SSMV.WebClient', 'OnKey',
                                key, false, false, false, false, false, up, 0);
                            const start = await position();
                            try {
                                for (let leg = 0; leg < 8; leg++) {
                                    const key = leg % 2 === 0 ? 's' : 'w';
                                    const target = key === 's' ? start.y - 9 : start.y;
                                    let reached = false;
                                    await keyEvent(key, false);
                                    try {
                                        for (let i = 0; i < 100; i++) {
                                            await new Promise(r => setTimeout(r, 100));
                                            const p = await position();
                                            if (key === 's' ? p.y <= target : p.y >= target) {
                                                audit.route.push(p);
                                                reached = true;
                                                break;
                                            }
                                        }
                                    } finally {
                                        await keyEvent(key, true);
                                    }
                                    if (!reached) throw new Error('Movement route was blocked on leg ' + leg);
                                    await new Promise(r => setTimeout(r, 500));
                                }
                                audit.error = g.getError();
                                return audit;
                            } finally {
                                delete g.drawArrays;
                            }
                        })()""")
                        print("Live southward movement:", result)
                        assert result["whiteFrames"] == 0 and result["error"] == 0, "Live white-floor regression"
            finally:
                if browser.ws:
                    browser.ws.close()
                chrome.terminate()
                try:
                    chrome.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    chrome.kill()
                    chrome.wait()
    finally:
        server.shutdown()
        server.server_close()


if __name__ == "__main__":
    main()
