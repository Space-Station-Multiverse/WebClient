# Web Client — Engine Touch Ledger

> Running record of **every** change to engine code (the `RobustToolbox` submodule, SSMV fork
> `Space-Station-Multiverse/RobustToolbox`) made for the web client.
>
> **Merge-conflict strategy:** the upstream (SS14) is pulled regularly. To keep deltas small and
> re-appliable:
> 1. Prefer additive seams (new files, new interface impls, upstreamable features) over edits to
>    shared logic.
> 2. No engine edit goes unrecorded here; each entry notes the file(s) and purpose.
> 3. If a change can be made purely from `WebClient/` (external code), do that instead.
>
> **Current status:** see `README.md`.

(Quick editors note -- in the below sections, it seems AI proactively decided to include a section for each change about whether it recommends to try upstreaming if the change is more broadly useful than to just the WebClient port.  Even if/when the feature is stable, no actual upstreaming is planned/possible in reality, of course.  However, it may be useful info for other engine fork devs, so I have kept it.)

## Ledger

### `Robust.Shared/GameObjects/EntitySystemManager.cs` — skip broken entity systems (browser)
- `EntitySystemManager.Initialize()` used to let ONE entity system whose type failed to construct
  abort the ENTIRE entity-system graph: `BuildGraph()` throws, yet the half-registered `_systemTypes`
  remain, so the first `GetEntitySystem<T>()` later throws "Attempted to resolve type ... before the
  object graph for it has been populated" and the client never ticks. On the web this was hit by
  `Robust.Client.Debugging.DebugRayDrawingSystem` (a DEBUG-only visual-debug system) whose type fails
  mono-wasm AOT "VTable setup ... failed" at construction; it manifested as an all-black screen +
  repeating `[frame] tick failed: TargetInvocationException`.
- Fix (browser-only, behavior-preserving elsewhere): pre-flight each discovered system type with
  `CanConstructEntitySystem` (same single-ctor / ctor-param-from-parent rules as the IoC factory) and
  skip types that cannot construct; wrap the per-system construct+`Initialize()` in a try/catch and
  skip failures. The extra pre-construction is gated to `OperatingSystem.IsBrowser()` so the desktop
  does not double-construct every system at startup.
- **Upstream?** Yes — making system construction resilient to one bad type is genuine robustness;
  desktop behavior is unchanged.

### `Robust.Client/Graphics/Clyde/Clyde.RenderHandle.cs` — `ExtractTexture` tolerant of non-Clyde textures (browser)
- The desktop-only helper returned `atlas.ClydeTexture!` / cast `(ClydeTexture)texture`, both of which
  explode when the renderer's textures are NOT `Clyde.ClydeTexture` instances (the browser/WebGL
  renderer uses its own `WebTexture`). Now returns `ClydeTexture?` and null for those, keeping the
  source-relative region; the single browser-relevant caller (`SpriteSystem.HandleShaderLayer`)
  guards the null. Desktop behavior unchanged (its textures are always Clyde textures).
- **Upstream?** No (browser-renderer-specific); harmless on desktop.

### `Robust.Client/GameObjects/EntitySystems/SpriteSystem.Render.cs` — `HandleShaderLayer` null-guard (browser)
- `CopyToShaderParameters` layers NRE'd in `WorldTextureBoundsToUV` (`Arg_NullReferenceException`)
  for every such sprite on the web client because the atlas has no `Clyde.ClydeTexture` backer.
  Guarded: skip the shader-parameter setup when the texture has no Clyde backing (the web renderer's
  shaders are no-ops anyway). Desktop unchanged.
- **Upstream?** No (browser-renderer-specific).

### `Robust.Client/ResourceManagement/ResourceTypes/RSIResource.cs` — load-tolerance for malformed metadata (browser)
- `LoadPreTextureCommon` NRE'd (`Arg_NullReferenceException`) for some RSIs on the browser path. The
  loader now: bails with a warning when an RSI has no states, and skips (replacing with an
  empty-but-valid placeholder) an individual malformed/null state so one bad state no longer kills
  the whole RSI (which left item/inventory sprites missing). `RSIResource.Load` retries the whole
  load up to 3 times when a parse yields no states. `LoadPreTextureFolder` re-reads + re-parses the
  manifest once when the parsed `States` member comes back null. Diagnostics use `System.Console`
  (NOT the static `Logger`, whose lazy `ILogManager` resolve NREs during PreloadRsis before IoC is
  ready). Desktop unaffected (never hits these paths).
- **Upstream?** Maybe — defensive robustness (esp. the retry + the Logger-safe diagnostics) is
  genuinely safer; keep local for now.

### `Robust.Shared/Resources/RsiLoading.cs` — WASM-AOT robustness for RSI metadata (browser)
- The wasm-AOT runtime intermittently reads an `RsiMetadata` instance's `States` member as NULL on a
  LATER access even when an EARLIER access of the same object returned the array (a DIFFERENT RSI
  failed to load every boot — 0–3 RSIs per preload of 3121, plus on-demand loads during gameplay).
  Fixes, all behavior-preserving on desktop:
  - `RsiJsonMetadata` / `StateJsonMetadata` / `RsiJsonLoad` converted from positional RECORDS to
    plain classes with settable properties + parameterless ctors (setter-based STJ deserialization,
    no primary-ctor reflection).
  - `RsiMetadata` converted from a C# 12 primary-constructor class to an explicit-constructor class.
  - `LoadRsiMetadata(Stream)` reads the manifest fully into a string before deserializing.
  - `LoadRsiMetadataCore` tolerates a null/empty `states` member.
- **Upstream?** Maybe — any one of these is defensible robustness; combined they are web-only.

### `Robust.Server/Network/Transfer/ServerGameWebSocket.cs` — relay fixes
- **Per-frame log spam:** the `udp->ws` / `ws->udp` relay datagrams were logged at `Debug`, producing
  one line per game-state datagram (`[DEBG] net.transfer: udp->ws frame 508 bytes: …`) at the default
  level. Downgraded those two hot-path lines to `Verbose` (connect/disconnect stay at Debug/Warning).
- **Outbound (server→client) relay broken:** the relay's UdpClient was created with `new UdpClient()`
  then `udp.Connect(loopback:1212)`, which on a dual-stack host binds ambiguously so the game server's
  replies never reached the relay socket — the browser client sent datagrams and got nothing back, and
  the handshake never completed. Fixed by binding the relay socket explicitly to IPv4 loopback
  (`new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))`) and using connectionless
  `SendTo`/`ReceiveAsync` (filtering on the game endpoint). Verified: the browser then completes the
  connect handshake and joins the round.
- **Upstream?** Yes — both are genuine relay robustness fixes.

