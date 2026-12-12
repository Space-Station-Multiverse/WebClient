using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.JSInterop;
using Robust.Shared.Maths;

namespace SSMV.WebClient.Renderer;

/// <summary>
/// Bridge between the C# renderer (ClydeWebGL) and the browser WebGL2 canvas.
///
/// <see cref="ClydeWebGL.Render"/> appends GL commands synchronously into a per-frame command
/// buffer; the asynchronous <see cref="FlushAsync"/> sends that batch to JS in one interop call.
///
/// The command batch is BINARY (not JSON): per-frame the batch can grow to tens of KB of geometry
/// (full UI + world pass). The old JSON path built a single huge escaped string plus a boxed
/// <c>List&lt;object[]&gt;</c>, which transiently (and unrecoverably) exhausted the wasm heap during
/// the in-game state flood — observed as <c>System.OutOfMemoryException</c> in
/// <c>JsonSerializer.Serialize</c> while marshalling. Binary float32 keeps the batch ~4x smaller and
/// avoids the string allocation entirely. The opcodes below MUST stay in lockstep with
/// <c>ssmv.webgl.js</c>'s <c>execBinary</c>.
/// </summary>
    internal static class WebGlBridge
    {
        private static IJSRuntime? _js;
        private static readonly MemoryStream Batch = new();
        private static long _lastBigBatchLogMs;

        // Opcode table (match ssmv.webgl.js execBinary exactly).
        private const byte OpSc = 1;        // clearColor  (4 floats)
        private const byte OpCl = 2;        // clear       (0)
        private const byte OpQuad = 3;      // solid quad  (8)
        private const byte OpTex = 4;       // textured quad (13)
        private const byte OpTq = 5;        // textured quad, arbitrary corners + uvs (21)
        private const byte OpRq = 6;        // solid quad, arbitrary corners (12)
        private const byte OpScissor = 7;   // scissor enable (4)
        private const byte OpNoScissor = 8; // scissor disable (0)
        private const byte OpAmbient = 9;   // light FBO clear colour (3 floats: r,g,b)
        private const byte OpLight = 10;    // additive point light (13 floats: ndcX,ndcY,radiusPx,range,r,g,b,falloff,curve,castShadows,maskTexId,maskRotation,hasMask)
        private const byte OpLightBegin = 11; // begin lit span (0): render light FBO + apply lightmap
        private const byte OpLightEnd = 12;   // end lit span (0)
        private const byte OpOccl = 13;       // occluder polygons (var-length: int32 nbytes + float payload)
        private const byte OpTileUpload = 14; // cached tile layer geometry (var-length: int32 nbytes + atlasId + interleaved verts)
        private const byte OpTileDraw = 15;   // redraw the cached tile layer (0)
        private const byte OpFov = 16;        // FOV shadow overlay (2 floats: eye NDC x,y)
        private const byte OpCsb = 17;        // batched textured world quads (var-length: int32 nbytes + texId + quads)
        private const byte OpUiCacheBegin = 18; // begin chrome re-bake into the UI cache FBO (0)
        private const byte OpUiCacheEnd = 19;   // end chrome re-bake + blit cache to main FB (0)
        private const byte OpUiCacheBlit = 20;  // blit cached chrome over the main FB (0)
        private const byte OpCmask = 21;        // GradientCircleMask vignette (17 floats: 8 corners + color.rgb + time + innerR + innerMaxR + outerR + outerMaxR + alphaOuter)

        private static byte OpcodeFor(string op, int argCount)
        {
            return op switch
            {
                "sc" when argCount == 4 => OpSc,
                "cl" when argCount == 0 => OpCl,
                "quad" when argCount == 8 => OpQuad,
                "tex" when argCount == 13 => OpTex,
                "tq" when argCount == 21 => OpTq,
                "rq" when argCount == 12 => OpRq,
                "scissor" when argCount == 4 => OpScissor,
                "noscissor" when argCount == 0 => OpNoScissor,
                "ambient" when argCount == 3 => OpAmbient,
                "light" when argCount == 13 => OpLight,
                "lightbegin" when argCount == 0 => OpLightBegin,
                "lightend" when argCount == 0 => OpLightEnd,
                _ => throw new ArgumentException($"WebGlBridge: no binary opcode for '{op}' ({argCount} args)")
            };
        }

        /// <summary>True when the browser confirmed a working light FBO (per-pixel lighting). Until
        /// init completes this stays false, so the renderer falls back to the per-object tint.</summary>
        public static bool LightingSupported { get; private set; }

        internal static void SetLightingSupported(bool value)
        {
            LightingSupported = value;
        }

        /// <summary>Recovery probe for the per-pixel light FBO. When lighting is in the fallback
        /// (broken) state, the JS no longer runs the light pass, so it can never self-heal on its
        /// own. Periodically ask JS to re-attempt the FBO creation; on success the JS resets its
        /// own broken flag and we restore per-pixel lighting here.</summary>
        public static async Task ProbeLightingRecoveryAsync()
        {
            if (_js == null || LightingSupported)
                return;
            try
            {
                if (await _js.InvokeAsync<bool>("SSMVWebGL.lightingSupported"))
                    LightingSupported = true;
            }
            catch
            {
                // keep the fallback; will probe again later
            }
        }

        /// <summary>Current browser canvas/backing resolution. The web renderer runs at the real
        /// window resolution (not a fixed 1280x720 stretched surface), so UI/world pixels stay square
        /// when the window is resized.</summary>
        public static Vector2i ScreenSize { get; private set; } = new(1280, 720);

        internal static void SetScreenSize(int width, int height)
        {
            if (width < 1 || height < 1)
                return;
            ScreenSize = new Vector2i(width, height);
        }

        /// <summary>Runtime access for other bridge members (e.g. WebSocketTransport).</summary>
        internal static IJSRuntime? JsRuntime => _js;

        /// <summary>Invokes a JS function synchronously when possible (never awaited; used from
        /// synchronous engine callbacks like Clyde.TextInputStart).</summary>
        internal static void InvokeJsVoid(string method, params object?[] args)
        {
            if (_js is IJSInProcessRuntime sync)
                sync.InvokeVoid(method, args);
            else
                _ = _js?.InvokeVoidAsync(method, args);
        }

    /// <summary>
    /// The canvas id this spike renders into.
    /// </summary>
    public const string CanvasId = "ssmv-canvas";

    public static bool IsReady => _js != null;

    public static void SetRuntime(IJSRuntime js)
    {
        _js = js;
    }

    /// <summary>Initializes the WebGL2 context + shaders in the browser. Idempotent.</summary>
    public static async Task<bool> EnsureInitAsync()
    {
        if (_js == null)
            return false;

        var ok = await _js.InvokeAsync<bool>("SSMVWebGL.init", CanvasId);
        if (ok)
        {
            try
            {
                var sz = await _js.InvokeAsync<int[]>("SSMVWebGL.getScreenSize");
                if (sz is { Length: >= 2 })
                    SetScreenSize(sz[0], sz[1]);
            }
            catch
            {
                // keep the default/fallback resolution
            }

            try
            {
                LightingSupported = await _js.InvokeAsync<bool>("SSMVWebGL.lightingSupported");
            }
            catch
            {
                LightingSupported = false;
            }

            try
            {
                await EnsureZeroCopyAsync();
            }
            catch
            {
                // keep the byte[] fallback path
            }
        }

        return ok;
    }

    // Number of commands written this frame (diagnostic).
    private static int _cmdCount;

    // Per-frame render-command count that exceeded the "large batch" threshold (diagnostic).
    private static bool _largeBatchReported;

    public static void BeginFrame()
    {
        Batch.SetLength(0);
        _cmdCount = 0;
        _largeBatchReported = false;
    }

    /// <summary>
    /// Runs a draw callback for a render target without a browser backer. Its commands must not
    /// reach the main canvas. Keep earlier commands and support nested callbacks and exceptions.
    /// </summary>
    internal static void DiscardRenderCommands(Action draw)
    {
        var length = Batch.Length;
        var position = Batch.Position;
        var count = _cmdCount;
        var wbVertsCount = _wbVertsCount;
        var wbTexId = _wbTexId;
        var wbCount = _wbCount;
        var sVertsCount = _sVertsCount;
        var sTexId = _sTexId;
        try
        {
            draw();
        }
        finally
        {
            Batch.SetLength(length);
            Batch.Position = position;
            _cmdCount = count;
            // A nested render-target callback (offscreen dummy target in the browser) can draw
            // world quads that accumulate into the active world batch. Those must be discarded
            // too, otherwise the (invisible) callback geometry leaks into the main stream on the
            // next FlushWorldBatch (e.g. GridStencilSystem's white wall mask over the floor).
            if (_wbVertsCount != wbVertsCount)
                _wbVertsCount = wbVertsCount;
            _wbTexId = wbTexId;
            _wbCount = wbCount;
            // Same for the screen/UI batch: a nested render-target callback inside the UI pass can
            // emit screen quads; discard them with the callback.
            _sVertsCount = sVertsCount;
            _sTexId = sTexId;
        }
    }

    public static void Cmd(string op, params float[] args)
    {
        var opcode = OpcodeFor(op, args.Length);
        Batch.WriteByte(opcode);
        Span<byte> tmp = stackalloc byte[4];
        foreach (var f in args)
        {
            BinaryPrimitives.WriteSingleLittleEndian(tmp, f);
            Batch.Write(tmp);
        }

        _cmdCount++;
    }

    // ---- non-allocating hot emitters ----
    // The UI + world passes emit thousands of textured/solid quads per frame. These write the full
    // payload in ONE span copy from a stackalloc (no `params float[]`, no per-float MemoryStream
    // writes), which removes the dominant per-draw allocation/GC cost measured by the profiler.

    /// <summary>Writes an int32 + float payload opcode with a single span blob.</summary>
    private static void WriteOpBlob(byte opcode, ReadOnlySpan<float> args)
    {
        Batch.WriteByte(opcode);
        Batch.Write(MemoryMarshal.AsBytes(args));
        _cmdCount++;
    }

    /// <summary>textured quad, arbitrary corners: texId + 8 pos + 8 uv + 4 color (must stay in
    /// lockstep with JS "tq"). Allocation-free.</summary>
    internal static void CmdTq(
        int texId,
        float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3,
        float u0, float v0, float u1, float v1, float u2, float v2, float u3, float v3,
        float r, float g, float b, float a)
    {
        WebProf.Begin(WebProf.EmitSlot);
        Span<float> f = stackalloc float[21];
        f[0] = texId;
        f[1] = x0; f[2] = y0;
        f[3] = x1; f[4] = y1;
        f[5] = x2; f[6] = y2;
        f[7] = x3; f[8] = y3;
        f[9] = u0; f[10] = v0;
        f[11] = u1; f[12] = v1;
        f[13] = u2; f[14] = v2;
        f[15] = u3; f[16] = v3;
        f[17] = r; f[18] = g; f[19] = b; f[20] = a;
        WriteOpBlob(OpTq, f);
        WebProf.End(WebProf.EmitSlot);
    }

    /// <summary>solid quad, arbitrary corners: 8 pos + 4 color (lockstep with JS "rq").
    /// Allocation-free.</summary>
    internal static void CmdRq(
        float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3,
        float r, float g, float b, float a)
    {
        WebProf.Begin(WebProf.EmitSlot);
        Span<float> f = stackalloc float[12];
        f[0] = x0; f[1] = y0;
        f[2] = x1; f[3] = y1;
        f[4] = x2; f[5] = y2;
        f[6] = x3; f[7] = y3;
        f[8] = r; f[9] = g; f[10] = b; f[11] = a;
        WriteOpBlob(OpRq, f);
        WebProf.End(WebProf.EmitSlot);
    }

    /// <summary>
    /// Emits the per-frame occluder polygon list for the JS light-shadow pass. Payload (all float32):
    /// [polyCount, then per polygon: vertexCount, then vertexCount * (x,y) in NDC]. Written with a
    /// var-length frame (opcode + int32 byteCount + payload) so the chunk walker can measure it.
    /// </summary>
    public static void CmdOccluders(List<float> payload)
    {
        Batch.WriteByte(OpOccl);
        Span<byte> lenbuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenbuf, payload.Count * 4);
        Batch.Write(lenbuf);
        Span<byte> tmp = stackalloc byte[4];
        foreach (var f in payload)
        {
            BinaryPrimitives.WriteSingleLittleEndian(tmp, f);
            Batch.Write(tmp);
        }

        _cmdCount++;
    }

    /// <summary>
    /// Uploads the cached tile-layer geometry for the JS instance path. Payload:
    /// [atlasId(float), then interleaved verts [x,y,u,v,r,g,b,a] (2 triangles per tile, NDC)]. Written
    /// with a var-length frame (opcode + int32 byteCount + payload). Sent only when the tile cache is
    /// rebuilt (camera moved / refresh); the geometry is then re-drawn per frame with CmdTileDraw.
    /// </summary>
    public static void CmdTileUpload(int atlasId, List<float> verts)
    {
        Batch.WriteByte(OpTileUpload);
        Span<byte> lenbuf = stackalloc byte[4];
        var nbytes = checked((verts.Count + 1) * 4); // +1 for the atlasId float
        BinaryPrimitives.WriteInt32LittleEndian(lenbuf, nbytes);
        Batch.Write(lenbuf);
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(tmp, atlasId);
        Batch.Write(tmp);
        Batch.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(verts)));
        _cmdCount++;
    }

    /// <summary>Re-draws the previously uploaded cached tile layer (one tiny command instead of
    /// thousands of per-tile quads).</summary>
    public static void CmdTileDraw()
    {
        Batch.WriteByte(OpTileDraw);
        _cmdCount++;
    }

    /// <summary>Applies the eye's FOV shadow mask to the current framebuffer. The JS side reuses the
    /// occluder polygons from the world span and builds stencil shadow volumes around the eye.
    /// </summary>
    public static void CmdFov(float eyeNdcX, float eyeNdcY)
    {
        Batch.WriteByte(OpFov);
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(tmp, eyeNdcX);
        Batch.Write(tmp);
        BinaryPrimitives.WriteSingleLittleEndian(tmp, eyeNdcY);
        Batch.Write(tmp);
        _cmdCount++;
    }

    // ---- batched world texture quads ("csb": instanced geometry for the dynamic world pass) ----
    // The world pass emits thousands of textured quads per frame (entity sprites + overlay panels +
    // tile geometry on cache-miss frames). Emitting one "tq" command per quad puts a per-quad
    // opcode + payload into the binary stream, and forces a per-quad JS DataView parse + per-quad
    // JS array allocations in ssmv.webgl.js drawTq. Instead, contiguous same-texture runs of world
    // quads are accumulated here and flushed as ONE var-length command whose payload the JS
    // bulk-copies into the shared vertex buffer (no per-quad parse). The C# side flushes each run at
    // exactly the stream position its first quad would have had, and the JS appends into the same
    // texVerts run that immediate "tq" commands use, so draw order and light-span state (the
    // flushBatch at "lightend" draws while litActive is still true) are byte-identical to the
    // per-quad stream.
    //
    // Payload (all float32 LE): [texId, then per quad: 8 pos + 8 uv + 4 color] (20 floats/quad,
    // NDC already computed by the caller). The JS triangulates each quad (a,b,c)(b,d,c) exactly as
    // addTex does and appends to the tex run.
    private static bool _wbActive;
    private static int _wbTexId;
    private static int _wbCount;
    private static float[] _wbVerts = new float[1 << 14];
    private static int _wbVertsCount;

    /// <summary>Runtime A/B switch for the batched world-quad path (?nobatch=1). When false,
    /// <see cref="CmdWorldTq"/> falls through to the per-quad <see cref="CmdTq"/> so the two code
    /// paths can be measured on an identical scene.</summary>
    public static bool WorldBatchingEnabled { get; set; } = true;

    /// <summary>Starts accumulating world texture quads for this frame's world pass. Idempotent:
    /// if already active, the previous accumulation is flushed first (keeps stream order).</summary>
    public static void BeginWorldBatch()
    {
        FlushWorldBatch();
        _wbActive = true;
    }

    /// <summary>Flushes the current accumulated texture run as one batched command. No-op (and safe
    /// to call at any state boundary) when there is nothing pending or batching is inactive.</summary>
    public static void FlushWorldBatch()
    {
        if (!_wbActive || _wbTexId == 0 || _wbVertsCount == 0)
        {
            _wbVertsCount = 0;
            _wbTexId = 0;
            return;
        }

        WriteCsbRun(_wbTexId, _wbVerts.AsSpan(0, _wbVertsCount));
        _wbVertsCount = 0;
        _wbTexId = 0;
    }

    /// <summary>Writes one "csb" batched-textured-quad command for a texture run directly into the
    /// frame batch: opcode + int32 byteCount + texId + the interleaved per-quad payload. Shared by
    /// the world pass and the screen/UI pass (both use the same GPU-instance run mechanism).</summary>
    private static void WriteCsbRun(int texId, ReadOnlySpan<float> verts)
    {
        Batch.WriteByte(OpCsb);
        Span<byte> lenbuf = stackalloc byte[4];
        var nbytes = checked((verts.Length + 1) * 4); // +1 for the texId float
        BinaryPrimitives.WriteInt32LittleEndian(lenbuf, nbytes);
        Batch.Write(lenbuf);
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(tmp, texId);
        Batch.Write(tmp);
        Batch.Write(MemoryMarshal.AsBytes(verts));
        _cmdCount++;
    }

    // ---- batched screen/UI texture quads ----
    // The UI/HUD pass emits textured quads (styleboxes, icons, glyph textures) every frame. The
    // world pass batching above cuts per-quad commands for the world; the screen pass does the same
    // for UI quads. It uses the SAME "csb" opcode and the SAME JS tex-run machinery, so no JS change
    // is needed — the C# side just flushes contiguous same-texture runs of UI quads at safe stream
    // boundaries (texture change, scissor change, the nested world pass start, and the end of the UI
    // pass). Because the UI is outside the light span, these runs draw unlit exactly as the per-quad
    // UI quads do today.
    private static bool _sActive;
    private static int _sTexId;
    private static float[] _sVerts = new float[1 << 14];
    private static int _sVertsCount;

    /// <summary>Runtime A/B switch for the screen/UI quad batching (?uibatch=1). OFF by default:
    /// instrumenting the UI pass showed the per-quad EMIT is only ~1 ms of the ~30 ms UI slot — the
    /// bottleneck is the engine's per-frame control drawing (transforms, texture resolves, text
    /// layout), which batching does not touch. The batched path is kept as an opt-in experiment
    /// (it also removes per-quad JS array allocations); enable to A/B it on real hardware.
    /// The world pass batching (CmdWorldTq) is independent and remains ON.</summary>
    public static bool ScreenBatchingEnabled { get; set; } = false;

    /// <summary>Starts accumulating screen/UI texture quads for this frame's UI pass. Idempotent.</summary>
    public static void BeginScreenBatch()
    {
        FlushScreenBatch();
        _sActive = true;
    }

    /// <summary>Flushes the current screen texture run as one batched command. Must be called before
    /// ANY stream-state change that must precede the pending quads (scissor, the nested world pass,
    /// a solid draw) and before ending the UI pass.</summary>
    public static void FlushScreenBatch()
    {
        if (!_sActive || _sTexId == 0 || _sVertsCount == 0)
        {
            _sVertsCount = 0;
            _sTexId = 0;
            return;
        }

        WriteCsbRun(_sTexId, _sVerts.AsSpan(0, _sVertsCount));
        _sVertsCount = 0;
        _sTexId = 0;
    }

    /// <summary>Flushes + deactivates screen batching (end of the UI pass).</summary>
    public static void EndScreenBatch()
    {
        FlushScreenBatch();
        _sActive = false;
    }

    /// <summary>Accumulates a screen/UI textured quad into the current run. Falls through to the
    /// per-quad <see cref="CmdTq"/> when screen batching is inactive or disabled (?nouibatch=1).</summary>
    internal static void CmdScreenTq(
        int texId,
        float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3,
        float u0, float v0, float u1, float v1, float u2, float v2, float u3, float v3,
        float r, float g, float b, float a)
    {
        if (!_sActive || !ScreenBatchingEnabled)
        {
            CmdTq(texId, x0, y0, x1, y1, x2, y2, x3, y3,
                u0, v0, u1, v1, u2, v2, u3, v3, r, g, b, a);
            return;
        }

        if (_sTexId != 0 && _sTexId != texId)
            FlushScreenBatch();

        if (_sVertsCount + 20 > _sVerts.Length)
            Array.Resize(ref _sVerts, Math.Max(_sVerts.Length * 2, _sVertsCount + 20));

        _sTexId = texId;
        var v = _sVerts;
        var o = _sVertsCount;
        v[o] = x0; v[o + 1] = y0;
        v[o + 2] = x1; v[o + 3] = y1;
        v[o + 4] = x2; v[o + 5] = y2;
        v[o + 6] = x3; v[o + 7] = y3;
        v[o + 8] = u0; v[o + 9] = v0;
        v[o + 10] = u1; v[o + 11] = v1;
        v[o + 12] = u2; v[o + 13] = v2;
        v[o + 14] = u3; v[o + 15] = v3;
        v[o + 16] = r; v[o + 17] = g; v[o + 18] = b; v[o + 19] = a;
        _sVertsCount = o + 20;
    }

    /// <summary>Flushes + deactivates world batching. Must be called when the world pass ends so the
    /// UI pass (and all later immediate commands) is never absorbed into a stale run.</summary>
    public static void EndWorldBatch()
    {
        FlushWorldBatch();
        _wbActive = false;
    }

    /// <summary>Batched variant of <see cref="CmdTq"/> for the world pass. When world batching is
    /// active the quad is accumulated into the current texture run (flushing the previous run when
    /// the texture changes). Otherwise it falls through to the per-quad <see cref="CmdTq"/> (the
    /// UI / pseudo-world screen paths are unaffected). Allocation-free on the hot path.</summary>
    internal static void CmdWorldTq(
        int texId,
        float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3,
        float u0, float v0, float u1, float v1, float u2, float v2, float u3, float v3,
        float r, float g, float b, float a)
    {
        if (!_wbActive || !WorldBatchingEnabled)
        {
            // Not inside the world pass: this is either outside a batch entirely (renderTest etc.)
            // or a UI/sprite-view quad drawn via the world handle (item icons in the HUD). Route it
            // to the screen/UI batch when that is open so HUD icons are batched too; otherwise it
            // falls through to the per-quad emit.
            CmdScreenTq(texId, x0, y0, x1, y1, x2, y2, x3, y3,
                u0, v0, u1, v1, u2, v2, u3, v3, r, g, b, a);
            return;
        }

        if (_wbTexId != 0 && _wbTexId != texId)
            FlushWorldBatch();

        if (_wbVertsCount + 20 > _wbVerts.Length)
            Array.Resize(ref _wbVerts, Math.Max(_wbVerts.Length * 2, _wbVertsCount + 20));

        _wbTexId = texId;
        var v = _wbVerts;
        var o = _wbVertsCount;
        v[o] = x0; v[o + 1] = y0;
        v[o + 2] = x1; v[o + 3] = y1;
        v[o + 4] = x2; v[o + 5] = y2;
        v[o + 6] = x3; v[o + 7] = y3;
        v[o + 8] = u0; v[o + 9] = v0;
        v[o + 10] = u1; v[o + 11] = v1;
        v[o + 12] = u2; v[o + 13] = v2;
        v[o + 14] = u3; v[o + 15] = v3;
        v[o + 16] = r; v[o + 17] = g; v[o + 18] = b; v[o + 19] = a;
        _wbVertsCount = o + 20;
        _wbCount++;

        if (_wbRecord && _wbRecordCount == 0)
        {
            _wbRecordTexId = texId;
            Array.Copy(v, o, _wbRecordBuf, 0, 20);
        }
        if (_wbRecord)
            _wbRecordCount += 20;
    }

    // ---- entity replay-cache support (opt-in ?entcache=1) ----
    // Captures the exact NDC payload of the single quad a simple "inert" sprite emits, so a static
    // sprite can be REPLAYED into the batch next frame without re-running the engine's
    // RenderSprite + drawing-handle work. The captured payload is written through the SAME
    // accumulator, so draw order and texture-run batching are preserved byte-for-byte.
    private static bool _wbRecord;
    private static int _wbRecordTexId;
    private static int _wbRecordCount;
    private static readonly float[] _wbRecordBuf = new float[20];

    /// <summary>Starts recording the (single) world quad emitted during the next RenderSprite call.</summary>
    public static void BeginReplayRecord()
    {
        _wbRecord = true;
        _wbRecordTexId = 0;
        _wbRecordCount = 0;
    }

    /// <summary>Ends recording. Returns the captured quad payload when exactly ONE quad was emitted
    /// (the eligible simple-sprite case) — otherwise false (nothing to cache).</summary>
    public static bool EndReplayRecord(out int texId, out float[] quad)
    {
        _wbRecord = false;
        texId = _wbRecordTexId;
        quad = null!;
        if (_wbRecordTexId == 0 || _wbRecordCount != 20)
            return false;
        quad = (float[])_wbRecordBuf.Clone();
        return true;
    }

    /// <summary>Replays a previously-captured 20-float NDC quad for one sprite into the current
    /// world texture run (same accumulation rules as <see cref="CmdWorldTq"/>).</summary>
    public static void CmdWorldTqData(int texId, ReadOnlySpan<float> q)
    {
        if (q.Length != 20)
            return;
        if (!_wbActive || !WorldBatchingEnabled)
        {
            CmdTq(texId, q[0], q[1], q[2], q[3], q[4], q[5], q[6], q[7],
                q[8], q[9], q[10], q[11], q[12], q[13], q[14], q[15], q[16], q[17], q[18], q[19]);
            return;
        }

        if (_wbTexId != 0 && _wbTexId != texId)
            FlushWorldBatch();

        if (_wbVertsCount + 20 > _wbVerts.Length)
            Array.Resize(ref _wbVerts, Math.Max(_wbVerts.Length * 2, _wbVertsCount + 20));

        _wbTexId = texId;
        q.CopyTo(_wbVerts.AsSpan(_wbVertsCount));
        _wbVertsCount += 20;
        _wbCount++;
    }

    /// <summary>Binds the browser-side UI-compositing cache FBO and clears it transparent, so the
    /// subsequent chrome draw commands are baked into the cache instead of the main canvas.</summary>
    public static void CmdUiCacheBegin()
    {
        Batch.WriteByte(OpUiCacheBegin);
        _cmdCount++;
    }

    /// <summary>Ends a chrome re-bake: bind the main framebuffer and blit the baked cache over it.</summary>
    public static void CmdUiCacheEnd()
    {
        Batch.WriteByte(OpUiCacheEnd);
        _cmdCount++;
    }

    /// <summary>Blits the previously baked chrome cache over the main framebuffer (fast path used on
    /// frames where the UI did not need a re-bake).</summary>
    public static void CmdUiCacheBlit()
    {
        Batch.WriteByte(OpUiCacheBlit);
        _cmdCount++;
    }

    /// <summary>
    /// Emits the browser implementation of the GradientCircleMask shader (mirror of
    /// Resources/Textures/Shaders/gradient_circle_mask.swsl — the DamageOverlay vignette).
    /// Payload: 4 NDC corners, mask colour rgb, then time / innerCircleRadius /
    /// innerCircleMaxRadius / outerCircleRadius / outerCircleMaxRadius / darknessAlphaOuter.
    /// The JS side draws the quad immediately with a dedicated program computing the per-pixel
    /// radial alpha from the screen centre.
    /// </summary>
    public static void CmdCmask(
        float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3,
        float r, float g, float b,
        float time, float innerRadius, float innerMaxRadius, float outerRadius, float outerMaxRadius,
        float alphaOuter)
    {
        Span<float> f = stackalloc float[17];
        f[0] = x0; f[1] = y0;
        f[2] = x1; f[3] = y1;
        f[4] = x2; f[5] = y2;
        f[6] = x3; f[7] = y3;
        f[8] = r; f[9] = g; f[10] = b;
        f[11] = time;
        f[12] = innerRadius;
        f[13] = innerMaxRadius;
        f[14] = outerRadius;
        f[15] = outerMaxRadius;
        f[16] = alphaOuter;
        WriteOpBlob(OpCmask, f);
    }

    // Flush the per-frame batch to JS in bounded chunks (2 MiB each). A pathological frame can emit
    // tens of megabytes of commands (e.g. UI/tile mosaics); a single giant ToArray()->Uint8Array copy
    // was the residual OOM. Chunking bounds every allocation AND every JS interop copy. Sync interop
    // runs each chunk to completion in order, so one frame can never interleave with the next.
    private const int FlushChunkBytes = 1 << 21;

    public static Task FlushAsync()
    {
        // Drain game-transport outbound frames on the main thread before drawing (the Lidgren
        // network thread only enqueues them).
        var flushSw = System.Diagnostics.Stopwatch.StartNew();
        if (_js != null)
            WebSocketTransport.FlushPendingOutbound();
        var drainMs = flushSw.Elapsed.TotalMilliseconds;

        if (_js == null || Batch.Length == 0)
            return Task.CompletedTask;

        var length = (int)Batch.Length;
        var buf = Batch.GetBuffer();
        Batch.SetLength(0);

        // Zero-copy fast path: copy the batch into the pinned wasm-heap buffer (a native memcpy, no
        // JS marshalling) and hand JS the (address,length) so it reads the bytes directly from the
        // shared heap. Falls back to the chunked byte[] path below when unavailable or oversized.
        if (_zeroCopyReady && !ZeroCopyForcedOff && length <= DirectBufCapacity)
        {
            var copySw = System.Diagnostics.Stopwatch.StartNew();
            Buffer.BlockCopy(buf, 0, _directBuf, 0, length);
            var copyMs = copySw.Elapsed.TotalMilliseconds;
            var dispatchSw = System.Diagnostics.Stopwatch.StartNew();
            InvokeExecDirect(unchecked((int)_directBufAddr), length);
            var dispatchMs = dispatchSw.Elapsed.TotalMilliseconds;
            LogFlushDiag(drainMs, copyMs, dispatchMs, length);
            return Task.CompletedTask;
        }

        // Diagnostic: unusually large per-frame batches are a memory-signal worth tracking.
        if (length > (1 << 20) && Environment.TickCount64 - _lastBigBatchLogMs > 3000)
        {
            _lastBigBatchLogMs = Environment.TickCount64;
            System.Console.WriteLine($"[webgl] large frame batch: {length} bytes ({_cmdCount} cmds)");
        }

        // Common case: the whole frame fits in one chunk. Copy the USED bytes into an exact-size
        // array (the internal MemoryStream buffer is capacity-rounded — passing it would marshal
        // stale tail bytes to JS, which measured ~40 ms extra per frame after any buffer ever grew).
        if (length <= FlushChunkBytes)
        {
            var chunk = new byte[length];
            Buffer.BlockCopy(buf, 0, chunk, 0, length);
            InvokeExec(chunk);
            return Task.CompletedTask;
        }

        // Flush in chunks that never SPLIT A SINGLE COMMAND: the JS side (ssmv.webgl.js execBinary)
        // parses the stream as (opcode byte + float32 args) with no framing, so cutting the byte
        // stream at an arbitrary offset corrupts a command at the chunk seam — observed as
        // "SSMVWebGL: unknown binary op N" / "op N failed: RangeError: Offset is outside the bounds
        // of the DataView" whenever one frame's batch exceeded the chunk budget (e.g. the broken
        // parallax emitting a huge tiled draw). Walk the batch command-by-command instead.
        var off = 0;
        while (off < length)
        {
            var start = off;
            // Find the earliest byte offset >= off+1 that lands on a command boundary.
            var next = off;
            var commands = 0;
            while (next < length && next - start < FlushChunkBytes)
            {
                var op = buf[next];
                var argsBytes = CommandArgBytesAt(buf, next, op);
                // Unknown opcode: to stay in lockstep with the JS parser, skip 1 byte (matching the
                // JS unknown-op fallback OP_ARGS_BYTES[op] || 0) and treat it as a boundary here.
                next += 1 + argsBytes;
                commands++;
            }

            if (next <= start)
                next = Math.Min(length, start + FlushChunkBytes);

            var chunk = new byte[next - start];
            Buffer.BlockCopy(buf, start, chunk, 0, chunk.Length);
            InvokeExec(chunk);
            off = next;
        }

        return Task.CompletedTask;
    }

    /// <summary>Bytes of float32 args for a command opcode (matches ssmv.webgl.js OP_ARGS_BYTES).
    /// Unknown opcodes yield 0 so the walker stays in lockstep with the JS parser.</summary>
    private static int CommandArgBytes(byte op)
    {
        return op switch
        {
            OpSc => 4 * 4,
            OpCl => 0,
            OpQuad => 8 * 4,
            OpTex => 13 * 4,
            OpTq => 21 * 4,
            OpRq => 12 * 4,
            OpScissor => 4 * 4,
            OpNoScissor => 0,
            OpAmbient => 3 * 4,
            OpLight => 13 * 4,
            OpLightBegin => 0,
            OpLightEnd => 0,
            OpTileDraw => 0,
            OpFov => 2 * 4,
            OpUiCacheBegin => 0,
            OpUiCacheEnd => 0,
            OpUiCacheBlit => 0,
            OpCmask => 17 * 4,
            _ => 0,
        };
    }

    /// <summary>Command arg byte count, handling the var-length occluder + tile-upload + world-quad
    /// batch opcodes (each carries an int32 byte-count header) by reading it from the buffer.
    /// Fixed-size ops defer to the table.</summary>
    private static int CommandArgBytesAt(byte[] buf, int off, byte op)
    {
        if (op == OpOccl || op == OpTileUpload || op == OpCsb)
        {
            if (off + 5 > buf.Length)
                return 0;
            var nbytes = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off + 1, 4));
            return 4 + Math.Max(0, nbytes);
        }

        return CommandArgBytes(op);
    }

    // ---- zero-copy interop channel ----
    // The per-frame binary command stream is written into a permanently PINNED array in the
    // mono-wasm heap. With wasm threads enabled that heap is backed by a SharedArrayBuffer, so JS
    // reads the bytes DIRECTLY via Module.HEAP8 (see ssmv.webgl.js execMemory) — no per-frame
    // IJSInterop byte[] marshalling copy (the dominant "flush" cost: flush - js-exec was 10-20 ms).
    // Pass only (address, length) across the interop boundary (cheap ints). A one-time self-test
    // (probeHeap) confirms the managed pointer corresponds to a Module.HEAP8 offset; on failure the
    // old byte[] path stays in force (safe fallback). Forced off with ?interopcopy=1 for A/B.
    private const int DirectBufCapacity = 8 << 20;                // 8 MiB — comfortably above FlushChunkBytes
    private static readonly byte[] _directBuf = GC.AllocateArray<byte>(DirectBufCapacity, pinned: true);
    private static readonly nint _directBufAddr = Marshal.UnsafeAddrOfPinnedArrayElement(_directBuf, 0);
    private static int _directBufAddrBias;   // session calibration: (real Module.HEAP8 offset) - (Marshal addr)
    private static bool _zeroCopyReady;
    private static bool _zeroCopyTested;
    public static bool ZeroCopyForcedOff;

    // Dedicated pinned buffer for the zero-copy NETWORK outbound concatenation (separate from the
    // render command buffer so the drain and the render flush can't race on the async worker read).
    private const int NetBufCapacity = 1 << 20;                  // up to 1 MiB of outbound frames / flush
    private static readonly byte[] _netBuf = GC.AllocateArray<byte>(NetBufCapacity, pinned: true);
    private static readonly nint _netBufAddr = Marshal.UnsafeAddrOfPinnedArrayElement(_netBuf, 0);

    /// <summary>Pinned network-frame concatenation buffer + helper to send it zero-copy to the
    /// network worker (writes into the wasm heap; ssmv.webgl.js wsSendFromHeap slices + transfers).
    /// Returns true when the JS call was made with the address/length (no Blazor byte[] marshalling).</summary>
    public static bool SendNetBatchFromHeap(byte[] payload)
    {
        if (_js == null || payload.Length == 0 || payload.Length > NetBufCapacity)
            return false; // caller should fall back to the marshal path
        Buffer.BlockCopy(payload, 0, _netBuf, 0, payload.Length);
        var addr = unchecked((int)(long)_netBufAddr) + _directBufAddrBias;
        if (_js is IJSInProcessRuntime sync)
            sync.InvokeVoid("SSMVWebGL.wsSendFromHeap", addr, payload.Length);
        else
            _ = _js.InvokeVoidAsync("SSMVWebGL.wsSendFromHeap", addr, payload.Length).AsTask();
        return true;
    }

    // Diagnostic (periodic log): where the per-frame "flush" time goes — how much is the game
    // transport drain, the (now memcpy) copy, and the JS dispatch/execution.
    private static long _lastFlushDiagMs;
    private static readonly object _flushDiagSync = new();
    private static void LogFlushDiag(double drainMs, double copyMs, double dispatchMs, int bytes)
    {
        var now = Environment.TickCount64;
        if (now - _lastFlushDiagMs < 3000)
            return;
        _lastFlushDiagMs = now;
        lock (_flushDiagSync)
        {
            System.Console.WriteLine($"[webgl] flushDiag drain={drainMs:F2}ms copyZero={copyMs:F3}ms dispatch+exec={dispatchMs:F2}ms bytes={bytes}");
        }
    }

    /// <summary>Self-tests the zero-copy channel (writes a sentinel; JS must read it at the same
    /// offset). Called once after JS init; on success logs a marker so perf runs can confirm the
    /// path is active. Never throws — failures keep the old byte[] path.</summary>
    public static async Task EnsureZeroCopyAsync()
    {
        if (_js == null || _zeroCopyTested)
            return;
        _zeroCopyTested = true;
        try
        {
            const uint sentinel = 0xFEEDFACE;
            // Write the sentinel into the first words of the pinned buffer (used regions only).
            BinaryPrimitives.WriteUInt32LittleEndian(_directBuf.AsSpan(0, 4), sentinel);
            var addr = (int)(long)_directBufAddr;

            long read;
            if (_js is IJSInProcessRuntime sync)
                read = sync.Invoke<long>("SSMVWebGL.readHeap", addr);
            else
                read = await _js.InvokeAsync<long>("SSMVWebGL.readHeap", addr);
            var readU = (uint)read;

            // If the pinned-array address is NOT directly a Module.HEAP8 offset, scan the heap for
            // the sentinel to find the real offset and calibrate a session bias. The scan is 4-byte
            // stepped with early exit; the pinned buffer is allocated during static init, so it lives
            // at a low managed-heap address and is found quickly.
            int bias = 0;
            if (readU != sentinel)
            {
                int found;
                if (_js is IJSInProcessRuntime sync2)
                    found = sync2.Invoke<int>("SSMVWebGL.findSentinel", unchecked((int)sentinel), 128 << 20);
                else
                    found = await _js.InvokeAsync<int>("SSMVWebGL.findSentinel", unchecked((int)sentinel), 128 << 20);
                if (found > 0)
                    bias = found - addr;
            }

            if (readU == sentinel || bias != 0)
            {
                _directBufAddrBias = bias;
                _zeroCopyReady = true;
                System.Console.WriteLine($"[webgl] zero-copy interop {(ZeroCopyForcedOff ? "forced OFF (A/B)" : "ENABLED")}: addr=0x{(long)_directBufAddr:x} read=0x{readU:x8} bias={bias}");
            }
            else
            {
                _zeroCopyReady = false;
                System.Console.WriteLine($"[webgl] zero-copy interop self-test FAILED addr=0x{(long)_directBufAddr:x} read=0x{readU:x8} -> byte[] path");
            }
        }
        catch (Exception e)
        {
            _zeroCopyReady = false;
            System.Console.WriteLine($"[webgl] zero-copy interop self-test error -> byte[] path: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void InvokeExecDirect(int addr, int length)
    {
        var realAddr = addr + _directBufAddrBias;
        if (_js is IJSInProcessRuntime sync)
            sync.InvokeVoid("SSMVWebGL.execMemory", realAddr, length);
        else
            _ = _js.InvokeVoidAsync("SSMVWebGL.execMemory", realAddr, length).AsTask();
    }

    private static void InvokeExec(byte[] cmd)
    {
        if (_js is IJSInProcessRuntime sync)
            sync.InvokeVoid("SSMVWebGL.execBinary", cmd);
        else
            _ = _js.InvokeVoidAsync("SSMVWebGL.execBinary", cmd).AsTask();
    }

    /// <summary>Passes a region of the internal batch buffer directly to JS (no copy). The JS side
    /// clamps to [offset, offset+length). Safe because the interop call is synchronous.</summary>
    private static void InvokeExecRange(byte[] batch, int offset, int length)
    {
        if (_js is IJSInProcessRuntime sync)
            sync.InvokeVoid("SSMVWebGL.execBinary", batch, offset, length);
        else
            _ = _js.InvokeVoidAsync("SSMVWebGL.execBinary", batch, offset, length).AsTask();
    }

    // ---- real texture pipeline (C# -> JS) ----
    // Uploads use SYNCHRONOUS interop (IJSInProcessRuntime): during the synchronous engine boot the
    // main thread is blocked, so async interop tasks never complete and every byte[] buffer stays
    // alive (OOM with real content). Sync invocation completes immediately, freeing the buffer.

    /// <summary>Creates (or overwrites) a WebGL texture from raw RGBA bytes. Id must be unique.</summary>
    public static async Task UploadTexture(int id, int width, int height, byte[] rgba)
    {
        if (_js == null)
            return;
        if (_js is IJSInProcessRuntime sync)
            sync.InvokeVoid("SSMVWebGL.createTexture", id, width, height, rgba);
        else
            await _js.InvokeVoidAsync("SSMVWebGL.createTexture", id, width, height, rgba);
    }

    public static async Task UpdateTexture(int id, int x, int y, int width, int height, byte[] rgba)
    {
        if (_js == null)
            return;
        if (_js is IJSInProcessRuntime sync)
            sync.InvokeVoid("SSMVWebGL.updateTexture", id, x, y, width, height, rgba);
        else
            await _js.InvokeVoidAsync("SSMVWebGL.updateTexture", id, x, y, width, height, rgba);
    }

    public static async Task DeleteTexture(int id)
    {
        if (_js == null)
            return;
        if (_js is IJSInProcessRuntime sync)
            sync.InvokeVoid("SSMVWebGL.deleteTexture", id);
        else
            await _js.InvokeVoidAsync("SSMVWebGL.deleteTexture", id);
    }

    /// <summary>Registers a TTF/OTF byte stream as a browser FontFace so canvas glyph rasterization can use it.</summary>
    public static async Task<bool> RegisterFont(string name, byte[] data)
    {
        if (_js == null)
            return false;
        if (_js is IJSInProcessRuntime sync)
            return sync.Invoke<bool>("SSMVWebGL.registerFont", name, data);
        return await _js.InvokeAsync<bool>("SSMVWebGL.registerFont", name, data);
    }

    /// <summary>Rasterizes a single code point at the given pixel size. No in-browser font cache; the
    /// caller (BrowserFontManager) caches results keyed by (face, size, codepoint).
    /// This uses SYNCHRONOUS interop so it can be called from a synchronous render path without
    /// deadlocking the WASM main thread.</summary>
    public static RasterGlyph? RasterizeGlyphSync(string faceName, string text, int px)
    {
        if (_js is not IJSInProcessRuntime sync)
            return null;

        var cp = 0;
        foreach (var r in text.EnumerateRunes()) { cp = r.Value; break; }
        var key = (faceName, px, cp);

        GlyphCalls++;

        // Process-wide raster cache: a glyph's pixels depend only on (face, px, codepoint), so a
        // canvas rasterization is only ever needed once (the old per-font-instance cache + Clear()
        // on overflow re-rasterized every glyph whenever instances/sizes churned — measured ~270 ms
        // of canvas fillText/getImageData/base64 PER FRAME in the UI render pass).
        if (_glyphRasterCache.TryGetValue(key, out var hit))
        {
            // Refresh the LRU stamp on every use (cheap; keeps hot glyphs from being evicted).
            _glyphRasterCache[key] = (hit.Glyph, ++_glyphCacheStamp);
            return hit.Glyph;
        }

        GlyphRasterMisses++;
        if (GlyphMissKeys.Count < GlyphMissKeyCap)
        {
            GlyphMissKeys.TryGetValue(key, out var c);
            GlyphMissKeys[key] = c + 1;
        }

        WebProf.Begin(WebProf.GlyphSlot);
        var packed = DecodeBase64(sync.Invoke<string>("SSMVWebGL.rasterGlyph", faceName, text, Math.Clamp(px, 1, 512)));
        var glyph = UnpackGlyph(packed);
        WebProf.End(WebProf.GlyphSlot);
        if (glyph is { Rgba.Length: > 0 })
        {
            if (_glyphRasterCache.Count >= MaxGlyphRasterCache)
            {
                EvictOldestGlyphRasters(MaxGlyphRasterCache / 2);
                GlyphCacheClears++;
            }
            _glyphRasterCache[key] = (glyph.Value, ++_glyphCacheStamp);
        }

        return glyph;
    }

    public static async Task<RasterGlyph?> RasterizeGlyphAsync(string faceName, string text, int px)
    {
        if (_js == null)
            return null;

        var packed = _js is IJSInProcessRuntime sync
            ? DecodeBase64(sync.Invoke<string>("SSMVWebGL.rasterGlyph", faceName, text, Math.Clamp(px, 1, 512)))
            : DecodeBase64(await _js.InvokeAsync<string>("SSMVWebGL.rasterGlyph", faceName, text, Math.Clamp(px, 1, 512)));
        return UnpackGlyph(packed);
    }

    /// <summary>A rasterized glyph: trimmed bitmap + its positioning metrics (pen-relative bearing and
    /// advance) so text can be laid out on a consistent baseline with proportional spacing.</summary>
    // Process-wide glyph raster cache: face+size+codepoint -> rasterized glyph pixels (the pixels
    // are immutable; the struct shares the byte[] so hits are cheap). Prevents re-rasterizing the
    // same glyph every frame (mouse over UI / layout / camera roam re-queries per-font-instance
    // caches that churn).
    // The value carries a last-use stamp so overflow evicts the OLDEST ~25% instead of the previous
    // wholesale Clear() — a full clear at the cap re-rasterized every hot glyph (measured ~6 ms/frame
    // thrash in busy UI sessions with > MaxGlyphRasterCache distinct glyphs).
    private static readonly Dictionary<(string Face, int Px, int CodePoint), (RasterGlyph Glyph, long Stamp)> _glyphRasterCache = new();
    private const int MaxGlyphRasterCache = 8192;
    private static long _glyphCacheStamp;

    private static void EvictOldestGlyphRasters(int target)
    {
        // Remove the least-recently-used entries until only `target` remain (O(n^2)-ish, but only on
        // cache overflow, which is rare with the raised cap).
        while (_glyphRasterCache.Count > target)
        {
            var oldestKey = default((string, int, int));
            var oldestStamp = long.MaxValue;
            var found = false;
            foreach (var (k, v) in _glyphRasterCache)
            {
                if (v.Stamp < oldestStamp)
                {
                    oldestStamp = v.Stamp;
                    oldestKey = k;
                    found = true;
                }
            }

            if (!found)
                break;
            _glyphRasterCache.Remove(oldestKey);
        }
    }

    // ---- glyph + UI diagnostics (counters reset + logged by WebProf.LogIfDue) ----
    // These let us see WHY the UI pass costs what it does: how many glyph rasterizations are still
    // happening per frame (cache misses / clears) and how many per-quad UI commands are emitted.
    public static int GlyphCalls;
    public static int GlyphRasterMisses;   // process-cache misses = actual canvas rasterizations
    public static int GlyphCacheClears;    // process-cache Clear()s on overflow (raster-thrash marker)
    public static readonly Dictionary<(string Face, int Px, int Cp), int> GlyphMissKeys = new();
    private const int GlyphMissKeyCap = 16;

    internal readonly struct RasterGlyph
    {
        public RasterGlyph(int width, int height, int bearingX, int bearingY, int advance, byte[] rgba)
        {
            Width = width;
            Height = height;
            BearingX = bearingX;
            BearingY = bearingY;
            Advance = advance;
            Rgba = rgba;
        }

        public int Width { get; }
        public int Height { get; }
        public int BearingX { get; }
        public int BearingY { get; }
        public int Advance { get; }
        public byte[] Rgba { get; }
    }

    /// <summary>Parses the (extended) glyph payload: [w,u32][h,u32][bearingX,i32][bearingY,i32][advance,u32] then rgba.</summary>
    internal static RasterGlyph? UnpackGlyph(byte[]? packed)
    {
        const int hdr = 20;
        if (packed == null || packed.Length < hdr)
            return null;

        var w = BitConverter.ToInt32(packed, 0);
        var h = BitConverter.ToInt32(packed, 4);
        var bx = BitConverter.ToInt32(packed, 8);
        var by = BitConverter.ToInt32(packed, 12);
        var advance = BitConverter.ToInt32(packed, 16);
        var bodyLen = checked(w * h * 4);
        if (w <= 0 || h <= 0 || bodyLen <= 0 || packed.Length < hdr + bodyLen)
            return null;

        var rgba = new byte[bodyLen];
        Array.Copy(packed, hdr, rgba, 0, bodyLen);
        return new RasterGlyph(w, h, bx, by, Math.Max(1, advance), rgba);
    }

    private static byte[]? DecodeBase64(string? b64)
    {
        if (string.IsNullOrEmpty(b64))
            return null;
        try
        {
            return Convert.FromBase64String(b64);
        }
        catch
        {
            return null;
        }
    }
}
