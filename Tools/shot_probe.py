#!/usr/bin/env python3
"""Screenshot probe: connect headless Chrome to the published web client, join the game,
and capture canvas screenshots + optional diagnostics.

Usage: python3 WebClient/Tools/shot_probe.py out.png [--url URL] [--wait SECONDS] [--eval JS]
"""
import argparse
import base64
import json
import subprocess
import sys
import tempfile
import threading
import time
import urllib.request

sys.path.insert(0, "WebClient/Tools")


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
        import websocket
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

    def screenshot(self, path):
        data = self.call("Page.captureScreenshot", {"format": "png"})
        with open(path, "wb") as f:
            f.write(base64.b64decode(data["data"]))

    def hover(self, x, y):
        self.call("Input.dispatchMouseEvent", {
            "type": "mouseMoved", "x": x, "y": y, "button": "none", "buttons": 0,
        })

    def click(self, x, y, button="left"):
        btn = {"left": "left", "right": "right", "middle": "middle"}[button]
        self.hover(x, y)
        time.sleep(0.05)
        self.call("Input.dispatchMouseEvent", {
            "type": "mousePressed", "x": x, "y": y, "button": btn, "buttons": 1 if btn == "left" else 2, "clickCount": 1,
        })
        time.sleep(0.05)
        self.call("Input.dispatchMouseEvent", {
            "type": "mouseReleased", "x": x, "y": y, "button": btn, "buttons": 0, "clickCount": 1,
        })


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output")
    parser.add_argument("--url", default="https://127.0.0.1:8891/?autoconnect=1&bare=1")
    parser.add_argument("--chrome", default="google-chrome")
    parser.add_argument("--debug-port", type=int, default=9239)
    parser.add_argument("--wait", type=float, default=10, help="extra seconds in-game before shot")
    parser.add_argument("--shots", type=int, default=1)
    parser.add_argument("--interval", type=float, default=2.0)
    parser.add_argument("--eval", default=None, help="JS to evaluate before shots (result printed)")
    parser.add_argument("--console", action="store_true", help="dump console tail")
    parser.add_argument("--click", action="append", default=[], help="x,y to click via real input before shots")
    parser.add_argument("--type", default=None, help="text to type via Input.insertText before shots")
    parser.add_argument("--key", action="append", default=[], help="key name to press via real input before shots")
    args = parser.parse_args()

    with tempfile.TemporaryDirectory(prefix="ssmv-shot-") as profile:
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

            browser.call("Page.enable")
            browser.call("Runtime.enable")
            browser.call("Log.enable")
            browser.call("Emulation.setDeviceMetricsOverride", {
                "width": 1280, "height": 720, "deviceScaleFactor": 1, "mobile": False,
            })
            browser.call("Page.navigate", {"url": args.url})

            browser.wait_for("""(async () => {
                if (typeof SSMVWebGL === 'undefined' || !SSMVWebGL.isRunning()) return false;
                try {
                    const pos = await DotNet.invokeMethodAsync('SSMV.WebClient', 'GetPlayerPosDiag');
                    if (!pos.includes('pos=(')) return false;
                    const tree = await DotNet.invokeMethodAsync('SSMV.WebClient', 'GetUiHitDiag', 640, 360);
                    return tree.includes('ScalingViewport');
                } catch { return false; }
            })()""", timeout=300)
            print("in-game reached", flush=True)
            if args.eval:
                print("eval:", browser.evaluate(args.eval), flush=True)
            for click in args.click:
                x, y = (int(v) for v in click.split(","))
                browser.click(x, y)
                print("clicked", x, y, flush=True)
                time.sleep(0.5)
            if args.type:
                browser.call("Input.insertText", {"text": args.type})
            for key in args.key:
                # location=3 marks numpad keys (the game distinguishes them by event.location).
                # Normalize key names to the DOM KeyboardEvent.key value (e.key).
                ekey = {"Backquote": "`", "Tilde": "`", "Quote": "'"}.get(key, key)
                browser.call("Input.dispatchKeyEvent", {"type": "keyDown", "key": ekey, "code": key, "location": 3 if key.startswith("Numpad") else 0})
                browser.call("Input.dispatchKeyEvent", {"type": "keyUp", "key": ekey, "code": key, "location": 3 if key.startswith("Numpad") else 0})
            time.sleep(args.wait)
            for i in range(args.shots):
                out = args.output if args.shots == 1 else args.output.replace(".png", f"_{i}.png")
                browser.screenshot(out)
                print("shot ->", out, flush=True)
                if i < args.shots - 1:
                    time.sleep(args.interval)
            if args.console:
                with browser._lock:
                    lines = list(browser.console_lines)
                for line in lines[-60:]:
                    print(line, flush=True)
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
