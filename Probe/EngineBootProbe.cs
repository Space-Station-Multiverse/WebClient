using System.Net;
using System.Reflection;
using Microsoft.JSInterop;
using Robust.Client;
using Robust.Client.Graphics;
using Robust.Client.Graphics.Clyde;
using Robust.Shared.Configuration;
using Robust.Shared.IoC;
using SSMV.WebClient.Renderer;

namespace SSMV.WebClient.Probe;

/// <summary>
/// Stage-2 spike: drive the REAL client engine startup path (Robust.Client's ClientIoC +
/// GameController) inside the browser, headless, with no content loaded.
///
/// This is what Phase-1's "boot the engine" milestone needs to validate AND to pinpoint the
/// remaining blockers. Everything here is driven reflectively so NO engine file is edited
/// (merge-conflict avoidance). The engine's public/registration surface is exercised as-is.
/// </summary>
public static class EngineBootProbe
{
    /// <summary>Set true once a boot attempt has completed (success or failure) so the render
    /// loop knows the engine UI is initialized and safe to render (no premature root creation).</summary>
    public static volatile bool BootComplete;

    /// <summary>Set while the synchronous engine boot (StartupContinue) is running. While true,
    /// <see cref="ClydeWebGL.Render"/> — which the engine's LoadingScreenManager invokes once per
    /// loading section — surfaces the current section to the browser as real load progress,
    /// mirroring the desktop client's loading bar.</summary>
    public static volatile bool LoadingInProgress;

    /// <summary>JS (see ssmv.webgl.js boot poller) asks whether the boot finished so the web side
    /// can start the game loop itself — this avoids any C#→JS completion after the long
    /// synchronous boot, which is unreliable on this threaded wasm runtime.</summary>
    [JSInvokable("IsBootComplete")]
    public static bool IsBootComplete() => BootComplete;

    /// <summary>Web prototype baking: feed pre-parsed (baked) prototype documents before the boot
    /// so <c>LoadDirectory</c> skips the expensive YAML parse. Called only when a baked cache / pack
    /// is available; otherwise the normal YAML path runs.</summary>
    [JSInvokable("SetBakedPrototypes")]
    public static void SetBakedPrototypes(byte[] data) => Robust.Shared.Prototypes.PrototypeBaking.SetBakedData(data);

    /// <summary>Web prototype baking: start recording the parsed prototype documents during this
    /// boot so they can be shipped as a baked pack / cached for the next load.</summary>
    [JSInvokable("EnableBakedCapture")]
    public static void EnableBakedCapture() => Robust.Shared.Prototypes.PrototypeBaking.CaptureEnabled = true;

    /// <summary>Web prototype baking: retrieve the documents captured during this boot (see
    /// EnableBakedCapture), for caching/shipping.</summary>
    [JSInvokable("GetBakedCapture")]
    public static byte[]? GetBakedCapture() => Robust.Shared.Prototypes.PrototypeBaking.GetCapturedData();

    /// <summary>Reflective access to the engine's internal LoadingScreenManager so the web loader
    /// can report the same per-section progress the desktop loading bar shows. All lazy + guarded:
    /// if anything is missing the loader simply falls back to an indeterminate animation.</summary>
    private static readonly Type? LoadingScreenManagerType =
        typeof(IGameController).Assembly.GetType("Robust.Client.Graphics.LoadingScreenManager");
    private static object? s_loadingScreenManager;
    private static FieldInfo? s_loadingSection;
    private static FieldInfo? s_loadingSectionName;
    private static FieldInfo? s_loadingSectionsTotal;

