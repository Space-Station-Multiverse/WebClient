#!/usr/bin/env python3
"""Perf probe for the web client: launches Chrome (GPU-accelerated), auto-connects to a live game
server, waits until in-game, then samples the built-in profiler windows (C# WebProf [prof] console
logs + JS getFrameStats().timing). Prints a 'before'/'after' table for PERF.md.

Usage: python3 WebClient/Tools/perf_probe.py [--label before]
Requires a running game server (Content.Server on :1212) and the published app served via
Tools/serve.py.
"""
import argparse
import json
import queue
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
        self.console_lines = []
        self._lock = threading.Lock()
        self._replies = {}
        self._next = 0

    def connect(self):
        targets = json.load(urllib.request.urlopen(f"http://127.0.0.1:{self.port}/json"))
        page = next(t for t in targets if t["type"] == "page")
        self.ws = websocket.create_connection(page["webSocketDebuggerUrl"], timeout=360)
        self._reader = threading.Thread(target=self._read_loop, daemon=True)
        self._reader.start()

    def _read_loop(self):
        while True:
            try:
                msg = json.loads(self.ws.recv())
            except Exception:
                return
            if "method" in msg:
                if msg["method"] in ("Runtime.consoleAPICalled", "Log.entryAdded"):
                    try:
                        if msg["method"] == "Runtime.consoleAPICalled":
                            for arg in msg["params"]["args"]:
                                if arg.get("type") == "string":
                                    with self._lock:
                                        self.console_lines.append(arg["value"])
                        else:
                            text = msg["params"]["entry"].get("text", "")
                            if text:
                                with self._lock:
                                    self.console_lines.append(text)
                    except Exception:
                        pass
                continue
            mid = msg.get("id")
            if mid is not None:
                self._replies[mid] = msg

    def call(self, method, params=None):
        self.sequence += 1
        mid = self.sequence
        self.ws.send(json.dumps({"id": mid, "method": method, "params": params or {}}))
        end = time.monotonic() + 360
        while time.monotonic() < end:
            if mid in self._replies:
                reply = self._replies.pop(mid)
                if "error" in reply:
                    raise RuntimeError(reply["error"])
                return reply.get("result", {})
            time.sleep(0.01)
        raise TimeoutError(f"CDP call timed out: {method}")

    def evaluate(self, expression):
        result = self.call("Runtime.evaluate", {
            "expression": expression, "returnByValue": True, "awaitPromise": True,
        })
        if "exceptionDetails" in result:
            raise RuntimeError(result["exceptionDetails"])
        return result["result"].get("value")

    def wait_for(self, expression, timeout=300):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            try:
                if self.evaluate(expression):
                    return
            except Exception:
                pass
            time.sleep(0.5)
        raise TimeoutError(expression)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", default="https://127.0.0.1:8891/?autoconnect=1&bare=1")
    parser.add_argument("--chrome", default="google-chrome")
    parser.add_argument("--debug-port", type=int, default=9238)
    parser.add_argument("--label", default="probe")
    parser.add_argument("--windows", type=int, default=3, help="profiler windows (120 frames each) to sample")
    args = parser.parse_args()

    with tempfile.TemporaryDirectory(prefix="ssmv-perf-") as profile:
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
                except (OSError, StopIteration, KeyError):
                    time.sleep(0.1)
            else:
                raise RuntimeError("Chrome debug endpoint did not start")

            print("chrome connected", flush=True)
            browser.call("Page.enable")
            browser.call("Runtime.enable")
            browser.call("Log.enable")
            browser.call("Emulation.setDeviceMetricsOverride", {
                "width": 1280, "height": 720, "deviceScaleFactor": 1, "mobile": False,
            })
            browser.call("Page.navigate", {"url": args.url})
            print("navigated to", args.url, flush=True)

            browser.wait_for("""(async () => {
                if (typeof SSMVWebGL === 'undefined' || !SSMVWebGL.isRunning()) return false;
                try {
                    const pos = await DotNet.invokeMethodAsync('SSMV.WebClient', 'GetPlayerPosDiag');
                    return pos.includes('pos=(');
                } catch { return false; }
            })()""", timeout=300)
            print("in-game reached", flush=True)

            renderer = browser.evaluate("""(() => {
                const g = document.getElementById('ssmv-canvas').getContext('webgl2');
                const ext = g.getExtension('WEBGL_debug_renderer_info');
                return ext ? g.getParameter(ext.UNMASKED_RENDERER_WEBGL) : 'unknown';
            })()""")
            print("GPU:", renderer, flush=True)

            time.sleep(8)

            windows = []
            browser.wait_for("SSMVWebGL.getFrameStats() && !!SSMVWebGL.getFrameStats().timing", timeout=300)
            for i in range(args.windows):
                try:
                    t = browser.evaluate("SSMVWebGL.getFrameStats()")
                    if t and t.get("timing"):
                        windows.append(t["timing"])
                except Exception as e:
                    print("sample error:", e, flush=True)
                time.sleep(7)

            print("\n=== %s JS timing windows ===" % args.label, flush=True)
            for w in windows:
                print(json.dumps(w), flush=True)

            print("\n=== %s C# [prof] lines captured ===" % args.label, flush=True)
            with browser._lock:
                lines = list(browser.console_lines)
            prof_lines = [l for l in lines if any(k in l for k in
                          ("[prof] ", "[webgl]", "[light]", "[overlay]", "[world]", "large frame batch"))]
            if prof_lines:
                for line in prof_lines[-args.windows * 4:]:
                    print(line, flush=True)
            else:
                print("(no console capture; JS timing above is authoritative for winAvg/exec)", flush=True)
        finally:
            if browser.ws:
                browser.ws.close()
            chrome.terminate()
            try:
                chrome.wait(timeout=10)
            except subprocess.TimeoutExpired:
                chrome.kill()
                chrome.wait()


if __name__ == "__main__":
    main()
