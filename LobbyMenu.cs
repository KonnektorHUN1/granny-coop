using System;
using System.Linq;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.UI;

namespace GrannyCoop
{
    /// <summary>
    /// The co-op lobby on the game's own Play → Options page (v0.11.0).
    ///
    /// - "Invite Friends" makes this player the host of a friends-only Steam
    ///   lobby and opens the Steam invite overlay; traffic goes over Steam P2P.
    /// - The IP box hosts on UDP 47777 or joins an address (Radmin VPN, ZeroTier,
    ///   LAN, or two copies on one PC).
    /// - The players are listed under the page's "... Good luck." line.
    /// - The host's gameplay settings (theme, difficulty, light source, extra
    ///   locks, limping, intro) are mirrored onto the guest's own controls, which
    ///   are locked; the guest's Continue waits for the host's.
    /// - The host's Continue starts both games: the guest presses its own
    ///   Continue with the same settings, so the intro choice applies to both.
    /// The page's labels are images in the game, so this draws with IMGUI.
    /// </summary>
    internal sealed class LobbyMenu
    {
        public const int DefaultPort = 47777;
        private const byte KindSettings = 1;
        private const byte KindStart = 2;

        private readonly Func<CoopNet> _getNet;
        private readonly Action<CoopNet> _start;
        private readonly Action _stop;
        private readonly Action<string> _click;

        public bool UiDriven { get; private set; }   // the session came from this menu
        private bool _steamSession;
        private ulong _lobby;
        private ulong _createCall, _joinCall, _joiningLobby;
        private SteamLink _steamLink;
        private float _memberPoll;
        private string _status = "";
        private string _ipText = "";
        private bool _ipFocus;
        private Rect _ipRect;
        private bool _inputWarned;
        private bool _qaInputLogged;
        public string DefaultIp { set { if (string.IsNullOrEmpty(_ipText)) _ipText = value ?? ""; } }

        // page references, refreshed when the page object changes
        private GameObject _page;
        private Button _continue;
        private Dropdown _theme, _difficulty, _light;
        private Toggle _extraLocks, _limping, _intro;
        private IntPtr _listenerOn;
        private bool _lockedForGuest;

        private Settings _last;
        private float _sendAccum;
        private Settings? _pendingApply;
        private bool _pendingStart;
        private float _pendingStartAt;
        private float _navAccum;

        // QA
        public bool QaHost;
        public string QaJoin;
        public float QaStartAfter = -1f;
        public bool QaSettings;
        public bool QaFocusIp;
        public bool QaRestore;
        public bool QaInvite;
        private bool _qaRestored;
        private bool _qaInvited;
        private float _qaConnectedFor;
        private float _qaNav;
        private bool _qaDone, _qaSettingsDone, _qaStarted;

        public Action OnGuestStarting;   // the mod opens its scene-follow grace

        public LobbyMenu(Func<CoopNet> getNet, Action<CoopNet> start, Action stop, Action<string> click)
        {
            _getNet = getNet; _start = start; _stop = stop; _click = click;
        }

        private struct Settings
        {
            public int Theme, Difficulty, Light;
            public bool ExtraLocks, Limping, Intro;
            public bool Same(Settings o) => Theme == o.Theme && Difficulty == o.Difficulty && Light == o.Light &&
                                            ExtraLocks == o.ExtraLocks && Limping == o.Limping && Intro == o.Intro;
            public override string ToString() =>
                $"theme={Theme} diff={Difficulty} light={Light} locks={ExtraLocks} limping={Limping} intro={Intro}";
        }

        private CoopNet Net => _getNet();
        private bool Connected => Net != null && Net.Connected;
        private bool IsHost => Net != null && Net.Role == CoopRole.Host;
        private bool IsGuest => Net != null && Net.Role == CoopRole.Join;
        private string MyName
        {
            get { var n = SteamGlue.Available ? SteamGlue.MyName() : ""; return string.IsNullOrEmpty(n) ? "Player" : n; }
        }

        // ---- per frame --------------------------------------------------------

