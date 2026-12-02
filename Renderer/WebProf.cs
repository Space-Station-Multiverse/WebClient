using System.Diagnostics;
using System.Text;

namespace SSMV.WebClient.Renderer;

/// <summary>
/// Lightweight, allocation-free-per-frame wall-clock profiler for the web render loop. Sections are
/// NESTED (not summed): render includes world; world includes lightemit; flush includes the JS
/// execBinary time. Each reported number is the absolute ms spent in that section per frame average,
/// so they cannot be added together. Logs every N frames to the browser console (captured by the CDP
/// harness) and is a pure no-op (skipping GetTimestamp entirely) when disabled, so it never skews
/// results.
/// </summary>
internal static class WebProf
{
    public const bool Enabled = true;

    public const int OnFrameSlot = 0;
    public const int EngineSlot = 1;
    public const int RenderSlot = 2;
    public const int FlushSlot = 3;
    public const int WorldSlot = 4;
    public const int LightEmitSlot = 5;
    public const int UiSlot = 6;
    public const int EmitSlot = 7;
    public const int GlyphSlot = 8;
    public const int GridsSlot = 9;
    public const int EntitiesSlot = 10;
    public const int OverlaysSlot = 11;
    public const int EntitiesGatherSlot = 12;
    public const int EntitiesSortSlot = 13;
    public const int EntitiesRenderSlot = 14;
    public const int EngineInputSlot = 15;
    public const int EngineTickSlot = 16;
    public const int EngineUpdateSlot = 17;

    private const int LogEvery = 120;

    private static readonly long[] Acc = new long[19];
    private static readonly long[] Cur = new long[19];
    private static int _frames;

    // Per-window counters for the world pass (reset with the timing window).
    private static int _tilesDrawn;
    private static int _spritesDrawn;
    private static int _overlayDraws;
    private static int _replaysDrawn;

    public static void CountTiles() => _tilesDrawn++;
    public static void CountSprites() => _spritesDrawn++;
    public static void CountOverlays() => _overlayDraws++;
    public static void CountReplays() => _replaysDrawn++;

    private static readonly (int Slot, string Name)[] Names =
    {
        (OnFrameSlot, "onframe"),
        (EngineSlot, "engine"),
        (RenderSlot, "render"),
        (FlushSlot, "flush"),
        (WorldSlot, "world"),
        (LightEmitSlot, "lightemit"),
        (UiSlot, "ui"),
        (EmitSlot, "emit"),
        (GlyphSlot, "glyph"),
        (GridsSlot, "grids"),
        (EntitiesSlot, "entities"),
        (OverlaysSlot, "overlays"),
        (EntitiesGatherSlot, "entGather"),
        (EntitiesSortSlot, "entSort"),
        (EntitiesRenderSlot, "entRender"),
        (EngineInputSlot, "engInput"),
        (EngineTickSlot, "engTick"),
        (EngineUpdateSlot, "engUpdate"),
    };

    private static bool _frequencyPrinted;

    public static void LogFrequencyOnce()
    {
        if (Enabled && !_frequencyPrinted)
        {
            _frequencyPrinted = true;
            try
            {
                System.Console.WriteLine($"[prof] Stopwatch.Frequency={Stopwatch.Frequency} IsHighResolution={Stopwatch.IsHighResolution}");
            }
            catch (Exception e)
            {
                System.Console.WriteLine($"[prof] Stopwatch info error: {e.GetType().Name}");
            }
        }
    }

    public static void Begin(int slot)
    {
        if (Enabled)
            Cur[slot] = Stopwatch.GetTimestamp();
    }

    public static void End(int slot)
    {
        if (!Enabled)
            return;
        try
        {
            Acc[slot] += Stopwatch.GetTimestamp() - Cur[slot];
        }
        catch
        {
            // Never let profiling break rendering.
        }
    }

    public static void Frame(int slot, bool begin)
    {
        if (Enabled)
        {
            if (begin) Begin(slot);
            else End(slot);
        }
    }

