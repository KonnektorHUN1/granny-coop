using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// Catch/death sync and the post-death spectator view.
    ///
    /// The game's catch state lives on the scene's playerCaught component: five
    /// booleans, one per way the player can be taken (Granny grabs you, a spider
    /// bites you, you explode, you fall, Mom Spider eats you). This polls them,
    /// sends an edge message when the local player is caught or gets up again,
    /// and, while the local player is caught, puts a camera at the other
    /// player's head so the dead player keeps watching instead of the game's
    /// death camera.
    ///
    /// The spectator camera is applied in LateUpdate: the game's own camera
    /// scripts move their cameras in Update, so writing the transform later in
    /// the frame is what keeps the view on the survivor.
    /// </summary>
    internal sealed class CatchSync
    {
        public const byte CauseNone = 0;
        public const byte CauseGranny = 1;
        public const byte CauseSpider = 2;
        public const byte CauseExplode = 3;
        public const byte CauseFall = 4;
        public const byte CauseMomSpider = 5;

        private const float EyeHeight = 1.55f;
        private const float BindIntervalSec = 1f;
        private const float PollIntervalSec = 0.1f;

        // playerCaught's flags are an edge: they drop about a second after the
        // grab, while the death sequence runs on. Granny then carries the body
        // to the bed before playerDead.startEndScene runs, which was ~30 s
        // later in the QA runs. Stay dead until the end sequence is over and
        // the flags have been clear for this long, so the spectator view
        // covers the grab, the carry and the game-over screen.
        private const float DeathHoldSec = 45f;

        // The game revives the player in place (the Player root goes active
        // again and play continues) well before 45 s: 26 s after the grab in
        // the QA run. Coming back is the signal that the death is over, so if
        // the root had gone inactive while we were dead and is active again,
        // stop spectating after this grace instead of holding the full 45 s.
        private const float ReviveGraceSec = 2f;

        private playerCaught _caught;
        private playerDead _dead;
        private UnityEngine.GameObject _player;
        private bool _readFailed;

        private bool _known;
        private bool _localCaught;
        private byte _cause;
        private bool _sawInactive;
        private float _reviveAccum;

        // v0.18.0: every other player's last catch edge, by player id.
        private readonly Dictionary<byte, byte> _remote = new Dictionary<byte, byte>();   // id -> cause (CauseNone = alive)
        private readonly HashSet<byte> _remoteCaughtIds = new HashSet<byte>();
        // Whom the spectator view follows (v0.18.0: a living teammate, switchable).
        private byte _specId = 255;
        private byte _specLogged = 255;
        public byte SpectateId => _specId;

        private float _bindAccum;
        private float _pollAccum;
        private float _logAccum;
        private float _aliveAccum;

        private bool _endSeq;
        private bool _endSeqLogged;

        // Death overlay (black fade / blood), hidden only while spectating.
        private UnityEngine.UI.Image _blackScreen;
        private bool _overlayWasEnabled;
        private bool _overlayHidden;
        private bool _overlayLogged;

        // Spectator camera. _camT is the transform we write; _ownCam is only
        // created when the scene has no active camera at all (the death
        // sequence can switch the player camera off).
        private Camera _cam;
        private Transform _camT;
        private GameObject _ownCam;
        private bool _usingOwnCam;
        private bool _camSaved;
        private Vector3 _camSavedLocalPos;
        private Quaternion _camSavedLocalRot;
        private string _camName = "-";
        private bool _camLogged;

        private Vector3 _pos;
        private bool _posKnown;
        private Transform _hands;
        private Vector3 _applyPos;
        private Quaternion _applyRot;
        private bool _apply;

        // Last pose received for the peer. The peer's Player root goes inactive
        // for a moment during its own catch/death sequence, and the state packet
        // then carries no transform (FlagPlayerValid is unset), which used to
        // stop the spectator camera at the very moment it was needed. Keep the
        // last pose and follow that until a live one arrives again.
        private bool _seenTarget;
        private Vector3 _lastTarget;
        private float _lastYaw;
        private float _lastPitch;

        /// <summary>v0.10.0: the game's day end is held by DeathHold while a
        /// teammate is alive; the local player stays dead for all of it.</summary>
        public bool DayHeld;
        public float HeldFor;

        public bool LocalCaught => _localCaught;
        public bool RemoteKnown(byte id) => _remote.ContainsKey(id);
        public bool RemoteCaught(byte id) => _remoteCaughtIds.Contains(id);
        /// <summary>Every one of these players is known to be caught (and there is one).</summary>
        public bool AllCaught(IEnumerable<byte> ids)
        {
            int n = 0;
            foreach (var id in ids) { n++; if (!_remoteCaughtIds.Contains(id)) return false; }
            return n > 0;
        }
        public bool AnyRemoteCaught => _remoteCaughtIds.Count > 0;
        /// <summary>A player left the session: forget its state.</summary>
        public void Forget(byte id) { _remote.Remove(id); _remoteCaughtIds.Remove(id); if (_specId == id) _specId = 255; }

        /// <summary>True while the game's game-over sequence runs; the pause
        /// override leaves timeScale alone then (v0.7.0).</summary>
        public bool EndSequence => _endSeq;
        public bool Spectating { get; private set; }
        public bool Bound => _caught != null;

        public string CauseName => _cause == CauseNone
            ? (_localCaught ? "dead" : "none")
            : CauseNameOf(_cause);
        public string StatusText
        {
            get
            {
                var sb = new System.Text.StringBuilder();
                foreach (var kv in _remote)
                    sb.Append(sb.Length > 0 ? "," : "").Append(kv.Key).Append(':')
                      .Append(_remoteCaughtIds.Contains(kv.Key) ? CauseNameOf(kv.Value) : "alive");
                return "catch=" + (LocalCaught ? CauseName : "alive") + " rcatch=" + (sb.Length > 0 ? sb.ToString() : "?") +
                       " spec=" + (Spectating ? _specId.ToString() : "no") + " cam='" + _camName + "'";
            }
        }

        private RemoteAvatar _specAvatar;

        /// <summary>v0.19.0: the hiding view of a hidden player (HideSync), so the
        /// spectator sees what they see instead of a figure outside the bed.</summary>
        public Func<byte, Transform> HiddenView;

        // v0.19.0: the house's lights fade with the distance to one camera
        // (LightCullerWithFade_CustomCamera.targetCamera, the player's camera).
        // A spectator camera far from the dead body left the rest of the house
        // black (owner report: "the whole map black sometimes, upstairs").
        private readonly List<KeyValuePair<LightCullerWithFade_CustomCamera, Camera>> _culls =
            new List<KeyValuePair<LightCullerWithFade_CustomCamera, Camera>>();
        private Camera _cullCam;
        private Transform _hvLogged;

        private void RetargetLights(Camera cam)
        {
            if (cam == null || cam == _cullCam) return;
            RestoreLights();
            _cullCam = cam;
            try
            {
                foreach (var c in UnityEngine.Object.FindObjectsByType<LightCullerWithFade_CustomCamera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (c == null) continue;
                    _culls.Add(new KeyValuePair<LightCullerWithFade_CustomCamera, Camera>(c, c.targetCamera));
                    c.targetCamera = cam;
                }
                LoggerUtil.Log("COOP spectate: " + _culls.Count + " light cullers follow the spectator camera");
            }
            catch (Exception e) { LoggerUtil.Log("COOP spectate: light retarget FAILED: " + e.Message); }
        }

        private void RestoreLights()
        {
            foreach (var kv in _culls) { try { if (kv.Key != null) kv.Key.targetCamera = kv.Value; } catch { } }
            _culls.Clear();
            _cullCam = null;
        }

        /// <summary>v0.18.0: the living teammate to watch. Keeps the current one
        /// while it is alive; otherwise the first living one that has a pose.</summary>
        private RemoteAvatar PickSpectate(IReadOnlyDictionary<byte, RemoteAvatar> avatars)
        {
            if (avatars == null || avatars.Count == 0) return null;
            if (_specId != 255 && avatars.TryGetValue(_specId, out var cur) && !RemoteCaught(_specId)) return cur;
            foreach (var kv in avatars)
                if (!RemoteCaught(kv.Key) && kv.Value.HasTarget) { SwitchTo(kv.Key); return kv.Value; }
            foreach (var kv in avatars)
                if (!RemoteCaught(kv.Key)) { SwitchTo(kv.Key); return kv.Value; }
            // Everyone else is dead too: stay on whoever we watched.
            return _specId != 255 && avatars.TryGetValue(_specId, out var last) ? last : null;
        }

        private void SwitchTo(byte id)
        {
            if (id == _specId) return;
            if (_specAvatar != null && _specAvatar.FirstPersonHidden) _specAvatar.FirstPersonHidden = false;
            _specId = id;
            _seenTarget = false;
            _posKnown = false;
        }

        /// <summary>v0.18.0: watch the next living teammate (mouse click while dead).</summary>
        public void NextTarget(IReadOnlyDictionary<byte, RemoteAvatar> avatars)
        {
            if (avatars == null) return;
            var ids = new List<byte>();
            foreach (var kv in avatars) if (!RemoteCaught(kv.Key)) ids.Add(kv.Key);
            if (ids.Count < 2) return;
            int i = ids.IndexOf(_specId);
            SwitchTo(ids[(i + 1) % ids.Count]);
            LoggerUtil.Log("COOP spectate: switched to player " + _specId);
        }

        public void Tick(float dt, GameObject player, IReadOnlyDictionary<byte, RemoteAvatar> avatars, bool inScene,
                         bool forceSpectate, bool connected, Action<byte, byte> send)
        {
            if (!inScene)
            {
                _seenTarget = false;
                StopSpectating(_specAvatar);
                return;
            }

            _player = player;

            // A player's body is with Granny while it is dead, so its standing
            // avatar is hidden; a fresh Catch edge brings it back.
            if (avatars != null)
                foreach (var kv in avatars) kv.Value.RemoteDead = RemoteCaught(kv.Key);

            var remote = PickSpectate(avatars);
            if (remote != _specAvatar)
            {
                if (_specAvatar != null && _specAvatar.FirstPersonHidden) _specAvatar.FirstPersonHidden = false;
                _specAvatar = remote;
            }

            if (_caught == null || _dead == null)
            {
                _bindAccum += dt;
                if (_bindAccum >= BindIntervalSec)
                {
                    _bindAccum = 0f;
                    TryBind(player);
                }
            }

            if (_caught != null)
            {
                _pollAccum += dt;
                if (_pollAccum >= PollIntervalSec)
                {
                    _pollAccum = 0f;
                    Poll(connected ? send : null);
                }
            }

            if (remote != null && remote.HasTarget)
            {
                _seenTarget = true;
                _lastTarget = remote.Target;
                _lastYaw = remote.TargetYaw;
                _lastPitch = remote.TargetPitch;
            }
            else if (!connected)
            {
                _seenTarget = false;
            }

            // v0.10.0: the game's own grab and ragdoll play first; the view
            // switches to the teammate only once the day end is being held,
            // at the point where the game would have faded out.
            bool want = ((_localCaught && DayHeld && HeldFor >= DeathHold.GrabSec) || forceSpectate) &&
                        connected && remote != null && _seenTarget;
            if (want) Spectate(dt, remote);
            else StopSpectating(remote);
        }

        /// <summary>
        /// Called from LateUpdate so the transform write lands after the game's
        /// own camera controllers.
        /// </summary>
        public void ApplyLate()
        {
            if (!_apply || _camT == null) return;
            _apply = false;
            try
            {
                _camT.SetPositionAndRotation(_applyPos, _applyRot);
                // The view model (HandHoldObjects: items, lantern, flashlight)
                // copies the camera in its own script; keep it on the spectator
                // camera so the teammate's hands are where theirs are.
                if (_hands == null) { var h = GameObject.Find("HandHoldObjects"); if (h != null) _hands = h.transform; }
                if (_hands != null) _hands.SetPositionAndRotation(_applyPos, _applyRot);
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP spectate: camera write failed: " + e.GetType().Name + ": " + e.Message);
                _apply = false;
            }
        }

        public void OnMessage(MsgReader r)
        {
            byte id = r.From;
            byte alive = r.Byte();
            byte cause = r.Byte();
            bool caught = alive == 0;
            if (_remote.ContainsKey(id) && caught == RemoteCaught(id)) return;

            _remote[id] = caught ? cause : CauseNone;
            if (caught) _remoteCaughtIds.Add(id); else _remoteCaughtIds.Remove(id);
            LoggerUtil.Log(caught
                ? "COOP catch: player " + id + " caught (" + CauseNameOf(cause) + ")"
                : "COOP catch: player " + id + " is alive again");
        }

        /// <summary>Re-announce our state after a (re)connect: the peer may have
        /// missed the edge that happened before it was listening.</summary>
        public void Resend(Action<byte, byte> send)
        {
            if (send == null || !_known || _caught == null) return;
            if (_localCaught) send(0, _cause);
        }

        /// <summary>v0.15.0: both states, every 5 s - a lost edge would leave the
        /// peer waiting for a teammate who is not dead (or never noticing one).</summary>
        /// <summary>v0.16.0: the teammate revived us.</summary>
        public void ForceAlive(Action<byte, byte> send)
        {
            if (!_localCaught) return;
            _localCaught = false;
            _aliveAccum = 0f; _reviveAccum = 0f; _sawInactive = false;
            LoggerUtil.Log("COOP catch: revived by the teammate, local player is alive again");
            send?.Invoke(1, _cause);
            _cause = CauseNone;
        }

        public void Refresh(Action<byte, byte> send)
        {
            if (send == null || !_known || _caught == null) return;
            send(_localCaught ? (byte)0 : (byte)1, _localCaught ? _cause : CauseNone);
        }

        public void Reset(Action<byte, byte> send = null)
        {
            // A scene change ends whatever death was running here: the new
            // scene's player is alive. Tell the peer, or it would keep this
            // player's avatar hidden until its own next scene change.
            if (_known && _localCaught)
            {
                LoggerUtil.Log("COOP catch: scene change ends the death, local player is alive again");
                send?.Invoke(1, _cause);
            }

            StopSpectating(null);
            _caught = null;
            _dead = null;
            _player = null;
            _readFailed = false;
            _known = false;
            _localCaught = false;
            _cause = CauseNone;
            _sawInactive = false;
            _reviveAccum = 0f;
            _remote.Clear();
            _remoteCaughtIds.Clear();
            _specId = 255;
            _specAvatar = null;
            _bindAccum = 0f;
            _pollAccum = 0f;
            _logAccum = 0f;
            _aliveAccum = 0f;
            _endSeq = false;
            _endSeqLogged = false;
            _blackScreen = null;
            _overlayWasEnabled = false;
            _overlayHidden = false;
            _overlayLogged = false;
            _cam = null;
            _camT = null;
            _ownCam = null;
            _usingOwnCam = false;
            _camSaved = false;
            _camName = "-";
            _camLogged = false;
            _seenTarget = false;
            _lastTarget = Vector3.zero;
            _lastYaw = 0f;
            _lastPitch = 0f;
        }

        // ---- catch state ----------------------------------------------------

        private void TryBind(GameObject player)
        {
            if (_caught == null)
            {
                try
                {
                    if (player != null)
                        _caught = player.GetComponentInChildren<playerCaught>(true);

                    if (_caught == null)
                    {
                        // Fallback: the component may sit on a manager root rather
                        // than under Player.
                        var all = UnityEngine.Object.FindObjectsByType<playerCaught>(
                            FindObjectsInactive.Include, FindObjectsSortMode.None);
                        if (all != null && all.Length > 0) _caught = all[0];
                    }

                    if (_caught != null)
                        LoggerUtil.Log($"COOP catch: bound playerCaught on '{_caught.gameObject.name}'");
                }
                catch (Exception e)
                {
                    LoggerUtil.Log("COOP catch bind FAILED: " + e.GetType().Name + ": " + e.Message);
                }
            }

            // playerDead runs the game-over sequence; its endSceneRunning flags
            // outlast playerCaught's, which is what the death view hangs on.
            if (_dead == null)
            {
                try
                {
                    if (player != null)
                        _dead = player.GetComponentInChildren<playerDead>(true);

                    if (_dead == null)
                    {
                        var all = UnityEngine.Object.FindObjectsByType<playerDead>(
                            FindObjectsInactive.Include, FindObjectsSortMode.None);
                        if (all != null && all.Length > 0) _dead = all[0];
                    }

                    if (_dead != null)
                        LoggerUtil.Log($"COOP death: bound playerDead on '{_dead.gameObject.name}'" +
                                       $" end=({_dead.endSceneRunning},{_dead.endSceneRunning2},{_dead.endSceneRunning3})");
                }
                catch (Exception e)
                {
                    LoggerUtil.Log("COOP death bind FAILED: " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        /// <summary>True while the Player root is active. The game deactivates it
        /// for the death sequence and activates it again on the revive.</summary>
        private bool PlayerActive()
        {
            try
            {
                return _player != null && _player.activeSelf;
            }
            catch
            {
                _player = null;
                return false;
            }
        }

        /// <summary>True while the game's death/game-over sequence is running.</summary>
        private bool ReadEndSeq()
        {
            if (_dead == null) return false;
            try
            {
                bool on = _dead.endSceneRunning || _dead.endSceneRunning2 || _dead.endSceneRunning3;
                if (on != _endSeq || !_endSeqLogged)
                {
                    _endSeq = on;
                    _endSeqLogged = true;
                    LoggerUtil.Log(on
                        ? "COOP death: game-over sequence running"
                        : "COOP death: game-over sequence finished");
                }
                return on;
            }
            catch (Exception e)
            {
                _dead = null;
                LoggerUtil.Log("COOP death read FAILED: " + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        private void Poll(Action<byte, byte> send)
        {
            byte cause = CauseNone;
            bool caught;
            try
            {
                if (_caught.grannyTakePlayer) cause = CauseGranny;
                else if (_caught.spiderBitePlayer) cause = CauseSpider;
                else if (_caught.explodingPlayer) cause = CauseExplode;
                else if (_caught.playerFallDead) cause = CauseFall;
                else if (_caught.momSpiderEat) cause = CauseMomSpider;
                caught = cause != CauseNone;
            }
            catch (Exception e)
            {
                if (!_readFailed)
                {
                    _readFailed = true;
                    LoggerUtil.Log("COOP catch read FAILED: " + e.GetType().Name + ": " + e.Message);
                }
                _caught = null;
                return;
            }

            bool endSeq = ReadEndSeq();
            bool deadNow = caught || endSeq;
            bool playerActive = PlayerActive();
            if (!playerActive) _sawInactive = true;

            if (!_known)
            {
                _known = true;
                _localCaught = deadNow;
                _cause = caught ? cause : CauseNone;
                if (deadNow)
                {
                    LoggerUtil.Log($"COOP catch: local player is already caught ({CauseNameOf(_cause)})");
                    send?.Invoke(0, _cause);
                }
                return;
            }

            if (deadNow)
            {
                _aliveAccum = 0f;
                if (_localCaught) return;

                _localCaught = true;
                _sawInactive = !playerActive;
                _reviveAccum = 0f;
                _cause = caught ? cause : CauseNone;
                LoggerUtil.Log(caught
                    ? $"COOP catch: local player caught ({CauseNameOf(cause)})"
                    : "COOP catch: local death sequence started");
                send?.Invoke(0, _cause);
                return;
            }

            if (!_localCaught) return;

            // Waiting for the teammate: the game's flags dropped long ago, but
            // the player is dead until the held day end runs (v0.10.0).
            if (DayHeld)
            {
                _aliveAccum = 0f;
                _reviveAccum = 0f;
                return;
            }

            // Flags and end scene are both clear. Two ways out:
            //  - the game put the player back in play (the root was inactive
            //    while we were dead and is active again) -> the death is over;
            //  - otherwise wait out the hold, so a grab whose end scene has not
            //    started yet is not mistaken for a revive.
            if (playerActive) _reviveAccum += PollIntervalSec;
            else _reviveAccum = 0f;

            bool revived = _sawInactive && _reviveAccum >= ReviveGraceSec;
            _aliveAccum += PollIntervalSec;
            if (!revived && _aliveAccum < DeathHoldSec) return;

            _aliveAccum = 0f;
            _reviveAccum = 0f;
            _sawInactive = false;
            _localCaught = false;
            LoggerUtil.Log(revived
                ? "COOP catch: local player is alive again"
                : "COOP catch: death hold expired, local player is alive again");
            send?.Invoke(1, _cause);
            _cause = CauseNone;
        }

        /// <summary>
        /// The game's death screen is screen-space UI and would draw over the
        /// spectator camera, so hide the black fade (and the blood overlay)
        /// while the local player is dead. Re-applied every poll because the
        /// sequence can switch it back on.
        /// </summary>
        private void HideDeathOverlay()
        {
            if (_dead == null) return;
            try
            {
                if (_blackScreen == null) _blackScreen = _dead.blackScreenTexture;
                if (_blackScreen != null && _blackScreen.enabled)
                {
                    if (!_overlayHidden) _overlayWasEnabled = true;
                    _overlayHidden = true;
                    _blackScreen.enabled = false;
                }

                var blood = _dead.bloodscreenEnd;
                if (blood != null && blood.activeSelf)
                {
                    blood.SetActive(false);
                    _overlayHidden = true;
                }

                if (_overlayHidden && !_overlayLogged)
                {
                    _overlayLogged = true;
                    LoggerUtil.Log("COOP death: hid the death overlay so the spectator view is visible");
                }
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP death: overlay hide FAILED: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private void RestoreDeathOverlay()
        {
            if (!_overlayHidden) return;
            _overlayHidden = false;
            _overlayLogged = false;
            try
            {
                if (_blackScreen != null && _overlayWasEnabled) _blackScreen.enabled = true;
            }
            catch (Exception) { }
            _overlayWasEnabled = false;
        }

        private static string CauseNameOf(byte cause)
        {
            switch (cause)
            {
                case CauseGranny: return "granny";
                case CauseSpider: return "spider";
                case CauseExplode: return "explode";
                case CauseFall: return "fall";
                case CauseMomSpider: return "momspider";
                default: return "none";
            }
        }

        // ---- spectator camera ----------------------------------------------

        private void Spectate(float dt, RemoteAvatar remote)
        {
            if (!Spectating)
            {
                Spectating = true;
                _posKnown = false;
                _camLogged = false;
                LoggerUtil.Log(_localCaught
                    ? "COOP spectate: watching player " + _specId
                    : "COOP spectate: forced follow (QA)");
                _specLogged = _specId;
            }
            else if (_specLogged != _specId)
            {
                _specLogged = _specId;
                LoggerUtil.Log("COOP spectate: now watching player " + _specId);
            }

            if (!remote.FirstPersonHidden) remote.FirstPersonHidden = true;
            if (_localCaught) HideDeathOverlay();

            var cam = EnsureCam();
            if (cam == null) return;
            RetargetLights(cam);

            // v0.19.0: a hidden teammate: their hiding view.
            Transform hv = null;
            try { hv = HiddenView?.Invoke(_specId); } catch { }
            if (hv != null)
            {
                if (_hvLogged != hv) { _hvLogged = hv; LoggerUtil.Log("COOP spectate: hidden view '" + hv.name + "' at " + hv.position + " with cam '" + _camName + "' near=" + cam.nearClipPlane + " mask=0x" + cam.cullingMask.ToString("X")); }
                try
                {
                    _pos = hv.position; _posKnown = true;
                    _applyPos = hv.position; _applyRot = hv.rotation; _apply = true;
                }
                catch { }
                return;
            }

            // The remote state is the body pivot; a first-person view sits at
            // the other player's eye height. Snap on a teleport (bed, car,
            // scene change) instead of gliding across the map. While the peer's
            // Player root is briefly inactive the live target is gone, so the
            // last pose is used and the view holds still instead of stopping.
            Vector3 targetPos;
            float yaw, pitch;
            if (remote.HasTarget)
            {
                targetPos = remote.Target;
                yaw = remote.TargetYaw;
                pitch = remote.TargetPitch;
            }
            else
            {
                targetPos = _lastTarget;
                yaw = _lastYaw;
                pitch = _lastPitch;
            }

            // v0.16.0: the teammate's own eye height (crouch, head bob), not a
            // fixed one, so the view is their POV.
            float eye = remote.TargetCamOff > 0.3f && remote.TargetCamOff < 4f ? remote.TargetCamOff : EyeHeight;
            var target = targetPos + new Vector3(0f, eye, 0f);
            if (!_posKnown || Vector3.Distance(target, _pos) > 8f)
            {
                _pos = target;
                _posKnown = true;
            }
            else
            {
                _pos = Vector3.Lerp(_pos, target, 1f - Mathf.Exp(-25f * dt));
            }

            _applyPos = _pos;
            _applyRot = Quaternion.Euler(pitch, yaw, 0f);
            _apply = true;

            _logAccum += dt;
            if (_logAccum >= 1f)
            {
                _logAccum = 0f;
                LoggerUtil.Log($"COOP spectate: cam='{_camName}' at {Fmt(_pos)} " +
                               $"target={Fmt(targetPos)} yaw={yaw:F1} pitch={pitch:F1}" +
                               (remote.HasTarget ? "" : " (last known)"));
            }
        }

        private Camera EnsureCam()
        {
            if (_cam != null && _cam.enabled && _cam.gameObject.activeSelf)
                return _cam;

            // Prefer a camera that is already rendering the scene: its layers,
            // culling mask and post effects are the game's own.
            _cam = Camera.main;
            if (_cam != null && !_cam.enabled)
                _cam = null;

            if (_cam == null)
            {
                try
                {
                    var all = UnityEngine.Object.FindObjectsByType<Camera>(
                        FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i] != null && all[i].enabled)
                        {
                            _cam = all[i];
                            break;
                        }
                    }
                }
                catch (Exception) { }
            }

            if (_cam != null && !_usingOwnCam)
            {
                var t = _cam.transform;
                if (t != _camT)
                {
                    // The previous camera went away (the death sequence swaps
                    // cameras); give it its transform back before taking this one.
                    RestoreSavedCam();
                    _camT = t;
                    _camSaved = true;
                    _camSavedLocalPos = t.localPosition;
                    _camSavedLocalRot = t.localRotation;
                }
                _camName = _cam.gameObject.name;
                LogCam();
                return _cam;
            }

            // Nothing is rendering: make our own. The game's death sequence can
            // deactivate the player camera, and then there is no camera to
            // borrow.
            if (_ownCam == null)
            {
                RestoreSavedCam();
                _camT = null;
                try
                {
                    _ownCam = new GameObject("GrannyCoop_SpectatorCam");
                    _cam = _ownCam.AddComponent<Camera>();
                    _cam.depth = 100f;
                    _cam.nearClipPlane = 0.05f;
                    _usingOwnCam = true;
                    _camT = _ownCam.transform;
                    _camName = "GrannyCoop_SpectatorCam";
                    LoggerUtil.Log("COOP spectate: no active camera, created GrannyCoop_SpectatorCam");
                }
                catch (Exception e)
                {
                    LoggerUtil.Log("COOP spectate: own camera FAILED: " + e.GetType().Name + ": " + e.Message);
                    _ownCam = null;
                    _cam = null;
                    return null;
                }
            }
            else
            {
                _ownCam.SetActive(true);
                _cam = _ownCam.GetComponent<Camera>();
                _camT = _ownCam.transform;
            }

            LogCam();
            return _cam;
        }

        private void LogCam()
        {
            if (_camLogged) return;
            _camLogged = true;
            LoggerUtil.Log($"COOP spectate: using camera '{_camName}'");
        }

        private void StopSpectating(RemoteAvatar remote)
        {
            if (!Spectating)
            {
                // A reset/destroy can drop the avatar flag without a session.
                if (remote != null && remote.FirstPersonHidden) remote.FirstPersonHidden = false;
                return;
            }

            Spectating = false;
            _apply = false;
            _posKnown = false;
            _logAccum = 0f;
            RestoreDeathOverlay();
            RestoreLights();

            if (remote != null && remote.FirstPersonHidden) remote.FirstPersonHidden = false;

            if (_usingOwnCam)
            {
                try { if (_ownCam != null) _ownCam.SetActive(false); }
                catch (Exception) { }
            }
            else if (_camT != null && _camSaved)
            {
                // Put the game's camera back where we found it; its controller
                // takes over again from there.
                RestoreSavedCam();
            }

            _camSaved = false;
            _cam = null;
            _camT = null;
            _camName = "-";
            _camLogged = false;
            LoggerUtil.Log("COOP spectate: stopped");
        }

        private void RestoreSavedCam()
        {
            if (_camT == null || !_camSaved) return;
            try { _camT.localPosition = _camSavedLocalPos; _camT.localRotation = _camSavedLocalRot; }
            catch (Exception) { }
            _camSaved = false;
        }

        private static string Fmt(Vector3 v) => $"({v.x:F1},{v.y:F1},{v.z:F1})";
    }
}