        public void Tick(string scene, float dt)
        {
            if (scene == "Menu") SteamGlue.Init();
            TickIpBox();

            TickSteam(dt);

            if (scene != "Menu") { _page = null; return; }
            FindPage();
            bool pageUp = PageUp();

            // A guest that is not on the Options page yet goes there.
            if (IsGuest && Connected && !pageUp)
            {
                _navAccum += dt;
                if (_navAccum > 1.5f) { _navAccum = 0f; _click("MenuButtonsHolder/PlayButton"); }
            }
            else _navAccum = 0f;

            // QA: a test host opens the Options page itself; a test guest joins
            // from wherever it is.
            if (!_qaDone && !string.IsNullOrEmpty(QaJoin)) { _qaDone = true; JoinIp(QaJoin); }
            if (QaHost && !pageUp)
            {
                _qaNav += dt;
                if (_qaNav > 4f) { _qaNav = 0f; _click("MenuButtonsHolder/PlayButton"); }
            }

            if (!pageUp) return;

            if (QaInvite && !_qaInvited && SteamGlue.Available) { _qaInvited = true; LoggerUtil.Log("COOP lobby QA: pressing Invite Friends"); InviteFriends(); }

            if (QaRestore && !_qaRestored)
            {
                _qaRestored = true;
                try
                {
                    _difficulty.value = 2; _light.value = 0; _theme.value = 0;
                    _extraLocks.isOn = false; _limping.isOn = false; _intro.isOn = false;
                    LoggerUtil.Log("COOP lobby QA: settings restored to " + Read());
                }
                catch (Exception e) { LoggerUtil.Log("COOP lobby QA restore FAILED: " + e.Message); }
            }

            HookContinue();
            LockForGuest(IsGuest && Connected);

            if (IsHost && Connected)
            {
                var s = Read();
                _sendAccum += dt;
                if (!s.Same(_last) || _sendAccum > 2f)
                {
                    if (!s.Same(_last)) LoggerUtil.Log("COOP lobby: host settings " + s);
                    _last = s;
                    _sendAccum = 0f;
                    Net.SendLobby(Body(KindSettings, s));
                }
            }

            if (IsGuest && _pendingApply.HasValue)
            {
                Apply(_pendingApply.Value);
                _pendingApply = null;
            }
            if (IsGuest && _pendingStart && Time.unscaledTime >= _pendingStartAt)
            {
                _pendingStart = false;
                LoggerUtil.Log("COOP lobby: host started the game, pressing Continue");
                OnGuestStarting?.Invoke();
                try { _continue.onClick.Invoke(); }
                catch (Exception e) { LoggerUtil.Log("COOP lobby: Continue FAILED: " + e.Message); }
            }

            TickQa(dt);
        }

