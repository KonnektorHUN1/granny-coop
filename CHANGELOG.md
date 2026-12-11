# Changelog

Newest first. Versions before 0.9 are the upstream mod's.

- v0.20.0: up to 4 players; GRANNIES button (host picks 1-4 Grannies, each copy hunts on its own and is synced); the car takes every player; when Granny catches a player everyone sees her kill animation (Hit, then pepperHit); a player that drops out no longer comes back a day behind (20 s timeout, the host shares its day and a late game catches up); shotgun parts on the table stay and are shared. Protocol v7
- v0.19.1: Slendrina's mother crawling out from behind the bookshelf (and her teleport trigger) happens for every player; the key she drops is one key for everyone (picked up = gone for all, no duplicate, a dropped key is visible to all); dropped items and darts copy the right model
- v0.19.0 (MAJOR): Granny's animation comes from the host (no more walking in place / T-pose); shotgun, crossbow, pepper spray, car and freeze-trap hits on Granny happen in every game; only the chased player hears the hunt music; Granny's bear traps, the elevator, the playhouse cogwheels, the steel door, the remote-control lock, crossbow darts and both spiders are synced; a loaded crossbow/shotgun shows in the hand and stays loaded when passed on; spectating a hidden player shows their hiding view, and the house lights follow the spectator camera; a quick drop + pick-up no longer leaves a copy; player models ragdoll when killed (frozen after 4 s), fall and get up after a bad landing, and climb through the window
- v0.18.0: up to 3 players (host + 2 guests); the host relays each guest's state to the other; Granny picks the nearest player she can see; the day ends when all are caught; a dead player can click to watch the other living teammate; escape needs every living player at the exit. Protocol v5: 0.17.x and 0.18 can't play together
- v0.17.2: pause menu works again while connected (Resume / Main Menu were stuck); the well winch can be cranked again and the rope moves for both players
- v0.17.1: a teammate's pickup no longer lands in your hand (drop key dropped their item); Granny loses a guest she can't see and turns to a visible host; well winch/rope synced (untested)
- v0.17.0: human player model (white, animated, real player height, on the floor); a player under a bed is shown lying there
- v0.16.3: revive locked off (in development); English one-click installer 1.1.0
- v0.16.2: no black screen when the host dies; revive toggle (off by default)
- v0.16.1: revive restores everything; teammate's body on the floor; one revive per day
- v0.16.0: revive, joint escape, POV spectating, Granny finishes her kill
- v0.15.0: resync under packet loss; own light source each; avatar hand empties on drop
- v0.14.1: no duplicate of an item taken early; smooth falling drops
- v0.14.0: dropped items for both players, sauna state, door tags
- v0.13.1: WorldSync leaves hiding views, cameras and ItemSync items alone
- v0.13.0: generic world sync, hiding spots, doors play their own clips
- v0.12.2: every player can pick up their own light source
- v0.12.1: flashlight beam points where the peer looks
- v0.12.0: the peer's lantern/flashlight in the avatar's left hand, lit
- v0.11.0: in-game lobby with Steam friend invites and IP host/join
- v0.10.0: shared death - the day ends only when every player is caught
- v0.9.0: Granny chases the guest; smooth remote doors; visible held item
- v0.8.1: move the live item, not its prefab; keep the spectator pose
- v0.8.0: replicate the host's item layout
- v0.7.0: keep the world running on pause, item ownership, taller avatars
- v0.6.0: item sync both ways, with the hand mirrored on receive
- v0.5.3: a scene change ends the death and tells the peer
- v0.5.2: hide the dead peer's avatar on the survivor's client
- v0.5.1: release the death view when the game revives the player
- v0.5.0: keep the death view on the surviving player
- v0.4.8: a guest follows the host's scene
