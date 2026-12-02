using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GrannyCoop
{
    /// <summary>
    /// The other player as seen in this client's world. The game's Player prefab
    /// has no body mesh (first-person only, with a fake shadow), so the mod builds
    /// one. v0.17.0: a jointed human figure made of Unity primitives (HumanRig),
    /// animated in code: walk cycle from the peer's speed, crouch by bending the
    /// knees, head pitch from the peer's view, arms raised for held items. No
    /// collider anywhere: purely visual, it never pushes the local character or
    /// touches the game's physics.
    /// </summary>
    internal sealed class RemoteAvatar
    {
        private readonly string Name;

        /// <summary>v0.18.0: one avatar per other player.</summary>
        public byte Id { get; }
        public RemoteAvatar(byte id)
        {
            Id = id;
            Name = "GrannyCoop_RemotePlayer" + id;
        }

        /// <summary>v0.18.0: which light this end last dressed the avatar with
        /// (LightSourceSync), 255 = not yet.</summary>
        public byte LightShown = 255;

        // Standing height and the crouch height the capsule used to have on
        // screen before v0.7.0 (it sat half a metre into the floor, so what was
        // visible was a ~0.95 m stub; that stub is now the crouch pose).
        // v0.17.0 (size probe, build 26572705): the player's controller is
        // height 2.45 under a 1.548 world scale, i.e. ~3.79 tall, with the camera
        // ~3.76 above the floor. The figure is 3.9 so its eyes sit near there.
        private const float StandHeight = 3.9f;
        private const float CrouchHeight = 2.0f;

        // The "feet" the peer sends are the controller centre minus height/2
        // without the 1.548 scale, so they float (height/2 * 0.548 + half the
        // scaled skin width) = 0.71 above the floor. Granny's sight test and the
        // spectator camera are tuned to that point, so the wire value stays and
        // only the figure is dropped onto the floor.
        public const float FeetDrop = 0.71f;

        private GameObject _root;
        private Transform _hand;
        private Renderer _rend;
        private HumanRig _rig;
        private bool _remoteDead;
        private float _height = StandHeight;

        // The item the peer is holding (v0.7.0). The source is the peer's own
        // world model on this end, kept hidden by ItemSync; the clone is parented
        // to the avatar's hand so it follows without colliders or game scripts.
        private GameObject _heldSource;
        private GameObject _held;
        private string _heldName;

        public bool HasTarget { get; private set; }
        public Vector3 Target { get; private set; }
        public float TargetYaw { get; private set; }
        public float TargetPitch { get; private set; }
        /// <summary>v0.16.0: the peer's camera height above its feet.</summary>
        public float TargetCamOff { get; set; }
        /// <summary>v0.16.0: the item the peer holds (for the spectator's view model).</summary>
        public string HeldName => _heldName;
        public bool TargetCrouch { get; private set; }

        /// <summary>True when the avatar exists and a camera rendered it this frame.</summary>
        public bool IsVisible => _root != null && _root.activeSelf && _rend != null && _rend.isVisible;

        /// <summary>The spectator camera sits inside this avatar's head, so the
        /// body has to go while it is following. Set by CatchSync.</summary>
        public bool FirstPersonHidden { get; set; }

        /// <summary>v0.13.0: the peer is in a hiding spot (bed, coffin, car).</summary>
        public bool RemoteHidden { get; set; }

        // v0.17.0: the peer is under a bed - drawn lying face down, head at the
        // bed's hiding eye point, body stretched back under the bed.
        private bool _prone;
        private Vector3 _proneEye, _proneLook;
        private float _proneFloor;
        public bool Prone => _prone;

        public void SetProne(Vector3 eye, Vector3 look)
        {
            look.y = 0f;
            if (look.sqrMagnitude < 1e-4f) look = Vector3.forward;
            look.Normalize();
            if (_prone && (eye - _proneEye).sqrMagnitude < 1e-4f) return;
            _prone = true;
            _proneEye = eye;
            _proneLook = look;
            // The floor under the bed: the highest solid surface below the eye.
            _proneFloor = eye.y - 0.6f;
            try
            {
                float best = float.NegativeInfinity;
                foreach (var hit in Physics.RaycastAll(eye + Vector3.up * 0.05f, Vector3.down, 5f))
                    if (hit.collider != null && !hit.collider.isTrigger && hit.point.y > best) best = hit.point.y;
                if (!float.IsNegativeInfinity(best)) _proneFloor = best;
            }
            catch { }
            LoggerUtil.Log("COOP avatar" + Id + ": peer under a bed, eye " + eye + " floor " + _proneFloor.ToString("F2") + " looking " + look);
        }

        public void ClearProne()
        {
            if (!_prone) return;
            _prone = false;
            LoggerUtil.Log("COOP avatar" + Id + ": peer out from under the bed");
        }

        /// <summary>True while the peer reports itself dead. The body is with
        /// Granny (or in the bed), so the standing avatar is hidden until the
        /// peer announces it is alive again. Set by CatchSync.</summary>
        /// <summary>v0.19.0: colliders a ragdoll must not touch (the local player).</summary>
        public static Func<Collider[]> LocalColliders;
        private bool _ragTried;
        private float _ragAt;

        public bool RemoteDead
        {
            get => _remoteDead;
            set
            {
                if (value == _remoteDead) return;
                _remoteDead = value;
                if (!value) { try { _rig?.EndRagdoll(); } catch { } _ragTried = false; }
                if (value) { _deadAt = Target - Vector3.up * FeetDrop; _deadYaw = TargetYaw; }
                LoggerUtil.Log(value
                    ? "COOP avatar" + Id + ": the peer is dead, lying at " + _deadAt
                    : "COOP avatar" + Id + ": up again, the peer is alive");
            }
        }

        /// <summary>v0.12.0: what the peer holds in its left hand (LightSourceSync).</summary>
        public byte LightHeld { get; private set; }
        public bool LightKnown { get; private set; }

        public void SetTarget(byte flags, float x, float y, float z, float yaw, float pitch)
        {
            LightHeld = (flags & Protocol.FlagPlayerLantern) != 0 ? LightSourceSync.Lantern
                      : (flags & Protocol.FlagPlayerFlashlight) != 0 ? LightSourceSync.Flashlight
                      : LightSourceSync.None;
            LightKnown = true;
            HasTarget = (flags & Protocol.FlagPlayerValid) != 0;
            TargetCrouch = (flags & Protocol.FlagPlayerCrouch) != 0;
            bool down = (flags & Protocol.FlagPlayerDown) != 0;
            if (down && !TargetDown && Time.unscaledTime - _downStart > PlayerEvents.DownSec) _downStart = Time.unscaledTime;
            TargetDown = down;
            Target = new Vector3(x, y, z);
            TargetYaw = yaw;
            TargetPitch = pitch;
        }

        public void ClearTarget() => HasTarget = false;

        public void Tick(float dt, bool remoteInGameplayScene)
        {
            // v0.16.2: a dead peer lies where it fell (the game has no player
            // model; its ragdoll is colliders, a camera and a screen overlay).
            bool climbing = Time.unscaledTime - _climbStart < ClimbSec;
            bool visible = (HasTarget || RemoteDead || _prone || climbing) && remoteInGameplayScene && !FirstPersonHidden && !RemoteHidden;
            if (!visible)
            {
                if (_root != null) _root.SetActive(false);
                return;
            }

            if (_root == null) Create();

            if (!_root.activeSelf) _root.SetActive(true);
            ApplyDeadLook(RemoteDead);
            ShowHands(!RemoteDead && !_prone);
            if (_prone && !RemoteDead)
            {
                // Face down (the figure's up axis along the look, its front to
                // the floor), eyes at the hiding eye point, belly on the floor.
                var rot = Quaternion.LookRotation(_proneLook) * Quaternion.Euler(90f, 0f, 0f);
                var centre = _proneEye - _proneLook * (StandHeight * 0.43f);
                centre.y = _proneFloor + 0.27f;
                _root.transform.SetPositionAndRotation(centre, rot);
                if (!Mathf.Approximately(_height, StandHeight)) { _height = StandHeight; ApplyHeight(); }
                _rig?.PoseProne(dt);
                _lastPos = _root.transform.position;
                _speed = 0f;
                return;
            }
            if (RemoteDead)
            {
                // v0.19.0: falls as a ragdoll, frozen after a few seconds.
                if (_rig != null && !_ragTried)
                {
                    _ragTried = true;
                    try
                    {
                        var push = Quaternion.Euler(0f, _deadYaw, 0f) * new Vector3(0f, 0.5f, -2f);
                        _rig.StartRagdoll(push, LocalColliders?.Invoke());
                        _ragAt = Time.unscaledTime;
                        LoggerUtil.Log("COOP avatar" + Id + ": ragdoll");
                    }
                    catch (Exception e) { LoggerUtil.Log("COOP avatar" + Id + ": ragdoll FAILED: " + e.Message); try { _rig.EndRagdoll(); } catch { } }
                }
                if (_rig != null && _rig.Ragdolled)
                {
                    if (!_rig.RagdollFrozen && Time.unscaledTime - _ragAt > 4f)
                    {
                        _rig.FreezeRagdoll();
                        LoggerUtil.Log("COOP avatar" + Id + ": ragdoll frozen");
                    }
                    _speed = 0f;
                    return;   // physics has the body
                }
                float k = 1f - Mathf.Exp(-6f * dt);
                var lie = Quaternion.Euler(0f, _deadYaw, 0f) * Quaternion.Euler(90f, 0f, 0f);
                _root.transform.position = Vector3.Lerp(_root.transform.position, _deadAt + Vector3.up * (0.15f * HumanRig.Scale), k);
                _root.transform.rotation = Quaternion.Slerp(_root.transform.rotation, lie, k);
                _rig?.Pose(dt, 0f, 0f, 0f, false, false);
                _lastPos = _root.transform.position;
                _speed = 0f;
                return;
            }

            // v0.7.0: the peer reports its feet, so the capsule is centred half a
            // height above that point instead of being buried up to its waist.
            float want = TargetCrouch ? CrouchHeight : StandHeight;
            if (!Mathf.Approximately(_height, want))
            {
                _height = Mathf.Lerp(_height, want, 1f - Mathf.Exp(-10f * dt));
                if (Mathf.Abs(_height - want) < 0.01f) _height = want;
                ApplyHeight();
            }

            // v0.19.0: climbing through the window (the game moves the player in
            // one step; the figure climbs from the inside point to the outside one).
            if (climbing && _rig != null)
            {
                float u = Mathf.Clamp01((Time.unscaledTime - _climbStart) / ClimbSec);
                float s = u * u * (3f - 2f * u);
                var flat = _climbTo - _climbFrom; flat.y = 0f;
                var face = flat.sqrMagnitude > 1e-4f ? Quaternion.LookRotation(flat) : _root.transform.rotation;
                var at = Vector3.Lerp(_climbFrom, _climbTo, s) + Vector3.up * (Mathf.Sin(u * Mathf.PI) * 1.2f);
                if (!Mathf.Approximately(_height, CrouchHeight)) { _height = CrouchHeight; ApplyHeight(); }
                _root.transform.SetPositionAndRotation(at, face * Quaternion.Euler(Mathf.Sin(u * Mathf.PI) * 35f, 0f, 0f));
                _rig.Pose(dt, 1.2f, 1f, 30f, false, false);
                _lastPos = _root.transform.position;
                _speed = 0f;
                return;
            }

            float t = 1f - Mathf.Exp(-14f * dt);
            var q = Quaternion.Euler(0f, TargetYaw, 0f);

            // v0.19.0: a bad landing: falls on its back, then gets up.
            float downFor = Time.unscaledTime - _downStart;
            float tilt = 0f, downCrouch = -1f;
            if (downFor < PlayerEvents.DownSec)
            {
                if (downFor < 0.3f) tilt = Mathf.Lerp(0f, 80f, downFor / 0.3f);
                else if (downFor < 1.3f) tilt = 80f;
                else { float g = Mathf.Clamp01((downFor - 1.3f) / 1.4f); g = g * g * (3f - 2f * g); tilt = Mathf.Lerp(80f, 0f, g); }
                downCrouch = downFor < 1.3f ? 0.6f : Mathf.Lerp(1f, 0f, Mathf.Clamp01((downFor - 1.3f) / 1.6f));
            }
            var lean = q * Quaternion.Euler(-tilt, 0f, 0f);
            var feet = Target - Vector3.up * FeetDrop;
            var p = _root.transform.position;
            p = Vector3.Lerp(p, feet + lean * (Vector3.up * (_height * 0.5f)), t);
            _root.transform.position = p;
            _root.transform.rotation = tilt > 0.01f ? lean : Quaternion.Slerp(_root.transform.rotation, q, t);

            // Walk speed from the smoothed motion of the root (not the raw
            // network target, which arrives in steps). Signed along the facing
            // so walking backwards runs the cycle backwards.
            if (dt > 1e-4f)
            {
                var d = _root.transform.position - _lastPos; d.y = 0f;
                float raw = d.magnitude > 1.5f ? 0f : Mathf.Min(d.magnitude / dt, 4f);   // a jump is a teleport
                float sign = Vector3.Dot(d, _root.transform.forward) < -0.01f ? -1f : 1f;
                _speed = Mathf.Lerp(_speed, raw * sign, 1f - Mathf.Exp(-8f * dt));
            }
            _lastPos = _root.transform.position;
            if (_rig != null)
            {
                float crouch = Mathf.InverseLerp(StandHeight, CrouchHeight, _height);
                if (downCrouch >= 0f) crouch = Mathf.Max(crouch, downCrouch);
                _rig.Pose(dt, _speed, crouch, TargetPitch, _held != null, _light != null);
                // The anchors follow the posed hands; their rotation stays the
                // peer's facing (and pitch for a flashlight), as before.
                if (_hand != null) _hand.position = _rig.RightHand.position;
                if (_lhand != null) _lhand.position = _rig.LeftHand.position;
            }
            // A flashlight points where the peer looks; a lantern hangs.
            if (_lhand != null)
                _lhand.localRotation = Quaternion.Euler(_lhandAims ? TargetPitch : 0f, 0f, 0f);

            if (_held != null && _heldSource == null) ClearHeldItem();
        }

        private Vector3 _deadAt;
        private float _deadYaw;

        // v0.19.0: fall / get up, and the window climb.
        public bool TargetDown { get; private set; }
        private float _downStart = -99f;
        private const float ClimbSec = 1.6f;
        private float _climbStart = -99f;
        private Vector3 _climbFrom, _climbTo;

        public void Climb(Vector3 from, Vector3 to)
        {
            _climbFrom = from; _climbTo = to;
            _climbStart = Time.unscaledTime;
            LoggerUtil.Log("COOP avatar" + Id + ": climbs through the window " + from + " -> " + to);
        }
        private bool _deadLook;

        private Vector3 _lastPos;
        private float _speed;

        /// <summary>Lying: darker, nothing in the hands.</summary>
        private void ApplyDeadLook(bool dead)
        {
            if (dead == _deadLook) return;
            _deadLook = dead;
            try
            {
                _rig?.SetDead(dead);
            }
            catch { }
        }

        private bool _handsShown = true;

        /// <summary>Nothing in the hands while lying (dead or under a bed).</summary>
        private void ShowHands(bool on)
        {
            if (on == _handsShown) return;
            _handsShown = on;
            try
            {
                if (_hand != null) _hand.gameObject.SetActive(on);
                if (_lhand != null) _lhand.gameObject.SetActive(on);
            }
            catch { }
        }

        /// <summary>The root sits half the current height above the feet; the
        /// rig's feet go down by the same amount.</summary>
        private void ApplyHeight()
        {
            _rig?.SetFeet(-_height * 0.5f);
        }

        private void Create()
        {
            _root = new GameObject(Name);
            _root.transform.position = Target + Vector3.up * (_height * 0.5f - FeetDrop);
            _root.transform.rotation = Quaternion.Euler(0f, TargetYaw, 0f);
            _lastPos = _root.transform.position;
            _speed = 0f;

            try
            {
                _rig = new HumanRig(_root.transform);
                _rend = _rig.TorsoRenderer;
            }
            catch (System.Exception e)
            {
                LoggerUtil.Log("COOP avatar" + Id + ": human model FAILED, using a capsule: " + e.GetType().Name + ": " + e.Message);
                _rig = null;
                var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                body.name = "body";
                var col = body.GetComponent<Collider>();
                if (col != null) Object.Destroy(col);
                body.transform.SetParent(_root.transform, false);
                body.transform.localScale = new Vector3(0.6f, StandHeight / 2f, 0.6f);
                _rend = body.GetComponent<Renderer>();
            }

            var hand = new GameObject("hand");
            hand.transform.SetParent(_root.transform, false);
            hand.transform.localPosition = new Vector3(0.30f, _height * 0.10f, 0.40f);
            _hand = hand.transform;

            var lhand = new GameObject("lefthand");
            lhand.transform.SetParent(_root.transform, false);
            lhand.transform.localPosition = new Vector3(-0.30f, _height * 0.10f, 0.40f);
            _lhand = lhand.transform;

            ApplyHeight();
            if (_wantLightSrc != null) BuildLeftHand();

            LoggerUtil.Log($"COOP avatar{Id} created at feet {Target}, height {_height:0.00}, " +
                           (_rig != null ? $"human model ({_rig.PartCount} parts, shader {_rig.ShaderName})" : "capsule fallback"));
        }

        /// <summary>
        /// Show the item the peer picked up in the peer's hand (v0.7.0). The
        /// clone is visual only: colliders are disabled and the game's scripts
        /// are switched off, so it can never be picked up or move on its own.
        /// </summary>
        public void SetHeldItem(GameObject source, string itemName)
        {
            if (source == null) { ClearHeldItem(); return; }
            if (_held != null && _heldSource == source && _heldName == itemName) return;
            ClearHeldItem();
            _heldSource = source;
            _heldName = itemName;
            try
            {
                var worldScale = source.transform.lossyScale;
                _held = Object.Instantiate(source);
                _held.name = "GrannyCoop_Held_" + (itemName ?? "item");
                _held.SetActive(true);
                foreach (var c in _held.GetComponentsInChildren<Collider>(true)) c.enabled = false;
                foreach (var rb in _held.GetComponentsInChildren<Rigidbody>(true))
                {
                    rb.detectCollisions = false;
                    rb.isKinematic = true;
                }
                foreach (var mb in _held.GetComponentsInChildren<MonoBehaviour>(true))
                    if (mb != null) mb.enabled = false;

                _held.transform.SetParent(_hand, false);
                // The hand is unscaled, so the source's world scale is the local
                // scale that keeps the item its real size.
                _held.transform.localScale = worldScale;
                _held.transform.localRotation = Quaternion.identity;
                _held.transform.localPosition = Vector3.zero;
                var center = LocalCenter(_held);
                _held.transform.localPosition = -Vector3.Scale(center, worldScale);
                var rs = _held.GetComponentsInChildren<Renderer>(true);
                int on = 0;
                foreach (var r in rs) if (r != null && r.enabled && r.gameObject.activeInHierarchy) on++;
                var b = rs.Length > 0 ? rs[0].bounds : new Bounds();
                LoggerUtil.Log($"COOP avatar{Id}: peer holds {itemName ?? "?"} renderers={on}/{rs.Length} " +
                               $"active={_held.activeInHierarchy} scale={worldScale} at={_held.transform.position} " +
                               $"size={b.size} srcActive={source.activeInHierarchy}");
            }
            catch (System.Exception e)
            {
                LoggerUtil.Log("COOP avatar" + Id + " held item FAILED: " + e.GetType().Name + ": " + e.Message);
                _held = null;
            }
        }

        // ---- left hand: lantern / flashlight (v0.12.0) ------------------------

        private Transform _lhand;
        private bool _lhandAims;
        private GameObject _light;
        private GameObject _wantLightSrc;
        private bool _wantLightAims;

        /// <summary>Put a copy of this end's own in-hand light (model and Light)
        /// in the avatar's left hand; null empties it.</summary>
        public void SetLeftHand(GameObject source, bool aims)
        {
            _wantLightSrc = source;
            _wantLightAims = aims;
            if (_root == null) return;   // applied when the avatar is created
            BuildLeftHand();
        }

        private void BuildLeftHand()
        {
            if (_light != null) { try { Object.Destroy(_light); } catch { } _light = null; }
            var source = _wantLightSrc;
            _lhandAims = _wantLightAims;
            if (source == null || _lhand == null) return;
            try
            {
                var scale = source.transform.lossyScale;
                // The in-hand object is posed for the first-person camera; keep
                // that pose relative to the view, the left hand's rotation being
                // the peer's view (yaw + pitch).
                var rel = Quaternion.identity;
                var cam = Camera.main;
                if (cam != null) rel = Quaternion.Inverse(cam.transform.rotation) * source.transform.rotation;
                _light = Object.Instantiate(source);
                _light.name = "GrannyCoop_LeftHandLight";
                _light.SetActive(true);
                foreach (var c in _light.GetComponentsInChildren<Collider>(true)) c.enabled = false;
                foreach (var mb in _light.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    // Keep the flicker, it is what makes the lantern look alive.
                    string n = mb.GetIl2CppType().Name;
                    if (n.IndexOf("Flicker", System.StringComparison.OrdinalIgnoreCase) < 0) mb.enabled = false;
                }
                // The first-person copy may sit on a view-model layer; in the
                // world it must render and be lit like everything else.
                foreach (var t in _light.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = 0;
                int lights = 0;
                foreach (var l in _light.GetComponentsInChildren<Light>(true))
                {
                    l.gameObject.SetActive(true);
                    l.enabled = true;
                    lights++;
                }
                _light.transform.SetParent(_lhand, false);
                _light.transform.localScale = scale;
                _light.transform.localRotation = rel;
                // A flashlight: turn the copy so its spot light's own beam axis is
                // the left hand's forward, i.e. where the peer looks. The model's
                // axes are not the beam's (owner playtest: the beam pointed back).
                if (_lhandAims)
                {
                    Light spot = null;
                    foreach (var l in _light.GetComponentsInChildren<Light>(true))
                        if (l.type == LightType.Spot) { spot = l; break; }
                    if (spot != null)
                    {
                        var spotRel = Quaternion.Inverse(_light.transform.rotation) * spot.transform.rotation;
                        _light.transform.localRotation = Quaternion.Inverse(spotRel);
                        LoggerUtil.Log("COOP avatar" + Id + ": flashlight aligned to its beam, spotRel=" + spotRel.eulerAngles +
                                       " beam=" + spot.transform.forward + " hand=" + _lhand.forward);
                    }
                }
                _light.transform.localPosition = Vector3.zero;
                var rs = _light.GetComponentsInChildren<Renderer>(true);
                var b = rs.Length > 0 ? rs[0].bounds : new Bounds();
                for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
                LoggerUtil.Log("COOP avatar" + Id + ": left hand holds '" + source.name + "' lights=" + lights +
                               " scale=" + scale + " visible=" + (_root != null && _root.activeSelf) +
                               " renderers=" + rs.Length + " size=" + b.size + " rel=" + rel.eulerAngles);
            }
            catch (System.Exception e)
            {
                LoggerUtil.Log("COOP avatar" + Id + ": left hand FAILED: " + e.GetType().Name + ": " + e.Message);
                _light = null;
            }
        }

        public void ClearHeldItem()
        {
            if (_held != null)
            {
                LoggerUtil.Log($"COOP avatar{Id}: peer no longer holds {_heldName ?? "?"}");
                Object.Destroy(_held);
            }
            _held = null;
            _heldSource = null;
            _heldName = null;
        }

        /// <summary>Clear only if the avatar is showing this source: the peer
        /// may have dropped one item and picked up another, and the newer clone
        /// must not be thrown away by a late message for the older one.</summary>
        /// <summary>v0.15.0: clear by item name - with ItemSync no longer owning
        /// world objects, the drop message has no source object to match.</summary>
        public void ClearHeldItemNamed(string itemName)
        {
            if (_held != null && _heldName == itemName) ClearHeldItem();
        }

        public void ClearHeldItem(GameObject source)
        {
            if (source == null) { ClearHeldItem(); return; }
            if (_heldSource != source) return;
            ClearHeldItem();
        }

        /// <summary>Centre of the clone's renderers, in the clone's own space.</summary>
        private static Vector3 LocalCenter(GameObject go)
        {
            var rs = go.GetComponentsInChildren<Renderer>();
            if (rs.Length == 0) return Vector3.zero;
            var b = rs[0].bounds;
            for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
            return go.transform.InverseTransformPoint(b.center);
        }

        // ---- QA: a camera in front of the avatar (v0.17.0) ---------------------

        private Camera _qaCam;
        private Vector3 _qaDir;

        /// <summary>QA only (--coop-avatarcam): render this end's screen from 2.4 m
        /// in front of the avatar (the direction it faced when the camera was made),
        /// with a lamp, so screenshots show the model in the dark house.</summary>
        public void QaCamTick()
        {
            if (_root == null || !_root.activeInHierarchy || RemoteDead) return;
            var centre = _root.transform.position + Vector3.up * 0.05f;
            if (_prone && _qaCam != null)
            {
                // Low, so the bed frame does not hide the body: 3 s in front of
                // the bed, then 3 s from the side, alternating.
                bool side = ((int)(Time.unscaledTime / 3f) & 1) == 1;
                var right = Vector3.Cross(Vector3.up, _proneLook);
                var p2 = side ? centre + right * 3.2f : _proneEye + _proneLook * 3.0f;
                p2.y = _proneFloor + 0.45f;
                _qaCam.transform.position = p2;
                _qaCam.transform.rotation = Quaternion.LookRotation((side ? centre : _proneEye) - p2);
                return;
            }
            if (_qaCam == null)
            {
                var go = new GameObject("GrannyCoop_QaAvatarCam");
                _qaCam = go.AddComponent<Camera>();
                _qaCam.depth = 100f;
                _qaCam.nearClipPlane = 0.05f;
                _qaCam.fieldOfView = 60f;
                var lamp = go.AddComponent<Light>();
                lamp.type = LightType.Point;
                lamp.range = 8f;
                lamp.intensity = 2.5f;
                _qaDir = _root.transform.forward; _qaDir.y = 0f; _qaDir.Normalize();
                LoggerUtil.Log("COOP avatar" + Id + " QA cam: on, looking back along " + (-_qaDir));
            }
            var pos = centre + _qaDir * 5f + Vector3.up * 0.7f;
            _qaCam.transform.position = pos;
            _qaCam.transform.rotation = Quaternion.LookRotation(centre - pos);
        }

        public void Destroy()
        {
            ClearHeldItem();
            if (_root != null) Object.Destroy(_root);
            _root = null;
            _rig = null;
            _hand = null;
            _lhand = null;
            _light = null;
            _rend = null;
            _remoteDead = false;
            _prone = false;
            _handsShown = true;
            HasTarget = false;
            _height = StandHeight;
            LightShown = 255;
            _ragTried = false;
        }
    }
}
