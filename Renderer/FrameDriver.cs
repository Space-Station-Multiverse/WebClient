using System.Reflection;
using Microsoft.JSInterop;
using Robust.Client.GameStates;
using Robust.Client.Graphics.Clyde;
using Robust.Client.Input;
using Robust.Client.State;
using Robust.Client.Utility;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.IoC;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace SSMV.WebClient.Renderer;

/// <summary>
/// Drives the browser frame loop. JS calls <c>SSMVWebGL.startLoop()</c>, which invokes the
/// <c>OnFrame</c> JSInvokable below once per requestAnimationFrame.
///
/// Each frame we mirror the engine's desktop main loop: run the <see cref="GameController"/>'s
/// per-frame pipeline (Input -> Update -> Tick at the accumulated rate) so the real game state and
/// UI advance, then <c>IClyde.Render()</c> (which emits WebGL commands through <see cref="ClydeWebGL"/>),
/// then flush the command batch to the canvas.
///
/// The desktop loop performs exactly this per-frame sequence; here the cadence is the browser's rAF
/// instead of the desktop loop. The engine's GameController methods are invoked reflectively so no
/// engine code is edited.
/// </summary>
public static partial class FrameDriver
{
    private static ClydeWebGL? _clyde;
    private static object? _gameController;
    private static double _frameTime;

        // Per-frame game-time accumulator driving the engine tick cadence (target tick rate).
        private static double _tickAccumulator;
        private static Robust.Client.Timing.IClientGameTiming? _timing;
        private static bool _timingUnpaused;

        private static MethodInfo? _invokeKeyDown;
        private static MethodInfo? _invokeKeyUp;
        private static MethodInfo? _invokeMouseMove;
        private static MethodInfo? _invokeMouseWheel;
        private static MethodInfo? _invokeTextEntered;

        private static void InvokeGc(string method, object arg)
        {
            if (_gameController == null)
                return;

            var info = method switch
            {
                "KeyDown" => _invokeKeyDown ??= _gameController.GetType().GetMethod("KeyDown", BindingFlags.Instance | BindingFlags.Public),
                "KeyUp" => _invokeKeyUp ??= _gameController.GetType().GetMethod("KeyUp", BindingFlags.Instance | BindingFlags.Public),
                "MouseMove" => _invokeMouseMove ??= _gameController.GetType().GetMethod("MouseMove", BindingFlags.Instance | BindingFlags.Public),
                "MouseWheel" => _invokeMouseWheel ??= _gameController.GetType().GetMethod("MouseWheel", BindingFlags.Instance | BindingFlags.Public),
                "TextEntered" => _invokeTextEntered ??= _gameController.GetType().GetMethod("TextEntered", BindingFlags.Instance | BindingFlags.Public),
                _ => null
            };
            info?.Invoke(_gameController, new[] { arg });
        }

        /// <summary>From the browser: key press/release.</summary>
        [JSInvokable]
        public static void OnKey(string key, bool repeat, bool alt, bool ctrl, bool shift, bool meta, bool up, int location = 0)
        {
            // NOTE: keyboard input intentionally does NOT invalidate the UI-compositing cache —
            // movement keys (WASD) would otherwise force a chrome re-bake every frame and defeat the
            // cache. The cache is invalidated on UI-hierarchy/visibility/hover changes instead.
            var k = MapKey(key, location);
            if (k == Keyboard.Key.Unknown)
            {
                System.Console.WriteLine($"[input] OnKey UNMAPPED key={key} up={up}");
                return;
            }

            if (DiagnoseKeys)
                System.Console.WriteLine($"[input] OnKey key={key} -> {k} up={up} repeat={repeat}");

            var args = new KeyEventArgs(k, repeat, alt, ctrl, shift, meta, 0);
            try
            {
                if (up)
                    InvokeGc("KeyUp", args);
                else
                    InvokeGc("KeyDown", args);
            }
            catch (Exception e)
            {
                System.Console.WriteLine($"[input] key failed: {e}");
            }
        }

        /// <summary>When true, FrameDriver logs every forwarded key event (browser console).</summary>
        public static bool DiagnoseKeys;

        /// <summary>From the browser: mouse button press/release. Buttons: 0=left, 1=middle,
        /// 2=right (matching <see cref="Keyboard.Key.MouseLeft"/> ordering in the engine).</summary>
        [JSInvokable]
        public static void OnMouseButton(int button, bool up, float x, float y)
        {
            var key = button switch
            {
                0 => Keyboard.Key.MouseLeft,
                1 => Keyboard.Key.MouseMiddle,
                2 => Keyboard.Key.MouseRight,
                3 => Keyboard.Key.MouseButton4,
                4 => Keyboard.Key.MouseButton5,
                _ => Keyboard.Key.Unknown,
            };
            if (key == Keyboard.Key.Unknown)
                return;

            if (DiagnoseKeys)
                System.Console.WriteLine($"[input] OnMouseButton button={button} -> {key} up={up} pos=({x},{y})");

            if (_clyde != null)
                _clyde.MouseScreenPosition = new Robust.Shared.Map.ScreenCoordinates(new System.Numerics.Vector2(x, y), new WindowId(1));

            var args = new KeyEventArgs(key, false, false, false, false, false, 0);
            try
            {
                if (up)
                    InvokeGc("KeyUp", args);
                else
                    InvokeGc("KeyDown", args);
            }
            catch (Exception e)
            {
                System.Console.WriteLine($"[input] mouse button failed: {e.Message}");
            }
        }

        /// <summary>From the browser: the canvas/window changed size.</summary>
        [JSInvokable]
        public static void OnResize(int width, int height)
        {
            WebGlBridge.SetScreenSize(width, height);
            ClydeWebGL.Current?.OnScreenResized(width, height);
            // The UI-compositing cache is screen-sized; force a chrome re-bake at the new size.
            Robust.Client.Graphics.Clyde.ClydeWebGL.UiCacheDirty = true;
        }

        /// <summary>From JS: the browser light FBO failed permanently; fall back to per-object tint.</summary>
        [JSInvokable]
        public static void OnLightingBroken()
        {
            WebGlBridge.SetLightingSupported(false);
        }

        /// <summary>From JS: the browser light FBO recovered; re-enable per-pixel lighting.</summary>
        [JSInvokable]
        public static void OnLightingRestored()
        {
            WebGlBridge.SetLightingSupported(true);
        }

