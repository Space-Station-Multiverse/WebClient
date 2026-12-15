#!/usr/bin/env bash
# Build the SSMV web client end-to-end and produce its deployable artifacts.
#
#   ./Tools/publish.sh
#
# This is the ONE command to run for a web-client build. It:
#   1. Rebuilds Robust.Client and its engine DLL closure from current source. The WebClient
#      consumes prebuilt engine DLLs, so skipping this can silently publish a stale WASM
#      assembly after an engine-side fix (including hit-testing fixes).
#   2. Cleans bin/publish. It is 100% build output, and a fresh publish removes all
#      stale content-hashed _framework wasm/js (which a `dotnet publish -o` into the
#      same dir otherwise accumulates forever and grows unbounded).
#   3. Runs `dotnet publish -c Release -o bin/publish` (WebAssembly).
#   4. Regenerates the content pack (wwwroot/content/contentpack.zip) — dotnet publish
#      does NOT produce it; Tools/make_content_pack.py does.
#   5. Sanity-checks the output (boot manifest present).
#
# Prerequisites (documented in README.md):
#   - `dotnet workload install wasm-tools` (one-time, needs internet).
#   - The engine source and dependencies must be buildable; this script rebuilds
#     Robust.Client because the web project references its PREBUILT DLLs, not project refs.
#   - Content assemblies must be built at bin/Content.Client/ (the web project and
#     the content pack both consume those DLLs).
#
# Note on a running server: Tools/serve.py serves files per-request from disk, so if
# it is running against bin/publish/wwwroot it keeps serving the OLD build during the
# clean and transparently serves the new one once publish completes. A browser
# request in the exact gap during the clean can 404 — hard-reload / restart the
# server for a clean break.
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."   # -> WebClient/

if [ ! -f "../bin/Content.Client/Content.Client.dll" ]; then
    echo "ERROR: content assemblies missing at ../bin/Content.Client/." >&2
    echo "Build Content.Client first (the web project + content pack consume its DLLs)." >&2
    exit 1
fi

echo "[publish] rebuilding Robust.Client + engine DLL closure from current source..."
dotnet build ../RobustToolbox/Robust.Client/Robust.Client.csproj -c Release

echo "[publish] cleaning bin/publish (pure build output)..."
rm -rf bin/publish

# Regenerate the pruned TerraFX.Interop stubs BEFORE publish. The engine DLLs (Robust.Client /
# Robust.Shared) reference TerraFX types only in desktop-gated code paths that never execute in
# the browser, but mono-wasm still needs those types resolvable at runtime (e.g. a field of type
# TerraFX.Interop.Windows.HANDLE in Robot.PrecisionSleepWindowsHighResolution), so we cannot omit
# the assemblies entirely. nativelib/stub/*.dll are Cecil-pruned copies preserving just the
# referenced type surface (~4.7MB + 0.2MB vs ~27.8MB), which the csproj references in place of the
# real interop DLLs. This removes ~23MB of AOT'd interop wasm from the download.
echo "[publish] regenerating pruned TerraFX stubs..."
dotnet run --project Tools/PruneTerraFX/PruneTerraFX.csproj -c Release --no-launch-profile

echo "[publish] dotnet publish -c Release (WebAssembly)..."
dotnet publish -c Release -o bin/publish SSMV.WebClient.csproj

# Native prototype bake: produce the pre-parsed "prototypes.baked" OFF-BROWSER (native JIT) so every
# shipped pack skips the ~20s in-browser YAML prototype parse. Must run AFTER the engine rebuild
# (the baker references bin/Client, which is refreshed above) and BEFORE make_content_pack (which
# includes prototypes.baked into the pack). The client consumes it automatically if present.
echo "[publish] baking prototypes (native, offline)..."
dotnet run --project Tools/PrototypeBaker/PrototypeBaker.csproj -c Release --no-launch-profile -- \
    "bin/publish/wwwroot/content/prototypes.baked" ".."

echo "[publish] regenerating content pack..."
python3 Tools/make_content_pack.py .. bin/publish/wwwroot/content/contentpack.zip

BOOT_JS="$(grep -oE 'dotnet\.[a-z0-9]+\.js' bin/publish/wwwroot/index.html | head -1 || true)"
if [ -z "$BOOT_JS" ] || [ ! -f "bin/publish/wwwroot/_framework/$BOOT_JS" ]; then
    echo "ERROR: publish output missing boot manifest (index.html -> ${BOOT_JS:-<none>})." >&2
    exit 1
fi

echo "[publish] OK (boot: $BOOT_JS)."
echo "  serve : python3 WebClient/Tools/serve.py WebClient/bin/publish/wwwroot 8891 [--https]"
echo "  cache : hard-reload the browser tab (or clear site data) to pick up the new build."
