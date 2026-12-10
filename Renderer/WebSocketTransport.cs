using Microsoft.JSInterop;

namespace SSMV.WebClient.Renderer;

/// <summary>
/// Browser WebSocket game-transport bridge (Plan-B networking, client side).
///
/// The browser cannot open the engine's raw UDP (Lidgren) game socket, so the game channel rides
/// over WebSocket. This class exposes a minimal reliable-by-construction frame pipe to the engine:
///
///   Connect(url):       opens an authenticated WebSocket (see the engine's WebSocket game transport)
///   Send(byte[]):       sends one binary frame (queueing until the socket opens)
///   OnWsMessage(...):   [JSInvokable] inbound binary frames, delivered to MessageReceived
///
/// The engine-side transport that consumes/produces these bytes (an additive NetManager-compatible
/// provider mirroring the ServerTransferImplWebSocket auth pattern) is the remaining networking
/// workstream; everything below the socket is browser-native and verified.
/// </summary>
public static partial class WebSocketTransport
{
    public static event Action<byte[]>? MessageReceived;
    public static event Action? Connected;
    public static event Action? Disconnected;
    public static event Action<Exception>? ConnectionFailed;

    public static bool IsConnected => _connected;

    private static bool _connected;
    // Outbound frames from the Lidgren network thread are queued here and flushed to the browser by
    // the MAIN thread (WebGlBridge.FlushAsync / the rAF pump), because sync JS-interop only works on
    // the wasm main thread. This avoids both async-interop corruption AND cross-thread interop.
    private static readonly object SendLock = new();
    private static readonly System.Collections.Generic.List<byte[]> PendingOutbound = new();

    /// <summary>Main-thread drain of pending outbound frames (called each frame by the render pump).</summary>
    internal static void FlushPendingOutbound()
    {
        if (WebGlBridge.JsRuntime == null)
            return;

        byte[][] batch;
        lock (SendLock)
        {
            if (PendingOutbound.Count == 0)
                return;
            batch = PendingOutbound.ToArray();
            PendingOutbound.Clear();
        }

        // Concatenate ALL pending frames into ONE length-prefixed buffer and send via ONE interop
        // call (SSMVWebGL.wsSendBytesBatch splits it back into individual WebSocket messages, so the
        // wire format is unchanged). The previous code made a full IJSInterop dispatch + byte[]
        // marshalling PER frame — during a game-state flood that was the dominant "drain" cost
        // (measured up to ~34 ms/frame on the render thread). One call removes the per-frame
        // dispatch overhead.
        var total = 0;
        for (var i = 0; i < batch.Length; i++)
            total += 4 + batch[i].Length;
        var concat = new byte[total];
        var off = 0;
        for (var i = 0; i < batch.Length; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(concat.AsSpan(off, 4), batch[i].Length);
            off += 4;
            Buffer.BlockCopy(batch[i], 0, concat, off, batch[i].Length);
            off += batch[i].Length;
        }

        // Preferred zero-copy path: write the concatenation into the dedicated wasm-heap buffer and
        // pass (address,length) — the JS side slices it out of the shared heap and transfers it to the
        // network worker. No Blazor byte[] marshalling / copy on the main thread (the drain measured
        // ~4-6ms of marshalling before this when sending large floods).
        if (WebGlBridge.SendNetBatchFromHeap(concat))
            return;

        // Fallback (heap path unavailable): single marshalled interop call as before.
        if (WebGlBridge.JsRuntime is IJSInProcessRuntime sync)
            sync.InvokeVoid("SSMVWebGL.wsSendBytesBatch", concat);
        else
            _ = WebGlBridge.JsRuntime.InvokeVoidAsync("SSMVWebGL.wsSendBytesBatch", concat).AsTask();
    }

    /// <summary>
    /// High-frequency outbound pump driven by JS (ssmv.webgl.js) on a short interval instead of
    /// only once per render frame. Game datagrams queued by the Lidgren network thread used to sit
    /// in <see cref="PendingOutbound"/> until the next rAF frame flushed them, so a ping recorded by
    /// the network thread was itself delayed by up to a full frame before it ever left the browser
    /// (and the returning pong was additionally starved until the frame ended) — inflating the
    /// client's measured RTT to hundreds of ms on slow web environments. Pumping outbound at a fast,
    /// frame-independent cadence whenever the main thread is free (this is only ever invoked from a
    /// JS timer, which cannot run while OnFrame is executing) removes the render-cadence coupling.
    /// No-op when the queue is empty, so the overhead is negligible.
    /// </summary>
    [JSInvokable]
    public static void Pump()
    {
        FlushPendingOutbound();
    }