        /// <summary>From the browser: typed text (for line edits / chat).</summary>
        [JSInvokable]
        public static void OnText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            try
            {
                InvokeGc("TextEntered", new TextEnteredEventArgs(text));
            }
            catch (Exception e)
            {
                System.Console.WriteLine($"[input] text failed: {e.Message}");
            }
        }

        /// <summary>From the browser: pointer position (screen px, y-down).</summary>
        [JSInvokable]
        public static void OnMouseMove(int x, int y)
        {
            if (_clyde != null)
                _clyde.MouseScreenPosition = new Robust.Shared.Map.ScreenCoordinates(new System.Numerics.Vector2(x, y), new WindowId(1));
            try
            {
                InvokeGc("MouseMove", new MouseMoveEventArgs(new System.Numerics.Vector2(0, 0), new Robust.Shared.Map.ScreenCoordinates(new System.Numerics.Vector2(x, y), new WindowId(1))));
            }
            catch (Exception e)
            {
                System.Console.WriteLine($"[input] mousemove failed: {e.Message}");
            }
        }

        /// <summary>From the browser: wheel scroll. Also updates the pointer position so the wheel
        /// targets whatever control is under the cursor (e.g. scrolling a chat backlog).</summary>
        [JSInvokable]
        public static void OnWheel(double dx, double dy, double x = 0, double y = 0)
        {
            if (x != 0 || y != 0)
            {
                if (_clyde != null)
                    _clyde.MouseScreenPosition = new Robust.Shared.Map.ScreenCoordinates(new System.Numerics.Vector2((float)x, (float)y), new WindowId(1));
            }
            try
            {
                InvokeGc("MouseWheel", new MouseWheelEventArgs(new System.Numerics.Vector2((float)dx, (float)dy), new Robust.Shared.Map.ScreenCoordinates(new System.Numerics.Vector2((float)x, (float)y), new WindowId(1))));
            }
            catch (Exception e)
            {
                System.Console.WriteLine($"[input] wheel failed: {e.Message}");
            }
        }

        private static readonly Dictionary<string, Keyboard.Key> SpecialKeys = new()
        {
            ["ArrowUp"] = Keyboard.Key.Up,
            ["ArrowDown"] = Keyboard.Key.Down,
            ["ArrowLeft"] = Keyboard.Key.Left,
            ["ArrowRight"] = Keyboard.Key.Right,
            ["Enter"] = Keyboard.Key.Return,
            [" "] = Keyboard.Key.Space,
            ["Tab"] = Keyboard.Key.Tab,
            ["Backspace"] = Keyboard.Key.BackSpace,
            ["Escape"] = Keyboard.Key.Escape,
            ["Delete"] = Keyboard.Key.Delete,
            ["Insert"] = Keyboard.Key.Insert,
            ["Home"] = Keyboard.Key.Home,
            ["End"] = Keyboard.Key.End,
            ["PageUp"] = Keyboard.Key.PageUp,
            ["PageDown"] = Keyboard.Key.PageDown,
            ["ScrollLock"] = Keyboard.Key.ScrollLock,
            ["Pause"] = Keyboard.Key.Pause,
            ["Shift"] = Keyboard.Key.Shift,
            ["Control"] = Keyboard.Key.Control,
            ["Alt"] = Keyboard.Key.Alt,
            ["Meta"] = Keyboard.Key.LSystem,
            ["CapsLock"] = Keyboard.Key.CapsLock,
            ["ContextMenu"] = Keyboard.Key.Menu,
            // Punctuation: never block these on key-down (unmapped punctuation currently gets dropped
            // entirely, which breaks chat/console typing, walking with a rebind, ` -> console, etc.).
            ["`"] = Keyboard.Key.Tilde,
            ["~"] = Keyboard.Key.Tilde,
            ["-"] = Keyboard.Key.Minus,
            ["_"] = Keyboard.Key.Minus,
            ["="] = Keyboard.Key.Equal,
            ["+"] = Keyboard.Key.Equal,
            ["["] = Keyboard.Key.LBracket,
            ["{"] = Keyboard.Key.LBracket,
            ["]"] = Keyboard.Key.RBracket,
            ["}"] = Keyboard.Key.RBracket,
            ["\\"] = Keyboard.Key.BackSlash,
            ["|"] = Keyboard.Key.BackSlash,
            [";"] = Keyboard.Key.SemiColon,
            [":"] = Keyboard.Key.SemiColon,
            ["'"] = Keyboard.Key.Apostrophe,
            ["\""] = Keyboard.Key.Apostrophe,
            [","] = Keyboard.Key.Comma,
            ["<"] = Keyboard.Key.Comma,
            ["."] = Keyboard.Key.Period,
            [">"] = Keyboard.Key.Period,
            ["/"] = Keyboard.Key.Slash,
            ["?"] = Keyboard.Key.Slash,
        };

        private static Keyboard.Key MapKey(string key, int location)
        {
            if (string.IsNullOrEmpty(key))
                return Keyboard.Key.Unknown;

            if (SpecialKeys.TryGetValue(key, out var k))
                return k;

            // Numpad keys: the browser reports the same "0".."9" strings as the number row for
            // numpad digits, but location == 3 disambiguates them (the game binds NumpadNum*).
            if (location == 3)
            {
                if (key is "Numpad0" or "0")
                    return Keyboard.Key.NumpadNum0;
                if (key is "Numpad1" or "1")
                    return Keyboard.Key.NumpadNum1;
                if (key is "Numpad2" or "2")
                    return Keyboard.Key.NumpadNum2;
                if (key is "Numpad3" or "3")
                    return Keyboard.Key.NumpadNum3;
                if (key is "Numpad4" or "4")
                    return Keyboard.Key.NumpadNum4;
                if (key is "Numpad5" or "5")
                    return Keyboard.Key.NumpadNum5;
                if (key is "Numpad6" or "6")
                    return Keyboard.Key.NumpadNum6;
                if (key is "Numpad7" or "7")
                    return Keyboard.Key.NumpadNum7;
                if (key is "Numpad8" or "8")
                    return Keyboard.Key.NumpadNum8;
                if (key is "Numpad9" or "9")
                    return Keyboard.Key.NumpadNum9;
                if (key is "." or "NumpadDecimal")
                    return Keyboard.Key.NumpadDecimal;
                if (key is "+" or "NumpadAdd")
                    return Keyboard.Key.NumpadAdd;
                if (key is "-" or "NumpadSubtract")
                    return Keyboard.Key.NumpadSubtract;
                if (key is "*" or "NumpadMultiply")
                    return Keyboard.Key.NumpadMultiply;
                if (key is "/" or "NumpadDivide")
                    return Keyboard.Key.NumpadDivide;
                if (key is "Enter" or "NumpadEnter")
                    return Keyboard.Key.NumpadEnter;
            }

            if (key.Length == 1)
            {
                var c = key[0];
                if (c is >= 'a' and <= 'z')
                    return (Keyboard.Key)((int)Keyboard.Key.A + (c - 'a'));
                if (c is >= 'A' and <= 'Z')
                    return (Keyboard.Key)((int)Keyboard.Key.A + (c - 'A'));
                if (c is >= '0' and <= '9')
                    return (Keyboard.Key)((int)Keyboard.Key.Num0 + (c - '0'));
            }

            if (key.StartsWith('F') && key.Length > 1 && int.TryParse(key[1..], out var fn) && fn is >= 1 and <= 24)
                return (Keyboard.Key)((int)Keyboard.Key.F1 + (fn - 1));

            return Keyboard.Key.Unknown;
        }

        internal static void SetEngineClyde(ClydeWebGL clyde)
    {
        _clyde = clyde;
    }

    /// <summary>Hands the engine-resolved GameController to the rAF bridge so the real engine frame
    /// pipeline (UI/state updates, ticks) runs per browser frame.</summary>
    internal static void SetGameController(object gameController)
    {
        _gameController = gameController;
    }

    private static MethodInfo? _update;
    private static MethodInfo? _input;
    private static MethodInfo? _tick;

    /// <summary>Invoked from JS via DotNet.invokeMethodAsync("SSMV.WebClient", "OnFrame", dt).</summary>
    private static object? _netManagerProxy;

    [JSInvokable]
    public static async Task OnFrame(double dt)
    {
        dt = Math.Max(0, Math.Min(dt, 0.1));
        _frameTime += dt;
        WebProf.Frame(WebProf.OnFrameSlot, true);

        // Main-thread network pump: advances the game handshake/state each frame so the slow render
        // loop doesn't stall the connection. Sequential with GameController.Input (no thread race).
        try
        {
            _netManagerProxy ??= IoCManager.Resolve<Robust.Shared.Network.IClientNetManager>();
            if (_netManagerProxy is Robust.Shared.Network.IClientNetManager net)
                net.ProcessPackets();
        }
        catch
        {
            // IoC not ready yet / graph not built.
        }

        // Drain outbound game frames BEFORE the (slow/fragile) render so the server never times out
        // the client just because software-GL rendering is delayed.
        try
        {
            SSMV.WebClient.Renderer.WebSocketTransport.FlushPendingOutbound();
        }
        catch
        {
        }

        try
        {
            WebProf.Frame(WebProf.EngineSlot, true);
            if (_gameController != null)
            {
                RunEngineFrame();
            }
            else if (_clyde != null)
            {
                _clyde.AdvanceFrame(dt);
            }
            WebProf.Frame(WebProf.EngineSlot, false);
        }
        catch (Exception e)
        {
            System.Console.WriteLine($"[frame] engine frame failed: {e.GetType().Name}: {e.Message}");
        }

        // Yield to the browser event loop between the engine simulation and the (longest) render
        // slice. The whole OnFrame used to run as ONE synchronous wasm call, so the JS main thread
        // never returned to the event loop until the entire frame (engine + render + flush) was done.
        // WebSocket events (inbound pongs, the outbound flush pump in ssmv.webgl.js) can only run
        // while the main thread is free, so every game datagram paid 1-2 full frame dwells on top of
        // the real network RTT -> the web client measured "ping" was inflated to 400-750ms over a
        // ~0ms loopback link (see WebClient/BUGS.md BUG-003). Bound how long inbound datagrams are
        // starved by splitting the frame here; a real event-loop turn also lets the outbound pump
        // flush a ping that was queued during the previous frame.
        // NOTE: if this TaskScheduler fast-paths Task.Yield on a future wasm runtime (no real JS
        // event-loop turn, i.e. the diagnostic ping stays inflated), switch to `await Task.Delay(1)`
        // which forces a real macrotask boundary at a small per-frame cost.
        await Task.Yield();

        if (_clyde != null)
        {
            try
            {
                WebProf.Frame(WebProf.RenderSlot, true);
                _clyde.Render();
                WebProf.Frame(WebProf.RenderSlot, false);
            }
            catch (Exception e)
            {
                System.Console.WriteLine($"[frame] render failed: {e}");
            }
        }

        // Second event-loop turn after the longest slice: inbound datagrams that arrived during the
        // render (e.g. the pong for a ping flushed at the start of this frame) can now be handed to
        // the Lidgren network thread, instead of sitting buffered until this frame fully completes.
        await Task.Yield();

        try
        {
            WebProf.Frame(WebProf.FlushSlot, true);
            await WebGlBridge.FlushAsync();
            WebProf.Frame(WebProf.FlushSlot, false);
        }
        catch (Exception e)
        {
            System.Console.WriteLine($"[frame] flush failed (full stack): {e}");
        }

        WebProf.Frame(WebProf.OnFrameSlot, false);
        WebProf.LogIfDue();

        // Light-FBO self-heal: if per-pixel lighting is in the fallback state after a transient
        // light-pass failure, periodically ask JS to re-create the FBO (it can't self-heal on its
        // own in fallback, because the light pass only runs while lighting is enabled).
        _lightProbeFrames++;
        if (_lightProbeFrames >= 240 && !SSMV.WebClient.Renderer.WebGlBridge.LightingSupported)
        {
            _lightProbeFrames = 0;
            _ = SSMV.WebClient.Renderer.WebGlBridge.ProbeLightingRecoveryAsync();
        }

        // Periodic diagnostics for the wasm memory ceiling (helps attribute residual OOMs).
        _diagFrames++;
        if (_diagFrames % 240 == 1)
        {
            try
            {
                var mem = GC.GetTotalMemory(false);
                System.Console.WriteLine($"[frame] diag frames={_diagFrames} managedBytes={mem} heapMB={mem / (1024 * 1024)} tid={Environment.CurrentManagedThreadId}");
            }
            catch
            {
                // ignore
            }
        }
    }

    /// <summary>Runtime diagnostic for the movement/prediction jitter: captures client tick timing,
    /// prediction state/buffer and the current camera (player-follow) world position. Poll it while
    /// moving to see whether the position oscillates (prediction reset) vs advances smoothly.</summary>
    [JSInvokable]
    public static string GetMoveDiag()
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            var timing = IoCManager.Resolve<Robust.Client.Timing.IClientGameTiming>();
            var gm = IoCManager.Resolve<IClientGameStateManager>();
            var net = IoCManager.Resolve<Robust.Shared.Network.IClientNetManager>();
            var eye = IoCManager.Resolve<Robust.Client.Graphics.IEyeManager>();
            sb.Append("tickRate=").Append(timing.TickRate)
              .Append(" ts=").Append(timing.TimeScale.ToString("F3"))
              .Append(" cur=").Append(timing.CurTick.Value)
              .Append(" lr=").Append(timing.LastRealTick.Value)
              .Append(" lp=").Append(timing.LastProcessedTick.Value)
              .Append(" pred=").Append(timing.InPrediction ? 1 : 0)
              .Append(" sim=").Append(timing.InSimulation ? 1 : 0)
              .Append(" paused=").Append(timing.Paused ? 1 : 0)
              .Append(" predEn=").Append(gm.IsPredictionEnabled ? 1 : 0)
              .Append(" tBuf=").Append(gm.TargetBufferSize)
              .Append(" stBuf=").Append(gm.GetApplicableStateCount())
              .Append(" ping=").Append(net.ServerChannel?.Ping);
            try
            {
                var ep = eye.CurrentEye?.Position;
                if (ep is { } w)
                    sb.Append(" eyeX=").Append(w.Position.X.ToString("F2"))
                      .Append(" eyeY=").Append(w.Position.Y.ToString("F2"));
            }
            catch
            {
            }
        }
        catch (Exception e)
        {
            sb.Append(" ERR=").Append(e.GetType().Name);
        }

        return sb.ToString();
    }

        /// <summary>Runtime diagnostic: deterministically moves an entity client-side by (dx, dy),
        /// forces the sprite-tree update, and scans the tree's stored bounds before/after. Isolates
        /// whether entity movement is reflected in the sprite tree (the click-query data source)
        /// without physics/drift interference.</summary>
        [JSInvokable]
        public static string GetTreeMoveDiag(int uidArg, float dx, float dy)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var spriteTree = entMan.System<Robust.Client.ComponentTrees.SpriteTreeSystem>();
                var uid = new Robust.Shared.GameObjects.EntityUid(uidArg);
                if (!uid.IsValid() || !entMan.EntityExists(uid))
                    return "no-such-entity";

                bool Hits(float cy, float px)
                {
                    var box = new Box2(px - 0.02f, cy - 0.005f, px + 0.02f, cy + 0.005f);
                    foreach (var e in spriteTree.QueryAabb(xformSys.GetMapId(uid), box))
                        if (e.Uid == uid)
                            return true;
                    return false;
                }

                string Scan()
                {
                    var pos = xformSys.GetWorldPosition(uid);
                    var s = new System.Text.StringBuilder();
                    var any = false;
                    for (var d = -1.5f; d <= 1.501f; d += 0.1f)
                    {
                        var hit = Hits(pos.Y + d, pos.X);
                        s.Append(hit ? '^' : '.');
                        any |= hit;
                    }
                    return any ? s.ToString() : "NEVER-HIT";
                }

                var before = xformSys.GetWorldPosition(uid);
                sb.Append($"uid={uid} before=({before.X:F3},{before.Y:F3}) scanBefore=").Append(Scan());

                // Client-side move.
                var xform = entMan.GetComponent<Robust.Shared.GameObjects.TransformComponent>(uid);
                xformSys.SetWorldPosition((uid, xform), before + new System.Numerics.Vector2(dx, dy));
                spriteTree.QueueTreeUpdate(uid, entMan.GetComponent<Robust.Client.GameObjects.SpriteComponent>(uid));
                spriteTree.UpdateTreePositions();

                var after = xformSys.GetWorldPosition(uid);
                sb.Append($" after=({after.X:F3},{after.Y:F3}) scanAfter=").Append(Scan());

                // Also verify a click-style query at the new centre.
                var box = new Box2(after.X - 0.5f, after.Y - 0.5f, after.X + 0.5f, after.Y + 0.5f);
                var found = false;
                foreach (var e in spriteTree.QueryAabb(xformSys.GetMapId(uid), box))
                    if (e.Uid == uid) { found = true; break; }
                sb.Append($" centreQuery={found}");
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message} {e.StackTrace}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: samples the sprite-tree query behaviour for one entity over
        /// time (thin probe boxes at the entity centre, +1m and +2m above) to catch TRANSIENT tree
        /// corruption: reports flips between hit/miss across samples along with per-sample invariant
        /// checks.</summary>
        [JSInvokable]
        public static async Task<string> GetTreeWatchDiag(int uidArg, int samples)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var spriteTree = entMan.System<Robust.Client.ComponentTrees.SpriteTreeSystem>();
                var uid = new Robust.Shared.GameObjects.EntityUid(uidArg);
                if (!uid.IsValid() || !entMan.EntityExists(uid))
                    return "no-such-entity";
                samples = Math.Clamp(samples, 1, 120);

                for (var s = 0; s < samples; s++)
                {
                    var pos = xformSys.GetWorldPosition(uid);
                    var mapId = xformSys.GetMapId(uid);
                    bool Hits(float cy)
                    {
                        var box = new Box2(pos.X - 0.02f, cy - 0.005f, pos.X + 0.02f, cy + 0.005f);
                        foreach (var e in spriteTree.QueryAabb(mapId, box))
                            if (e.Uid == uid)
                                return true;
                        return false;
                    }

                    var c = Hits(pos.Y);
                    var upA = Hits(pos.Y + 0.3f);
                    var upB = Hits(pos.Y + 0.45f);
                    var dnA = Hits(pos.Y - 0.3f);
                    var dnB = Hits(pos.Y - 0.45f);
                    var top = Hits(pos.Y + 0.55f);
                    var bot = Hits(pos.Y - 0.55f);
                    sb.Append($"[{s}] ({pos.X:F2},{pos.Y:F2}) c={(c ? 1 : 0)} +.3={(upA ? 1 : 0)} +.45={(upB ? 1 : 0)}" +
                              $" -.3={(dnA ? 1 : 0)} -.45={(dnB ? 1 : 0)} top={(top ? 1 : 0)} bot={(bot ? 1 : 0)}");
                    if (!c) sb.Append(" <CENTRE-MISS>");
                    if (top) sb.Append(" <TOP-PHANTOM>");
                    if (bot) sb.Append(" <BOT-PHANTOM>");
                    sb.Append(' ');
                    await Task.Delay(100);
                }
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: full serialization of the grid sprite tree's node pool
        /// (index, aabb, child1, child2, parent, height, userdata uid, root) for offline structural
        /// validation of a suspected B2DynamicTree corruption.</summary>
        [JSInvokable]
        public static string GetTreeDumpDiag()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var player = IoCManager.Resolve<Robust.Client.Player.IPlayerManager>().LocalPlayer;
                if (player?.ControlledEntity is not { } ce)
                    return "no-local-player";
                var gridUid = entMan.GetComponent<Robust.Shared.GameObjects.TransformComponent>(ce).GridUid;
                if (gridUid == null || !entMan.TryGetComponent<Robust.Client.ComponentTrees.SpriteTreeComponent>(gridUid, out var treeComp))
                    return "no-grid-tree";

                var tree = treeComp.Tree;
                var b2Field = tree.GetType().GetField("_b2Tree");
                var b2 = b2Field?.GetValue(tree);
                var nodesField = b2!.GetType().GetField("_nodes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var nodesArr = (System.Array)nodesField!.GetValue(b2)!;
                var elemType = nodesArr.GetType().GetElementType()!;
                var fAabb = elemType.GetField("Aabb")!;
                var fChild1 = elemType.GetField("Child1")!;
                var fChild2 = elemType.GetField("Child2")!;
                var fParent = elemType.GetField("Parent")!;
                var fHeight = elemType.GetField("Height")!;
                var fUserData = elemType.GetField("UserData")!;
                var fLeaf = elemType.GetProperty("IsLeaf")!;
                var rootF = b2.GetType().GetField("_root", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                int Pv(object? o) { var v = o?.GetType().GetField("_value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic); return v != null ? (int)v.GetValue(o)! : -1; }

                int ProxyToInt(object? proxy)
                {
                    if (proxy == null) return -1;
                    var v = proxy.GetType().GetField("_value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    return v != null ? (int)v.GetValue(proxy)! : -1;
                }

                sb.Append($"root={Pv(rootF.GetValue(b2))} cap={nodesArr.Length};");
                var lookupField = tree.GetType().GetField("_nodeLookup", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var lookup = (System.Collections.IDictionary)lookupField!.GetValue(tree)!;
                var proxyByUid = new System.Collections.Generic.Dictionary<int, int>();
                foreach (System.Collections.DictionaryEntry de in lookup)
                {
                    var uidObj = de.Key.GetType().GetProperty("Uid")?.GetValue(de.Key);
                    var uidV = uidObj?.GetType().GetField("Id");
                    var uid = uidV != null ? (int)uidV.GetValue(uidObj)! : -1;
                    proxyByUid[uid] = ProxyToInt(de.Value);
                }
                sb.Append("lookup:");
                foreach (var kv in proxyByUid)
                    sb.Append($" {kv.Key}:{kv.Value}");
                sb.Append(";nodes:");
                for (var i = 0; i < nodesArr.Length; i++)
                {
                    var n = nodesArr.GetValue(i)!;
                    var h = (short)fHeight.GetValue(n)!;
                    if (h < 0)
                        continue; // free node
                    var isLeaf = (bool)fLeaf.GetValue(n)!;
                    var udUid = -1;
                    if (isLeaf)
                    {
                        var ud = fUserData.GetValue(n);
                        var uidObj = ud?.GetType().GetProperty("Uid")?.GetValue(ud);
                        var uidV = uidObj?.GetType().GetField("Id");
                        udUid = uidV != null ? (int)uidV.GetValue(uidObj)! : -1;
                    }
                    sb.Append($" {i}|{fAabb.GetValue(n)}|{Pv(fChild1.GetValue(n))}|{Pv(fChild2.GetValue(n))}|{Pv(fParent.GetValue(n))}|{h}|{udUid}");
                }
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: position-independent click-map integrity check. Finds the
        /// nearest SheetPlastic to the player and dumps its layer's RSI state, the click-map atlas
        /// offset, the renderer's atlas region for the same state, and the click-map cell contents —
        /// so per-boot RSI/atlas corruption (wrong offsets, wrong cell art) is directly visible.</summary>
        [JSInvokable]
        public static string GetPlasticCellDiag()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var player = IoCManager.Resolve<Robust.Client.Player.IPlayerManager>().LocalPlayer;
                if (player?.ControlledEntity is not { } ce)
                    return "no-local-player";

                var playerPos = xformSys.GetWorldPosition(ce);
                Robust.Shared.GameObjects.EntityUid? nearest = null;
                var nearestD = float.MaxValue;
                var q = entMan.EntityQueryEnumerator<Robust.Client.GameObjects.SpriteComponent,
                    Robust.Shared.GameObjects.TransformComponent,
                    Robust.Shared.GameObjects.MetaDataComponent>();
                while (q.MoveNext(out var u, out var _s, out var xf, out var m))
                {
                    var pid = m.EntityPrototype?.ID ?? "";
                    if (!pid.Contains("SheetPlastic", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var p = xformSys.GetWorldPosition(u);
                    var d = System.Numerics.Vector2.DistanceSquared(p, playerPos);
                    if (d < nearestD)
                    {
                        nearestD = d;
                        nearest = u;
                    }
                }

                if (nearest == null)
                    return "no-plastic";

                var sprite = entMan.GetComponent<Robust.Client.GameObjects.SpriteComponent>(nearest.Value);
                var clickMaps = IoCManager.Resolve<Content.Client.Clickable.IClickMapManager>();
                var li = 0;
                foreach (var layer in sprite.AllLayers)
                {
                    if (layer is not Robust.Client.GameObjects.SpriteComponent.Layer l)
                        continue;
                    if (l.ActualRsi is not { } rsi || !rsi.TryGetState(l.State, out var rsiState))
                        continue;

                    var dir = Robust.Client.GameObjects.SpriteComponent.Layer.GetDirection(
                        rsiState.RsiDirections, Angle.Zero);
                    sb.Append($" uid={nearest} protoOk st={l.State}({rsiState.Size.X}x{rsiState.Size.Y}) dir={dir} frame={l.AnimationFrame}");
                    if (clickMaps.TryDiagOffset(rsi, l.State, dir, l.AnimationFrame, out var off, out var atlasSize))
                        sb.Append($" cmOffset={off}");
                    var frameTex = rsiState.GetFrame(dir, l.AnimationFrame);
                    if (frameTex is Robust.Client.Graphics.AtlasTexture fat)
                    {
                        var fsrc = fat.SourceTexture;
                        var fn = fat.NormalizedSubRegion;
                        sb.Append($" renderRegion=[{fn.Left * fsrc.Width:F0},{fn.Top * fsrc.Height:F0}-" +
                                  $"{fn.Right * fsrc.Width:F0},{fn.Bottom * fsrc.Height:F0}] src={fsrc.Width}x{fsrc.Height}");
                    }
                    sb.Append(" cell=").Append(clickMaps.DiagDumpCell(rsi, l.State, dir, l.AnimationFrame));
                    li++;
                    if (li >= 1) break;
                }

                if (li == 0)
                    sb.Append(" no-rsi-layer");
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: audits the REAL grid sprite tree in the running game — for
        /// every stored proxy, query the tree with its own stored AABB (local space, no conversion) and
        /// verify the proxy is returned. Reports the number of self-query failures and examples, which
        /// isolates B2 traversal defects on the live tree from data problems.</summary>
        [JSInvokable]
        public static string TreeAuditDiag()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var player = IoCManager.Resolve<Robust.Client.Player.IPlayerManager>().LocalPlayer;
                if (player?.ControlledEntity is not { } ce)
                    return "no-local-player";
                var gridUid = entMan.GetComponent<Robust.Shared.GameObjects.TransformComponent>(ce).GridUid;
                if (gridUid == null || !entMan.TryGetComponent<Robust.Client.ComponentTrees.SpriteTreeComponent>(gridUid, out var treeComp))
                    return "no-grid-tree";

                var tree = treeComp.Tree;
                var nodeLookupField = tree.GetType().GetField("_nodeLookup",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var lookup = nodeLookupField?.GetValue(tree) as System.Collections.IDictionary;
                if (lookup == null)
                    return "no-lookup";

                var total = 0;
                var failed = 0;
                var examples = "";
                foreach (System.Collections.DictionaryEntry de in lookup)
                {
                    total++;
                    var entry = de.Key;
                    var proxy = de.Value;
                    var b2Field = tree.GetType().GetField("_b2Tree");
                    var b2 = b2Field?.GetValue(tree);
                    var getFat = b2?.GetType().GetMethod("GetFatAabb");
                    var aabbObj = getFat?.Invoke(b2, new object?[] { proxy });
                    if (aabbObj is not Box2 box)
                        continue;

                    var found = false;
                    foreach (var other in tree.QueryAabb(box))
                    {
                        var otherUidProp = other.GetType().GetProperty("Uid");
                        var thisUidProp = entry.GetType().GetProperty("Uid");
                        if (otherUidProp?.GetValue(other) is Robust.Shared.GameObjects.EntityUid ou &&
                            thisUidProp?.GetValue(entry) is Robust.Shared.GameObjects.EntityUid tu &&
                            ou == tu)
                        {
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        failed++;
                        if (examples.Length < 400)
                        {
                            var u = entry.GetType().GetProperty("Uid")?.GetValue(entry);
                            var proto = entMan.TryGetComponent<Robust.Shared.GameObjects.MetaDataComponent>((Robust.Shared.GameObjects.EntityUid)u!, out var m)
                                ? m.EntityPrototype?.ID ?? "?" : "?";
                            examples += $" [{proto} box={box}]";
                        }
                    }
                }

                sb.Append($"proxies={total} selfQueryFailures={failed}{examples}");
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: self-test of Robust.Shared.Physics.DynamicTree (the B2 dynamic
        /// AABB tree the sprite tree uses) inside the wasm runtime. Builds a synthetic tree of known
        /// non-overlapping boxes, queries each box, moves proxies around, and re-verifies. Any mismatch
        /// between the stored box and the query result indicates a wasm-AOT codegen or logic defect in
        /// the tree, which would corrupt click/lookup queries.</summary>
        [JSInvokable]
        public static string TreeSelfTest()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                const int N = 400;
                var boxes = new Box2[N];
                // Dynamic extract (like the game's CalculateBounds): reads the CURRENT stored box.
                // Start the node pool SMALL so it must Expand (Array.Resize) as proxies are added —
                // the game's sprite tree grows past its initial capacity, unlike earlier self-tests.
                var tree = new Robust.Shared.Physics.DynamicTree<int>((in int item) => boxes[item], capacity: 64);

                for (var i = 0; i < N; i++)
                {
                    boxes[i] = new Box2(i % 40 - 0.45f, i / 40 - 0.45f, i % 40 + 0.45f, i / 40 + 0.45f);
                    tree.Add(i, boxes[i]);
                }

                var failures = 0;
                for (var i = 0; i < N; i++)
                {
                    var found = false;
                    foreach (var item in tree.QueryAabb(boxes[i]))
                        if (item == i)
                            found = true;
                    if (!found)
                        failures++;
                }

                sb.Append($"initial: {N - failures}/{N} found");

                // Move 100 proxies elsewhere and re-verify.
                var rnd = new System.Random(1234);
                var moveFail = 0;
                for (var m = 0; m < 100; m++)
                {
                    var i = rnd.Next(N);
                    var nx = rnd.Next(0, 40);
                    var ny = rnd.Next(0, N / 40);
                    boxes[i] = new Box2(nx - 0.45f, ny - 0.45f, nx + 0.45f, ny + 0.45f);
                    tree.Update(i, boxes[i]);
                }

                for (var i = 0; i < N; i++)
                {
                    var found = false;
                    foreach (var item in tree.QueryAabb(boxes[i]))
                        if (item == i)
                            found = true;
                    if (!found)
                        moveFail++;
                }

                sb.Append($"; after 100 moves: {N - moveFail}/{N} found");

                // Query points at each box centre (like the click query does).
                var pointFail = 0;
                for (var i = 0; i < N; i++)
                {
                    var found = false;
                    var c = boxes[i].Center;
                    foreach (var item in tree.QueryAabb(new Box2(c - new System.Numerics.Vector2(0.4f), c + new System.Numerics.Vector2(0.4f))))
                        if (item == i)
                            found = true;
                    if (!found)
                        pointFail++;
                }

                sb.Append($"; small-box queries: {N - pointFail}/{N} found");

                // Same test but with a tree element type that CONTAINS MANAGED REFERENCES (like the
                // game's ComponentTreeEntry<SpriteComponent>) — a wasm-AOT stride/interior-pointer
                // defect would only manifest for this layout, not for plain int.
                var boxes2 = new Box2[N];
                var objs = new RefItem[N];
                var tree2 = new Robust.Shared.Physics.DynamicTree<RefItem>((in RefItem item) => boxes2[item.Id], capacity: 64);
                for (var i = 0; i < N; i++)
                {
                    boxes2[i] = new Box2(i % 40 - 0.45f, i / 40 - 0.45f, i % 40 + 0.45f, i / 40 + 0.45f);
                    objs[i] = new RefItem(i, new object(), new object());
                    tree2.Add(objs[i], boxes2[i]);
                }

                var refFail = 0;
                for (var i = 0; i < N; i++)
                {
                    var found = false;
                    foreach (var item in tree2.QueryAabb(boxes2[i]))
                        if (item.Id == i)
                            found = true;
                    if (!found)
                        refFail++;
                }

                sb.Append($"; refItem tree: {N - refFail}/{N} found");

                // Move 100 and re-verify (exercises MoveProxy with the managed-ref layout).
                for (var m = 0; m < 100; m++)
                {
                    var i = rnd.Next(N);
                    var nx = rnd.Next(0, 40);
                    var ny = rnd.Next(0, N / 40);
                    boxes2[i] = new Box2(nx - 0.45f, ny - 0.45f, nx + 0.45f, ny + 0.45f);
                    tree2.Update(objs[i], boxes2[i]);
                }

                var refMoveFail = 0;
                for (var i = 0; i < N; i++)
                {
                    var found = false;
                    foreach (var item in tree2.QueryAabb(boxes2[i]))
                        if (item.Id == i)
                            found = true;
                    if (!found)
                        refMoveFail++;
                }

                sb.Append($"; refItem after moves: {N - refMoveFail}/{N} found");
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        private sealed class RefItem
        {
            public readonly int Id;
            public readonly object? A;
            public readonly object? B;

            public RefItem(int id, object? a, object? b)
            {
                Id = id;
                A = a;
                B = b;
            }
        }

        /// <summary>Runtime diagnostic: inspects an entity's sprite-tree membership, reports the tree's
        /// stored bounds (thin-box scan) BEFORE, forces QueueTreeUpdate + UpdateTreePositions, and scans
        /// again AFTER. Confirms whether stale sprite-tree bounds cause click-registration failures and
        /// whether a forced tree update repairs them.</summary>
        [JSInvokable]
        public static string GetTreeFixDiag(int uidArg)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var spriteTree = entMan.System<Robust.Client.ComponentTrees.SpriteTreeSystem>();
                var uid = new Robust.Shared.GameObjects.EntityUid(uidArg);
                if (!uid.IsValid() || !entMan.EntityExists(uid))
                    return "no-such-entity";

                var pos = xformSys.GetWorldPosition(uid);
                var mapId = xformSys.GetMapId(uid);
                var sprite = entMan.GetComponent<Robust.Client.GameObjects.SpriteComponent>(uid);

                bool Hits(float cy)
                {
                    var box = new Box2(pos.X - 0.02f, cy - 0.005f, pos.X + 0.02f, cy + 0.005f);
                    foreach (var e in spriteTree.QueryAabb(mapId, box))
                        if (e.Uid == uid)
                            return true;
                    return false;
                }

                string Scan()
                {
                    var s = new System.Text.StringBuilder();
                    var any = false;
                    for (var dy = -2.0f; dy <= 2.001f; dy += 0.1f)
                    {
                        var hit = Hits(pos.Y + dy);
                        s.Append(hit ? '^' : '.');
                        any |= hit;
                    }
                    return any ? s.ToString() : "NEVER-HIT";
                }

                sb.Append($"tid={Environment.CurrentManagedThreadId} ");
                sb.Append($"uid={uid} world=({pos.X:F3},{pos.Y:F3}) treeUid={sprite.TreeUid}" +
                          $" queued={sprite.TreeUpdateQueued} addToTree={sprite.AddToTree}" +
                          $" visible={sprite.Visible} occluded={sprite.ContainerOccluded}" +
                          $" layers={sprite.Layers.Count} inTree={sprite.Tree != null}");

                // Cached bounds state (the value ExtractAabb will actually use at tree-update time).
                var boundsDirtyField = typeof(Robust.Client.GameObjects.SpriteComponent).GetField("BoundsDirty",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                var boundsField = typeof(Robust.Client.GameObjects.SpriteComponent).GetField("_bounds",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                sb.Append($" spriteBoundsDirty={boundsDirtyField?.GetValue(sprite)} spriteBounds={boundsField?.GetValue(sprite)}");
                var li = 0;
                foreach (var layer in sprite.Layers)
                {
                    var lBoundsDirty = typeof(Robust.Client.GameObjects.SpriteComponent.Layer).GetField("BoundsDirty",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?
                        .GetValue(layer);
                    var lBounds = typeof(Robust.Client.GameObjects.SpriteComponent.Layer).GetField("Bounds",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?
                        .GetValue(layer);
                    var drawn = typeof(Robust.Client.GameObjects.SpriteComponent.Layer).GetField("Drawn",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?
                        .GetValue(layer);
                    sb.Append($" [L{li}] drawn={drawn} dirty={lBoundsDirty} bounds={lBounds}" +
                              $" tex={layer.Texture?.Width ?? -1}x{layer.Texture?.Height ?? -1}" +
                              $" rsi={(layer.ActualRsi?.Path.ToString() ?? "null")} st={layer.State}" +
                              $" actual={(layer.ActualState != null)}");
                    li++;
                    if (li > 4) break;
                }
                sb.Append(';');
                sb.Append(" before=").Append(Scan());

                // Measure the world->grid-local conversion the tree queries actually use.
                try
                {
                    var treeUid = sprite.TreeUid;
                    if (treeUid is { } tu)
                    {
                        var worldM = xformSys.GetWorldMatrix(tu);
                        var invM = xformSys.GetInvWorldMatrix(tu);
                        sb.Append($" gridWorldM=({worldM.M11:F2},{worldM.M12:F2},{worldM.M21:F2},{worldM.M22:F2},{worldM.M31:F2},{worldM.M32:F2})" +
                                  $" invM=({invM.M11:F2},{invM.M12:F2},{invM.M21:F2},{invM.M22:F2},{invM.M31:F2},{invM.M32:F2})");
                        var sampleWorldTop = new Box2(pos.X - 0.02f, pos.Y + 2.0f - 0.005f, pos.X + 0.02f, pos.Y + 2.0f + 0.005f);
                        var convertedTop = invM.TransformBox(sampleWorldTop);
                        sb.Append($" thinBox@dy+2 conv={convertedTop}");
                        var hitTop = false;
                        foreach (var e in spriteTree.QueryAabb(mapId, sampleWorldTop))
                            if (e.Uid == uid) { hitTop = true; break; }
                        sb.Append($" hitTop={hitTop}");
                    }
                }
                catch (Exception e4)
                {
                    sb.Append($" mtxErr={e4.GetType().Name}:{e4.Message}");
                }

                // Compare the sprite's own Tree reference against the grid's actual queryable tree.
                try
                {
                    if (sprite.TreeUid is { } tu && entMan.TryGetComponent<Robust.Client.ComponentTrees.SpriteTreeComponent>(tu, out var treeComp))
                    {
                        var same = ReferenceEquals(treeComp.Tree, sprite.Tree);
                        sb.Append($" gridTreeSameRef={same}");
                        if (!same && sprite.Tree != null)
                        {
                            // Scan the sprite's OWN (possibly orphaned) tree directly.
                            var orphans = 0;
                            var orphAny = false;
                            for (var dy = -2.0f; dy <= 2.001f; dy += 0.1f)
                            {
                                var box = new Box2(pos.X - 0.02f, pos.Y + dy - 0.005f, pos.X + 0.02f, pos.Y + dy + 0.005f);
                                var hit = false;
                                foreach (var e in sprite.Tree.QueryAabb(box))
                                    if (e.Uid == uid) { hit = true; break; }
                                if (hit) { orphAny = true; orphans++; }
                            }
                            sb.Append($" orphanTreeHit={orphAny} count={orphans}");
                        }
                    }
                    else
                    {
                        sb.Append($" noTreeCompOn={sprite.TreeUid}");
                    }
                }
                catch (Exception e3)
                {
                    sb.Append($" treeCmpErr={e3.GetType().Name}");
                }

                DumpProxies(sb, sprite, "proxiesBefore");

                spriteTree.QueueTreeUpdate(uid, sprite);
                spriteTree.UpdateTreePositions();
                sb.Append(" after=").Append(Scan());
                sb.Append($" queuedNow={sprite.TreeUpdateQueued} treeUidNow={sprite.TreeUid}");
                DumpProxies(sb, sprite, "proxiesAfter");
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message} {e.StackTrace}");
            }
            return sb.ToString();
        }

        private static void DumpProxies(System.Text.StringBuilder sb,
            Robust.Client.GameObjects.SpriteComponent sprite, string label)
        {
            try
            {
                if (sprite.Tree == null)
                {
                    sb.Append($" {label}=none;");
                    return;
                }

                var tree = sprite.Tree;
                var nodeLookupField = tree.GetType().GetField("_nodeLookup",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var lookup = nodeLookupField?.GetValue(tree) as
                    System.Collections.IDictionary;
                if (lookup == null)
                {
                    sb.Append($" {label}=unavailable;");
                    return;
                }

                var mine = 0;
                var total = 0;
                var b2Field = tree.GetType().GetField("_b2Tree");
                var b2 = b2Field?.GetValue(tree);
                var getFat = b2?.GetType().GetMethod("GetFatAabb");
                foreach (System.Collections.DictionaryEntry de in lookup)
                {
                    total++;
                    var entry = de.Key;
                    var uidProp = entry.GetType().GetProperty("Uid");
                    if (uidProp?.GetValue(entry) is not Robust.Shared.GameObjects.EntityUid eUid ||
                        eUid != sprite.Owner)
                        continue;

                    mine++;
                    var proxy = de.Value;
                    var aabbObj = getFat?.Invoke(b2, new object?[] { proxy });
                    sb.Append($" {label}[{mine}]proxy={proxy} aabb={aabbObj}");
                }

                sb.Append($" ({mine}/{total} proxies);");

                // Full internal-node invariant check: every internal node's aabb/height must equal the
                // union/height of its children, otherwise the tree traversal is inconsistent with its
                // leaf data and queries miss/phantom-hit entities.
                if (b2 != null)
                {
                    var nodesField = b2.GetType().GetField("_nodes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    var nodesArr = nodesField?.GetValue(b2) as System.Array;
                    if (nodesArr != null)
                    {
                        var elemType = nodesArr.GetType().GetElementType()!;
                        var fAabb = elemType.GetField("Aabb");
                        var fChild1 = elemType.GetField("Child1");
                        var fChild2 = elemType.GetField("Child2");
                        var fHeight = elemType.GetField("Height");
                        var fLeaf = elemType.GetProperty("IsLeaf");
                        var rootF = b2.GetType().GetField("_root", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        int ProxyToInt(object? proxy)
                        {
                            if (proxy == null) return -1;
                            var v = proxy.GetType().GetField("_value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                            return v != null ? (int)v.GetValue(proxy)! : -1;
                        }
                        var rootVal = rootF != null ? ProxyToInt(rootF.GetValue(b2)) : -1;

                        int Walk(int idx, ref int bad, ref string badText)
                        {
                            if (idx < 0 || idx >= nodesArr.Length) return -1000;
                            var n = nodesArr.GetValue(idx)!;
                            var isLeaf = (bool)(fLeaf?.GetValue(n) ?? false);
                            var h = (short)(fHeight?.GetValue(n) ?? (short)0);
                            if (isLeaf)
                                return 0;

                            var c1 = ProxyToInt(fChild1?.GetValue(n));
                            var c2 = ProxyToInt(fChild2?.GetValue(n));
                            var h1 = Walk(c1, ref bad, ref badText);
                            var h2 = Walk(c2, ref bad, ref badText);
                            var a1 = (Box2)fAabb?.GetValue(nodesArr.GetValue(c1)!)!;
                            var a2 = (Box2)fAabb?.GetValue(nodesArr.GetValue(c2)!)!;
                            var expected = a1.Union(a2);
                            var actual = (Box2)fAabb?.GetValue(n)!;
                            var hExp = (short)(Math.Max(h1, h2) + 1);
                            if (actual != expected || h != hExp)
                            {
                                bad++;
                                if (badText.Length < 500)
                                    badText += $" [n{idx} aabb={actual} want={expected} h={h} want={hExp} c1={c1} c2={c2}]";
                            }
                            return Math.Max(h1, h2) + 1;
                        }

                        var bad = 0;
                        var badText = "";
                        _ = Walk(rootVal, ref bad, ref badText);
                        sb.Append($" {label}INVARS bad={bad} root={rootVal}{badText};");

                        // Enumerate ALL leaves in the node pool (including any leaked/orphaned proxies
                        // that are no longer in _nodeLookup) and compare counts; report leaves whose
                        // UserData resolves to the audited entity but that are not its live proxy.
                        var fUserData = elemType.GetField("UserData");
                        var leafCount = 0;
                        var orphanForEntity = 0;
                        var lookupKeys = new System.Collections.Generic.HashSet<int>();
                        foreach (System.Collections.DictionaryEntry de in lookup)
                        {
                            var kUid = de.Key.GetType().GetProperty("Uid")?.GetValue(de.Key);
                            var kV = kUid?.GetType().GetField("_value") is System.Reflection.FieldInfo kf ? kf : kUid?.GetType().GetField("Id");
                            var kInt = kV != null ? (int)kV.GetValue(kUid)! : -1;
                            lookupKeys.Add(kInt);
                        }

                        for (var i = 0; i < nodesArr.Length; i++)
                        {
                            var n = nodesArr.GetValue(i)!;
                            var isLeaf = (bool)(fLeaf?.GetValue(n) ?? false);
                            if (!isLeaf) continue;
                            leafCount++;
                            var ud = fUserData?.GetValue(n);
                            // UserData is a ComponentTreeEntry<SpriteComponent>; get its Uid.
                            var udUidObj = ud?.GetType().GetProperty("Uid")?.GetValue(ud);
                            var udUid = -1;
                            if (udUidObj != null)
                            {
                                var vF = udUidObj.GetType().GetField("_value") is System.Reflection.FieldInfo vf2 ? vf2 : udUidObj.GetType().GetField("Id");
                                udUid = vF != null ? (int)vF.GetValue(udUidObj)! : -1;
                            }

                            if (udUid == sprite.Owner.Id && !lookupKeys.Contains(i))
                            {
                                orphanForEntity++;
                                var aabbObj2 = fAabb?.GetValue(n);
                                if (orphanForEntity <= 3)
                                    sb.Append($" ORPHAN[i={i} aabb={aabbObj2}]");
                            }
                        }

                        sb.Append($" {label}leaves={leafCount} lookup={total} orphansForEntity={orphanForEntity};");
                    }
                }
            }
            catch (Exception e)
            {
                sb.Append($" {label}=ERR({e.GetType().Name}: {e.Message});");
            }
        }

        /// <summary>Runtime diagnostic: maps the sprite-tree's STORED AABB for an entity by scanning
        /// thin QueryAabb boxes around its true world position and marking where the tree still returns
        /// it. A mismatch against the true position means the tree bounds are stale/wrong (clicks then
        /// only register where the stale bounds overlap the 1x1 click query box).</summary>
        [JSInvokable]
        public static string GetTreeBoundsDiag(int uidArg)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var spriteTree = entMan.System<Robust.Client.ComponentTrees.SpriteTreeSystem>();
                var uid = new Robust.Shared.GameObjects.EntityUid(uidArg);
                if (!uid.IsValid() || !entMan.EntityExists(uid))
                    return "no-such-entity";

                var pos = xformSys.GetWorldPosition(uid);
                var mapId = xformSys.GetMapId(uid);
                sb.Append($"uid={uid} world=({pos.X:F3},{pos.Y:F3})");

                bool Hits(float cx, float cy, float hw, float hh)
                {
                    var box = new Box2(cx - hw, cy - hh, cx + hw, cy + hh);
                    foreach (var e in spriteTree.QueryAabb(mapId, box))
                        if (e.Uid == uid)
                            return true;
                    return false;
                }

                sb.Append(" vert(-2..+2m step .05 from centre): ");
                for (var dy = -2.0f; dy <= 2.001f; dy += 0.05f)
                    sb.Append(Hits(pos.X, pos.Y + dy, 0.02f, 0.005f) ? '^' : '.');

                sb.Append(" horiz: ");
                for (var dx = -2.0f; dx <= 2.001f; dx += 0.05f)
                    sb.Append(Hits(pos.X + dx, pos.Y, 0.005f, 0.02f) ? '^' : '.');
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: replicates ClickableSystem.CheckClick for the entity under the
        /// given screen point, dumping every intermediate (sprite local pos, per-layer state, direction,
        /// animation frame, sampled image position, click-map atlas offset, occlusion result, and the
        /// atlas region the RENDERER uses for the same layer) so click-vs-render mismatch is measurable.
        /// </summary>
        [JSInvokable]
        public static string GetClickMapDiag(double x, double y)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var ui = IoCManager.Resolve<Robust.Client.UserInterface.IUserInterfaceManagerInternal>();
                var scr = new Robust.Shared.Map.ScreenCoordinates(
                    new System.Numerics.Vector2((float)x, (float)y), new WindowId(1));
                var control = ui.MouseGetControl(scr);
                sb.Append($"control={control?.GetType().Name ?? "none"}");
                if (control is not Robust.Client.UserInterface.CustomControls.IViewportControl vp)
                {
                    sb.Append(" (not viewport)");
                    return sb.ToString();
                }

                var map = vp.ScreenToMap(scr.Position);
                sb.Append($" map=({map.Position.X:F3},{map.Position.Y:F3}) mapId={map.MapId}");
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var gps = IoCManager.Resolve<IStateManager>().CurrentState as Content.Client.Gameplay.GameplayStateBase;
                var uid = gps?.GetClickedEntity(map);
                sb.Append($" ent={uid?.ToString() ?? "none"}");

                // Run the REAL CheckClick on every entity the click query would consider, plus our
                // replicated intermediates, so a divergence between the two is directly visible.
                var clickables = entMan.System<Content.Client.Clickable.ClickableSystem>();
                var spriteTree = entMan.System<Robust.Client.ComponentTrees.SpriteTreeSystem>();
                var curEye = IoCManager.Resolve<Robust.Client.Graphics.IEyeManager>().CurrentEye;
                if (curEye != null)
                {
                    var treeEnts = spriteTree.QueryAabb(map.MapId,
                        Robust.Shared.Maths.Box2.CenteredAround(map.Position, new System.Numerics.Vector2(1, 1)));
                    var n = 0;
                    foreach (var te in treeEnts)
                    {
                        if (n++ > 20) break;
                        var realOk = clickables.CheckClick((te.Uid, null, te.Component, te.Transform),
                            map.Position, curEye, true, out var dd, out var ro, out var bot);
                        var snapPos = te.Transform != null
                            ? entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>()
                                .GetWorldPosition(te.Transform)
                            : default;
                        var livePos = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>()
                            .GetWorldPosition(te.Uid);
                        var liveXform = entMan.GetComponent<Robust.Shared.GameObjects.TransformComponent>(te.Uid);
                        var sameRef = ReferenceEquals(te.Transform, liveXform);
                        sb.Append($" q[{entMan.GetComponent<Robust.Shared.GameObjects.MetaDataComponent>(te.Uid).EntityPrototype?.ID ?? "?"}#{te.Uid}" +
                                  $" real={realOk} snap=({snapPos.X:F2},{snapPos.Y:F2}) live=({livePos.X:F2},{livePos.Y:F2})" +
                                  $" sameXformRef={sameRef}]");
                    }
                    sb.Append($" queried={n}");
                }

                if (uid == null)
                {
                    // No clickable entity resolved here — still probe the nearest plastic-like entity
                    // so we can see WHY (real CheckClick vs click-map sampling at several tex points).
                    var xformSys0 = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                    Robust.Shared.GameObjects.EntityUid? nearest = null;
                    var nearestD = float.MaxValue;
                    var q0 = entMan.EntityQueryEnumerator<Robust.Client.GameObjects.SpriteComponent,
                        Robust.Shared.GameObjects.TransformComponent,
                        Robust.Shared.GameObjects.MetaDataComponent>();
                    while (q0.MoveNext(out var u0, out var _s0, out var xf0, out var m0))
                    {
                        var pid = m0.EntityPrototype?.ID ?? "";
                        if (!pid.Contains("SheetPlastic", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var p0 = xformSys0.GetWorldPosition(u0);
                        var d0 = System.Numerics.Vector2.DistanceSquared(p0, map.Position);
                        if (d0 < nearestD && d0 < 9f)
                        {
                            nearestD = d0;
                            nearest = u0;
                        }
                    }

                    if (nearest != null)
                        uid = nearest;
                    else
                        return sb.ToString();
                    sb.Append($" probing-nearest=#{uid}");
                }

                var sprite = entMan.GetComponent<Robust.Client.GameObjects.SpriteComponent>(uid.Value);
                var xform = entMan.GetComponent<Robust.Shared.GameObjects.TransformComponent>(uid.Value);
                var transforms = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var sprites = entMan.System<Robust.Client.GameObjects.SpriteSystem>();
                var clickMaps = IoCManager.Resolve<Content.Client.Clickable.IClickMapManager>();
                var eye = IoCManager.Resolve<Robust.Client.Graphics.IEyeManager>().CurrentEye;
                var worldPos = map.Position;

                var (spritePos, spriteRot) = transforms.GetWorldPositionRotation(xform);
                var relativeRotation = (spriteRot + (eye?.Rotation ?? Angle.Zero)).Reduced().FlipPositive();
                sb.Append($" relRot={relativeRotation.Theta:F3}");

                System.Numerics.Matrix3x2.Invert(sprite.LocalMatrix, out var invSpriteMatrix);
                var cardinalSnapping = sprite.SnapCardinals ? relativeRotation.GetCardinalDir().ToAngle() : Angle.Zero;
                var entityXform = Matrix3Helpers.CreateInverseTransform(
                    spritePos, sprite.NoRotation ? -(eye?.Rotation ?? Angle.Zero) : spriteRot - cardinalSnapping);
                var localPos = System.Numerics.Vector2.Transform(
                    System.Numerics.Vector2.Transform(worldPos, entityXform), invSpriteMatrix);
                sb.Append($" localPos=({localPos.X:F3},{localPos.Y:F3}) rsi={sprite.BaseRSI?.Path}");

                var ppm = Robust.Client.Graphics.EyeManager.PixelsPerMeter;
                var idx = 0;
                foreach (var layer in sprite.AllLayers)
                {
                    sb.Append($" [L{idx}]");
                    idx++;
                    if (layer is not Robust.Client.GameObjects.SpriteComponent.Layer l ||
                        !sprites.IsVisible(l))
                    {
                        sb.Append(" hidden");
                        continue;
                    }

                    if (l.Texture != null)
                    {
                        var imagePos = (Vector2i)(localPos * ppm *
                            new System.Numerics.Vector2(1, -1) + l.Texture.Size / 2f);
                        sb.Append($" tex={l.Texture.GetType().Name}({l.Texture.Width}x{l.Texture.Height})" +
                                  $" imgPos={imagePos} occl={clickMaps.IsOccluding(l.Texture, imagePos)}");
                        if (l.Texture is Robust.Client.Graphics.AtlasTexture at)
                        {
                            var src = at.SourceTexture;
                            var n = at.NormalizedSubRegion;
                            sb.Append($" region=[{n.Left * src.Width:F0},{n.Top * src.Height:F0}-" +
                                      $"{n.Right * src.Width:F0},{n.Bottom * src.Height:F0}]");
                        }
                    }

                    if (l.ActualRsi is not { } rsi || !rsi.TryGetState(l.State, out var rsiState))
                    {
                        sb.Append(" noRsiState");
                        continue;
                    }

                    var dir = Robust.Client.GameObjects.SpriteComponent.Layer.GetDirection(
                        rsiState.RsiDirections, relativeRotation);
                    l.GetLayerDrawMatrix(dir, out var matrix);
                    System.Numerics.Matrix3x2.Invert(matrix, out var inverseMatrix);
                    var layerLocal = System.Numerics.Vector2.Transform(localPos, inverseMatrix);
                    var layerImagePos = (Vector2i)(layerLocal * ppm *
                        new System.Numerics.Vector2(1, -1) + rsiState.Size / 2f);
                    dir = dir.OffsetRsiDir(l.DirOffset);

                    var occl = clickMaps.IsOccluding(l.ActualRsi, l.State, dir, l.AnimationFrame, layerImagePos);
                    sb.Append($" st={l.State}({rsiState.Size.X}x{rsiState.Size.Y}) dir={dir} frame={l.AnimationFrame}" +
                              $" imgPos={layerImagePos} occl={occl}");

                    // Probe the click map at fixed tex points to compare with the cell dump.
                    sb.Append(" probes:");
                    foreach (var (px, py) in new[] { (8, 8), (16, 8), (22, 8), (8, 16), (16, 16), (8, 21), (22, 21), (16, 24), (16, 28) })
                        sb.Append($" ({px},{py})={clickMaps.IsOccluding(l.ActualRsi, l.State, dir, l.AnimationFrame, new Vector2i(px, py))}");
                    if (clickMaps.TryDiagOffset(
                            l.ActualRsi, l.State, dir, l.AnimationFrame, out var off, out var atlasSize))
                    {
                        sb.Append($" cmOffset={off} atlas={atlasSize.X}x{atlasSize.Y}" +
                                  $" cmSampleAbs=({layerImagePos.X + off.X},{layerImagePos.Y + off.Y})");
                    }

                    // The atlas region the RENDER path resolves for the same state/dir/frame.
                    var frameTex = rsiState.GetFrame(dir, l.AnimationFrame);
                    if (frameTex is Robust.Client.Graphics.AtlasTexture fat)
                    {
                        var fsrc = fat.SourceTexture;
                        var fn = fat.NormalizedSubRegion;
                        sb.Append($" renderRegion=[{fn.Left * fsrc.Width:F0},{fn.Top * fsrc.Height:F0}-" +
                                  $"{fn.Right * fsrc.Width:F0},{fn.Bottom * fsrc.Height:F0}] src={fsrc.Width}x{fsrc.Height}");
                    }
                    else
                    {
                        sb.Append($" renderTex={frameTex?.GetType().Name ?? "null"}");
                    }

                    sb.Append(" cell=").Append(clickMaps.DiagDumpCell(l.ActualRsi, l.State, dir, l.AnimationFrame));
                }
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: runs the real world-click pipeline for a screen point
        /// (UI hit test → ScreenToMap → clickable entity) so click-registration problems can be
        /// diagnosed from the browser.</summary>
        [JSInvokable]
        public static async Task<string> GetClickDiagAsync(double x, double y)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var ui = IoCManager.Resolve<Robust.Client.UserInterface.IUserInterfaceManagerInternal>();
                var scr = new Robust.Shared.Map.ScreenCoordinates(
                    new System.Numerics.Vector2((float)x, (float)y), new WindowId(1));
                var control = ui.MouseGetControl(scr);
                sb.Append($"control={control?.GetType().Name ?? "none"}");
                if (control is Robust.Client.UserInterface.CustomControls.IViewportControl vp)
                {
                    var map = vp.ScreenToMap(scr.Position);
                    sb.Append($" map=({map.Position.X:F3},{map.Position.Y:F3}) mapId={map.MapId}");
                    if (IoCManager.Resolve<IStateManager>().CurrentState is Content.Client.Gameplay.GameplayStateBase gps)
                    {
                        var ent = gps.GetClickedEntity(map);
                        sb.Append($" entity={(ent?.ToString() ?? "none")}");
                    }
                }
                else
                {
                    sb.Append(" (not a viewport control)");
                }

                await Task.CompletedTask;
            }
            catch (Exception e)
            {
                sb.Append(" ERR ").Append(e.GetType().Name).Append(": ").Append(e.Message);
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: the control at a screen position + its stylebox type/colors,
        /// used to find why some UI buttons render with white backgrounds.</summary>
        [JSInvokable]
        public static string GetUiHitDiag(double x, double y)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var ui = IoCManager.Resolve<Robust.Client.UserInterface.IUserInterfaceManagerInternal>();
                var pos = new System.Numerics.Vector2((float)x, (float)y);
                var scr = new Robust.Shared.Map.ScreenCoordinates(pos, new WindowId(1));
                sb.Append($"roots=");
                foreach (var root in ui.AllRoots)
                {
                    sb.Append($"{root.GetType().Name}@{root.GlobalPixelPosition}x{root.PixelSize},");
                }
                sb.Append("; tree-at-point:");
                DumpHitTree(sb, ui.RootControl, pos, 0);
                sb.Append($"; mouseGet={ui.MouseGetControl(scr)?.GetType().Name ?? "none"}");
            }
            catch (Exception e)
            {
                sb.Append(" ERR ").Append(e.GetType().Name).Append(": ").Append(e.Message);
            }
            return sb.ToString();
        }

        private static void DumpHitTree(System.Text.StringBuilder sb, Robust.Client.UserInterface.Control? c,
            System.Numerics.Vector2 pos, int depth)
        {
            if (c == null || depth > 5)
                return;

            var rect = c.GlobalPixelRect;
            var contains = rect.Contains((Robust.Shared.Maths.Vector2i)pos);
            sb.Append($" [{depth}]{c.GetType().Name}({c.Name}) rect={rect} vis={c.Visible} mf={c.MouseFilter}" +
                      (contains ? " <HIT>" : ""));

            foreach (var child in c.Children)
                DumpHitTree(sb, child, pos, depth + 1);
        }

        /// <summary>Runtime diagnostic: the control at a screen position + its stylebox type/colors,
        /// used to find why some UI buttons render with white backgrounds.</summary>
        [JSInvokable]
        public static string GetControlDiag(double x, double y)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var ui = IoCManager.Resolve<Robust.Client.UserInterface.IUserInterfaceManagerInternal>();
                sb.Append($"uiScale={ui.MousePositionScaled.Position};");
                var scr = new Robust.Shared.Map.ScreenCoordinates(
                    new System.Numerics.Vector2((float)x, (float)y), new WindowId(1));
                var c = ui.MouseGetControl(scr);
                sb.Append($"control={(c?.GetType().Name ?? "none")}");
                if (c != null)
                {
                    try
                    {
                        if (c.TryGetStyleProperty<Robust.Client.Graphics.StyleBox>("stylebox", out var box) &&
                            box != null)
                        {
                            sb.Append($" stylebox={box.GetType().Name}");
                            if (box is Robust.Client.Graphics.StyleBoxFlat flat)
                            {
                                sb.Append($" bg={flat.BackgroundColor} border={flat.BorderColor}");
                            }
                            if (box is Robust.Client.Graphics.StyleBoxTexture st)
                            {
                                var t = st.Texture;
                                sb.Append($" tex={(t == null ? "null" : t.GetType().Name)}");
                                if (t != null)
                                    sb.Append($" {t.Width}x{t.Height}");
                            }
                        }
                        else
                        {
                            sb.Append(" stylebox=null");
                        }
                    }
                    catch (Exception e)
                    {
                        sb.Append($" styleErr={e.GetType().Name}:{e.Message}");
                    }
                }
            }
            catch (Exception e)
            {
                sb.Append(" ERR " + e.GetType().Name + ": " + e.Message);
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: engine input/ui state, called from devtools JS.</summary>
        [JSInvokable]
        public static string GetInputDiag()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                try
                {
                    var g = IoCManager.Resolve<Robust.Client.IBaseClient>();
                    sb.Append($"runlevel={g.RunLevel};");
                }
                catch (Exception e) { sb.Append($"runlevel=ERR({e.GetType().Name});"); }

                try
                {
                    var im = IoCManager.Resolve<Robust.Client.Input.IInputManager>();
                    sb.Append($"inputType={im.GetType().Name};");
                    sb.Append($"mouseAccusable={im.MouseScreenPosition.Position};");
                    sb.Append($"enabled={im.GetType().GetProperty("Enabled")?.GetValue(im)};");
                }
                catch (Exception e) { sb.Append($"input=ERR({e.GetType().Name});"); }

                try
                {
                    var ui = IoCManager.Resolve<Robust.Client.UserInterface.IUserInterfaceManagerInternal>();
                    sb.Append($"keyboardFocused={ui.KeyboardFocused != null};");
                    sb.Append($"mousePos={ui.MousePositionScaled};");
                }
                catch (Exception e) { sb.Append($"ui=ERR({e.GetType().Name});"); }

                try
                {
                    var clyde = Robust.Client.Graphics.Clyde.ClydeWebGL.Current;
                    sb.Append($"clydeMouse={clyde?.MouseScreenPosition.Position};");
                }
                catch { }

                return sb.ToString();
            }
            catch (Exception e)
            {
                return "diag ERR " + e;
            }
        }

        /// <summary>Runtime diagnostic: whether any UI window is open and its layout values (to
        /// diagnose the in-game menu not appearing). Result is a semicolon list of open windows.</summary>
        [JSInvokable]
        public static string GetWindowsDiag()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                var ui = IoCManager.Resolve<Robust.Client.UserInterface.IUserInterfaceManagerInternal>();
                sb.Append($"uiType={ui.GetType().Name};");
                foreach (var root in ui.AllRoots)
                {
                    foreach (var child in root.Children)
                    {
                        CollectWindowInfo(sb, child, 0);
                    }
                }
                return sb.Length == 0 ? "no-roots" : sb.ToString();
            }
            catch (Exception e)
            {
                return "ERR " + e;
            }
        }

        private static void CollectWindowInfo(System.Text.StringBuilder sb, Robust.Client.UserInterface.Control c, int depth)
        {
            if (c is Robust.Client.UserInterface.CustomControls.BaseWindow bw)
            {
                sb.Append($"WIN visible={bw.Visible} open={bw.IsOpen} name={bw.Name} dsize=({bw.DesiredPixelSize}) xy=({bw.Position});");
            }
            if (depth > 8)
                return;
            foreach (var child in c.Children)
                CollectWindowInfo(sb, child, depth + 1);
        }

        /// <summary>Runtime diagnostic: the tile pass's camera box + per-tile cull stats for the last
        /// rendered frame (see ClydeWebGL.RecordTileCullDiag). Used to chase missing edge tile columns.</summary>
        [JSInvokable]
        public static string GetTileCullDiag()
        {
            try
            {
                return Robust.Client.Graphics.Clyde.ClydeWebGL.TileCullDiag;
            }
            catch (Exception e)
            {
                return $"ERR {e.GetType().Name}: {e.Message}";
            }
        }

        /// <summary>Runtime diagnostic: the local player's entity uid, prototype id, and world position
        /// (for aligning the desktop A/B via the `tp &lt;x&gt; &lt;y&gt;` console command).</summary>
        [JSInvokable]
        public static string GetPlayerPosDiag()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var player = IoCManager.Resolve<Robust.Client.Player.IPlayerManager>().LocalPlayer;
                if (player == null || player.ControlledEntity is not { } ce)
                {
                    return "no-local-player";
                }
                var proto = entMan.GetComponent<Robust.Shared.GameObjects.MetaDataComponent>(ce).EntityPrototype?.ID ?? "?";
                var pos = xformSys.GetWorldPosition(ce);
                sb.Append($"uid={ce} proto={proto} pos=({pos.X:F2},{pos.Y:F2})");
            }
            catch (Exception e)
            {
                sb.Append($"ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: for entities whose prototype id contains the given text (within
        /// 10 m of the player), report the world position, the sprite's world AABB (the same bounds the
        /// click path uses), and the on-screen pixel rect via the main viewport control's WorldToScreen.
        /// Also round-trips the sprite centre through PixelToMap to expose input-vs-render misalignment.
        /// Used to diagnose world clicks that register in some spots but not others.</summary>
        [JSInvokable]
        public static string GetSpriteRectDiag(string proto)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var eyeMgr = IoCManager.Resolve<Robust.Client.Graphics.IEyeManager>();
                var vp = eyeMgr.MainViewport;
                if (vp == null)
                    return "no-main-viewport";

                var vpControl = vp as Robust.Client.UserInterface.Control;
                sb.Append($"vp={vp.GetType().Name} global={vpControl?.GlobalPixelPosition} pixSize={vpControl?.PixelSize}");
                var ivp = vp as Robust.Client.UserInterface.CustomControls.IViewportControl;
                var w2s = System.Numerics.Matrix3x2.Identity;
                if (ivp != null)
                {
                    w2s = ivp.GetWorldToScreenMatrix();
                    sb.Append($" w2sM=[{w2s.M11:F3},{w2s.M12:F3};{w2s.M31:F1},{w2s.M32:F1}]");
                }
                if (Robust.Client.Graphics.Clyde.ClydeWebGL.Current is { } cc)
                {
                    sb.Append($" diagUsedCtrlMtx={cc.DiagUsedControlMatrix}");
                    var m = cc.DiagWorldToPixel;
                    sb.Append($" renderM=[{m.M11:F2},{m.M12:F2};{m.M21:F2},{m.M22:F2};{m.M31:F1},{m.M32:F1}] valid={cc.DiagWorldToPixelValid}");
                }
                try
                {
                    var eyeDiag = eyeMgr.CurrentEye;
                    if (eyeDiag != null)
                        sb.Append($" eye=({eyeDiag.Position.Position.X:F3},{eyeDiag.Position.Position.Y:F3}) rot={eyeDiag.Rotation.Theta:F3} zoom={eyeDiag.Zoom.X:F2} off=({eyeDiag.Offset.X:F2},{eyeDiag.Offset.Y:F2})");
                }
                catch (Exception e2)
                {
                    sb.Append($" eyeErr={e2.GetType().Name}");
                }
                sb.Append(';');

                System.Numerics.Vector2 playerPos = default;
                var havePlayer = false;
                var player = IoCManager.Resolve<Robust.Client.Player.IPlayerManager>().LocalPlayer;
                if (player != null && player.ControlledEntity is { } ce)
                {
                    playerPos = xformSys.GetWorldPosition(ce);
                    havePlayer = true;
                }

                var sprites = entMan.System<Robust.Client.GameObjects.SpriteSystem>();
                var eye = eyeMgr.CurrentEye;
                var count = 0;
                var query = entMan.EntityQueryEnumerator<Robust.Client.GameObjects.SpriteComponent,
                    Robust.Shared.GameObjects.TransformComponent,
                    Robust.Shared.GameObjects.MetaDataComponent>();
                while (query.MoveNext(out var uid, out var sprite, out var xform, out var meta) && count < 6)
                {
                    var id = meta.EntityPrototype?.ID ?? "?";
                    if (!id.Contains(proto ?? "", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var pos = xformSys.GetWorldPosition(uid);
                    if (havePlayer && System.Numerics.Vector2.DistanceSquared(pos, playerPos) > 100f)
                        continue;

                    count++;
                    var rot = xformSys.GetWorldRotation(uid);
                    var bounds = sprites.CalculateBounds((uid, sprite), pos, rot, eye?.Rotation ?? Angle.Zero);
                    sb.Append($" [{id}] uid={uid} world=({pos.X:F3},{pos.Y:F3})" +
                              $" aabb=({bounds.Box.Left:F2},{bounds.Box.Bottom:F2})-({bounds.Box.Right:F2},{bounds.Box.Top:F2})");
                    if (ivp != null)
                    {
                        var tl = System.Numerics.Vector2.Transform(bounds.TopLeft, w2s);
                        var br = System.Numerics.Vector2.Transform(bounds.BottomRight, w2s);
                        sb.Append($" screenTL=({tl.X:F1},{tl.Y:F1}) screenBR=({br.X:F1},{br.Y:F1})");

                        // Round-trip: screen centre -> PixelToMap -> WorldToScreen. If the input path's
                        // world position maps back to a different pixel, clicks cannot line up with renders.
                        var centre = new System.Numerics.Vector2((tl.X + br.X) / 2f, (tl.Y + br.Y) / 2f);
                        var map = ivp.PixelToMap(centre);
                        var back = ivp.WorldToScreen(map.Position);
                        sb.Append($" centre=({centre.X:F1},{centre.Y:F1}) map=({map.Position.X:F3},{map.Position.Y:F3})" +
                                  $" back=({back.X:F1},{back.Y:F1})");
                    }
                }

                if (count == 0)
                    sb.Append(" none-matching");

                // Fixed-point round-trip probes across the screen: PixelToMap then WorldToScreen back.
                if (ivp != null)
                {
                    var size = Robust.Client.Graphics.Clyde.ClydeWebGL.Current?.ScreenSize ?? new Vector2i(1280, 720);
                    sb.Append(" | roundtrip:");
                    foreach (var (dx, dy) in new[] { (0, 0), (0, -200), (0, 200), (-200, 0), (200, 0) })
                    {
                        var p = new System.Numerics.Vector2(size.X / 2f + dx, size.Y / 2f + dy);
                        var map = ivp.PixelToMap(p);
                        var back = ivp.WorldToScreen(map.Position);
                        var dxr = back.X - p.X;
                        var dyr = back.Y - p.Y;
                        sb.Append($" ({p.X:F0},{p.Y:F0})->({map.Position.X:F2},{map.Position.Y:F2})->({back.X:F1},{back.Y:F1}) d=({dxr:F1},{dyr:F1})");
                    }
                }
            }
            catch (Exception e)
            {
                sb.Append($" ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: deterministically reproduces the "use a tile tool (fire axe) on a
        /// ground tile" interaction on the client — spawns a predicted FireAxe, gives it to the local
        /// player's hand, then raises the tool's <c>AfterInteractEvent</c> (target: null = a tile) at the
        /// tile under the player. Returns diagnostics; any exception thrown by the predicted tool path is
        /// returned so a webclient crash can be captured without needing manual input.</summary>
        [JSInvokable]
        public static string FireAxeProbe()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var player = IoCManager.Resolve<Robust.Client.Player.IPlayerManager>().LocalPlayer;
                if (player == null || player.ControlledEntity is not { } ce)
                    return "no-local-player";

                var coords = entMan.GetComponent<Robust.Shared.GameObjects.TransformComponent>(ce).Coordinates;
                var axe = entMan.SpawnEntity("FireAxe", coords);
                var hands = entMan.System<Content.Shared.Hands.EntitySystems.SharedHandsSystem>();
                var picked = hands.TryPickupAnyHand(ce, axe);
                sb.Append($"axe={axe} picked={picked}");

                // Raise the tool's tile interaction (no entity target -> a ground tile) at the player's tile.
                var ev = new Content.Shared.Interaction.AfterInteractEvent(ce, axe, null, coords, true);
                entMan.EventBus.RaiseLocalEvent(axe, ev);
                sb.Append($" handled={ev.Handled}");
            }
            catch (Exception e)
            {
                sb.Append(" ERR ").Append(e);
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: reproduces a MELEE SWING (wide arc) at empty space with the
        /// fire axe — spawns a predicted FireAxe, gives it to the local player, then calls the
        /// client <c>MeleeWeaponSystem.DoLunge</c> exactly like a click at a bare tile would. The
        /// swing spawns a rotated wide-arc sprite and animates it, the web-only crash candidate.
        /// Returns diagnostics; exceptions are returned so the crash can be captured without input.</summary>
        [JSInvokable]
        public static string FireAxeMeleeProbe()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var player = IoCManager.Resolve<Robust.Client.Player.IPlayerManager>().LocalPlayer;
                if (player == null || player.ControlledEntity is not { } ce)
                    return "no-local-player";

                var coords = entMan.GetComponent<Robust.Shared.GameObjects.TransformComponent>(ce).Coordinates;
                var axe = entMan.SpawnEntity("FireAxe", coords);
                var hands = entMan.System<Content.Shared.Hands.EntitySystems.SharedHandsSystem>();
                hands.TryPickupAnyHand(ce, axe);

                var melee = entMan.System<Content.Client.Weapons.Melee.MeleeWeaponSystem>();
                melee.DoLunge(ce, axe, new Robust.Shared.Maths.Angle(1.5f),
                    new System.Numerics.Vector2(1f, 0f), "WeaponArcSlash", predicted: true);
                sb.Append("lunge ok axe=").Append(axe);
            }
            catch (Exception e)
            {
                sb.Append(" ERR ").Append(e);
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: executes a game console command the same way pressing Enter in
        /// the debug console would (client builds it and forwards unknown commands to the server).
        /// Lets automation drive server commands (e.g. <c>giveaxe</c>) without the UI.</summary>
        [JSInvokable]
        public static string RunConsoleCommand(string cmd)
        {
            try
            {
                IoCManager.Resolve<Robust.Shared.Console.IConsoleHost>().ExecuteCommand(cmd);
                return $"executed: {cmd}";
            }
            catch (Exception e)
            {
                return $"ERR {e}";
            }
        }

        /// <summary>Runtime diagnostic: tile atlas + floor-tile state resolution. Reports the tile
        /// atlas texture id/size/type, the definition count, and for a 5x5 block of floor tiles around
        /// the player's tile: index, def name, variant, and the resolved atlas region (source px, GL
        /// space where bottom=small-v and top=large-v). Verifies the web samples the right atlas region
        /// for each floor tile (task: floor tiles render as a multi-colour checkerboard vs uniform
        /// desktop).</summary>
        [JSInvokable]
        public static string GetTileDiag()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var tdm = IoCManager.Resolve<Robust.Client.Map.IClydeTileDefinitionManager>();
                var atlas = tdm.TileTextureAtlas;
                int atlasId = 0;
                if (Robust.Client.Graphics.Clyde.ClydeWebGL.Current is { } cc && cc.TryGetTextureId(atlas, out var tid))
                    atlasId = tid;
                sb.Append($"atlasId={atlasId} atlas={atlas.Width}x{atlas.Height} type={atlas.GetType().Name} defs={tdm.Count} " +
                          $"err=[{tdm.ErrorTileRegion.Left:F3},{tdm.ErrorTileRegion.Bottom:F3}]-[{tdm.ErrorTileRegion.Right:F3},{tdm.ErrorTileRegion.Top:F3}] ");

                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                var mapSys = entMan.System<Robust.Shared.GameObjects.SharedMapSystem>();
                var player = IoCManager.Resolve<Robust.Client.Player.IPlayerManager>().LocalPlayer;
                if (player == null || player.ControlledEntity is not { } ce)
                    return sb + "no-local-player";

                var pos = xformSys.GetWorldPosition(ce);
                var mapId = xformSys.GetMapId(ce);
                var grids = new System.Collections.Generic.List<Robust.Shared.GameObjects.Entity<Robust.Shared.Map.Components.MapGridComponent>>();
                mapSys.FindGridsIntersecting(mapId, new Box2(pos.X - 2f, pos.Y - 2f, pos.X + 2f, pos.Y + 2f), ref grids);
                if (grids.Count == 0)
                    return sb + $"map={mapId} no-grid pos=({pos.X:F2},{pos.Y:F2})";

                var grid = grids[0].Comp;
                if (!mapSys.TryGetTileRef(grids[0].Owner, grid, pos, out var centerRef))
                    return sb + $"map={mapId} grid={grids[0].Owner} pos=({pos.X:F2},{pos.Y:F2}) notileatpos";
                var (tx, ty) = (centerRef.GridIndices.X, centerRef.GridIndices.Y);
                sb.Append($"map={mapId} grid={grids[0].Owner} pos=({pos.X:F2},{pos.Y:F2}) centerTile=({tx},{ty}) center={centerRef.Tile.TypeId}:v{centerRef.Tile.Variant} ");

                // Compact 13x13 grid of TypeId per cell (to reveal the floor layout incl. any
                // neighbouring differently-textured room), plus a distinct-TypeId -> name map.
                var names = new System.Collections.Generic.Dictionary<int, string>();
                const int R = 6;
                for (var dy = -R; dy <= R; dy++)
                {
                    sb.Append("r");
                    for (var dx = -R; dx <= R; dx++)
                    {
                        var idx = new Vector2i(tx + dx, ty + dy);
                        if (!mapSys.TryGetTile(grid, idx, out var tile) || tile.IsEmpty)
                        {
                            sb.Append(".  ");
                            continue;
                        }
                        if (!names.ContainsKey(tile.TypeId))
                        {
                            names[tile.TypeId] = tdm.TryGetDefinition(tile.TypeId, out var tdef) ? tdef.Name : $"id{tile.TypeId}";
                        }
                        sb.Append($"{tile.TypeId:D3} ");
                    }
                    sb.Append(" ");
                }
                sb.Append(" | map: ");
                foreach (var kv in names)
                    sb.Append($"[{kv.Key}={kv.Value}] ");
            }
            catch (Exception e)
            {
                sb.Append($"ERR {e.GetType().Name}: {e.Message}");
            }
            return sb.ToString();
        }

        /// <summary>Runtime diagnostic: entity sprite state resolution (task-3 checks whether a sprite
        /// entity is rendering the RIGHT RSI state). Reports proto name + per-layer state resolution for
        /// sprite entities whose proto name matches machine/computer/wall or that are near the player.</summary>
        [JSInvokable]
        public static string GetEntitySpriteDiag()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var xformSys = entMan.System<Robust.Shared.GameObjects.SharedTransformSystem>();
                Robust.Shared.GameObjects.EntityUid playerUid = default;
                try
                {
                    var player = IoCManager.Resolve<Robust.Client.Player.IPlayerManager>().LocalPlayer;
                    if (player != null && player.ControlledEntity is { } ce)
                        playerUid = ce;
                }
                catch (Exception e)
                {
                    sb.Append($"playerErr={e.GetType().Name};");
                }

                var count = 0;
                var query = entMan.EntityQueryEnumerator<Robust.Client.GameObjects.SpriteComponent,
                    Robust.Shared.GameObjects.TransformComponent>();
                while (query.MoveNext(out var uid, out var sprite, out var xform) && count < 40)
                {
                    string proto;
                    try
                    {
                        proto = entMan.GetComponent<Robust.Shared.GameObjects.MetaDataComponent>(uid)
                            .EntityPrototype?.ID ?? "?";
                    }
                    catch
                    {
                        proto = "?";
                    }

                    var nearby = false;
                    if (playerUid != default)
                    {
                        try
                        {
                            var dp = xformSys.GetWorldPosition(uid);
                            var pp = xformSys.GetWorldPosition(playerUid);
                            nearby = (dp - pp).LengthSquared() < 6.25f;
                        }
                        catch { }
                    }

                    if (!nearby &&
                        !proto.Contains("Machine", StringComparison.OrdinalIgnoreCase) &&
                        !proto.Contains("Computer", StringComparison.OrdinalIgnoreCase) &&
                        !proto.Contains("Wall", StringComparison.OrdinalIgnoreCase) &&
                        !proto.Contains("Pizza", StringComparison.OrdinalIgnoreCase))
                        continue;

                    count++;
                    sb.Append($"[{proto}] layers={sprite.Layers.Count}");
                    try
                    {
                        foreach (var layer in sprite.Layers)
                        {
                            sb.Append($" |st={layer.State} res={(layer.ActualState != null)}");
                            if (layer.ActualState != null)
                            {
                                sb.Append($" icons={(layer.ActualState.Icons.Length > 0 ? layer.ActualState.Icons[0].Length : 0)}");
                                var tex = layer.ActualState.Frame0;
                                sb.Append($" tex={tex.GetType().Name} {tex.Width}x{tex.Height}");
                                if (tex is Robust.Client.Graphics.AtlasTexture at)
                                {
                                    // Report this state's resolved region in SOURCE pixels so a
                                    // wrong-state/atlasing bug is directly visible (e.g. a state
                                    // resolving to another state's region).
                                    var n = at.NormalizedSubRegion;
                                    var src = at.SourceTexture;
                                    sb.Append($" reg=[{n.Left * src.Width:F0},{n.Top * src.Height:F0}]-[{n.Right * src.Width:F0},{n.Bottom * src.Height:F0}] of {src.Width}x{src.Height}");
                                    if (Robust.Client.Graphics.Clyde.ClydeWebGL.Current is { } cc &&
                                        cc.TryGetTextureId(at, out var texId))
                                    {
                                        sb.Append($" gpuTex={texId}");
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        sb.Append($" layerErr={e.GetType().Name}:{e.Message}");
                    }
                    sb.Append(";");
                }
            }
            catch (Exception e)
            {
                sb.Append("OUTER-ERR " + e.GetType().Name + ": " + e.Message + " " + e.StackTrace);
                System.Console.WriteLine("[diag] GetEntitySpriteDiag OUTER-ERR " + e);
            }
            return sb.ToString();
        }

        /// <summary>Reports one sprite entity's layers + resolved atlas regions by proto-name prefix
        /// (for diagnosing a wrong-state/wrong-region rendering like pineapple->box3).</summary>
        [JSInvokable]
        public static string GetPizzaDiag()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
                var query = entMan.EntityQueryEnumerator<Robust.Client.GameObjects.SpriteComponent>();
                var n = 0;
                while (query.MoveNext(out var uid, out var sprite) && n < 400)
                {
                    string proto;
                    try
                    {
                        proto = entMan.GetComponent<Robust.Shared.GameObjects.MetaDataComponent>(uid)
                            .EntityPrototype?.ID ?? "?";
                    }
                    catch { proto = "?"; }

                    if (!proto.Contains("Pizza", StringComparison.OrdinalIgnoreCase) &&
                        !proto.Contains("Food", StringComparison.OrdinalIgnoreCase))
                        continue;

                    n++;
                    sb.Append($"[{uid} {proto}] layers={sprite.Layers.Count}");
                    foreach (var layer in sprite.Layers)
                    {
                        sb.Append($" |st={layer.State} res={(layer.ActualState != null)}");
                        if (layer.ActualState != null)
                        {
                            try
                            {
                                var tex = layer.ActualState.Frame0;
                                sb.Append($" tex={tex.GetType().Name} {tex.Width}x{tex.Height}");
                                if (tex is Robust.Client.Graphics.AtlasTexture at)
                                {
                                    var src = at.SourceTexture;
                                    sb.Append($" src={src.Width}x{src.Height} sub={at.SubRegion}");
                                    if (Robust.Client.Graphics.Clyde.ClydeWebGL.Current is { } cc &&
                                        cc.TryGetTextureId(at, out var texId))
                                    {
                                        sb.Append($" gpuTex={texId}");
                                    }
                                }
                            }
                            catch (Exception e2)
                            {
                                sb.Append($" tfxErr={e2.GetType().Name}:{e2.Message}");
                            }
                        }
                    }
                    sb.Append(";");
                }
            }
            catch (Exception e)
            {
                sb.Append("OUTER-ERR " + e.GetType().Name + ": " + e.Message + " " + e.StackTrace);
                System.Console.WriteLine("[diag] GetPizzaDiag OUTER-ERR " + e);
            }
            return sb.ToString();
        }

    /// <summary>Runtime diagnostic: exercises the REAL browser audio path (engine AudioResource ->
    /// WebAudioManager.LoadAudio* (NVorbis/wav managed decode on WASM) -> JS AudioBuffer -> source
    /// start) against a named content audio file. Reports whether the managed decode and playback
    /// chain works in-browser. Called from devtools JS.</summary>
    [JSInvokable]
    public static string AudioDiag(string path = "/Audio/Effects/beep1.ogg")
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("path=").Append(path).Append("; ");
        try
        {
            var cache = IoCManager.Resolve<Robust.Client.ResourceManagement.IResourceCache>();
            var res = cache.GetResource<Robust.Client.ResourceManagement.AudioResource>(new ResPath(path));
            var stream = res.AudioStream;
            sb.Append($"loaded name={stream.Name} len={stream.Length.TotalSeconds:F2}s ch={stream.ChannelCount} buf={stream.BufferId}; ");

            var audio = IoCManager.Resolve<Robust.Client.Audio.IAudioManager>();
            var src = audio.CreateAudioSource(stream);
            if (src == null)
            {
                sb.Append("create=FAILED(null)");
                return sb.ToString();
            }
            src.Gain = 1f;
            src.Global = true;
            src.Pitch = 1f;
            src.PlaybackPosition = 0;
            src.StartPlaying();
            sb.Append($"created={src.GetType().Name} playing={src.Playing} pos={src.PlaybackPosition:F2}");
        }
        catch (Exception e)
        {
            sb.Append(" ERR ").Append(e.GetType().Name).Append(": ").Append(e.Message);
        }
        return sb.ToString();
    }

    // Mirrors Robust.Shared/Timing/GameLoop.Run()'s per-frame timing bookkeeping (the desktop loop).
    // The previous hand-rolled "dt * TickRate accumulator" skipped _timing.StartFrame(), never set
    // InSimulation, never advanced CurTick/TickRemainder, and let the tick backlog balloon — which
    // broke client-side prediction/interpolation (measured: InSimulation always false, state buffer
    // backlogging 100+ states, inflated ping → player snapping back and forth). Driving the real
    // IClientGameTiming exactly like the desktop fixes prediction properly.
    private static void RunEngineFrame()
    {
        var gcType = _gameController!.GetType();
        _input ??= gcType.GetMethod("Input", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _update ??= gcType.GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        _tick ??= gcType.GetMethod("Tick", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        var timing = _timing ??= IoCManager.Resolve<Robust.Client.Timing.IClientGameTiming>();
        if (!_timingUnpaused)
        {
            // The desktop unpauses GameTiming when the main loop starts; our web boot never did, and
            // the faithful GameLoop replica below honors Paused (skips ticks while paused) — so without
            // this no simulation ticks run and the client would never leave the menu / enter InGame.
            _timingUnpaused = true;
            timing.Paused = false;
        }

        // --- begin frame (GameLoop: _timing.StartFrame()) ---
        timing.StartFrame();

        var tickPeriod = timing.CalcAdjustedTickPeriod();

        // How many ticks can queue before the loop slows down (GameLoop.MaxQueuedTicks = 5).
        var maxTime = TimeSpan.FromTicks(timing.TickPeriod.Ticks * MaxQueuedTicks);
        var accumulator = timing.RealTime - timing.LastTick;
        if (accumulator > maxTime)
        {
            accumulator = maxTime;
            timing.LastTick = timing.RealTime - maxTime;
        }

        var realFrameEvent = new FrameEventArgs((float)timing.RealFrameTime.TotalSeconds);

        // --- input (before simulation) ---
        try
        {
            WebProf.Frame(WebProf.EngineInputSlot, true);
            _input?.Invoke(_gameController, new object?[] { realFrameEvent });
        }
        catch (Exception e)
        {
            System.Console.WriteLine($"[frame] input failed: {e}");
        }
        finally
        {
            WebProf.Frame(WebProf.EngineInputSlot, false);
        }

        // --- simulation ticks ---
        timing.InSimulation = true;
        tickPeriod = timing.CalcAdjustedTickPeriod();
        try
        {
            var ran = 0;
            WebProf.Begin(WebProf.EngineTickSlot);
            while (accumulator >= tickPeriod && ran < 64)
            {
                accumulator -= tickPeriod;
                timing.LastTick += tickPeriod;

                if (timing.Paused)
                    continue;

                timing.TickRemainder = accumulator / timing.TimeScale;
                ran++;

                var simFrameEvent = new FrameEventArgs((float)timing.FrameTime.TotalSeconds);
                try
                {
                    _tick?.Invoke(_gameController, new object?[] { simFrameEvent });
                }
                catch (Exception e)
                {
                    RecordFrameError("tick", e);
                }

                timing.CurTick = new GameTick(timing.CurTick.Value + 1);
                tickPeriod = timing.CalcAdjustedTickPeriod();
            }
            WebProf.End(WebProf.EngineTickSlot);

            if (!timing.Paused)
                timing.TickRemainder = accumulator / timing.TimeScale;
        }
        finally
        {
            timing.InSimulation = false;
        }

        // --- update (out of simulation) ---
        try
        {
            WebProf.Frame(WebProf.EngineUpdateSlot, true);
            _update?.Invoke(_gameController, new object?[] { realFrameEvent });
        }
        catch (Exception e)
        {
            System.Console.WriteLine($"[frame] update failed: {e}");
        }
        finally
        {
            WebProf.Frame(WebProf.EngineUpdateSlot, false);
        }
    }

    private const int MaxQueuedTicks = 5;

    private static int _diagFrames;
    private static int _lightProbeFrames;

    // ---- frame error diagnostics ----
    // The per-frame catch blocks used to log only the OUTER message (TargetInvocationException
    // wraps the real exception), which made runtime failures undiagnosable ("Arg_TargetInvocationException").
    // Unwrap + record the real exception here so GetFrameErrors() can report it (and so the log line
    // is actually useful).

    private sealed class FrameError
    {
        public required string Stage;
        public required string Type;
        public required string Message;
        public string? Stack;
        public int Count;
    }

    private static readonly Queue<FrameError> s_frameErrors = new();
    private const int MaxFrameErrors = 24;

    private static void RecordFrameError(string stage, Exception e)
    {
        // unwrap reflection/invocation wrappers to the real exception
        var inner = e;
        while (inner is System.Reflection.TargetInvocationException && inner.InnerException != null)
            inner = inner.InnerException;
        if (inner is AggregateException agg && agg.InnerExceptions.Count == 1)
            inner = agg.InnerExceptions[0];

        FrameError? existing = null;
        lock (s_frameErrors)
        {
            foreach (var f in s_frameErrors)
            {
                if (f.Stage == stage && f.Type == inner.GetType().FullName && f.Message == inner.Message)
                {
                    existing = f;
                    break;
                }
            }
            if (existing != null)
            {
                existing.Count++;
            }
            else
            {
                if (s_frameErrors.Count >= MaxFrameErrors)
                    s_frameErrors.Dequeue();
                s_frameErrors.Enqueue(new FrameError
                {
                    Stage = stage,
                    Type = inner.GetType().FullName ?? inner.GetType().Name,
                    Message = inner.Message ?? "<no message>",
                    Stack = inner.StackTrace,
                    Count = 1,
                });
            }
        }

        // Log with the real detail: type + message + the top of the true stack (the SD frame loop
        // swallows these and they are the ONLY evidence of a runtime failure).
        var top = inner.StackTrace;
        if (top == null)
            top = "<no stack>";
        else
        {
            var lines = top.Split('\n');
            top = string.Join('\n', lines.Take(Math.Min(lines.Length, 8)));
        }
        System.Console.WriteLine($"[frame] {stage} failed: [{inner.GetType().FullName}] {inner.Message}\n{top}");
    }

    /// <summary>Runtime diagnostic: the last frame-loop failures with the REAL (inner) exception
    /// type/message/stack + occurrence count. Called from devtools JS.</summary>
    [JSInvokable]
    public static string GetFrameErrors()
    {
        lock (s_frameErrors)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var f in s_frameErrors)
            {
                sb.Append($"[{f.Stage}] x{f.Count} {f.Type}: {f.Message}");
                if (f.Stack != null)
                {
                    var lines = f.Stack.Split('\n');
                    foreach (var line in lines.Take(Math.Min(lines.Length, 5)))
                        sb.Append("\n  ").Append(line.Trim());
                }
                sb.Append("\n");
            }
            return sb.Length == 0 ? "no-frame-errors" : sb.ToString();
        }
    }
}
