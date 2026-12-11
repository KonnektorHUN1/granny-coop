"""Builds docs/index.html (the GitHub Pages site) from the feature list below.

Run:  python site/build.py <github-owner>
Edit the FEATURES table when a feature changes status, then rebuild.
"""
import html
import pathlib
import sys

OWNER = sys.argv[1] if len(sys.argv) > 1 else "OWNER"
REPO = "granny-coop"
VERSION = "0.20.0"
# Versions in PATCH_NOTES that have no GitHub release (and installer) yet.
UNRELEASED = set()
GAME_BUILD = "v1.3.5 (buildid 26572705)"

# key, title, blurb, bar fill (%), css colour variable
STATUSES = [
    ("synced", "Fully synced", "Tested by players. Works the same on both screens.", 100),
    ("review", "Needs review", "Built and passing the automated two-client tests. Waiting for players to confirm.", 72),
    ("buggy", "Working, may be buggy", "Works, with known rough edges or cases nobody has tried yet.", 45),
    ("broken", "Not working", "Not synced yet, or still in development.", 10),
]

SHORT_TAB = {"synced": "Synced", "review": "Needs review", "buggy": "May be buggy", "broken": "Not working"}
SHORT = {"synced": "Synced", "review": "Review", "buggy": "Buggy", "broken": "Not yet"}

FEATURES = {
    "synced": [
        ("Players", "Movement and look direction", "You see your friend walk, crouch and look around in real time."),
        ("World", "Doors and locks", "Every door opens, closes and locks for both, with the game's own sounds."),
        ("Items", "Pick up, hold, drop", "Held items show in your friend's hand. Dropped items fall smoothly on both screens."),
        ("Items", "Daily item layout", "The random spots items spawn in each day come from the host, so you both search the same house."),
        ("World", "Knocked-over objects", "Paintings, plates, tables, lamps and boxes."),
        ("World", "Using items at places", "For example the book at the altar."),
        ("World", "House mechanics", "Roof, microwave, kitchen counter door, guillotine, window, sewer hatch."),
        ("World", "Car glovebox and doors", ""),
        ("World", "Sauna", "Door, lock and on/off switch."),
        ("Players", "Hiding spots", "Beds, coffins and the car. One player per spot. A friend under a bed is shown lying there."),
        ("Players", "Human player model", "Your friend is a white human figure at the real player height: it walks, crouches, looks around and holds items."),
        ("Items", "Lantern and flashlight", "Each player takes their own. Held in the left hand, with real light."),
        ("Granny", "One Granny for both", "She sees and chases either player. The host runs her."),
        ("Granny", "Granny hears both players", "Noises the guest makes, and things they knock over, alert Granny just like the host's do."),
        ("Death", "Shared death", "The caught player sees their death, then spectates the teammate. The day ends only when both are caught."),
        ("Lobby", "Lobby by IP", "Host or join by IP. Names, the host's settings and the intro carry over to the guest."),
        ("Network", "Resync and lag smoothing", "Every few seconds the game checks for anything out of sync and fixes it."),
    ],
    "review": [
        ("Granny", "Granny's animation for guests", "Guests see the host's Granny animation: no walking in place, no T-pose."),
        ("Granny", "Hitting Granny", "Shotgun, crossbow, pepper spray, the car and the freeze trap knock her out in every player's game."),
        ("Granny", "Chase music", "Only the player Granny is chasing hears the chase music."),
        ("Granny", "Granny's bear traps", "The traps she drops show up for everyone and disappear for everyone."),
        ("Death", "Spectating fixes", "The house stays lit while you spectate, and a hiding teammate is shown from their hiding view."),
        ("Players", "Death ragdoll", "A killed player falls as a ragdoll, which freezes after a few seconds."),
        ("Players", "Falling and getting up", "After a bad landing your friend falls over and gets back up."),
        ("Players", "Climbing through the window", "Your friend climbs out of and in through the window instead of vanishing."),
        ("Items", "Loaded crossbow and shotgun", "Shown loaded in the player's hand, and still loaded when someone else picks them up."),
        ("Items", "Crossbow darts", "A fired dart flies in every player's game."),
        ("Items", "Quick drop and pick-up", "Dropping and quickly picking an item back up no longer duplicates it."),
        ("World", "Cellar elevator", "The elevator and its door move for everyone."),
        ("World", "Playhouse window", "The little window opens for everyone once both cogwheels are in."),
        ("World", "Remote-control lock and steel door", "Unlocking them opens the door for every player, not just visually."),
        ("World", "Spiders", "The upstairs spider and the big cellar spider are where the host's are, for everyone."),
        ("World", "Slendrina's mother behind the bookshelf", "She crawls out for every player, not only the one who set her off."),
        ("Items", "The key from Slendrina's mother", "One key for everyone: picked up, it is gone for all, and dropped it shows for all."),
        ("Players", "Up to 4 players", "Host plus three guests: everyone sees everyone, Granny goes for the nearest player she sees, and the day ends when everyone is caught. Tested with game copies on one PC, not yet by four real players."),
        ("Granny", "Granny amount", "The host picks 1 to 4 Grannies (GRANNIES in the lobby). Each extra Granny hunts and catches on her own, the same for everyone."),
        ("Granny", "Kill animation for everyone", "When Granny catches a player, the others see her finish them."),
        ("Players", "Hiding in the car together", "Every player can hide in the car at once."),
        ("Items", "Shotgun parts on the table", "A part put on the table stays there for every player."),
        ("Network", "Catching up after a dropout", "A frozen game gets 20 s before it is dropped, and a player who comes back a day behind catches up."),
        ("Death", "First-person spectating", "See through your teammate's eyes, with their held items in view."),
        ("Granny", "Granny finishes her kill", "The kill animation plays out before she goes after the other player."),
        ("Escape", "Joint escape", "Both players must be close. The cutscene plays on both screens at once and you stay connected."),
        ("Escape", "LEFT BEHIND", "If one player escapes while the other is dead, the game-over screen says who was left behind."),
        ("Death", "Teammate's body on the floor", "A dead teammate lies where they were caught."),
        ("Lobby", "Steam friend invites", "Invite through the Steam overlay and connect over Steam, no ports needed. Needs two PCs to confirm."),
        ("Escape", "Car and cellar escapes", "The front-door escape is tested; these two are not yet."),
        ("Network", "Play over the internet", "Tested on one PC and LAN. High ping may show rubber-banding."),
    ],
    "buggy": [
        ("Death", "Spider, falling and explosion deaths", "Should work like Granny's catch, but nobody has tested them yet."),
        ("Granny", "Granny spotting the guest", "The host emulates Granny's eyes for the guest, so it can differ slightly from single player."),
        ("World", "Hearing your friend's knocked-over objects", "Granny hears them, but the sound may not play for you."),
        ("World", "The well winch", "Pulling up the rope with the winch handle shows for both players. Tested on one PC, not yet by players."),
    ],
    "broken": [
        ("Death", "Revive", "Hold F next to a dead teammate. In development: locked off for now."),
        ("World", "Numbered boxes in the cellar", "Not synced yet."),
    ],
}

