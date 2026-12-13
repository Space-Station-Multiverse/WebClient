using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Robust.Client.Graphics;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Maths;

namespace SSMV.WebClient.Renderer;

/// <summary>
/// Browser (WASM) font manager.
///
/// The engine's UI needs real font faces/instances (ascent/descent/height/line-height and glyph
/// metrics). On WASM there is no FreeType (SharpFont), so we parse the font's own TTF metric tables
/// (head/hhea) directly in managed code — no native libs, works on the browser, and gives correct
/// layout numbers.
///
/// Visible glyphs are rasterized in the browser (canvas fillText) and returned as real WebGL
/// textures, so text is actually drawn (not just advanced).
/// </summary>
internal sealed class BrowserFontManager : IFontManagerInternal
{
    private uint _fontDpi = 96;

    public void ClearFontCache()
    {
    }

    public IFontFaceHandle Load(Stream stream, int index = 0)
    {
        // Caller owns the stream; copy the bytes (the engine's own path does the same).
        var buf = new byte[stream.Length];
        stream.ReadExactly(buf);
        return LoadBytes(buf);
    }

    public IFontFaceHandle Load(IFontMemoryHandle memory, int index = 0)
    {
        var len = checked((int)memory.GetDataSize());
        var buf = new byte[len];
        unsafe
        {
            Marshal.Copy((IntPtr)memory.GetData(), buf, 0, len);
        }

        return LoadBytes(buf);
    }

    public IFontFaceHandle LoadWithPostscriptName(IFontMemoryHandle memory, string postscriptName)
    {
        return Load(memory);
    }

    public IFontInstanceHandle MakeInstance(IFontFaceHandle handle, int size)
    {
        if (handle is not BrowserFontFace face)
            throw new ArgumentException("Not a browser font face.", nameof(handle));

        var instance = new BrowserFontInstance(face, size, _fontDpi);
        // Best-effort: register the TTF in the browser so canvas glyph rasterization can use it.
        _ = RegisterFaceAsync(face);
        return instance;
    }

    private async Task RegisterFaceAsync(BrowserFontFace face)
    {
        if (face.Registered)
            return;

        try
        {
            var ok = await WebGlBridge.RegisterFont(face.FaceName, face.Data);
            if (ok)
                face.Registered = true;
        }
        catch (Exception e)
        {
            System.Console.WriteLine($"[font] register {face.FaceName} failed: {e.Message}");
        }
    }

    public void SetFontDpi(uint fontDpi)
    {
        _fontDpi = fontDpi;
    }

    private static IFontFaceHandle LoadBytes(byte[] fontBytes)
    {
        var metrics = TtfMetrics.Parse(fontBytes);
        return new BrowserFontFace(fontBytes, metrics);
    }
}

internal sealed class BrowserFontFace : IFontFaceHandle
{
    // Monotonic id distinguishing each loaded face (Regular/Bold/Italic/Symbols variants are
    // separate faces). Used to keep the shared GL glyph-texture cache from mixing pixels between
    // different faces that rasterize the same codepoint at the same pixel size. 0 is reserved for
    // the generic "sans-serif" test face (ClydeWebGL.DrawTestText).
    private static int _nextFaceId;
    public int FaceId { get; } = ++_nextFaceId;

    public BrowserFontFace(byte[] data, TtfMetrics metrics)
    {
        Data = data;
        Metrics = metrics;
        FaceName = "ssmv-" + Convert.ToHexString(CryptographicHash(data)).ToLowerInvariant();
    }

    private static byte[] CryptographicHash(byte[] data)
    {
        // FNV-1a 32-bit hash of the font bytes -> stable face name per font file.
        unchecked
        {
            uint hash = 2166136261;
            for (var i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= 16777619;
            }

            var b = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, hash);
            return b;
        }
    }

    public byte[] Data { get; }
    public TtfMetrics Metrics { get; }
    public string FaceName { get; }
    public volatile bool Registered;
}

/// <summary>Minimum font-level metrics parsed from TTF tables (see TtfMetrics.Parse).</summary>
internal readonly struct TtfMetrics
{
    public readonly int UnitsPerEm;
    public readonly int Ascender;
    public readonly int Descender;
    public readonly int LineGap;

    public TtfMetrics(int unitsPerEm, int ascender, int descender, int lineGap)
    {
        UnitsPerEm = Math.Max(1, unitsPerEm);
        Ascender = ascender;
        Descender = descender;
        LineGap = lineGap;
    }

    /// <summary>Reads unitsPerEm (head) and ascender/descender/lineGap (hhea) from a TTF/OTF byte stream.</summary>
    public static TtfMetrics Parse(byte[] d)
    {
        var unitsPerEm = 2048;
        var ascender = 1638;
        var descender = -410;
        var lineGap = 0;

        try
        {
            if (d.Length >= 12)
            {
                var numTables = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(4, 2));
                for (var i = 0; i < numTables; i++)
                {
                    var rec = 12 + i * 16;
                    if (rec + 16 > d.Length)
                        break;

                    var tag = Encoding.ASCII.GetString(d, rec, 4);
                    var offset = checked((int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(rec + 8, 4)));

                    if (tag == "head" && offset + 20 <= d.Length)
                        unitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(offset + 18, 2));
                    else if (tag == "hhea" && offset + 10 <= d.Length)
                    {
                        ascender = BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(offset + 4, 2));
                        descender = BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(offset + 6, 2));
                        lineGap = BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(offset + 8, 2));
                    }
                }
            }
        }
        catch
        {
            // Fall back to defaults on any parse issue.
        }

        return new TtfMetrics(unitsPerEm, ascender, descender, lineGap);
    }
}

