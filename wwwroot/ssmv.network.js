// SSMV Web Client — network worker (dedicated game WebSocket).
// Owns the single game WebSocket, moving connect/send/receive/close OFF the JS main thread (the
// main thread previously held the socket AND ran the wasm game + JS rendering on the same thread).
// Protocol (plain objects over postMessage):
//   -> {t:'connect', url}            open (or replace) the socket for `url`
//   -> {t:'send-frame', d: ArrayBuffer}   send ONE game datagram as one WebSocket message
//   -> {t:'send-batch', d: ArrayBuffer}   send MANY datagrams from a length-prefixed concat
//                                          ([int32 LE n][n bytes]...), each as its own message
//   -> {t:'close'}                   close the socket
//   <- {t:'in', d: ArrayBuffer}      one inbound datagram (transferred, zero-copy)
//   <- {t:'state', open, fail, reason, code}   socket lifecycle changes
// The wire format on the socket is unchanged; the server relay reads each WebSocket message as one
// datagram. Frames sent before the socket is open are buffered here and flushed on open, so the
// main-thread / C# transport never has to wait for the handshake to send (less main-thread work).

(function () {
    "use strict";

    let ws = null;
    let q = []; // outbound frames buffered until the socket opens

    function sendFrame(frame) {
        if (ws && ws.readyState === 1) {
            try { ws.send(frame); } catch (e) { console.error("SSMVNet: send failed", e); }
        } else {
            q.push(frame);
        }
    }

    function sendBatch(data) {
        const u8 = data instanceof Uint8Array ? data : new Uint8Array(data);
        const dv = new DataView(u8.buffer, u8.byteOffset, u8.byteLength);
        let off = 0;
        const n = u8.byteLength;
        while (off + 4 <= n) {
            const len = dv.getInt32(off, true);
            off += 4;
            if (len < 0 || off + len > n) break;
            sendFrame(u8.slice(off, off + len)); // fresh copy: safe to retain / double-send
            off += len;
        }
    }

    self.onmessage = (e) => {
        const m = e.data || {};
        try {
            if (m.t === "connect") {
                if (ws) { try { ws.close(); } catch (e2) { } ws = null; }
                q = [];
                try {
                    ws = new WebSocket(m.url);
                } catch (err) {
                    self.postMessage({ t: "state", open: false, fail: true, reason: "connect-error" });
                    return;
                }
                ws.binaryType = "arraybuffer";
                ws.onopen = () => {
                    for (const x of q) { try { ws.send(x); } catch (e2) { } }
                    q = [];
                    self.postMessage({ t: "state", open: true });
                };
                ws.onmessage = (ev) => {
                    if (ev.data instanceof ArrayBuffer) {
                        self.postMessage({ t: "in", d: ev.data }, [ev.data]);
                    } else {
                        self.postMessage({ t: "in", d: ev.data });
                    }
                };
                ws.onclose = (ev) => {
                    self.postMessage({
                        t: "state",
                        open: false,
                        fail: false,
                        reason: (ev && ev.reason) ? ev.reason : "",
                        code: (ev && ev.code) || 0,
                    });
                };
                ws.onerror = () => {
                    self.postMessage({ t: "state", open: false, fail: true, reason: "ws-error" });
                };
            } else if (m.t === "send-frame") {
                sendFrame(m.d);
            } else if (m.t === "send-batch") {
                sendBatch(m.d);
            } else if (m.t === "close") {
                try { if (ws) ws.close(); } catch (e2) { }
                ws = null;
            }
        } catch (err) {
            console.error("SSMVNet: handler failed", err);
        }
    };
})();
