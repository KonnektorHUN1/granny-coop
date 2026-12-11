# Granny Co-op (Beta)

**Play Granny (Steam, PC) with a friend.** Two players in one house: you see each other,
Granny hunts you both, and the doors, items, hiding spots and the house itself stay the
same on both screens.

**Website:** https://konnektorhun1.github.io/granny-coop/ · **Download:** [GrannyCoop-Setup.exe](https://github.com/KonnektorHUN1/granny-coop/releases/latest/download/GrannyCoop-Setup.exe)

| | |
|---|---|
| Game | Granny (DVloper), Steam app 962400 |
| Tested build | Steam buildid **26572705** (v1.3.5), Unity 6000.0.68f1, IL2CPP |
| Loader | MelonLoader 0.7.3 (installed for you) |
| Mod version | **0.20.0 (Beta)** |
| Players | Up to 4 (host + three guests); 1-4 Grannies (host's choice) |
| Connection | Steam friend invite (Steam P2P), or direct IP on UDP **47777** (LAN, Radmin VPN, ZeroTier, port forward) |

## Requirements

- **Granny on Steam, version v1.3.5 (buildid 26572705).** Other Steam builds and other
  stores aren't supported yet; the installer checks this for you.
- Windows 10 or 11, 64-bit.
- Both players own Granny on Steam and install the mod.
- Steam friends (for invites) or an IP the guest can reach (LAN, Radmin VPN, ZeroTier, UDP 47777).
- Internet once, for the first launch.

## Install (one click)

1. Download **[GrannyCoop-Setup.exe](https://github.com/KonnektorHUN1/granny-coop/releases/latest/download/GrannyCoop-Setup.exe)** from the [latest release](https://github.com/KonnektorHUN1/granny-coop/releases/latest).
2. Close Granny, run the installer and click **Install**. It finds the game through Steam
   (or pick the folder with **Browse...**).
3. Start Granny from Steam. The first start takes 1-2 minutes while MelonLoader prepares
   itself (needs internet, once).

Both players install the mod. The installer:

- checks that this is the tested Steam build;
- installs MelonLoader 0.7.3 (an older loader is kept as `*.bak-<date>`);
- installs the .NET 6 runtime if the PC does not have it (one Windows admin prompt);
- copies `GrannyCoop.dll` into the game's `Mods` folder.

No game file is changed. To uninstall, delete `version.dll`, the `MelonLoader` folder and
`Mods\GrannyCoop.dll` from the game folder (or use Steam's *Verify integrity of game files*
after deleting `version.dll`).

**Manual install:** install [MelonLoader 0.7.3](https://github.com/LavaGang/MelonLoader/releases/tag/v0.7.3)
into the game, then put `GrannyCoop.dll` (from `GrannyCoop-<version>.zip` on the release
page) into `Mods\`.

## How to play

1. Start Granny and press **Play**. The co-op lobby is on the **Options** page (theme,
   difficulty, light source, ...).
2. **Host:** click **INVITE FRIENDS** and invite your friend through the Steam overlay,
   or click **HOST BY IP**.
3. **Guest:** accept the Steam invite, or type the host's IP address and click **JOIN**.
4. Both names show under the "Good luck" line. The host picks the settings (the guest's
   settings follow the host's and are locked) and presses **Continue**; both games start
   together, with the intro if the host chose it.

## What works

| Status | Meaning |
|---|---|
| ✅ Fully synced | Tested by players, works the same on both screens |
| 🔍 Needs review | Built and passes the automated two-client tests, but not yet confirmed by players |
| ⚠️ May be buggy | Works, but with known rough edges or untested cases |
| ⛔ Not working | Not synced yet, or in development |

### ✅ Fully synced

- Player movement and where each player looks
- Doors, locks and their sounds
- Items: picking up, holding (visible in the other player's hand), dropping, smooth falling
- The random item layout of each day (taken from the host)
- Knocked-over objects: paintings, plates, tables, lamps, boxes
- Using items at places (for example the book at the altar)
- House mechanics: roof, microwave, kitchen counter door, guillotine, window, sewer hatch
- Car glovebox and car doors
- Sauna door, sauna lock, sauna on/off
- Hiding spots (beds, coffins, car), one player per spot; a friend under a bed is shown lying there
- Human player model: a white figure at the real player height that walks, crouches, looks
  around and holds items
- Lantern / flashlight: each player takes their own, held in the left hand with real light
- Granny: one Granny for both, she sees and chases either player
- Granny hears both players: the guest's noises and things they knock over alert her
- Shared death: the caught player sees their death, then spectates the teammate
  ("Spectating: name"); the day only ends when both are caught
- Lobby by IP, player names, host settings mirrored, intro for both
- Automatic resync every few seconds and lag smoothing

### 🔍 Needs review from players

- Up to 4 players (host + three guests): tested with game copies on one PC, not yet by
  four real players
- v0.20.0: Granny amount (GRANNIES button, 1-4), Granny's kill animation for everyone, hiding
  in the car together, shotgun parts on the table, catching up after a dropout
- v0.19.0: Granny's animation for guests, hits on Granny (shotgun, crossbow, pepper spray, car,
  freeze trap), chase music only for the chased player, Granny's bear traps, spectating fixes
  (house lights, hiding view), death ragdoll, falling and getting up, climbing through the window,
  loaded crossbow/shotgun, crossbow darts, quick drop and pick-up, cellar elevator, playhouse
  window, remote-control lock and steel door, both spiders
- v0.19.1: Slendrina's mother behind the bookshelf, and the key she drops
- First-person spectating with the teammate's held items in view
- Granny finishes her kill animation before going after the other player
- Joint escape: both players must be close; the escape cutscene plays on both screens
  at the same time and you stay connected
- "LEFT BEHIND: name" on the game-over screen when one player escapes and the other is dead
- The dead teammate shown lying on the floor
- Steam friend invites and Steam P2P between two different PCs
- Car and cellar escapes (the door escape was tested)
- Play over the internet with high ping (testing was done on one PC and LAN)

### ⚠️ Working, may be buggy

- Deaths other than Granny's catch: spider, falling, explosions (not tested yet)
- Granny noticing the guest (the host emulates her eyes for the guest)
- Hearing the objects your friend knocks over yourself (Granny does hear them)

### ⛔ Not working / in development

- **Revive** (hold F next to a dead teammate): in development, locked off
- The numbered boxes in the cellar

Found a bug? Open an [issue](https://github.com/KonnektorHUN1/granny-coop/issues) with what
happened, who was host, and both players' `MelonLoader\Latest.log`.

## Build from source

Needs the .NET SDK (6 or newer) and a copy of Granny with MelonLoader 0.7.3 already run
once (the mod compiles against its generated Il2Cpp assemblies).

```powershell
$env:GRANNY_TEST = 'C:\path\to\a\Granny\copy\with\MelonLoader'
.\tools\build-setup.ps1
# -> bin\Release\GrannyCoop.dll and dist\GrannyCoop-Setup-<version>.exe
```

`build-setup.ps1` downloads MelonLoader 0.7.3 and the .NET 6 runtime installer from
pinned URLs and checks their size and SHA-256 before embedding them. See
[tools/setup/README.md](tools/setup/README.md).

## Special thanks to

- **[CoopAnything](https://github.com/cranebeaker/coop-anything)**: the guide and workflow this co-op mod was built with.
- **Claude**: for helping to analyze the game's code and suggesting fixes.

## Credits and license

A fork of [roosterdevv/granny-coop](https://github.com/roosterdevv/granny-coop), MIT.
This fork is MIT too: see [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md).
Granny is a game by DVloper; this is an unofficial fan mod and contains no game files.
