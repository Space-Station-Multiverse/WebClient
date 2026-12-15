using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using SSMV.WebClient.Renderer;
using Content.Shared.SubFloor;
using Robust.Client.Audio;
using Robust.Client.GameObjects;
using Robust.Client.Map;
using Robust.Shared.IoC;
using Robust.Client.Input;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Color = Robust.Shared.Maths.Color;

namespace Robust.Client.Graphics.Clyde
{
    /// <summary>
    ///     Browser (WASM) rendering implementation of <see cref="IClydeInternal"/>.
    ///
    ///     Plan-B renderer: all rendering goes to a WebGL2 canvas in the browser via
    ///     <see cref="SSMV.WebClient.Renderer.WebGlBridge"/>. This is a minimal implementation;
    ///     most geometry/resource members are dummies so the engine headless boot and the
    ///     per-frame render entry (<see cref="Render"/>) work. The production port will grow this
    ///     into the full render-handle/lights/shader system (Phase 2b+ in the research doc).
    ///
    ///     The member skeleton mirrors <c>ClydeHeadless</c> so the interface surface is complete.
    /// </summary>
    internal sealed class ClydeWebGL : IClydeInternal
    {
        /// <summary>Keep the most recent instance so the frame driver can reach it.</summary>
        internal static ClydeWebGL? Current;

        /// <summary>Real WebGL texture registry (id -> texture).</summary>
        private readonly Dictionary<int, WebTexture> _textures = new();
        private int _nextTextureId = 1;
        private WebTexture? _whiteTexture;

        /// <summary>Lazily-created render handles for the UI pass.</summary>
        private WebRenderHandle? _renderHandle;
        private int _uiWarned;
        private UIBox2i? _scissor;

        // ---- UI compositing (opt-in ?uicache=1) ----
        // The immediate-mode engine UI redraws every control every frame (~30 ms "ui" slot in-game,
        // of which the world viewport is the bulk). With UI compositing on, the static HUD chrome is
        // baked once into an offscreen texture (JS ui-cache FBO) and re-blitted each frame while the
        // WORLD is rendered live separately, so frames where the UI did not change skip the engine's
        // whole control-tree draw. The cache is invalidated on input (hover/focus/values), on resize
        // (the JS cache FBO is dropped), and on a periodic forced refresh (animated HUD sprites
        // update at that reduced cadence — a documented tradeoff of this experiment).
        public static bool UiCompositeEnabled;
        public static int UiCacheRefreshPeriod = 6;   // frames between forced chrome re-bakes
        /// <summary>Set by FrameDriver when anything could have changed the UI (input, resize).</summary>
        public static bool UiCacheDirty;
        /// <summary>Per-window diagnostics: how many frames the chrome was served from the cache vs re-baked.</summary>
        public static int UiCacheHits;
        public static int UiCacheRebuilds;
        private bool _uiCacheCaptureMode;
        private Viewport? _mainClydeViewport;
        private int _uiCacheFramesSinceRefresh;

        // UI-compositing invalidation is driven by real UI change signals, NOT blanket input:
        //   * hierarchy/visibility changes (windows popping up, controls added/removed/re-parented/
        //     shown/hidden — e.g. an admin ahelp window) via Control.OnChildAdded/Removed/
        //     VisibilityChanged hooks installed on the UI roots (and propagated to new children)
        //   * a hover TRANSITION (Control entered/exited/selection changed) — narrow, so WASD
        //     movement (no hover change) does not force a re-bake
        //   * window resize (screen-sized cache)
        //   * a periodic forced refresh (for values/animations that change without any of the above)
        // This replaces the earlier coarse key/mouse invalidation that defeated the cache while the
        // player moved (holding WASD) and missed admin popups (no input involved).
        private static readonly System.Collections.Generic.HashSet<Robust.Client.UserInterface.Control> _uiCacheHooked = new();
        private static bool _uiCacheHooksInstalled;
        private static int _uiCacheHookSerial;
        private Robust.Client.UserInterface.Control? _uiCacheLastHover;

        private static void UiCacheOnUiChanged(Robust.Client.UserInterface.Control _)
        {
            UiCacheDirty = true;
        }

        private static void UiCacheOnChildAdded(Robust.Client.UserInterface.Control child)
        {
            UiCacheDirty = true;
            if (ClydeWebGL.Current is { } cur)
                cur.HookUiControlTree(child);
        }

        /// <summary>Recursively hooks a control subtree for hierarchy/visibility changes.</summary>
        private void HookUiControlTree(Robust.Client.UserInterface.Control root)
        {
            if (!UiCompositeEnabled || root == null)
                return;
            // Guard against re-subscription (controls are moved between parents) and unbounded
            // growth in long sessions (re-hook from scratch periodically).
            if (_uiCacheHooked.Add(root))
            {
                root.OnChildAdded += UiCacheOnChildAdded;
                root.OnChildRemoved += UiCacheOnUiChanged;
                root.OnVisibilityChanged += UiCacheOnUiChanged;
            }
            foreach (var child in root.Children)
                HookUiControlTree(child);
        }

        private void InstallUiCacheHooks(Robust.Client.UserInterface.IUserInterfaceManagerInternal ui)
        {
            if (_uiCacheHooksInstalled)
            {
                // Settlement: if the subscription set has grown past a sane bound (controls are never
                // unsubscribed on destruction), rebuild it to avoid a slow leak.
                if (++_uiCacheHookSerial >= 4096 && _uiCacheHooked.Count >= 2048)
                {
                    _uiCacheHookSerial = 0;
                    _uiCacheHooked.Clear();
                    _uiCacheHooksInstalled = false;
                }
                return;
            }

            // Clear any partial state from a previous install.
            _uiCacheHooked.Clear();
            if (ui.RootControl != null)
                HookUiControlTree(ui.RootControl);
            if (ui.StateRoot != null)
                HookUiControlTree(ui.StateRoot);
            if (ui.WindowRoot != null)
                HookUiControlTree(ui.WindowRoot);
            _uiCacheHooksInstalled = true;
        }

        // ---- World rendering (minimal port of the desktop grid/entity pass) ----
        // The game renders the world through its viewport (ScalingViewport.Draw -> Viewport.Render).
        // That hook emits grid tiles + entity sprites as WebGL commands in the world handle's
        // coordinate space; this transform projects world meters -> absolute screen pixels.
        private Matrix3x2 _worldToPixel = Matrix3x2.Identity;
        private bool _worldToPixelValid;

        /// <summary>Diagnostic: the world->screen-pixel matrix the last world pass actually rasterized
        /// with (the render side of the click-alignment equation).</summary>
        public Matrix3x2 DiagWorldToPixel => _worldToPixel;
        public bool DiagWorldToPixelValid => _worldToPixelValid;
        // Opt-in diagnostics used by the Chrome world-click regression test.
        internal static int WorldClickProbeEntity = -1;
        internal static float[]? WorldClickProbeQuad;
        internal static bool WorldClickLegacyProjection;
        private List<Entity<MapGridComponent>> _worldGrids = new();
        private bool _worldErrorLogged;

        /// <summary>Current accumulated UI/model transform (set by the screen drawing handle).</summary>
        private Matrix3x2 _uiTransform = Matrix3x2.Identity;

        // ---- UI-pass diagnostics (reset + logged by WebProf.LogIfDue) ----
        public static int UiTexQuads;
        public static int UiSolidRects;
        public static int UiTris;
        public static int Resolves;

        internal Matrix3x2 UiTransform => _uiTransform;
        internal UIBox2i? Scissor => _scissor;

        internal void SetUiTransform(in Matrix3x2 transform)
        {
            _uiTransform = transform;
        }

        /// <summary>When set, renders this diagnostic viewport instead of the UI (?worldtest=1).</summary>
        private Viewport? _worldTestViewport;

        /// <summary>Installs a synthetic viewport/eye used by the ?worldtest=1 diagnostic render mode.</summary>
        public void InstallWorldTest(IEye eye)
        {
            _worldTestViewport = new Viewport(_nextViewportId++, ScreenSize)
            {
                Eye = eye,
                RenderScale = Vector2.One,
            };
        }

        /// <summary>The world drawing handle, cast to the concrete web type (exposes the world->pixel projection).</summary>
        private WebDrawingHandleWorld WorldHandle =>
            (WebDrawingHandleWorld)_renderHandle!.DrawingHandleWorld;

        private SharedMapSystem? _worldMapSystem;
        private SharedTransformSystem? _worldTransformSystem;
        private SpriteSystem? _worldSpriteSystem;
        private IClydeTileDefinitionManager? _worldTileDef;
        private bool _worldTileDefWarned;

        public bool IsInitialized { get; private set; }
        public IClydeWindow MainWindow { get; }
        public Vector2i ScreenSize { get; private set; } = new(1280, 720);
        public IEnumerable<IClydeWindow> AllWindows => _windows;
        public Vector2 DefaultWindowScale => new(1, 1);
        public bool IsFocused => true;
        private readonly List<IClydeWindow> _windows = new();
        private int _nextWindowId = 2;
        private long _nextViewportId = 1;

        /// <summary>Scene clock, advanced by the frame driver.</summary>
        private double _frameTime;

        public ShaderInstance InstanceShader(ShaderSourceResource handle, bool? light = null, ShaderBlendMode? blend = null)
        {
            // Remember which prototype each instance came from: content draws with shader instances
            // as markers (e.g. the DamageOverlay's GradientCircleMask) and the drawing handles need
            // the shader NAME to emulate its behaviour in the browser renderer.
            _shaderNames.TryGetValue(handle.ClydeHandle.Value, out var name);
            return new WebShaderInstance(name ?? handle.ClydeHandle.Value.ToString());
        }

        /// <summary>Shader source path by ClydeHandle (see <see cref="LoadShader"/>).</summary>
        private readonly Dictionary<long, string> _shaderNames = new();

        public ClydeWebGL()
        {
            Current = this;

            var mainRt = new DummyRenderWindow(this);
            var window = new DummyWindow(mainRt) { Id = new WindowId(1) };

            _windows.Add(window);
            MainWindow = window;
        }

        public ScreenCoordinates MouseScreenPosition { get; set; }
        public IClydeDebugInfo DebugInfo { get; } = new DummyDebugInfo();
        public IClydeDebugStats DebugStats { get; } = new DummyDebugStats();

        // Real event backing: browser input is forwarded via FrameDriver.OnInput* into these.
        private readonly List<Action<TextEnteredEventArgs>> _textEntered = new();
        private readonly List<Action<TextEditingEventArgs>> _textEditing = new();
        private readonly List<Action<MouseMoveEventArgs>> _mouseMove = new();
        private readonly List<Action<MouseEnterLeaveEventArgs>> _mouseEnterLeave = new();
        private readonly List<Action<KeyEventArgs>> _keyUp = new();
        private readonly List<Action<KeyEventArgs>> _keyDown = new();
        private readonly List<Action<MouseWheelEventArgs>> _mouseWheel = new();
        private readonly List<Action<WindowRequestClosedEventArgs>> _closeWindow = new();
        private readonly List<Action<WindowDestroyedEventArgs>> _destroyWindow = new();

        public event Action<TextEnteredEventArgs>? TextEntered { add => _textEntered.Add(value); remove => _textEntered.Remove(value); }
        public event Action<TextEditingEventArgs>? TextEditing { add => _textEditing.Add(value); remove => _textEditing.Remove(value); }
        public event Action<MouseMoveEventArgs>? MouseMove { add => _mouseMove.Add(value); remove => _mouseMove.Remove(value); }
        public event Action<MouseEnterLeaveEventArgs>? MouseEnterLeave { add => _mouseEnterLeave.Add(value); remove => _mouseEnterLeave.Remove(value); }
        public event Action<KeyEventArgs>? KeyUp { add => _keyUp.Add(value); remove => _keyUp.Remove(value); }
        public event Action<KeyEventArgs>? KeyDown { add => _keyDown.Add(value); remove => _keyDown.Remove(value); }
        public event Action<MouseWheelEventArgs>? MouseWheel { add => _mouseWheel.Add(value); remove => _mouseWheel.Remove(value); }
        public event Action<WindowRequestClosedEventArgs>? CloseWindow { add => _closeWindow.Add(value); remove => _closeWindow.Remove(value); }
        public event Action<WindowDestroyedEventArgs>? DestroyWindow { add => _destroyWindow.Add(value); remove => _destroyWindow.Remove(value); }

        internal void RaiseKey(KeyEventArgs e, bool up) => (up ? _keyUp : _keyDown).ForEach(a => a?.Invoke(e));
        internal void RaiseMouseMove(MouseMoveEventArgs e) => _mouseMove.ForEach(a => a?.Invoke(e));
        internal void RaiseMouseWheel(MouseWheelEventArgs e) => _mouseWheel.ForEach(a => a?.Invoke(e));
        internal void RaiseTextEntered(TextEnteredEventArgs e) => _textEntered.ForEach(a => a?.Invoke(e));

        private WebTexture? _blackTexture;
        private WebTexture? _transparentTexture;

        public Texture GetStockTexture(ClydeStockTexture stockTexture)
        {
            return stockTexture switch
            {
                ClydeStockTexture.White => WhiteTexture,
                ClydeStockTexture.Black => _blackTexture ??= CreateSolidTexture("black", 0, 0, 0),
                ClydeStockTexture.Transparent => _transparentTexture ??= CreateSolidTexture("transparent", 0, 0, 0, 0),
                _ => WhiteTexture,
            };
        }

        internal Texture WhiteTexture => _whiteTexture ??= CreateSolidTexture("white", 255, 255, 255);

        private WebTexture CreateSolidTexture(string name, byte r, byte g, byte b, byte a = 255)
        {
            var tex = AllocateTexture(Vector2i.One, name);
            UploadAsync(tex.TextureId, 1, 1, new[] { r, g, b, a });
            return tex;
        }

        /// <summary>Maps an engine <see cref="Texture"/> to a real WebGL texture id.</summary>
        internal bool TryGetTextureId(Texture texture, out int id)
        {
            if (texture is WebTexture wt)
            {
                id = wt.TextureId;
                return true;
            }

            if (texture is AtlasTexture at)
                return TryGetTextureId(at.SourceTexture, out id);

            id = 0;
            return false;
        }

