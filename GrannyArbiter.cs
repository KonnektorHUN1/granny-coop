using System;
using Il2Cpp;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// Host only (v0.9.0): lets the host's Granny chase the guest.
    ///
    /// How the game's AI picks a victim (ISIL of build 26572705, Unity
    /// 6000.0.68f1, see NOTES): sight is <c>grannySeePlayerTrigger</c>, a trigger
    /// in front of her that sets <c>EnemyAIGranny.seePlayer</c> while anything
    /// tagged "Player" is inside it. <c>followPlayer()</c> then writes
    /// <c>target = player</c> and the NavMeshAgent walks to <c>target</c>.
    /// <c>distance</c> (which decides the attack) is measured from her eye to
    /// <c>playerPos</c>.
    ///
    /// The guest has no body on the host, so on its own she can never see or
    /// follow it. This class does the same inside-the-trigger test for the guest
    /// avatar and, while the guest is the player she should go for, points
    /// <c>player</c> at a proxy that follows the guest. <c>playerPos</c> stays the
    /// host's own, so the host's game never runs its catch on the guest's behalf
    /// (that would kill the host); the guest's own client, whose local AI sees
    /// the guest and now has Granny really arriving, plays the catch.
    /// </summary>
    internal sealed class GrannyArbiter
    {
        private EnemyAIGranny _ai;
        private EnemyEye _eye;
        private Transform _eyeT;
        private float _seeRange;
        private float _seeAngle;
        private int _layerMask;
        private Transform _origPlayer;
        private Transform _origPlayerPos;
        private Transform _proxyEye;
        private GameObject _proxy;
        private float _holdUntil;
        private float _logAccum;
        private float _diagAccum;
        private float _deadDiag;
        private bool _bound;

        public bool FocusGuest => _focus != HostFocus;
        public bool HostDead { get; private set; }

        /// <summary>v0.10.0, host: the host was caught and the day end is held.
        /// In single player Granny stays in her catch state until the new day;
        /// here she has to go back to the house for the guest.</summary>
        public void FreeGrannyAfterCatch(EnemyAIGranny ai)
        {
            if (ai == null) return;
            try
            {
                var nav = ai.navComponent;
                LoggerUtil.Log("COOP arbiter: freeing Granny after the host's catch: pos=" + ai.transform.position +
                               " caught=" + ai.playerGetCaught + " attacking=" + ai.attackingPlayer +
                               " hunt=" + ai.huntPlayer + " follow=" + ai.grannyIsFollow +
                               " nav=" + (nav != null ? (nav.enabled + "/stopped=" + nav.isStopped) : "-") +
                               " aiEnabled=" + ai.enabled);
                // Her catch coroutine is still running and waits for the new
                // day; it would keep the agent stopped. End it.
                ai.StopAllCoroutines();
                ai.playerGetCaught = false;
                ai.attackingPlayer = false;
                ai.GrannyGonnaSmack = false;
                ai.playerNearGranny = false;
                ai.seePlayer = false;
                ai.huntPlayer = false;
                ai.grannyIsFollow = false;
                if (!ai.enabled) ai.enabled = true;
                float speedBefore = nav != null ? nav.speed : -1f;
                if (nav != null)
                {
                    if (!nav.enabled) nav.enabled = true;
                    if (nav.isOnNavMesh) nav.isStopped = false;
                    // Her catch coroutine sets the agent speed for the grab
                    // and only the new day sets it back.
                    nav.speed = ai.walkSpeed > 0.1f ? ai.walkSpeed : 1.5f;
                }
                try
                {
                    var anim = ai.animationHolder != null ? ai.animationHolder.GetComponent<Animation>() : null;
                    if (anim != null) anim.CrossFade("Walk");
                }
                catch { }
                ai.newNav();
                LoggerUtil.Log("COOP arbiter: Granny freed, agent speed " + speedBefore.ToString("F2") + " -> " +
                               (nav != null ? nav.speed.ToString("F2") : "-") + " walkSpeed=" + ai.walkSpeed +
                               " target='" + (ai.target != null ? ai.target.name : "-") + "'");
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP arbiter: freeing Granny FAILED: " + e.GetType().Name + ": " + e.Message);
            }
        }
        public int Switches { get; private set; }
        public bool GuestSeen { get; private set; }
        public bool HostSeen { get; private set; }

        private const float Hold = 4f;   // seconds a focus is kept once chosen
        // v0.17.1 (player report: once she spotted the guest she ignored the
        // host and "knew where the guest was all the time"). The proxy used to
        // follow the guest live forever. Now it only follows while she sees
        // the guest (plus a short grace for a flickering line of sight), then
        // stays at the last place she saw them; after LoseSec unseen she gives
        // up and patrols again, as she does when she loses a player.
        private const float SightGrace = 0.75f;
        private const float LoseSec = 5f;
        private const float NoticeDist = 3f;  // a host this close is noticed even unseen
        public int GuestLost { get; private set; }

        public void Reset()
        {
            Release("reset");
            if (_proxy != null) { try { UnityEngine.Object.Destroy(_proxy); } catch { } }
            _proxy = null;
            _ai = null;
            _eye = null; _eyeT = null;
            _origPlayer = null;
            _bound = false;
            _lastSeen.Clear();
            _lastFeet.Clear();
        }

        private bool Bind(EnemyAIGranny ai)
        {
            if (_bound && _ai == ai) return true;
            _ai = ai;
            _bound = false;
            try
            {
                _origPlayer = ai.player;
                _origPlayerPos = ai.playerPos;
                // Sight is EnemyEye (ISIL, build 26572705): angle to the eye's
                // forward under SeeAngle, distance under seeRange, then a
                // Linecast on layerMask that must reach the player itself.
                // v0.20.0: her own eye first (each Granny copy has one).
                var eyes = UnityEngine.Object.FindObjectsByType<EnemyEye>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None);
                _eye = null;
                try { _eye = ai.gameObject.GetComponentInChildren<EnemyEye>(true); } catch { }
                if (_eye == null)
                    foreach (var e in eyes) { try { if (e != null && !GrannyCrowd.IsExtra(e.gameObject.GetComponentInParent<EnemyAIGranny>())) { _eye = e; break; } } catch { } }
                if (_eye == null && eyes.Length > 0) _eye = eyes[0];
                if (_eye != null)
                {
                    _eyeT = _eye.myTransform != null ? _eye.myTransform : _eye.transform;
                    _seeRange = _eye.seeRange;
                    _seeAngle = _eye.SeeAngle;
                    _layerMask = _eye.layerMask.value;
                }
                if (_proxy == null)
                {
                    _proxy = new GameObject("GrannyCoop_GuestTarget");
                    var eye = new GameObject("eye");
                    eye.transform.SetParent(_proxy.transform, false);
                    eye.transform.localPosition = new Vector3(0f, 1.6f, 0f);
                    _proxyEye = eye.transform;
                }
                _bound = _origPlayer != null && _eye != null;
                string eyeTarget = "-";
                try { if (_eye != null && _eye.target != null) eyeTarget = _eye.target.name; } catch { }
                LoggerUtil.Log("COOP arbiter: bound player='" + (_origPlayer != null ? _origPlayer.name : "-") +
                               "' playerPos='" + (ai.playerPos != null ? ai.playerPos.name : "-") +
                               "' eyes=" + eyes.Length + " eye='" + (_eyeT != null ? _eyeT.name : "-") +
                               "' seeRange=" + _seeRange + " seeAngle=" + _seeAngle +
                               " layerMask=0x" + _layerMask.ToString("X") + " eyeTarget='" + eyeTarget + "'");
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP arbiter bind FAILED: " + e.GetType().Name + ": " + e.Message);
            }
            return _bound;
        }

        /// <summary>EnemyEye's test for a body standing at <paramref name="feet"/>:
        /// head or hips within range and angle, and nothing on the eye's layer
        /// mask in between (the guest has no collider here, so a clear line is
        /// the equivalent of the game's "the ray hit the player").</summary>
        private bool InSight(Vector3 feet)
        {
            if (_eye == null || _eyeT == null) return false;
            try { if (!_eye.isActiveAndEnabled) return false; } catch { return false; }
            return Sees(feet + Vector3.up * 1.6f) || Sees(feet + Vector3.up * 0.9f);
        }

        private bool Sees(Vector3 p)
        {
            try
            {
                var from = _eyeT.position;
                var d = p - from;
                if (d.magnitude > _seeRange) return false;
                if (Vector3.Angle(d, _eyeT.forward) > _seeAngle) return false;
                return !Physics.Linecast(from, p, _layerMask);
            }
            catch { return false; }
        }

        /// <summary>v0.18.0: one guest as the arbiter needs it.</summary>
        public struct Guest
        {
            public byte Id;
            public RemoteAvatar Avatar;
            public bool Alive;
            public bool Hidden;
        }

        private const byte HostFocus = 255;
        private byte _focus = HostFocus;    // whom she goes for: HostFocus or a guest id
        private readonly System.Collections.Generic.Dictionary<byte, float> _lastSeen =
            new System.Collections.Generic.Dictionary<byte, float>();
        private readonly System.Collections.Generic.Dictionary<byte, Vector3> _lastFeet =
            new System.Collections.Generic.Dictionary<byte, Vector3>();
        public byte FocusId => _focus;

        private float LastSeen(byte id) => _lastSeen.TryGetValue(id, out var t) ? t : -999f;

        /// <summary>Once per frame on the host, before the AI's FixedUpdate.</summary>
        public void Tick(float dt, EnemyAIGranny ai, GameObject hostPlayer,
                         System.Collections.Generic.List<Guest> guests, bool hostDead = false)
        {
            if (ai == null) return;
            if (!Bind(ai)) return;
            // v0.20.0: the eye's settings live (a fresh Granny copy's eye sets its
            // mask in its own first frame, after we bound it).
            try { if (_eye != null) { _layerMask = _eye.layerMask.value; _seeRange = _eye.seeRange; _seeAngle = _eye.SeeAngle; } } catch { }
            if (_killUntil > 0f) { TickKill(); if (Killing) return; }

            float now = Time.time;
            var gp = ai.transform.position;

            // Who can she see? A guest counts while it is alive, has a pose and
            // is not in a hiding spot; the test is EnemyEye's own (see InSight).
            bool anySeen = false;
            Guest focused = default; bool focusOk = false;
            Guest nearestSeen = default; float nearestD = float.MaxValue; bool haveSeen = false;
            if (guests != null && hostPlayer != null)
            {
                foreach (var g in guests)
                {
                    bool ok = g.Avatar != null && g.Avatar.HasTarget && g.Alive;
                    if (!ok) continue;
                    var feet = g.Avatar.Target;
                    _lastFeet[g.Id] = feet;
                    bool seen = !g.Hidden && InSight(feet);
                    if (seen)
                    {
                        _lastSeen[g.Id] = now;
                        anySeen = true;
                        float d = (feet - gp).sqrMagnitude;
                        if (d < nearestD) { nearestD = d; nearestSeen = g; haveSeen = true; }
                    }
                    if (g.Id == _focus) { focused = g; focusOk = true; }
                }
            }
            GuestSeen = anySeen;
            bool focusSeen = focusOk && now - LastSeen(_focus) < 0.01f;

            // The proxy is where she BELIEVES the guest she chases is (v0.17.1):
            // live while seen (plus a short grace), frozen at the last sighting.
            if (_proxy != null && focusOk && (focusSeen || now - LastSeen(_focus) < SightGrace))
            {
                _proxy.transform.position = focused.Avatar.Target;
                _proxy.transform.rotation = Quaternion.Euler(0f, focused.Avatar.TargetYaw, 0f);
            }

            // QA: while the host is dead, say whether she is going anywhere.
            if (hostDead)
            {
                _deadDiag += dt;
                if (_deadDiag >= 3f)
                {
                    _deadDiag = 0f;
                    try
                    {
                        var nav = ai.navComponent;
                        LoggerUtil.Log("COOP arbiter dead-diag: pos=" + ai.transform.position +
                                       " target='" + (ai.target != null ? ai.target.name : "-") + "'" +
                                       " nav=" + (nav != null ? ("en=" + nav.enabled + " stop=" + nav.isStopped +
                                           " speed=" + nav.speed.ToString("F1") + " path=" + nav.hasPath +
                                           " rem=" + nav.remainingDistance.ToString("F1") + " vel=" + nav.velocity.magnitude.ToString("F2") +
                                           " dest=" + nav.destination) : "-") +
                                       " caught=" + ai.playerGetCaught + " attack=" + ai.attackingPlayer +
                                       " see=" + ai.seePlayer + " hunt=" + ai.huntPlayer + " moving=" + ai.GrannyMoving +
                                       " wpStop=" + ai.waypointStop + " aiEn=" + ai.enabled);
                    }
                    catch (Exception e) { LoggerUtil.Log("COOP arbiter dead-diag FAILED: " + e.Message); }
                }
            }

            // QA: when a guest is near her, say what the sight test saw.
            _diagAccum += dt;
            if (guests != null && _diagAccum >= 2f && _eyeT != null)
            {
                _diagAccum = 0f;
                foreach (var g in guests)
                {
                    if (g.Avatar == null || !g.Avatar.HasTarget || !g.Alive) continue;
                    var feet = g.Avatar.Target;
                    float d = Vector3.Distance(feet, gp);
                    if (d >= 12f) continue;
                    try
                    {
                        var head = feet + Vector3.up * 1.6f;
                        var dir = head - _eyeT.position;
                        RaycastHit hit;
                        bool blocked = Physics.Linecast(_eyeT.position, head, out hit, _layerMask);
                        string what = blocked && hit.collider != null ? hit.collider.name : "no";
                        LoggerUtil.Log("COOP arbiter diag: guest" + g.Id + " dist=" + d.ToString("F1") +
                                       " seen=" + (now - LastSeen(g.Id) < 0.01f) +
                                       " eyeDist=" + dir.magnitude.ToString("F1") + "/" + _seeRange +
                                       " angle=" + Vector3.Angle(dir, _eyeT.forward).ToString("F0") + "/" + _seeAngle +
                                       " blocked=" + what + " hostSeen=" + HostSeen +
                                       " seePlayer=" + ai.seePlayer + " focus=" + FocusName(_focus));
                    }
                    catch (Exception e) { LoggerUtil.Log("COOP arbiter diag FAILED: " + e.Message); }
                }
            }
            HostSeen = !hostDead && hostPlayer != null && hostPlayer.activeInHierarchy &&
                       (InSight(hostPlayer.transform.position) || SeesHostBody(hostPlayer, ai));
            HostDead = hostDead;

            // Granny stunned, frozen or busy with a catch: leave the game alone.
            bool busy;
            try { busy = (!hostDead && ai.playerGetCaught) || ai.hitByArrow || ai.hitByGun || ai.hitByCar || ai.freeze || ai.hitByPepperStart; }
            catch { busy = true; }

            byte want = _focus;
            bool lost = false;
            float unseen = _focus == HostFocus ? 0f : now - LastSeen(_focus);
            float hostD = hostPlayer != null ? (hostPlayer.transform.position - gp).sqrMagnitude : float.MaxValue;
            if (busy)
                want = HostFocus;
            else if (_focus != HostFocus && !focusOk)
                want = HostFocus;   // the guest she chased died, hid for good or left
            else if (haveSeen || HostSeen)
            {
                // Somebody is in sight: the nearest one she can see.
                byte nearest = haveSeen && (!HostSeen || nearestD < hostD) ? nearestSeen.Id : HostFocus;
                bool currentInSight = _focus == HostFocus ? HostSeen : focusSeen;
                if (currentInSight)
                {
                    if (now >= _holdUntil) want = nearest;
                }
                else if (_focus == HostFocus)
                    want = haveSeen ? nearestSeen.Id : HostFocus;   // the host is out of sight, a guest is not
                else if (now >= _holdUntil || unseen > 1f)
                    want = nearest;   // her guest is out of sight, someone else is not
            }
            else if (_focus != HostFocus && unseen >= LoseSec) { want = HostFocus; lost = true; }
            else if (hostDead && now >= _holdUntil) want = HostFocus;

            if (want != _focus)
            {
                _focus = want;
                _holdUntil = now + Hold;
                Switches++;
                if (want != HostFocus && _proxy != null && _lastFeet.TryGetValue(want, out var at))
                    _proxy.transform.position = at;
                LoggerUtil.Log("COOP arbiter: focus -> " + FocusName(want) + (lost ? " (lost the guest)" : "") +
                               " (guestSeen=" + GuestSeen + " hostSeen=" + HostSeen + " granny=" + gp + ")");
                if (lost) LoseGuest(ai);
            }

            try
            {
                // The host is dead and waiting (v0.10.0): its body must not be
                // seen or measured, so the eye's verdict on it is replaced by
                // the guests' and the attack distance is taken to the proxy.
                if (hostDead)
                {
                    ai.seePlayer = GuestSeen;
                    // Still walking to the host's body: pick a waypoint instead.
                    if (_focus == HostFocus && ai.target == _origPlayer && !ai.playerGetCaught)
                    {
                        _renavAccum += dt;
                        if (_renavAccum >= 1f)
                        {
                            _renavAccum = 0f;
                            ai.GrannyGonnaSmack = false;
                            ai.playerNearGranny = false;
                            ai.newNav();
                        }
                    }
                    if (_proxyEye != null && ai.playerPos != _proxyEye) ai.playerPos = _proxyEye;
                }
                else if (_origPlayerPos != null && ai.playerPos != _origPlayerPos)
                    ai.playerPos = _origPlayerPos;

                if (_focus != HostFocus)
                {
                    if (ai.player != _proxy.transform) ai.player = _proxy.transform;
                    // The trigger only fires for real "Player" bodies; report
                    // the guest the way it would.
                    if (now - LastSeen(_focus) < 0.01f) ai.seePlayer = true;
                }
                else if (ai.player != _origPlayer && _origPlayer != null)
                {
                    ai.player = _origPlayer;
                    // A target still pointing at the proxy would keep her walking
                    // to the guest after the focus went back.
                    if (ai.target == _proxy.transform) ai.target = _origPlayer;
                }
            }
            catch (Exception e)
            {
                _logAccum += dt;
                if (_logAccum > 5f) { _logAccum = 0f; LoggerUtil.Log("COOP arbiter write FAILED: " + e.GetType().Name + ": " + e.Message); }
            }
        }

        private static string FocusName(byte f) => f == HostFocus ? "host" : "guest" + f;

        /// <summary>v0.17.1: the host's body as the game's trigger would see it:
        /// the controller's head/centre in sight, or standing right next to her.</summary>
        private bool SeesHostBody(GameObject hostPlayer, EnemyAIGranny ai)
        {
            try
            {
                var cc = hostPlayer.GetComponentInChildren<CharacterController>();
                Vector3 centre = cc != null ? cc.transform.TransformPoint(cc.center) : hostPlayer.transform.position;
                var flat = centre - ai.transform.position; flat.y = 0f;
                if (flat.magnitude < NoticeDist && Mathf.Abs(centre.y - ai.transform.position.y) < 3f) return true;
                if (_eye == null || _eyeT == null || !_eye.isActiveAndEnabled) return false;
                float half = cc != null ? cc.height * 0.5f * cc.transform.lossyScale.y : 1.5f;
                return SeesBody(centre, hostPlayer.transform) || SeesBody(centre + Vector3.up * half * 0.8f, hostPlayer.transform);
            }
            catch { return false; }
        }

        /// <summary>Like Sees, but a ray stopped by the host's own collider is
        /// a sighting (that is what EnemyEye's ray hitting the player means).</summary>
        private bool SeesBody(Vector3 p, Transform body)
        {
            try
            {
                var from = _eyeT.position;
                var d = p - from;
                if (d.magnitude > _seeRange) return false;
                if (Vector3.Angle(d, _eyeT.forward) > _seeAngle) return false;
                RaycastHit hit;
                if (!Physics.Linecast(from, p, out hit, _layerMask)) return true;
                return hit.collider != null && hit.collider.transform.IsChildOf(body);
            }
            catch { return false; }
        }

        /// <summary>v0.17.1: she lost the guest. Like losing a player in single
        /// player: stop the chase and pick a waypoint, without being handed the
        /// host's position either.</summary>
        private void LoseGuest(EnemyAIGranny ai)
        {
            GuestLost++;
            try
            {
                if (_origPlayer != null && ai.player != _origPlayer) ai.player = _origPlayer;
                ai.seePlayer = false;
                ai.huntPlayer = false;
                ai.grannyIsFollow = false;
                ai.GrannyGonnaSmack = false;
                ai.playerNearGranny = false;
                ai.newNav();
                LoggerUtil.Log("COOP arbiter: lost the guest, patrolling (target='" +
                               (ai.target != null ? ai.target.name : "-") + "')");
            }
            catch (Exception e) { LoggerUtil.Log("COOP arbiter: lose-guest FAILED: " + e.GetType().Name + ": " + e.Message); }
        }

        /// <summary>The guest was caught on its own client: drop it and let
        /// Granny lose interest, as she does after a catch in single player.</summary>
        /// <summary>v0.16.0: seconds Granny stays on a caught player (her grab and
        /// the death animation) before she hunts again. Owner playtest: she
        /// snapped back and went for the next player at once.</summary>
        public const float KillSec = 9f;
        private float _killUntil;
        public bool Killing => Time.unscaledTime < _killUntil;

        public void OnGuestCaught(byte id)
        {
            if (_ai == null) return;
            bool wasFocus = _focus == id;
            if (wasFocus) Release("guest" + id + " caught");
            else if (_focus != HostFocus) return;   // she is busy with the other guest
            if (_proxy != null && _lastFeet.TryGetValue(id, out var at)) _proxy.transform.position = at;
            _killUntil = Time.unscaledTime + KillSec;
            try
            {
                // Stand over the guest and strike, the way she does in her own catch.
                _ai.seePlayer = false;
                _ai.huntPlayer = false;
                _ai.grannyIsFollow = false;
                var nav = _ai.navComponent;
                if (nav != null && nav.enabled && nav.isOnNavMesh) { nav.isStopped = true; nav.velocity = Vector3.zero; }
                if (_proxy != null)
                {
                    var d = _proxy.transform.position - _ai.transform.position; d.y = 0f;
                    if (d.sqrMagnitude > 0.01f) _ai.transform.rotation = Quaternion.LookRotation(d);
                }
                var anim = _ai.animationHolder != null ? _ai.animationHolder.GetComponent<Animation>() : null;
                if (anim != null) anim.CrossFade("Hit");
                LoggerUtil.Log("COOP arbiter: Granny finishes guest" + id + " (" + KillSec + " s)" + (wasFocus ? "" : " (was not chasing)"));
            }
            catch (Exception e) { LoggerUtil.Log("COOP arbiter kill hold FAILED: " + e.GetType().Name + ": " + e.Message); }
        }

        private void TickKill()
        {
            if (_ai == null || _killUntil <= 0f) return;
            if (Time.unscaledTime < _killUntil)
            {
                try
                {
                    var nav = _ai.navComponent;
                    if (nav != null && nav.enabled && nav.isOnNavMesh) { nav.isStopped = true; nav.velocity = Vector3.zero; }
                    _ai.seePlayer = false;
                }
                catch { }
                // v0.19.2 (owner report: for the others she just stood in front of
                // the caught player): her own catch plays Hit (2.4 s), then
                // pepperHit; hold those against her AI, and guests copy them.
                float into = KillSec - (_killUntil - Time.unscaledTime);
                GrannySync.ForceHost(_ai, into < 2.3f ? "Hit" : "pepperHit");
                return;
            }
            _killUntil = 0f;
            GrannySync.ForceHost(_ai, null);
            try
            {
                var nav = _ai.navComponent;
                if (nav != null && nav.enabled && nav.isOnNavMesh) nav.isStopped = false;
                _ai.attackingPlayer = false;
                _ai.huntPlayer = false;
                var anim = _ai.animationHolder != null ? _ai.animationHolder.GetComponent<Animation>() : null;
                if (anim != null) anim.CrossFade("Walk");
                _ai.newNav();
                LoggerUtil.Log("COOP arbiter: kill over, Granny hunts again");
            }
            catch (Exception e) { LoggerUtil.Log("COOP arbiter kill release FAILED: " + e.Message); }
        }

        private void Release(string why)
        {
            if (_ai == null) { _focus = HostFocus; return; }
            try
            {
                if (_origPlayer != null)
                {
                    if (_ai.player != _origPlayer) _ai.player = _origPlayer;
                    if (_proxy != null && _ai.target == _proxy.transform) _ai.target = _origPlayer;
                }
            }
            catch { }
            if (_focus != HostFocus) LoggerUtil.Log("COOP arbiter: focus -> host (" + why + ")");
            _focus = HostFocus;
        }

        // ---- the dead host's body (v0.10.0) -----------------------------------
        //
        // Her own trigger (EnemyAIGranny.OnTriggerStay) sets target = player for
        // anything tagged "Player", and the host's body lies next to her after
        // the grab, so she kept "catching" it and stood still. While the host
        // is dead and waiting, its body is not a Player for anyone.
        private System.Collections.Generic.List<KeyValuePair> _untagged =
            new System.Collections.Generic.List<KeyValuePair>();
        private struct KeyValuePair { public GameObject Go; public string Tag; }
        private float _renavAccum;

        public void HideDeadHost(GameObject hostPlayer)
        {
            if (_untagged.Count > 0 || hostPlayer == null) return;
            try
            {
                foreach (var t in hostPlayer.GetComponentsInChildren<Transform>(true))
                {
                    var go = t.gameObject;
                    if (go.CompareTag("Player"))
                    {
                        _untagged.Add(new KeyValuePair { Go = go, Tag = "Player" });
                        go.tag = "Untagged";
                    }
                }
                LoggerUtil.Log("COOP arbiter: dead host body untagged (" + _untagged.Count + " objects)");
            }
            catch (Exception e) { LoggerUtil.Log("COOP arbiter: untag FAILED: " + e.Message); }
        }

        public void RestoreHostTags()
        {
            if (_untagged.Count == 0) return;
            int n = 0;
            foreach (var kv in _untagged)
            {
                try { if (kv.Go != null) { kv.Go.tag = kv.Tag; n++; } } catch { }
            }
            _untagged.Clear();
            LoggerUtil.Log("COOP arbiter: host body tags restored (" + n + ")");
        }

        public string Status()
        {
            return "arb=" + (_bound ? FocusName(_focus) : "-") + (HostDead ? "(hostDead)" : "") +
                   " arbSw=" + Switches + " arbLost=" + GuestLost + " gSeen=" + (GuestSeen ? 1 : 0) + " hSeen=" + (HostSeen ? 1 : 0);
        }
    }
}