    public static bool TryGetLoadingProgress(out int current, out int total, out string? name)
    {
        current = 0;
        total = 0;
        name = null;
        try
        {
            if (LoadingScreenManagerType == null)
                return false;

            if (s_loadingScreenManager == null)
            {
                var inst = IoCManager.ResolveType(LoadingScreenManagerType);
                if (inst == null)
                    return false;

                s_loadingScreenManager = inst;
                s_loadingSection = LoadingScreenManagerType.GetField("_currentSection",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                s_loadingSectionName = LoadingScreenManagerType.GetField("_currentSectionName",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                s_loadingSectionsTotal = LoadingScreenManagerType.GetField("_numberOfLoadingSections",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (s_loadingSection?.GetValue(s_loadingScreenManager) is int cur)
                current = cur;
            if (s_loadingSectionsTotal?.GetValue(s_loadingScreenManager) is int tot && tot > 0)
                total = tot;
            name = s_loadingSectionName?.GetValue(s_loadingScreenManager) as string;
            return s_loadingScreenManager != null;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<(string Stage, string Result)> RunBoot(GameControllerOptions? options = null,
        bool skipPreload = false)
    {
        var results = new List<(string, string)>();
        // Live marker: reaches the browser console (with real wall-clock timestamps) so a stall
        // can be attributed to the exact boot stage without waiting for RunBoot to return.
        void Report(string stage, string result)
        {
            results.Add((stage, result));
            Console.WriteLine($"[boot] {stage}: {result}");
        }

        try
        {
            IoCManager.InitThread();
            Report("IoC InitThread", "ok");

            var deps = IoCManager.Instance!;

            // ClientIoC.RegisterIoC(GameController.DisplayMode.Headless, deps) via reflection
            // (ClientIoC and DisplayMode are internal engine types).
            var clientAssembly = typeof(IGameController).Assembly;
            var clientIoCType = clientAssembly.GetType("Robust.Client.ClientIoC")!;
            var displayModeType = clientAssembly.GetType("Robust.Client.GameController+DisplayMode")!;
            var headlessMode = Enum.ToObject(displayModeType, (byte)0);
            clientIoCType.GetMethod("RegisterIoC", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, new object?[] { headlessMode, deps });
            Report("ClientIoC.RegisterIoC(Headless)", "ok");

            // ----- Browser-side service overrides (Plan B seams; no engine edits) -----
            // (The engine's HttpClientHolder is now browser-safe; it selects the native
            // happy-eyeballs handler on desktop and the browser handler on WASM.)

            // 0) Real browser renderer instead of the headless one.
            var iclydeInternalType = clientAssembly.GetType("Robust.Client.Graphics.IClydeInternal")!;
            deps.Register<IClyde, ClydeWebGL>(overwrite: true);
            deps.Register(iclydeInternalType, typeof(ClydeWebGL), overwrite: true);
            Report("Override IClyde -> ClydeWebGL", "ok");

            // 0.5) Real browser audio instead of the headless no-op: sound effects + music through
            //      Web Audio (IAudioManager / IAudioInternal) and a Web Audio soft-synth for MIDI
            //      (IMidiManager -> WebMidiManager). Each concrete type is registered under both
            //      interface keys so the IoC graph reuses ONE shared instance (Robust IoC dedups by
            //      concrete type during BuildGraph), exactly like the desktop AudioManager.
            var iAudioManagerType = typeof(Robust.Client.Audio.IAudioManager);
            var iAudioInternalType = iAudioManagerType.Assembly
                .GetType("Robust.Client.Audio.IAudioInternal")!;
            deps.Register(iAudioManagerType, typeof(SSMV.WebClient.Audio.WebAudioManager), overwrite: true);
            deps.Register(iAudioInternalType, typeof(SSMV.WebClient.Audio.WebAudioManager), overwrite: true);
            deps.Register<Robust.Client.Audio.Midi.IMidiManager,
                SSMV.WebClient.Audio.Midi.WebMidiManager>(overwrite: true);
            Report("Override IAudio* -> WebAudioManager, IMidiManager -> WebMidiManager", "ok");

            // Discord Rich Presence's DiscordRpcClient ctor calls Process.GetCurrentProcess(), which
            // throws PlatformNotSupportedException on browser-WASM. Replace with a no-op (public
            // interface; optional integration).
            deps.Register<Robust.Client.Utility.IDiscordRichPresence, NoopDiscordRichPresence>(overwrite: true);
            Report("Override IDiscordRichPresence -> no-op", "ok");

            // 1) Real browser font manager: parses TTF metrics natively (no FreeType on WASM) so UI
            //    layout/measure works and nothing NREs. Glyph pixels are a later milestone.
            var ifontManagerType = typeof(IFontManager);
            var ifontManagerInternalType = ifontManagerType.Assembly
                .GetType("Robust.Client.Graphics.IFontManagerInternal")!;
            var browserFontManager = new BrowserFontManager();
            deps.RegisterInstance(ifontManagerInternalType, browserFontManager, overwrite: true);
            deps.RegisterInstance(ifontManagerType, browserFontManager, overwrite: true);
            Report("Override IFontManager -> BrowserFontManager", "ok");

            // Browser input targeting: the Headless boot registers the base InputManager, whose
            // MouseScreenPosition is ALWAYS default (0,0) — the UI then can never resolve which
            // control the cursor is over, so no hover/click targeting works (UI clicks go to the
            // wrong control or nowhere). Register the REAL ClydeInputManager (same type tree, IoC
            // injects IClydeInternal) so mouse position flows from ClydeWebGL.MouseScreenPosition,
            // exactly as the desktop Clyde path does.
            try
            {
                var iInputType = typeof(Robust.Client.Input.IInputManager);
                var clydeInputType = clientAssembly.GetType("Robust.Client.Input.ClydeInputManager")!;
                deps.Register(iInputType, clydeInputType, overwrite: true);
                Report("Override IInputManager -> ClydeInputManager", "ok");
            }
            catch (Exception e)
            {
                Report("Override IInputManager -> ClydeInputManager", $"ERROR {e.Message}");
            }

            deps.BuildGraph();
            Report("IoC BuildGraph", "ok");

            // Engine boot does deps.BuildGraph() THEN GameController.RegisterReflection(deps) (which
            // loads Robust.Shared + Robust.Client into the reflection manager). Skipping this left the
            // inheritance cache without engine IPrototype types (EntityPrototype etc.) -> prototype
            // kinds like "entity" came back unknown even though GetTypes works fine under AOT.
            GameController.RegisterReflection(deps);
            Report("GameController.RegisterReflection", "ok");

            // Constructing the GameController pulls the ENTIRE client service graph through the
            // Reflection.Emit injectors — the highest-value WASM validation we can do.
            var gc = IoCManager.Resolve<IGameController>();
            Report("Resolve<IGameController>", $"ok ({gc.GetType().FullName})");

            // Hand the (engine-resolved) browser renderer to the rAF frame driver.
            var clyde = IoCManager.Resolve<IClyde>();
            if (clyde is ClydeWebGL webClyde)
            {
                FrameDriver.SetEngineClyde(webClyde);
                FrameDriver.SetGameController(gc);
                results.Add(("Resolve<IClyde> -> ClydeWebGL", "ok"));
            }
            else
            {
                Report("Resolve<IClyde> -> ClydeWebGL", $"UNEXPECTED: {clyde.GetType().Name}");
            }

            // Stage B: attempt the real startup (internal StartupSystemSplash -> StartupContinue),
            // with content supplied from a mounted pack (path list passed via options).
            // NOTE: we deliberately do NOT force ContentStart=true here: the mod loader must use its
            // isolated AssemblyLoadContext (SetUseLoadContext(true)), because on Mono/WASM loading a
            // content assembly into the DEFAULT context breaks name-resolution of its references
            // (Content.Client -> Content.Shared requires an ALC Resolving handler).
            var go = options ?? new GameControllerOptions { LoadConfigAndUserData = false };
            var gcType = gc.GetType();

            // Web-only: content assemblies are statically bundled in the app. Register them with the
            // mod loader so it reuses them as modules instead of loading copies from the pack (which
            // mono-wasm cannot resolve). Run in default-context mode (ContentStart=true) so the
            // isolated content ALC is not used at all.
            try
            {
                var imodLoaderType = typeof(Robust.Shared.IoC.IoCManager).Assembly
                    .GetType("Robust.Shared.ContentPack.IModLoaderInternal")!;
                var modLoader = deps.ResolveType(imodLoaderType);
                var modType = modLoader.GetType();

                var preloaded = (System.Collections.IDictionary)modType.GetProperty("PreloadedModules")!
                    .GetValue(modLoader)!;
                foreach (var name in new[] { "Content.Shared.Database", "Content.Shared", "Content.Client" })
                {
                    var asm = TryFindAssembly(name);
                    if (asm != null)
                        preloaded[name] = asm;
                }
                Report("Register preloaded content modules", "ok");

                gcType.GetProperty("ContentStart")?.SetValue(gc, true);
            }
            catch (Exception e)
            {
                Report("Register preloaded content modules", $"ERROR {e.Message}");
            }

            // Set the effective parallel process count BEFORE StartupContinue so ParallelManager
            // (which runs inside it and re-applies the count to ThreadPool.SetMaxThreads) uses it.
            // This is the web's main load-speed lever: prototype instantiation + serialization
            // setup are TPL Parallel.For*, bounded by ThreadPool workers.

            var splash = gcType.GetMethod("StartupSystemSplash",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            var splashOk = (bool)splash.Invoke(gc, new object?[] { go, null, false })!;
            Report("StartupSystemSplash", splashOk ? "ok" : "FAILED (startup returned false)");
            // After the splash the engine has registered its CVars (incl. thread.parallel_count), so
            // now the cvar CAN be set (and ParallelManager will apply it during StartupContinue).
            EnsureSafeParallelism();
            if (splashOk)
            {
                // Web renderer/UI consistency: the browser draws the UI into a fixed 1280x720
                // canvas WITHOUT applying the engine's UI autoscale transform, but the UI manager's
                // mouse hit-test divides by root.UIScale. With autoscale enabled on a 720p target that
                // UIScale is < 1 (observed ~0.906), so every UI click lands at the WRONG control (or
                // nowhere) — the user-facing "clicking UI elements does nothing" symptom. Pin the UI
                // scale to 1 (and disable autoscale) so render positions and hit-test positions agree.
                // Set here, before StartupContinue, so UserInterfaceManager._initScaling reads the
                // pinned values.
                try
                {
                    var cfgUi = IoCManager.Resolve<Robust.Shared.Configuration.IConfigurationManager>();
                    cfgUi.SetCVar(Robust.Shared.CVars.DisplayUIScale, 1f);
                    cfgUi.SetCVar(Robust.Shared.CVars.ResAutoScaleEnabled, false);
                    Report("browserUiScale", "display.uiScale=1, autoscale off (UI click targeting)");
                }
                catch (Exception e)
                {
                    Report("browserUiScale", $"ERROR {e.GetType().Name}: {e.Message}");
                }

                // Web playability: the huge RSI/texture preload (tens of seconds + significant wasm
                // heap on software renderers) is a one-shot warm-up the web client does not need.
                // Setting res.texturepreloadingenabled=false BEFORE StartupContinue (which runs the
                // preload) makes the boot fast and avoids the preload's memory spike, at the cost of
                // sprites loading on demand (RSIResource.Load handles lazy loading). The tile atlas
                // used by in-world rendering is built independently (IClydeTileDefinitionManager), so
                // skipping the preload does not disable world rendering.
                if (skipPreload)
                {
                    try
                    {
                        var cfg = IoCManager.Resolve<Robust.Shared.Configuration.IConfigurationManager>();
                        cfg.SetCVar(Robust.Shared.CVars.ResTexturePreloadingEnabled, false);
                        Report("skipPreload", "res.texturepreloadingenabled=false (on-demand sprite loading)");
                    }
                    catch (Exception e)
                    {
                        Report("skipPreload", $"ERROR {e.GetType().Name}: {e.Message}");
                    }
                }

                var cont = gcType.GetMethod("StartupContinue",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
                try
                {
                    var contOk = (bool)cont.Invoke(gc, new object?[] { headlessMode })!;
                    Report("StartupContinue(Headless)", contOk ? "ok" : "FAILED (startup returned false)");
                }
                catch (Exception e)
                {
                    var inner = e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;
                    var stack = inner.ToString() ?? "";
                    if (stack.Length > 2200) stack = stack[..2200];
                    Report("StartupContinue(Headless)", $"EXCEPTION {inner.GetType().Name}: {inner.Message}\n{stack}");
                }
            }

            // CRITICAL web-boot gap: the Headless startup path (which is what the reflectively-driven
            // web boot uses) does not go through the GUI loading sequence that initializes the
            // EntitySystemManager. Without it, EntityManager.System<T>() throws a NullReferenceException
            // (its SystemDependencyCollection is never built), and NO entity systems exist — the map
            // system can't run, the world can't render, players can't attach. Make sure it is
            // initialized here (idempotent), after putting the statically-bundled content assemblies
            // into the reflection manager so content systems are discovered too.
            EnsureEntitySystems();

            // Diagnostic (only in content-boot mode): Pidgin copies in the default ALC.
            if (options?.MountOptions.ZipMounts.Count > 0)
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()
                             .Where(a => a.GetName().Name == "Pidgin"))
                {
                    var alc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(asm);
                    results.Add(("DIAG Pidgin copy", $"{asm.GetName().Version} in ALC '{alc?.Name ?? "?"}'"));
                }

                // Reflection-discovery diagnostic: is the engine's runtime type scan finding the types
                // it needs under AOT (GetTypes / GetAllChildren<IPrototype>)? This pins why prototype
                // kinds like "entity" come back "unknown".
                try
                {
                    var rm = IoCManager.Resolve<Robust.Shared.Reflection.IReflectionManager>();
                    var kinds = rm.GetAllChildren<Robust.Shared.Prototypes.IPrototype>().ToList();
                    results.Add(("DIAG GetAllChildren<IPrototype>", $"count={kinds.Count} hasEntity={kinds.Any(t => t.Name == "EntityPrototype")}"));

                    var epType = typeof(Robust.Shared.Prototypes.EntityPrototype);
                    results.Add(("DIAG typeof(EntityPrototype)", $"{epType.FullName} (assembly={epType.Assembly.GetName().Name})"));

                    foreach (var asmName in new[] { "Robust.Shared", "Content.Shared" })
                    {
                        var asm = TryFindAssembly(asmName);
                        if (asm == null) { results.Add(($"DIAG GetTypes {asmName}", "assembly not found")); continue; }
                        try
                        {
                            var types = asm.GetTypes();
                            results.Add(($"DIAG GetTypes {asmName}", $"count={types.Length} hasEntity={types.Any(t => t.Name == "EntityPrototype")}"));
                        }
                        catch (Exception e)
                        {
                            results.Add(($"DIAG GetTypes {asmName}", $"THREW {e.GetType().Name}: {e.Message}"));
                        }
                    }
                }
                catch (Exception e)
                {
                    results.Add(("DIAG reflection", $"ERROR {e.GetType().Name}: {e.Message}"));
                }
            }
        }
        catch (Exception e)
        {
            results.Add(("EXCEPTION", $"{e.GetType().Name}: {e.Message}"));
            var full = e.ToString() ?? "";
            // Trim stack trace to the most useful part.
            results.Add(("EXCEPTION detail", full.Length > 6000 ? full[..6000] : full));
        }
        finally
        {
            BootComplete = true;
        }

        return results;
    }

    /// <summary>Fast, content-free boot: IoC graph + overrides + ClydeWebGL, for verifying the
    /// render pipeline (?rendertest) without the slow full content boot.</summary>
    public static IReadOnlyList<(string Stage, string Result)> RunMinimal()
    {
        var results = new List<(string, string)>();
        try
        {
            IoCManager.InitThread();
            results.Add(("IoC InitThread", "ok"));

            var deps = IoCManager.Instance!;
            var clientAssembly = typeof(IGameController).Assembly;
            var clientIoCType = clientAssembly.GetType("Robust.Client.ClientIoC")!;
            var displayModeType = clientAssembly.GetType("Robust.Client.GameController+DisplayMode")!;
            var headlessMode = Enum.ToObject(displayModeType, (byte)0);
            clientIoCType.GetMethod("RegisterIoC", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, new object?[] { headlessMode, deps });
            results.Add(("ClientIoC.RegisterIoC(Headless)", "ok"));

            var iclydeInternalType = clientAssembly.GetType("Robust.Client.Graphics.IClydeInternal")!;
            deps.Register<IClyde, ClydeWebGL>(overwrite: true);
            deps.Register(iclydeInternalType, typeof(ClydeWebGL), overwrite: true);
            deps.Register<Robust.Client.Utility.IDiscordRichPresence, NoopDiscordRichPresence>(overwrite: true);

            var iAudioManagerType = typeof(Robust.Client.Audio.IAudioManager);
            var iAudioInternalType = iAudioManagerType.Assembly
                .GetType("Robust.Client.Audio.IAudioInternal")!;
            deps.Register(iAudioManagerType, typeof(SSMV.WebClient.Audio.WebAudioManager), overwrite: true);
            deps.Register(iAudioInternalType, typeof(SSMV.WebClient.Audio.WebAudioManager), overwrite: true);
            deps.Register<Robust.Client.Audio.Midi.IMidiManager,
                SSMV.WebClient.Audio.Midi.WebMidiManager>(overwrite: true);

            var ifontManagerType = typeof(IFontManager);
            var ifontManagerInternalType = ifontManagerType.Assembly
                .GetType("Robust.Client.Graphics.IFontManagerInternal")!;
            var browserFontManager = new BrowserFontManager();
            deps.RegisterInstance(ifontManagerInternalType, browserFontManager, overwrite: true);
            deps.RegisterInstance(ifontManagerType, browserFontManager, overwrite: true);

            deps.BuildGraph();
            results.Add(("IoC BuildGraph", "ok"));

            var clyde = IoCManager.Resolve<IClyde>();
            if (clyde is ClydeWebGL webClyde)
            {
                FrameDriver.SetEngineClyde(webClyde);
                results.Add(("Resolve<IClyde> -> ClydeWebGL", "ok"));
            }
        }
        catch (Exception e)
        {
            results.Add(("EXCEPTION", $"{e.GetType().Name}: {e.Message}"));
        }

        return results;
    }

    /// <summary>Installs the browser Lidgren socket shim + connects the WebSocket relay so the real
    /// game NetManager in-browser can connect to the same server the desktop client uses.
    /// Outbound datagrams queue in JS until the WS opens; inbound datagrams feed the shim.</summary>
    public static bool InstallWebTransport(string wsUrl, string gameHost, int gamePort)
    {
        try
        {
            var remote = IPAddress.TryParse(gameHost, out var ip)
                ? new IPEndPoint(ip, gamePort)
                : new IPEndPoint(System.OperatingSystem.IsBrowser()
                    ? IPAddress.Loopback
                    : System.Net.Dns.GetHostAddresses(gameHost)[0], gamePort);

            var shim = new BrowserSocketShim(remote);
            WebSocketTransport.MessageReceived += shim.Enqueue;
            Lidgren.Network.NetSocketShimHub.Install(shim);

            // The headless/SwiftShader environment is slow; give the Lidgren connect more time and
            // retries so it reliably reaches Connected (production browsers are far faster).
            try
            {
                var cfg = IoCManager.Resolve<Robust.Shared.Configuration.IConfigurationManager>();
                cfg.SetCVar(Robust.Shared.CVars.NetConnectionTimeout, 90f);
                cfg.SetCVar(Robust.Shared.CVars.MaximumHandshakeAttempts, 40);
                // NOTE: the browser WebSocket game relay used to report a wildly inflated ping
                // (~400-750ms over a ~0ms loopback link) because the game datagram transport was
                // coupled to the render frame: datagrams only left the browser once per rAF frame and
                // inbound WS messages were only serviced after the whole (long) frame completed, so
                // Lidgren's measured RTT absorbed 1-2 full frame dwells. That inflated the ping-derived
                // prediction run-ahead and made the local player snap back and forth. This is now fixed
                // at the source (WebClient/Renderer: mid-frame event-loop yields in FrameDriver.OnFrame
                // + a frame-independent outbound flush pump in WebSocketTransport/ssmv.webgl.js), so we
                // no longer clamp net.predict_max_lag_ticks (default 1000 = desktop behavior; the clamp
                // cvar remains available if a residual environment ever needs it).
            }
            catch
            {
                // non-fatal
            }
            _ = WebSocketTransport.ConnectAsync(wsUrl);
            System.Console.WriteLine($"[ws] transport installed (relay {wsUrl} -> {remote})");
            return true;
        }
        catch (Exception e)
        {
            System.Console.WriteLine($"[ws] install failed: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Registers the statically-bundled content assemblies with the reflection manager and initializes
    /// the EntitySystemManager (entity systems). This is required for any in-world functionality (map/
    /// grid/physics/sprite systems); see the call site note about the Headless web boot skipping it.
    /// </summary>
    public static void EnsureEntitySystems()
    {
        try
        {
            var loaded = new List<System.Reflection.Assembly>();
            foreach (var name in new[] { "Content.Shared", "Content.Client", "Robust.Shared" })
            {
                var asm = TryFindAssembly(name);
                if (asm != null)
                    loaded.Add(asm);
            }

            if (loaded.Count > 0)
            {
                try
                {
                    var refl = IoCManager.Resolve<Robust.Shared.Reflection.IReflectionManager>();
                    try
                    {
                        refl.Initialize();
                    }
                    catch
                    {
                        // already initialized
                    }

                    // Best-effort: these assemblies may already be registered (mod loader / content
                    // preload) in which case LoadAssemblies throws "already loaded" — that's fine.
                    refl.LoadAssemblies(loaded);
                }
                catch (Exception e)
                {
                    System.Console.WriteLine($"[boot] EnsureEntitySystems LoadAssemblies skipped: {e.GetType().Name}: {e.Message}");
                }
            }

            var esm = IoCManager.Resolve<Robust.Shared.GameObjects.IEntitySystemManager>();
            var init = esm.GetType().GetMethod("Initialize", BindingFlags.Public | BindingFlags.Instance);
            init?.Invoke(esm, new object?[] { true });

            var entMan = IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>();
            var mapOk = entMan.SystemOrNull<Robust.Shared.GameObjects.SharedMapSystem>() != null;
            var xformOk = entMan.SystemOrNull<Robust.Shared.GameObjects.SharedTransformSystem>() != null;
            System.Console.WriteLine($"[boot] EnsureEntitySystems: mapSystemResolves={mapOk} xformSystemResolves={xformOk}");

            // The full client Startup (which locks the event-bus subscriptions and sets Started) is part
            // of the boot path that the Headless web run can leave incomplete. Without it, adding any
            // component (e.g. CreateMap -> map component) throws in EntityEventBus.EntAddComponent.
            // Run it if StartStill pending (idempotent).
            var emType = entMan.GetType();
            var startedProp = emType.GetProperty("Started", BindingFlags.Public | BindingFlags.Instance);
            var started = startedProp?.GetValue(entMan) is true;
            if (!started)
            {
                var startupM = emType.GetMethod("Startup", Type.EmptyTypes);
                if (startupM != null)
                {
                    startupM.Invoke(entMan, null);
                    System.Console.WriteLine("[boot] EnsureEntitySystems: ran EntityManager.Startup()");
                }
            }
            else
            {
                System.Console.WriteLine("[boot] EnsureEntitySystems: EntityManager already started");
            }
        }
        catch (Exception e)
        {
            // The esm.Initialize() failure surfaces here wrapped in TargetInvocationException;
            // unwrap it and print the full inner stack (which names the entity-system type whose
            // construction failed) so the browser console is actually diagnostic.
            var inner = e;
            while (inner is System.Reflection.TargetInvocationException && inner.InnerException != null)
                inner = inner.InnerException;
            if (inner is AggregateException agg && agg.InnerExceptions.Count == 1)
                inner = agg.InnerExceptions[0];

            var detail = (inner ?? e).ToString();
            if (detail.Length > 3000)
                detail = detail[..3000];
            System.Console.WriteLine(
                $"[boot] EnsureEntitySystems ERROR {inner?.GetType().Name}: {inner?.Message}\nDETAIL:\n{detail}");
        }
    }

    /// <summary>Web-only parallel-process override used during the boot. The engine's
    /// <c>ParallelManager</c> derives its process count from <c>thread.parallel_count</c> AND
    /// re-applies it to <c>ThreadPool.SetMaxThreads</c>, which is what actually bounds the TPL
    /// <c>Parallel.For</c> work the engine uses for prototype instantiation and serialization
    /// setup. The desktop uses N cores; the web build was forcing 1 (and the 1-thread ThreadPool),
    /// which serialized those load steps. <c>?threads=</c> sets this (default 1 for stability —
    /// using the second wasm thread is a real speedup but can intermittently race the mono-wasm
    /// runtime; see PERF.md). Lower than the desktop, set via query knob.</summary>
    public static int RequestedParallelCount = 1;

    /// <summary>
    /// Browser-WASM engine-compat fix: on wasm, <c>ThreadPool.GetAvailableThreads</c> can report 0,
    /// so the engine's <c>ParallelManager</c> sets <c>ParallelProcessCount = 0</c>. That makes every
    /// <c>Parallel.For(MaxDegreeOfParallelism = 0)</c> in the game (physics islands, sprite prep)
    /// throw <c>ArgumentOutOfRangeException</c> repeatedly once in a round. Pin the parallel count
    /// to a safe non-zero value for the web client. During the boot we additionally RAISE it
    /// (prototype/serialization setup are TPL Parallel.For* and need pool workers to actually
    /// parallelize — the engine's ParallelManager bounds them via ThreadPool.SetMaxThreads);
    /// passing an explicit count (e.g. 1 after the boot) restores the original gameplay behaviour.
    /// </summary>
    public static void EnsureSafeParallelism(int count = 0)
    {
        var effective = count == 0 ? Math.Clamp(RequestedParallelCount, 1, 4) : Math.Clamp(count, 1, 4);

        // Set the ThreadPool cap UNCONDITIONALLY first (must never be skipped): TPL Parallel/PLINQ
        // work (prototype instantiation, serialization setup) is bounded by available pool workers,
        // and the engine's ParallelManager re-applies its own count to this cap during startup.
        try
        {
            System.Threading.ThreadPool.SetMinThreads(Math.Min(effective, 2), Math.Min(effective, 2));
            System.Threading.ThreadPool.SetMaxThreads(effective, effective);
            System.Threading.ThreadPool.GetAvailableThreads(out var avail, out _);
            System.Console.WriteLine($"[parallel] thread.parallel_count={effective} threadPoolMax={effective} available={avail}");
        }
        catch (Exception e)
        {
            System.Console.WriteLine($"[parallel] ThreadPool set failed: {e.GetType().Name}: {e.Message}");
        }

        // Best-effort: align the engine's ParallelManager (it observes thread.parallel_count and
        // re-applies it to ThreadPool.SetMaxThreads). Only works once engine CVars are registered.
        try
        {
            var cfg = IoCManager.Resolve<Robust.Shared.Configuration.IConfigurationManager>();
            cfg.SetCVar(Robust.Shared.CVars.ThreadParallelCount, effective);
        }
        catch
        {
            // IoC/configuration not ready yet (e.g. before the engine registers CVars).
        }
    }

    private static readonly Dictionary<string, Assembly> s_defaultLoaded = new();
    private static Robust.Shared.ContentPack.IResourceManager? s_res;
    private static readonly List<string> s_handlerCalls = new();

    private static Assembly? TryFindAssembly(string simpleName)
    {
        try
        {
            var asm = Assembly.Load(new AssemblyName(simpleName));
            if (asm != null)
                return asm;
        }
        catch
        {
            // Not resolvable by name yet; fall through to scanning.
        }

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.GetName().Name == simpleName)
                return asm;
        }

        return null;
    }

    /// <summary>
    /// In default-context mode (SetUseLoadContext(false)) on mono-wasm, assemblies loaded via
    /// Assembly.Load(byte[]) are not resolvable by name from other default-context assemblies.
    /// This handler serves content assemblies and their dependencies from the mounted content pack
    /// so content and its deps (e.g. Pidgin) co-reside in the default ALC.
    /// </summary>
    private static void installDefaultContextContentHook(List<(string Stage, string Result)> results)
    {
        try
        {
            s_res = IoCManager.Resolve<Robust.Shared.ContentPack.IResourceManager>();
            System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += DefaultContextResolving;
            results.Add(("Hook Default.Resolving (VFS side-load)", "ok"));
        }
        catch (Exception e)
        {
            results.Add(("Hook Default.Resolving (VFS side-load)", $"ERROR {e.Message}"));
        }
    }

    private static Assembly? DefaultContextResolving(System.Runtime.Loader.AssemblyLoadContext ctx, AssemblyName name)
    {
        if (s_res == null || name.Name == null)
            return null;

        s_handlerCalls.Add(name.Name);

        if (s_defaultLoaded.TryGetValue(name.Name, out var cached))
            return cached;

        if (!s_res.TryContentFileRead($"/Assemblies/{name.Name}.dll", out var stream))
            return null;

        using (stream)
        {
            var buf = new byte[stream.Length];
            stream.ReadExactly(buf);
            var asm = Assembly.Load(buf);
            s_defaultLoaded[name.Name] = asm;
            return asm;
        }
    }

    internal sealed class NoopDiscordRichPresence : Robust.Client.Utility.IDiscordRichPresence
    {
        public void Initialize() { }
        public void Update(string serverName, string username, string maxUsers, string users) { }
        public void ClearPresence() { }
        public void Dispose() { }
    }

    /// <summary>
    /// Synthesizes a no-op implementation of the (internal) IFontManagerInternal via DispatchProxy,
    /// so the engine IoC graph can be built without native FreeType on WASM. Font glyph loading is
    /// a content-time concern (out of scope for the headless boot test).
    /// </summary>
    internal class NoOpDispatchProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null)
                return null;

            if (targetMethod.ReturnType == typeof(void))
                return null;

            if (targetMethod.ReturnType.IsValueType)
                return Activator.CreateInstance(targetMethod.ReturnType);

            return null;
        }
    }
}
