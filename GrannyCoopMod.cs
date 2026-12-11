using System;
using System.Collections.Generic;
using System.Linq;
using MelonLoader;
using UnityEngine;
using UnityEngine.SceneManagement;

[assembly: MelonInfo(typeof(GrannyCoop.GrannyCoopMod), "Granny Co-op", "0.20.0", "coop-anything")]
[assembly: MelonGame("DVloper", "Granny")]

namespace GrannyCoop
{
    public sealed class GrannyCoopMod : MelonMod
    {
        private CoopConfig _cfg;
        private CoopNet _net;
        // v0.18.0: one avatar per other player, by player id (host 0, guests 1-2).
        private readonly SortedDictionary<byte, RemoteAvatar> _avatars = new SortedDictionary<byte, RemoteAvatar>();
        private readonly HashSet<byte> _arbDead = new HashSet<byte>();
        private byte _reviveTarget = 255;

        private RemoteAvatar AvatarFor(byte id)
        {
            if (!_avatars.TryGetValue(id, out var a)) { a = new RemoteAvatar(id); _avatars[id] = a; }
            return a;
        }
        private IReadOnlyList<byte> Others => _net != null ? _net.Others : (IReadOnlyList<byte>)Array.Empty<byte>();
        private bool AllOthersDead() => _catch.AllCaught(Others);
        private RemoteAvatar Spectated => _avatars.TryGetValue(_catch.SpectateId, out var a) ? a : null;
        private RemoteAvatar FirstOther => _avatars.Values.FirstOrDefault();
        private string NameOf(byte id) => _net != null && id != 255 ? _net.NameOf(id) : "teammate";
        private void DestroyAvatars() { foreach (var a in _avatars.Values) a.Destroy(); }
        private readonly RemoteGranny _granny = new RemoteGranny();
        private readonly GrannyArbiter _arb = new GrannyArbiter();
        private readonly SpectatorLabel _label = new SpectatorLabel();
        private readonly UiProbe _uiProbe = new UiProbe();
        private readonly LightSourceSync _lightSrc = new LightSourceSync();
        private readonly WorldProbe2 _wprobe = new WorldProbe2();
        private readonly WorldSync _world = new WorldSync();
        private readonly HideSync _hide = new HideSync();
        private readonly DropSync _drops = new DropSync();
        private readonly WellSync _well = new WellSync();   // v0.17.1
        private bool _hideQaOn, _hideQaOff, _wqClip, _wqShove, _dqDrop, _dqPick, _tqDone, _sqLock, _sqOpen, _sqReport, _epDone;
        private string _saunaBaseTag;
        private LobbyMenu _lobby;
        private float _followGraceUntil;
        private float _catchRefreshAccum;
        // v0.16.0 revive / escape / view model
        private Vector3 _deathPos;
        private bool _deathKnown, _peerWasDead;
        private float _reviveHold, _reviveSentAt = -99f;
        private bool _nearBody, _markerVisible, _reviveUsed;
        private Vector3 _markerScreen;
        private string _vmItem;
        private bool _vmOn;
        private readonly SpectatorLabel _endLabel = new SpectatorLabel();
        private string _prevScene;
        private GUIStyle _guiBig, _guiSmall;
        private bool _lightQaDone, _ghDone;

        // v0.20.0: one arbiter per Granny copy (host).
        private readonly List<GrannyArbiter> _extraArbs = new List<GrannyArbiter>();

        /// <summary>Host: whom Granny copy i chases (255 nobody).</summary>
        private byte ExtraChased(int i)
        {
            if (i < 0 || i >= GrannyCrowd.Extras.Count || i >= _extraArbs.Count) return GrannySync.NobodyChased;
            var ex = GrannyCrowd.Extras[i];
            try
            {
                if (ex == null || !(ex.huntPlayer || ex.seePlayer || ex.grannyIsFollow)) return GrannySync.NobodyChased;
                return _extraArbs[i].FocusGuest ? _extraArbs[i].FocusId : (_catch.LocalCaught ? GrannySync.NobodyChased : CoopNet.HostId);
            }
            catch { return GrannySync.NobodyChased; }
        }

        /// <summary>Host: the arbiter of the Granny nearest to a point (who finishes a caught guest).</summary>
        private GrannyArbiter NearestArbiter(Vector3 at)
        {
            GrannyArbiter best = _arb; float bd = float.MaxValue;
            try { if (_granny.Native != null) bd = (_granny.Native.transform.position - at).sqrMagnitude; } catch { }
            for (int i = 0; i < GrannyCrowd.Extras.Count && i < _extraArbs.Count; i++)
            {
                try
                {
                    var ex = GrannyCrowd.Extras[i];
                    if (ex == null) continue;
                    float d = (ex.transform.position - at).sqrMagnitude;
                    if (d < bd) { bd = d; best = _extraArbs[i]; }
                }
                catch { }
            }
            return best;
        }

        // v0.19.2: the day everyone is on. A guest that dropped out while the
        // others' day ended came back a day behind (owner session): the host says
        // its day every 3 s, and a guest that is behind ends its day to catch up.
        private int _hostDay = -1;
        private float _hostDayAt = -99f, _daySendAt, _dayBehindSince = -1f, _dayFixAt;

        private void TickDaySync()
        {
            if (_net == null || !_net.Connected || !_world.Ready) return;
            float now = UnityEngine.Time.unscaledTime;
            int mine = (int)ReviveState.Day();
            if (_cfg.Role == CoopRole.Host)
            {
                if (now < _daySendAt || mine < 0) return;
                _daySendAt = now + 3f;
                _net.SendWorld(new byte[] { WorldSync.KDay, (byte)mine, (byte)(mine >> 8) });
                return;
            }
            bool behind = _hostDay >= 0 && mine >= 0 && mine < _hostDay && now - _hostDayAt < 10f &&
                          !_catch.LocalCaught && !DeathHold.Held && EscapeSync.Escaping == 0;
            if (!behind) { _dayBehindSince = -1f; return; }
            if (_dayBehindSince < 0f) { _dayBehindSince = now; LoggerUtil.Log("COOP day: we are on day " + mine + ", the host on day " + _hostDay); }
            // Give a day change in flight a moment, then end ours; once per 30 s.
            if (now - _dayBehindSince > 4f && now > _dayFixAt)
            {
                _dayFixAt = now + 30f;
                DeathHold.ForceEndDay("day " + mine + " -> host's day " + _hostDay);
            }
        }
        private int _btStep;
        private bool _grannyFreed;
        private float _sceneClock;
        private float _lureAccum;
        private int _lures;
        private readonly DoorSync _doors = new DoorSync();
        private readonly ItemSync _items = new ItemSync();
        private readonly WorldProbe _probe = new WorldProbe();
        private readonly CatchSync _catch = new CatchSync();

        private string _scene = "";
        private float _sendAccum;

        // Guest scene follow: the host is authoritative for which scene we are
        // in. One load in flight at a time; the load itself is what clears the
        // request, so a scene that never arrives is retried a few times and
        // then dropped instead of pinning the guest in a load loop.
        private string _pendingScene;
        private float _pendingSceneAt;
        private int _pendingSceneTries;
        private int _sceneFollows;
        private float _grannyAccum;
        private float _grannyBindAccum;
        private int _statusBucket = -1;
        private int _stateSent;
        private int _stateRecv;
        private int _grannySent;
        private int _grannyRecv;
        private Transform _camT;
        private CharacterController _cc;
        private UnityStandardAssets.Characters.FirstPerson.FirstPersonController_Egen _fpc;
        private bool _sawPlayerActive;

        // v0.7.0: the peer needs the feet, not the controller transform, and a
        // crouch bit, so its avatar can stand as tall as a person and shrink
        // when the player does. The game's own crouch bool is on the
        // first-person controller; the controller height is the fallback.
        private float _standHeight;
        private int _sizeProbes;
        private float _sizeProbeAt;
        private bool _crouchKnown;
        private bool _crouch;

        // v0.7.0 pause policy: while connected, the pause/settings menu must not
        // stop the world (the host's Granny is the copy both players see). The
        // game sets Time.timeScale = 0; put it back. Logged on each edge.
        private bool _pauseForced;
        private float _pauseLogAt;
        private int _pauseForces;

        // QA only: the Player root goes inactive for stretches during a run
        // (observed in the v0.4.1 sanity run), and both sync ticks stop while
        // it does. Log each edge so the log shows whether the game or the mod
        // paused, and when a missed change gets picked up again.
        private bool _playerActive;
        private bool _playerActiveKnown;

        // QA-only: walk the local character so the other instance has something
        // to interpolate (there is no input injection in a headless test run).
        private float _testMoveClock;
        private bool _testMoveLogged;

        // QA-only: teleport the local player onto Granny so a catch happens
        // without a human driving her.
        private float _catchTestAccum;

        // QA-only: reproduce the settings menu's pause without a human, see
        // PauseTestTick.
        private float _pauseTestStart;
        private int _pauseTestPhase;
        private bool _pauseTestRepeated;

        // Auto play (test harness only)
        private int _menuFrames = -1;
        private int _afterClick;
        private bool _autoContinued;
        private int _playTries;