### `Robust.Shared/AssemblyInfo.cs` — `InternalsVisibleTo("SSMV.WebClient")`
- Lets the browser renderer (`ClydeWebGL`) use internal `Robust.Shared` map APIs it needs for the
  world pass (`SharedMapSystem.GetMapChunks`, `MapChunk.FilledTiles`). Mirrors the existing
  `Robust.Client` entry. Additive; desktop unaffected.
- **Upstream?** Maybe (downstream-consumer concern); keep local.

### Vendored Lidgren — browser socket shim (additive, empty-by-default)
- `Lidgren.Network/NetSocketShim.cs` — `INetSocketShim` + static `NetSocketShimHub` registration point.
- `Lidgren.Network/Sockets/NetFastSocket.cs` — `SendTo`/`ReceiveFrom` route to the shim when active.
- `Lidgren.Network/NetPeer.Internal.cs` — `BindSocket` (skip real socket in shim mode) and the receive
  heartbeat gate (`Poll`/`Available` → shim `HasData`); `InitializeNetwork` tolerates a null socket in
  shim mode.
- `Lidgren.Network/NetPeer.LatencySimulation.cs` — send-path assert tolerant of a null socket in shim mode.
- `Lidgren.Network/Platform/PlatformStandard.cs` — `NetUtility.GetNetworkInterface()` returns null on
  `OperatingSystem.IsBrowser()` (was `PlatformNotSupportedException` on WASM; every caller null-checks).
- **Why:** the browser has no UDP sockets; the web client runs the REAL NetManager/Lidgren with its
  socket shimmed to a WebSocket → server relay, so the whole game protocol is reused unchanged.
- **Verified:** the desktop/test harness captured byte-correct connect datagrams through the shim.
- **Upstream?** Yes — additive behind an empty hub.

### `Robust.Server/Network/Transfer/ServerGameWebSocket.cs` — game WebSocket→UDP relay (NEW, additive)
- Accepts browser WebSockets at `/api/game` and transparently relays UDP datagrams to the in-process
  game server socket (`net.port`, loopback). Keeps the game server seeing a normal UDP client.
- **Upstream?** Yes — additive, mirrors `ServerTransferImplWebSocket`.

### `Robust.Shared/Network/HttpClientHolder.cs` — WASM HTTP handler
- Selects the browser `HttpClientHandler` (fetch-backed) on browser; desktop/server behavior unchanged.
- **Upstream?** Yes.

### `Robust.Shared/ContentPack/PathHelpers.cs` — `GetExecutableDirectory` WASM fallback
- Falls back to `AppContext.BaseDirectory` when `Assembly.Location` is empty (browser WASM / single-file).
- **Upstream?** Yes.

### `Robust.Shared/ContentPack/ResourceManager.cs` — `MountContentDirectory` warn-not-throw
- Missing on-disk content dirs log a warning instead of throwing `DirectoryNotFoundException` (absent on WASM).
- **Upstream?** Yes.

### `Robust.Client/ResourceManagement/ResourceCache.Preload.cs` — several fixes
- `PreloadRsis` zero-height atlas guard (`Math.Max(currentHeight, 1)`).
- RSI-atlas max-size branch restricted to the real GL renderer (`if (_clyde is Clyde)`), so non-GL
  renderers (headless, WebGL) don't touch native GL.
- Browser RSI-atlas size capped to `min(2048, ResRSIAtlasSize)` on browser (keeps preload memory bounded).
- **`PreloadTextures` now honours `res.texturepreloadingenabled` for BOTH passes.** Previously that
  CVar only gated the texture pass; the heavy `PreloadRsis` step (can cost tens of seconds and
  significant wasm heap on software renderers) always ran. The web client sets the CVar to false
  BEFORE `StartupContinue` (see `EngineBootProbe.RunBoot(skipPreload)`) to skip the whole one-shot
  warm-up and load sprites on demand — a big boot-time/memory win that also avoids the preload's
  contribution to the wedge/OOM on slow hosts. Tile atlas for the world pass is built independently
  (`IClydeTileDefinitionManager`), so world rendering is unaffected.
- **Upstream?** Yes (a single renderer-neutral knob respecting the existing CVar is genuine robustness;
  desktop default of true is unchanged).

### `Robust.Client/Properties/AssemblyInfo.cs` — `InternalsVisibleTo("SSMV.WebClient")`
- Required so the browser renderer can implement `IClydeInternal` and use engine-internal types.
- **Upstream?** Maybe (downstream-consumer concern); keep local.

### `Robust.Shared/ContentPack/AssemblyTypeChecker.cs` — resolver tolerates empty load paths
- Skips null/empty disk-load paths (WASM has no `Assembly.Location`).
- **Upstream?** Yes.

### `Robust.Shared/ContentPack/ModLoader.cs` — two additive knobs
- `PreferContentPackDependencies` (default off).
- `PreloadedModules` (default-empty dictionary): lets content modules be reused from statically-bundled
  assemblies instead of byte-copies (required for WASM resolution).
- **Upstream?** Maybe/Yes — backend-compatible, desktop unaffected.

### `Robust.Client/GameController/GameController.cs` — skip LOH compaction on browser
- `GCSettings.LargeObjectHeapCompactionMode` is only set when not `OperatingSystem.IsBrowser()`
  (unsupported on WASM).
- **Upstream?** Yes.

### `Robust.Shared` — browser native-dep shims
- **zstd:** native zstd 1.5.7 compiled to WASM (`WebClient/nativelib/zstd.o`) and linked into the
  publish (`NativeFileReference` + `EmccExtraLDFlags -Wl,--export=ZSTD_*`); the engine's
  `SharpZstd.Interop` P/Invoke resolves in-browser (167 ZSTD_* exports). Verified live: the
  zstd-compressed string table decompressed in-wasm.
- **sodium (blake2b):** `Blake2BHasherStream.cs` + `RobustMappedStringSerializer.cs` — on
  browser, skip the native blake2b hasher (Finish returns zeros) and skip the string-package hash
  verification. The hash is an integrity check; "Sodium: stub-able" is the documented intent.
- **Upstream?** zstd = web-project + link flags only (no engine edit). sodium = additive, desktop untouched.

### `Robust.Shared/Threading/ParallelManager.cs` — run parallel work inline on single-worker runtimes
- `Process(IRobustJob)`, `Process(IParallelRangeRobustJob, int)` and `ProcessNow(IParallelRangeRobustJob, int)`
  now execute the job **inline on the caller thread** (and return `DummyResetEvent`'s already-set
  handle) when `ParallelProcessCount <= 1`, instead of queueing to the thread pool and having the
  caller block on a completion `WaitHandle`.