        /// <summary>Resolves a texture + optional sub-rect to a WebGL id and normalized UVs
        /// (AtlasTexture regions are mapped into their source atlas).</summary>
        /// <param name="worldSpace">True for the world pass (EmitWorldTexQuad uses V directly, y-up
        /// like desktop <c>NormalizedSubRegion</c>). False for the screen/UI pass (EmitScreenTexQuad
        /// applies its own <c>1-v</c> flip and its region math was already correct).</param>
        internal bool TryResolveTexture(Texture texture, UIBox2? subRegion, bool worldSpace, out int id, out float u0,
            out float v0, out float u1, out float v1)
        {
            Resolves++;
            u0 = v0 = u1 = v1 = 0f;
            id = 0;

            // Fast path: the overwhelmingly common case is a FULL-texture draw (subRegion == null) —
            // every entity sprite goes through DrawingHandleWorld.DrawTextureRect -> DrawTextureRectRegion
            // with no sub-region. This returns the same values as the general path below with none of
            // the per-quad division/multiply work (~600 calls/frame on the entity hot path).
            if (subRegion == null)
            {
                if (texture is AtlasTexture at0)
                {
                    if (!TryGetTextureId(at0, out id))
                        return false;
                    var n = at0.NormalizedSubRegion;
                    u0 = n.Left;
                    u1 = n.Right;
                    if (worldSpace)
                    {
                        v0 = n.Top;
                        v1 = n.Bottom;
                    }
                    else
                    {
                        var top = 1f - n.Top;
                        v0 = top;
                        v1 = top + n.Height;
                    }
                    return true;
                }

                if (!TryGetTextureId(texture, out id))
                    return false;
                u0 = 0f;
                u1 = 1f;
                if (worldSpace)
                {
                    // Textures are uploaded with UNPACK_FLIP_Y (image top at v=1). The desktop maps
                    // the world quad's top edge to the image top; atlas textures already do this via
                    // NormalizedSubRegion (n.Top = image top). A FULL texture must therefore sample
                    // v=1 at the quad top — the old 0..1 mapping put the image BOTTOM at the quad
                    // top, vertically flipping every plain (non-atlas) texture drawn through the
                    // world handle (e.g. the Harm/Scream action icons, parallax layers).
                    v0 = 1f;
                    v1 = 0f;
                }
                else
                {
                    v0 = 0f;
                    v1 = 1f;
                }
                return true;
            }

            UIBox2 sub = subRegion.Value;

            if (texture is AtlasTexture at)
            {
                if (!TryGetTextureId(at, out id))
                    return false;
                var n = at.NormalizedSubRegion;
                u0 = n.Left + (sub.Left / at.Width) * n.Width;
                u1 = n.Left + (sub.Right / at.Width) * n.Width;
                if (worldSpace)
                {
                    // V is y-up in atlas space (image top lands at v = n.Top, bottom at v = n.Bottom),
                    // whereas `sub` is a UIBox2 in the frame's own pixel space (y-down). The sub-region's
                    // top must therefore sample toward n.Top and its bottom toward n.Bottom = n.Top -
                    // n.Height. The previous code ADDED n.Height, which sampled a whole frame-row ABOVE
                    // the region — so each sprite showed the state packed above it (e.g. machine frame ->
                    // console) and multi-state walls/puddles sampled the wrong neighbour (no connecting).
                    v0 = n.Top - (sub.Top / at.Height) * n.Height;
                    v1 = n.Top - (sub.Bottom / at.Height) * n.Height;
                }
                else
                {
                    // Screen path: EmitScreenTexQuad applies its own 1-v conversion, expecting the
                    // values here to be in y-down texture space (0 = image top). `n` is y-up, so
                    // convert to y-down first (1 - n.Top is the image top in y-down space). The
                    // previous code added the sub-region offset to the y-up coordinate, pushing UI
                    // atlas sprites (inventory/status/top-menu icons) outside their region or onto a
                    // transparent strip, which made them render blank or vertically flipped.
                    var top = 1f - n.Top;
                    var height = n.Height;
                    v0 = top + (sub.Top / at.Height) * height;
                    v1 = top + (sub.Bottom / at.Height) * height;
                }
                return true;
            }

            if (!TryGetTextureId(texture, out id))
                return false;

            u0 = (float)sub.Left / texture.Width;
            u1 = (float)sub.Right / texture.Width;
            if (worldSpace)
            {
                // Same UNPACK_FLIP_Y convention as the full-texture path above: `sub` is y-down
                // (image top = sub.Top), GL v is y-up with image top at v=1.
                v0 = 1f - (float)sub.Top / texture.Height;
                v1 = 1f - (float)sub.Bottom / texture.Height;
            }
            else
            {
                v0 = (float)sub.Top / texture.Height;
                v1 = (float)sub.Bottom / texture.Height;
            }
            return true;
        }

        internal void SetScissor(UIBox2i? scissorBox)
        {
            if (scissorBox == _scissor)
                return;

            _scissor = scissorBox;
            // Any pending batched screen texture run must draw before the clip region changes
            // (scissor is a stream-state change; pending quads would otherwise be drawn clipped to
            // the NEW region). Flush it first.
            SSMV.WebClient.Renderer.WebGlBridge.FlushScreenBatch();
            if (scissorBox is { } s)
            {
                WebGlBridge.Cmd("scissor", s.Left, s.Top, s.Width, s.Height);
            }
            else
            {
                WebGlBridge.Cmd("noscissor");
            }
        }

        // ---- Command emission (screen space, top-left pixel origin, y-down) ----

        internal float Py(float y) => 1 - y / (float)ScreenSize.Y * 2f;
        internal float Px(float x) => x / (float)ScreenSize.X * 2f - 1f;

        internal void EmitScreenRect(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color color)
        {
            UiSolidRects++;
            // A solid quad must land in the stream between textured runs; flush any pending screen
            // texture batch first so it draws before this solid (order-preserving, see WebGlBridge
            // screen batching).
            SSMV.WebClient.Renderer.WebGlBridge.FlushScreenBatch();
            WebGlBridge.CmdRq(
                Px(a.X), Py(a.Y), Px(b.X), Py(b.Y), Px(c.X), Py(c.Y), Px(d.X), Py(d.Y),
                color.R, color.G, color.B, color.A);
        }

        internal void EmitScreenTexQuad(Vector2 a, Vector2 b, Vector2 c, Vector2 d, float u0, float v0, float u1, float v1,
            int texId, Color color)
        {
            // UI screen textures (glyphs, logos) keep the existing V convention which has been
            // verified upright. Batched into the current screen/UI texture run when the UI pass is
            // accumulating (see WebGlBridge CmdScreenTq); falls through to per-quad emit outside it.
            UiTexQuads++;
            WebGlBridge.CmdScreenTq(texId,
                Px(a.X), Py(a.Y), Px(b.X), Py(b.Y), Px(c.X), Py(c.Y), Px(d.X), Py(d.Y),
                u0, 1f - v0, u1, 1f - v0, u0, 1f - v1, u1, 1f - v1,
                color.R, color.G, color.B, color.A);
        }

        internal void EmitScreenTri(int texId, Vector2 a, Vector2 b, Vector2 c, Vector2 uvA, Vector2 uvB, Vector2 uvC, Color color)
        {
            UiTris++;
            WebGlBridge.CmdTq(texId,
                Px(a.X), Py(a.Y), Px(b.X), Py(b.Y), Px(c.X), Py(c.Y), Px(c.X), Py(c.Y),
                uvA.X, 1f - uvA.Y, uvB.X, 1f - uvB.Y, uvC.X, 1f - uvC.Y, uvC.X, 1f - uvC.Y,
                color.R, color.G, color.B, color.A);
        }

        internal void EmitScreenLine(Vector2 a, Vector2 b, Color color, float thickness)
        {
            var dir = b - a;
            var len = dir.Length();
            if (len < 1e-4f)
                return;
            var n = new Vector2(-dir.Y, dir.X) / len * thickness;
            EmitScreenRect(a + n, b + n, a - n, b - n, color);
        }

        // ---- World-space emission: caller projects world -> screen pixel coords first ----

        internal void EmitWorldRect(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color color)
        {
            // A solid quad must land in the stream between texture runs; flush any pending world
            // texture batch first so it draws before this solid (order-preserving, see WebGlBridge
            // batched world quads).
            SSMV.WebClient.Renderer.WebGlBridge.FlushWorldBatch();
            WebGlBridge.CmdRq(
                Px(a.X), Py(a.Y), Px(b.X), Py(b.Y), Px(c.X), Py(c.Y), Px(d.X), Py(d.Y),
                color.R, color.G, color.B, color.A);
        }

        internal void EmitWorldTexQuad(Vector2 a, Vector2 b, Vector2 c, Vector2 d, float u0, float v0, float u1, float v1,
            int texId, Color color)
        {
            // v passed directly (see EmitScreenTexQuad note — no 1-v flip). Batched into the
            // current world texture run when the world pass is accumulating (see WebGlBridge
            // CmdWorldTq); falls through to per-quad emit outside the world pass.
            WebGlBridge.CmdWorldTq(texId,
                Px(a.X), Py(a.Y), Px(b.X), Py(b.Y), Px(c.X), Py(c.Y), Px(d.X), Py(d.Y),
                u0, v0, u1, v0, u0, v1, u1, v1,
                color.R, color.G, color.B, color.A);
        }

        internal void EmitWorldLine(Vector2 a, Vector2 b, Color color)
        {
            EmitScreenLine(a, b, color, 1f);
        }

        internal void DrawSpritePost(
            Entity<SpriteComponent> entity,
            Angle eyeRotation,
            Angle worldRotation,
            Vector2 worldPosition,
            Direction? overrideDirection)
        {
            // Post-shader pass is not supported; the sprite itself is drawn by SpriteSystem through
            // DrawingHandleWorld.DrawEntity as a plain layer quad. This hook exists so post-shader
            // tags don't crash drawing.
        }

        public IEnumerable<(Clyde.ClydeTexture, Clyde.LoadedTexture)> GetLoadedTextures()
        {
            return Array.Empty<(Clyde.ClydeTexture, Clyde.LoadedTexture)>();
        }

        public IEnumerable<(Clyde.RenderTargetBase, Clyde.LoadedRenderTarget)> GetLoadedRenderTextures()
        {
            return Array.Empty<(Clyde.RenderTargetBase, Clyde.LoadedRenderTarget)>();
        }

        public ClydeDebugLayers DebugLayers { get; set; }

        public string GetKeyName(Keyboard.Key key) => string.Empty;

        public void Shutdown()
        {
            // Nada.
        }

        public uint? GetX11WindowId()
        {
            return null;
        }

        public void RegisterGridEcsEvents()
        {
            // Nada.
        }

        public void ShutdownGridEcsEvents()
        {
        }

        public void SetWindowTitle(string title)
        {
            // Nada (title is the browser tab title).
        }

        public void SetWindowMonitor(IClydeMonitor monitor)
        {
            // Nada.
        }

        public IClydeMonitor? GetWindowMonitor(IClydeWindow window)
        {
            return null;
        }

        public IClydeMonitor? GetMainWindowMonitor()
        {
            return null;
        }

        public void RequestWindowAttention()
        {
            // Nada.
        }

        public event Action<WindowResizedEventArgs>? OnWindowResized;

        /// <summary>Called when the browser canvas/window changes size. Keeps the engine's logical
        /// screen resolution in lockstep with the WebGL backing store instead of stretching a fixed
        /// 1280x720 image (which made square/resized windows squash the UI).</summary>
        internal void OnScreenResized(int width, int height)
        {
            if (width < 1 || height < 1)
                return;

            var size = new Vector2i(width, height);
            if (size == ScreenSize)
                return;

            var old = ScreenSize;
            ScreenSize = size;
            if (MainWindow is DummyWindow dw)
                dw.Size = size;

            WebGlBridge.SetScreenSize(width, height);
            OnWindowResized?.Invoke(new WindowResizedEventArgs(old, size, MainWindow));
        }

        public event Action<WindowFocusedEventArgs> OnWindowFocused
        {
            add { }
            remove { }
        }

        public event Action<WindowContentScaleEventArgs> OnWindowScaleChanged
        {
            add { }
            remove { }
        }

        /// <summary>Driven by the browser frame loop (and by engine loading steps during boot).</summary>
        public void Render()
        {
            if (!SSMV.WebClient.Renderer.WebGlBridge.IsReady)
                return;

            // While the synchronous engine boot is running, the engine's LoadingScreenManager
            // calls Render() once per loading section. Surface that as real load progress to the
            // browser (the desktop shows the same per-section bar). Fire-and-forget via the bridge
            // helper: the JS push runs on the free JS thread without blocking the boot. Frame
            // flushes don't happen until the game loop starts, so there is nothing to draw yet.
            if (!SSMV.WebClient.Probe.EngineBootProbe.BootComplete
                && SSMV.WebClient.Probe.EngineBootProbe.LoadingInProgress)
            {
                if (SSMV.WebClient.Probe.EngineBootProbe.TryGetLoadingProgress(
                        out var cur, out var total, out var name))
                {
                    var pct = total > 0 ? 0.50 + 0.46 * (cur / (double)total) : 0.50;
                    var label = string.IsNullOrEmpty(name) ? "Starting game engine…" : $"Loading: {name}";
                    SSMV.WebClient.Renderer.WebGlBridge.InvokeJsVoid("SSMVWebGL.setLoadProgress", pct * 100, label);
                    return;
                }
            }

            SSMV.WebClient.Renderer.WebGlBridge.BeginFrame();

            // Clear to a dark navy background.
            SSMV.WebClient.Renderer.WebGlBridge.Cmd("sc", 0.02f, 0.03f, 0.07f, 1f);
            SSMV.WebClient.Renderer.WebGlBridge.Cmd("cl");
            _scissor = null;

            if (_renderTest != null)
            {
                _renderTest(new WebRenderHandle(this));
                return;
            }

            // Synthetic world test (?worldtest=1): renders a browser-built grid + sprites through the
            // real world pass, so the grid/entity pipeline is verifiable without a networked game.
            if (_worldTestViewport is { } wtv)
            {
                // Hide the whole UI so the synthetic world is actually visible in the frame (the
                // login window would otherwise paint opaque black over the world and hide it).
                try
                {
                    var uiW = IoCManager.Resolve<Robust.Client.UserInterface.IUserInterfaceManagerInternal>();
                    foreach (var root in uiW.AllRoots)
                        root.Visible = false;
                }
                catch { }
                RenderViewportWorld(wtv);
                return;
            }

            // "Fast boot until in-game": while auto-connecting, skip the heavy UI render so the
            // slow GL path doesn't throttle the game loop (which must apply the full game state).
            // Once the client is InGame, render fully.
            if (FastBootUntilInGame && !IsInGameRunlevel())
            {
                return;
            }

            if (TryRenderUI())
            {
                return;
            }

            // No UI yet: keep the C#-driven test scene so the pipeline is provably alive.
            var t = (float)_frameTime;
            SSMV.WebClient.Renderer.WebGlBridge.Cmd("quad", 0f, 0f, 0.35f, t * 1.2f, 0.95f, 0.45f, 0.10f, 1f);
            SSMV.WebClient.Renderer.WebGlBridge.Cmd("quad", -0.58f, 0.55f, 0.16f, t * 0.35f, 0.0f, 0.92f, 1.0f, 1f);
            SSMV.WebClient.Renderer.WebGlBridge.Cmd("quad", 0.58f, -0.55f, 0.16f, -t * 0.45f, 0.95f, 0.0f, 0.80f, 1f);
            SSMV.WebClient.Renderer.WebGlBridge.Cmd("quad", -0.7f, -0.65f, 0.1f, 0f, 0.10f, 0.85f, 0.20f, 1f);
        }

        private Action<WebRenderHandle>? _renderTest;

        /// <summary>When true (set by ?autoconnect=1), skip the full UI render until the client is
        /// in-game, so the software-GL loop runs fast enough to apply the game state.</summary>
        internal bool FastBootUntilInGame;

