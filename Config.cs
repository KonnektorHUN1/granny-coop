using System;
using MelonLoader;

namespace GrannyCoop
{
    /// <summary>
    /// Values live in MelonLoader preferences (UserData/MelonPreferences.cfg,
    /// private to each game folder) and can be overridden per launch with
    /// command-line flags, which is how the two-instance tests run:
    ///   Granny.exe --coop-host --coop-name=Host --coop-autoplay
    ///   Granny.exe --coop-join=127.0.0.1 --coop-name=Guest --coop-autoplay
    /// </summary>
    internal sealed class CoopConfig
    {
        public CoopRole Role = CoopRole.Off;
        public string Address = "127.0.0.1";
        public int Port = 47777;
        public string PlayerName = "Player";
        public bool AutoPlay;
        public bool TestMove;
        public bool Probe;
        public bool DropVis;   // QA: take a vase through the game's own pickup/drop path
        public bool DoorTest;
        public bool ItemTest;
        public bool PlaceTest;  // QA: move one item on the guest, wait for the host to undo it
        public bool ItemProbe;  // QA: name the InventoryController method that reverts a flag
        public bool Spectate;   // QA: force the spectator view without dying
        public bool CatchTest;  // QA: teleport onto Granny so she catches us
        public bool PauseTest;
        public bool WellTest;
        public bool GrannyHitTest;
        public bool ExtrasTest;
        public bool BodyTest;
        public int GrannyAmount;     // QA (v0.20.0): --coop-grannies=N, the host's Granny amount
        public bool ShotgunTest;     // QA (v0.19.2): put shotgun part 2 on the table at 60 s
        public bool KeyTest;         // QA (v0.19.1): the mother's key appears at 100 s
        public bool KeyPick;         // QA (v0.19.1): and is picked up here at 115 s        // QA (v0.19.0): fall at 45 s, climb out of the window at 60 s      // QA (v0.19.0): elevator, tile, cogwheels, trap, dart on this end   // QA (v0.19.0): 100 s into the scene, this end's Granny is hit by the shotgun   // QA (v0.17.2): the host simulates 4 s of cranking 40 s after the well binds
        public bool ItemDump;
        public bool Lure;
        public bool UiDump;
        public bool LobbyHost;          // QA: press "Host by IP" on the Options page
        public string LobbyJoin;        // QA: join this address from the Options page
        public float LobbyStartAfter = -1f; // QA: host presses Continue N s after the guest connects
        public bool LobbySettings;
        public bool LobbyFocusIp;
        public bool LobbyRestore;
        public bool LobbyInvite;
        public bool LightTest;
        public bool AvatarCam;          // QA (v0.17.0): an extra camera + lamp in front of the remote avatar
        public bool BedTest;            // QA (v0.17.0): with --coop-hidetest, hide under bed 1 (30-75 s)
        public bool WalkSide;           // QA (v0.17.0): after the light QA move, the host walks sideways in front of the guest
        public bool WorldProbe;
        public bool HideTest;
        public bool WorldTest;
        public bool DropTest;           // QA: host drops a vase copy at 40 s, guest picks it up at 55 s
        public bool TagTest;
        public bool SaunaTest;
        public bool EarlyPick;
        public bool ReviveTest;
        public bool EscapeTest;
        public bool BodyView;           // QA: host stands 3 m from the dead guest, facing it         // QA: host tries the exit door far (blocked) and near (escape)         // QA: host walks to the dead guest and "holds F"          // QA: host destroys the house vase 3 s into the scene          // QA: guest locks the sauna door by tag, host unlocks it            // QA: host flips the sauna lever tag at 45 s          // QA: microwave clip at 40 s, shove a table at 45 s           // QA: hide in the coffin (or bed 1) at 30 s, leave at 50 s         // QA: inventory + idle noise of the gameplay scene          // QA: take the light source and stand in view        // QA: press Invite Friends once on the page       // QA: set the options back to the owner's values       // QA: focus the IP box (checks keyboard input works)      // QA: host changes difficulty/locks/light once connected     // QA: dump the settings page UI after Play
        public float CatchTestAt; // QA: seconds in the gameplay scene before catchtest starts       // QA: stand 4 m in front of Granny (v0.9.0)   // QA: log every item's live pose with each status line  // QA: simulate the settings menu's Time.timeScale = 0