- **Why (browser-WASM):** with only a couple of wasm workers, a caller (main thread) that queues a
  pool job and then `WaitOne`s on its event can deadlock wasm's cooperative scheduler (the worker
  that must run the job needs the blocked main thread) — observed as the client freezing at exactly
  the `InGame` transition. Running serial work inline removes the wait entirely and is semantically
  identical for the `Platform.NumOfProcessors == 1` case.
- **Together with the web-side `thread.parallel_count = 1` pin (see `EngineBootProbe.EnsureSafeParallelism`)**
  this also prevents `ParallelProcessCount = 0` (wasm `ThreadPool.GetAvailableThreads` can return 0),
  which otherwise makes every `Parallel.For(MaxDegreeOfParallelism = 0)` throw
  `ArgumentOutOfRangeException` in a retry loop once in a round (physics islands, sprite prep).
- **NonNullable guard form:** `ParallelProcessCount = value == 0 ? Math.Max(1, oldWorker) : value;` was
  deliberately NOT changed here to avoid a native-platform behavior shift; the web pins the CVar to 1
  instead. An upstream drop could make this clamp unconditional (`Math.Max(1, …)`).
- **Upstream?** Yes (genuine robustness: when parallelism is 1, inline is strictly better than a
  one-task pool round-trip + wait).

### `Robust.Shared/Utility/ManagedBlake2B.cs` — optional managed hash
- A complete managed BLAKE2b (RFC 7693, 32-byte, half-key) written and validated against
  `hashlib.blake2b`; retained for future hardening. Not currently used (the sodium stub above suffices
  and is less risky under time pressure).

## How the browser path is wired (web-client side, no engine edits)

- `EngineBootProbe` boots the real `ClientIoC`/`GameController` reflectively, registers
  `ClydeWebGL`/`BrowserFontManager`/no-op Discord, static-bundles content modules, and (via
  `BootComplete`) gates the UI render until the boot finishes. `EngineBootProbe.EnsureSafeParallelism()`
  pins `thread.parallel_count` to 1 after every boot mode (see ParallelManager ledger entry).
  It also replaces the audio seams with browser implementations: `WebClient/Audio/WebAudioManager`
  (sound effects + music through Web Audio, replacing the no-op `HeadlessAudioManager`) and
  `WebClient/Audio/Midi/WebMidiManager` (a Web Audio soft-synth, replacing the native-Fluidsynth
  `MidiManager`). `wwwroot/ssmv.audio.js` is the browser-side Web Audio module (buffer cache,
  positional sources, panner/listener, MIDI soft-synth) exposed as `window.SSMVWebAudio`. Content
  loads `.ogg`/`.wav`/`.mid` files exactly as on desktop (engine `AudioResource`/`AudioSystem`/
  `IMidiManager` interfaces), so the same sound effects, music and MIDI play in the browser. No
  engine edits were needed — `IAudioInternal` / `IAudioManager` / `IMidiManager` / `IAudioSource`
  are all pre-existing seams. (Audio smoke test: `WebClient/Tools/audio_smoke.py`.)
  Packaging note: `SpaceWizards.NFluidsynth` is KEPT in the wasm bundle even though the web MIDI
  never uses it — the engine's `ClientIoC` always registers the (unused) desktop `MidiManager`,
  whose `NFluidsynth.Settings` field type mono must resolve at registration time, so the assembly
  is required for type resolution exactly like the pruned TerraFX stubs (~20 KB compressed; its
  native code is never called). Soundfonts (`*.sf2`/`.dls`, `Audio/MidiCustom/`) and `Maps/` are
  excluded from the content pack — see `Tools/make_content_pack.py`.
- `FrameDriver` drives the engine per-frame pipeline per rAF: `GameController.Input`/`Update`,
  ticks at the engine tick rate via `IClientGameTiming` (this is what lets `ApplyGameState` run and
  the client actually join), main-thread `ProcessPackets`, and the WebGL/WS outbound drains. The frame
  path uses **synchronous** JS interop (`WebGlBridge.FlushAsync`) so an `OnFrame` never deadlocks on an
  async JS continuation (which previously froze the frame loop and stopped inbound `OnWsMessage`
  intake at the `InGame` transition). `WebMidiManager` drives MIDI scheduling + spatial sync from the
  main thread (no extra wasm worker, unlike the desktop Fluidsynth MIDI thread).
- `ClydeWebGL` renders real textures/glyphs/rects, renders the engine UI (lazily creating the main
  window UI root, gated on boot completion), and drives the in-game HUD once `InGame`.