        private bool IsInGameRunlevel()
        {
            try
            {
                var client = IoCManager.Resolve<Robust.Client.IBaseClient>();
                var rl = client.RunLevel;
                return rl == Robust.Client.ClientRunLevel.InGame ||
                       rl == Robust.Client.ClientRunLevel.SinglePlayerGame;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Direct-render test hook (used by ?rendertest): draws a synthetic scene through the
        /// real WebRenderHandle so the texture + glyph + rect pipeline can be verified headlessly
        /// without a full content boot.</summary>
        internal void InstallRenderTestScene()
        {
            // Solid-white source and atlas wrapper exercise the same color/projection path as RSI
            // sprites. The grid below stays deterministic after the WASM render code warms up.
            var colorTestTexture = CreateSolidTexture("color-test", 255, 255, 255);
            var colorTestAtlas = new AtlasTexture(colorTestTexture, UIBox2.FromDimensions(0, 0, 1, 1));
            var targetTestTexture = CreateRenderTarget(new Vector2i(512, 512),
                new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb));
            var targetExceptionTested = false;
            Texture? logo = null;
            try
            {
                using var img = new Image<Rgba32>(160, 160);
                for (var y = 0; y < img.Height; y++)
                {
                    for (var x = 0; x < img.Width; x++)
                    {
                        var dx = x - 80f;
                        var dy = y - 80f;
                        var r = MathF.Sqrt(dx * dx + dy * dy) / 80f;
                        img[x, y] = new Rgba32(
                            (byte)(220 * Math.Clamp(1 - r, 0, 1)),
                            (byte)(120 * Math.Clamp(r, 0, 1)),
                            (byte)(60 + 120 * Math.Clamp(1 - r, 0, 1)),
                            255);
                    }
                }

                logo = LoadTextureFromImage(img, "test-logo");
            }
            catch (Exception e)
            {
                System.Console.WriteLine($"[rendertest] logo texture failed: {e.Message}");
            }

            _renderTest = handle =>
            {
                var s = handle.DrawingHandleScreen;
                s.SetTransform(System.Numerics.Matrix3x2.Identity);

                // Solid rects.
                s.DrawRect(new UIBox2(40, 40, 300, 90), new Color(0.16f, 0.31f, 0.63f, 1f));
                s.DrawRect(new UIBox2(44, 44, 120, 58), new Color(0.12f, 0.86f, 0.55f, 1f));

                // The procedural textured quad.
                if (logo != null && TryGetTextureId(logo, out var logoId))
                {
                    EmitScreenTexQuad(
                        new System.Numerics.Vector2(400, 220),
                        new System.Numerics.Vector2(560, 220),
                        new System.Numerics.Vector2(400, 380),
                        new System.Numerics.Vector2(560, 380),
                        0, 0, 1, 1, logoId, Color.White);
                }

                // Browser color regression grid: normal / atlas / rotated / unshaded, repeated twice.
                // At row centres, shaded RGB is (32,32,48); unshaded RGB is (128,64,191).
                // Moving transforms make any projection-temporary/color alias observable.
                var world = (WebDrawingHandleWorld)handle.DrawingHandleWorld;
                WebGlBridge.Cmd("ambient", 0.5f, 0.5f, 0.5f);
                WebGlBridge.Cmd("lightbegin");
                for (var row = 0; row < 8; row++)
                {
                    for (var col = 0; col < 8; col++)
                    {
                        var shift = MathF.Sin((float)_frameTime) * 2f;
                        world.SetBaseTransform(Matrix3x2.CreateScale(1f, -1f) *
                            Matrix3x2.CreateTranslation(52 + col * 32 + shift, 150 + row * 32));
                        world.SetTransform(Matrix3x2.Identity);
                        var quad = Box2.FromDimensions(0, 0, 24, 24);
                        var unshaded = row % 4 == 3;
                        world.Modulate = unshaded ? Color.White : new Color(0.5f, 1f, 0.5f);
                        var tint = unshaded ? new Color(-1.5f, -1.25f, -1.75f, -2f) : new Color(0.5f, 0.25f, 0.75f);
                        if (row % 4 == 2)
                            world.DrawTextureRectRegion(colorTestTexture, new Box2Rotated(quad, Angle.FromDegrees(15), quad.Center), tint);
                        else
                            world.DrawTextureRectRegion(row % 4 == 1 ? colorTestAtlas : colorTestTexture, quad, tint);
                    }
                }
                WebGlBridge.Cmd("lightend");
                world.Modulate = Color.White;
                world.SetBaseTransform(Matrix3x2.Identity);
                world.SetTransform(Matrix3x2.Identity);

                // Simulate a camera-dependent grid stencil rebuild after floor drawing. The white
                // mask belongs to an offscreen target and must not cover the color grid. Exercise
                // all three target entry points, nesting, and state restoration.
                var targetCallbacks = 0;
                Action drawTargetMask = () =>
                {
                    targetCallbacks++;
                    world.SetTransform(Matrix3x2.CreateTranslation(0, MathF.Sin((float)_frameTime) * 2f));
                    world.DrawRectsUnmodulated(new[]
                    {
                        new WorldRect(Box2.FromDimensions(40, 100, 360, 320), Color.White),
                    });
                    world.Modulate = Color.Black;
                    world.UseShader(new DummyShaderInstance());
                    s.SetTransform(Matrix3x2.CreateTranslation(500, 500));
                    s.Modulate = Color.Red;
                    handle.SetScissor(UIBox2i.FromDimensions(0, 0, 1, 1));
                };
                handle.RenderInRenderTarget(targetTestTexture, drawTargetMask, Color.White);
                s.RenderInRenderTarget(targetTestTexture, drawTargetMask, Color.Transparent);
                world.RenderInRenderTarget(targetTestTexture, () =>
                {
                    drawTargetMask();
                    handle.RenderInRenderTarget(targetTestTexture, drawTargetMask, Color.Transparent);
                }, Color.Transparent);

                if (!targetExceptionTested)
                {
                    targetExceptionTested = true;
                    try
                    {
                        world.RenderInRenderTarget(targetTestTexture, () =>
                        {
                            drawTargetMask();
                            throw new InvalidOperationException("render-target-regression");
                        }, Color.White);
                    }
                    catch (InvalidOperationException e) when (e.Message == "render-target-regression")
                    {
                        // The target scope must discard the failed callback's draws and state too.
                    }
                    targetCallbacks--;
                }

                // These sentinel draws verify callbacks ran and restored screen/world transforms,
                // modulation and scissors. Centres: (350,140) -> (128,96,64), (374,140) -> (64,128,191).
                s.DrawTextureRectRegion(colorTestTexture, new UIBox2(340, 130, 360, 150),
                    modulate: targetCallbacks == 4 ? new Color(0.5f, 0.375f, 0.25f) : Color.Red);
                world.DrawTextureRectRegion(colorTestTexture, Box2.FromDimensions(364, 130, 20, 20),
                    new Color(0.25f, 0.5f, 0.75f));

                // Glyph string via the browser glyph rasterizer ("sans-serif" avoids font loading).
                DrawTestText("SSMV WEB CLIENT", 52, 470, 72, Color.White);
                DrawTestText("render pipeline: textures + glyphs", 52, 560, 28, new Color(0.55f, 0.78f, 1f, 1f));
            };
        }

        private void DrawTestText(string text, int x, int y, float px, Color color)
        {
            var cx = x;
            var key = (0, 0, 0);
            foreach (var ch in text)
            {
                var res = SSMV.WebClient.Renderer.WebGlBridge
                    .RasterizeGlyphSync("sans-serif", ch.ToString(), (int)Math.Max(1, px));
                if (res == null)
                    return;
                var (gw, gh, rgba) = (res.Value.Width, res.Value.Height, res.Value.Rgba);
                // Face id 0 = the generic "sans-serif" test face (real BrowserFontFaces start at 1).
                key = (0, (int)px, (int)ch);
                var tex = GetOrCreateGlyphTexture(key, gw, gh, rgba);
                EmitScreenTexQuad(
                    new System.Numerics.Vector2(cx, y),
                    new System.Numerics.Vector2(cx + gw, y),
                    new System.Numerics.Vector2(cx, y + gh),
                    new System.Numerics.Vector2(cx + gw, y + gh),
                    0, 0, 1, 1, tex.TextureId, color);
                cx += gw + 6;
            }
        }

        /// <summary>Attempts to render the engine's UserInterfaceManager (the actual game UI) via a
        /// WebRenderHandle. Returns true when it rendered; false when not yet available. After a few
        /// consecutive failures we give up for the session (avoids repeated layout exceptions).</summary>
        private bool _uiErrorLogged;

        private bool TryRenderUI()
        {
            // Only render the engine UI after the boot completed: during boot, the LoadingScreen
            // calls Render() *before* the UI manager initializes its windows, and creating a UI root
            // prematurely makes the engine's own _initializeCommon throw "Window already has a root".
            if (!SSMV.WebClient.Probe.EngineBootProbe.BootComplete)
                return false;

            if (_uiWarned > 3)
                return false;

            try
            {
                var ui = IoCManager.Resolve<Robust.Client.UserInterface.IUserInterfaceManagerInternal>();
                if (ui == null)
                    return false;

                // The real Clyde registers each window's UI root on creation; our ClydeWebGL never
                // did, so the UI manager's _windowsToRoot has no entry for the main window and
                // Render() throws KeyNotFoundException. Create it lazily (idempotent).
                if (ui is Robust.Client.UserInterface.UserInterfaceManager umRoot &&
                    umRoot.GetWindowRoot(MainWindow) == null)
                {
                    var freshRoot = umRoot.CreateWindowRoot(MainWindow);
                    // Reparent the engine's StateRoot/WindowRoot onto the freshly-created root so
                    // content (MainMenu etc.) actually renders (desktop attaches these in _initializeCommon).
                    if (umRoot.StateRoot.Parent != freshRoot)
                        freshRoot.AddChild(umRoot.StateRoot);
                    if (umRoot.WindowRoot.Parent != freshRoot)
                        freshRoot.AddChild(umRoot.WindowRoot);
                }

                _renderHandle ??= new WebRenderHandle(this);

                if (UiCompositeEnabled)
                {
                    // UI compositing path (opt-in experiment). Render the LIVE world first (under the
                    // cached chrome) — its cost is tracked by the world slot, NOT ui — then either
                    // re-bake the chrome into the cache / blit it (the only time ui.Render runs).
                    try
                    {
                        if (_mainClydeViewport is { } vp)
                            RenderViewportWorld(vp);

                        WebProf.Begin(WebProf.UiSlot);
                        try
                        {
                            // Invalidate on real UI change signals only (see field docs): hierarchy /
                            // visibility changes (popups, new windows — e.g. admin ahelps) and hover
                            // TRANSITIONS. WASD movement changes neither → the cache survives it.
                            InstallUiCacheHooks(ui);
                            var hover = ui.CurrentlyHovered;
                            if (hover != _uiCacheLastHover)
                            {
                                UiCacheDirty = true;
                                _uiCacheLastHover = hover;
                            }

                            var needsRefresh = UiCacheDirty ||
                                               _uiCacheFramesSinceRefresh >= UiCacheRefreshPeriod ||
                                               _mainClydeViewport == null;
                            if (needsRefresh)
                            {
                                // Drop any stale scissor state so the chrome build isn't clipped by a
                                // leftover world/overlay clip (the SetScissor shortcut compares to
                                // _scissor, so reset it to force a fresh emit on the first control).
                                _scissor = null;
                                WebGlBridge.CmdUiCacheBegin();
                                _uiCacheCaptureMode = true;
                                try
                                {
                                    ui.Render(_renderHandle); // chrome only (world suppressed)
                                }
                                finally
                                {
                                    _uiCacheCaptureMode = false;
                                }
                                WebGlBridge.CmdUiCacheEnd();
                                _uiCacheFramesSinceRefresh = 0;
                                UiCacheDirty = false;
                                UiCacheRebuilds++;
                            }
                            else
                            {
                                WebGlBridge.CmdUiCacheBlit(); // reuse the baked chrome
                                UiCacheHits++;
                            }
                            _uiCacheFramesSinceRefresh++;
                        }
                        finally
                        {
                            WebProf.End(WebProf.UiSlot);
                        }
                    }
                    catch (Exception e)
                    {
                        if (!_uiErrorLogged)
                        {
                            _uiErrorLogged = true;
                            System.Console.WriteLine($"[frame] UI compositing render error: {e}");
                        }
                    }
                    _uiWarned = -1000;
                    return true;
                }

                WebProf.Begin(WebProf.UiSlot);
                // Batch the screen/UI textured quads into GPU-instance runs (see WebGlBridge
                // CmdScreenTq). Pending runs are flushed at scissor changes, at the nested world
                // pass start, before solids, and at the end of the UI pass — so stream order and
                // scissor clipping are identical to the per-quad path.
                SSMV.WebClient.Renderer.WebGlBridge.BeginScreenBatch();
                try
                {
                    ui.Render(_renderHandle);
                }
                finally
                {
                    SSMV.WebClient.Renderer.WebGlBridge.EndScreenBatch();
                }
                WebProf.End(WebProf.UiSlot);
                _uiWarned = -1000;
                return true;
            }
            catch (Exception e)
            {
                if (!_uiErrorLogged)
                {
                    _uiErrorLogged = true;
                    string diag;
                    try
                    {
                        var umD = IoCManager.Resolve<Robust.Client.UserInterface.IUserInterfaceManagerInternal>();
                        diag = $"MainWindow.Id={MainWindow.Id} uiNull={umD == null}";
                        if (umD is Robust.Client.UserInterface.UserInterfaceManager umD2)
                            diag += $" rootExists={umD2.GetWindowRoot(MainWindow) != null} roots={umD2.AllRoots.Count()}";
                    }
                    catch (Exception e2)
                    {
                        diag = $"diag failed: {e2.GetType().Name}: {e2.Message}";
                    }
                    System.Console.WriteLine($"[frame] UI render error: {e} | {diag}");
                }
                _uiWarned++;
                return false;
            }
        }

        /// <summary>Called by the rAF frame driver before <see cref="Render"/>.</summary>
        public void AdvanceFrame(double dt)
        {
            _frameTime += Math.Max(0, Math.Min(dt, 0.1));
        }

        // ---- World pass (called from Viewport.Render during the UI pass) ----

        private Robust.Client.Graphics.IOverlayManagerInternal? _overlayMgr;
        private SharedMapSystem? _mapSys;
        private bool _overlayErrorLogged;

        // Per-object lighting approximation: when the web renderer has no working light FBO, we tint
        // each tile / sprite by the light value at its world position (ambient + point-light falloff).
        // Flat per-object (not per-pixel) but it restores the dark-room / lit-pool look instead of a
        // uniformly fully-lit world. When the FBO path is active (_fboLightActive) the shader does
        // per-pixel lighting, so LightAt returns white (the lightmap is applied in the fragment shader).
        private Color _ambientLight = Color.White;
        private readonly List<(Vector2 Pos, Color Rgb, float Radius, float Energy, float Curve, bool CastShadows, Texture? Mask, Angle MaskRotation)> _pointLights = new();

        // PointLightComponent.Mask is internal (engine implementation detail); the web renderer only
        // reads it to support light masks (cones, emergency lights, etc.), matching the desktop light
        // quad texture. Without this, masked lights (notably green EmergencyLight) flood a whole room.
        private static readonly FieldInfo? PointLightMaskField =
            typeof(PointLightComponent).GetField("Mask", BindingFlags.Instance | BindingFlags.NonPublic);

        private static Texture? GetLightMask(PointLightComponent light)
        {
            try
            {
                return PointLightMaskField?.GetValue(light) as Texture;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>True while this frame's world pass is being lit per-pixel via the light FBO
        /// (see RenderViewportWorld). Suppresses the per-object tint so the two don't stack.</summary>
        private bool _fboLightActive;
        private bool _lightModeLogged;

        // Cached tile layer (see DrawWorldGrids): the static tile geometry is uploaded to the GPU
        // once and re-drawn per frame; the per-tile enumeration is skipped while the camera is
        // stationary. Rebuilt when the camera view changes or after TileCacheRefreshFrames rendered
        // frames (so tile edits appear within that window — documented tradeoff).
        private const int TileCacheRefreshFrames = 60;
        private bool _cacheTiles;
        private readonly List<float> _tileCacheVerts = new();
        private Box2? _tileCacheBox;
        private Matrix3x2 _tileCacheMatrix;
        private int _tileCacheAtlasId = -1;
        private long _tileCacheFrame;
        private long _renderFrameNo;

        /// <summary>Runtime A/B switch for the static-tile GPU instance cache (?tilecache=1). OFF by
        /// default: the cached layer stores FBO-time (constant white) tile geometry, which renders a
        /// large white patch if it is ever drawn while the JS light FBO is unavailable, and its
        /// cached draw had scattered darker floor pixels in the real game (plus the 60-frame
        /// staleness for tile edits). The batched per-tile path (the default) renders pixel-identical
        /// to the original per-quad path. Enable for the stationary-camera perf win; the measured
        /// tradeoffs are documented in PERF.md.</summary>
        internal static bool TileCacheEnabled { get; set; } = false;

        // ---- tile cull diagnostics (GetTileCullDiag) ----
        // Records the last world pass's camera box + per-tile cull stats so edge-column culling
        // bugs can be diagnosed live from JS without a native debugger.
        internal static string TileCullDiag = "no-frame";

        private void RecordTileCullDiag(Viewport vp, IEye eye, Box2 worldAABB, bool usedControlMatrix)
        {
            TileCullDiag =
                $"screen={ScreenSize} vpSize={vp.Size} renderScale={vp.RenderScale} " +
                $"eyePos=({eye.Position.Position.X:F2},{eye.Position.Position.Y:F2}) " +
                $"eyeOffset=({eye.Offset.X:F2},{eye.Offset.Y:F2}) zoom=({eye.Zoom.X:F2},{eye.Zoom.Y:F2}) " +
                $"aabb=({worldAABB.Left:F2},{worldAABB.Bottom:F2})..({worldAABB.Right:F2},{worldAABB.Top:F2}) " +
                $"ctrlMatrix={usedControlMatrix} tilesEmitted={_diagTilesEmitted} tilesCulled={_diagTilesCulled} " +
                $"emittedTileX=[{_diagMinTileX:F1},{_diagMaxTileX:F1}] emittedPxX=[{_diagMinPxX:F0},{_diagMaxPxX:F0}]";
        }

        private int _diagTilesEmitted;
        private int _diagTilesCulled;
        private float _diagMinTileX = float.MaxValue;
        private float _diagMaxTileX = float.MinValue;
        private float _diagMinPxX = float.MaxValue;
        private float _diagMaxPxX = float.MinValue;
        private bool _diagUsedControlMatrix;

        /// <summary>Diagnostic: whether the last world pass used the viewport control's local-to-screen
        /// matrix (true) or the stretch-canvas fallback (false). Exposed for the click-scan diagnostics.</summary>
        public bool DiagUsedControlMatrix => _diagUsedControlMatrix;

        private void GatherLights(IEye eye, Vector2 aabbCenter, Vector2 aabbSize)
        {
            _pointLights.Clear();
            _ambientLight = Color.White;

            if (!eye.DrawLight)
                return; // FOV/lighting disabled for this eye -> render fully lit (like desktop).

            try
            {
                var entMan = IoCManager.Resolve<IEntityManager>();
                var mapId = eye.Position.MapId;
                // Desktop clears the light buffer to the map's ambient colour (usually black), not a
                // fixed floor. Use the same value so unlit rooms match the desktop.
                var mapSys = entMan.System<SharedMapSystem>();
                _ambientLight = GetClearColor(mapSys.GetMapOrInvalid(mapId));

                var xformSys = entMan.System<SharedTransformSystem>();
                var half = aabbSize * 0.5f + new Vector2(8f);
                // Only query the concrete client PointLightComponent — querying the abstract
                // SharedPointLightComponent base throws (Arg_NullReferenceException) on the client.
                var query = entMan.EntityQueryEnumerator<PointLightComponent, TransformComponent>();
                while (query.MoveNext(out var uid, out var light, out var xform))
                {
                    if (!light.Enabled || light.ContainerOccluded || xform.MapID != mapId)
                        continue;
                    var (pos, rot) = xformSys.GetWorldPositionRotation(uid);
                    pos += rot.RotateVec(light.Offset);
                    if (Math.Abs(pos.X - aabbCenter.X) > half.X + light.Radius ||
                        Math.Abs(pos.Y - aabbCenter.Y) > half.Y + light.Radius)
                        continue;
                    var mask = GetLightMask(light);
                    // If a light is supposed to have a mask but the mask texture isn't available in
                    // the browser renderer, skip that light rather than rendering it as an unmasked
                    // full circle (which would flood e.g. an emergency-light cone over the room).
                    if (light.LightMask != null &&
                        (mask == null || !TryGetTextureId(mask, out _)))
                        continue;
                    var maskRotation = mask != null
                        ? SharedPointLightSystem.GetMaskWorldRotation(light, rot) - eye.Rotation
                        : Angle.Zero;
                    _pointLights.Add((pos, light.Color, light.Radius, light.Energy,
                        Math.Clamp(light.CurveFactor, 0f, 1f), light.CastShadows, mask, maskRotation));
                }
            }
            catch (Exception e)
            {
                if (!_overlayErrorLogged)
                {
                    _overlayErrorLogged = true;
                    System.Console.WriteLine($"[light] gather failed: {e.GetType().Name}: {e.Message}");
                }
            }
        }

        /// <summary>Light colour at a world position: ambient + additive point lights with a
        /// quadratic falloff to their radius, clamped to [0,1]. Returns white when the per-pixel
        /// light FBO is active (the shader applies the lightmap instead).</summary>
        private Color LightAt(Vector2 p)
        {
            if (_fboLightActive)
                return Color.White;

            var r = _ambientLight.R;
            var g = _ambientLight.G;
            var b = _ambientLight.B;
            foreach (var (lp, lc, lr, energy, curve, _, _, _) in _pointLights)
            {
                var dx = p.X - lp.X;
                var dy = p.Y - lp.Y;
                // Mirrors Resources/Shaders/Internal/light_shared.swsl (with our fixed falloff of
                // 6.8 and the component's energy/curve factor) so the fallback tint approximates the
                // per-pixel lightmap instead of using a different curve.
                var d2 = dx * dx + dy * dy;
                var att = LightAttenuation(d2, lr, energy, 6.8f, curve);
                if (att <= 0f)
                    continue;
                r += lc.R * att;
                g += lc.G * att;
                b += lc.B * att;
            }

            return new Color(Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f), 1f);
        }

        private static float LightAttenuation(float distanceSquared, float range, float energy, float falloff,
            float curveFactor)
        {
            if (range <= 0f || energy <= 0f)
                return 0f;

            var sqrDist = distanceSquared + 1f;
            var s = Math.Clamp(MathF.Sqrt(sqrDist) / range, 0f, 1f);
            var s2 = s * s;
            var curve = s + (s2 - s) * Math.Clamp(curveFactor, 0f, 1f);
            var val = Math.Clamp((1f - s2) * (1f - s2) / (1f + falloff * curve), 0f, 1f);
            return val * energy;
        }

        /// <summary>
        /// Draws all <see cref="Robust.Client.Graphics.Overlay"/>s whose <c>Space</c> includes
        /// <paramref name="space"/> into the current world handle (mirrors
        /// <c>Clyde.HLR.RenderOverlays</c>). This is what makes the visible-gas ("bad air") purple
        /// haze, damage vignette, health bars, puddle and parallax overlays render at all — the web
        /// renderer otherwise bypasses the engine's HLR overlay pass entirely.
        /// </summary>
        private void DrawWorldOverlays(Viewport vp, IEye eye, Robust.Shared.Enums.OverlaySpace space)
        {
            try
            {
                _overlayMgr ??= IoCManager.Resolve<Robust.Client.Graphics.IOverlayManagerInternal>();
                if (_mapSys == null)
                    _mapSys = IoCManager.Resolve<IEntityManager>().System<SharedMapSystem>();
            }
            catch
            {
                return;
            }

            if (_overlayMgr == null || _mapSys == null || _renderHandle == null)
                return;

            var mapId = eye.Position.MapId;
            var mapUid = _mapSys.GetMapOrInvalid(mapId);
            var size = vp.Size;
            var aabb = CalcWorldAABB(vp, eye);
            var worldBounds = new Box2Rotated(aabb, -eye.Rotation, aabb.Center);
            var bounds = new UIBox2i(default, size);

            foreach (var overlay in _overlayMgr.AllOverlays)
            {
                if ((overlay.Space & space) == 0)
                    continue;

                try
                {
                    var args = new Robust.Client.Graphics.OverlayDrawArgs(space, null, vp, _renderHandle,
                        bounds, mapUid, mapId, aabb, worldBounds);
                    if (!overlay.BeforeDraw(args))
                        continue;

                    overlay.Draw(args);
                    WebProf.CountOverlays();
                }
                catch (Exception e)
                {
                    if (!_overlayErrorLogged)
                    {
                        _overlayErrorLogged = true;
                        System.Console.WriteLine($"[overlay] {overlay.GetType().Name}: {e.GetType().Name}: {e.Message}");
                    }
                }
                finally
                {
                    try
                    {
                        WorldHandle.SetTransform(Matrix3x2.Identity);
                        WorldHandle.UseShader(null);
                    }
                    catch
                    {
                        // ignore
                    }
                }
            }
        }

        /// <summary>
        /// Draws screen-space overlays (map text, admin names, popups, …). The desktop calls these
        /// from <c>ScalingViewport.Draw</c> via the viewport's <c>RenderScreenOverlaysBelow/Above</c>
        /// hooks; the web Viewport previously had those as no-ops, so every ScreenSpace overlay was
        /// silently missing (e.g. the names under gateway/portal markers).
        /// </summary>
        private void DrawScreenOverlays(Viewport vp, IRenderHandle handle, IViewportControl control,
            in UIBox2i bounds, Robust.Shared.Enums.OverlaySpace space)
        {
            if (space == Robust.Shared.Enums.OverlaySpace.ScreenSpaceBelowWorld)
                vp.RenderingControl = control;

            try
            {
                _overlayMgr ??= IoCManager.Resolve<Robust.Client.Graphics.IOverlayManagerInternal>();
                _mapSys ??= IoCManager.Resolve<IEntityManager>().System<SharedMapSystem>();
            }
            catch
            {
                return;
            }

            if (_overlayMgr == null || _mapSys == null)
                return;

            var eye = vp.Eye;
            var mapId = eye?.Position.MapId ?? MapId.Nullspace;
            var mapUid = _mapSys.GetMapOrInvalid(mapId);
            var aabb = eye != null ? CalcWorldAABB(vp, eye) : Box2.Empty;
            var worldBounds = new Box2Rotated(aabb, -(eye?.Rotation ?? Angle.Zero), aabb.Center);

            foreach (var overlay in _overlayMgr.AllOverlays)
            {
                if ((overlay.Space & space) == 0)
                    continue;

                try
                {
                    // Match desktop RenderOverlaysDirect: every screen overlay starts from identity
                    // and no shader, then we reset again afterwards so one overlay can't leak state
                    // into the next (or into the HUD drawn later).
                    handle.DrawingHandleScreen.SetTransform(Matrix3x2.Identity);
                    handle.DrawingHandleScreen.UseShader(null);

                    var args = new Robust.Client.Graphics.OverlayDrawArgs(space, control, vp, handle, bounds,
                        mapUid, mapId, aabb, worldBounds);
                    if (!overlay.BeforeDraw(args))
                        continue;

                    overlay.Draw(args);
                }
                catch (Exception e)
                {
                    if (!_overlayErrorLogged)
                    {
                        _overlayErrorLogged = true;
                        System.Console.WriteLine($"[overlay] {overlay.GetType().Name}: {e.GetType().Name}: {e.Message}");
                    }
                }
                finally
                {
                    try
                    {
                        handle.DrawingHandleScreen.SetTransform(Matrix3x2.Identity);
                        handle.DrawingHandleScreen.UseShader(null);
                    }
                    catch
                    {
                        // ignore
                    }
                }
            }
        }

        /// <summary>
        /// Draws an entity at a screen-space pixel position (the desktop's pseudo-world DrawEntity
        /// path). This is how SpriteView renders item icons, alerts (health/stamina), and other UI
        /// sprite controls; the previous implementation ignored position/scale and drew into stale
        /// world space, leaving those icons invisible.
        /// </summary>
        internal void DrawEntityScreen(EntityUid entity, Vector2 position, Vector2 scale, Angle? worldRot,
            Angle eyeRot, Direction? overrideDirection, SpriteComponent? sprite, TransformComponent? xform,
            SharedTransformSystem? xformSystem)
        {
            var entMan = IoCManager.Resolve<IEntityManager>();
            sprite ??= entMan.GetComponent<SpriteComponent>(entity);
            if (worldRot == null)
            {
                xformSystem ??= entMan.System<SharedTransformSystem>();
                xform ??= entMan.GetComponent<TransformComponent>(entity);
                worldRot = xformSystem.GetWorldRotation(xform);
            }

            // The UI transform positions the control on screen; its translation is folded into the
            // sprite position (matching Clyde.RenderHandle.DrawEntityRaw).
            var ui = _uiTransform;
            var pos = position + new Vector2(ui.M31, ui.M32);
            var uiScaleRot = new Matrix3x2(ui.M11, ui.M12, ui.M21, ui.M22, 0f, 0f);

            var ppm = EyeManager.PixelsPerMeter;
            var screen = Matrix3x2.CreateScale(scale.X * ppm, -scale.Y * ppm) *
                         Matrix3x2.CreateRotation((float)-eyeRot.Theta) *
                         Matrix3x2.CreateTranslation(pos);

            var handle = WorldHandle;
            var oldBase = handle.GetBaseTransform();
            var oldTransform = handle.GetTransform();
            var oldUnshaded = handle.Unshaded;
            try
            {
                handle.SetBaseTransform(uiScaleRot * screen);
                handle.SetTransform(Matrix3x2.Identity);
                entMan.System<SpriteSystem>().RenderSprite((entity, sprite), handle, eyeRot, worldRot.Value,
                    Vector2.Zero, overrideDirection);
            }
            finally
            {
                handle.Unshaded = oldUnshaded;
                handle.SetBaseTransform(oldBase);
                handle.SetTransform(oldTransform);
            }
        }

        /// <summary>
        /// Renders the game world (grid tiles + sprite entities) for the given viewport. The game
        /// calls this from its own viewport control draw (ScalingViewport.Draw -> Viewport.Render),
        /// at which point the UI render handle exists. Entities/tiles are emitted as WebGL commands
        /// in the active frame's binary batch, so they appear underneath the UI drawn afterwards.
        /// </summary>
        private void RenderViewportWorld(Viewport vp)
        {
            _renderFrameNo++;
            if (vp.Eye is not { } eye)
                return;

            if (eye.Position.MapId == MapId.Nullspace)
                return;

            if (_renderHandle == null)
                _renderHandle = new WebRenderHandle(this);

            // World -> absolute screen pixel transform. The game's viewport control maps the
            // viewport's own pixel space into the window with a uniform scale (and letterboxing /
            // vertical crop, depending on viewport.vertical_fit). We MUST use that same transform
            // here: the old code stretched the world non-uniformly to fill 1280x720, so mouse world
            // picking (which goes through the control's ScreenToMap) only lined up near the centre
            // of the screen — the "clicking an item is location dependent" bug.
            var worldToLocal = vp.GetWorldToLocalMatrix();
            var usedControlMatrix = false;
            try
            {
                // Keep the owning control on the viewport, including frames where the UI is cached
                // and no control Draw/RenderScreenOverlaysBelow call occurs. MainViewport can be
                // reassigned to the root container and does not necessarily own this world pass.
                var eyeManager = IoCManager.Resolve<IEyeManager>();
                var viewportControl = WorldClickLegacyProjection ? eyeManager.MainViewport :
                    vp.RenderingControl ?? eyeManager.MainViewport;
                if (viewportControl != null && (!WorldClickLegacyProjection || eyeManager.CurrentEye == eye))
                {
                    _worldToPixel = worldToLocal * viewportControl.GetLocalToScreenMatrix();
                    usedControlMatrix = true;
                }
                _diagUsedControlMatrix = usedControlMatrix;
            }
            catch
            {
                // No UI yet (boot / synthetic world test) — fall back to filling the canvas.
            }

            if (!usedControlMatrix)
            {
                var canvasScale = new Vector2(ScreenSize.X / (float)vp.Size.X,
                    ScreenSize.Y / (float)vp.Size.Y);
                _worldToPixel = worldToLocal * Matrix3x2.CreateScale(canvasScale.X, canvasScale.Y);
            }
            _worldToPixelValid = true;

            // The entity replay cache stores NDC quads that are only valid for this exact projection;
            // bump the version ONLY when the projection actually changed (camera movement, eye
            // rotation, viewport resize) — it is recomputed every frame even when static, so an
            // unconditional bump would invalidate the cache every frame and disable replay entirely.
            if (!SameMatrix(_lastWorldToPixel, _worldToPixel))
                _worldToPixelVersion++;
            _lastWorldToPixel = _worldToPixel;

            var litArmed = false;
            try
            {
                // Any UI texture quads emitted BEFORE this viewport rendered must draw BEFORE the
                // world (they sit behind the game view in the engine's control tree). Flush the
                // screen/UI batch at the very start of the world pass — before the light span is
                // armed — so those quads are emitted before the world's light commands and remain
                // unlit (as a pre-world HUD/menu layer, not the lit viewport world).
                SSMV.WebClient.Renderer.WebGlBridge.FlushScreenBatch();
                WorldHandle.SetBaseTransform(_worldToPixel);
                WorldHandle.SetTransform(Matrix3x2.Identity);
                WebProf.Begin(WebProf.WorldSlot);
                var lightAabb = CalcWorldAABB(vp, eye);
                GatherLights(eye, lightAabb.Center, lightAabb.Size);

                // Per-pixel lighting: when the browser has a working light FBO, describe the scene's
                // light for the JS light pass (ambient clear + additive point-light pools in screen
                // space) and bracket the whole world pass so every world draw is multiplied by the
                // lightmap in the fragment shader. The UI pass that follows is outside the span and
                // stays unlit, matching the desktop's viewport-RT lighting model (minus occluders).
                var lightingSupported = SSMV.WebClient.Renderer.WebGlBridge.LightingSupported;
                _fboLightActive = eye.DrawLight && lightingSupported;
                var fovActive = eye.DrawFov && lightingSupported;
                if (eye.DrawLight && !_lightModeLogged)
                {
                    _lightModeLogged = true;
                    System.Console.WriteLine($"[light] mode={(_fboLightActive ? "fbo" : "per-object-fallback")} " +
                        $"LightingSupported={lightingSupported} lights={_pointLights.Count} " +
                        $"ambient=({_ambientLight.R:F2},{_ambientLight.G:F2},{_ambientLight.B:F2})");
                }
                if (_fboLightActive || fovActive)
                {
                    WebProf.Begin(WebProf.LightEmitSlot);
                    var ppmPx = MathF.Max(1f, MathF.Abs(_worldToPixel.M11));
                    if (_fboLightActive)
                        WebGlBridge.Cmd("ambient", _ambientLight.R, _ambientLight.G, _ambientLight.B);

                    // Occluder polygons (world -> screen NDC) for the JS light/FOV shadow pass. Sent
                    // once per world span so shadows are built from the same geometry.
                    EmitOccluders(vp, eye);

                    if (_fboLightActive)
                    {
                        foreach (var (lp, lc, lr, energy, curve, castsShadows, mask, maskRotation) in _pointLights)
                        {
                            var ndc = WorldToNdc(lp);
                            var radiusNdcX = MathF.Max(1f, lr * ppmPx) / (ScreenSize.X / 2f);
                            var radiusNdcY = MathF.Max(1f, lr * ppmPx) / (ScreenSize.Y / 2f);
                            // A light whose centre is off-screen can still reach into view; only
                            // cull when its whole radius is outside the screen. Culling by centre
                            // alone made zoomed-in views lose nearby/large lights and go dark.
                            if (ndc.X < -1f - radiusNdcX || ndc.X > 1f + radiusNdcX ||
                                ndc.Y < -1f - radiusNdcY || ndc.Y > 1f + radiusNdcY)
                                continue;
                            var maskId = 0f;
                            var hasMask = 0f;
                            if (mask != null && TryGetTextureId(mask, out var mid))
                            {
                                maskId = mid;
                                hasMask = 1f;
                            }

                            WebGlBridge.Cmd("light", ndc.X, ndc.Y, MathF.Max(1f, lr * ppmPx), lr,
                                lc.R * energy, lc.G * energy, lc.B * energy,
                                6.8f, curve, castsShadows ? 1f : 0f,
                                maskId, (float)maskRotation.Theta, hasMask);
                        }

                        WebGlBridge.Cmd("lightbegin");
                        litArmed = true;
                    }

                    WebProf.End(WebProf.LightEmitSlot);
                }

                // Batch the dynamic world-pass geometry (overlays, grid tiles, entity sprites) into
                // contiguous same-texture runs instead of per-quad commands (see WebGlBridge
                // CmdWorldTq). The JS flushes the tex run at "lightend" (while litActive is true) and
                // at the FOV boundary, so the stream position of every run matches the equivalent
                // per-quad command and lighting/draw order are unchanged.
                SSMV.WebClient.Renderer.WebGlBridge.BeginWorldBatch();

                WebProf.Begin(WebProf.OverlaysSlot);
                DrawWorldOverlays(vp, eye, Robust.Shared.Enums.OverlaySpace.WorldSpaceBelowWorld);
                WebProf.End(WebProf.OverlaysSlot);
                WebProf.Begin(WebProf.GridsSlot);
                DrawWorldGrids(vp, eye);
                WebProf.End(WebProf.GridsSlot);
                WebProf.Begin(WebProf.OverlaysSlot);
                DrawWorldOverlays(vp, eye, Robust.Shared.Enums.OverlaySpace.WorldSpaceBelowEntities);
                WebProf.End(WebProf.OverlaysSlot);
                WebProf.Begin(WebProf.EntitiesSlot);
                DrawWorldEntities(vp, eye);
                WebProf.End(WebProf.EntitiesSlot);
                WebProf.Begin(WebProf.OverlaysSlot);
                DrawWorldOverlays(vp, eye, Robust.Shared.Enums.OverlaySpace.WorldSpaceEntities);
                DrawWorldOverlays(vp, eye, Robust.Shared.Enums.OverlaySpace.WorldSpaceBelowFOV);

                // Close the lit span before the FOV overlay: the overlay is a plain framebuffer
                // operation and must not run while the world light span is armed (doing so left
                // later textured UI styleboxes sampling the stale lightmap -> green tree rows).
                // Flush the accumulated lit world geometry first so the JS "lightend" flushBatch
                // draws it while the lightmap is still armed.
                SSMV.WebClient.Renderer.WebGlBridge.FlushWorldBatch();
                if (litArmed)
                {
                    WebGlBridge.Cmd("lightend");
                    litArmed = false;
                }

                // Desktop applies its FOV buffer after WorldSpaceBelowFOV and before the WorldSpace
                // overlays, so e.g. the damage vignette stays visible above the mask.
                if (fovActive)
                {
                    var eyeNdc = WorldToNdc(eye.Position.Position + eye.Offset);
                    SSMV.WebClient.Renderer.WebGlBridge.FlushWorldBatch();
                    WebGlBridge.CmdFov(eyeNdc.X, eyeNdc.Y);
                }

                DrawWorldOverlays(vp, eye, Robust.Shared.Enums.OverlaySpace.WorldSpace);
                WebProf.End(WebProf.OverlaysSlot);
            }
            catch (Exception e)
            {
                if (!_worldErrorLogged)
                {
                    _worldErrorLogged = true;
                    System.Console.WriteLine($"[world] render error: {e}");
                }
            }
            finally
            {
                // Never let a thrown world pass leave the JS renderer in the lit span: everything
                // drawn afterwards (the whole HUD/window UI) would then be multiplied by a stale
                // lightmap, tinting windows (green/etc.) and washing out icons.
                if (litArmed)
                {
                    try { WebGlBridge.Cmd("lightend"); } catch { }
                }
                // Flush + deactivate the world quad batch so the UI pass (which emits its own
                // per-quad commands) is never absorbed into a stale texture run.
                try { SSMV.WebClient.Renderer.WebGlBridge.EndWorldBatch(); } catch { }
                WebProf.End(WebProf.WorldSlot);
                _fboLightActive = false;
                WorldHandle.SetBaseTransform(Matrix3x2.Identity);
                WorldHandle.SetTransform(Matrix3x2.Identity);
            }
        }

        /// <summary>Projects a world-space position to absolute NDC for the JS light pass (mirrors
        /// the Px/Py used for geometry).</summary>
        private System.Numerics.Vector2 WorldToNdc(System.Numerics.Vector2 world)
        {
            var p = System.Numerics.Vector2.Transform(world, _worldToPixel);
            return new System.Numerics.Vector2(Px(p.X), Py(p.Y));
        }

        private readonly List<float> _occluderPayload = new();

        /// <summary>
        /// Gathers the view's light-occluder convex polygons (<see cref="OccluderComponent"/>) and emits
        /// them to the JS light pass as screen-NDC vertex lists. The JS extrudes their silhouette edges
        /// into a stencil mask per shadow-casting light so walls block light (the desktop's shadow
        /// behaviour, implemented here as 2D stencil shadow volumes instead of depth maps).
        /// Payload layout: [polyCount, then per poly: vertexCount, sharedEdgeMask,
        /// then vertexCount * (x,y)]. The mask bit i marks edge (i -> i+1) as shared with another
        /// occluder; the JS shadow builder skips those internal edges so adjacent wall tiles are
        /// treated as one occluder instead of each casting a seam onto its neighbour (FOV parity).
        /// </summary>
        private const float OccluderEdgeTolerance = 0.001f;

        private void EmitOccluders(Viewport vp, IEye eye)
        {
            _occluderPayload.Clear();
            var entMan = IoCManager.Resolve<IEntityManager>();
            var xformSys = entMan.System<SharedTransformSystem>();
            var mapId = eye.Position.MapId;
            var camAabb = CalcWorldAABB(vp, eye).Enlarged(1);

            // Gather first so shared edges can be detected geometrically as well as via the engine's
            // cached OccludingEdges mask. The latter can lag a frame behind on the web client; the
            // geometric pass makes the FOV/light union robust when walls move or are spawned.
            var polygons = new List<(System.Numerics.Vector2[] Verts, int Mask)>();
            try
            {
                var query = entMan.EntityQueryEnumerator<OccluderComponent, TransformComponent>();
                while (query.MoveNext(out var uid, out var occ, out var xform))
                {
                    if (polygons.Count >= 4096)
                        break; // hard cap: pathological scenes shouldn't blow the command buffer
                    if (!occ.Enabled || xform.MapID != mapId)
                        continue;
                    var poly = occ.Polygon;
                    if (poly.Length < 3)
                        continue;

                    var wm = xformSys.GetWorldMatrix(uid);
                    var world = new System.Numerics.Vector2[poly.Length];

                    // Use the same clockwise-normalized ordering as the engine's occluder edge cache
                    // (ClientOccluderSystem.BuildOccluderEdges) so OccludingEdges bit i refers to the
                    // edge between world[i] and world[i+1].
                    var clockwise = SignedArea(poly) < 0f;
                    var minX = float.MaxValue;
                    var minY = float.MaxValue;
                    var maxX = float.MinValue;
                    var maxY = float.MinValue;
                    for (var i = 0; i < poly.Length; i++)
                    {
                        var sourceIndex = clockwise ? i : poly.Length - 1 - i;
                        var wp = System.Numerics.Vector2.Transform(poly[sourceIndex], wm);
                        world[i] = wp;
                        if (wp.X < minX) minX = wp.X;
                        if (wp.X > maxX) maxX = wp.X;
                        if (wp.Y < minY) minY = wp.Y;
                        if (wp.Y > maxY) maxY = wp.Y;
                    }

                    if (maxX < camAabb.Left || minX > camAabb.Right || maxY < camAabb.Bottom || minY > camAabb.Top)
                        continue; // off-screen occluder

                    polygons.Add((world, occ.OccludingEdges));
                }
            }
            catch (Exception e)
            {
                if (!_overlayErrorLogged)
                {
                    _overlayErrorLogged = true;
                    System.Console.WriteLine($"[light] occluder gather failed: {e.GetType().Name}: {e.Message}");
                }
            }

            // Count world-space edges. Any edge appearing in more than one occluder is internal to
            // the union of adjacent wall tiles and must not be extruded into a shadow.
            var edgeCounts = new Dictionary<(long, long, long, long), int>(polygons.Count * 4);
            foreach (var (verts, _) in polygons)
            {
                for (var i = 0; i < verts.Length; i++)
                {
                    var key = OccluderEdgeKey(verts[i], verts[(i + 1) % verts.Length]);
                    edgeCounts.TryGetValue(key, out var count);
                    edgeCounts[key] = count + 1;
                }
            }

            _occluderPayload.Add(polygons.Count);
            foreach (var (verts, cachedMask) in polygons)
            {
                var mask = cachedMask;
                for (var i = 0; i < verts.Length && i < 31; i++)
                {
                    if (edgeCounts[OccluderEdgeKey(verts[i], verts[(i + 1) % verts.Length])] > 1)
                        mask |= 1 << i;
                }

                _occluderPayload.Add(verts.Length);
                _occluderPayload.Add(mask);
                for (var i = 0; i < verts.Length; i++)
                {
                    var ndc = WorldToNdc(verts[i]);
                    _occluderPayload.Add(ndc.X);
                    _occluderPayload.Add(ndc.Y);
                }
            }

            WebGlBridge.CmdOccluders(_occluderPayload);
        }

        private static (long, long, long, long) OccluderEdgeKey(
            System.Numerics.Vector2 a, System.Numerics.Vector2 b)
        {
            var ax = Quantize(a.X);
            var ay = Quantize(a.Y);
            var bx = Quantize(b.X);
            var by = Quantize(b.Y);
            if (ax > bx || ax == bx && ay > by)
                return (bx, by, ax, ay);
            return (ax, ay, bx, by);
        }

        private static long Quantize(float value)
            => (long)MathF.Round(value / OccluderEdgeTolerance);

        private static float SignedArea(ReadOnlySpan<System.Numerics.Vector2> polygon)
        {
            var area = 0f;
            for (var i = 0; i < polygon.Length; i++)
            {
                var a = polygon[i];
                var b = polygon[(i + 1) % polygon.Length];
                area += a.X * b.Y - b.X * a.Y;
            }

            return area * 0.5f;
        }

        /// <summary>World-space AABB visible through the given viewport (desktop GetAABB).</summary>
        private static Box2 CalcViewportWorldAABB(Viewport vp, IEye eye)
        {
            return Box2.CenteredAround(eye.Position.Position + eye.Offset,
                (Vector2)vp.Size / vp.RenderScale / (float)EyeManager.PixelsPerMeter * eye.Zoom);
        }

        /// <summary>World-space AABB covering everything the canvas can currently show. The engine
        /// viewport's own box (<see cref="CalcViewportWorldAABB"/>) only covers the viewport's
        /// render-target area, but the web world pass projects world coordinates through the
        /// viewport control's letterbox/scale matrix straight onto the window canvas, so the canvas
        /// can show MORE world than the viewport box when the control scales the viewport down or
        /// letterboxes it (e.g. the 1080p 2x NN snap renders at 64 px/m across a 1920 px canvas —
        /// ~30 m visible vs the 21 m viewport box). Culling against the viewport box alone left the
        /// outer tile columns unrendered at the left/right screen edges (they popped in and out as
        /// the player moved). Union the viewport box with the canvas corners inverse-projected
        /// through the live world→pixel matrix; the union stays conservative for eye rotation
        /// (a rotated canvas rect maps to a larger AABB).</summary>
        private Box2 CalcWorldAABB(Viewport vp, IEye eye)
        {
            var aabb = CalcViewportWorldAABB(vp, eye);
            if (_worldToPixelValid && Matrix3x2.Invert(_worldToPixel, out var pixelToWorld))
            {
                foreach (var corner in new[]
                         {
                             new Vector2(0, 0),
                             new Vector2(ScreenSize.X, 0),
                             new Vector2(0, ScreenSize.Y),
                             new Vector2(ScreenSize.X, ScreenSize.Y),
                         })
                {
                    aabb = aabb.Union(new Box2(Vector2.Transform(corner, pixelToWorld),
                        Vector2.Transform(corner, pixelToWorld)));
                }
            }

            return aabb;
        }

        private void DrawWorldGrids(Viewport vp, IEye eye)
        {
            var mapId = eye.Position.MapId;
            if (mapId == MapId.Nullspace)
                return;

            var entMan = IoCManager.Resolve<IEntityManager>();
            _worldMapSystem ??= entMan.System<SharedMapSystem>();
            _worldTransformSystem ??= entMan.System<SharedTransformSystem>();

            if (!_worldMapSystem.MapExists(mapId))
                return;

            if (_worldTileDef == null)
            {
                try
                {
                    _worldTileDef = IoCManager.Resolve<IClydeTileDefinitionManager>();
                }
                catch
                {
                    if (!_worldTileDefWarned)
                    {
                        _worldTileDefWarned = true;
                        System.Console.WriteLine("[world] no IClydeTileDefinitionManager available; grid pass disabled");
                    }
                }
            }

            if (_worldTileDef == null)
                return;

            var atlas = _worldTileDef.TileTextureAtlas;
            if (atlas is null || atlas == Robust.Client.Graphics.Texture.Transparent ||
                !TryGetTextureId(atlas, out var atlasId))
                return;

            var worldAABB = CalcWorldAABB(vp, eye).Enlarged(1);

            _diagTilesEmitted = 0;
            _diagTilesCulled = 0;
            _diagMinTileX = float.MaxValue;
            _diagMaxTileX = float.MinValue;
            _diagMinPxX = float.MaxValue;
            _diagMaxPxX = float.MinValue;
            RecordTileCullDiag(vp, eye, worldAABB, _diagUsedControlMatrix);

            // Cached tile layer (only on the FBO-lighting path where tile colours are constant):
            // when the camera hasn't moved and the refresh interval hasn't elapsed, skip the whole
            // per-tile enumeration and just re-draw the geometry already uploaded to the GPU. This
            // removes the per-tile C# cost + the per-frame tile command stream for the static world.
            // Invalidation is strict and conservative:
            //   * _fboLightActive must hold (tile colours are then constant white; if lighting mode
            //     flips to the per-object-tint fallback, canCache goes false so tiles are re-emitted
            //     per-frame with the real tint — no stale geometry can survive a mode change).
            //   * SameBox (world AABB) catches camera translation (+ the Enlarged(1) margin absorbs
            //     sub-tile drift), SameMatrix catches rotation/viewport/screen changes (the NDC
            //     geometry is only valid for the exact projection that produced it).
            //   * the tile-texture atlas id must be unchanged (a regenerated atlas invalidates UVs).
            // Tile edits appear on the periodic refresh (see TileCacheRefreshFrames) — the
            // documented staleness tradeoff (BUGS.md).
            var canCache = _fboLightActive && TileCacheEnabled;
            if (canCache && _tileCacheBox is { } cachedBox &&
                _renderFrameNo - _tileCacheFrame < TileCacheRefreshFrames &&
                SameBox(cachedBox, worldAABB) &&
                SameMatrix(_tileCacheMatrix, _worldToPixel) &&
                _tileCacheAtlasId == atlasId)
            {
                SSMV.WebClient.Renderer.WebGlBridge.CmdTileDraw();
                return;
            }

            _cacheTiles = canCache;
            if (_cacheTiles)
                _tileCacheVerts.Clear();

            _worldGrids.Clear();
            _worldMapSystem.FindGridsIntersecting(mapId, worldAABB, ref _worldGrids);

            // Fast-fail on the neighbor/edge pass: most grids (station interiors, floors) define no
            // edge sprites, so the 8-neighbor lookups per tile would be pure waste. Only run when at
            // least one tile definition in the game has edge sprites (snow/dirt/asteroid etc.).
            if (!_anyTileEdgesKnown)
            {
                _anyTileEdges = false;
                for (var i = 0; i < _worldTileDef.Count; i++)
                {
                    if (_worldTileDef.TryGetDefinition(i, out var td) && td.EdgeSprites.Count > 0)
                    {
                        _anyTileEdges = true;
                        break;
                    }
                }
                _anyTileEdgesKnown = true;
            }

            foreach (var grid in _worldGrids)
            {
                var gridMatrix = _worldTransformSystem.GetWorldMatrix(grid.Owner);

                var chunkEnumerator = _worldMapSystem.GetMapChunks(grid.Owner, grid.Comp, worldAABB);
                while (chunkEnumerator.MoveNext(out var chunk))
                {
                    if (chunk.FilledTiles == 0)
                        continue;

                    var cs = chunk.ChunkSize;
                    var origin = chunk.Indices * cs;
                    for (var x = 0; x < cs; x++)
                    {
                        for (var y = 0; y < cs; y++)
                        {
                            var tile = chunk.GetTile((ushort)x, (ushort)y);
                            if (tile.IsEmpty)
                                continue;

                            var regions = _worldTileDef.TileAtlasRegion(tile);
                            Box2 region;
                            if (regions == null || regions.Length == 0)
                                region = _worldTileDef.ErrorTileRegion;
                            else
                                region = regions[tile.Variant % regions.Length];

                            DrawWorldTile(gridMatrix, origin.X + x, origin.Y + y, region, atlasId, worldAABB);

                            // Tile-edge (neighbor-aware) pass: when an adjacent tile has a higher
                            // edge-sprite priority, its edge sprite is drawn over this tile so e.g.
                            // snow/dirt/asteroid rims blend across tile boundaries (mirrors the
                            // desktop Clyde.GridRendering._updateChunkEdges).
                            if (_anyTileEdges)
                                DrawWorldTileEdges(grid.Comp, origin.X + x, origin.Y + y, tile, gridMatrix, atlasId, worldAABB);
                        }
                    }
                }
            }

            RecordTileCullDiag(vp, eye, worldAABB, _diagUsedControlMatrix);

            if (_cacheTiles)
            {
                SSMV.WebClient.Renderer.WebGlBridge.CmdTileUpload(atlasId, _tileCacheVerts);
                _tileCacheBox = worldAABB;
                _tileCacheMatrix = _worldToPixel;
                _tileCacheAtlasId = atlasId;
                _tileCacheFrame = _renderFrameNo;
                _cacheTiles = false;
            }
        }

        private static bool SameBox(Box2 a, Box2 b)
        {
            const float eps = 0.002f;
            return MathF.Abs(a.Left - b.Left) < eps && MathF.Abs(a.Right - b.Right) < eps &&
                   MathF.Abs(a.Bottom - b.Bottom) < eps && MathF.Abs(a.Top - b.Top) < eps;
        }

        // The cached tile layer stores NDC vertices, so it is only valid for the exact camera
        // projection that produced it. The world AABB alone does not change when the eye merely
        // rotates (or when the viewport's screen mapping changes), and reusing a stale projection
        // leaves parts of the screen sampling the wrong tiles (the "white tile" flicker).
        private static bool SameMatrix(in Matrix3x2 a, in Matrix3x2 b)
        {
            const float eps = 1e-5f;
            return MathF.Abs(a.M11 - b.M11) < eps && MathF.Abs(a.M12 - b.M12) < eps &&
                   MathF.Abs(a.M21 - b.M21) < eps && MathF.Abs(a.M22 - b.M22) < eps &&
                   MathF.Abs(a.M31 - b.M31) < eps && MathF.Abs(a.M32 - b.M32) < eps;
        }

        private bool _anyTileEdges;
        private bool _anyTileEdgesKnown;

        /// <summary>Mirror of the desktop <c>Clyde._updateChunkEdges</c>: draws the edge sprite of a
        /// neighboring tile over the current tile when the neighbor's edge priority is higher, so
        /// tile boundaries render with the correct overlapping rim.</summary>
        private void DrawWorldTileEdges(MapGridComponent grid, int tileX, int tileY, in Tile tile,
            in Matrix3x2 gridMatrix, int atlasId, in Box2 worldAABB)
        {
            if (!_worldTileDef.TryGetDefinition(tile.TypeId, out var tileDef))
                return;

            for (var nx = -1; nx <= 1; nx++)
            {
                for (var ny = -1; ny <= 1; ny++)
                {
                    if (nx == 0 && ny == 0)
                        continue;

                    var neighborIndices = new Vector2i(tileX + nx, tileY + ny);
                    if (!_worldMapSystem.TryGetTile(grid, neighborIndices, out var neighborTile))
                        continue;

                    if (!_worldTileDef.TryGetDefinition(neighborTile.TypeId, out var neighborDef))
                        continue;

                    // Same tile, or the neighbor has no edge sprites: nothing to draw here.
                    if (tile.TypeId == neighborTile.TypeId || neighborDef.EdgeSprites.Count == 0)
                        continue;

                    // Only draw when the neighbor outranks us (the higher-priority rim wins).
                    if (neighborDef.EdgeSpritePriority <= tileDef.EdgeSpritePriority)
                        continue;

                    var direction = new Vector2i(nx, ny).AsDirection().GetOpposite();
                    var regions = _worldTileDef.TileAtlasRegion(neighborTile.TypeId, direction);
                    if (regions == null || regions.Length == 0)
                        continue;

                    DrawWorldTile(gridMatrix, tileX, tileY, regions[0], atlasId, worldAABB);
                }
            }
        }

        private void DrawWorldTile(in Matrix3x2 gridMatrix, int tileX, int tileY, in Box2 region, int atlasId, in Box2 worldAABB)
        {
            WebProf.CountTiles();
            var sw = Vector2.Transform(new Vector2(tileX, tileY), gridMatrix);
            var se = Vector2.Transform(new Vector2(tileX + 1, tileY), gridMatrix);
            var nw = Vector2.Transform(new Vector2(tileX, tileY + 1), gridMatrix);
            var ne = Vector2.Transform(new Vector2(tileX + 1, tileY + 1), gridMatrix);

            // Conservative point-cull against the camera box so off-screen tiles cost nothing.
            if (sw.X > worldAABB.Right || se.X < worldAABB.Left ||
                sw.Y > worldAABB.Top || nw.Y < worldAABB.Bottom)
            {
                _diagTilesCulled++;
                return;
            }

            _diagTilesEmitted++;
            if (tileX < _diagMinTileX) _diagMinTileX = tileX;
            if (tileX + 1 > _diagMaxTileX) _diagMaxTileX = tileX + 1;

            var p0 = Vector2.Transform(sw, _worldToPixel);
            var p1 = Vector2.Transform(se, _worldToPixel);
            var p2 = Vector2.Transform(nw, _worldToPixel);
            var p3 = Vector2.Transform(ne, _worldToPixel);

            var pxMin = MathF.Min(MathF.Min(p0.X, p1.X), MathF.Min(p2.X, p3.X));
            var pxMax = MathF.Max(MathF.Max(p0.X, p1.X), MathF.Max(p2.X, p3.X));
            if (pxMin < _diagMinPxX) _diagMinPxX = pxMin;
            if (pxMax > _diagMaxPxX) _diagMaxPxX = pxMax;

            var tileLight = LightAt((sw + ne) * 0.5f);

            // Desktop grid corner->UV mapping (ground truth for correct orientation): the world
            // SOUTH edge samples region.Bottom (the tile's visual top in this engine's region
            // encoding) and the world NORTH edge samples region.Top. The atlas texture is uploaded
            // with the same V orientation as every other JS texture (image top at v=1), and the
            // regions are already expressed in that GL-compatible space, so values pass through
            // verbatim (NO 1-v conversion here — unlike the UI/world texture emit paths).
            if (_cacheTiles)
            {
                // Build pre-interleaved verts (x,y,u,v,r,g,b,a) matching the JS triangulation:
                // triangles (a,b,c) and (b,d,c) with corners a=p0,b=p1,c=p2,d=p3 and per-corner UVs.
                AddTileVert(_tileCacheVerts, Px(p0.X), Py(p0.Y), region.Left, region.Bottom, tileLight);
                AddTileVert(_tileCacheVerts, Px(p1.X), Py(p1.Y), region.Right, region.Bottom, tileLight);
                AddTileVert(_tileCacheVerts, Px(p2.X), Py(p2.Y), region.Left, region.Top, tileLight);
                AddTileVert(_tileCacheVerts, Px(p1.X), Py(p1.Y), region.Right, region.Bottom, tileLight);
                AddTileVert(_tileCacheVerts, Px(p3.X), Py(p3.Y), region.Right, region.Top, tileLight);
                AddTileVert(_tileCacheVerts, Px(p2.X), Py(p2.Y), region.Left, region.Top, tileLight);
            }
            else
            {
                WebGlBridge.CmdWorldTq(atlasId,
                    Px(p0.X), Py(p0.Y),   // south-west
                    Px(p1.X), Py(p1.Y),   // south-east
                    Px(p2.X), Py(p2.Y),   // north-west
                    Px(p3.X), Py(p3.Y),   // north-east
                    region.Left, region.Bottom, region.Right, region.Bottom,
                    region.Left, region.Top, region.Right, region.Top,
                    tileLight.R, tileLight.G, tileLight.B, tileLight.A);
            }
        }

        // Appends one interleaved tile vertex [x,y,u,v,r,g,b,a] to the cached tile-layer blob.
        private static void AddTileVert(List<float> v, float x, float y, float u, float vt, Color c)
        {
            v.Add(x);
            v.Add(y);
            v.Add(u);
            v.Add(vt);
            v.Add(c.R);
            v.Add(c.G);
            v.Add(c.B);
            v.Add(c.A);
        }

        // Reusable per-frame partition of visible sprite entities so the world pass can depth-sort
        // them (the engine sorts sprites by DrawDepth -> RenderOrder -> screen-Y -> Uid in
        // Clyde.Sprite.GetSprites; drawing in query order puts items/mobs in arbitrary z, which made
        // in-world objects render as if "behind" other things).
        private readonly List<(EntityUid Uid, SpriteComponent Sprite, TransformComponent Xform, System.Numerics.Vector2 Pos, Angle Rot, float ScreenTop)> _worldSprites = new();

        // ---- entity replay cache ("entity fast path", opt-in ?entcache=1) ----
        // For sprites the engine flags as INERT (no animated layer -> their render output is a pure
        // function of (world pos, world rot, camera)), the exact NDC quad emitted by RenderSprite is
        // captured once. While the emitter's position/rotation and the camera projection are
        // unchanged, the quad is REPLAYED directly into the world batch — skipping the entire
        // engine RenderSprite + drawing-handle + emit cost (~7 ms of `entRender` in live in-game).
        // This is safe by construction for inert sprites (their output cannot change given the same
        // pos/rot/camera); as a safety net the whole cache is force-refreshed every
        // EntReplayRefreshPeriod frames, so even an exotic mutation self-corrects within that window.
        public static bool EntityReplayEnabled;
        public static int EntReplayRefreshPeriod = 15;
        private static int _worldToPixelVersion;
        private Matrix3x2 _lastWorldToPixel = Matrix3x2.Identity;
        private int _entReplayFrames;
        private readonly Dictionary<EntityUid, SpriteReplay> _spriteReplays = new();
        private const int SpriteReplayCap = 4096;

        private struct SpriteReplay
        {
            public int Version;
            public float Px, Py, Rot;
            public int TexId;
            public float[] Quad;
        }

        private void DrawWorldEntities(Viewport vp, IEye eye)
        {
            var mapId = eye.Position.MapId;
            if (mapId == MapId.Nullspace)
                return;

            var entMan = IoCManager.Resolve<IEntityManager>();
            _worldTransformSystem ??= entMan.System<SharedTransformSystem>();
            _worldSpriteSystem ??= entMan.System<SpriteSystem>();

            var handle = _renderHandle!.DrawingHandleWorld;
            var worldAABB = CalcWorldAABB(vp, eye).Enlarged(1);

            WebProf.Begin(WebProf.EntitiesGatherSlot);
            _worldSprites.Clear();
            var query = entMan.EntityQueryEnumerator<SpriteComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out var sprite, out var xform))
            {
                if (xform.MapID != mapId)
                    continue;

                if (!sprite.Visible || sprite.ContainerOccluded)
                    continue;

                // Web-client fallback for subfloor hiding: on a freshly joined/incremental state the
                // AppearanceChangeEvent that normally flips cable/pipe sprites invisible can be
                // missed. IsUnderCover is computed locally, so use it to keep covered subfloor
                // entities (cables/pipes) from showing through the floor.
                if (entMan.TryGetComponent<SubFloorHideComponent>(uid, out var subfloor) &&
                    subfloor.IsUnderCover && subfloor.VisibleLayers.Count == 0 &&
                    subfloor.OriginalDrawDepth == null)
                    continue;

                var (pos, rot) = _worldTransformSystem.GetWorldPositionRotation(uid);
                if (pos.X < worldAABB.Left - 1 || pos.X > worldAABB.Right + 1 ||
                    pos.Y < worldAABB.Bottom - 1 || pos.Y > worldAABB.Top + 1)
                    continue;

                // Screen-space top of the sprite's projected world bounding box — the engine's actual
                // secondary y-sort key (Clyde.Sprite SpriteSortItem._ySort = SpriteScreenBB.Top), not the
                // entity's center Y. Using world Y here mis-orders sprites of different heights at the
                // same location and can look like wrong layering / z-discord when the eye turns.
                var screenTop = ComputeSpriteScreenTop(sprite, pos, rot);
                _worldSprites.Add((uid, sprite, xform, pos, rot, screenTop));
                WebProf.CountSprites();
            }
            WebProf.End(WebProf.EntitiesGatherSlot);

            WebProf.Begin(WebProf.EntitiesSortSlot);
            // Sort in engine order: DrawDepth (asc), RenderOrder (asc), then the sprite's screen-space
            // bounding-box top (asc — the engine y-sorts "behind" as the top of the sprite's BB), then
            // Uid for determinism. Exactly mirrors Clyde.Sprite.SpriteSortItem.
            _worldSprites.Sort(static (a, b) =>
            {
                var cmp = a.Sprite.DrawDepth.CompareTo(b.Sprite.DrawDepth);
                if (cmp != 0) return cmp;
                cmp = a.Sprite.RenderOrder.CompareTo(b.Sprite.RenderOrder);
                if (cmp != 0) return cmp;
                cmp = a.ScreenTop.CompareTo(b.ScreenTop);
                if (cmp != 0) return cmp;
                return a.Uid.CompareTo(b.Uid);
            });
            WebProf.End(WebProf.EntitiesSortSlot);

            WebProf.Begin(WebProf.EntitiesRenderSlot);
            var replay = EntityReplayEnabled;
            var forceFull = false;
            if (replay && ++_entReplayFrames >= EntReplayRefreshPeriod)
            {
                // Periodic catch-all: re-render everything this frame so no stale replay can persist.
                _entReplayFrames = 0;
                forceFull = true;
            }

            // The gather already read the current-frame world position+rotation above; reuse it for the
            // draw (avoids a redundant per-sprite transform-hierarchy walk at render time — the entities
            // cannot change mid-frame on this single-threaded render path).
            foreach (var (uid, sprite, _, pos, rot, _) in _worldSprites)
            {
                try
                {
                    var rotTheta = (float)rot.Theta;
                    if (replay && !forceFull && sprite.IsInert &&
                        _spriteReplays.TryGetValue(uid, out var rp) &&
                        rp.Version == _worldToPixelVersion &&
                        rp.Px == pos.X && rp.Py == pos.Y && rp.Rot == rotTheta)
                    {
                        // Replay the captured quad — no RenderSprite, no handle, no emit.
                        SSMV.WebClient.Renderer.WebGlBridge.CmdWorldTqData(rp.TexId, rp.Quad);
                        WebProf.CountReplays();
                        continue;
                    }

                    handle.Modulate = LightAt(pos);
                    var capture = false;
                    if ((replay && sprite.IsInert) || uid.Id == WorldClickProbeEntity)
                    {
                        // Only single-quad inert sprites are captured (multi-quad sprites are rejected
                        // by the recorder and simply re-render every frame, as before).
                        SSMV.WebClient.Renderer.WebGlBridge.BeginReplayRecord();
                        capture = true;
                    }
                    try
                    {
                        _worldSpriteSystem.RenderSprite((uid, sprite), handle, eye.Rotation, rot, pos);
                    }
                    finally
                    {
                        if (capture)
                        {
                            if (SSMV.WebClient.Renderer.WebGlBridge.EndReplayRecord(out var texId, out var quad))
                            {
                                if (uid.Id == WorldClickProbeEntity)
                                    WorldClickProbeQuad = quad;
                                if (replay)
                                {
                                    if (_spriteReplays.Count >= SpriteReplayCap)
                                        _spriteReplays.Clear();
                                    _spriteReplays[uid] = new SpriteReplay
                                    {
                                        Version = _worldToPixelVersion,
                                        Px = pos.X,
                                        Py = pos.Y,
                                        Rot = rotTheta,
                                        TexId = texId,
                                        Quad = quad,
                                    };
                                }
                            }
                            else if (_spriteReplays.Count > 0)
                            {
                                _spriteReplays.Remove(uid);
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    if (!_worldErrorLogged)
                    {
                        _worldErrorLogged = true;
                        System.Console.WriteLine($"[world] entity render error: {e}");
                    }
                }
            }
            WebProf.End(WebProf.EntitiesRenderSlot);

            handle.Modulate = Color.White;
        }

        /// <summary>Projects the sprite's local bounding box into absolute screen pixels and returns
        /// the minimum (top) screen Y, matching the desktop's SpriteScreenBB.Top y-sort key. <paramref
        /// name="worldRot"/> is the already-computed world rotation (from the gather) — avoids a
        /// redundant transform-hierarchy walk per sprite.</summary>
        private float ComputeSpriteScreenTop(SpriteComponent sprite, System.Numerics.Vector2 worldPos, Angle worldRot)
        {
            try
            {
                var local = _worldSpriteSystem.GetLocalBounds((sprite.Owner, sprite));
                if (local == Robust.Shared.Maths.Box2.Empty)
                    return -worldPos.Y;

                var worldMatrix = Matrix3x2.CreateRotation((float)worldRot.Theta) *
                                  Matrix3x2.CreateTranslation(worldPos);
                Span<System.Numerics.Vector2> corners = stackalloc System.Numerics.Vector2[]
                {
                    new(local.Left, local.Top),
                    new(local.Right, local.Top),
                    new(local.Left, local.Bottom),
                    new(local.Right, local.Bottom),
                };
                var minY = float.MaxValue;
                for (var i = 0; i < corners.Length; i++)
                {
                    var w = System.Numerics.Vector2.Transform(corners[i], worldMatrix);
                    var s = System.Numerics.Vector2.Transform(w, _worldToPixel);
                    if (s.Y < minY)
                        minY = s.Y;
                }
                return minY;
            }
            catch
            {
                return -worldPos.Y;
            }
        }

        public void FrameProcess(FrameEventArgs eventArgs)
        {
            // Nada.
        }

        public void ProcessInput(FrameEventArgs frameEventArgs)
        {
            // Nada.
        }

        public bool SeparateWindowThread => false;

        public bool InitializePreWindowing()
        {
            return true;
        }

        public void TerminateWindowLoop()
        {
            throw new InvalidOperationException("ClydeWebGL does not use windowing threads");
        }

        public void EnterWindowLoop()
        {
            throw new InvalidOperationException("ClydeWebGL does not use windowing threads");
        }

        public bool InitializePostWindowing()
        {
            var size = WebGlBridge.ScreenSize;
            if (size is { X: > 0, Y: > 0 })
                ScreenSize = size;
            IsInitialized = true;
            return true;
        }

        public OwnedTexture LoadTextureFromPNGStream(Stream stream, string? name = null,
            TextureLoadParameters? loadParams = null)
        {
            using var image = Image.Load<Rgba32>(stream);
            return LoadTextureFromImage(image, name, loadParams);
        }

        public OwnedTexture LoadTextureFromImage<T>(Image<T> image, string? name = null,
            TextureLoadParameters? loadParams = null) where T : unmanaged, IPixel<T>
        {
            var rgba = image is Image<Rgba32> direct ? direct : image.CloneAs<Rgba32>();
            var tex = AllocateTexture((rgba.Width, rgba.Height), name);
            var buf = new byte[rgba.Width * rgba.Height * 4];
            rgba.CopyPixelDataTo(buf);
            UploadAsync(tex.TextureId, rgba.Width, rgba.Height, buf);
            return tex;
        }

        public OwnedTexture CreateBlankTexture<T>(
            Vector2i size,
            string? name = null,
            in TextureLoadParameters? loadParams = null)
            where T : unmanaged, IPixel<T>
        {
            var tex = AllocateTexture(size, name);
            var buf = new byte[size.X * size.Y * 4];
            UploadAsync(tex.TextureId, size.X, size.Y, buf);
            return tex;
        }

        private WebTexture AllocateTexture(Vector2i size, string? name)
        {
            var id = _nextTextureId++;
            var tex = new WebTexture(this, id, size);
            _textures[id] = tex;
            return tex;
        }

        /// <summary>Shared GL glyph textures, keyed by (font face id, raster pixel size, codepoint).
        /// The FACE ID is essential: bold/italic/symbols variants are separate registered faces
        /// (different BrowserFontFace instances) that rasterize the same codepoint at the same pixel
        /// size differently. Keying by (px, codepoint) alone made the first face to rasterize a given
        /// glyph claim the shared texture, so e.g. a bold face's pixels were drawn for the regular
        /// face's glyph (visible as randomly-bold characters) and differently-shaped variants
        /// (italic 'l') sat offset from their correct bearing.</summary>
        private readonly Dictionary<(int FaceId, int Px, int CodePoint), WebTexture> _glyphTextures = new();

        // The glyph cache would otherwise grow WITHOUT bound: every distinct glyph the UI ever draws
        // at every distinct pixel size would keep a C# WebTexture (and its JS WebGL texture + RGBA)
        // alive forever. Over a long session (menu/HUD with lots of text at many sizes) that
        // accumulation on a capped wasm heap was a real contributor to the residual OOM after
        // sustained rendering. Cap it and evict the oldest entries beyond the cap.
        private const int MaxGlyphTextures = 3072;

        internal WebTexture GetOrCreateGlyphTexture((int FaceId, int Px, int CodePoint) key, int w, int h, byte[] rgba)
        {
            if (_glyphTextures.TryGetValue(key, out var tex))
                return tex;

            if (_glyphTextures.Count >= MaxGlyphTextures)
                EvictOldestGlyphTexture();

            tex = AllocateTexture((w, h), "glyph");
            _glyphTextures[key] = tex;
            UploadAsync(tex.TextureId, w, h, rgba);
            return tex;
        }

        private void EvictOldestGlyphTexture()
        {
            WebTexture? oldest = null;
            var oldestKey = default((int, int, int));
            foreach (var (k, v) in _glyphTextures)
            {
                if (oldest == null || v.Created < oldest.Created)
                {
                    oldest = v;
                    oldestKey = k;
                }
            }

            if (oldest != null)
            {
                oldest.Dispose();
                _glyphTextures.Remove(oldestKey);
            }
        }

        private async void UploadAsync(int id, int w, int h, byte[] rgba)
        {
            try
            {
                await WebGlBridge.UploadTexture(id, w, h, rgba);
            }
            catch (Exception e)
            {
                System.Console.WriteLine($"[webgl] texture upload {id} failed: {e.Message}");
            }
        }

        public Color GetClearColor(EntityUid mapUid)
        {
            try
            {
                var entMan = IoCManager.Resolve<IEntityManager>();
                return entMan.GetComponentOrNull<MapLightComponent>(mapUid)?.AmbientLightColor ??
                       MapLightComponent.DefaultColor;
            }
            catch
            {
                return MapLightComponent.DefaultColor;
            }
        }

        public void BlurRenderTarget(IClydeViewport viewport, IRenderTarget target, IRenderTarget blurBuffer, IEye eye, float multiplier)
        {
            // NOOP
        }

        public IRenderTexture CreateLightRenderTarget(Vector2i size, string? name = null, bool depthStencil = true)
        {
            return CreateRenderTarget(size, new RenderTargetFormatParameters(RenderTargetColorFormat.R8, hasDepthStencil: depthStencil), null, name: name);
        }

        public IRenderTexture CreateRenderTarget(Vector2i size, RenderTargetFormatParameters format,
            TextureSampleParameters? sampleParameters = null, string? name = null)
        {
            return new DummyRenderTexture(size, new DummyTexture(size));
        }

        public ICursor GetStandardCursor(StandardCursorShape shape)
        {
            return new DummyCursor();
        }

        public ICursor CreateCursor(Image<Rgba32> image, Vector2i hotSpot)
        {
            return new DummyCursor();
        }

        public void SetCursor(ICursor? cursor)
        {
            // Nada.
        }

        public void Screenshot(ScreenshotType type, CopyPixelsDelegate<Rgb24> callback, UIBox2i? subRegion = null)
        {
            var (x, y) = ClydeBase.ClampSubRegion(ScreenSize, subRegion);
            callback(new Image<Rgb24>(x, y));
        }

        public IClydeViewport CreateViewport(Vector2i size, TextureSampleParameters? sampleParameters,
            string? name = null)
        {
            return new Viewport(_nextViewportId++, size);
        }

        public IEnumerable<IClydeMonitor> EnumerateMonitors()
        {
            yield break;
        }

        public IClydeWindow CreateWindow(WindowCreateParameters parameters)
        {
            var window = new DummyWindow(CreateRenderTarget((123, 123), default))
            {
                Id = new WindowId(_nextWindowId++)
            };
            _windows.Add(window);

            return window;
        }

        public void TextInputSetRect(UIBox2i rect)
        {
            // The hidden browser input overlays the whole page; the engine positions text itself, and
            // caret placement is cosmetic on the web (no native IME popup position needed). NOOP.
        }

        public void TextInputStart()
        {
            // Focus the hidden browser <input> so beforeinput/insertText events (typing, IME, paste)
            // flow to the engine's LineEdit. Without a focused editable element the browser never
            // emits text events and nothing can be typed in chat/console.
            SSMV.WebClient.Renderer.WebGlBridge.InvokeJsVoid("SSMVWebGL.textInputStart");
        }

        public void TextInputStop()
        {
            SSMV.WebClient.Renderer.WebGlBridge.InvokeJsVoid("SSMVWebGL.textInputStop");
        }

        public ClydeHandle LoadShader(ParsedShader shader, string? name = null, Dictionary<string, string>? defines = null)
        {
            // Allocate a real handle and remember the source path, so InstanceShader can tag the
            // instances it creates with the shader name (e.g. ".../gradient_circle_mask.swsl").
            var handle = new ClydeHandle(_nextShaderHandle++);
            if (!string.IsNullOrEmpty(name))
                _shaderNames[handle.Value] = name;
            return handle;
        }

        private long _nextShaderHandle = 1;

        public void ReloadShader(ClydeHandle handle, ParsedShader newShader)
        {
            // Nada.
        }

        public void Ready()
        {
            // Nada.
        }

        public Task<string> GetText()
        {
            return Task.FromResult(string.Empty);
        }

        public void SetText(string text)
        {
            // Nada.
        }

        public void RunOnWindowThread(Action action)
        {
            action();
        }

        public IFileDialogManagerImplementation? FileDialogImpl => null;

        public bool VsyncEnabled { get; set; }

        public void ViewportsClearAllCached()
        {
            // Nada.
        }

        public void RenderNow(IRenderTarget renderTarget, Action<IRenderHandle> callback)
        {
            // Direct-render hook (used by overlays / tests): capture into the frame buffer via a
            // WebRenderHandle. The caller is responsible for the surrounding frame lifecycle.
            var handle = new WebRenderHandle(this);
            callback(handle);
        }

        /// <summary>A real WebGL-backed owned texture: pixels are uploaded to the browser and the
        /// resulting texture id is used by the draw commands.</summary>
        internal sealed class WebTexture : OwnedTexture
        {
            private readonly ClydeWebGL _owner;

            public WebTexture(ClydeWebGL owner, int textureId, Vector2i size) : base(size)
            {
                _owner = owner;
                TextureId = textureId;
                Created = Environment.TickCount64;
            }

            public int TextureId { get; }

            /// <summary>Creation tick for cache-eviction ordering (see the glyph-texture cap).</summary>
            public long Created { get; }

            /// <summary>True once disposed (GL texture deleted). Glyph caches hold WebTexture
            /// references long-term; they use this to detect that the shared glyph-texture cache
            /// evicted their texture and rebuild it from the retained raster pixels.</summary>
            public bool Disposed { get; private set; }

            public void SetWhite()
            {
                var buf = new byte[4];
                buf[0] = buf[1] = buf[2] = buf[3] = 255;
                _owner.UploadAsync(TextureId, 1, 1, buf);
            }

            public override void SetSubImage<T>(Vector2i topLeft, Image<T> sourceImage, in UIBox2i sourceRegion)
            {
                if (topLeft.X < 0 || topLeft.Y < 0 || sourceRegion.Width <= 0 || sourceRegion.Height <= 0)
                    return;

                var w = sourceRegion.Width;
                var h = sourceRegion.Height;
                var sl = sourceRegion.Left;
                var st = sourceRegion.Top;
                var buf = new byte[w * h * 4];
                using (var crop = sourceImage.Clone(r => r.Crop(new Rectangle(sl, st, w, h))))
                {
                    crop.CopyPixelDataTo(buf);
                }

                // Browser upload uses UNPACK_FLIP_Y_WEBGL=true, so the top-down image rows become
                // v=1..0 in texture space (image top at v=1). Source region here is engine-space
                // (v=0 at top), so V is flipped at emit time in Emit*TexQuad.
                _ = SSMV.WebClient.Renderer.WebGlBridge.UpdateTexture(TextureId, topLeft.X, topLeft.Y, w, h, buf);
            }

            public override void SetSubImage<T>(Vector2i topLeft, Vector2i size, ReadOnlySpan<T> buffer)
            {
                if (size.X <= 0 || size.Y <= 0 || buffer.Length <= 0)
                    return;

                var w = size.X;
                var h = size.Y;
                var buf = new byte[w * h * 4];
                if (typeof(T) == typeof(Rgba32))
                {
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(buffer).CopyTo(buf);
                }
                else
                {
                    // Convert via pixel read.
                    using var img = Image.LoadPixelData<T>(buffer.ToArray(), w, h);
                    img.CopyPixelDataTo(buf);
                }

                _ = SSMV.WebClient.Renderer.WebGlBridge.UpdateTexture(TextureId, topLeft.X, topLeft.Y, w, h, buf);
            }

            public override Color GetPixel(int x, int y)
            {
                return Color.Black;
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                if (disposing)
                    _ = SSMV.WebClient.Renderer.WebGlBridge.DeleteTexture(TextureId);
                _owner._textures.Remove(TextureId);
            }
        }

        private sealed class DummyCursor : ICursor
        {
            public void Dispose()
            {
                // Nada.
            }
        }

        private sealed class DummyTexture : OwnedTexture
        {
            public DummyTexture(Vector2i size) : base(size)
            {
            }

            public override void SetSubImage<T>(Vector2i topLeft, Image<T> sourceImage, in UIBox2i sourceRegion)
            {
                // Just do nothing on mutate.
            }

            public override void SetSubImage<T>(Vector2i topLeft, Vector2i size, ReadOnlySpan<T> buffer)
            {
                // Just do nothing on mutate.
            }

            public override Color GetPixel(int x, int y)
            {
                return Color.Black;
            }
        }

        /// <summary>
        ///     A web shader instance: remembers which shader prototype it was created from (by
        ///     source path) and stores set parameters. Most shaders are still no-ops in the browser
        ///     renderer, but the drawing handles check the name to emulate specific effects (e.g.
        ///     the DamageOverlay's GradientCircleMask vignette) instead of drawing the raw
        ///     unshaded rect the shader was supposed to replace.
        /// </summary>
        internal sealed class WebShaderInstance : ShaderInstance
        {
            /// <summary>Shader source path (e.g. "/Textures/Shaders/gradient_circle_mask.swsl"), or null when unknown.</summary>
            public string? ShaderName { get; }

            private readonly Dictionary<string, object> _params = new();

            public WebShaderInstance(string? shaderName)
            {
                ShaderName = shaderName;
            }

            private WebShaderInstance(string? shaderName, Dictionary<string, object> params_)
            {
                ShaderName = shaderName;
                _params = params_;
            }

            public bool TryGetFloat(string name, out float value)
            {
                if (_params.TryGetValue(name, out var v) && v is float f)
                {
                    value = f;
                    return true;
                }
                value = 0f;
                return false;
            }

            public bool TryGetColor(string name, out Vector3 value)
            {
                if (_params.TryGetValue(name, out var v))
                {
                    if (v is Vector3 v3)
                    {
                        value = v3;
                        return true;
                    }
                    if (v is Color c)
                    {
                        value = new Vector3(c.R, c.G, c.B);
                        return true;
                    }
                }
                value = Vector3.One;
                return false;
            }

            private protected override ShaderInstance DuplicateImpl()
            {
                return new WebShaderInstance(ShaderName, new Dictionary<string, object>(_params));
            }

            private protected override void SetParameterImpl(string name, float value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, float[] value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, Vector2 value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, Vector2[] value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, Vector3 value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, Vector4 value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, Color value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, Color[] value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, int value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, Vector2i value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, bool value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, bool[] value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, in Matrix3x2 value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, in Matrix4x4 value) => _params[name] = value;

            private protected override void SetParameterImpl(string name, Texture value) => _params[name] = value;

            private protected override void SetStencilImpl(StencilParameters value)
            {
            }

            public override void Dispose()
            {
            }
        }

        private sealed class DummyShaderInstance : ShaderInstance
        {
            private protected override ShaderInstance DuplicateImpl()
            {
                return new DummyShaderInstance();
            }

            private protected override void SetParameterImpl(string name, float value)
            {
            }

            private protected override void SetParameterImpl(string name, float[] value)
            {
            }

            private protected override void SetParameterImpl(string name, Vector2 value)
            {
            }

            private protected override void SetParameterImpl(string name, Vector2[] value)
            {
            }

            private protected override void SetParameterImpl(string name, Vector3 value)
            {
            }

            private protected override void SetParameterImpl(string name, Vector4 value)
            {
            }

            private protected override void SetParameterImpl(string name, Color value)
            {
            }

            private protected override void SetParameterImpl(string name, Color[] value)
            {
            }

            private protected override void SetParameterImpl(string name, int value)
            {
            }

            private protected override void SetParameterImpl(string name, Vector2i value)
            {
            }

            private protected override void SetParameterImpl(string name, bool value)
            {
            }

            private protected override void SetParameterImpl(string name, bool[] value)
            {
            }

            private protected override void SetParameterImpl(string name, in Matrix3x2 value)
            {
            }

            private protected override void SetParameterImpl(string name, in Matrix4x4 value)
            {
            }

            private protected override void SetParameterImpl(string name, Texture value)
            {
            }

            private protected override void SetStencilImpl(StencilParameters value)
            {
            }

            public override void Dispose()
            {
            }
        }

        private sealed class DummyRenderTexture : IRenderTexture
        {
            public DummyRenderTexture(Vector2i size, Texture texture)
            {
                Size = size;
                Texture = texture;
            }

            public Vector2i Size { get; }

            public void CopyPixelsToMemory<T>(CopyPixelsDelegate<T> callback, UIBox2i? subRegion) where T : unmanaged, IPixel<T>
            {
                var (x, y) = ClydeBase.ClampSubRegion(Size, subRegion);
                callback(new Image<T>(x, y));
            }

            public Texture Texture { get; }

            public void Dispose()
            {
            }
        }

        private sealed class DummyRenderWindow : IRenderTarget
        {
            private readonly ClydeWebGL _clyde;

            public DummyRenderWindow(ClydeWebGL clyde)
            {
                _clyde = clyde;
            }

            public Vector2i Size => _clyde.ScreenSize;

            public void CopyPixelsToMemory<T>(CopyPixelsDelegate<T> callback, UIBox2i? subRegion) where T : unmanaged, IPixel<T>
            {
                var (x, y) = ClydeBase.ClampSubRegion(Size, subRegion);
                callback(new Image<T>(x, y));
            }

            public void Dispose()
            {
            }
        }

        private sealed class DummyDebugStats : IClydeDebugStats
        {
            public int LastGLDrawCalls => 0;
            public int LastClydeDrawCalls => 0;
            public int LastBatches => 0;
            public (int vertices, int indices) LargestBatchSize => (0, 0);
            public int TotalLights => 0;
            public int ShadowLights => 0;
            public int Occluders => 0;
            public int Entities => 0;
        }

        private sealed class DummyDebugInfo : IClydeDebugInfo
        {
            public OpenGLVersion OpenGLVersion { get; } = new(3, 3, isES: false, isCore: true);
            public string Renderer => "ClydeWebGL";
            public string Vendor => "SSMV Web Client";
            public string VersionString { get; } = $"0.1.0 WASM {typeof(ClydeWebGL).Assembly.GetName().Version}";
            public bool Overriding => false;
            public string WindowingApi => "WebGL2 (browser)";
        }

        private sealed class Viewport : IClydeViewport
        {
            public Viewport(long id, Vector2i size)
            {
                Size = size;
                Id = id;
            }

            public void Dispose()
            {
                RenderingControl = null;
                ClearCachedResources?.Invoke(new ClearCachedViewportResourcesEvent(Id, null));
            }

            public long Id { get; }

            public IRenderTexture RenderTarget { get; } =
                new DummyRenderTexture(Vector2i.One, new DummyTexture(Vector2i.One));

            public IRenderTexture LightRenderTarget { get; } =
                new DummyRenderTexture(Vector2i.One, new DummyTexture(Vector2i.One));

            public IRenderTexture FovRenderTarget { get; } =
                new DummyRenderTexture(Vector2i.One, new DummyTexture(Vector2i.One));

            public IEye? Eye { get; set; }
            public IViewportControl? RenderingControl { get; set; }
            public Vector2i Size { get; }
            public event Action<ClearCachedViewportResourcesEvent>? ClearCachedResources;
            public Color? ClearColor { get; set; } = Color.Black;
            public bool ClearWhenMissingEye { get; set; }
            public Vector2 RenderScale { get; set; } = Vector2.One;
            public bool AutomaticRender { get; set; }

            public void Render()
            {
                // The game's viewport control calls this every frame as its Draw. Render the world
                // (grids + entities) directly into the main canvas here; the UI drawn afterwards
                // overlays on top. The render-target snapshot is a no-op in this port (the world is
                // emitted straight to the frame, so we don't double-draw anything).
                if (ClydeWebGL.Current is { } c)
                {
                    // Remember the live world viewport so the UI-compositing path (?uicache=1) can
                    // render the world independently of the control tree on frames where the chrome
                    // is served from its cache.
                    c._mainClydeViewport = this;
                    // While a chrome re-bake is running (UiComposite mode), the world is rendered
                    // separately by TryRenderUI and must NOT be emitted into the chrome cache —
                    // leave the viewport area transparent there.
                    if (!c._uiCacheCaptureMode)
                        c.RenderViewportWorld(this);
                }
            }

            // Screen <-> world conversion mirrors the desktop Clyde viewport (Clyde.Viewport.cs).
            // These were previously stubbed to `default`, which made every interaction/click try to
            // convert with Map=0 (the nullspace map) and log "unknown map id" errors; content
            // gameplay targeting (viewscreen picks, interactions, Use commands) uses these.
            public MapCoordinates LocalToWorld(Vector2 point)
            {
                if (Eye == null)
                    return default;

                var newPoint = point;

                // (inlined version of UiProjMatrix^-1)
                newPoint -= (Vector2)Size / 2f;
                newPoint *= new Vector2(1, -1) / EyeManager.PixelsPerMeter;

                // view matrix
                Eye.GetViewMatrixInv(out var viewMatrixInv, RenderScale);
                newPoint = Vector2.Transform(newPoint, viewMatrixInv);

                return new MapCoordinates(newPoint, Eye.Position.MapId);
            }

            public Matrix3x2 GetWorldToLocalMatrix()
            {
                if (Eye == null)
                    return Matrix3x2.Identity;

                Eye.GetViewMatrix(out var viewMatrix, RenderScale * new Vector2(EyeManager.PixelsPerMeter, -EyeManager.PixelsPerMeter));
                viewMatrix.M31 += Size.X / 2f;
                viewMatrix.M32 += Size.Y / 2f;
                return viewMatrix;
            }

            public Vector2 WorldToLocal(Vector2 point)
            {
                if (Eye == null)
                    return default;

                var eye = Eye;
                var newPoint = point;

                eye.GetViewMatrix(out var viewMatrix, RenderScale);
                newPoint = Vector2.Transform(newPoint, viewMatrix);

                // (inlined version of UiProjMatrix)
                newPoint *= new Vector2(1, -1) * EyeManager.PixelsPerMeter;
                newPoint += (Vector2)Size / 2f;

                return newPoint;
            }

            public void RenderScreenOverlaysBelow(
                IRenderHandle handle,
                IViewportControl control,
                in UIBox2i viewportBounds)
            {
                ClydeWebGL.Current?.DrawScreenOverlays(this, handle, control, viewportBounds,
                    Robust.Shared.Enums.OverlaySpace.ScreenSpaceBelowWorld);
            }

            public void RenderScreenOverlaysAbove(
                IRenderHandle handle,
                IViewportControl control,
                in UIBox2i viewportBounds)
            {
                ClydeWebGL.Current?.DrawScreenOverlays(this, handle, control, viewportBounds,
                    Robust.Shared.Enums.OverlaySpace.ScreenSpace);
            }
        }

        private sealed class DummyWindow : IClydeWindow
        {
            public DummyWindow(IRenderTarget renderTarget)
            {
                RenderTarget = renderTarget;
            }

            public Vector2i Size { get; set; } = default;
            public bool IsDisposed { get; private set; }
            public WindowId Id { get; set; }
            public IRenderTarget RenderTarget { get; }
            public string Title { get; set; } = "";
            public bool IsFocused => false;
            public bool IsMinimized => false;
            public bool IsVisible { get; set; } = true;
            public Vector2 ContentScale => Vector2.One;
            public bool DisposeOnClose { get; set; }
            public event Action<WindowRequestClosedEventArgs>? RequestClosed { add { } remove { } }
            public event Action<WindowDestroyedEventArgs>? Destroyed;
            public event Action<WindowResizedEventArgs>? Resized { add { } remove { } }

            public void SetRelativeMouseMode(bool enabled)
            {
                // Nop.
            }

            public void SetWindowProgress(WindowProgressState state, float value)
            {
                // Nop.
            }

            public void TextInputSetRect(UIBox2i rect, int cursor)
            {
                // NOOP: caret position is cosmetic on the web.
            }

            public void TextInputStart()
            {
                // Focus the hidden browser <input> so beforeinput/insertText events (typing, IME,
                // paste) flow to the engine's LineEdit — without a focused editable element the
                // browser never emits text events and nothing could be typed in chat/console.
                SSMV.WebClient.Renderer.WebGlBridge.InvokeJsVoid("SSMVWebGL.textInputStart");
            }

            public void TextInputStop()
            {
                SSMV.WebClient.Renderer.WebGlBridge.InvokeJsVoid("SSMVWebGL.textInputStop");
            }

            public void MaximizeOnMonitor(IClydeMonitor monitor)
            {
            }

            public void Dispose()
            {
                IsDisposed = true;

                Destroyed?.Invoke(new WindowDestroyedEventArgs(this));
            }
        }
    }
}
