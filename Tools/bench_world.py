#!/usr/bin/env python3
"""Controlled world-pass A/B benchmark for the web client.

Runs the deterministic ?worldtest=N synthetic scene (fixed eye) in a GPU-accelerated Chrome, with
world batching + the tile cache ENABLED (default, = "after") and DISABLED (?nobatch=1&notilecache=1
= "before"), and prints the C# [prof] world-pass slots + JS timing for both. Also saves a screenshot
of each scene for visual inspection.

Usage: python3 WebClient/Tools/bench_world.py --count 300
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

    def wait_for(self, expression, timeout=180):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            try:
                if self.evaluate(expression):
                    return
            except Exception:
                pass
            time.sleep(0.5)
        raise TimeoutError(expression)


def run_case(chrome_args, port, url, label, out_png, settle_s=8, windows=3):
    chrome = None
    browser = Browser(port)
    try:
        with tempfile.TemporaryDirectory(prefix="ssmv-bench-", ignore_cleanup_errors=True) as profile:
            profile_dir = profile
            chrome = subprocess.Popen(chrome_args +
                                      [f"--remote-debugging-port={port}",
                                       f"--user-data-dir={profile_dir}", "about:blank"],
                                      stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            for attempt in range(120):
                try:
                    browser.connect()
                    break
                except (OSError, StopIteration, KeyError):
                    time.sleep(0.25)
            else:
                raise RuntimeError("chrome debug endpoint did not start")
            browser.call("Page.enable")
            browser.call("Runtime.enable")
            browser.call("Log.enable")
            browser.call("Emulation.setDeviceMetricsOverride", {
                "width": 1280, "height": 720, "deviceScaleFactor": 1, "mobile": False,
            })
            browser.call("Page.navigate", {"url": url})
            print(f"[{label}] navigated: {url}", flush=True)
            # Wait until the synthetic world is installed and actually rendering (the C# [worldtest]
            # console line + a profiler window with tiles drawn).
            browser.wait_for("SSMVWebGL && SSMVWebGL.getFrameStats() && !!SSMVWebGL.getFrameStats().timing",
                             timeout=300)
            end = time.monotonic() + 300
            while time.monotonic() < end:
                with browser._lock:
                    installed = any("[worldtest] installed synthetic world scene" in l for l in browser.console_lines)
                if installed:
                    break
                time.sleep(1)
            else:
                print(f"[{label}] WARNING: worldtest install not seen in logs", flush=True)
            print(f"[{label}] world scene installed, first profiler window seen", flush=True)
            time.sleep(settle_s)
            sampler = browser.evaluate("SSMVWebGL.getFrameStats()")
            renderer = browser.evaluate("""(() => {
                const g = document.getElementById('ssmv-canvas').getContext('webgl2');
                const ext = g.getExtension('WEBGL_debug_renderer_info');
                return ext ? g.getParameter(ext.UNMASKED_RENDERER_WEBGL) : 'unknown';
            })()""")
            print(f"[{label}] GPU: {renderer}", flush=True)

            timings = []
            for _ in range(windows):
                try:
                    t = browser.evaluate("SSMVWebGL.getFrameStats()")
                    if t and t.get("timing"):
                        timings.append(t["timing"])
                except Exception as e:
                    print(f"[{label}] sample error: {e}", flush=True)
                time.sleep(7)

            # Screenshot for visual verification (a PNG of the scene).
            try:
                shot = browser.call("Page.captureScreenshot", {"format": "png"})
                with open(out_png, "wb") as f:
                    f.write(bytes(__import__("base64").b64decode(shot["data"])))
                print(f"[{label}] screenshot -> {out_png}", flush=True)
            except Exception as e:
                print(f"[{label}] screenshot failed: {e}", flush=True)

            return timings, list(browser.console_lines)
    finally:
        if browser.ws:
            browser.ws.close()
        if chrome:
            chrome.terminate()
            try:
                chrome.wait(timeout=10)
            except subprocess.TimeoutExpired:
                chrome.kill()
                chrome.wait()


def free_port():
    import socket
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    port = s.getsockname()[1]
    s.close()
    return port


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url-base", default="https://127.0.0.1:8891")
    parser.add_argument("--count", type=int, default=300)
    parser.add_argument("--windows", type=int, default=3)
    parser.add_argument("--outdir", default="/tmp")
    args = parser.parse_args()

    chrome_args = ["google-chrome", "--headless=new", "--no-sandbox", "--disable-dev-shm-usage",
                   "--enable-gpu", "--ignore-gpu-blocklist", "--ignore-certificate-errors",
                   "--remote-allow-origins=*", "--window-size=1280,720"]

    after_url = f"{args.url_base}/?worldtest={args.count}&bare=1&tilecache=1"
    before_url = f"{args.url_base}/?worldtest={args.count}&bare=1&nobatch=1&notilecache=1"

    print("== BEFORE (per-quad world emit + no tile cache) ==", flush=True)
    before_t, before_console = run_case(chrome_args, free_port(), before_url, "BEFORE",
                                        f"{args.outdir}/world_before.png", settle_s=8, windows=args.windows)
    time.sleep(3)

    print("\n== AFTER (batched world quads + tile cache) ==", flush=True)
    after_t, after_console = run_case(chrome_args, free_port(), after_url, "AFTER",
                                      f"{args.outdir}/world_after.png", settle_s=8, windows=args.windows)

    def prof_lines(console):
        return [l for l in console if "[prof] " in l and "sprites=" in l]

    def timing(d):
        if not d:
            return None
        return {k: d.get(k) for k in ("frames", "realFps", "winAvgMs", "skipPctWhileFrameBusy", "execAvgMs", "lightAvgMs", "shadowAvgMs")}

    print("\n=== BEFORE [prof] world slots ===", flush=True)
    for l in prof_lines(before_console):
        print(l, flush=True)
    print("=== BEFORE js timing ===", flush=True)
    for t in before_t:
        print(timing(t), flush=True)

    print("\n=== AFTER [prof] world slots ===", flush=True)
    for l in prof_lines(after_console):
        print(l, flush=True)
    print("=== AFTER js timing ===", flush=True)
    for t in after_t:
        print(timing(t), flush=True)


if __name__ == "__main__":
    main()
