using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// The other player as seen in this client's world. The game's Player prefab
    /// has no body mesh (first-person only, with a fake shadow), so v1 draws a
    /// neutral capsule with a nose cube and no collider: purely visual, it never
    /// pushes the local character or touches the game's physics.
    /// </summary>
    internal sealed class RemoteAvatar
    {
        private const string Name = "GrannyCoop_RemotePlayer";

        // Standing height and the crouch height the capsule used to have on
        // screen before v0.7.0 (it sat half a metre into the floor, so what was
        // visible was a ~0.95 m stub; that stub is now the crouch pose).
        private const float StandHeight = 1.85f;
        private const float CrouchHeight = 0.95f;

        // The capsule primitive is 2 units tall, so its y scale is height / 2
        // and its centre sits half a height above the reported feet position.
        private const float BaseCapsuleHeight = 2f;

        private GameObject _root;
        private Transform _body;
        private Transform _nose;
        private Transform _hand;
        private Renderer _rend;
        private Material _material;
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
        /// capsule and nose have to go while it is following. Set by CatchSync.</summary>
        public bool FirstPersonHidden { get; set; }

        /// <summary>v0.13.0: the peer is in a hiding spot (bed, coffin, car).</summary>
        public bool RemoteHidden { get; set; }

        /// <summary>True while the peer reports itself dead. The body is with
        /// Granny (or in the bed), so the standing avatar is hidden until the
        /// peer announces it is alive again. Set by CatchSync.</summary>
        public bool RemoteDead
        {
            get => _remoteDead;
            set
            {
                if (value == _remoteDead) return;
                _remoteDead = value;
                if (value) { _deadAt = Target; _deadYaw = TargetYaw; }
                LoggerUtil.Log(value
                    ? "COOP avatar: the peer is dead, lying at " + _deadAt
                    : "COOP avatar: up again, the peer is alive");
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
            Target = new Vector3(x, y, z);
            TargetYaw = yaw;
            TargetPitch = pitch;
        }

        public void ClearTarget() => HasTarget = false;

        public void Tick(float dt, bool remoteInGameplayScene)
        {
            // v0.16.2: a dead peer lies where it fell (the game has no player
            // model; its ragdoll is colliders, a camera and a screen overlay).
            bool visible = (HasTarget || RemoteDead) && remoteInGameplayScene && !FirstPersonHidden && !RemoteHidden;
            if (!visible)
            {
                if (_root != null) _root.SetActive(false);
                return;
            }

            if (_root == null) Create();

            if (!_root.activeSelf) _root.SetActive(true);
            ApplyDeadLook(RemoteDead);
            if (RemoteDead)
            {
                float k = 1f - Mathf.Exp(-6f * dt);
                var lie = Quaternion.Euler(0f, _deadYaw, 0f) * Quaternion.Euler(90f, 0f, 0f);
                _root.transform.position = Vector3.Lerp(_root.transform.position, _deadAt + Vector3.up * 0.3f, k);
                _root.transform.rotation = Quaternion.Slerp(_root.transform.rotation, lie, k);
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

            float t = 1f - Mathf.Exp(-14f * dt);
            var p = _root.transform.position;
            p = Vector3.Lerp(p, Target + Vector3.up * (_height * 0.5f), t);
            _root.transform.position = p;

            var q = Quaternion.Euler(0f, TargetYaw, 0f);
            _root.transform.rotation = Quaternion.Slerp(_root.transform.rotation, q, t);

            if (_nose != null)
                _nose.localRotation = Quaternion.Euler(TargetPitch, 0f, 0f);
            // A flashlight points where the peer looks; a lantern hangs.
            if (_lhand != null)
                _lhand.localRotation = Quaternion.Euler(_lhandAims ? TargetPitch : 0f, 0f, 0f);

            if (_held != null && _heldSource == null) ClearHeldItem();
        }

        private Vector3 _deadAt;
        private float _deadYaw;
        private bool _deadLook;

        /// <summary>Lying: darker, nothing in the hands.</summary>
        private void ApplyDeadLook(bool dead)
        {
            if (dead == _deadLook) return;
            _deadLook = dead;
            try
            {
                if (_material != null && _material.HasProperty("_Color"))
                    _material.color = dead ? new Color(0.35f, 0.08f, 0.08f, 1f) : new Color(0.25f, 0.65f, 1f, 1f);
                if (_hand != null) _hand.gameObject.SetActive(!dead);
                if (_lhand != null) _lhand.gameObject.SetActive(!dead);
                if (_nose != null) _nose.gameObject.SetActive(!dead);
            }
            catch { }
        }

        /// <summary>Height of the capsule in metres; the root is at its centre.</summary>
        private void ApplyHeight()
        {
            if (_body != null)
                _body.localScale = new Vector3(0.6f, _height / BaseCapsuleHeight, 0.6f);
            if (_nose != null)
                _nose.localPosition = new Vector3(0f, _height * 0.82f, 0.30f);
            if (_hand != null)
                // The root is the capsule centre (feet + h/2), so +0.1h puts the
                // anchor at ~0.6h above the feet: hand height, in front and to
                // the right. 0.60h from the centre was above the head.
                _hand.localPosition = new Vector3(0.30f, _height * 0.10f, 0.40f);
            if (_lhand != null)
                _lhand.localPosition = new Vector3(-0.30f, _height * 0.10f, 0.40f);
        }

        private void Create()
        {
            // An empty root at the capsule's centre, so scaling the body does not
            // also scale the nose and the hand anchor.
            _root = new GameObject(Name);
            _root.transform.position = Target + Vector3.up * (_height * 0.5f);
            _root.transform.rotation = Quaternion.Euler(0f, TargetYaw, 0f);

            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            body.name = "body";
            var col = body.GetComponent<Collider>();
            if (col != null) Object.Destroy(col);
            body.transform.SetParent(_root.transform, false);
            _body = body.transform;
            _rend = body.GetComponent<Renderer>();

            var nose = GameObject.CreatePrimitive(PrimitiveType.Cube);
            nose.name = "nose";
            var ncol = nose.GetComponent<Collider>();
            if (ncol != null) Object.Destroy(ncol);
            nose.transform.SetParent(_root.transform, false);
            nose.transform.localScale = new Vector3(0.18f, 0.14f, 0.30f);
            _nose = nose.transform;

            var hand = new GameObject("hand");
            hand.transform.SetParent(_root.transform, false);
            _hand = hand.transform;

            var lhand = new GameObject("lefthand");
            lhand.transform.SetParent(_root.transform, false);
            _lhand = lhand.transform;

            ApplyHeight();
            Tint(new Color(0.25f, 0.65f, 1f, 1f), body.GetComponent<Renderer>());
            if (_wantLightSrc != null) BuildLeftHand();

            LoggerUtil.Log($"COOP avatar created at feet {Target}, height {_height:0.00}");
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
                LoggerUtil.Log($"COOP avatar: peer holds {itemName ?? "?"} renderers={on}/{rs.Length} " +
                               $"active={_held.activeInHierarchy} scale={worldScale} at={_held.transform.position} " +
                               $"size={b.size} srcActive={source.activeInHierarchy}");
            }
            catch (System.Exception e)
            {
                LoggerUtil.Log("COOP avatar held item FAILED: " + e.GetType().Name + ": " + e.Message);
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
                        LoggerUtil.Log("COOP avatar: flashlight aligned to its beam, spotRel=" + spotRel.eulerAngles +
                                       " beam=" + spot.transform.forward + " hand=" + _lhand.forward);
                    }
                }
                _light.transform.localPosition = Vector3.zero;
                var rs = _light.GetComponentsInChildren<Renderer>(true);
                var b = rs.Length > 0 ? rs[0].bounds : new Bounds();
                for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
                LoggerUtil.Log("COOP avatar: left hand holds '" + source.name + "' lights=" + lights +
                               " scale=" + scale + " visible=" + (_root != null && _root.activeSelf) +
                               " renderers=" + rs.Length + " size=" + b.size + " rel=" + rel.eulerAngles);
            }
            catch (System.Exception e)
            {
                LoggerUtil.Log("COOP avatar: left hand FAILED: " + e.GetType().Name + ": " + e.Message);
                _light = null;
            }
        }

        public void ClearHeldItem()
        {
            if (_held != null)
            {
                LoggerUtil.Log($"COOP avatar: peer no longer holds {_heldName ?? "?"}");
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

        private void Tint(Color color, Renderer target)
        {
            try
            {
                var shader = Shader.Find("Standard");
                if (shader == null) shader = Shader.Find("Unlit/Color");
                if (shader == null) shader = Shader.Find("Sprites/Default");
                if (shader == null)
                {
                    LoggerUtil.Log("COOP avatar tint skipped: no suitable shader in build");
                    return;
                }

                _material = new Material(shader);
                if (_material.HasProperty("_Color")) _material.color = color;

                if (target != null) target.material = _material;
            }
            catch (System.Exception e)
            {
                LoggerUtil.Log("COOP avatar tint FAILED: " + e.GetType().Name + ": " + e.Message);
            }
        }

        public void Destroy()
        {
            ClearHeldItem();
            if (_root != null) Object.Destroy(_root);
            _root = null;
            _body = null;
            _nose = null;
            _hand = null;
            _lhand = null;
            _light = null;
            _rend = null;
            _material = null;
            _remoteDead = false;
            HasTarget = false;
            _height = StandHeight;
        }
    }
}