        public static CoopConfig Load()
        {
            var cfg = new CoopConfig();

            try
            {
                var cat = MelonPreferences.CreateCategory("GrannyCoop");
                var mode = cat.CreateEntry("Mode", "Off",
                    "Mode", "Off, Host or Join");
                var addr = cat.CreateEntry("Address", "127.0.0.1",
                    "Address", "Host address to join (direct IP or virtual LAN)");
                var port = cat.CreateEntry("Port", 47777,
                    "Port", "UDP port the host listens on");
                var name = cat.CreateEntry("PlayerName", "Player",
                    "Player name", "Shown in logs and on other players' screens");
                var auto = cat.CreateEntry("AutoPlay", false,
                    "Auto play", "DA-0: drive the menu automatically (test harness only)");

                cfg.Role = ParseRole(mode.Value);
                cfg.Address = addr.Value;
                cfg.Port = port.Value;
                cfg.PlayerName = name.Value;
                cfg.AutoPlay = auto.Value;
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP preferences FAILED: " + e.GetType().Name + ": " + e.Message);
            }

            // Command-line overrides win: they let two copies of the game on one
            // PC (or a scripted test) choose a role without editing preferences.
            foreach (var raw in Environment.GetCommandLineArgs())
            {
                var a = raw.TrimStart('-');
                if (a == "coop-host") cfg.Role = CoopRole.Host;
                else if (a == "coop-join") cfg.Role = CoopRole.Join;
                else if (a == "coop-off") cfg.Role = CoopRole.Off;
                else if (a == "coop-autoplay") cfg.AutoPlay = true;
                else if (a == "coop-testmove") cfg.TestMove = true;
                else if (a == "coop-probe") cfg.Probe = true;
                else if (a == "coop-dropvis") cfg.DropVis = true;
                else if (a == "coop-doortest") cfg.DoorTest = true;
                else if (a == "coop-itemtest") cfg.ItemTest = true;
                else if (a == "coop-placetest") cfg.PlaceTest = true;
                else if (a == "coop-itemprobe") cfg.ItemProbe = true;
                else if (a == "coop-spectate") cfg.Spectate = true;
                else if (a == "coop-catchtest") cfg.CatchTest = true;
                else if (a == "coop-pausetest") cfg.PauseTest = true;
                else if (a == "coop-welltest") cfg.WellTest = true;
                else if (a == "coop-grannyhit") cfg.GrannyHitTest = true;
                else if (a == "coop-extrastest") cfg.ExtrasTest = true;
                else if (a == "coop-bodytest") cfg.BodyTest = true;
                else if (a == "coop-keytest") cfg.KeyTest = true;
                else if (a == "coop-shotguntest") cfg.ShotgunTest = true;
                else if (a == "coop-keypick") { cfg.KeyTest = true; cfg.KeyPick = true; }
                else if (a == "coop-itemdump") cfg.ItemDump = true;
                else if (a == "coop-lure") cfg.Lure = true;
                else if (a == "coop-uidump") cfg.UiDump = true;
                else if (a == "coop-lobby-host") cfg.LobbyHost = true;
                else if (a == "coop-lobby-settings") cfg.LobbySettings = true;
                else if (a == "coop-lobby-focusip") cfg.LobbyFocusIp = true;
                else if (a == "coop-lobby-restore") cfg.LobbyRestore = true;
                else if (a == "coop-lobby-invite") cfg.LobbyInvite = true;
                else if (a == "coop-lighttest") cfg.LightTest = true;
                else if (a == "coop-walkside") cfg.WalkSide = true;
                else if (a == "coop-bedtest") { cfg.BedTest = true; cfg.HideTest = true; }
                else if (a == "coop-avatarcam") cfg.AvatarCam = true;
                else if (a == "coop-worldprobe") cfg.WorldProbe = true;
                else if (a == "coop-hidetest") cfg.HideTest = true;
                else if (a == "coop-worldtest") cfg.WorldTest = true;
                else if (a == "coop-droptest") cfg.DropTest = true;
                else if (a == "coop-tagtest") cfg.TagTest = true;
                else if (a == "coop-saunatest") cfg.SaunaTest = true;
                else if (a == "coop-earlypick") cfg.EarlyPick = true;
                else if (a == "coop-revivetest") cfg.ReviveTest = true;
                else if (a == "coop-escapetest") cfg.EscapeTest = true;
                else if (a == "coop-bodyview") cfg.BodyView = true;
                else if (a.StartsWith("coop-lobby-join=", StringComparison.OrdinalIgnoreCase))
                    cfg.LobbyJoin = a.Substring("coop-lobby-join=".Length);
                else if (a.StartsWith("coop-lobby-start=", StringComparison.OrdinalIgnoreCase) &&
                         float.TryParse(a.Substring("coop-lobby-start=".Length),
                                        System.Globalization.NumberStyles.Float,
                                        System.Globalization.CultureInfo.InvariantCulture, out var lsa))
                    cfg.LobbyStartAfter = lsa;
                else if (a.StartsWith("coop-catchtest-at=", StringComparison.OrdinalIgnoreCase) &&
                         float.TryParse(a.Substring("coop-catchtest-at=".Length),
                                        System.Globalization.NumberStyles.Float,
                                        System.Globalization.CultureInfo.InvariantCulture, out var cta))
                {
                    cfg.CatchTest = true;
                    cfg.CatchTestAt = cta;
                }
                else if (a.StartsWith("coop-grannies=", StringComparison.OrdinalIgnoreCase) && int.TryParse(a.Substring("coop-grannies=".Length), out var gn))
                    cfg.GrannyAmount = gn;
                else if (a.StartsWith("coop-join=", StringComparison.OrdinalIgnoreCase))
                {
                    cfg.Role = CoopRole.Join;
                    cfg.Address = a.Substring("coop-join=".Length);
                }
                else if (a.StartsWith("coop-name=", StringComparison.OrdinalIgnoreCase))
                    cfg.PlayerName = a.Substring("coop-name=".Length);
                else if (a.StartsWith("coop-port=", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(a.Substring("coop-port=".Length), out var p))
                    cfg.Port = p;
            }

            return cfg;
        }

        private static CoopRole ParseRole(string s)
        {
            if (string.Equals(s, "Host", StringComparison.OrdinalIgnoreCase)) return CoopRole.Host;
            if (string.Equals(s, "Join", StringComparison.OrdinalIgnoreCase)) return CoopRole.Join;
            return CoopRole.Off;
        }
    }
}
