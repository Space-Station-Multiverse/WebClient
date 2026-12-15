Notes

Environment note: the server will not start a round until it has a player if `game.lobbyenabled` is
true (default) — the round-start countdown waits for the first player. For local headless testing
set `lobbyenabled = false` under `[game]` in the server config so a round auto-starts.

Build prerequisite (engine submodule): the WebClient source uses the SSMV-forked Lidgren socket-shim
API (`INetSocketShim` / `NetSocketShimHub`), which the upstream `space-wizards/lidgren-network-gen3`
checkout does NOT contain. If `dotnet publish` fails with `INetSocketShim could not be found`, the
nested `RobustToolbox/Lidgren.Network/Lidgren.Network` submodule must be checked out at the SSMV fork
(`git remote add ssmv https://github.com/Space-Station-Multiverse/SSMV.Lidgren.Network.git` then
`git checkout ssmv/experimental`) before rebuilding `Robust.Client`. Always build via `./Tools/publish.sh`.