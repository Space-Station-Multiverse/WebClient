Notes

Environment note: the server will not start a round until it has a player if `game.lobbyenabled` is
true (default) — the round-start countdown waits for the first player. For local headless testing
set `lobbyenabled = false` under `[game]` in the server config so a round auto-starts.