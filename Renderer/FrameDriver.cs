using System.Reflection;
using Microsoft.JSInterop;
using Robust.Client.GameStates;
using Robust.Client.Graphics.Clyde;
using Robust.Client.Input;
using Robust.Client.State;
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
                System.Console.WriteLine($"[frame] diag frames={_diagFrames} managedBytes={mem} heapMB={mem / (1024 * 1024)}");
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