    /// <summary>Opens a WebSocket to the given URL (e.g. ws://host:1212 or ws://host:port/api/game).</summary>
    public static async Task<bool> ConnectAsync(string url)
    {
        if (WebGlBridge.JsRuntime == null)
            return false;

        try
        {
            var ok = await WebGlBridge.JsRuntime!.InvokeAsync<bool>("SSMVWebGL.wsConnect", url);
            if (ok)
            {
                _connected = true;
                Connected?.Invoke();
            }

            return ok;
        }
        catch (Exception e)
        {
            // The browser side already surfaces the message; keep the task observed and update state.
            _connected = false;
            System.Console.WriteLine($"[ws] connect failed: {e.GetType().Name}: {e.Message}");
            ConnectionFailed?.Invoke(e);
            return false;
        }
    }

    public static void Send(byte[] frame)
    {
        if (frame.Length == 0)
            return;
        // This may be called from the Lidgren network thread; queue for the main-thread pump.
        lock (SendLock)
        {
            PendingOutbound.Add(frame);
        }
    }

    public static void Disconnect()
    {
        _connected = false;
        WebGlBridge.JsRuntime?.InvokeVoidAsync("SSMVWebGL.wsClose");
        Disconnected?.Invoke();
    }

    /// <summary>Lets the browser probe whether ArrayBuffer -> byte[] marshalling works before trusting
    /// the raw inbound path with real datagrams (falls back to base64 otherwise).</summary>
    [JSInvokable]
    public static bool WsRawProbe(byte[] data)
    {
        return data is { Length: > 0 };
    }

    /// <summary>Inbound binary frame from the browser WebSocket (base64-encoded for marshaling safety).</summary>
    [JSInvokable]
    public static void OnWsMessage(string b64)
    {
        byte[] data;
        try
        {
            data = Convert.FromBase64String(b64);
        }
        catch
        {
            return;
        }

        try
        {
            MessageReceived?.Invoke(data);
        }
        catch (Exception e)
        {
            System.Console.WriteLine($"[ws] message handler failed: {e.Message}");
        }
    }

    /// <summary>
    /// Inbound binary frame passed through as a RAW JS ArrayBuffer. Avoids the base64 expansion +
    /// re-decode (two extra full copies, ~33% bloat) that the string path pays for EVERY datagram —
    /// a significant transient-allocation win during the massive game-state flood, which previously
    /// helped push the wasm heap into OOM. Old <see cref="OnWsMessage"/> remains as a fallback.
    /// </summary>
    /// <summary>Called from JS when an established game WebSocket closes unexpectedly.</summary>
    [JSInvokable]
    public static void OnWsDisconnected(string reason)
    {
        _connected = false;
        System.Console.WriteLine($"[ws] disconnected: {reason}");
        Disconnected?.Invoke();
    }

    /// <summary>Called from JS when the game WebSocket could not be established (refused/timeout).</summary>
    [JSInvokable]
    public static void OnWsConnectionFailed(string reason)
    {
        _connected = false;
        System.Console.WriteLine($"[ws] connection failed: {reason}");
        ConnectionFailed?.Invoke(new Exception(reason));
    }

    [JSInvokable]
    public static void OnWsMessageRaw(byte[] data)
    {
        if (data.Length == 0)
            return;

        // TEMP diagnostics: confirm inbound datagrams arrive via the raw path and reach the mesh.
        if (_wsRawLogs < 8)
        {
            _wsRawLogs++;
            System.Console.WriteLine($"[ws] RAW recv {data.Length} bytes: {Convert.ToHexString(data, 0, Math.Min(16, data.Length))}");
        }

        try
        {
            MessageReceived?.Invoke(data);
        }
        catch (Exception e)
        {
            System.Console.WriteLine($"[ws] message handler failed: {e.Message}");
        }
    }

    private static int _wsRawLogs;
}
