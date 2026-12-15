#!/usr/bin/env python3
"""Build a trimmed content pack for the SSMV web-client spike.

The engine mounts this zip into its in-browser VFS via `MountOptions.ZipMounts`. It contains only
what the client boot actually consumes (prototypes, fonts, a locale, configs, logo assets, the
content assemblies, and the audio / textures the live game plays). Deliberately EXCLUDED because
they are never used client-side and only bloat the download:

  * `Audio/MidiCustom/` + all `.sf2`/`.dls` (soundfonts) — the web client's MIDI is a built-in
    soft-synth (WebMidiManager); it never loads soundfonts (desktop-Fluidsynth-only).
  * `Maps/` — map YAMLs are server-side; the client receives the world via state replication and
    never reads /Maps/* at runtime.

Usage:
    python3 Tools/make_content_pack.py <contentRoot> <destPack>
  e.g.
    python3 Tools/make_content_pack.py .. bin/publish/wwwroot/content/contentpack.zip
  (contentRoot = the repo root containing Resources/ and bin/, i.e. /ssmv/ssmvContent)

The resulting file is stage public for the browser page to fetch into MEMFS.
"""
import os
import sys
import zipfile

CONTENT_DIRS = [
    "Prototypes",
    "Fonts",
    # Changelog YAMLs are read by the CLIENT (Content.Client ChangelogManager reads /Changelog/*.yml);
    # without them the in-game changelog opens empty (and Content.Client's ChangelogWindow popped an
    # ArgumentOutOfRangeException on the empty tab list). Desktop ships them; so must the web pack.
    "Changelog",
    # "ConfigPresets" is excluded: it is read only by the SERVER ("/ConfigPresets/*.toml" via
    # Content.Server EntryPoint.LoadConfigPresets); no client code touches it. Matches the desktop
    # client, which strips it too (Robust.Packaging.RobustClientPackaging.ClientIgnoredResources).
    # "Maps" is likewise excluded (see below).
    "IgnoredPrototypes",
    "Textures",
    # "Maps" is intentionally excluded: map YAMLs are server-side only. The client never reads
    # /Maps/* at runtime (the world arrives via entity/state replication; the lobby/map UI uses
    # game entities, not map files), so bundling them just bloats the download (~50 MB).
    # "Audio" is included below — the web client plays the same sound files as desktop.
    "Audio",
    # Guidebook/document markup the client reads at runtime (e.g. /ServerInfo/Guidebook/...).
    # Without this the guidebook's first open throws FileNotFoundException and the window never
    # appears (the second press works only because the tree selection is then already set).
    "ServerInfo",
]
TOP_FILES = [
    "manifest.yml",
    # NOTE: keybinds.yml was previously excluded (its KeyBindingRegistration deserialization
    # tripped the serialization manager's data-definition discovery under the WASM-AOT build; see
    # BrowserFontManager/FrameDriver diagnostics). Without it InputManager.Initialize loads NO
    # keybindings, so Escape/WASD/backtick/F1 all do nothing in the browser. The web boot path now
    # registers Robust.Client in the reflection manager before serialization init (see
    # EngineBootProbe.EnsureEntitySystems), so the data definition is discovered and it loads.
    "keybinds.yml",
    # Client-side command permissions ONLY. engineCommandPerms.yml / toolshedEngineCommandPerms.yml
    # are read only by the SERVER (Content.Server AdminManager); the client reads just
    # /clientCommandPerms.yml (Content.Client ClientAdminManager), so the engine-perms files are
    # left out — matching the desktop client, which strips engineCommandPerms.yml too
    # (Robust.Packaging.RobustClientPackaging.ClientIgnoredResources).
    "clientCommandPerms.yml",
    "mapping_actions.yml",
    "migration.yml",
]
ASSEMBLIES = [
    "Content.Client.dll",
    "Content.Shared.dll",
    "Content.Shared.Database.dll",
    # Shared dependency re-supplied in the content ALC on WASM (see ModLoader.PreferContentPackDependencies).
    "Pidgin.dll",
]

# Full real content pack is large; runtime fetches it over HTTPS. The packaging below is the
# officially-packaged layout so the full game works. If network/space is a concern, this can be
# trimmed, but textures/maps are required for visible gameplay.

