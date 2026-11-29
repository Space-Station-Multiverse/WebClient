#!/usr/bin/env python3
"""Serve the web client with cross-origin isolation (needed for wasm-threads / SharedArrayBuffer) and
correct MIME types (.mjs/.wasm/.js/.json/.br/.gz).

IMPORTANT: COOP/COEP (& SharedArrayBuffer) are only honored on a "potentially trustworthy" origin:
https://, localhost, or 127.0.0.1. If you serve from a NON-localhost host over plain http, the
browser ignores COOP and the app fails with "SharedArrayBuffer is not enabled". Use --https for
that case (a self-signed cert is generated automatically on first use).

Usage:
    python3 Tools/serve.py <wwwrootDir> [port] [--https] [certfile keyfile]
  e.g. run on the server machine, LAN IP 192.168.0.27:
    python3 Tools/serve.py bin/publish/wwwroot 8891 --https
  then access from another host: https://192.168.0.27:8891/?contentboot=1
"""
import http.server
import os
import ssl
import subprocess
import sys

DIR = os.path.abspath(sys.argv[1]) if len(sys.argv) > 1 else "."
PORT = int(sys.argv[2]) if len(sys.argv) > 2 and sys.argv[2].isdigit() else 8898
HTTPS = "--https" in sys.argv
BASE = os.path.dirname(os.path.abspath(__file__))
CERT = os.path.join(BASE, "https", "ssmv-server.crt")
KEY = os.path.join(BASE, "https", "ssmv-server.key")

MIME = {
    ".mjs": "text/javascript",
    ".js": "text/javascript",
    ".wasm": "application/wasm",
    ".json": "application/json",
    ".br": "application/octet-stream",
    ".gz": "application/octet-stream",
    ".dll": "application/octet-stream",
}


def ensure_cert():
    if os.path.isfile(CERT) and os.path.isfile(KEY):
        return
    if HTTPS:
        os.makedirs(os.path.dirname(CERT), exist_ok=True)
        ips = []
        try:
            out = subprocess.run(["hostname", "-I"], capture_output=True, text=True).stdout
            ips = [p for p in out.split() if p]
        except Exception:
            pass
        sans = ["DNS:localhost", "IP:127.0.0.1"] + [f"IP:{ip}" for ip in ips]
        subprocess.run(
            [
                "openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
                "-keyout", KEY, "-out", CERT, "-days", "3650",
                "-subj", "/CN=ssmv-web-client",
                "-addext", "subjectAltName=" + ",".join(sans),
            ],
            check=True,
        )
        print(f"Self-signed cert generated: {CERT} (SANs: {', '.join(sans)})")


class Handler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *a, **kw):
        super().__init__(*a, directory=DIR, **kw)

    def guess_type(self, path):
        for ext, mime in MIME.items():
            if path.endswith(ext):
                return mime
        return super().guess_type(path)

    def end_headers(self):
        self.send_header("Cross-Origin-Opener-Policy", "same-origin")
        self.send_header("Cross-Origin-Embedder-Policy", "require-corp")
        # Dev iteration: never let the browser cache the (frequently rebuilt) wasm/js assets.
        self.send_header("Cache-Control", "no-cache")
        super().end_headers()


if __name__ == "__main__":
    if HTTPS:
        ensure_cert()
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain(CERT, KEY)
        httpd = http.server.ThreadingHTTPServer(("0.0.0.0", PORT), Handler)
        httpd.socket = ctx.wrap_socket(httpd.socket, server_side=True)
        print(f"HTTPS serving {DIR} on port {PORT} (COOP/COEP set)")
    else:
        httpd = http.server.ThreadingHTTPServer(("0.0.0.0", PORT), Handler)
        print(f"HTTP serving {DIR} on port {PORT} (COOP/COEP set)")
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        pass
