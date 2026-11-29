# SSMV Web Client — Research & Route Decision

**Status (2026-10-12):** Route decided (Plan B) and **implemented**. The browser client now boots
content, renders the game UI, connects to a real server through a WebSocket game transport, and
reaches `InGame` with the local player attached in `GameplayState`. See the authoritative current
status in [README.md](./README.md). The document below is the original route decision and risk
record; later workstreams called out in §5 have progressed as tracked in `README.md` /
`ENGINE_TOUCHES.md`.
**Date:** 2026-10-12 (route decision authored 2026-10-10; implementation verified 2026-10-12)
**Author:** SSMV maintainers (via opencode)
**Scope:** Port of the **client only** to run in a web browser. Desktop/mobile clients keep connecting to the same game server; the server will additionally accept WebSocket game connections so both native and web clients can play on one server.

---

## 1. Goal

Produce a build of the SSMV client that runs inside a web browser, connects to the same SSMV server the desktop client connects to, and lets players play through a browser tab. No Unity/Godot-style engine swap — RobustToolbox is a custom engine and the game logic stays in C#.

## 2. Why this document exists

We need a written record of *why* we chose this implementation route before committing weeks of engineering time. This captured the codebase research, the options considered (A/B/C below), the trade-offs, and the concrete risks — so a future maintainer (or upstream reviewer) understands the reasoning and doesn't have to re-do the archaeology.

## 3. Findings from the codebase (SSMV at this commit)

Traced the client-side surface (`RobustToolbox` submodule + `Content.Client`). Every subsystem that a browser cannot use natively is isolated behind an engine interface, which is what makes the port tractable.

| Concern | Implementation | Isolation seam |
|---|---|---|
| Rendering | `Clyde` (≈11.3k LOC across `RobustToolbox/Robust.Client/Graphics/Clyde/Clyde*.cs`) calls OpenTK `GL.*` (GL4 / GLES2 / GLES3); windowing & input via `SpaceWizards.Sdl` (SDL2). OpenTK usage outside `Clyde/` is negligible (`ResourceCache.Preload.cs` only). | `IClyde` / `IClydeInternal` — game code never touches GL directly. |
| Windowing/input | `Clyde.Windowing.cs`, `ClydeInputManager.cs` (SDL event loop). | `IInputManager`, `IWindow`, `IClydeWindow` |
| Audio | `AudioManager` over `OpenTK.Audio.OpenAL`; a `HeadlessAudioManager` already exists (proves audio is swap-able). | `IAudioManager` |
| Fonts | `SpaceWizards.SharpFont` (FreeType) via `FontManager` / `SystemFontManager`. | `IFontManager` / `ISystemFontManager` |
| Network (game channel) | **Lidgren UDP** in `NetManager`/`INetManager` (DGRAM + built-in reliability). WebSocket already exists **only** for the transfer system: `Robust.Shared/Network/Transfer/TransferImplWebSocket.cs` (+ `ServerTransferImplWebSocket.cs`). | `IClientNetManager`/`INetManager` |
| Assets/files | `ResourceCache` over `IDirProvider` reading `../Resources` from disk. Content packaging already produces zip packs (`Content.Packaging`). | `IDirProvider` |
| In-game UI | Custom UI (Robust.Client.UserInterface) drawn through Clyde. `Avalonia.Base` is compile-time XAML parsing only — not a runtime dependency. | — |
| Serialization | Heavy `Reflection.Emit`/`DynamicMethod` (`SerializationManager*`, `RobustMappedStringSerializer`). | `ISerializationManager` |
| Physics | `Robust.Physics`, pure managed. | — OK on WASM |
| Images | `SixLabors.ImageSharp`, pure managed. | — OK on WASM |
| Threads | Client is only lightly threaded (≈30 async/thread sites; `new Thread` only in `MidiManager`, `GameController.Standalone.cs`, `GLContextWindow`). Main game loop is a single-thread loop. | `GameLoop` / `GameTiming` |
| TFM / toolchain | Projects target `net10.0` (`RobustToolbox/MSBuild/Robust.Engine.props`); `Content.Client` entry is `ContentStart.Start(string[])` → `GameController.Start(...)`, plus a `StartLibrary` overload callable from a host. | — |
| Networking stack on server | Server already has WebSocket transfer code; the game channel is Lidgren UDP. A WebSocket game transport must be added to `Robust.Shared.Network` + `Robust.Server.Network` (shared code, so both native & web build from the same definition). | `INetManager` / `IServerNetManager` |

