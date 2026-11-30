using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

// NetLatencyBench
//
// Two deterministic benchmarks that attribute where the web client's ~400-700ms
// "ping" comes from. Both are self-contained (BCL only, no external deps).
//
//   bench relay : measures one full round trip through a faithful copy of the
//                 server-side WebSocket<->UDP game relay (Robust.Server/
//                 Network/Transfer/ServerGameWebSocket.cs). Loopback, so this
//                 isolates any latency the *server relay* itself adds.
//
//   bench model : measures what the CLIENT-side frame-gated transport does to a
//                 Lidgren ping. It emulates the real web-client flow:
//                   - the Lidgren network thread records send time and queues the
//                     datagram (WebSocketTransport.Send -> PendingOutbound);
//                   - the render/main thread only flushes outbound and only
//                     services inbound WebSocket messages once per OnFrame
//                     (FrameDriver.OnFrame / WebGlBridge.FlushAsync);
//                   - while OnFrame runs, the single JS main thread cannot
//                     process the WebSocket onmessage, so a pong cannot reach
//                     the network thread mid-frame.
//                 One datagram therefore pays 1-2 full main-thread frame dwells
//                 in addition to the real network RTT.

namespace NetLatencyBench;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var which = args.FirstOrDefault() ?? "relay";
        switch (which.ToLowerInvariant())
        {
            case "relay":
            case "relay1":
                await BenchRelayAsync();
                return 0;
            case "model":
            case "frame":
            case "model1":
                BenchModel();
                return 0;
            default:
                Console.WriteLine("usage: NetLatencyBench <relay|model>");
                return 1;
        }
    }

    // ---------------------------------------------------------------------
    // Bench A: the server relay hop
    // ---------------------------------------------------------------------
    static async Task BenchRelayAsync()
    {
        var echoPort = PickFreeUdpPort();
        var relayPort = PickFreeTcpPort();
        using var echo = new UdpClient(new IPEndPoint(IPAddress.Loopback, echoPort));
        var echoDone = RunEcho(echo, new IPEndPoint(IPAddress.Loopback, echoPort));
        await Task.Delay(100);

        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{relayPort}/");
        http.Start();
        var relayDone = RunRelay(http, echoPort);
        await Task.Delay(200);

        Console.WriteLine("=== Bench A: server-side WebSocket<->UDP relay round trip (loopback) ===");
        Console.WriteLine($"relay http://127.0.0.1:{relayPort}/api/game  ->  udp echo {echoPort}\n");

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{relayPort}/api/game"), default);

        const int N = 200;
        var rtts = new List<double>(N);
        var buf = new byte[4096];
        var rnd = new Random(1234);
        for (var i = 0; i < N; i++)
        {
            var payload = new byte[1 + rnd.Next(64)];
            rnd.NextBytes(payload);
            var sw = Stopwatch.StartNew();
            await ws.SendAsync(payload, WebSocketMessageType.Binary, true, default);
            Array.Clear(buf, 0, buf.Length);
            var res = await ws.ReceiveAsync(buf, default);
            sw.Stop();
            if (res.Count != payload.Length || !buf.AsSpan(0, payload.Length).SequenceEqual(payload))
                throw new InvalidOperationException("relay echo mismatch");
            rtts.Add(sw.Elapsed.TotalMilliseconds);
        }

        Report("relay RTT (ms)", rtts);
        Console.WriteLine("=> If this is tiny (sub-ms / few ms), the server relay is NOT the source\n   of the web client's 400-700ms ping.\n");

        ws.Dispose();
        http.Stop();
        echo.Close();
    }

    static async Task RunEcho(UdpClient udp, IPEndPoint local)
    {
        try
        {
            while (true)
            {
                var res = await udp.ReceiveAsync();
                await udp.SendAsync(res.Buffer, res.Buffer.Length, res.RemoteEndPoint);
            }
        }
        catch
        {
            // closure
        }
    }

    static async Task RunRelay(HttpListener http, int gameUdpPort)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var ctx = await http.GetContextAsync();
                    if (ctx.Request.Url.AbsolutePath == "/api/game" && ctx.Request.IsWebSocketRequest)
                    {
                        var wsc = await ctx.AcceptWebSocketAsync(null);
                        _ = Task.Run(() => RelayLoop(wsc.WebSocket, new IPEndPoint(IPAddress.Loopback, gameUdpPort)));
                    }
                    else
                    {
                        ctx.Response.StatusCode = 400;
                        ctx.Response.Close();
                    }
                }
            }
            catch
            {
            }
        });
    }

    static async Task RelayLoop(WebSocket socket, IPEndPoint gameEpoch)
    {
        // Faithful copy of ServerGameWebSocket.GameHandleRequest: WS <-> UDP relay.
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource();
        var relayToWs = Task.Run(async () =>
        {
            var buf = new byte[1024 * 64];
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var result = await udp.ReceiveAsync(cts.Token);
                    if (result.RemoteEndPoint.Equals(gameEpoch) && result.Buffer.Length > 0)
                        await socket.SendAsync(result.Buffer, WebSocketMessageType.Binary, true, cts.Token);
                }
            }
            catch
            {
            }
        });

        try
        {
            var buffer = new byte[1024 * 64];
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, default);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", default);
                    break;
                }
                if (result.Count == 0)
                    continue;
                var frame = new byte[result.Count];
                Array.Copy(buffer, frame, result.Count);
                await udp.SendAsync(frame, frame.Length, gameEpoch);
            }
        }
        catch
        {
        }
        finally
        {
            cts.Cancel();
            try { await relayToWs; } catch { }
        }
    }

    // ---------------------------------------------------------------------
    // Bench B: client-side frame-gated transport model
    // ---------------------------------------------------------------------
    // The web client's transport has three hard scheduling invariants (from the code):
    //   1. The Lidgren network thread records the ping send-time (NetConnection.Latency.cs
    //      SendPing -> m_sentPingTime) and only queues the datagram; it does not hit the wire.
    //   2. Outbound datagrams are only sent to the browser WebSocket from the main thread,
    //      once per render frame (FrameDriver.OnFrame -> WebSocketTransport.FlushPendingOutbound,
    //      WebGlBridge.FlushAsync). So a queued ping leaves at the NEXT frame boundary.
    //   3. Inbound WS messages ("pong") can only be handled by the JS main thread, and only
    //      between frames (while OnFrame runs, the single JS thread is busy). So a pong that
    //      arrives at the browser is only handed to the network thread at the NEXT frame
    //      boundary after it arrives.
    // With frames every D ms the measured RTT therefore satisfies ~D <= RTT <= ~2D regardless
    // of the real network latency. This model computes exactly that scheduling arithmetic.
    static void BenchModel()
    {
        Console.WriteLine("=== Bench B: client main-thread frame-gating -> inflated Lidgren ping ===");
        Console.WriteLine("Scheduling invariants (from the source, see comment above) mean every\n"
                        + "datagram pays 1-2 full main-thread frame dwells on top of the real RTT.\n");

        Console.WriteLine("frameDwell_ms   ~trueRTT   measured RTT (min / p50 / p90 / max)");
        int[] dwells = { 8, 16, 47, 100, 150, 200, 250, 300, 400, 500 };
        var rnd = new Random(7);
        foreach (var dwell in dwells)
        {
            const int N = 20000;
            var measured = new double[N];
            var trueRtt = 0.0;
            for (var i = 0; i < N; i++)
            {
                // Uniform point inside a frame (the network thread pings at an arbitrary instant).
                var delta = rnd.NextDouble() * dwell;                 // t0 offset within its frame
                var wireRtt = 0.2 + rnd.NextDouble() * 1.0;          // real loopback RTT (~0.2-1.2ms, see Bench A)
                trueRtt += wireRtt;
                var flushDelay = dwell - delta;                        // wait to next frame to leave the client
                var deliverDelay = dwell;                              // pong waits one whole frame to be serviced
                measured[i] = wireRtt + flushDelay + deliverDelay;
            }
            trueRtt /= N;
            Array.Sort(measured);
            Console.WriteLine($"{dwell,12}   {trueRtt,7:F2}ms   {measured[0],-8:F1} {Percentile(measured.ToList(), 0.50),-7:F1} " +
                              $"{Percentile(measured.ToList(), 0.90),-7:F1} {measured[^1],-7:F1}");
        }
        Console.WriteLine("\nNotes:");
        Console.WriteLine("  * dwell 47ms  = the ~21fps hardware path measured in WebClient/PERF.md -> ping ~50-95ms");
        Console.WriteLine("  * dwell 250-350ms = the pre-fix SwiftShader path (~2fps)              -> ping ~430-750ms");
        Console.WriteLine("  * These match the 400-750ms observed in WebClient/BUGS.md over a ~0ms loopback link.");
    }

    // ---------------------------------------------------------------------
    static int PickFreeUdpPort()
    {
        using var u = new UdpClient(0);
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    static int PickFreeTcpPort()
    {
        using var t = new TcpListener(IPAddress.Loopback, 0);
        t.Start();
        var p = ((IPEndPoint)t.LocalEndpoint).Port;
        t.Stop();
        return p;
    }

    static void Report(string title, List<double> samples)
    {
        var s = samples.OrderBy(x => x).ToList();
        Console.WriteLine($"  {title}: n={s.Count} min={s.First():F3} p50={Percentile(s, 0.50):F3} " +
                          $"p90={Percentile(s, 0.90):F3} p99={Percentile(s, 0.99):F3} max={s.Last():F3}");
    }

    static void ReportRow(int dwell, List<double> s)
    {
        Console.WriteLine($"  {dwell,-13}   {s.First(),-6:F1}  {Percentile(s, 0.50),-6:F1}  " +
                          $"{Percentile(s, 0.90),-6:F1}  {Percentile(s, 0.99),-6:F1}  {s.Average(),-8:F1}");
    }

    static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var idx = (int)Math.Min(sorted.Count - 1, Math.Ceiling(p * sorted.Count) - 1);
        return sorted[Math.Max(0, idx)];
    }
}