        public override void OnInitializeMelon()
        {
            _cfg = CoopConfig.Load();
            DeathHold.Install();
            EscapeSync.Install();
            GrannySync.Install();
            GrannySync.Granny = () => _granny.Native;
            WorldExtras.Install();
            WorldExtras.Granny = () => _granny.Native;
            WorldExtras.LocalPlayer = () => FindRoot("Player");
            WorldExtras.IsIndexed = go => _world.IsIndexed(go);
            WorldExtras.LocalPlayerCollider = () =>
            {
                var pl = FindRoot("Player");
                if (pl == null) return null;
                try
                {
                    // The triggers ask for the "Player" tag: the collider that carries it.
                    foreach (var c in pl.GetComponentsInChildren<Collider>(true))
                        if (c != null && c.enabled && c.gameObject.CompareTag("Player")) return c;
                }
                catch { }
                return BodyOf(pl);
            };
            PlayerEvents.Install();
            RemoteAvatar.LocalColliders = () =>
            {
                var pl = FindRoot("Player");
                try { return pl != null ? pl.GetComponentsInChildren<Collider>(true) : null; } catch { return null; }
            };
            DeathHold.PeerDead = () => AllOthersDead();
            DeathHold.BeforeRelease = () => _arb.RestoreHostTags();
            _doors.DoorTest = _cfg.DoorTest;
            _items.ItemTest = _cfg.ItemTest;
            _items.PlaceTest = _cfg.PlaceTest;
            _items.ItemProbe = _cfg.ItemProbe;
            _probe.DropVis = _cfg.DropVis;
            LoggerUtil.Log($"COOP initialised v0.20.0 role={_cfg.Role} name='{_cfg.PlayerName}' " +
                           $"addr={_cfg.Address}:{_cfg.Port} autoplay={_cfg.AutoPlay} probe={_cfg.Probe} " +
                           $"doortest={_cfg.DoorTest} itemtest={_cfg.ItemTest} placetest={_cfg.PlaceTest} iprobe={_cfg.ItemProbe} " +
                           $"dropvis={_cfg.DropVis} " +
                           $"spectate={_cfg.Spectate} catchtest={_cfg.CatchTest}");

            // v0.11.0: sessions are made in the game's Options page (Invite
            // Friends / IP); command-line roles still work for the test harness.
            _lobby = new LobbyMenu(() => _net, StartSession, EndSession, ClickByPathPart)
            {
                QaHost = _cfg.LobbyHost,
                QaGrannies = _cfg.GrannyAmount,
                QaJoin = _cfg.LobbyJoin,
                QaStartAfter = _cfg.LobbyStartAfter,
                QaSettings = _cfg.LobbySettings,
                QaFocusIp = _cfg.LobbyFocusIp,
                QaRestore = _cfg.LobbyRestore,
                QaInvite = _cfg.LobbyInvite,
                OnGuestStarting = () => _followGraceUntil = UnityEngine.Time.unscaledTime + 25f,
                ForceReviveQa = _cfg.ReviveTest,
            };
            _lobby.DefaultIp = _cfg.Address == "127.0.0.1" ? "" : _cfg.Address;
            _lobby.OnPeerInMenu = () =>
            {
                // The teammate escaped and is home; whoever was left behind follows.
                if (_scene != "Menu" && !_menuLoading && (EscapeSync.PeerEscaped || EscapeSync.Escaping != 0 || _scene == "EndScene"))
                {
                    _menuLoading = true;
                    LoggerUtil.Log("COOP escape: teammate is in the menu, going there too");
                    try { SceneManager.LoadScene("Menu"); } catch (Exception e) { LoggerUtil.Log("COOP escape: menu load FAILED: " + e.Message); }
                }
            };
            _items.AvatarOf = AvatarFor;
            _catch.HiddenView = id => _hide.RemoteView(id);
            _items.Avatars = () => _avatars.Values;
            EscapeSync.Mates = () =>
            {
                var list = new List<EscapeSync.Mate>();
                foreach (var id in Others)
                {
                    _avatars.TryGetValue(id, out var av);
                    list.Add(new EscapeSync.Mate
                    {
                        Name = NameOf(id),
                        Dead = _catch.RemoteCaught(id),
                        Known = av != null && av.HasTarget,
                        Pos = av != null ? av.Target : Vector3.zero,
                    });
                }
                return list;
            };
            _world.IsDoorObject = _doors.IsDoorObject;
            _world.DoorsReady = () => _doors.Prepared && _hide.Bound;
            // v0.14.0: items are the house's own objects again (a pickup
            // destroys them on both ends); drops go through DropSync.
            _world.IsExcluded = go => _hide.IsHideObject(go);
            _items.WorldManaged = false;
            _drops.IsHouseObject = go => _world.IsIndexed(go) || WorldExtras.IsShared(go);
            _drops.Template = (t, n) => _world.Template(t, n);
            _world.OnDrop = (k, r) => _drops.OnMessage(k, r);
            _well.QaTest = _cfg.WellTest;
            _world.OnWell = (k, r) => _well.OnMessage(k, r, _cfg.Role, _net.SendWorld);
            _world.OnHide = (from, spot) => _hide.OnMessage(from, spot);
            _world.OnRevive = (from, target) => { if (_net != null && target == _net.LocalId) Revive(); };
            _world.OnEscape = (from, kind) => EscapeSync.OnMessage(kind, NameOf(from), FindRoot("Player"));
            _world.OnGrannyHit = (from, kind, idx) => GrannySync.OnHit(from, kind, idx);
            _world.OnDay = (from, day) => { if (from == CoopNet.HostId) { _hostDay = day; _hostDayAt = UnityEngine.Time.unscaledTime; } };
            _world.OnWindow = (from, dir) =>
            {
                if (_net == null || !_net.Others.Contains(from)) return;
                if (PlayerEvents.WindowPath(dir, out var a, out var b)) AvatarFor(from).Climb(a, b);
            };
            EscapeSync.LocalPos = () => { var pl = FindRoot("Player"); return pl != null && pl.activeSelf ? (Vector3?)pl.transform.position : null; };

            if (_cfg.Role == CoopRole.Off)
            {
                LoggerUtil.Log("COOP idle: host or join from the game's Options page (Play)");
                return;
            }

            StartSession(new CoopNet(_cfg.Role, _cfg.PlayerName, _cfg.Address, _cfg.Port));
        }