# Newest first. (version, date, headline, [notes], [needs review], major). The first one is shown open.
# The last two are optional: a blue "Needs review" list and a MAJOR UPDATE badge.
PATCH_NOTES = [
    ("0.20.0", "2026-12-11", "Four players, more Grannies", [
        "Up to 4 players: the host and three guests.",
        "New GRANNIES button in the lobby (left, under Music / Volume): the host picks 1 to 4 Grannies. Each extra Granny hunts on her own and is in the same place for everyone.",
        "When Granny catches a player, everyone sees her kill animation; before, she just stood in front of them.",
        "Everyone can hide in the car together.",
        "A shotgun part put on the table stays there, for every player.",
        "A player whose game froze during a new day is no longer dropped after 5 seconds (now 20), and a player who comes back a day behind catches up to the host's day.",
        "Everyone needs 0.20.0: older versions can't join.",
    ], [
        "Playing with 4 players.",
        "The GRANNIES button with 2, 3 or 4 Grannies: hunting, catching and getting hit.",
        "Hiding in the car together.",
        "Coming back after a dropout and catching up to the host's day.",
        "Granny's kill animation seen by the other players.",
    ], True),
    ("0.19.1", "2026-12-10", "Slendrina's mother and her key", [
        "Slendrina's mother crawling out from behind the bookshelf now happens for every player.",
        "The key she drops is one key for everyone: when someone picks it up it is gone for all, it no longer shows up twice, and a dropped key is visible to everyone.",
        "Dropped items and flying crossbow darts are copied with the right model (darts showed up as a syringe), and a dart is no longer shown twice.",
        "Works with 0.19.0, but the new fixes only sync between players who both have 0.19.1.",
    ], [
        "Slendrina's mother crawling out from behind the bookshelf for every player.",
        "Her key: picking it up, dropping it and picking it up again with two or three players.",
        "Crossbow darts in flight looking right for the other players.",
    ]),
    ("0.19.0", "2026-12-03", "Your playtest list, fixed", [
        "Granny looks the same for everyone: guests no longer see her walk in place or T-pose.",
        "Shooting her, spraying her, hitting her with the car or freezing her now counts in every player's game.",
        "Only the player Granny is chasing hears the chase music.",
        "Spectating: the house stays lit (no more black upstairs), and a teammate hiding under a bed or in a box is shown from their hiding view.",
        "Granny's bear traps, the cellar elevator and its door, flying crossbow darts and both spiders (upstairs and the big one in the cellar) are synced.",
        "Player models fall as a ragdoll when killed (it freezes after a few seconds, so nobody can kick it), fall over and get back up after a bad landing, and climb through the window instead of vanishing.",
        "Everyone needs 0.19.0: older versions can't join.",
    ], [
        "A loaded crossbow or shotgun shown in the player's hand, and still loaded when someone else picks it up.",
        "The little playhouse window opening after both cogwheels are in, for every player.",
        "The remote-control lock and the steel door opening for every player, not only looking open.",
        "Dropping and quickly picking an item back up no longer duplicating it.",
        "The window climbing animation.",
        "Getting bitten by the spiders as a guest.",
    ], True),
    ("0.18.0", "2026-11-30", "Three players", [
        "Up to 3 players: the host and two guests. Join by IP or Steam invite as before.",
        "Everyone sees the other two players, what they hold, where they hide and when they are caught.",
        "Granny goes for the nearest player she can see, and loses each guest separately.",
        "The day ends only when all three are caught. While you are dead you watch a living teammate; click to switch to the other one.",
        "Escaping needs every living player at the exit; the dead are left behind.",
        "Everyone needs 0.18.0: older versions can't join a 0.18.0 game.",
    ]),
    ("0.17.2", "2026-11-30", "Pause menu and well fixes", [
        "The pause menu works again in co-op. Before, Resume and Main Menu did nothing and the menu stayed on screen until a restart.",
        "The well winch can be cranked again. 0.17.1 stopped both players from turning it.",
        "Turning the winch now pulls the rope up on both screens, and placing the handle on the well counts for both players.",
    ]),
    ("0.17.1", "2026-11-30", "Fixes from your playtests", [
        "Picking up an item no longer messes up your friend's hand. Before, if one player held something and the other picked up an item, the first player's Space key dropped the friend's item out of their own hand.",
        "Granny can no longer track a player through walls. When she loses sight of the guest she searches where she last saw them, then goes back to patrolling.",
        "Granny turns to the host when she can see him and the guest is out of sight, and notices a player standing right next to her.",
        "The well: turning the winch handle to pull up the rope now shows for both players. New and not tested by players yet.",
    ]),
    ("0.17.0", "2026-11-29", "A real player model", [
        "Your friend is now a white human figure instead of a placeholder: head, body, arms and legs with smooth joints.",
        "It walks with swinging arms and legs, crouches by bending the knees, and its head follows where your friend looks.",
        "It raises an arm for the item or light it is holding.",
        "It is as tall as a real player and stands on the floor (the old model was too small and floated).",
        "A friend hiding under a bed is shown lying face down under it. Coffins and the car still hide them completely.",
    ]),
    ("0.16.3", "2026-11-27", "Open Beta", [
        "Revive is locked off for now (in development).",
        "One-click installer 1.1.0, now in English. Host or join from the game's lobby.",
    ]),
    ("0.16.2", "2026-11-27", "Host death fix", [
        "No black screen for the guest when the host dies.",
        "Revive toggle on the Options page (off by default).",
    ]),
    ("0.16.1", "2026-11-27", "Revive fixes", [
        "A revived player can pick things up again and the view no longer snaps back to the death spot.",
        "A dead teammate's body lies on the floor. One revive per day.",
    ]),
    ("0.16.0", "2026-11-27", "Escape together", [
        "Joint escape: both players must be close, and the escape plays on both screens.",
        "First-person spectating of your teammate; Granny finishes her kill animation.",
    ]),
]

