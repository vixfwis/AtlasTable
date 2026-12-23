# Atlas Table

A tModLoader mod for Terraria multiplayer: players pool their map discoveries at a craftable table.

> This mod was made with the help of an AI assistant

Right-click an Atlas Table to sync. Your exploration since your last sync goes up to the server's shared
atlas, and whatever other players recorded comes back onto your map. Nothing is shared until someone uses a
table.

- **Recipe:** 10 Wood, 2 Silk, 1 Lens, 2 Iron or Lead Bars, crafted at a Sawmill.
- **Multiplayer only.** The server keeps the atlas next to the world file (`<world>.atlas`), so players who
  join later still get everything.
- **Server config:** `SharedBrightnessPercent` (default 70). Shared tiles are shown at this percent of their
  brightness in the atlas, which keeps the brightest view anyone had. Synced areas then look about as bright as
  your own exploration, so one player's lighting (or a fullbright mod) doesn't light up everyone's map.
- **Client config:** `LogChanges` (default off). For testing: logs every map change the change watch notices.

## How a sync works

The world is split into sections of 200×150 tiles (Terraria's own section size).

1. **Hello.** The client checks it's near a table, and the two sides agree on the map palette (the meaning of
   each map entry number, which depends on the mod list). If they differ, the client sends its palette and
   the server remaps the atlas by key. Nothing is dropped: content of a mod that was removed is kept under its
   key and returns if the mod does.
2. **Upload.** The client hashes each section of its map and uploads only the sections whose hash changed
   since its last sync with this atlas. Sections are encoded in the game's saved map form and compressed with
   Deflate.
3. **Merge.** For each tile, the server keeps the copy that is explored and brightest, unless the tile is
   claimed as changed (see below).
4. **Download.** The server sends back every section that changed since the revision the client last had,
   plus the merged versions of the client's own sections when someone else had contributed to them.
5. **Apply.** The client decodes these off the main thread and merges them into its map, scaled to the shared
   brightness. It stores the new section hashes and revision with the character, per atlas.

Hashing for the scan, encoding and decoding run on one background worker. The main thread copies map tiles,
merges decoded sections (the server into the atlas, the client into its map, hashing as it writes) and sends
packets, each within a small per-tick budget.

## Map changes: the latest observation wins

Brightness alone can't tell a new house from old grass that someone saw in better light. So the client keeps
a **reference** for each section, meaning what the atlas knows of that section, and watches a 168×92 area
around the player:

- **Reference.** On joining a world, the client fetches the atlas's sections as its reference, unless it
  already has them. The reference never touches the visible map. Sections the atlas has never seen take the
  map's tile the first time the watcher sees it, so changes there are caught too.
- **Watching.** Every quarter second, map tiles around the player are compared with the reference. A tile
  that shows different content is recorded with the server time, but only if the live world confirms it, so
  an old view on the map can never be claimed.
- **Claims.** At the next sync, recorded changes go up as claims with their times. A claim beats the
  atlas's tile if it is newer than the atlas's last recorded change there, however bright. The atlas keeps a
  change record per claimed tile, and an older view can't overwrite it.
- **Reference fixes.** When the atlas keeps another version of a tile the client uploaded, the server
  sends that version back so the client's reference holds it. The client's own version then counts as a
  change when the player sees it again.

The reference and unsynced changes are saved next to the character's map file (`<world>.atlasref`). The file
is only a cache, protected by a checksum. If it is lost or damaged, unsynced changes are lost and the
reference is fetched again. Nothing else is affected.

## Files

| File | Where | What |
| --- | --- | --- |
| `<world>.atlas` | server, next to the world | the atlas: sections, revisions, change records |
| `<world>.atlas.synced` | server, next to the world | the highest revision players were told of |
| `<world id>.atlasref` | client, next to the map file | change-watch reference and unsynced changes |
| player file | client | per-atlas section hashes and revision of the last sync |

The player data is optional. Removing the mod leaves characters loadable, and unreadable data is ignored.

The atlas is saved with the world. Before a sync sends anything back, the server writes the revision it hands
out to `<world>.atlas.synced`. If the server stops without saving, it later loads an atlas older than what
players were told. The atlas then takes a new id, so every player uploads and downloads in full once, and
nothing they synced is lost. A damaged atlas is moved aside as `<world>.atlas.<time>.bad` and a new one starts.
If the file can't be read at all (locked, no permission), shared maps stay off for that session and the file
is left untouched.

## Building

The repository root is the mod folder. For tModLoader to see it, link it into `ModSources`:

```
mklink /J "%USERPROFILE%\Documents\My Games\Terraria\tModLoader\ModSources\AtlasTable" <path to this repo>
```

Then build `AtlasTable.sln` from Rider or with `dotnet build AtlasTable.sln -c Release`. This packages the mod into
tModLoader's `Mods` folder.

GitHub Actions builds and tests every push. Pushing a `v*` tag that matches the version in `build.txt` also
publishes a release with `AtlasTable.tmod` attached.

## Tests

`tests/AtlasTable.Tests` is a console program that checks the codec, merge rules, map save rules, change
tracking and file formats offline, against the built `AtlasTable.dll`:

```
dotnet build AtlasTable.sln -c Release
dotnet run --project tests/AtlasTable.Tests -c Release --no-build
```

It prints `ALL PASSED` or the failing checks. The tests reference tModLoader from the default Steam folder; if
it is installed elsewhere, set `TmlDir` (`-p:TmlDir=<path>` or an environment variable). The tests folder is
excluded from the mod by `buildIgnore` in `build.txt` and by `Compile Remove` in `AtlasTable.csproj`.

## Layout

- `Content/`: the table tile and item, with their sprites.
- `Common/Atlas/`: the atlas store, section codec, palette, merge and map save rules.
- `Common/Sync/`: the client and server halves of a sync, plus the change watcher.
- `Common/Net/`: packet types, fragmenting and rate-limited sending.
- `Common/Players/`, `Common/Systems/`, `Common/Configs/`: tModLoader hooks and the server config.
- `Common/Worker.cs`, `Common/Timing.cs`, `Common/Fnv1a64.cs`: background worker, optional timing logs and
  the FNV-1a 64 hash.

## License

Atlas Table is free software, licensed under the GNU General Public License v3.0 or later. See `LICENSE`.