        public override void OnUpdate()
        {
            // Shared death (v0.10.0): set before CatchSync ticks, it reads these.
            {
                bool conn = _net != null && _net.Connected;
                if (_scene == "Scene") _sceneClock += UnityEngine.Time.unscaledDeltaTime;
                DeathHold.Enabled = conn && _scene == "Scene";
                DeathHold.LocalDead = _catch.LocalCaught;
                DeathHold.Tick(conn, AllOthersDead());
                _catch.DayHeld = DeathHold.Held;
                _catch.HeldFor = DeathHold.HeldFor;
                if (_catch.Spectating && _catch.LocalCaught && conn)
                {
                    // v0.18.0: with two living teammates, a click switches between them.
                    int living = 0;
                    foreach (var id in Others) if (!_catch.RemoteCaught(id)) living++;
                    _label.ShowText("Spectating: " + NameOf(_catch.SpectateId) + (living > 1 ? "  (click: next)" : ""));
                }
                else _label.Hide();
                if (_net != null) _items.LocalId = _net.LocalId;
                GrannySync.Connected = conn && _scene == "Scene";
                GrannySync.IsGuest = _cfg.Role == CoopRole.Join;
                GrannySync.Send = _net != null ? (Func<byte[], bool>)_net.SendWorld : (_ => false);
                WorldExtras.Connected = GrannySync.Connected;
                WorldExtras.IsHost = _cfg.Role == CoopRole.Host;
                WorldExtras.InScene = _scene == "Scene" && _world.Ready;
                WorldExtras.Send = GrannySync.Send;
                PlayerEvents.Send = GrannySync.Send;
                PlayerEvents.Connected = GrannySync.Connected;
            }
            foreach (var a in _avatars.Values) a.Tick(UnityEngine.Time.unscaledDeltaTime, _scene == "Scene");
            _lobby?.Tick(_scene, UnityEngine.Time.unscaledDeltaTime);

            NotePlayerActive();

            if (_net != null)
            {
                _net.Tick();
                KeepWorldRunning();
                KeepMenuCursorFree();
                SendLocalState();
                SyncGranny(UnityEngine.Time.unscaledDeltaTime);
                _catch.Tick(UnityEngine.Time.unscaledDeltaTime, FindRoot("Player"), _avatars,
                    _scene == "Scene", _cfg.Spectate, _net.Connected,
                    (alive, cause) => _net.SendCatch(alive, cause));
                // v0.18.0: a dead player clicks to watch the other living teammate.
                if (_catch.Spectating && _catch.LocalCaught)
                {
                    bool next = false;
                    try { next = Input.GetMouseButtonDown(0) || Input.GetKeyDown(KeyCode.Space); } catch { }
                    if (next) _catch.NextTarget(_avatars);
                }
            }

            if (_net != null && _cfg.CatchTest) CatchTestTick(UnityEngine.Time.unscaledDeltaTime);
            if (_net != null && _cfg.Lure) LureTick(UnityEngine.Time.unscaledDeltaTime);
            if (_net != null && _cfg.LightTest && _scene == "Scene" && !_lightQaDone && _sceneClock > 20f && _net.Connected)
            {
                _lightQaDone = true;
                _lightSrc.QaTake();
                // Stand 2.5 m in front of the spawn view (yaw 270), facing it.
                var player = _cfg.Role == CoopRole.Host ? FindRoot("Player") : null;
                var cc = player != null ? BodyOf(player) : null;
                if (cc != null)
                {
                    bool en = cc.enabled; cc.enabled = false;
                    cc.transform.position = cc.transform.position + new Vector3(-2.5f, 0.05f, 0f);
                    player.transform.rotation = Quaternion.Euler(0f, 90f, 0f);
                    cc.enabled = en;
                    LoggerUtil.Log("COOP light QA: moved to " + cc.transform.position);
                }
            }
            if (_net != null && _cfg.PauseTest) PauseTestTick();
            if (_net != null && _cfg.BodyTest && _scene == "Scene" && _net.Connected)
            {
                if (_btStep == 0 && _sceneClock > 45f) { _btStep = 1; LoggerUtil.Log("COOP body QA: falling"); PlayerEvents.DownUntil = UnityEngine.Time.unscaledTime + PlayerEvents.DownSec; }
                if (_btStep == 1 && _sceneClock > 60f) { _btStep = 2; LoggerUtil.Log("COOP body QA: window"); _net.SendWorld(new byte[] { PlayerEvents.KWindow, PlayerEvents.Out }); }
            }
            if (_net != null && _cfg.GrannyHitTest && !_ghDone && _scene == "Scene" && _sceneClock > 100f && _granny.HasGranny)
            {
                _ghDone = true;
                LoggerUtil.Log("COOP granny QA: shooting Granny here");
                try { _granny.Native.grannyHitByGun(); } catch (Exception e) { LoggerUtil.Log("COOP granny QA FAILED: " + e.Message); }
            }
            if (_net != null && _cfg.AvatarCam && _scene == "Scene") FirstOther?.QaCamTick();
            if (_net != null && _cfg.WalkSide && _lightQaDone && _cfg.Role == CoopRole.Host && _scene == "Scene") WalkSideTick(UnityEngine.Time.unscaledDeltaTime);

            if (_net != null && _scene == "Scene")
            {
                _lightSrc.Tick(UnityEngine.Time.unscaledDeltaTime, _avatars.Values);
                var player = FindRoot("Player");
                _doors.Tick(UnityEngine.Time.unscaledDeltaTime, player, _cfg.Role, _net.SendDoor);
                _world.Tick(UnityEngine.Time.unscaledDeltaTime, player, _cfg.Role, _net.Connected, _net.SendWorld);
                _hide.Tick(UnityEngine.Time.unscaledDeltaTime, true, _net.Connected, _net.SendWorld);
                if (_cfg.BodyView && _cfg.Role == CoopRole.Host && _catch.AnyRemoteCaught && _deathKnown && !_bvDone && DeathHoldPeerFor() > 12f &&
                    _granny.HasGranny && Vector3.Distance(_granny.Position, _deathPos) > 15f)
                {
                    _bvDone = true;
                    var pl = FindRoot("Player"); var cc = pl != null ? BodyOf(pl) : null;
                    if (cc != null)
                    {
                        var from = _deathPos + new Vector3(3f, 0.3f, 0f);
                        bool en = cc.enabled; cc.enabled = false; cc.transform.position = from; cc.enabled = en;
                        pl.transform.rotation = Quaternion.LookRotation(new Vector3(-1f, 0f, 0f));
                        LoggerUtil.Log("COOP body QA: host 3 m from the body, looking at it");
                    }
                }
                if (_cfg.ReviveTest && _cfg.Role == CoopRole.Host && _catch.AnyRemoteCaught && _deathKnown && DeathHoldPeerFor() > 12f && !_rtMoved &&
                    _granny.HasGranny && Vector3.Distance(_granny.Position, _deathPos) > 10f)
                {
                    // QA: walk over to the body (the revive itself is the normal path).
                    _rtMoved = true;
                    var pl = FindRoot("Player"); var cc = pl != null ? BodyOf(pl) : null;
                    if (cc != null) { bool en = cc.enabled; cc.enabled = false; cc.transform.position = _deathPos + new Vector3(1f, 0.1f, 0f); cc.enabled = en; LoggerUtil.Log("COOP revive QA: host went to the body"); }
                }
                _drops.Tick(UnityEngine.Time.unscaledDeltaTime, _world.Ready && _net.Connected,
                            (byte)(_net.LocalId + 1), _net.SendWorld);
                if (_world.Ready && _net.Connected)
                    _drops.TickList(UnityEngine.Time.unscaledTime, (byte)(_net.LocalId + 1), _net.SendWorld);
                TickReviveAndEscape(UnityEngine.Time.unscaledDeltaTime);
                if (_camCountAt > 0f && UnityEngine.Time.unscaledTime > _camCountAt)
                {
                    _camCountAt = -1f;
                    var sb = new System.Text.StringBuilder();
                    foreach (var c in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                        if (c.enabled) sb.Append(' ').Append(c.name).Append("(depth ").Append(c.depth).Append(')');
                    LoggerUtil.Log("COOP revive check: cameras rendering:" + sb + " | revive " + (_lobby != null && _lobby.ReviveOn ? "on" : "off"));
                }
                if (_camCheckAt > 0f && UnityEngine.Time.unscaledTime > _camCheckAt)
                {
                    _camCheckAt = -1f;
                    var pl2 = FindRoot("Player");
                    var ct = pl2 != null ? pl2.transform.Find("CameraShakeAnim/CameraPivot/Main Camera") : null;
                    if (ct != null) LoggerUtil.Log($"COOP revive check: after moving 2 m the camera moved {Vector3.Distance(_camCheckFrom, ct.position):F2} m (player at {pl2.transform.position}, camera at {ct.position})");
                }
                if (_revivedAt > 0f && UnityEngine.Time.unscaledTime - _revivedAt > 3f)
                {
                    _revivedAt = -1f;
                    try
                    {
                        var pl = FindRoot("Player");
                        var camT = pl != null ? pl.transform.Find("CameraShakeAnim/CameraPivot/Main Camera") : null;
                        foreach (var f in UnityEngine.Object.FindObjectsByType<UnityStandardAssets.Characters.FirstPerson.FirstPersonController_Egen>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                            LoggerUtil.Log($"COOP revive check: caught={f.playerCaught} restart={f.playerRestart} ragdoll={f.ragdollIsHere} fpsEn={f.enabled} camActive={(camT != null && camT.gameObject.activeInHierarchy)} " +
                                           $"player={(pl != null ? pl.activeSelf.ToString() : "-")} localCaught={_catch.LocalCaught} held={DeathHold.Held} spect={_catch.Spectating}");
                        foreach (var pu in UnityEngine.Object.FindObjectsByType<Il2Cpp.PickUp>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                            LoggerUtil.Log($"COOP revive check: PickUp enabled={pu.enabled} active={pu.gameObject.activeInHierarchy}");
                        var cc = pl != null ? BodyOf(pl) : null;
                        if (cc != null && camT != null)
                        {
                            var before = camT.position;
                            bool en = cc.enabled; cc.enabled = false; cc.transform.position += new Vector3(2f, 0f, 0f); cc.enabled = en;
                            _camCheckFrom = before; _camCheckAt = UnityEngine.Time.unscaledTime + 1f;
                        }
                    }
                    catch (Exception e) { LoggerUtil.Log("COOP revive check FAILED: " + e.Message); }
                }
                // v0.15.0 resync: the catch state again every 5 s.
                _catchRefreshAccum += UnityEngine.Time.unscaledDeltaTime;
                if (_net.Connected && _catchRefreshAccum > 5f)
                {
                    _catchRefreshAccum = 0f;
                    _catch.Refresh((alive, cause) => _net.SendCatch(alive, cause));
                }
                // v0.17.0: under a bed the peer is drawn lying there; in the
                // coffins and the car it stays hidden.
                foreach (var kv in _avatars)
                {
                    var av = kv.Value;
                    if (_hide.RemoteUnderBed(kv.Key, out var bedEye, out var bedLook)) { av.SetProne(bedEye, bedLook); av.RemoteHidden = false; }
                    else { av.ClearProne(); av.RemoteHidden = _hide.RemoteHiding(kv.Key); }
                }
                if (_cfg.WorldTest && _net.Connected && _world.Ready)
                {
                    if (!_wqClip && _sceneClock > 40f) { _wqClip = true; _world.QaPlayClip("MicroDoorOpen"); }
                    if (!_wqShove && _sceneClock > 45f) { _wqShove = true; _world.QaShove("AllaMoveObject"); }
                }
                if (_cfg.EarlyPick && _cfg.Role == CoopRole.Host && !_epDone && _sceneClock > 3f && _world.Ready)
                {
                    _epDone = true;
                    foreach (var go in GameObject.FindGameObjectsWithTag("vas"))
                        if (_world.IsIndexed(go)) { LoggerUtil.Log("COOP world QA: early pickup of " + go.name); UnityEngine.Object.Destroy(go); break; }
                }
                if (_cfg.EscapeTest && _cfg.Role == CoopRole.Host && _net.Connected)
                {
                    var pl = FindRoot("Player"); var cc = pl != null ? BodyOf(pl) : null;
                    var rq = FirstOther;
                    bool rqDead = rq != null && _catch.RemoteCaught(rq.Id);
                    if (cc != null && _sceneClock > 45f && _etStep == 0 && rq != null && rq.HasTarget && !rqDead)
                    {
                        _etStep = 1;
                        bool en = cc.enabled; cc.enabled = false; cc.transform.position = rq.Target + new Vector3(10f, 0.2f, 0f); cc.enabled = en;
                        LoggerUtil.Log("COOP escape QA: host 10 m from the guest, trying the door");
                        foreach (var d in UnityEngine.Object.FindObjectsByType<Il2Cpp.CheckExitDoor>(FindObjectsInactive.Include, FindObjectsSortMode.None)) { d.StartCoroutine(d.openExitdoor()); break; }
                    }
                    if (cc != null && _sceneClock > 55f && _etStep <= 1 && (_etStep == 1 || rqDead))
                    {
                        _etStep = 2;
                        EscapeSync.QaUnlockDoor();
                        if (rq != null && rq.HasTarget && !rqDead) { bool en = cc.enabled; cc.enabled = false; cc.transform.position = rq.Target + new Vector3(1f, 0.2f, 0f); cc.enabled = en; }
                        LoggerUtil.Log("COOP escape QA: host " + (rqDead ? "alone (guest dead)" : "next to the guest") + ", trying the door");
                    }
                    if (_sceneClock > 60f && _etStep == 2)
                    {
                        _etStep = 3;
                        foreach (var d in UnityEngine.Object.FindObjectsByType<Il2Cpp.CheckExitDoor>(FindObjectsInactive.Include, FindObjectsSortMode.None)) { d.StartCoroutine(d.openExitdoor()); break; }
                    }
                }
                if (_cfg.DropTest && _net.Connected && _world.Ready)
                {
                    if (_cfg.Role == CoopRole.Host && !_dqDrop && _sceneClock > 40f)
                    {
                        _dqDrop = true;
                        var src = _world.Template("vas", "Vas");
                        var pl = FindRoot("Player");
                        if (src != null && pl != null)
                        {
                            var c = UnityEngine.Object.Instantiate(src, pl.transform.position + pl.transform.forward * 1.2f + Vector3.up * 1.6f, Quaternion.identity);
                            c.name = src.name + "(Clone)"; c.transform.localScale = src.transform.lossyScale; c.SetActive(true);
                            foreach (var rb in c.GetComponentsInChildren<Rigidbody>(true)) { rb.isKinematic = false; rb.WakeUp(); }
                            LoggerUtil.Log("COOP drops QA: host dropped a copy of " + src.name);
                        }
                        else LoggerUtil.Log("COOP drops QA: no vase to drop");
                    }
                    if (_cfg.Role == CoopRole.Join && !_dqPick && _sceneClock > 55f)
                    {
                        _dqPick = true;
                        foreach (var go in GameObject.FindGameObjectsWithTag("vas"))
                            if (go.name.EndsWith("(Clone)") && !_world.IsIndexed(go)) { UnityEngine.Object.Destroy(go); LoggerUtil.Log("COOP drops QA: guest picked up " + go.name); break; }
                    }
                }
                if (_cfg.TagTest && _net.Connected && _world.Ready && !_tqDone && _sceneClock > 45f)
                {
                    _tqDone = true;
                    try
                    {
                        var lever = GameObject.FindGameObjectsWithTag("bastuspakOff");
                        if (lever.Length > 0) { lever[0].tag = "bastuspakOn"; LoggerUtil.Log("COOP world QA: lever tag -> bastuspakOn on " + lever[0].name); }
                        else LoggerUtil.Log("COOP world QA: no bastuspakOff object");
                    }
                    catch (Exception e) { LoggerUtil.Log("COOP world QA tag FAILED: " + e.Message); }
                }
                if (_cfg.SaunaTest && _net.Connected && _doors.Prepared)
                {
                    GameObject door = null;
                    foreach (var oc in UnityEngine.Object.FindObjectsByType<Il2Cpp.OpenCloseDoors>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                        if (oc.gameObject.name == "BastuDoor") { door = oc.gameObject; break; }
                    if (door != null)
                    {
                        if (_saunaBaseTag == null) _saunaBaseTag = door.tag;
                        if (_cfg.Role == CoopRole.Join && !_sqLock && _sceneClock > 40f)
                        { _sqLock = true; door.tag = "bastudoorLocked"; LoggerUtil.Log("COOP sauna QA: guest door tag " + _saunaBaseTag + " -> bastudoorLocked"); }
                        if (_cfg.Role == CoopRole.Host && !_sqOpen && _sceneClock > 52f)
                        { _sqOpen = true; door.tag = _saunaBaseTag; LoggerUtil.Log("COOP sauna QA: host door tag -> " + _saunaBaseTag); }
                        if (_sceneClock > 60f && !_sqReport) { _sqReport = true; LoggerUtil.Log("COOP sauna QA: door tag now " + door.tag); }
                    }
                }
                if (_cfg.HideTest && _net.Connected)
                {
                    int spot = _cfg.BedTest ? _hide.SpotIndex("bed1") : _hide.SpotIndex("coffin"); if (spot < 0) spot = _hide.SpotIndex("bed1");
                    if (!_hideQaOn && _sceneClock > 30f && spot >= 0) { _hideQaOn = true; _hide.QaHide(spot, true); }
                    if (_hideQaOn && !_hideQaOff && _sceneClock > (_cfg.BedTest ? 75f : 50f) && spot >= 0) { _hideQaOff = true; _hide.QaHide(spot, false); }
                }
                _items.Tick(UnityEngine.Time.unscaledDeltaTime, player, _cfg.Role, _net.SendItem);
                WorldExtras.Tick();
                TickDaySync();
                if (_granny.HasGranny)
                {
                    GrannyCrowd.Want = _lobby != null ? _lobby.GrannyAmount : 1;
                    GrannyCrowd.Tick(_granny.Native, _cfg.Role == CoopRole.Host);
                }
                if (_cfg.ExtrasTest) WorldExtras.QaTick(_sceneClock, player != null ? player.transform : null);
                if (_cfg.KeyTest) WorldExtras.QaKey(_sceneClock, _cfg.KeyPick);
                if (_cfg.ShotgunTest) WorldExtras.QaShotgun(_sceneClock);
            }

            if (_cfg != null && _cfg.AutoPlay) AutoPlayTick();
            if (_cfg != null && _cfg.UiDump) _uiProbe.Tick(_scene, ClickByPathPart);
            if (_cfg != null && _cfg.WorldProbe) _wprobe.Tick(_scene, UnityEngine.Time.unscaledDeltaTime);
            if (_cfg != null && _cfg.TestMove) TestMoveTick(UnityEngine.Time.unscaledDeltaTime);
            if (_cfg != null && _cfg.Probe)
            {
                // The QA drop runs only once a peer is connected, so the
                // placement it produces is actually observed by the other end.
                _probe.NetConnected = _net != null && _net.Connected;
                _probe.ItemsReady = _items.Ready;
                _probe.Tick(FindRoot("Player"), UnityEngine.Time.unscaledDeltaTime);
            }
            TickSceneFollow();

            // Status on wall-clock 10 s boundaries, not a per-process
            // accumulator. Both test instances run on one machine, so this
            // makes host and guest print within milliseconds of each other
            // and the soak's dh/ih comparison is like-for-like. With an
            // accumulator the two lines carry the launch offset (~9 s in the
            // v0.4.4 run), and a door flip between them makes two identical
            // worlds read as a mismatch.
            int bucket = (int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond);
            if (bucket % 10 == 0 && bucket != _statusBucket)
            {
                _statusBucket = bucket;
                Status();
            }
        }

        public override void OnGUI()
        {
            _lobby?.Draw(_scene);
            DrawCoopHud();
        }

        // ---- v0.16.0: revive, escape, spectator view model ----------------------

        private void TickReviveAndEscape(float dt)
        {
            bool conn = _net != null && _net.Connected;
            // v0.18.0: the teammate a revive is for - the first one down.
            byte deadId = 255;
            foreach (var id in Others) if (_catch.RemoteCaught(id)) { deadId = id; break; }
            bool peerDead = deadId != 255;
            EscapeSync.Connected = conn;
            EscapeSync.LocalDead = _catch.LocalCaught;
            EscapeSync.Send = _net != null ? (Func<byte[], bool>)_net.SendWorld : (_ => false);
            EscapeSync.Tick(_scene);
            EscapeSync.TickProgress(_scene);

            // Where the teammate went down: their last pose when the catch arrived.
            _revState.Record(!_catch.LocalCaught && _scene == "Scene", FindRoot("Player"));
            if (peerDead && (!_peerWasDead || deadId != _reviveTarget))
            {
                _reviveTarget = deadId;
                var dav = AvatarFor(deadId);
                _deathPos = dav.HasTarget ? dav.Target : _deathPos;
                _deathKnown = dav.HasTarget || _deathKnown;
                _reviveHold = 0f;
                LoggerUtil.Log("COOP revive: teammate down at " + _deathPos);
                _rtMoved = false; _peerDeadSince = -1f;
            }
            if (!peerDead) { _deathKnown = false; _reviveHold = 0f; if (_bodyGo != null) DropBody(); }
            _peerWasDead = peerDead;

            _nearBody = false; _markerVisible = false;
            var me = FindRoot("Player");
            bool reviveOn = _lobby != null && _lobby.ReviveOn;
            if (conn && reviveOn && peerDead && _deathKnown && !_catch.LocalCaught && me != null && me.activeSelf)
            {
                float d = Vector3.Distance(me.transform.position, _deathPos);
                if (d <= 8f)
                {
                    var camT = me.transform.Find("CameraShakeAnim/CameraPivot/Main Camera");
                    var cam = camT != null ? camT.GetComponent<Camera>() : null;
                    if (cam != null)
                    {
                        var sp = cam.WorldToScreenPoint(_deathPos + Vector3.up * 0.6f);
                        if (sp.z > 0f) { _markerVisible = true; _markerScreen = sp; }
                    }
                }
                _nearBody = d <= 2.5f;
                _reviveUsed = Mathf.Approximately(ReviveState.Day(), _reviveDay);
                bool holding = false;
                try { holding = _nearBody && Input.GetKey(KeyCode.F); } catch { }
                if (_cfg.ReviveTest && _nearBody) holding = true;
                _reviveHold = holding ? _reviveHold + dt : 0f;
                if (_reviveUsed) { if (holding && !_usedLogged) { _usedLogged = true; LoggerUtil.Log("COOP revive: refused, already used today (day " + ReviveState.Day() + ")"); } _reviveHold = 0f; }
                if (_reviveHold >= 3f && UnityEngine.Time.unscaledTime - _reviveSentAt > 2f)
                {
                    _reviveSentAt = UnityEngine.Time.unscaledTime;
                    _reviveHold = 0f;
                    for (int i = 0; i < 3; i++) _net.SendWorld(new byte[] { 12, _reviveTarget });
                    _reviveDay = ReviveState.Day();   // one revive per day, for the team
                    LoggerUtil.Log("COOP revive: reviving " + NameOf(_reviveTarget));
                }
            }
            else _reviveHold = 0f;
        }

        /// <summary>The teammate held F over us: get up where we fell.</summary>
        private void Revive()
        {
            if (!_catch.LocalCaught || !DeathHold.Held) return;
            if (_lobby == null || !_lobby.ReviveOn) { LoggerUtil.Log("COOP revive: ignored, revive is off in this session"); return; }
            var player = FindRoot("Player");
            string res = _revState.Restore(player);
            try
            {
                var camT = player != null ? player.transform.Find("CameraShakeAnim/CameraPivot/Main Camera") : null;
                var cam = camT != null ? camT.GetComponent<Camera>() : null;
                if (cam != null && _aliveFov > 1f) cam.fieldOfView = _aliveFov;
            }
            catch { }
            _reviveDay = ReviveState.Day();
            LoggerUtil.Log("COOP revive: " + res);
            DeathHold.Cancel();
            _arb.RestoreHostTags();
            _grannyFreed = false;
            _catch.ForceAlive((alive, cause) => _net?.SendCatch(alive, cause));
            LoggerUtil.Log("COOP revive: revived at " + (player != null ? player.transform.position.ToString() : "?"));
            _revivedAt = UnityEngine.Time.unscaledTime;
            _revivedAtQa = _revivedAt;
        }

        private float _aliveFov;
        private readonly ReviveState _revState = new ReviveState();
        private GameObject _bodyGo;
        private float _reviveDay = -99f;
        private void DropBody() { try { if (_bodyGo != null) UnityEngine.Object.Destroy(_bodyGo); } catch { } _bodyGo = null; }
        private bool _rtMoved, _ctCaughtOnce, _endLabelLogged, _ctWasCaught, _usedLogged;
        private int _ctCatches;
        private float _revivedAtQa = -1f;
        private int _etStep;
        private bool _bvDone;
        private bool _menuLoading;
        private float _revivedAt = -1f;
        private float _camCheckAt = -1f;
        private float _camCountAt = -1f;
        private Vector3 _camCheckFrom;
        private float _peerDeadSince = -1f;
        private float DeathHoldPeerFor()
        {
            if (!_catch.AnyRemoteCaught) { _peerDeadSince = -1f; return 0f; }
            if (_peerDeadSince < 0f) _peerDeadSince = UnityEngine.Time.unscaledTime;
            return UnityEngine.Time.unscaledTime - _peerDeadSince;
        }

        /// <summary>LateUpdate: the teammate's held item and light as our view
        /// model while we spectate them.</summary>
        private void LateViewModel()
        {
            bool spect = _catch.Spectating && _catch.LocalCaught;
            var watched = Spectated;
            string want = spect && watched != null ? watched.HeldName : null;
            if (want != _vmItem)
            {
                if (_vmItem != null) _items.ViewModel(_vmItem, false);
                if (want != null) _items.ViewModel(want, true);
                _vmItem = want;
            }
            if (spect) { _lightSrc.ViewModel(watched != null ? watched.LightHeld : LightSourceSync.None); _vmOn = true; }
            else if (_vmOn) { _vmOn = false; }   // the controllers restore our own next Update

            // Remember the alive field of view for a revive.
            if (!_catch.LocalCaught && _scene == "Scene")
            {
                try
                {
                    var pl = FindRoot("Player");
                    var camT = pl != null ? pl.transform.Find("CameraShakeAnim/CameraPivot/Main Camera") : null;
                    var cam = camT != null ? camT.GetComponent<Camera>() : null;
                    if (cam != null && cam.isActiveAndEnabled) _aliveFov = cam.fieldOfView;
                }
                catch { }
            }

            // "LEFT BEHIND: name" with the escape's end text.
            if (EscapeSync.LeftBehind != null && EscapeSync.EndTextUp())
            {
                _endLabel.ShowText("LEFT BEHIND: " + EscapeSync.LeftBehind);
                if (!_endLabelLogged) { _endLabelLogged = true; LoggerUtil.Log("COOP escape: end text up, showing LEFT BEHIND: " + EscapeSync.LeftBehind); }
            }
            else _endLabel.Hide();
        }

        private void DrawCoopHud()
        {
            try
            {
                if (_guiBig == null || _guiBig.fontSize != Mathf.RoundToInt(Screen.height * 0.032f))
                {
                    _guiBig = new GUIStyle(); _guiBig.fontSize = Mathf.RoundToInt(Screen.height * 0.032f);
                    _guiBig.fontStyle = FontStyle.Bold; _guiBig.alignment = TextAnchor.MiddleCenter; _guiBig.normal.textColor = Color.white;
                    _guiSmall = new GUIStyle(); _guiSmall.fontSize = Mathf.RoundToInt(Screen.height * 0.026f);
                    _guiSmall.alignment = TextAnchor.MiddleCenter; _guiSmall.normal.textColor = new Color(1f, 0.35f, 0.3f);
                }
                float W = Screen.width, H = Screen.height;
                if (EscapeSync.Message != null && UnityEngine.Time.unscaledTime < EscapeSync.MessageUntil)
                    GUI.Label(new Rect(0, H * 0.72f, W, H * 0.06f), EscapeSync.Message, _guiBig);
                if (_markerVisible && _scene == "Scene")
                {
                    float x = _markerScreen.x, y = H - _markerScreen.y;
                    GUI.Label(new Rect(x - 150, y - 30, 300, 30), "+ " + NameOf(_reviveTarget), _guiSmall);
                }
                if (_nearBody && _scene == "Scene")
                {
                    string t = _reviveHold > 0f
                        ? "Reviving " + NameOf(_reviveTarget) + "... " + Mathf.Min(100, Mathf.RoundToInt(_reviveHold / 3f * 100f)) + "%"
                        : _reviveUsed ? "Revive already used today"
                        : "Hold F to revive " + NameOf(_reviveTarget);
                    GUI.Label(new Rect(0, H * 0.62f, W, H * 0.06f), t, _guiBig);
                }
            }
            catch { }
        }

        /// <summary>Make this the session (v0.11.0): from the lobby or the
        /// command line. Replaces any session there was.</summary>
        private void StartSession(CoopNet net)
        {
            if (_net != null) EndSession();
            _net = net;
            _cfg.Role = net.Role;
            _net.AppMessage += OnAppMessage;
            _net.ConnectionChanged += OnConnectionChanged;
            _net.PeerJoined += OnPeerJoined;
            _net.PeerLeft += OnPeerLeft;
            LoggerUtil.Log("COOP session started as " + net.Role + " on " + net.LinkName);
        }

        private void EndSession()
        {
            if (_net == null) return;
            var net = _net;
            bool was = net.Connected;
            _net = null;
            try { net.AppMessage -= OnAppMessage; net.ConnectionChanged -= OnConnectionChanged; net.PeerJoined -= OnPeerJoined; net.PeerLeft -= OnPeerLeft; } catch { }
            try { net.Dispose(); } catch { }
            _cfg.Role = CoopRole.Off;
            DestroyAvatars();
            _avatars.Clear();
            _granny.ClearTarget();
            _pendingScene = null;
            LoggerUtil.Log("COOP session ended" + (was ? " (was connected)" : ""));
        }

        public override void OnLateUpdate()
        {
            LateViewModel();
            if (_menuCursorFree) FreeCursorNow();
            if (_net != null && _cfg != null && _scene == "Scene")
                _well.LateTick(UnityEngine.Time.unscaledDeltaTime, _cfg.Role, _net.Connected, _net.SendWorld);
            _lobby?.TickRules(UnityEngine.Time.unscaledTime);
            _catch.ApplyLate();
            if (_net != null && _scene == "Scene" && _granny.HasGranny)
            {
                GrannySync.ApplyGuest(_granny.Native);
                if (_cfg.Role == CoopRole.Join)
                {
                    GrannyCrowd.ApplyGuest(UnityEngine.Time.unscaledDeltaTime);
                    GrannySync.ExtraChasesMe = GrannyCrowd.AnyChases(_net.LocalId);
                }
                WorldExtras.LateTick(UnityEngine.Time.unscaledDeltaTime);
                GrannySync.TickMusic(_granny.Native, _net.LocalId, _net.Connected);
            }

            // Host, after every Update: EnemyEye rewrites seePlayer from the
            // host's body each Update, so the guest's sight is applied here,
            // where it is what the AI's next FixedUpdate reads (v0.9.0).
            if (_net != null && _cfg.Role == CoopRole.Host && _scene == "Scene" && _granny.HasGranny)
            {
                var guests = new List<GrannyArbiter.Guest>();
                foreach (var kv in _avatars)
                {
                    bool dead = kv.Value.RemoteDead;
                    if (dead && _arbDead.Add(kv.Key)) NearestArbiter(kv.Value.Target).OnGuestCaught(kv.Key);
                    else if (!dead) _arbDead.Remove(kv.Key);
                    if (!Others.Contains(kv.Key)) continue;
                    guests.Add(new GrannyArbiter.Guest
                    {
                        Id = kv.Key, Avatar = kv.Value, Alive = _net.Connected && !dead,
                        Hidden = _hide.RemoteHiding(kv.Key),
                    });
                }
                _arb.Tick(UnityEngine.Time.deltaTime, _granny.Native, FindRoot("Player"), guests, _catch.LocalCaught);
                // v0.20.0: every Granny copy chases with its own arbiter.
                while (_extraArbs.Count < GrannyCrowd.Extras.Count) _extraArbs.Add(new GrannyArbiter());
                bool extraOnHost = false;
                for (int i = 0; i < GrannyCrowd.Extras.Count; i++)
                {
                    var ex = GrannyCrowd.Extras[i];
                    if (ex == null) continue;
                    _extraArbs[i].Tick(UnityEngine.Time.deltaTime, ex, FindRoot("Player"), guests, _catch.LocalCaught);
                    if (ExtraChased(i) == CoopNet.HostId) extraOnHost = true;
                }
                GrannySync.ExtraChasesMe = extraOnHost;

                // The host was caught and waits for the guest: after the grab,
                // send Granny back into the house (v0.10.0).
                if (DeathHold.Held && DeathHold.HeldFor >= DeathHold.KillSec && !_grannyFreed)
                {
                    _grannyFreed = true;
                    _arb.HideDeadHost(FindRoot("Player"));
                    _arb.FreeGrannyAfterCatch(_granny.Native);
                    // v0.20.0: whichever Granny caught the host lets go too.
                    for (int i = 0; i < GrannyCrowd.Extras.Count && i < _extraArbs.Count; i++)
                    {
                        var ex = GrannyCrowd.Extras[i];
                        try { if (ex != null && (ex.playerGetCaught || ex.attackingPlayer)) _extraArbs[i].FreeGrannyAfterCatch(ex); } catch { }
                    }
                }
                if (!DeathHold.Held)
                {
                    _grannyFreed = false;
                    _arb.RestoreHostTags();
                }
            }
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            _scene = sceneName;
            _camT = null;
            _cc = null;
            _fpc = null;
            _standHeight = 0f;
            _crouch = false;
            _crouchKnown = false;
            _testMoveClock = 0f;
            _testMoveLogged = false;
            _sawPlayerActive = false;
            DestroyAvatars();
            _granny.Reset();
            GrannySync.Reset();
            WorldExtras.Reset();
            GrannyCrowd.Reset();
            foreach (var xa in _extraArbs) { try { xa.Reset(); } catch { } }
            _extraArbs.Clear();
            _arb.Reset();
            _lightSrc.Reset();
            _wprobe.Reset();
            _world.Reset();
            _hide.Reset();
            _drops.Reset();
            _well.Reset();
            foreach (var a in _avatars.Values) { a.RemoteHidden = false; a.ClearProne(); }
            DeathHold.Reset();
            _arb.RestoreHostTags();
            _label.Hide();
            _grannyFreed = false;
            _sceneClock = 0f;
            _arbDead.Clear();
            _lureAccum = 0f;
            _doors.Reset();
            _items.Reset();
            _probe.Reset();
            _catch.Reset((alive, cause) => _net?.SendCatch(alive, cause));
            LoggerUtil.Log($"COOP scene -> '{sceneName}' (buildIndex={buildIndex})");
            // v0.16.0: back home after an escape or a game over - stay connected
            // and tell the teammate, who follows if they were left behind.
            if (sceneName == "Menu" && _prevScene != null && _prevScene != "Menu" && _prevScene != "SplashScreen" && _net != null && _net.Connected)
            {
                for (int i = 0; i < 3; i++) _net.SendLobby(new byte[] { 3 });
                LoggerUtil.Log("COOP escape: back in the menu, still connected to '" + _net.RemoteName + "'");
            }
            if (sceneName == "Menu") { EscapeSync.Reset(); EscapeSync.PeerEscaped = false; EscapeSync.LeftBehind = null; }
            if (sceneName == "Scene") { EscapeSync.Reset(); EscapeSync.PeerEscaped = false; EscapeSync.LeftBehind = null; }
            _prevScene = sceneName;
            _menuLoading = false;
            _deathKnown = false; _peerWasDead = false;
            _revState.Reset(); DropBody();
            if (_pendingScene == sceneName)
            {
                _pendingScene = null;
                _sceneFollows++;
                LoggerUtil.Log($"COOP scene follow: reached '{sceneName}' (follow #{_sceneFollows})");
            }
            if (_net != null && _cfg.Role == CoopRole.Host) _net.SendScene(sceneName);
        }

        public override void OnApplicationQuit()
        {
            DestroyAvatars();
            _net?.Dispose();
        }

        private void SendLocalState()
        {
            _sendAccum += UnityEngine.Time.unscaledDeltaTime;
            if (_sendAccum < 0.05f) return; // 20 Hz
            _sendAccum = 0f;

            byte flags = 0;
            float x = 0, y = 0, z = 0, yaw = 0, pitch = 0, camOff = 0;

            var player = FindRoot("Player");
            if (player != null && player.activeSelf)
            {
                flags |= Protocol.FlagPlayerValid;
                // The body lives on the Player root; read the character controller's
                // transform when there is one so the position follows the physics
                // body rather than a possibly stationary parent.
                var body = BodyOf(player);
                var t = body != null ? body.transform : player.transform;
                Vector3 p = t.position;
                if (body != null)
                {
                    // v0.7.0: send the feet, not the controller's pivot. The
                    // remote avatar hangs a person-height capsule above this
                    // point; sending the pivot buried it to the waist.
                    p = FeetOf(body);
                    if (_standHeight <= 0.01f || body.height > _standHeight)
                        _standHeight = body.height;
                    if (IsCrouching(player, body)) flags |= Protocol.FlagPlayerCrouch;
                }

                x = p.x; y = p.y; z = p.z;
                yaw = t.eulerAngles.y;

                if (_camT == null) _camT = player.transform.Find("CameraShakeAnim/CameraPivot/Main Camera");
                if (_camT != null)
                {
                    var e = _camT.eulerAngles;
                    pitch = e.x > 180f ? e.x - 360f : e.x;
                    // v0.16.0: the eye height above the feet (crouching, head bob)
                    // for the teammate's spectator view.
                    camOff = _camT.position.y - p.y;
                    yaw = _camT.eulerAngles.y;

                }

                if (body != null && _sizeProbes < 6 && UnityEngine.Time.unscaledTime > _sizeProbeAt)
                {
                    // v0.17.0: what the avatar's size and feet are built from.
                    _sizeProbes++;
                    _sizeProbeAt = UnityEngine.Time.unscaledTime + 8f;
                    try
                    {
                        var ls = body.transform.lossyScale;
                        var c = body.transform.TransformPoint(body.center);
                        float floor = float.NaN;
                        foreach (var hit in Physics.RaycastAll(c, Vector3.down, 20f))
                            if (hit.collider != null && hit.collider.gameObject != body.gameObject && !hit.collider.isTrigger &&
                                (float.IsNaN(floor) || hit.point.y > floor)) floor = hit.point.y;
                        LoggerUtil.Log($"COOP size probe: cc.height={body.height:0.000} radius={body.radius:0.000} skin={body.skinWidth:0.000} " +
                                       $"lossyScale={ls.x:0.000},{ls.y:0.000},{ls.z:0.000} centreY={c.y:0.000} feetY={p.y:0.000} " +
                                       $"floorY={floor:0.000} camY={(_camT != null ? _camT.position.y : float.NaN):0.000} camOff={camOff:0.000} crouch={(flags & Protocol.FlagPlayerCrouch) != 0}");
                    }
                    catch (Exception e) { LoggerUtil.Log("COOP size probe failed: " + e.Message); }
                }

                if (!_sawPlayerActive)
                {
                    _sawPlayerActive = true;
                    LoggerUtil.Log($"COOP local player active at feet {p} yaw={yaw:F1} " +
                                   $"cc.height={(body != null ? body.height : 0f):0.00}");
                }
            }

            if (FindRoot("PlayerInBed") != null) flags |= Protocol.FlagPlayerInBed;
            if (PlayerEvents.Down) flags |= Protocol.FlagPlayerDown;
            if (_lightSrc.Local == LightSourceSync.Lantern) flags |= Protocol.FlagPlayerLantern;
            else if (_lightSrc.Local == LightSourceSync.Flashlight) flags |= Protocol.FlagPlayerFlashlight;

            if (_net.SendState(flags, x, y, z, yaw, pitch, camOff)) _stateSent++;
        }

        /// <summary>
        /// Host: publish Granny's transform 20 times a second. Client: pin the
        /// local Granny to the host's copy and keep her NavMeshAgent off so the
        /// local AI cannot walk her somewhere else.
        /// </summary>
        private void SyncGranny(float dt)
        {
            if (_scene != "Scene")
            {
                _granny.ClearTarget();
                return;
            }

            if (!_granny.HasGranny)
            {
                _grannyBindAccum += dt;
                if (_grannyBindAccum < 0.5f) return;
                _grannyBindAccum = 0f;
                if (!_granny.TryBind(_cfg.Role == CoopRole.Join)) return;
            }

            if (_cfg.Role == CoopRole.Host)
            {
                _grannyAccum += dt;
                if (_grannyAccum < 0.05f) return; // 20 Hz
                _grannyAccum = 0f;

                var p = _granny.Position;
                byte flags = Protocol.FlagGrannyValid;
                try
                {
                    var ai = _granny.Native;
                    if (ai.GrannyMoving) flags |= Protocol.FlagGrannyMoving;
                    if (ai.attackingPlayer) flags |= Protocol.FlagGrannyAttacking;
                    if (ai.seePlayer) flags |= Protocol.FlagGrannySeesPlayer;
                }
                catch (Exception) { }

                // v0.19.0: her clip, and whom she is after (hunt music for that player only).
                byte chased = GrannySync.NobodyChased;
                string clip = "";
                try
                {
                    var ai = _granny.Native;
                    clip = GrannySync.PlayingClip(ai);
                    if (_cfg.CatchTest) GrannySync.LogHostClip(clip);
                    if (ai.huntPlayer || ai.seePlayer || ai.grannyIsFollow)
                        chased = _arb.FocusGuest ? _arb.FocusId : (_catch.LocalCaught ? GrannySync.NobodyChased : CoopNet.HostId);
                }
                catch (Exception) { }
                GrannySync.SetChased(chased);
                if (_net.SendGranny(flags, p.x, p.y, p.z, _granny.Yaw, clip, chased)) _grannySent++;
                GrannyCrowd.SendExtras(_net.SendWorld, idx => ExtraChased(idx - 1));
            }
            else
            {
                _granny.Apply(dt);
            }
        }

        private void OnAppMessage(MsgReader r)
        {
            switch (r.Type)
            {
                case MsgType.State:
                {
                    r.Byte(); // the sender's id again (the header's From is the one used)
                    var flags = r.Byte();
                    float x = r.Float(), y = r.Float(), z = r.Float(), yaw = r.Float(), pitch = r.Float();
                    float camOff = r.Float();
                    if (_net != null && r.From == _net.LocalId) break;
                    if (_net != null && !_net.Others.Contains(r.From)) break;   // not (or no longer) in the session
                    var av = AvatarFor(r.From);
                    av.SetTarget(flags, x, y, z, yaw, pitch);
                    av.TargetCamOff = camOff;
                    _stateRecv++;
                    break;
                }

                case MsgType.Scene:
                {
                    var scene = r.Str();
                    if (scene == _scene)
                    {
                        if (_pendingScene == scene) _pendingScene = null;
                        break;
                    }

                    // The host owns scene selection, so a guest follows it.
                    // The load is attempted in TickSceneFollow and guarded by a
                    // try/catch there: asking the engine in advance whether a
                    // name is loadable (Application.CanStreamedLevelBeLoaded)
                    // threw MissingMethodException on this IL2CPP build.
                    if (_cfg.Role != CoopRole.Join) break;
                    if (!_net.Connected) break;
                    if (EscapeSync.PeerEscaped && scene == "EndScene") break;   // left behind (v0.16.0)

                    if (_pendingScene != scene)
                    {
                        _pendingScene = scene;
                        _pendingSceneTries = 0;
                        // Short delay so the load does not start inside the
                        // socket callback, and so a burst of identical
                        // announcements does not keep pushing the deadline
                        // forward (a repeat leaves the deadline alone).
                        // After a lobby start the guest goes through its own
                        // Continue (and intro); only load by force if it has
                        // not arrived by itself when the grace runs out.
                        _pendingSceneAt = Math.Max(UnityEngine.Time.unscaledTime + 0.5f, _followGraceUntil);
                        LoggerUtil.Log($"COOP scene follow: host entered '{scene}', loading it");
                    }
                    break;
                }

                case MsgType.Granny:
                {
                    if (_cfg.Role != CoopRole.Join) break;
                    var gflags = r.Byte();
                    float gx = r.Float(), gy = r.Float(), gz = r.Float(), gyaw = r.Float();
                    _granny.SetTarget(gflags, gx, gy, gz, gyaw);
                    GrannySync.SetHostClip(r.Str());
                    GrannySync.SetChased(r.Byte());
                    _grannyRecv++;
                    break;
                }

                case MsgType.Door:
                    _doors.OnMessage(r, FindRoot("Player"), _cfg.Role, _net.SendDoor);
                    break;

                case MsgType.Item:
                    _items.OnMessage(r, _cfg.Role, _net.SendItem);
                    break;

                case MsgType.Catch:
                    _catch.OnMessage(r);
                    break;

                case MsgType.Lobby:
                    _lobby?.OnMessage(r);
                    break;

                case MsgType.World:
                    if (_scene == "Scene") _world.OnMessage(r, _cfg.Role, _net.SendWorld);
                    break;
            }
        }

        private void OnConnectionChanged(bool connected)
        {
            LoggerUtil.Log(connected
                ? $"COOP connected to '{_net.RemoteName}'"
                : "COOP disconnected");
            _lobby?.OnConnectionChanged(connected);

            // Scene is announced once, when it loads. A client that joins while
            // the host is already in the gameplay scene never saw that message
            // (there was no peer to send it to), so re-announce on connect.
            if (connected && _cfg.Role == CoopRole.Host && !string.IsNullOrEmpty(_scene))
                _net.SendScene(_scene);
            if (connected) _catch.Resend((alive, cause) => _net.SendCatch(alive, cause));

            if (!connected)
            {
                foreach (var a in _avatars.Values) a.ClearTarget();
                _granny.ClearTarget();
                _pendingScene = null;
            }
        }

        /// <summary>v0.18.0: a player came into the session (for a guest, also the
        /// host). The host tells a late guest where it is and whether it is dead.</summary>
        private void OnPeerJoined(byte id)
        {
            LoggerUtil.Log("COOP player " + id + " '" + NameOf(id) + "' joined (" + (_net != null ? _net.PlayerCount : 0) + " players)");
            if (_net == null) return;
            if (_cfg.Role == CoopRole.Host && !string.IsNullOrEmpty(_scene)) _net.SendScene(_scene);
            _catch.Resend((alive, cause) => _net.SendCatch(alive, cause));
        }

        /// <summary>v0.18.0: a player left: its figure, catch state and hiding
        /// spot go with it.</summary>
        private void OnPeerLeft(byte id)
        {
            LoggerUtil.Log("COOP player " + id + " left");
            if (_avatars.TryGetValue(id, out var a)) { a.Destroy(); _avatars.Remove(id); }
            _catch.Forget(id);
            _hide.Forget(id);
            _arbDead.Remove(id);
        }

        // A guest follows the host's scene. Called every frame so the load
        // happens outside the message handler (a scene load inside a socket
        // callback would run the whole OnSceneWasLoaded chain in that stack)
        // and so a failed or missed load is retried instead of being dropped.
        private void TickSceneFollow()
        {
            if (_pendingScene == null || _cfg == null || _cfg.Role != CoopRole.Join) return;
            if (_net == null || !_net.Connected) { _pendingScene = null; return; }

            // The host re-announces its scene as soon as a guest connects,
            // which is while the guest is still in SplashScreen. Loading then
            // would skip the game's own boot, so hold the request until the
            // game has reached a scene of its own; it fires on the transition.
            if (_scene == "" || _scene == "SplashScreen") return;
            if (UnityEngine.Time.unscaledTime < _pendingSceneAt) return;

            if (_scene == _pendingScene) { _pendingScene = null; return; }

            if (_pendingSceneTries >= 3)
            {
                LoggerUtil.Log($"COOP scene follow: gave up on '{_pendingScene}' after " +
                               $"{_pendingSceneTries} loads, we are still in '{_scene}'");
                _pendingScene = null;
                return;
            }

            _pendingSceneTries++;
            _pendingSceneAt = UnityEngine.Time.unscaledTime + 4f;
            LoggerUtil.Log($"COOP scene follow: loading '{_pendingScene}' (try {_pendingSceneTries}/3)");
            try
            {
                SceneManager.LoadScene(_pendingScene);
            }
            catch (Exception e)
            {
                LoggerUtil.Log($"COOP scene follow: load '{_pendingScene}' threw " +
                               $"{e.GetType().Name}: {e.Message}");
            }
        }

        private void NotePlayerActive()
        {
            if (_scene != "Scene") { _playerActiveKnown = false; return; }
            var player = FindRoot("Player");
            bool active = player != null && player.activeSelf;
            if (_playerActiveKnown && active == _playerActive) return;
            _playerActiveKnown = true;
            _playerActive = active;
            // Position, not FindRoot("PlayerInBed"): that root is present in the
            // scene whether or not the player is in bed, so the first version of
            // this line said inBed=True on every edge and proved nothing.
            string pos = "-";
            if (player != null)
            {
                try
                {
                    var p = player.transform.position;
                    pos = p.x.ToString("F1") + "," + p.y.ToString("F1") + "," + p.z.ToString("F1");
                }
                catch { }
            }
            LoggerUtil.Log($"COOP player active -> {active} (root={(player != null ? player.name : "-")} pos={pos})");
        }

        private void Status()
        {
            string local = "-";
            var player = FindRoot("Player");
            if (player != null && player.activeSelf)
            {
                var p = player.transform.position;
                local = $"{p.x:F1},{p.y:F1},{p.z:F1}";
            }

            var rt = _avatars.Count == 0 ? "-" : string.Join(" ", _avatars.Select(kv => kv.Key + "@" +
                         (kv.Value.HasTarget ? $"{kv.Value.Target.x:F1},{kv.Value.Target.y:F1},{kv.Value.Target.z:F1}" : "-")));
            bool avVis = _avatars.Values.Any(a => a.IsVisible);
            var gp = _granny.HasGranny ? $"{_granny.Position.x:F1},{_granny.Position.y:F1},{_granny.Position.z:F1}" : "-";
            var gt = _granny.HasTarget ? $"{_granny.Target.x:F1},{_granny.Target.y:F1},{_granny.Target.z:F1}" : "-";

            if (_net == null)
                LoggerUtil.Log($"COOP status idle scene='{_scene}' local={local}");
            else
                LoggerUtil.Log($"COOP status role={_net.Role} connected={_net.Connected} peer='{_net.RemoteName}' " +
                               $"scene='{_scene}' me={_net.LocalId} players={_net.PlayerCount} relayed={_net.Relayed} local={local} remote={rt} avVisible={avVis} " +
                               $"granny={gp} gRemote={gt} " +
                               $"sent={_stateSent} recv={_stateRecv} gSent={_grannySent} gRecv={_grannyRecv} " +
                               _doors.Status() + " " + _items.Status() + " " + _catch.StatusText +
                               " dh=" + _doors.StateFingerprint() +
                               " ih=" + _items.StateFingerprint() +
                               (_cfg.Role == CoopRole.Host ? " " + _arb.Status() : "") +
                               " " + DeathHold.Status() + " " + _lobby?.Status() +
                               " " + _world.Status() + " wfp=" + _world.Fingerprint() + " " + _hide.Status() + " " + _drops.Status() + " " + _well.Status() + " " + GrannySync.Status() + " " + WorldExtras.Status() + " " + GrannyCrowd.Status());
            if (_cfg != null && _cfg.GrannyAmount > 1 && _granny.HasGranny)
            {
                LoggerUtil.Log("COOP grannies probe: G0 " + GrannyCrowd.Describe(_granny.Native));
                for (int gi = 0; gi < GrannyCrowd.Extras.Count; gi++) LoggerUtil.Log("COOP grannies probe: G" + (gi + 1) + " " + GrannyCrowd.Describe(GrannyCrowd.Extras[gi]));
            }
            if (_cfg != null && _cfg.ItemDump && _net != null)
                LoggerUtil.Log("COOP itemdump " + _items.FullDump());
        }

        private static GameObject FindRoot(string name)
        {
            try
            {
                var roots = SceneManager.GetActiveScene().GetRootGameObjects();
                for (int i = 0; i < roots.Length; i++)
                    if (roots[i].name == name) return roots[i];
            }
            catch (Exception) { }
            return null;
        }

        private CharacterController BodyOf(GameObject player)
        {
            if (_cc == null)
            {
                try { _cc = player.GetComponentInChildren<CharacterController>(); }
                catch (Exception) { }
            }
            return _cc;
        }

        /// <summary>Bottom of the controller's capsule in world space.</summary>
        private static Vector3 FeetOf(CharacterController cc)
        {
            var t = cc.transform;
            var centre = t.TransformPoint(cc.center);
            return centre - Vector3.up * (cc.height * 0.5f);
        }

        /// <summary>
        /// True while the local player crouches: the game's own bool when it can
        /// be read, otherwise a shorter controller capsule. Logs each edge.
        /// </summary>
        private bool IsCrouching(GameObject player, CharacterController body)
        {
            bool crouch = _standHeight > 0.01f && body.height < _standHeight - 0.2f;

            if (_fpc == null && player != null)
            {
                try
                {
                    _fpc = player.GetComponentInChildren<
                        UnityStandardAssets.Characters.FirstPerson.FirstPersonController_Egen>();
                }
                catch (Exception) { }
            }

            if (_fpc != null)
            {
                try { if (_fpc.playerCrouch) crouch = true; }
                catch (Exception) { _fpc = null; }
            }

            if (crouch != _crouch || !_crouchKnown)
            {
                _crouch = crouch;
                _crouchKnown = true;
                LoggerUtil.Log($"COOP crouch={crouch} (cc.height {body.height:0.00}, " +
                               $"stand {_standHeight:0.00}, fpc={(_fpc != null ? "yes" : "no")})");
            }
            return crouch;
        }

        /// <summary>
        /// v0.7.0 pause policy: opening the pause/settings menu must not stop the
        /// world. The host is the only one simulating Granny, so a paused host
        /// used to freeze her for the guest while the guest could still walk.
        /// While connected in the gameplay scene we put Time.timeScale back to 1
        /// and un-pause audio every frame the game asks for 0; the menu still
        /// opens and the game still blocks its own input. The death sequence is
        /// the one timeScale-0 state we leave alone.
        /// </summary>
        private void KeepWorldRunning()
        {
            if (_net == null || !_net.Connected || _scene != "Scene") return;
            if (_catch.LocalCaught || _catch.EndSequence || _catch.Spectating) return;

            if (UnityEngine.Time.timeScale > 0.0001f)
            {
                // Nothing is holding the world at zero any more: either the game
                // never paused, or the restore above already took effect and no
                // script asked for 0 again. Say so once per pause.
                if (_pauseForced)
                {
                    _pauseForced = false;
                    if (UnityEngine.AudioListener.pause) UnityEngine.AudioListener.pause = false;
                    LoggerUtil.Log("COOP pause: timeScale back at 1, the pause did not hold");
                }
                return;
            }

            UnityEngine.Time.timeScale = 1f;
            if (UnityEngine.AudioListener.pause) UnityEngine.AudioListener.pause = false;
            _pauseForced = true;

            float now = UnityEngine.Time.unscaledTime;
            if (_pauseLogAt == 0f || now - _pauseLogAt > 5f)
            {
                _pauseLogAt = now;
                _pauseForces++;
                LoggerUtil.Log($"COOP pause: Time.timeScale 0 -> 1, world kept running " +
                               $"(force #{_pauseForces}, death={_catch.LocalCaught})");
            }
        }

        // v0.17.2 (player report: "after pausing, Resume / Main Menu do nothing,
        // the pause menu is stuck"). The game pauses by Time.timeScale = 0, so
        // FixedUpdate stops while its menu is open. KeepWorldRunning puts the
        // scale back to 1 for co-op, and FirstPersonController_Egen.FixedUpdate
        // then keeps calling MouseLook.UpdateCursorLock, which locks the cursor
        // again on the mouse click: the click never reaches the menu's buttons
        // (QA 2026-11-30: lock=Locked at the Resume click, top=ResumeButton).
        // While the in-game menu is open: lockCursor off, cursor free. When it
        // closes the game's Resume has already hidden/locked the cursor; give
        // MouseLook its lock back as it was before the pause.
        private bool _menuCursorFree;
        private float _menuCheckAt;
        private void KeepMenuCursorFree()
        {
            if (_scene != "Scene" || _net == null || !_net.Connected) { if (_menuCursorFree) ReleaseMenuCursor(); return; }
            if (!_menuCursorFree && !_pauseForced) return;
            float now = UnityEngine.Time.unscaledTime;
            if (_menuCursorFree && now < _menuCheckAt) { FreeCursorNow(); return; }
            _menuCheckAt = now + 0.25f;
            bool open = false;
            try { open = GameObject.Find("InGameOptionMenu") != null; } catch { }
            if (!open) { if (_menuCursorFree) ReleaseMenuCursor(); return; }
            if (!_menuCursorFree)
            {
                _menuCursorFree = true;
                LoggerUtil.Log("COOP pause: menu open, cursor kept free while the world runs");
            }
            try { var ml = MenuMouseLook(); if (ml != null && ml.lockCursor) ml.lockCursor = false; } catch { }
            FreeCursorNow();
        }

        private static void FreeCursorNow()
        {
            try
            {
                if (UnityEngine.Cursor.lockState != CursorLockMode.None) UnityEngine.Cursor.lockState = CursorLockMode.None;
                if (!UnityEngine.Cursor.visible) UnityEngine.Cursor.visible = true;
            }
            catch { }
        }

        private void ReleaseMenuCursor()
        {
            _menuCursorFree = false;
            try
            {
                var ml = MenuMouseLook();
                if (ml != null) { ml.m_cursorIsLocked = true; ml.lockCursor = true; }
            }
            catch { }
            LoggerUtil.Log("COOP pause: menu closed, cursor lock handed back");
        }

        private UnityStandardAssets.Characters.FirstPerson.MouseLook MenuMouseLook()
        {
            if (_fpc == null)
            {
                foreach (var f in UnityEngine.Object.FindObjectsByType<UnityStandardAssets.Characters.FirstPerson.FirstPersonController_Egen>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                { _fpc = f; break; }
            }
            return _fpc != null ? _fpc.m_MouseLook : null;
        }

        // ---- QA-only movement driver ----------------------------------------

        private void TestMoveTick(float dt)
        {
            var player = FindRoot("Player");
            if (player == null || !player.activeSelf) return;

            var cc = BodyOf(player);
            if (cc == null || !cc.enabled) return;

            if (!_testMoveLogged)
            {
                _testMoveLogged = true;
                LoggerUtil.Log($"COOP testmove: walking '{cc.gameObject.name}' " +
                               $"(host +X / guest +Z, 4 s each way)");
            }

            _testMoveClock += dt;
            float phase = _testMoveClock % 8f;
            float sign = phase < 4f ? 1f : -1f;
            var axis = _cfg.Role == CoopRole.Host ? Vector3.right : Vector3.forward;
            cc.Move(axis * (sign * 0.8f * dt));
        }

        // ---- QA-only side walk (v0.17.0) -------------------------------------

        private float _walkSideClock;
        private bool _walkSideLogged;

        // After the light QA move the host stands 8 s (still pose), then walks
        // along Z (across the guest's view), turning to face the way it goes:
        // 3 s each way at 1.3 m/s, then 2 s crouched in place, repeating.
        private void WalkSideTick(float dt)
        {
            var player = FindRoot("Player");
            if (player == null || !player.activeSelf) return;
            var cc = BodyOf(player);
            if (cc == null || !cc.enabled) return;
            _walkSideClock += dt;
            if (_walkSideClock < 8f) return;
            if (!_walkSideLogged) { _walkSideLogged = true; LoggerUtil.Log("COOP walkside: walking across the guest's view"); }
            float t = (_walkSideClock - 8f) % 8f;
            if (t >= 6f) { player.transform.rotation = Quaternion.Euler(0f, 90f, 0f); return; }
            float dir = t < 3f ? 1f : -1f;
            player.transform.rotation = Quaternion.Euler(0f, dir > 0f ? 0f : 180f, 0f);
            cc.Move(Vector3.forward * (dir * 1.3f * dt) + Vector3.down * 0.5f * dt);
        }

        // ---- QA-only lure (v0.9.0) -------------------------------------------

        // Puts this player ~7 m in front of Granny (her attackDistance is 3.5-4 m), inside her sight trigger but
        // outside her reach, then leaves the player standing there, so a pair
        // run can check that the host's Granny walks over and the catch lands
        // on this client. Repeats every 30 s while alive.
        private void LureTick(float dt)
        {
            if (_scene != "Scene" || _catch.LocalCaught) return;
            if (!_granny.HasGranny) return;
            _lureAccum += dt;
            float due = _lures == 0 ? 90f : 40f;
            if (_lureAccum < due) return;
            _lureAccum = 0f;

            var player = FindRoot("Player");
            if (player == null || !player.activeSelf) return;
            var cc = BodyOf(player);
            if (cc == null) return;
            try
            {
                var gt = _granny.Native.transform;
                var fwd = gt.forward; fwd.y = 0f;
                if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
                fwd.Normalize();
                var dest = gt.position + fwd * 7f + Vector3.up * 0.05f;
                bool wasEnabled = cc.enabled;
                cc.enabled = false;
                cc.transform.position = dest;
                cc.enabled = wasEnabled;
                _lures++;
                LoggerUtil.Log($"COOP lure #{_lures}: moved the player to {dest} in front of Granny at {gt.position}");
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP lure FAILED: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // ---- QA-only catch driver -------------------------------------------

        // Granny has to be close enough to grab the player, and a headless test
        // cannot walk there. Once a second, move the character body onto her.
        // It stops as soon as the game reports the catch, so the death sequence
        // runs undisturbed, and resumes if the player gets up again.
        private void CatchTestTick(float dt)
        {
            if (_catch.LocalCaught && !_ctWasCaught) _ctCatches++;
            _ctWasCaught = _catch.LocalCaught;
            if (_catch.LocalCaught) _ctCaughtOnce = true;
            if (_scene != "Scene" || _catch.LocalCaught) { _catchTestAccum = 0f; return; }
            if (_cfg.ReviveTest && (_ctCatches >= 2 || (_ctCaughtOnce && UnityEngine.Time.unscaledTime - _revivedAtQa < 20f) || (_ctCatches == 1 && _revivedAtQa < 0f))) return;   // QA: catch, revive, one more catch
            if (_sceneClock < _cfg.CatchTestAt) return;
            if (!_granny.HasGranny) return;

            _catchTestAccum += dt;
            if (_catchTestAccum < 1f) return;
            _catchTestAccum = 0f;

            var player = FindRoot("Player");
            if (player == null || !player.activeSelf) return;
            var cc = BodyOf(player);
            if (cc == null) return;

            try
            {
                var gp = _granny.Position;
                var dest = new Vector3(gp.x + 0.6f, gp.y + 0.02f, gp.z + 0.6f);
                bool wasEnabled = cc.enabled;
                cc.enabled = false;
                cc.transform.position = dest;
                cc.enabled = wasEnabled;
                LoggerUtil.Log($"COOP catchtest: moved the player onto Granny at {gp}");
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP catchtest FAILED: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // ---- QA-only: simulate the settings menu's pause ---------------------

        // A mod cannot reliably click the game's own settings button (the
        // canvas is il2cpp-owned and the button has no stable name), so the
        // test reproduces what the menu does to the world instead: one
        // Time.timeScale = 0 (plus AudioListener.pause) when it opens, another
        // when a tab is switched, and nothing else. That is the state the host
        // was in when the world stopped for the guest - see KeepWorldRunning,
        // which has to put it back every frame.
        private void PauseTestTick()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (_pauseTestStart <= 0f) _pauseTestStart = now;
            float el = now - _pauseTestStart;

            if (_pauseTestPhase == 0)
            {
                if (el < 60f || _net == null || !_net.Connected || _scene != "Scene") return;
                _pauseTestPhase = 1;
                SimulateMenuPause("first");
            }
            else if (_pauseTestPhase == 1)
            {
                if (el > 65f && !_pauseTestRepeated)
                {
                    _pauseTestRepeated = true;
                    SimulateMenuPause("second tab");
                }
                else if (el > 75f)
                {
                    _pauseTestPhase = 2;
                    LoggerUtil.Log($"COOP pausetest: 15 s after the pause timeScale={UnityEngine.Time.timeScale:0.00} " +
                                   $"audioPaused={UnityEngine.AudioListener.pause} restores={_pauseForces} " +
                                   $"granny={(_granny.HasGranny ? _granny.Position.ToString() : "none")}");
                }
            }
        }

        private void SimulateMenuPause(string which)
        {
            UnityEngine.Time.timeScale = 0f;
            UnityEngine.AudioListener.pause = true;
            LoggerUtil.Log($"COOP pausetest: {which} simulated menu pause (Time.timeScale=0, " +
                           $"audioPaused=true, granny={(_granny.HasGranny ? _granny.Position.ToString() : "none")})");
        }

        // ---- test harness: drive the menu without a human -------------------

        private void AutoPlayTick()
        {
            if (_scene != "Menu")
            {
                // Reset on every visit, not once per process: a test player that
                // gets caught drops back to the menu, and a soak that stopped
                // driving the menu there spent 25 of its 30 minutes on the menu
                // screen (soak-v046, 11:27:34 onward).
                _menuFrames = -1;
                _autoContinued = false;
                _afterClick = 0;
                return;
            }

            if (_menuFrames < 0)
            {
                _menuFrames = 0;
                return;
            }

            _menuFrames++;
            if (_menuFrames == 240)
            {
                ClickByPathPart("Play");
            }
            else if (_menuFrames > 240)
            {
                _afterClick++;
                if (_afterClick == 120 && !_autoContinued)
                {
                    _autoContinued = true;
                    ClickByPathPart("Continue");
                    LoggerUtil.Log("COOP autoplay: menu driven to the gameplay scene");
                }
                else if (_afterClick > 120 && _afterClick % 240 == 0)
                {
                    // The menu did not advance: try the pair again instead of
                    // sitting on it for the rest of the run.
                    _autoContinued = false;
                    _playTries++;
                    LoggerUtil.Log("COOP autoplay: menu still up, retry #" + _playTries);
                    ClickByPathPart("Play");
                }
            }
        }

        private void ClickByPathPart(string part)
        {
            try
            {
                var all = UnityEngine.Object.FindObjectsByType<UnityEngine.UI.Button>(
                    UnityEngine.FindObjectsInactive.Include, UnityEngine.FindObjectsSortMode.None);
                for (int i = 0; i < all.Length; i++)
                {
                    var b = all[i];
                    if (b == null) continue;
                    if (PathOf(b.transform).IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        LoggerUtil.Log($"COOP autoplay: invoking '{PathOf(b.transform)}'");
                        b.onClick.Invoke();
                        return;
                    }
                }
                LoggerUtil.Log($"COOP autoplay: no button matching '{part}'");
            }
            catch (Exception e)
            {
                LoggerUtil.Log($"COOP autoplay FAILED: {e.GetType().Name}: {e.Message}");
            }
        }

        private static string PathOf(Transform t)
        {
            var s = t.name;
            var p = t.parent;
            int guard = 0;
            while (p != null && guard++ < 12) { s = p.name + "/" + s; p = p.parent; }
            return s;
        }
    }
}
