"""Builds docs/index.html (the GitHub Pages site) from the feature list below.

Run:  python site/build.py <github-owner>
Edit the FEATURES table when a feature changes status, then rebuild.
"""
import html
import pathlib
import sys

OWNER = sys.argv[1] if len(sys.argv) > 1 else "OWNER"
REPO = "granny-coop"
VERSION = "0.16.3"
GAME_BUILD = "v1.3.5 (buildid 26572705)"

# key, title, blurb, bar fill (%), css colour variable
STATUSES = [
    ("synced", "Fully synced", "Tested by players. Works the same on both screens.", 100),
    ("review", "Needs review", "Built and passing the automated two-client tests. Waiting for players to confirm.", 72),
    ("buggy", "Working, may be buggy", "Works, with known rough edges or cases nobody has tried yet.", 45),
    ("broken", "Not working", "Not synced yet, or still in development.", 10),
]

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
        ("Players", "Hiding spots", "Beds, coffins and the car. One player per spot."),
        ("Items", "Lantern and flashlight", "Each player takes their own. Held in the left hand, with real light."),
        ("Granny", "One Granny for both", "She sees and chases either player. The host runs her."),
        ("Death", "Shared death", "The caught player sees their death, then spectates the teammate. The day ends only when both are caught."),
        ("Lobby", "Lobby by IP", "Host or join by IP. Names, the host's settings and the intro carry over to the guest."),
        ("Network", "Resync and lag smoothing", "Every few seconds the game checks for anything out of sync and fixes it."),
    ],
    "review": [
        ("Death", "First-person spectating", "See through your teammate's eyes, with their held items in view."),
        ("Granny", "Granny finishes her kill", "The kill animation plays out before she goes after the other player."),
        ("Escape", "Joint escape", "Both players must be close. The cutscene plays on both screens at once and you stay connected."),
        ("Escape", "LEFT BEHIND", "If one player escapes while the other is dead, the game-over screen says who was left behind."),
        ("Death", "Teammate's body on the floor", "A dead teammate lies where they were caught."),
        ("Lobby", "Steam friend invites", "Invite through the Steam overlay and connect over Steam, no ports needed. Needs two PCs to confirm."),
        ("Escape", "Car and cellar escapes", "The front-door escape is tested; these two are not yet."),
    ],
    "buggy": [
        ("Death", "Spider, falling and explosion deaths", "Should work like Granny's catch, but nobody has tested them yet."),
        ("Network", "Play over the internet", "Tested on one PC and LAN. High ping may show rubber-banding."),
        ("Granny", "Granny spotting the guest", "The host emulates Granny's eyes for the guest, so it can differ slightly from single player."),
    ],
    "broken": [
        ("Death", "Revive", "Hold F next to a dead teammate. In development: locked off for now."),
        ("Granny", "Granny hearing the guest", "Noises the guest makes do not alert Granny."),
        ("World", "Sounds of the other player's objects", "You don't hear things your friend knocks over."),
        ("Players", "More than 2 players", ""),
        ("Game", "Other game versions", "Only the Steam version " + GAME_BUILD + "."),
    ],
}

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
        legend.append(f'<li><i class="dot s-{key}"></i>{e(title)} <b>{n}</b></li>')
    return total, "".join(segs), "".join(legend)


def feature_groups():
    out = []
    for key, title, blurb, fill in STATUSES:
        items = FEATURES[key]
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
        out.append(
            f'<section class="group g-{key}" id="{key}">'
            f'<header class="group-head"><div><h3><i class="dot s-{key}"></i>{e(title)}</h3><p>{e(blurb)}</p></div>'
            f'<span class="count">{len(items)}</span></header>'
            f'<ul class="feats">{"".join(rows)}</ul></section>')
    return out[0] + '<div class="stack">' + "".join(out[1:]) + "</div>"


total, segs, legend = summary_bar()
page = (pathlib.Path(__file__).parent / "template.html").read_text(encoding="utf-8")
for k, v in {
    "{{DL}}": DL, "{{REL}}": REL, "{{GH}}": GH, "{{VERSION}}": VERSION, "{{GAME_BUILD}}": GAME_BUILD,
    "{{TOTAL}}": str(total), "{{SEGS}}": segs, "{{LEGEND}}": legend, "{{GROUPS}}": feature_groups(),
    "{{SYNCED}}": str(len(FEATURES["synced"])),
}.items():
    page = page.replace(k, v)
out = pathlib.Path(__file__).parent.parent / "docs" / "index.html"
out.parent.mkdir(exist_ok=True)
out.write_text(page, encoding="utf-8")
(out.parent / ".nojekyll").write_text("", encoding="utf-8")
print("wrote", out, f"({total} features)")