DL = f"https://github.com/{OWNER}/{REPO}/releases/latest/download/GrannyCoop-Setup.exe"
REL = f"https://github.com/{OWNER}/{REPO}/releases/latest"
GH = f"https://github.com/{OWNER}/{REPO}"


def e(s):
    return html.escape(s, quote=True)


def summary_bar():
    total = sum(len(v) for v in FEATURES.values())
    segs, legend = [], []
    for key, title, _, _ in STATUSES:
        n = len(FEATURES[key])
        pct = 100.0 * n / total
        segs.append(f'<span class="seg s-{key}" style="--w:{pct:.2f}%" title="{e(title)}: {n}"></span>')
        legend.append(f'<li><a href="#{key}" data-tab="{key}"><i class="dot s-{key}"></i>{e(title)} <b>{n}</b></a></li>')
    return total, "".join(segs), "".join(legend)


def feature_groups():
    """The bat's tab buttons and one panel per status."""
    tabs, panels = [], []
    for i, (key, title, blurb, fill) in enumerate(STATUSES):
        items = FEATURES[key]
        sel = "true" if i == 0 else "false"
        tabs.append(
            f'<button class="bat-tab" role="tab" id="tab-{key}" aria-controls="{key}" aria-selected="{sel}" tabindex="{0 if i == 0 else -1}">'
            f'<svg class="splat" viewBox="0 0 200 100" aria-hidden="true"><use href="#splat"/></svg>'
            f'<span class="drips" aria-hidden="true"><i></i><i></i><i></i></span>'
            f'<span class="bt-label">{e(SHORT_TAB[key])}</span><span class="bt-count">{len(items)}</span></button>')
        rows = []
        for area, name, desc in items:
            d = f'<p>{e(desc)}</p>' if desc else ""
            rows.append(
                f'<li class="feat">'
                f'<div class="feat-head"><span class="area">{e(area)}</span><h4>{e(name)}</h4></div>'
                f'{d}'
                f'<div class="barrow"><div class="bar" aria-hidden="true"><span class="fill s-{key}" style="--fill:{fill}%"></span></div>'
                f'<span class="tag t-{key}">{e(SHORT[key])}</span></div>'
                f'</li>')
        panels.append(
            f'<section class="group g-{key}" id="{key}" role="tabpanel" aria-labelledby="tab-{key}">'
            f'<header class="group-head"><div><h3><i class="dot s-{key}"></i>{e(title)}</h3><p>{e(blurb)}</p></div>'
            f'<span class="count">{len(items)}</span></header>'
            f'<ul class="feats">{"".join(rows)}</ul></section>')
    return "".join(tabs), "".join(panels)


