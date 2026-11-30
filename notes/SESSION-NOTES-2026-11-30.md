# Session notes — 2026-11-30 (v0.17.0 → v0.17.1)

For the next Claude working on this repo. `UPSTREAM-NOTES.md` stops at §32 (v0.8.1);
`CHANGELOG.md` is the only record of v0.9–v0.17.0. This file covers one session.

## Context

The owner played v0.17.0 with a friend (two PCs, real network) and reported three bugs.
All three were fixed **in code only**. Nothing was compiled or run in this session:
the dev PC has the game at `D:\SteamLibrary\steamapps\common\Granny` but **no
MelonLoader / Il2CppAssemblies** there, and `GRANNY_TEST` is unset, so the csproj
references cannot resolve. First job for the next session: build, fix any compile
errors, and run a two-instance test of each fix below.

Note: the git repo root is the owner's whole home folder (`C:\Users\Szilagyi`), not this
project folder. Nothing was committed.

## Bug 1 (MAJOR) — the peer's pickup landed in your hand

**Report:** P1 holds item A, P2 picks up item B. On P1's screen P2 "dropped" A, P1 still
had the drop prompt, and pressing Space dropped **P2's item B out of P1's hand**.

**Cause (`ItemSync.Apply`):** when the peer picked something up, the receiving end
*wrote its own `have<Item>` flag = true* "so the world agrees", then hid the local
hand slot and drew the item on the avatar. Granny has one hand: with two `have` flags
set, the game's drop key / `CheckInventory` acted on the peer's item (spawned B at
P1's DropPoint, cleared haveB → Poll sent "B none" back, which also hit P2).
A second path did the same thing: flags already true at `Prepare` had owner 0 (None),
and owner 0 meant "mirror into the receiver's own hand".

**Fix (ItemSync.cs):**
- `Apply`: for a peer-owned "have", the local flag is set/kept **false**
  (`localFlag = value && !peerOwned`); only `HideLocal` + `Avatar.SetHeldItem` run.
  `e.Last` tracks the local flag, `e.Owner` tracks who holds it.
- Owner 0 + "have" from the wire is attributed to the sender, never to us.
- A "none" for an item that is in **our** hand (`before && e.Owner == ours`) is ignored
  as stale (logged `ignored stale none`).
- `Prepare` sets `e.Owner = SideOf(role)` for flags already true.
- `BuildSnapshotBody` (host) reports guest-held items as have/owner=guest even though
  the host's flag is now false.
- Snapshot handling compares against the effective local flag (`wantLocal`).
- `PeerHolds()` helper added (currently unused).

**Risk to check:** any game logic that relied on the peer's flag being set locally
(e.g. a key held by the peer unlocking something on this end). Doors/locks go through
DoorSync/WorldSync, so probably none.

## Bug 2 (MAJOR) — Granny locked onto the guest with wallhack

**Report:** host is chased, loses Granny; Granny spots the guest; from then on she
ignored the host until she killed the guest, and always knew where the guest was.

**Cause (`GrannyArbiter.Tick`):** once `_focusGuest` was true it only switched back
when the host was seen (after the 4 s hold); if neither was seen, focus stayed on the
guest forever, and the proxy target `GrannyCoop_GuestTarget` followed the guest's
live position every frame → omniscient chase. Host sight used `InSight(transform +1.6/+0.9)`
with a plain Linecast, which the host's own collider can block.

**Fix (GrannyArbiter.cs):**
- `_guestLastSeen`; the proxy follows the guest live only while seen (+0.75 s grace),
  otherwise it stays at the last sighting (she searches there).
- After `LoseSec` = 5 s unseen she gives up: `LoseGuest()` → `player` back to the host,
  clears seePlayer/huntPlayer/grannyIsFollow/GrannyGonnaSmack/playerNearGranny, then
  `newNav()` (patrol, **not** target = host, so no host wallhack either). Logged
  `lost the guest, patrolling`; counter `arbLost=` in the status line.
- Guest out of sight + host seen → switch to host after 1 s, ignoring the 4 s hold.
- `SeesHostBody()`: host counted as seen if within 3 m (flat) of her, or the eye ray
  reaches the host's controller centre/head — a ray stopped by the host's own collider
  counts as seen (`SeesBody`).

**To verify:** that `newNav()` actually picks a waypoint (it is what the hostDead path
already uses), and tune `LoseSec`/`NoticeDist` by feel.

## Bug 3 — well winch/rope not synced

No existing sync touched the well (not under WorldSync's `Roots`, no well code anywhere).

**What the game has** (strings from `Granny_Data/il2cpp_data/Metadata/global-metadata.dat`,
no runtime dump): one class with fields `playerVevar, brunnsVevButton, rope, winch,
noMoreVev, vevInPlace, brunnsLjud` (sits between `PlayerHealthOwn`-ish player fields
and `PlayerWindowController` in the string table — class name **unknown**); a class
around `vevaBrunnsVev, brunnsVevScriptHolder, vevarBrunnLjud, vevar, vevarInte, vevLjud,
PlayerVevar`; inventory has `havebrunnsvev / newbrunnsvev / placebrunnsvev /
brunnsvevInPlace / brunnsvevsHolder`; DropSync tag `brunnsvevpickup`.

**New `WellSync.cs`** (world message kinds 20 = pose, 21 = request, routed via
`WorldSync.OnWell`; ticked from `OnLateUpdate`, reset on scene load, `well=` in status):
- Finds, by reflection over the Il2Cpp game assembly, the first type with both `rope`
  and `winch` properties; finds its instance by `GetIl2CppType().Name`; wraps it with
  `Activator.CreateInstance(type, ptr)`. Retries every 3 s, 30 tries. Logs
  `COOP well: bound <Type> on '<go>' parts=.. vals=.. gate=..` with every field it took —
  **read this log line first** in the next test.
- Mirrors local pose + activeSelf of every Transform under `rope`, `winch` and other
  well-named object fields (not button/text/sound), max 200, chunks of 18.
- Mirrors writable bool/int/float fields (all of them if the class name looks like a
  well class, otherwise only well-named ones; never `player*`; max 16).
- Gate: `playerVevar` (bool) = local player is cranking (+3 s tail). The cranking end
  streams at 15 Hz + one final send; the other end applies and keeps re-applying in
  LateUpdate ("held") until its own player cranks. Guest sends a request on bind; host
  answers with its full state.
- Both ends must enumerate the same part count, else the message is ignored (logged).

**Unknowns:** whether `rope`/`winch` are GameObjects/Transforms, whether the rope is
moved by transform, scale, or an Animation (if Animation-driven, the hold may fight it),
whether `playerVevar` is a bool, and whether the bucket's item/reward also needs
syncing. If the bound type turns out to be a big player class, narrow `_vals`.

## Files touched

`ItemSync.cs`, `GrannyArbiter.cs`, `WellSync.cs` (new), `WorldSync.cs` (OnWell hook),
`GrannyCoopMod.cs` (wiring, version), `GrannyCoop.csproj` (0.17.1), `README.md`,
`CHANGELOG.md`, this file.