    public static void LogIfDue()
    {
        if (!Enabled)
            return;
        LogFrequencyOnce();
        if (++_frames < LogEvery)
            return;

        double freq = Stopwatch.Frequency;
        if (freq <= 0)
            freq = 1;
        var sb = new StringBuilder(256);
        sb.Append("[prof] frames=").Append(_frames);
        foreach (var (slot, name) in Names)
        {
            if (Acc[slot] <= 0)
                continue;
            var avgMs = Acc[slot] / freq * 1000.0 / _frames;
            sb.Append(' ').Append(name).Append('=').Append(avgMs.ToString("F2")).Append("ms");
        }
        sb.Append(" tiles=").Append(_tilesDrawn)
          .Append(" sprites=").Append(_spritesDrawn)
          .Append(" overlays=").Append(_overlayDraws)
          .Append(" replays=").Append(_replaysDrawn)
          .Append(" uicacheHits=").Append(Robust.Client.Graphics.Clyde.ClydeWebGL.UiCacheHits)
          .Append(" uicacheRebuilds=").Append(Robust.Client.Graphics.Clyde.ClydeWebGL.UiCacheRebuilds);

        // UI/glyph composition counters (see WebGlBridge / ClydeWebGL): how the UI budget is spent.
        sb.Append(" uiTexQuads=").Append(Robust.Client.Graphics.Clyde.ClydeWebGL.UiTexQuads)
          .Append(" uiSolid=").Append(Robust.Client.Graphics.Clyde.ClydeWebGL.UiSolidRects)
          .Append(" uiTris=").Append(Robust.Client.Graphics.Clyde.ClydeWebGL.UiTris)
          .Append(" resolves=").Append(Robust.Client.Graphics.Clyde.ClydeWebGL.Resolves)
          .Append(" glyphCalls=").Append(WebGlBridge.GlyphCalls)
          .Append(" glyphRaster=").Append(WebGlBridge.GlyphRasterMisses)
          .Append(" glyphClears=").Append(WebGlBridge.GlyphCacheClears);

        sb.Append(" (nested: render>world>lightemit; flush>js-exec; do NOT sum)");
        try
        {
            System.Console.WriteLine(sb.ToString());
        }
        catch
        {
        }

        // Top process-cache-missed glyph keys: the (face,px,cp) still being rasterized -> root cause
        // of the glyph cost if the raster cache is thrashing.
        if (WebGlBridge.GlyphRasterMisses > 0)
        {
            try
            {
                var sb2 = new StringBuilder(128);
                sb2.Append("[prof] glyph miss keys (face,px,cp):");
                var count = 0;
                foreach (var (k, v) in WebGlBridge.GlyphMissKeys)
                {
                    if (++count > 12)
                        break;
                    var faceTail = k.Face.Length <= 12 ? k.Face : k.Face[..12];
                    sb2.Append(" (").Append(faceTail).Append(',').Append(k.Px).Append(',').Append((char)k.Cp).Append("):").Append(v);
                }
                System.Console.WriteLine(sb2.ToString());
            }
            catch
            {
            }
        }

        Array.Clear(Acc);
        _frames = 0;
        _tilesDrawn = 0;
        _spritesDrawn = 0;
        _overlayDraws = 0;
        _replaysDrawn = 0;
        Robust.Client.Graphics.Clyde.ClydeWebGL.UiTexQuads = 0;
        Robust.Client.Graphics.Clyde.ClydeWebGL.UiSolidRects = 0;
        Robust.Client.Graphics.Clyde.ClydeWebGL.UiTris = 0;
        Robust.Client.Graphics.Clyde.ClydeWebGL.Resolves = 0;
        Robust.Client.Graphics.Clyde.ClydeWebGL.UiCacheHits = 0;
        Robust.Client.Graphics.Clyde.ClydeWebGL.UiCacheRebuilds = 0;
        WebGlBridge.GlyphCalls = 0;
        WebGlBridge.GlyphRasterMisses = 0;
        WebGlBridge.GlyphCacheClears = 0;
        WebGlBridge.GlyphMissKeys.Clear();
    }
}