# Engine resources the client expects in the VFS (mounted on desktop, missing on WASM).
# Mount the whole engine Resources (projected to the VFS root): Shaders/, Textures/ (noSprite.png,
# noTile.png...), EngineFonts/, Interface/...  Existing content entries win on name collisions.
ENGINE_RESOURCE_DIRS = [
    ("/ssmv/ssmvContent/RobustToolbox/Resources", ""),
]
LOCALE = "Locale/en-US"

# The web client never loads soundfonts: MIDI is a built-in soft-synth (WebMidiManager) and the
# desktop's Fluidsynth (which read these) is not shipped. Skip them so the pack doesn't carry
# ~35 MB of pointless .sf2/.dls (the two content custom soundfonts + the engine's fallback.sf2).
# `Audio/MidiCustom/` contains ONLY those soundfonts and their LICENSE, so it goes too.
def _should_skip(arcpath: str) -> bool:
    if arcpath.endswith((".sf2", ".dls")):
        return True
    if "/MidiCustom/" in arcpath or arcpath.startswith("Audio/MidiCustom/"):
        return True
    return False



def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__)
        return 2

    root = os.path.abspath(sys.argv[1])
    dest = sys.argv[2]
    res = os.path.join(root, "Resources")
    if not os.path.isdir(res):
        print(f"ERROR: no Resources dir at {res}")
        return 1

    os.makedirs(os.path.dirname(dest), exist_ok=True)

    count = 0
    with zipfile.ZipFile(dest, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for f in TOP_FILES:
            p = os.path.join(res, f)
            if os.path.isfile(p):
                zf.write(p, f)
                count += 1

        for d in CONTENT_DIRS:
            base = os.path.join(res, d)
            if not os.path.isdir(base):
                print(f"WARN: missing dir {d}")
                continue
            for dirpath, _dirnames, filenames in os.walk(base):
                for fn in filenames:
                    full = os.path.join(dirpath, fn)
                    arc = os.path.relpath(full, res).replace(os.sep, "/")
                    if _should_skip(arc):
                        continue
                    zf.write(full, arc)
                    count += 1

        # Locale (subset)
        loc = os.path.join(res, LOCALE)
        if os.path.isdir(loc):
            for dirpath, _dirnames, filenames in os.walk(loc):
                for fn in filenames:
                    full = os.path.join(dirpath, fn)
                    arc = os.path.relpath(full, res).replace(os.sep, "/")
                    zf.write(full, arc)
                    count += 1

        # Content assemblies -> /Assemblies/
        for a in ASSEMBLIES:
            p = os.path.join(root, "bin", "Content.Client", a)
            if not os.path.isfile(p):
                print(f"WARN: missing assembly {a} at {p}")
                continue
            zf.write(p, f"Assemblies/{a}")
            count += 1

    # Engine resources -> VFS root (path in pack must be anchored to the mount prefix "/")
    with zipfile.ZipFile(dest, "r") as z:
        existing = set(z.namelist())
    with zipfile.ZipFile(dest, "a") as zf:
        for src, dst in ENGINE_RESOURCE_DIRS:
            if not os.path.isdir(src):
                print(f"WARN: missing engine resource dir {src}")
                continue
            for dirpath, _dirnames, filenames in os.walk(src):
                for fn in filenames:
                    full = os.path.join(dirpath, fn)
                    arc = (dst.lstrip("/") + "/" + os.path.relpath(full, src)).replace(os.sep, "/")
                    if arc in existing:
                        continue
                    if _should_skip(arc):
                        continue
                    zf.write(full, arc)
                    count += 1

    # Web prototype baking: if a pre-parsed prototype file was produced (e.g. by a bake step writing
    # "prototypes.baked" next to the pack output), ship it at the VFS root so the client skips the
    # expensive YAML prototype parse (see PrototypeBaking.cs / ClientPrototypeManager).
    baked_src = os.path.join(os.path.dirname(dest), "prototypes.baked")
    if os.path.isfile(baked_src):
        with zipfile.ZipFile(dest, "a") as zf:
            if "prototypes.baked" not in zf.namelist():
                zf.write(baked_src, "prototypes.baked")
                count += 1
                print(f"Included baked prototypes: {os.path.getsize(baked_src) / 1e6:.2f} MB")

    size = os.path.getsize(dest)
    print(f"Wrote {dest}: {count} entries, {size / 1e6:.1f} MB")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