        private void TickSteam(float dt)
        {
            if (!SteamGlue.Available) return;
            try
            {
                if (_createCall != 0 && SteamGlue.PollCreate(_createCall, out var ok, out var lobby))
                {
                    _createCall = 0;
                    if (ok)
                    {
                        _lobby = lobby;
                        SteamGlue.TagLobby(lobby, MyName);
                        LoggerUtil.Log("COOP lobby: Steam lobby " + lobby + " created");
                        _status = SteamGlue.Invite(lobby)
                            ? "Invite a friend from the Steam overlay"
                            : "Steam overlay is off - start Granny from Steam, or friends use Join Game on your profile";
                    }
                    else { _status = "Could not create a Steam lobby"; Leave(); }
                }

                if (SteamGlue.PendingJoinLobby != 0 && _joinCall == 0)
                {
                    var id = SteamGlue.PendingJoinLobby;
                    SteamGlue.PendingJoinLobby = 0;
                    if (id != _lobby)
                    {
                        Leave();
                        _joiningLobby = id;
                        _joinCall = SteamGlue.JoinLobbyCall(id);
                        _status = "Joining your friend's game...";
                        LoggerUtil.Log("COOP lobby: joining Steam lobby " + id);
                    }
                }
                if (_joinCall != 0 && SteamGlue.PollJoin(_joinCall, out var jok))
                {
                    _joinCall = 0;
                    if (!jok) { _status = "Could not join the lobby"; _joiningLobby = 0; return; }
                    _lobby = _joiningLobby;
                    _joiningLobby = 0;
                    ulong owner = SteamGlue.LobbyOwner(_lobby);
                    LoggerUtil.Log("COOP lobby: in Steam lobby " + _lobby + ", host " + SteamGlue.NameOf(owner));
                    _steamLink = new SteamLink(id2 => id2 == owner);
                    _steamLink.Accept(owner);
                    _steamSession = true;
                    UiDriven = true;
                    _start(new CoopNet(CoopRole.Join, MyName, _steamLink, owner));
                    _status = "Connecting to " + SteamGlue.NameOf(owner) + "...";
                }

                // Host: accept P2P sessions from whoever is in our lobby.
                if (_steamSession && IsHost && _lobby != 0)
                {
                    _memberPoll += dt;
                    if (_memberPoll > 1f)
                    {
                        _memberPoll = 0f;
                        ulong me = SteamGlue.MyId();
                        foreach (var m in SteamGlue.Members(_lobby)) if (m != me) _steamLink.Accept(m);
                    }
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP lobby: steam tick FAILED: " + e.GetType().Name + ": " + e.Message); }
        }

        // ---- the IP box --------------------------------------------------------
        //
        // GUI.TextField exists in the interop assembly but its body was stripped
        // from this IL2CPP build ("Method unstripping failed"), so the box is a
        // label with a click target, and typing is read from the legacy Input.

        private void TickIpBox()
        {
            if (QaFocusIp && !_ipFocus && _page != null) { _ipFocus = true; _ipRect = new Rect(0, 0, Screen.width, Screen.height); LoggerUtil.Log("COOP lobby QA: IP box focused"); }
            if (!_ipFocus) return;
            if (QaFocusIp && !_qaInputLogged) { _qaInputLogged = true; try { LoggerUtil.Log("COOP lobby QA: inputString ok ('" + Input.inputString + "')"); } catch (Exception e) { LoggerUtil.Log("COOP lobby QA: inputString FAILED " + e.Message); } }
            try
            {
                if (Input.GetMouseButtonDown(0))
                {
                    var m = Input.mousePosition;
                    var p = new Vector2(m.x, Screen.height - m.y);
                    if (!_ipRect.Contains(p)) { _ipFocus = false; return; }
                }
                if (Input.GetKeyDown(KeyCode.Escape)) { _ipFocus = false; return; }
                bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                if (ctrl && Input.GetKeyDown(KeyCode.V))
                {
                    var clip = (GUIUtility.systemCopyBuffer ?? "").Trim();
                    foreach (var ch in clip) if (Allowed(ch) && _ipText.Length < 64) _ipText += ch;
                    return;
                }
                foreach (var ch in Input.inputString)
                {
                    if (ch == '\b') { if (_ipText.Length > 0) _ipText = _ipText.Substring(0, _ipText.Length - 1); }
                    else if (ch == '\n' || ch == '\r') { _ipFocus = false; JoinIp(_ipText); return; }
                    else if (Allowed(ch) && _ipText.Length < 64) _ipText += ch;
                }
            }
            catch (Exception e)
            {
                if (!_inputWarned) LoggerUtil.Log("COOP lobby: keyboard input FAILED: " + e.GetType().Name + ": " + e.Message);
                _inputWarned = true;
                _ipFocus = false;
            }
        }

        private static bool Allowed(char c) =>
            char.IsLetterOrDigit(c) || c == '.' || c == ':' || c == '-' || c == '[' || c == ']';

        // ---- actions ----------------------------------------------------------

        public void InviteFriends()
        {
            if (!SteamGlue.Available) { _status = "Steam is not available"; return; }
            if (_steamSession && IsHost && _lobby != 0)
            {
                if (!SteamGlue.Invite(_lobby))
                    _status = "Steam overlay is off - start Granny from Steam, or friends use Join Game on your profile";
                return;
            }
            Leave();
            _steamLink = new SteamLink(id => _lobby != 0 && SteamGlue.IsMember(_lobby, id));
            _steamSession = true;
            UiDriven = true;
            _start(new CoopNet(CoopRole.Host, MyName, _steamLink, null));
            _createCall = SteamGlue.CreateLobbyCall();
            _status = "Creating a Steam lobby...";
            LoggerUtil.Log("COOP lobby: Invite Friends - creating a Steam lobby");
        }

        public void HostIp()
        {
            Leave();
            int port = DefaultPort;
            var net = new CoopNet(CoopRole.Host, MyName, "0.0.0.0", port);
            if (!net.Ok) { _status = "Cannot host: " + net.LastError; net.Dispose(); return; }
            UiDriven = true;
            _start(net);
            _status = "Hosting on UDP port " + port + " - give your friend your IP";
            LoggerUtil.Log("COOP lobby: hosting by IP on " + port);
        }

        public void JoinIp(string text)
        {
            Leave();
            string host = (text ?? "").Trim();
            int port = DefaultPort;
            int c = host.LastIndexOf(':');
            if (c > 0 && int.TryParse(host.Substring(c + 1), out var p)) { port = p; host = host.Substring(0, c); }
            if (host.Length == 0) { _status = "Type the host's IP address"; return; }
            var net = new CoopNet(CoopRole.Join, MyName, host, port);
            if (!net.Ok) { _status = "Cannot join: " + net.LastError; net.Dispose(); return; }
            UiDriven = true;
            _start(net);
            _status = "Connecting to " + host + ":" + port + "...";
            LoggerUtil.Log("COOP lobby: joining " + host + ":" + port + " by IP");
        }

        public void Leave()
        {
            if (_lobby != 0) { SteamGlue.Leave(_lobby); LoggerUtil.Log("COOP lobby: left Steam lobby " + _lobby); }
            _lobby = 0;
            _createCall = 0;
            _steamSession = false;
            _steamLink = null;
            _pendingApply = null;
            _pendingStart = false;
            if (UiDriven) _stop();
            UiDriven = false;
            _status = "";
            LockForGuest(false);
        }

        // ---- messages -----------------------------------------------------------

        public Action OnPeerInMenu;   // v0.16.0: the peer reached the main menu

        // ---- v0.16.2: the revive rule (host's choice, off by default) ----------
        private MelonLoader.MelonPreferences_Entry<bool> _revivePref;
        private bool _guestRevive;
        private float _rulesAt;
        public bool ForceReviveQa;

        /// <summary>v0.16.3: revive is in development - locked off for players
        /// (only the QA harness can still switch it on).</summary>
        public const bool ReviveLocked = true;

        private bool HostRevive
        {
            get
            {
                if (ForceReviveQa) return true;
                if (ReviveLocked) return false;
                try
                {
                    if (_revivePref == null)
                    {
                        var cat = MelonLoader.MelonPreferences.CreateCategory("GrannyCoop");
                        _revivePref = cat.CreateEntry("ReviveEnabled", false, "Revive",
                            "Co-op: the living player can revive a caught teammate (once per day)");
                    }
                    return _revivePref.Value;
                }
                catch { return false; }
            }
            set
            {
                try { var _ = HostRevive; if (_revivePref != null) { _revivePref.Value = value; MelonLoader.MelonPreferences.Save(); } } catch { }
            }
        }

        // ---- v0.20.0: how many Grannies (host's choice, 1 by default, kept) ----
        private MelonLoader.MelonPreferences_Entry<int> _grannyPref;
        private int _guestGrannies = 1;

        /// <summary>QA (--coop-grannies=N): overrides the saved amount.</summary>
        public int QaGrannies;

        private int HostGrannies
        {
            get
            {
                if (QaGrannies > 0) return Mathf.Clamp(QaGrannies, 1, GrannyCrowd.Max);
                try
                {
                    if (_grannyPref == null)
                    {
                        var cat = MelonLoader.MelonPreferences.CreateCategory("GrannyCoop");
                        _grannyPref = cat.CreateEntry("GrannyAmount", 1, "Granny amount",
                            "Co-op: how many Grannies are in the house (1-4)");
                    }
                    return Mathf.Clamp(_grannyPref.Value, 1, GrannyCrowd.Max);
                }
                catch { return 1; }
            }
            set
            {
                try { var _ = HostGrannies; if (_grannyPref != null) { _grannyPref.Value = Mathf.Clamp(value, 1, GrannyCrowd.Max); MelonLoader.MelonPreferences.Save(); } } catch { }
            }
        }

        /// <summary>How many Grannies in this session. The host decides.</summary>
        public int GrannyAmount => Net == null ? HostGrannies : (IsHost ? HostGrannies : _guestGrannies);

        /// <summary>Is revive on for this session? The host decides.</summary>
        public bool ReviveOn => Net == null ? HostRevive : (IsHost ? HostRevive : _guestRevive);

        /// <summary>Host: the rules, every 3 s in any scene (a guest may join mid-game).</summary>
        public void TickRules(float now)
        {
            if (!IsHost || !Connected || now < _rulesAt) return;
            _rulesAt = now + 3f;
            Net.SendLobby(new byte[] { 4, (byte)(HostRevive ? 1 : 0), (byte)HostGrannies });
        }

        public void OnMessage(MsgReader r)
        {
            byte kind = r.Byte();
            if (kind == 3) { OnPeerInMenu?.Invoke(); return; }
            if (kind == 4)
            {
                bool on = r.Byte() != 0;
                if (on != _guestRevive) LoggerUtil.Log("COOP lobby: host has revive " + (on ? "on" : "off"));
                _guestRevive = on;
                int g = Mathf.Clamp(r.Byte(), 1, GrannyCrowd.Max);
                if (g != _guestGrannies) LoggerUtil.Log("COOP lobby: host plays with " + g + " Granny" + (g == 1 ? "" : "s"));
                _guestGrannies = g;
                return;
            }
            var s = new Settings
            {
                Theme = r.Byte(), Difficulty = r.Byte(), Light = r.Byte(),
                ExtraLocks = r.Byte() != 0, Limping = r.Byte() != 0, Intro = r.Byte() != 0,
            };
            if (!IsGuest) return;
            if (kind == KindSettings)
            {
                if (!s.Same(_last)) LoggerUtil.Log("COOP lobby: host settings received " + s);
                _last = s;
                _pendingApply = s;
            }
            else if (kind == KindStart)
            {
                LoggerUtil.Log("COOP lobby: start received " + s);
                _last = s;
                _pendingApply = s;
                _pendingStart = true;
                _pendingStartAt = Time.unscaledTime + 0.1f;
            }
        }

        private static byte[] Body(byte kind, Settings s)
        {
            return new byte[] { kind, (byte)s.Theme, (byte)s.Difficulty, (byte)s.Light,
                                (byte)(s.ExtraLocks ? 1 : 0), (byte)(s.Limping ? 1 : 0), (byte)(s.Intro ? 1 : 0) };
        }

        public void OnConnectionChanged(bool connected)
        {
            if (connected)
            {
                _status = "";
                _last = default;
                _sendAccum = 99f;
            }
            else
            {
                if (IsGuest) _status = "Disconnected from the host";
                LockForGuest(false);
            }
        }

        // ---- the game's page ------------------------------------------------------

        private void FindPage()
        {
            if (_page != null) return;
            try
            {
                var root = GameObject.Find("OptionMenuParent");
                if (root == null) return;
                _page = root;
                _continue = null; _theme = _difficulty = _light = null; _extraLocks = _limping = _intro = null;
                foreach (var b in root.GetComponentsInChildren<Button>(true))
                    if (b.name == "ContinueButton") _continue = b;
                foreach (var d in root.GetComponentsInChildren<Dropdown>(true))
                {
                    if (d.name == "GameThemes") _theme = d;
                    else if (d.name == "DifficultyDropdown") _difficulty = d;
                    else if (d.name == "Lantern/FlashlightDropdown") _light = d;
                }
                foreach (var t in root.GetComponentsInChildren<Toggle>(true))
                {
                    if (t.name == "ToggleExtraLocks") _extraLocks = t;
                    else if (t.name == "ToggleLimping") _limping = t;
                    else if (t.name == "ToggleShowIntro") _intro = t;
                }
                LoggerUtil.Log("COOP lobby: options page found continue=" + (_continue != null) +
                               " theme=" + (_theme != null) + " diff=" + (_difficulty != null) + " light=" + (_light != null) +
                               " locks=" + (_extraLocks != null) + " limping=" + (_limping != null) + " intro=" + (_intro != null));
            }
            catch (Exception e) { LoggerUtil.Log("COOP lobby: page scan FAILED: " + e.Message); _page = null; }
        }

        private bool PageUp()
        {
            try
            {
                // ContinueButton is hidden for a guest, so use the page's dropdown.
                return _page != null && _difficulty != null && _difficulty.gameObject.activeInHierarchy;
            }
            catch { _page = null; return false; }
        }

        private void HookContinue()
        {
            if (_continue == null) return;
            var ptr = _continue.Pointer;
            if (_listenerOn == ptr) return;
            _listenerOn = ptr;
            try
            {
                _continue.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityEngine.Events.UnityAction>(
                    new Action(OnHostContinue)));
            }
            catch (Exception e) { LoggerUtil.Log("COOP lobby: Continue hook FAILED: " + e.Message); }
        }

        private void OnHostContinue()
        {
            if (!IsHost || !Connected) return;
            var s = Read();
            LoggerUtil.Log("COOP lobby: host pressed Continue, starting both games " + s);
            for (int i = 0; i < 3; i++) Net.SendLobby(Body(KindStart, s));
        }

        private Settings Read()
        {
            var s = new Settings();
            try
            {
                if (_theme != null) s.Theme = _theme.value;
                if (_difficulty != null) s.Difficulty = _difficulty.value;
                if (_light != null) s.Light = _light.value;
                if (_extraLocks != null) s.ExtraLocks = _extraLocks.isOn;
                if (_limping != null) s.Limping = _limping.isOn;
                if (_intro != null) s.Intro = _intro.isOn;
            }
            catch { }
            return s;
        }

        /// <summary>Set the guest's own controls; the game's listeners store the
        /// values the way they would for a click.</summary>
        private void Apply(Settings s)
        {
            try
            {
                if (_theme != null && _theme.value != s.Theme) _theme.value = s.Theme;
                if (_difficulty != null && _difficulty.value != s.Difficulty) _difficulty.value = s.Difficulty;
                if (_light != null && _light.value != s.Light) _light.value = s.Light;
                if (_extraLocks != null && _extraLocks.isOn != s.ExtraLocks) _extraLocks.isOn = s.ExtraLocks;
                if (_limping != null && _limping.isOn != s.Limping) _limping.isOn = s.Limping;
                if (_intro != null && _intro.isOn != s.Intro) _intro.isOn = s.Intro;
            }
            catch (Exception e) { LoggerUtil.Log("COOP lobby: apply FAILED: " + e.Message); }
        }

        private void LockForGuest(bool locked)
        {
            if (_page == null || locked == _lockedForGuest) return;
            _lockedForGuest = locked;
            try
            {
                foreach (var sel in new Selectable[] { _theme, _difficulty, _light, _extraLocks, _limping, _intro })
                    if (sel != null) sel.interactable = !locked;
                if (_continue != null) _continue.gameObject.SetActive(!locked);
                LoggerUtil.Log("COOP lobby: guest controls " + (locked ? "locked" : "unlocked"));
            }
            catch (Exception e) { LoggerUtil.Log("COOP lobby: lock FAILED: " + e.Message); }
        }

        public string Status()
        {
            return "lobby=" + (UiDriven ? (_steamSession ? "steam" : "ip") : "-") +
                   " page=" + (PageUp() ? 1 : 0) + " set=" + _last;
        }

        // ---- QA ----------------------------------------------------------------

        private void TickQa(float dt)
        {
            if (!_qaDone)
            {
                if (QaHost) { _qaDone = true; HostIp(); }
                else if (!string.IsNullOrEmpty(QaJoin)) { _qaDone = true; JoinIp(QaJoin); }
            }
            if (!Connected) { _qaConnectedFor = 0f; return; }
            _qaConnectedFor += dt;
            if (IsHost && QaSettings && !_qaSettingsDone && _qaConnectedFor > 3f)
            {
                _qaSettingsDone = true;
                try
                {
                    if (_difficulty != null) _difficulty.value = (_difficulty.value + 1) % Math.Max(1, _difficulty.options.Count);
                    if (_extraLocks != null) _extraLocks.isOn = !_extraLocks.isOn;
                    if (_light != null) _light.value = (_light.value + 1) % Math.Max(1, _light.options.Count);
                    if (_intro != null) _intro.isOn = true;
                    LoggerUtil.Log("COOP lobby QA: host changed settings to " + Read());
                }
                catch (Exception e) { LoggerUtil.Log("COOP lobby QA settings FAILED: " + e.Message); }
            }
            if (IsHost && QaStartAfter >= 0f && !_qaStarted && _qaConnectedFor > QaStartAfter)
            {
                _qaStarted = true;
                LoggerUtil.Log("COOP lobby QA: host presses Continue");
                try { _continue.onClick.Invoke(); } catch (Exception e) { LoggerUtil.Log("COOP lobby QA continue FAILED: " + e.Message); }
            }
        }

        // ---- drawing --------------------------------------------------------------

        private GUIStyle _text, _button, _field, _small, _plain;

        private static GUIStyle Make(int size, FontStyle style, Color color, TextAnchor anchor)
        {
            var g = new GUIStyle();
            g.fontSize = size;
            g.fontStyle = style;
            g.alignment = anchor;
            g.wordWrap = false;
            g.normal.textColor = color;
            return g;
        }

        private void Styles()
        {
            int size = Mathf.Max(12, Mathf.RoundToInt(Screen.height * 0.030f));
            if (_text != null && _text.fontSize == size) return;
            _text = Make(size, FontStyle.Italic, Color.white, TextAnchor.MiddleLeft);
            _small = Make(Mathf.RoundToInt(size * 0.75f), FontStyle.Italic, new Color(0.85f, 0.85f, 0.85f), TextAnchor.MiddleLeft);
            _button = Make(size, FontStyle.Bold, Color.white, TextAnchor.MiddleLeft);
            _button.hover.textColor = new Color(1f, 0.72f, 0.25f);
            _button.active.textColor = new Color(1f, 0.55f, 0.1f);
            // The built-in text field skin, only resized (this build keeps no
            // GUIStyle copy constructor; the game draws nothing with IMGUI).
            _plain = new GUIStyle();
            _field = GUI.skin.textField;
            _field.fontSize = Mathf.RoundToInt(size * 0.8f);
            _field.alignment = TextAnchor.MiddleLeft;
        }

        public void Draw(string scene)
        {
            if (scene != "Menu" || !PageUp()) return;
            try
            {
                Styles();
                float W = Screen.width, H = Screen.height;
                float x = W * 0.624f, line = H * 0.042f;
                float y = H * 0.585f;   // just under the tip's "... Good luck."

                var net = Net;
                string me = MyName;
                if (net != null)
                {
                    // v0.18.0: host and up to two guests, in player order.
                    string host = IsHost ? me : (Connected ? net.NameOf(CoopNet.HostId) : "waiting...");
                    GUI.Label(new Rect(x, y, W * 0.3f, line), "Host: " + host, _text); y += line;
                    int shown = 0;
                    for (byte id = 1; id < Protocol.MaxPlayers; id++)
                    {
                        string g = null;
                        if (!IsHost && id == net.LocalId) g = me;
                        else if (Connected && net.Others.Contains(id)) g = net.NameOf(id);
                        if (g == null) continue;
                        GUI.Label(new Rect(x, y, W * 0.3f, line), "Guest: " + g, _text); y += line;
                        shown++;
                    }
                    if (shown < Protocol.MaxPlayers - 1 && IsHost)
                    {
                        int room = Protocol.MaxPlayers - 1 - shown;
                        GUI.Label(new Rect(x, y, W * 0.3f, line), "Guest: " + (shown == 0 ? "waiting..." : "(room for " + room + " more)"), _text); y += line;
                    }
                    y += line * 0.3f;
                }
                else y += line * 0.3f;

                // v0.16.2: revive toggle (host), under the game's Show intro box;
                // the guest sees the host's choice.
                {
                    var rr = new Rect(W * 0.835f, H * 0.785f, W * 0.16f, line);
                    // Locked off while it is being finished: not a button.
                    GUI.Label(rr, "REVIVE: OFF", _button);
                    GUI.Label(new Rect(W * 0.835f, H * 0.785f + line * 0.85f, W * 0.16f, line), "In Development", _small);
                    // v0.20.0: Granny amount (host clicks through 1-4, guests see it).
                    // Left, under the Music / Volume / Light sources row: down here
                    // it sat on the game's Continue button (owner report).
                    var mr = new Rect(W * 0.06f, H * 0.47f, W * 0.2f, line);
                    string mt = "GRANNIES: " + GrannyAmount;
                    if (IsHost || net == null)
                    {
                        if (GUI.Button(mr, mt, _button))
                        {
                            HostGrannies = HostGrannies % GrannyCrowd.Max + 1;
                            LoggerUtil.Log("COOP lobby: Granny amount " + HostGrannies);
                        }
                    }
                    else GUI.Label(mr, mt, _button);
                }

                bool canInvite = net == null || (_steamSession && IsHost);
                if (canInvite && SteamGlue.Available)
                {
                    if (GUI.Button(new Rect(x, y, W * 0.18f, line), "INVITE FRIENDS", _button)) InviteFriends();
                    y += line * 1.1f;
                }

                if (net == null)
                {
                    GUI.Label(new Rect(x, y, W * 0.04f, line), "IP:", _small);
                    _ipRect = new Rect(x + W * 0.03f, y + line * 0.1f, W * 0.13f, line * 0.8f);
                    bool blink = _ipFocus && ((int)(Time.unscaledTime * 2f) % 2 == 0);
                    string shown = _ipText.Length == 0 && !_ipFocus ? "click, type the IP" : _ipText + (blink ? "|" : "");
                    GUI.Label(_ipRect, shown, _field);
                    if (GUI.Button(_ipRect, "", _plain)) _ipFocus = true;
                    if (GUI.Button(new Rect(x + W * 0.17f, y, W * 0.06f, line), "JOIN", _button)) { _ipFocus = false; JoinIp(_ipText); }
                    y += line;
                    if (GUI.Button(new Rect(x + W * 0.03f, y, W * 0.2f, line), "HOST BY IP", _button)) HostIp();
                    y += line;
                }
                else
                {
                    if (GUI.Button(new Rect(x, y, W * 0.12f, line), Connected ? "LEAVE" : "CANCEL", _button)) Leave();
                    y += line;
                }

                if (!string.IsNullOrEmpty(_status))
                    GUI.Label(new Rect(x, y, W * 0.34f, line), _status, _small);

                if (IsGuest && Connected)
                    GUI.Label(new Rect(W * 0.78f, H * 0.855f, W * 0.2f, line), "Waiting for the host...", _text);
            }
            catch (Exception e)
            {
                if (!_drawFailed) LoggerUtil.Log("COOP lobby: draw FAILED: " + e.GetType().Name + ": " + e.Message);
                _drawFailed = true;
            }
        }
        private bool _drawFailed;
    }
}