def patch_notes():
    out = []
    for i, pn in enumerate(PATCH_NOTES):
        ver, date, head, notes = pn[:4]
        review = pn[4] if len(pn) > 4 else []
        major = pn[5] if len(pn) > 5 else False
        items = "".join(f"<li>{e(n)}</li>" for n in notes)
        latest = '<span class="pn-new">Latest</span>' if i == 0 else ""
        badge = '<span class="pn-major">Major update</span>' if major else ""
        rev = ""
        if review:
            rev = ('<div class="pn-review"><span class="pn-review-h">Needs review</span>'
                   '<p>Built and tested with several game copies on one PC, but not yet by players. Tell us how these work for you.</p>'
                   '<ul>' + "".join(f"<li>{e(n)}</li>" for n in review) + '</ul></div>')
        out.append(
            f'<details class="pn wood{" pn-is-major" if major else ""}"{" open" if i == 0 else ""}>'
            f'<summary><span class="pn-ver">v{e(ver)}</span><span class="pn-head">{e(head)}</span>{badge}{latest}'
            f'<time datetime="{e(date)}">{e(date)}</time></summary>'
            f'<ul>{items}</ul>{rev}'
            + (f'<a class="pn-link" href="{GH}/commits/main">Source on GitHub (no download yet) ↗</a></details>'
               if ver in UNRELEASED else
               f'<a class="pn-link" href="{GH}/releases/tag/v{e(ver)}">Release page ↗</a></details>'))
    return "".join(out)


total, segs, legend = summary_bar()
TABS, PANELS = feature_groups()
page = (pathlib.Path(__file__).parent / "template.html").read_text(encoding="utf-8")
for k, v in {
    "{{DL}}": DL, "{{OWNER}}": OWNER, "{{REPO}}": REPO, "{{REL}}": REL, "{{GH}}": GH, "{{VERSION}}": VERSION, "{{GAME_BUILD}}": GAME_BUILD,
    "{{TOTAL}}": str(total), "{{SEGS}}": segs, "{{LEGEND}}": legend, "{{TABS}}": TABS, "{{PANELS}}": PANELS,
    "{{SYNCED}}": str(len(FEATURES["synced"])), "{{PATCH_NOTES}}": patch_notes(),
}.items():
    page = page.replace(k, v)
out = pathlib.Path(__file__).parent.parent / "docs" / "index.html"
out.parent.mkdir(exist_ok=True)
out.write_text(page, encoding="utf-8")
(out.parent / ".nojekyll").write_text("", encoding="utf-8")
# The page loads ./laugh1.mp3 and ./laugh2.mp3 for the distant laughs.
for mp3 in (pathlib.Path(__file__).parent / "audio").glob("*.mp3"):
    (out.parent / mp3.name).write_bytes(mp3.read_bytes())
print("wrote", out, f"({total} features)")