- Transport: `BrowserSocketShim` + `WebSocketTransport` (WebSocket pipe) + the server relay; activation
  via `?autoconnect=1` (defaults now point at `ws://127.0.0.1:1212/api/game` — the relay is served on
  the game server's status host, which is TCP `net.port`, **not** port 1211).
- Self-heal: `ssmv.webgl.js` reloads the page if a game WebSocket is open but the frame loop stops
  sending for 45s (last-resort recovery for the rare wasm thread race; hard reload retries the join).

## History (resolved work, kept for context)

- **Dynamic content-loading on WASM** (no ALC `Resolving`): resolved by statically bundling content
  assemblies + `ModLoader.PreloadedModules`.
- **AOT generic binding (`MissingMethodException`)**: resolved by publishing with
  `WasmEnableAOT=true` (`WasmStripILAfterAOT=false`, `PublishTrimmed=false`). Content-side
  `DocumentParsingManager` `Parser.SkipUntil` → `SkipManyThen(...).ThenReturn(Unit.Value)` kept in sync
  with upstream.
- **Threading:** wasm threads + COOP/COEP headers required; connect handshake required
  `WasmMaxThreads` ≥ 2 (a single worker starved Lidgren's dedicated network thread → nothing was ever
  sent). The mono-wasm timer `Lock` race is intermittent; boot is stable with the resolved worker count.
- **Networking root causes found & fixed in-session:** `System.Net.NetworkInformation` on WASM;
  `NetPeer`/`InitializeNetwork` NRE in shim mode; `Robust.Client.HWId.BasicHWId` file I/O on WASM;
  native zstd/sodium absent (see ledger above); environment-latency reliable-channel overflow
  (test/harness workaround: lower server `net.tickrate`).
- **UI boot crash:** a missing `UITheme` prototype (no content) and an unregistered UI window root were
  both fixed web-side (default content boot, `_initThemes` guard, lazy window-root creation gated on
  `BootComplete`).
- **Connect worked but the join stalled at `InGame` (2026-10-12, all web-side except the parallel
  manager ledger entry):** root causes found while driving a real connect end-to-end in headless
  Chrome — (1) `autoconnect` defaulted to `ws://…:1211/api/game` while the relay is on TCP 1212
  (fixed to 1212; the client had been connecting to nothing and timing out); (2) the `SetStatus`
  overlay used `eval()` of an interpolated JS statement, which threw `SyntaxError: Invalid or
  unexpected token` whenever the status text contained a quote/newline/backslash and aborted the
  component (replaced with a marshalled `SSMVWebGL.setRenderStatus(text)` call); (3) the parallel
  issues in the ledger entry above; (4) the async-JS-interop freeze described above. With these fixed,
  the client verifiably runs connect → handshake → `Connected` → `InGame` → player attach
  (`Attaching local player to … MobMoth/MobDwarf/…`) → `GameplayState`, with the game HUD
  (announcements, chat input, hotbar) rendering in-browser (vision-verified).
- **Environment caveats (not code bugs):** this dev box renders via headless SwiftShader (very slow);
  the massive initial game-state flood can transiently hit the wasm 2 GiB limit (rare
  `OutOfMemory` in text-JSON marshalling) or hit an intermittent mono-wasm thread race (the doc'd
  TimerQueue/threading hazard) that wedges the main thread — the self-heal reload recovers from the
  latter. Real hardware browsers are expected to be far more robust.

## Planned / future engine touches (not yet done)

- [ ] Browser-capable world/grid/entity rendering is web-side (`ClydeWebGL`); no engine edit expected.
- [x] Web Audio `IAudioManager` — web-side seam (implemented: `WebClient/Audio/WebAudioManager`
      + `Midi/WebMidiManager` + `wwwroot/ssmv.audio.js`; no engine edits).
- [x] WebSocket game transport is DONE (relay + socket shim); the transport seam is upstreamable if
      desired.

## 2026-10-15 — Gameplay-input & rendering correctness session

All changes below are **web-client-side** (`WebClient/`) with **no engine edits** (the only content-pack
change is described under packaging). Fixed and verified live in headless Chrome:

### `Tools/make_content_pack.py` — include `keybinds.yml` (UNBLOCKS ALL INPUT)
- Re-enabled packaging of `Resources/keybinds.yml` (it had been deliberately excluded because its
  `KeyBindingRegistration` deserialization was believed to trip WASM-AOT serialization — that is no
  longer the case). **Without it, `InputManager.Initialize()` loads ZERO keybindings**, so Escape/F1
  menus, WASD movement, the backtick console and every other bound function did nothing in the
  browser. This was the root cause of "no input works in gameplay". Verified: Escape opens the
  Game Menu, ` increments the debug console, movement binds fire.
- **Upstream?** N/A (packaging).

### `Renderer/ClydeWebGL.cs` — real viewport screen↔world conversions
- `Viewport.LocalToWorld`, `WorldToLocal`, `GetWorldToLocalMatrix` were stubbed to `default`; every
  world-facing click/interaction then tried to convert with Map=0 and logged "unknown map id". Now
  mirror the desktop `Clyde.Viewport.cs` maths. `RenderScale` default fixed to `Vector2.One`.
- `DrawWorldGrids` gained the missing neighbor-aware **tile edge pass** (`DrawWorldTileEdges`,
  mirror of `Clyde._updateChunkEdges`): when an adjacent tile has a higher edge-sprite priority its
  rim is drawn over this tile (snow/dirt/asteroid blending), with a cached fast-fail when no tile def
  in the game defines edge sprites. Previously the web client never rendered tile edges at all.
- Wired `DummyWindow.TextInputStart/Stop` (and `ClydeWebGL`) to focus a hidden browser input so the
  engine's LineEdits can receive typed text (see JS change).
- **Upstream?** No (browser-renderer specific).

### `Renderer/WebGlBridge.cs` + `Renderer/BrowserFontManager.cs` + `wwwroot/ssmv.webgl.js` — correct glyph metrics
- The browser glyph rasterizer now returns, per glyph, the real pen-relative **bearingX/bearingY**
  and **advance** (from the canvas baseline + measureText). The engine's `CharMetrics` previously got
  a constant bearing (so glyphs sat at random vertical heights) and `width+8` advance (wrong,
  monospaced-looking spacing). Text now lays out on a consistent baseline with proportional spacing.
- **Upstream?** No (browser-specific).

### `Renderer/FrameDriver.cs` — runtime diagnostics (inactive unless called)
- Added `[JSInvokable]` `GetInputDiag()`, `GetWindowsDiag()`, `GetEntitySpriteDiag()` and input
  unmapped-key logging to diagnose input/UI/sprite-state issues from devtools (`DotNet.invokeMethodAsync`).

### `Renderer/WebGlBridge.cs`, `ClydeWebGL.cs`, `js` — browser text input
- The engine needs browser text events (typing/IME/paste) which only fire on a **focused editable
  element**; the WebGL canvas is not one, so nothing was ever typed. Added a hidden offscreen input
  that is kept focused (re-focused after any click) and forwards `beforeinput`/`insertText` to
  `OnText`. Verified live: clicking the chat input focuses the line edit and typed text is sent
  (`say "single"`).

### `Probe/EngineBootProbe.cs` — pin browser UI scale to 1
- The browser renderer draws the UI into the fixed 1280×720 canvas WITHOUT applying the engine's UI
  autoscale transform, but `UserInterfaceManager` divides mouse positions by `root.UIScale` for hit
  testing (autoscale produced ~0.906 here) — **every UI click landed on the wrong control / nowhere**.
  Set `display.uiScale = 1` and `interface.resolutionAutoScaleEnabled = false` before `StartupContinue`
  so render and hit-test coordinates agree. Verified: clicking the chat/console inputs now focuses them.

### Task-3 (sprite/atlasing) conclusion
- Programmatically verified (via `GetEntitySpriteDiag` against the live game): for every nearby
  sprite entity (player, walls, windows, grilles, chairs, tables, machines) the RSI state resolution
  (`layer.ActualState != null` with icon counts) is **correct**, including walls' neighbor-variant
  states (`plastitanium0..6`, `solid0..6`). Atlas regions are internally consistent; a "wrong state"
  regression is not reproducible in the current build.

### `Renderer/WebRenderHandle.cs` — apply `DrawingHandleBase.Modulate` (UI tinting / white buttons)
- The engine's `UserInterfaceManager` sets `DrawingHandleBase.Modulate` per control
  (`modulate * ActualModulateSelf`) and the buttons' sheets apply a palette tint via
  `Control.StylePropertyModulateSelf` (e.g. the dark-blue button palette). The web screen/world
  handles **ignored `Modulate` entirely**, so every button rendered at the raw (white) tint of its
  base texture — the whole UI had pure-white button backgrounds. All `DrawRect`/`DrawTextureRectRegion`
  /`DrawCircle`/`DrawLine` now multiply their color by `Modulate` (matching the desktop; `DrawPrimitives`
  with per-vertex colors stays unmodulated like the engine docs specify). Verified: all buttons
  (menu bar, chat channel selector, escape menu, action bar) render dark blue-grey, sprites no longer
  show untinted white fills.
- **Upstream?** No (browser-renderer specific).

### `Renderer/ClydeWebGL.cs` — correct world-sprite render order
- The old y-sort used the entity's WORLD Y position; the engine actually sorts by the sprite's
  **screen-space bounding-box top** (`Clyde.Sprite.SpriteSortItem._ySort = SpriteScreenBB.Top`), which
  accounts for differing sprite heights/offsets and the flipped view. Entities are now keyed by
  `(DrawDepth, RenderOrder, projected screen-BB-top, Uid)` exactly like the desktop. This removes
  wrong-layering between sprites of different sizes at the same location and the resulting visual
  z-discord. Verified: no z-flicker in frame-burst capture, dirt/floor order correct.

### Tile-edge (neighbor) tiles — live-verified
- With the console (`tilereplace FloorSteelMono FloorDirt`) a real dirt patch (5 variants +
  `edgeSprites`) was painted on a steel floor. The web client rendered: distinct dirt **variants**
  per tile, raised dirtside **rims bordering the grey floor** on the correct side, and clean
  boundaries — confirming the edge-sprite (neighbor-aware) tile pass works like the desktop
  (`Clyde._updateChunkEdges`). Previously the web client rendered NO tile edges at all.

### Wrong-sprite (`pineapple → box3`/slice) + server crash — final fixes

- **Web-side V-orientation fix** (`ClydeWebGL.EmitWorldTexQuad`): world sprites now pass region V directly
  (no extra `1 - v`). The tile pass (region rects direct) renders correctly and established v=0=image-top;
  the extra flip sampled one atlas row down. Kept (world renders upright).
- **Atlas layout made corruption-proof (`RSIResource.cs` + `RsiLoading.cs`, engine):** the browser-WASM
  runtime intermittently corrupts RSI metadata reads (a different RSI every boot), shifting the atlas
  layout so a state's region pointed at another state's pixels (box3/slice across sessions). `FrameCounts`
  are now derived from the **actual state PNGs** (ground truth, cannot be corrupted) instead of the parsed
  delay table, and `LoadPostTexture` clamps regions to each state's own frame count. Layout is now
  deterministic and consistent for any parse (valid content is byte-identical).
- **Server crash on desktop connect (`RsiLoading.LoadRsiMetadata(Stream)`):** the StreamReader closed the
  caller's stream (`leaveOpen` now true) → `AssetPassPackRsis.PackRsi` got `ObjectDisposedException` when
  a desktop client connected. Fixed.

### `Renderer/WebRenderHandle.cs` — `Box2Rotated` quad corner→UV order (browser)
- `DrawTextureRectRegion(Texture, in Box2Rotated, …)` emitted the quad corners in the wrong order
  (old: `(BL,TL,BR,TR)` fed to `EmitWorldTexQuad(a,b,d,c)`), which mapped world-BL→image-TL and
  world-TL→image-TR — a 90°-rotated sample for rotated (UI) sprites. Now passes `(TL,TR,BL,BR)` as
  `(a,b,c,d)` so world-BL→image-BL, world-BR→image-BR, world-TL→image-TL, world-TR→image-TR, exactly
  matching the desktop `Clyde.RenderHandle.DrawTextureRectRegion(Box2Rotated)` (`GetCorners` →
  `DrawTextureWorld(bl,br,tl,tr)` → `Clyde.DrawTexture` maps bl→BottomLeft, br→BottomRight, tr→TopRight,
  tl→TopLeft). Latent (the common Box2 sprite path already matched the desktop); fixed for correctness.

### GPU-texture ground-truth verification (no code change; confirms the render pass is correct)
- Dropped `dumpTexture(id)` (GL `readPixels` + row-flip → top-down PNG) and `findByRegionMean(…)` into
  `wwwroot/ssmv.webgl.js`, plus `[JSInvokable]` `GetPlayerPosDiag()` / `GetTileDiag()` in `FrameDriver.cs`.
- **RSI atlases are pixel-perfect on the GPU:** the wall atlas (192×192) and puddle atlas (160×128)
  dumped from the live web GPU and diffed against a native `GenerateAtlas` reproduction → **0 mismatched
  px**; the sampled regions (wall `plastitanium4`, puddle `splat15`) match source opaque-mean exactly.
- **Tile (floor) atlas is pixel-perfect on the GPU:** the 672×672 tile atlas (129 defs) dumped from the
  web GPU; every sampled floor cell (`tiles-steel-floor`→`gray.png`, `tiles-steel-floor-mini`→
  `gray-mini.png`, `tiles-plating`→`plating.png`, `tiles-dark-floor-mono`→`dark-mono.png`) matches its
  source with **maxRGBdiff=0**.
- **Floor "multi-colour checkerboard" is not a bug:** the in-world floor is genuinely a mix of light-grey
  `steel-floor` (RGB≈123) + dark `plating`/`dark-mono` (RGB≈43–64) tiles (server data, same on desktop),
  plus the blood spill. The web renders each tile at its correct grid position with its correct
  pixel-perfect texture; the apparent "scrambling" is the real mixed floor + adjacent rooms seen at a
  different zoom than the desktop, not a mis-sampled region.
- **Blood/puddle is blocky (full `splat15` tiles) on BOTH clients** — consistent, so the puddle render
  matches the desktop.
- **Prominent green floor in the web is genuine grass, not a bug:** the "green" regions are `tiles-grass`
  (`/Textures/Tiles/Grass/grass.png`, a 6-variant 192×32 strip, mean RGB ≈ [75,95,56]). All 6 variants
  were located in the live 672×672 tile atlas and diffed against source: v0..v5 → atlas cells
  (192..352, 96) each with **sumdiff=0 / maxRGBdiff=0**. So the web renders grass pixel-perfectly at the
  correct grid positions; the desktop shows the same grass but tinted by a magenta/purple room light and
  framed at a different (more zoomed-out) camera, which is why the A/B looked different.

### WASM DNS crash — `System.Net.Dns` on browser must not be called (browser)

- **Symptom (real, reproducible off-box):** on a second machine the web client reached MainScreen
  (textures rendering), then died: `[MONO] Process terminated.` + `System.PlatformNotSupportedException:
  SystemNetNameResolution_PlatformNotSupported` from `JSSynchronizationContext.Pump`, plus
  `ExitStatus 1` / `RuntimeError: unreachable` / `OnFrame failed: Assert failed: .NET runtime already
  exited with 1`.
- **Root cause:** the client connects to the game as `localhost` (a HOSTNAME — `CommandLineArgs`
  defaults `connectAddress = "localhost"`, and the `GameController` autoconnect at
  `Robust.Client/GameController/GameController.cs` builds `DnsEndPoint(uri.Host, 1212)`). The connect
  goes through `NetManager.ResolveDnsAsync` → `System.Net.Dns.GetHostEntryAsync(host)`, but **WASM has
  no native DNS**, so `Dns.*` throws `PlatformNotSupportedException`. That exception is only caught as
  `SocketException`, so it escapes an awaited continuation on the main-thread async pump → the mono
  runtime terminates the process (the whole page is left "stuck").
- **Fix (browser-safe DNS):** never call `System.Net.Dns` on the browser. The browser resolves real
  hostnames itself for the WebSocket/relay transport, so a nominal `IPAddress.Loopback` placeholder is
  all the (shimmed) lidgren sockets need.
  - `Robust.Shared/Network/NetManager.ClientConnect.cs` — `ResolveDnsAsync` returns
    `[IPAddress.Loopback]` for hostnames on `OperatingSystem.IsBrowser()`, plus a defensive
    `catch (PlatformNotSupportedException)`.
  - `Lidgren` `NetUtility.Dns.cs` — `ResolveAsync`/`Resolve` return the loopback placeholder on
    browser (same `PlatformNotSupportedException` guard) instead of crashing.
- **Web-side (WebClient, not engine):** `EngineBootProbe.InstallWebTransport` builds the shim
  `remote` endpoint from loopback on browser for a hostname `gameHost` (was calling
  `Dns.GetHostAddresses` which threw).
- **Upstream?** Yes — WASM DNS guards are genuine platform robustness (desktop/server behavior
  unchanged: IPs parse as before; hostnames still resolve via real `Dns` off-browser).

### `Renderer/ClydeWebGL.cs` — AtlasTexture V-region was one frame-row off (world sprites/walls/puddles)

- **Symptom:** in-game, most entity sprites sampled the wrong image — e.g. the machine frame drew the
  console, the steel sheet stack drew nothing, and walls/puddles did not connect (each state showed its
  neighbour). Floor *tiles* were fine (tiles use the tile-atlas region path, not `TryResolveTexture`).
- **Root cause:** `TryResolveTexture` computed the atlas V as
  `v0 = n.Top + (sub.Top/at.Height)*n.Height; v1 = n.Top + (sub.Bottom/at.Height)*n.Height;`. But
  `AtlasTexture.NormalizedSubRegion` is y-up (image top = `n.Top`, bottom = `n.Bottom = n.Top - n.Height`)
  and `sub` is a y-down `UIBox2`. Adding `n.Height` made the bottom edge sample one whole frame-row
  ABOVE the region, so every multi-state RSI showed the state packed above it (and single-state sprites
  clamped to a 1px strip). Atlas packing/order itself was verified correct.
- **Fix:** for the **world** path use `v0 = n.Top - (sub.Top/at.Height)*n.Height`, `v1 = n.Top -
  (sub.Bottom/at.Height)*n.Height` (matches desktop `DrawTextureWorld(AtlasTexture)` which passes
  `NormalizedSubRegion` straight through, tl→Top/bl→Bottom). Broke it out behind a `worldSpace` flag so
  the **screen/UI** path (which applies its own `1-v` in `EmitScreenTexQuad` and already rendered
  correctly) is untouched.
- **Verified:** desktop math matched exactly; `?worldtest=1` now draws the emergency toolbox as the
  correct red toolbox (previously it would be a 1px strip / wrong state).
- **Upstream?** No (browser renderer specific).

### `Renderer/ClydeWebGL.cs` + `wwwroot/ssmv.webgl.js` — world overlays + batched rendering + per-pixel light FBO (web-side, implemented)

- **World overlays (gas/purple, damage, health bars, puddles, parallax):** the web renderer used to
  bypass `Clyde.HLR.RenderOverlays` entirely, so `GasTileVisibleGasOverlay` (the purple "bad air" haze),
  `DamageOverlay`, `EntityHealthBarOverlay`, `PuddleOverlay`, `ParallaxOverlay` etc. never drew even
  though `OverlayManager.FrameUpdate` ticks. Added `ClydeWebGL.DrawWorldOverlays(vp, eye, space)` which
  mirrors `Clyde.HLR.RenderSingleWorldOverlay`: iterate `IOverlayManagerInternal.AllOverlays` whose
  `Space` includes the requested `OverlaySpace`, build an `OverlayDrawArgs(space, null, vp, _renderHandle,
  bounds, mapUid, mapId, worldAabb, worldBounds)` (using the same `GetAABB`/`CalcWorldBounds` math) and
  call `overlay.BeforeDraw(args)` / `overlay.Draw(args)` with the web `WorldHandle`, in a best-effort
  try/catch. Wired into `RenderViewportWorld` at the correct spaces: `WorldSpaceBelowWorld` before tiles
  (parallax/gas), `WorldSpaceBelowEntities` before sprites, `WorldSpaceEntities` / `WorldSpaceBelowFOV`
  / `WorldSpace` after sprites.
  - Note: `IOverlayManagerInternal`/`OverlayDrawArgs`/`Overlay.Draw` are internal to `Robust.Client`
    (accessible via the existing `InternalsVisibleTo("SSMV.WebClient")`). `SharedMapSystem` must be
    obtained via `entMan.System<SharedMapSystem>()`, **not** `IoCManager.Resolve` (unregistered).
- **Batched renderer (performance):** `ssmv.webgl.js` previously issued one `gl.drawArrays`, one
  dynamic-`bufferData` (VBO allocation), and per-quad uniform sets for EVERY quad. Retrofitted the
  command parser to accumulate vertices into persistent `Float32Array`s and draw only in batches (per
  texture/program run + one at each state break + one at end of stream): a frame that emits ~1800 world
  quads now issues ~550 draw calls instead of ~1800(+1800 VBO allocs). Solid and textured quads are
  triangulated (6 verts) and drawn as `TRIANGLES`. Ordering is preserved (flush on state/format change:
  clear, scissor, light-span ops, texture/program switch).
- **Per-pixel lighting (light FBO + shader multiply):** replaces the old per-object tint when the
  browser supports a working framebuffer. The desktop viewport RT model, adapted to screen-space:
  - New opcodes `ambient` (3f), `occl` (var-length occluder polygons), `light` (8f:
    ndcX,ndcY,radiusPx,r,g,b,falloff,castShadows), `lightbegin`, `lightend`.
  - `ClydeWebGL.RenderViewportWorld`, when `eye.DrawLight && WebGlBridge.LightingSupported`, emits the
    ambient floor (`_ambientLight` 0.16/0.16/0.20) + the view's `OccluderComponent` polygons (world ->
    screen NDC, `EmitOccluders`) + each in-view `PointLightComponent` (screen NDC center, radius in px
    via `_worldToPixel.M11`, plus its `CastShadows` flag) and brackets the whole world pass in
    lightbegin/lightend.
  - JS renders the light pass into an offscreen 1280x720 FBO (RGBA + a DEPTH24_STENCIL8 renderbuffer):
    clear to ambient, then per shadow-casting light a **2D stencil shadow volume** is built — every
    occluder polygon edge that is back-facing w.r.t. the light is extruded away from the light into the
    stencil buffer (union via REPLACE), and the light's additive radial-gradient quad is drawn only where
    the stencil is clear (`NOTEQUAL 1`). Non-shadow lights skip the stencil step. This reproduces the
    desktop's "walls block light" behaviour using stencil shadow volumes instead of the desktop's
    VSM depth-map rows (`Clyde.LightRendering`).
  - Every textured draw inside the span multiplies `fragColor = tex * color * lightmap(gl_FragCoord/
    uScreenSize)` in the fragment shader; the screen-space UI pass after `lightend` stays unlit (matches
    the desktop viewport-RT compositing).
  - When `eye.DrawLight` is false, nothing is emitted and the world renders fully lit (desktop parity).
  - When the FBO is unavailable, `LightingSupported` is false and the C# **per-object tint** fallback
    (`GatherLights`/`LightAt`, ambient floor + quadratic point-light falloff, `handle.Modulate`) is used
    instead — the two paths never stack (`LightAt` returns white while `_fboLightActive`).
  - Caveat (fallback only): query `PointLightComponent` (the concrete client component), not the
    abstract `SharedPointLightComponent` base (throws `Arg_NullReferenceException`).
- **Occluder light shadows: implemented** as 2D stencil shadow volumes (above). Still future work:
  **FOV** (the eye's field-of-view darkening — the desktop's separate FOV depth map), soft shadow
  filtering, and the desktop's wall-bleed post pass. Light occlusion (walls blocking light) is in.
- **Verified (full GUI Chrome, real engine + game server):** game connects, joins a live round as a real
  player, world + HUD render; frame stats show batching (~1900 quads -> ~600 draw calls) and the lighting
  path active (`light:{ready,lit:true,lights:36,occluders:42,ambient:0.16}`); zero shader/GL/command
  errors. A standalone `SSMVWebGL.selfTestShadows()` renders a synthetic light + occluder into the FBO and
  reads the lightmap back: lit side = 240, behind-occluder = 0 (`SHADOWS_OK`) — proving walls block light.
  - **Actual texture footprint (measured via `SSMVWebGL.getTextureStats()`)**: ~2916 textures = **~430 MB**
    of RGBA (largest single: one 3072x3072 = 36 MB; several 1920x1080 = 8 MB each). So "small pixel
    sprites" are not the issue — the cost is a handful of very large generated images (parallax/backdrop
    textures + big atlases). This is a future optimisation target (streaming/atlas management), **not** a
    blocker. (An earlier note here guessed "~2GB / VRAM exhaustion" — that was wrong; the real number is
    ~430 MB.)
  - **Occluder shadows now block light** (2D stencil shadow volumes). Light no longer bleeds
    through walls, so lit rooms read as lit and corridors/unlit rooms stay at the dark ambient — the main
    desktop-parity win. Remaining polish: FOV darkening (a separate pass), soft-shadow filtering, and the
    desktop's wall-bleed post pass.
  - **The hardware (virgl/GT 1030) WebGL context is lost during gameplay on this VM**; SwiftShader is the
    stable local path. The cause is unconfirmed (likely a virtio-gpu/virgl or ANGLE instability, not
    necessarily VRAM — see the 430 MB figure). Ordinary desktop GPUs are expected to be fine; this needs
    separate investigation if VM-GPU testing is required.

### Robust.Shared/CVars.cs + Robust.Client/GameStates/ClientGameStateManager.cs — `net.predict_max_lag_ticks` (implemented 2026-11-10)

**Not a disable-prediction workaround — client prediction stays fully enabled.** The jitter's real
cause was twofold (see BUG-003): (1) the web frame loop did not replicate `GameLoop.Run()`'s timing
bookkeeping (fixed in `WebClient/Renderer/FrameDriver.cs` — `StartFrame`, `InSimulation`,
`CurTick`/`TickRemainder` advancement, `RealTime-LastTick` pacing with the `MaxQueuedTicks` clamp, and
unpausing `GameTiming`), and (2) the browser WebSocket game relay reports a wildly inflated ping
(~400-750ms over a ~0ms loopback link), which inflates the prediction target by `ceil(TickRate*ping)`
ticks (~8 here) so the client over-predicts ~1s and snaps back on every authoritative state.

Engine touch: added a CLIENTONLY cvar `net.predict_max_lag_ticks` (default `1000` = effectively
unlimited, so **desktop is unchanged**) and clamp `lagTickCount` to it in
`ClientGameStateManager.ApplyGameState`. The web boot sets it to `2` (`EngineBootProbe.cs`), bounding
the bogus-ping overrun to ~2 ticks while keeping prediction responsive. (If the transport's ping were
ever fixed at the source, this cap becomes a no-op.)

(The earlier `net.predict=false` and apply-count/`Math.Clamp` experiments were reverted.)

### Bug: using a tile tool (e.g. the fire axe) on a ground tile crashed the web client (content-side fix)
- **Symptom (reported + exact stack from a real browser):** picking up a fire axe and using it on a
  floor tile "crashed the game". The wasm runtime died with
  `DebugAssertException: Left cannot be greater than Right` at
  `Robust.Shared.Maths.Box2.Validate` ← `Box2..ctor` ← `Content.Client.DoAfter.DoAfterOverlay.Draw`
  → `[MONO] Process terminated. Assertion failed.` + `MONO_WASM: Assert failed: .NET runtime already
  exited with 1`.
- **Root cause:** using the fire axe (a `ToolTileCompatible` tool) starts a do-after, whose progress
  bar is rendered by `DoAfterOverlay.Draw`. It builds
  `new Box2(Vector2(StartX, 3)/ppm, Vector2(xProgress, 4)/ppm)` with
  `xProgress = (EndX - StartX) * elapsedRatio + StartX`, and `elapsedRatio` was only upper-bounded
  (`Math.Min(1, …)`) — never lower-bounded. When the client game timing momentarily lags a do-after's
  `StartTime` (`time < StartTime`, which the web client's timing can produce around reconnects /
  session-status changes), `elapsed` goes negative → `elapsedRatio < 0` → `xProgress < StartX` →
  `Box2(left > right)`. Desktop never sees it (Release strips `Debug.Assert`; timing is consistent),
  but the web client ships a DEBUG build (`Compile Options: DEVELOPMENT;TOOLS;DEBUG;CLIENT_SCRIPTING`),
  so `Box2.Validate` throws `DebugAssertException` on the main thread, which mono-wasm turns into a
  hard runtime termination.
- **Fix (content-side, `Content.Client/DoAfter/DoAfterOverlay.cs`):** clamp `elapsed` to ≥ 0,
  clamp both `elapsedRatio` computations to `[0, 1]`, and clamp `xProgress` to `[StartX, EndX]`, so a
  not-yet-started do-after renders an empty bar instead of constructing an invalid `Box2`.
  Deterministically verified with a standalone harness: the pre-fix math aborts with the exact
  reported assertion for `elapsed < 0`; the post-fix math builds a valid box for any input.


### World click registration — corrected diagnosis and regression checks (2026-12-13)
- **Reproduced:** real Chrome clicks on opaque plastic left the stack on the floor. The click map
  accepted the point, but the world-space sprite query omitted the stack and returned distant
  entities. Direct queries of the same local tree, using independently transformed bounds, were
  correct. Switching query collection types changed which points failed but did not fix all pixels.
- **Engine fix (`Robust.Shared.Maths/Matrix3Helpers.cs`, `Box2Rotated.cs`):** construct the returned
  `Box2` from the four SIMD lanes instead of returning `Unsafe.As<Vector128<float>, Box2>(ref aabb)`.
  Explicit value copies avoid the browser runtime's bad handling of the reinterpreted SIMD
  temporary when the bounding-box helpers run inside component-tree queries. Both TransformBox
  overloads and CalcBoundingBox use the same safe return convention.
- **Previous B2DynamicTree workaround removed:** replacing the 25 `Unsafe.Add` node accesses was
  not sufficient and is not necessary with the bounds fix. Restored B2DynamicTree.cs exactly to
  its tracked version, rebuilt/published, and repeated the full opaque-pixel and real-pickup tests.
  The original tree also passes all nine desktop DynamicTree tests and the browser tree self-test.
- **Web renderer fix (`Renderer/ClydeWebGL.cs`):** retain the owning `IViewportControl` on each
  Clyde viewport. The previous per-frame capture was reset before the UI-composite fast path,
  which renders the live world without drawing the cached UI controls. Those frames fell back to
  EyeManager.MainViewport, which gameplay can reassign to the root container. Persisting the
  viewport's owner keeps the render projection aligned with the actual input viewport on cached
  frames and after resizing. The control reference is cleared when the viewport is disposed.
- **Renderer A/B:** reproduce GameplayState.Startup's root-viewport assignment in Chrome. The
  old projection misses 309 of the stack's 510 opaque pixels at 1365x769. The corrected projection
  accepts all 510, and nine real pickups succeed under the same reassignment.
- **Repeatable test:** `Tools/test_world_clicks.py` selects points from the source PNG and the
  quad actually emitted by RenderSprite, without choosing only points accepted by the click map.
  It scans every opaque pixel and uses CDP mouse events to pick up nine different areas, checking
  that the active hand still holds the stack after a server-update interval, then drops it again.
  The final fixes passed 25,500 opaque-pixel checks and 45 actual Chrome pickups across 1280x720,
  1920x1080, 1365x769 with root reassignment, and fresh Chrome sessions (including the standalone
  test runner). Desktop geometry tests: 41/41; browser transform checks: 2000 with no mismatches.
- **Compilation note:** earlier notes attributed this to AOT without establishing that mode. The
  installed SDK gates AOT on `RunAOTCompilation`, not the current project's `WasmEnableAOT`
  property. The verification above exercises the actual published browser runtime.

*Update this file whenever an engine edit lands.*

## Prototype baking (web load speed) — 2026-12

Additive, upstreamable web-load-speed work. The slowest web boot step is parsing the content's
prototype YAML into `DataNode`s (~21s measured in-browser; prototype instantiation + shared-channel
`AfterDeserialization` hook dispatch are the next costs). Baking ships pre-parsed DataNodes so the
client skips the parse entirely.

- **`Robust.Shared/Prototypes/PrototypeBaking.cs` (new):** binary codec + capture/consume for
  `DataNodeDocument`s (`?bake=1` on the web captures them; desktop/native can run the same code).
  Fault-tolerant — corrupt/absent data falls back to normal YAML parsing.
- **`Robust.Shared/Prototypes/PrototypeManager.YamlLoad.cs` (`LoadDirectory`):** when baked documents
  exist for a file, use them instead of `DataNodeParser.ParseYamlStream`; also captures parsed
  documents when baking is enabled. Baked data is only used for the initial load (hot-reloads still
  re-read YAML).
- **`Robust.Client/Prototypes/ClientPrototypeManager.cs` (`LoadDefaultPrototypes`):** consumes a
  shipped `/prototypes.baked` from the resource mounts (content pack), else YAML as before.
- **`[protoload]` phase timings** added temporarily around parse/merge/instantiate/hooks — useful
  diagnostics; remove if unwanted.

Known production gap: the current bake producer is the web client in capture mode (`?bake=1` →
`window.__ssmvBakedCaptureB64`, saved to the pack dir before `make_content_pack.py`). A native
off-browser baker (same engine code in a host process) is the proper long-term producer; `publish.sh`
must bake *before* the pack step since it wipes `bin/publish`.

## Prototype baking — native baker + codec fixes (2026-12, follow-up)

- `PrototypeBaking.cs` codec now **preserves `DataNode.IsNull`** (YAML `null` values parse to
  `ValueDataNode(IsNull=true)`; dropping it corrupted prototype deserialization and caused a gameplay
  "entities disappear / exception" regression). Verified lossless via native round-trip of all
  prototype documents.
- `LoadDirectory` materializes the parsed YAML (the original lazy `using var reader` + deferred
  `ParseYamlStream` was a latent reader-disposal bug).
- **`Tools/PrototypeBaker`** (new): native, offline producer of `/prototypes.baked` (same file set +
  `DataNodeParser`, `internStrings:true`); `publish.sh` runs it before the content pack so every
  build ships a fresh bake. `?bake=1` browser capture remains as a fallback.
- **Remaining milestone: skip hooks entirely** — bake instantiated (post-`AfterDeserialization`,
  frozen) prototype objects so the ~12s instantiate + ~9s single-threaded hook dispatch no longer run
  at all. Requires faithful serialization of non-`[DataField]` (hook-derived) state; risky, not yet
  implemented.