### Key positive signals

- The renderer already runs legally as **OpenGL ES 2 / ES 3** (`Clyde.GLFeatures.cs`, `RendererOpenGLVersion.{GLES2,GLES3}`, CVar `DisplayOGLOverrideVersion` in `Clyde.cs:~350`). WebGL2 in the browser **is** GLES3 — so the GL→WebGL translation is a language-level mapping, not a design problem.
- WebGL2 supports the primitives the game needs (sprites/quads, FBOs, UBOs, instancing, stencil/depth for lighting and FOV).
- All native-specific subsystems are hidden behind interfaces, and headless variants already exist for some of them (ClydeHeadless, HeadlessAudioManager) — precedent that these seams are replaceable.
- `.NET 10` (`net10.0-browser`) WASM toolchain is far more mature than the .NET 8 state-of-the-art at the time of the Silk.NET blog post below.

## 4. Options considered

### Option A — "Port the whole native stack to WASM" (Emscripten/Silk.NET approach)

Compile `Robust.Client` to WASM and resolve the OpenTK/SDL/OpenAL/FreeType P/Invokes to Emscripten ports (`SDL2`, `OpenGLES→WebGL`, `OpenAL-soft`, `freetype`, `libsodium`, sqlite, fluidsynth, fontconfig).

Reference: [Dylan Perks (Silk.NET), "C# + Blazor + WebAssembly + OpenGL = ?"](https://perksey.com/blog/blazor-silkdotnet.html) — the definitive cautionary tale: undocumented Blazor/MSBuild targets, mono native-to-interp trampoline generation, non-blittable structs/enums/function pointers, `NativeLibrary` broken, frozen Emscripten caches, `dlopen` absent.

- **Pros:** leaves `Clyde` essentially untouched; reuses the native libs as-is.
- **Cons:** multiply that build-system pain by ~8 native libraries. Several (SDL, OpenAL, fluidsynth) **need threads**, forcing wasm-threads/SharedArrayBuffer + COOP/COEP cross-origin-isolation headers — which conflicts with serving from arbitrary hosts and adds intractable browser deployment constraints. Large, brittle build surface; high risk of breaking on every .NET/emscripten bump.

**Verdict: rejected as primary route.**

### Option B — "Reimplement the platform-facing layer against browser APIs" (chosen)

Keep the entire game, UI, ECS, serialization, and network message layer. Replace exactly the seams:

1. **Rendering:** `ClydeWebGL` implementing `IClydeInternal`/`IClyde` issuing **WebGL2** calls through a thin JS-interop layer (pinned-memory/typed-array zero-copy pattern, as in [WebGLazor](https://github.com/gbastecki/WebGLazor) — used as a *reference for the glue*, not a turnkey solution). Map the existing GLES code paths.
2. **Audio:** `IAudioManager` backed by **Web Audio** via JS interop.
3. **Fonts:** rasterize glyphs at content-build time (text is drawn as glyph textures through Clyde), or bundle/strip a small font rasterizer. Avoids FreeType-in-browser.
4. **Files:** `IDirProvider` backed by an in-memory FS populated by fetching the existing content-pack ZIP over HTTPS.
5. **Networking:** add a **WebSocket game transport** in `Robust.Shared.Network` + `Robust.Server.Network` (mirrors the existing `TransferImplWebSocket` pattern; auth token rides in headers as the transfer code already does with `RT-Key`/`RT-UserId`). `ClientWebSocket` works in browser WASM.

- **Pros:** zero native libraries; no Emscripten build hacking; seams already exist; browser deployment works without cross-origin-isolation; server change is shared code (both native & web connect to the same server).
- **Cons:** Clyde (~11.3k LOC) must be re-written against WebGL2; audio must be re-implemented for Web Audio; fonts need a strategy. This is real engine work, but it is *mechanical* translation, not new rendering R&D.

**Verdict: chosen.**

### Option C — Thin client / server-side streaming (Parsec-style)

Run the real client on a server, stream frames, relay input.

- **Pros:** zero porting of rendering; reuses everything today.
- **Cons:** per-player server instances (VM cost), added latency, and it's not the "real" client running locally. Good stopgap, wrong end-state for what we want.

**Verdict: possible interim demo, not the route.**

## 5. Chosen route (Plan B) — phased execution

1. **Phase 1 — WASM boot spike (COMPLETE — see validation note below):** stand up `WebClient/` as a `net10.0-browser` web app; reference engine code; get `GameController.StartLibrary` (or an equivalent minimal boot) running in a browser tab with a headless/no-op Clyde. **Prove IoC + serialization/Reflection.Emit work under the Mono WASM interpreter** (the single biggest technical unknown) before committing further.

   **Phase 1 validation results (2026-10-11):** a real build referencing `Robust.Shared.Maths` **and** `Robust.Shared` compiled for `net10.0-browser` and was executed inside headless Chrome. All probes passed in-browser:
   - `Robust.Shared.Maths` math paths — OK.
   - **Reflection.Emit — dynamic assembly/type/method creation — OK.** (deepest-codegen test).
   - **Reflection.Emit DynamicMethod → delegate — OK** (the exact mechanism of the engine's IoC injector cache).
   - **Engine IoC `register + resolve` and `InjectDependencies` (emitted injector) — OK.**
   - Runtime: `IsDynamicCodeSupported=supported`, `IsDynamicCodeCompiled=interpreted` (interpreter build supports Reflection.Emit; AOT will need the AOT-aware path re-verified, tracked in `ENGINE_TOUCHES.md`).

   The `GameController` full-boot milestone (with stub Clyde) remains the tail of Phase 1 for a future session; the highest-risk sub-problem (dynamic codegen on WASM) is already cleared.

   **Follow-up boot milestone (2026-10-11) — engine headless startup now executes in-browser.** Validated by driving the REAL `ClientIoC` + `GameController` from `WebClient/Probe/EngineBootProbe.cs` (all reflectively, zero exit):
   - `ClientIoC.RegisterIoC(Headless)` registers the full engine/client graph on WASM — OK.
   - `DispatchProxy` (used to synthesize a no-op `IFontManagerInternal`, since `FontManager`→`new SharpFont.Library()` is a desktop-only FreeType P/Invoke) — works on WASM.
   - **Full IoC `BuildGraph` + `Resolve<IGameController>` — OK on WASM** (the whole client service graph constructs, including `ClydeHeadless`, network, serialization, etc.).
   - `GameController.StartupSystemSplash` — **OK on WASM** (config, logging, resource manager, mounts, manifest).
   - `GameController.StartupContinue` — runs the bulk of startup (module load, reflection, serialization, localization, network, input, console, texture preload) **and only stops when it tries to load content prototypes with none supplied** (`LoadDefaultPrototypes`). There is no content in the in-browser VFS yet.
   - Net result: the engine provably executes its full non-content startup in-browser. Remaining blockers to a fully-booted client are **content supply** (prototypes/assemblies/resources → loader/content-pack workstream) and a **browser font rasterizer** — both are Plan-B work, not WASM limitations.
   - Four small, additive, upstreamable **engine fixes** were required to reach this (see `ENGINE_TOUCHES.md`): `HttpClientHolder` WASM handler, `PathHelpers.GetExecutableDirectory` fallback, `ResourceManager.MountContentDirectory` warn-not-throw, `ResourceCache.PreloadRsis` zero-height guard.

   **Content-boot attempt (2026-10-11) — a REAL content pack now mounts and its modules load; final blocker identified (platform-level).** Implemented the content-supply half of Phase 6 in `WebClient/`: a `Tools/make_content_pack.py` builds a trimmed real content pack (prototypes, fonts, a locale, configs, logo, content assemblies) fetched into the browser, written to MEMFS, and mounted via `GameControllerOptions.MountOptions.ZipMounts`. In-browser the engine then: mounts the pack (VFS works), enumerates and **loads the real `Content.Client`/`Content.Shared` assemblies**, disables sandboxing (IL-verify needs reference assemblies that don't exist on WASM), and reaches content `EntryPoint.Init()`.
   - **PRIMARY BLOCKER, platform-level:** on the mono-wasm interpreter, references from dynamically-loaded content assemblies cannot be resolved — diagnostics show **neither `AssemblyLoadContext.Default.Resolving` nor the content ALC `Resolving` handler ever fires** on WASM (`Content.Client→Content.Shared` fails; `Content→Pidgin` generic `SkipUntil` can't bind cross-ALC). Robust's mod-loader model (dynamic module loading) is unsupported by the WASM runtime; only statically-bundled assemblies are reliably resolvable.
   - Additional findings while here: trimming must be off for dynamically-loaded content (`MissingMethodException` on content-used APIs); `browser` needs a normal `HttpClient`, `GetExecutableDirectory`/`MountContentDirectory` must not throw, `AssemblyTypeChecker` needs null-path tolerance, and `Pidgin`-style generic deps need same-ALC loading.
   - **Recommended next milestone:** static-bundle the content assemblies into the web app and add an *additive, upstreamable* ModLoader mode that reuses preloaded assemblies as modules (so `BroadcastRunLevel`/content Init still runs). See `ENGINE_TOUCHES.md`.

   **AOT + static-bundling breakthrough (2026-10-11):** implemented the recommended fix (web-only). The web build now AOT-compiles (`WasmEnableAOT=true`) and statically bundles the content assemblies, and the mod loader reuses them via the additive `PreloadedModules` hook. **Content code now executes in-browser** — the mono-wasm interpreter's generic-method binding bug (which blocked `Pidgin.SkipUntil`, `SkipMany`, etc. even in same-ALC) is avoided by AOT-compiling them. `DocumentParsingManager` and content `EntryPoint.Init()` pass; `StartupContinue` proceeds deep into startup.
   - Next (and current) blocker is a different browser-WASM fundamental: `PlatformNotSupportedException: Cannot wait on monitors on this runtime.` — the engine's startup path blocks on threading primitives, which single-threaded WASM cannot wait on. This is the "threading story" risk from §6. Path: **wasm threads + COOP/COEP serving headers**, and/or browser-safe guards for blocking ops.
   - Net position: rendering (verified), engine boot (verified), and content *execution* are all unblocked. Remaining to "playable": threading story, real fonts/render-handle pipeline, WebSocket transport, input. All mechanically understood / documented.
2. **Phase 2 — Rendering spike (2a COMPLETE):** minimal `ClydeWebGL` (a real `IClyde`/`IClydeInternal` for the browser) driven by `requestAnimationFrame`, rendering a C#-animated test scene to a WebGL2 canvas. **Done and verified in headless Chrome** (SwiftShader): two captured frames at different virtual times show the rotating colored squares at different angles (animation confirmed by an image-analysis agent). Frame flow: rAF → C# `FrameDriver.OnFrame` → engine `IClyde.Render()` → command buffer → JS WebGL2. See `README.md` and `WebClient/Renderer/*`. Full render-handle/shader/texture pipeline (real game frames) is 2b (next).
3. **Phase 3 — Networking:** WebSocket transport in engine (client **and** server), auth flow; verify connect → spawn → gameplay against our own server.
4. **Phase 4 — Audio + fonts:** Web Audio `IAudioManager`; font strategy from Phase 2.
5. **Phase 5 — Full Clyde port:** remaining functionality (shaders are a special case: GLSL→GLSL ES version/precision translation at load; they are already embedded resources loaded at runtime).
6. **Phase 6 — Packaging + CI:** content-pack fetch, memory FS, publish pipeline, hosted page; mobile-size/load-time tuning.

### Deferred / stub-able (start of Phase 1)
SQLite (`sqlite3.wasm` or stub), Sodium crypto, fluidsynth MIDI, Discord rich presence, WebView overlays, screenshots, debug overlays.

## 6. Risks

- **Reflection.Emit / dynamic codegen on Mono WASM** (serialization, scripting, Roslyn) — strongest technical risk. Test in Phase 1 (interpreter mode supports it; AOT may require the AOT-aware path). If it blocks, `ISerializationManager` is a defined seam to swap.
- **Main game loop / timing** — currently blocks on the main thread (`Thread.Sleep`/`PrecisionSleep`). Browser main thread cannot block; may require RAF-driven tick or a dedicated worker thread. Mitigation: replace the loop *driver*, not game logic (`GameLoop`/`GameTiming` seams).
- **Server must expose WebSocket game transport** — mandatory, not optional (browser can't do raw UDP). Put in shared code so both native & web use the same definition.
- **Content pack size / load time** — plan progressive/dynamic resource fetch, not a monolithic download.
- **Fork drift / merge conflicts** — see next section.
- **`net10.0-browser` maturity** — improved but still young; pin workloads and document versions.

## 7. Merge-conflict strategy (critical — we pull from upstream SS14)

We will regularly pull from upstream `space-wizards/space-station-14` and `RobustToolbox`. Rules to keep conflict surface tiny:

1. **All-new files, new directory.** The web client lives in a new top-level folder `WebClient/` in the SSMV repo. Upstream has no `WebClient/` path today, so there is nothing to conflict until/unless we upstream it ourselves.
2. **Do not edit `Content.Client/*` or `Robust.Client/*` for the spike.** Rely only on the existing interfaces. Any engine change is made (a) inside the `RobustToolbox` submodule where we control the fork, and/or (b) as additive, upstreamable features (e.g. the WebSocket transport in `Robust.Shared.Network` + `Robust.Server.Network`) that we can upstream to reduce long-term drift.
3. **Prefer additive seams over modifications.** When a browser hook is needed inside an existing class, prefer adding an *optional* registration/hook or a new interface implementation instead of rewriting shared logic.
4. **Upstream-proof naming.** Use distinct namespaces (`Robust.Client.Web*`, `WebClient.*`) so even if upstream later adds a browser client, both can coexist during transition.
5. **Document engine touches** in this repo (`WebClient/ENGINE_TOUCHES.md` to be created) so each upstream pull can re-apply known, small deltas.

## 8. References / prior art

- [Dylan Perks (Silk.NET) — "C# + Blazor + WebAssembly + OpenGL = ?"](https://perksey.com/blog/blazor-silkdotnet.html) — Emscripten trail (why Option A is painful); reusable ideas (RAF-driven loop, canvas lifecycle bridge).
- [WebGLazor](https://github.com/gbastecki/WebGLazor) — WebGL2 bindings for Blazor WASM, zero-copy pinned-memory/typed-array interop, AOT/trimming-safe. **Reference for the GL glue only.**
- Official .NET browser-WASM tooling (`wasm-tools` workload, `net10.0-browser`) — the hosting/mono runtime on which the spike is built.
- No established open-source SS14 browser client exists as of research date → greenfield.