internal sealed class BrowserFontInstance : IFontInstanceHandle
{
    private readonly BrowserFontFace _face;
    private readonly int _size;
    private readonly uint _dpi;

    private sealed record CachedGlyph(Texture? Texture, int W, int H, int BearingX, int BearingY, int Advance);
    private readonly Dictionary<(int Px, int CodePoint), CachedGlyph> _glyphCache = new();

    // Mirrors the ClydeWebGL.MacGlyphTextures cap: bound the per-instance glyph raster cache so a
    // long UI session at many pixel sizes can't grow the managed heap without limit.
    private const int MaxCachedGlyphs = 1024;

    public BrowserFontInstance(BrowserFontFace face, int size, uint dpi)
    {
        _face = face;
        _size = size;
        _dpi = dpi;
    }

    // FreeType-style units->pixels: px = units * size * dpi / (72 * unitsPerEm).
    private int ToPx(int units, float scale)
    {
        return Math.Max(0, (int)MathF.Round(units * _size * scale * (_dpi / 72f) / _face.Metrics.UnitsPerEm));
    }

    public int GetAscent(float scale) => ToPx(_face.Metrics.Ascender, scale);

    public int GetDescent(float scale) => ToPx(-_face.Metrics.Descender, scale);

    public int GetHeight(float scale) => ToPx(_face.Metrics.Ascender - _face.Metrics.Descender, scale);

    public int GetLineHeight(float scale) => GetHeight(scale) + ToPx(_face.Metrics.LineGap, scale);

    private int RasterPx(float scale) => Math.Max(1, (int)MathF.Round(scale * _size));

    private CachedGlyph GetGlyph(Rune codePoint, float scale)
    {
        var rune = Rune.IsWhiteSpace(codePoint) ? new Rune(' ') : codePoint;
        var px = RasterPx(scale);
        var key = (px, rune.Value);
        if (_glyphCache.TryGetValue(key, out var cached))
        {
            // The GL-side glyph texture cache evicts under memory pressure; a surviving entry here
            // can then reference a DISPOSED texture. Drop it and rebuild (the process-wide raster
            // cache still has the pixels, so the rebuild is a cheap re-upload, not a re-rasterize).
            if (cached.Texture is not ClydeWebGL.WebTexture { Disposed: true })
                return cached;
            _glyphCache.Remove(key);
        }

        CachedGlyph result;
        try
        {
            if (_glyphCache.Count >= MaxCachedGlyphs)
                _glyphCache.Clear();

            var raster = WebGlBridge.RasterizeGlyphSync(_face.FaceName, rune.ToString(), px);
            if (raster is { Rgba: { Length: > 0 } } g && ClydeWebGL.Current != null)
            {
                var tex = ClydeWebGL.Current.GetOrCreateGlyphTexture(
                    (_face.FaceId, px, rune.Value), g.Width, g.Height, g.Rgba);
                result = new CachedGlyph(tex, g.Width, g.Height, g.BearingX, g.BearingY, g.Advance);
                // Cache only real rasters. A failed raster (font face not registered/loaded in the
                // browser yet) must NOT be cached: it would poison the cache with fallback metrics
                // for the lifetime of the instance. Return a transient placeholder instead; the
                // next frame retries and, once the face is ready, rasterizes with the real font.
                _glyphCache[key] = result;
            }
            else
            {
                result = new CachedGlyph(null, 0, 0, 0, 0, ToPx(_face.Metrics.UnitsPerEm / 2, scale));
            }
        }
        catch
        {
            result = new CachedGlyph(null, 0, 0, 0, 0, ToPx(_face.Metrics.UnitsPerEm / 2, scale));
        }

        return result;
    }

    public CharMetrics? GetCharMetrics(Rune codePoint, float scale)
    {
        var glyph = GetGlyph(codePoint, scale);
        return new CharMetrics(glyph.BearingX, glyph.BearingY, glyph.Advance, glyph.W, glyph.H);
    }

    public bool TryGetGlyph(
        Rune codePoint,
        float scale,
        float outlineThickness,
        out CharMetrics metrics,
        out Texture? texture,
        out OutlinedGlyph? outlinedGlyph)
    {
        var glyph = GetGlyph(codePoint, scale);
        metrics = new CharMetrics(glyph.BearingX, glyph.BearingY, glyph.Advance, glyph.W, glyph.H);
        texture = glyph.Texture;
        outlinedGlyph = null;
        return true;
    }

    public Texture? GetCharTexture(Rune codePoint, float scale)
    {
        return GetGlyph(codePoint, scale).Texture;
    }

    public OutlinedGlyph? GetOutlinedChar(Rune codePoint, float scale, float thickness)
    {
        return null;
    }
}
