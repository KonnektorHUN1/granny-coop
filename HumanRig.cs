using System.Collections.Generic;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// v0.17.0: the remote player's body, a jointed human figure built from Unity
    /// primitives at runtime (the game ships no player model, and an asset bundle
    /// would have to match the game's exact Unity build): a plain white
    /// mannequin, as tall as the game's player (3.9 units, the world is scaled up). Head with
    /// jaw, ears and nose; neck; chest, waist and hips; arms and legs with a
    /// ball at every joint so bends look like one smooth limb.
    ///
    /// Every visual piece hangs off a joint transform, and <see cref="Pose"/>
    /// turns the joints each frame: a walk cycle (legs and opposite arms swing,
    /// knees bend on the forward swing, a small bob), a crouch (two-bone IK on
    /// the legs so the feet stay on the floor while the hips drop), the head
    /// following the peer's view pitch, and an arm raised in front for a held
    /// item (right) or light (left). Colliders are removed: visual only.
    ///
    /// Joint space: the rig's own root is the feet (y = 0 is the floor), +z is
    /// the way the player faces. A limb hangs along -y, so a negative X rotation
    /// swings it forward.
    /// </summary>
    internal sealed class HumanRig
    {
        // Leg bones (metres): hip joint to knee, knee to ankle, ankle to floor.
        private const float Thigh = 0.43f;
        private const float Shin = 0.42f;
        private const float Ankle = 0.05f;
        private const float StandHip = 0.95f;      // pelvis joint height when standing
        private const float CrouchDrop = 0.45f;    // how far the pelvis drops in a full crouch

        /// <summary>The game's player is ~3.8 units tall (controller 2.45 under a
        /// 1.548 scale); the figure is laid out at 1.85 and scaled to 3.9.</summary>
        public const float Scale = 3.9f / 1.85f;

        // A plain white mannequin.
        private static readonly Color White = new Color(0.93f, 0.93f, 0.91f, 1f);

        private readonly Transform _feet, _pelvis, _spine, _neck, _head;
        private readonly Transform[] _shoulder = new Transform[2], _elbow = new Transform[2], _tip = new Transform[2];
        private readonly Transform[] _hip = new Transform[2], _knee = new Transform[2], _ankle = new Transform[2];
        private readonly List<Material> _mats = new List<Material>();
        private readonly List<Color> _base = new List<Color>();
        private readonly Dictionary<int, Material> _byColor = new Dictionary<int, Material>();
        private Shader _shader;

        private float _phase;
        private readonly float[] _hold = new float[2];

        public Transform RightHand => _tip[1];
        public Transform LeftHand => _tip[0];
        public Renderer TorsoRenderer { get; private set; }
        public int PartCount { get; private set; }
        public string ShaderName => _shader != null ? _shader.name : "none";

        public HumanRig(Transform parent)
        {
            _shader = Shader.Find("Standard");
            if (_shader == null) _shader = Shader.Find("Legacy Shaders/Diffuse");
            if (_shader == null) _shader = Shader.Find("Unlit/Color");

            _feet = Joint("rig", parent, Vector3.zero);
            _feet.localScale = Vector3.one * Scale;

            // Every limb overlaps a ball at each joint, so bending a knee or an
            // elbow shows one rounded shape instead of two sticks meeting.
            _pelvis = Joint("pelvis", _feet, new Vector3(0f, StandHip, 0f));
            Part(_pelvis, PrimitiveType.Sphere, "hips", new Vector3(0f, -0.02f, 0f), new Vector3(0.35f, 0.26f, 0.23f), White);

            _spine = Joint("spine", _pelvis, new Vector3(0f, 0.06f, 0f));
            Part(_spine, PrimitiveType.Sphere, "waist", new Vector3(0f, 0.10f, 0f), new Vector3(0.31f, 0.30f, 0.20f), White);
            TorsoRenderer = Part(_spine, PrimitiveType.Capsule, "chest", new Vector3(0f, 0.32f, 0f), new Vector3(0.40f, 0.20f, 0.24f), White);

            _neck = Joint("neck", _spine, new Vector3(0f, 0.50f, 0f));
            Part(_neck, PrimitiveType.Capsule, "neckpart", new Vector3(0f, 0.04f, 0f), new Vector3(0.11f, 0.08f, 0.11f), White);

            _head = Joint("head", _neck, new Vector3(0f, 0.09f, 0f));
            Part(_head, PrimitiveType.Sphere, "skull", new Vector3(0f, 0.10f, 0.0f), new Vector3(0.21f, 0.26f, 0.23f), White);
            Part(_head, PrimitiveType.Sphere, "jaw", new Vector3(0f, 0.035f, 0.035f), new Vector3(0.15f, 0.12f, 0.16f), White);
            Part(_head, PrimitiveType.Sphere, "nose", new Vector3(0f, 0.08f, 0.115f), new Vector3(0.035f, 0.055f, 0.04f), White);
            for (int i = 0; i < 2; i++)
            {
                float side = i == 0 ? -1f : 1f;
                Part(_head, PrimitiveType.Sphere, "ear", new Vector3(side * 0.103f, 0.09f, 0f), new Vector3(0.03f, 0.06f, 0.045f), White);
            }

            // Index 0 = left, 1 = right.
            for (int i = 0; i < 2; i++)
            {
                float side = i == 0 ? -1f : 1f;
                string n = i == 0 ? "L" : "R";

                _shoulder[i] = Joint("shoulder" + n, _spine, new Vector3(side * 0.23f, 0.44f, 0f));
                Part(_shoulder[i], PrimitiveType.Sphere, "shoulderball", Vector3.zero, new Vector3(0.125f, 0.125f, 0.125f), White);
                Part(_shoulder[i], PrimitiveType.Capsule, "upperarm", new Vector3(0f, -0.14f, 0f), new Vector3(0.105f, 0.16f, 0.105f), White);
                _elbow[i] = Joint("elbow" + n, _shoulder[i], new Vector3(0f, -0.28f, 0f));
                Part(_elbow[i], PrimitiveType.Sphere, "elbowball", Vector3.zero, new Vector3(0.09f, 0.09f, 0.09f), White);
                Part(_elbow[i], PrimitiveType.Capsule, "forearm", new Vector3(0f, -0.13f, 0f), new Vector3(0.088f, 0.145f, 0.088f), White);
                _tip[i] = Joint("hand" + n, _elbow[i], new Vector3(0f, -0.27f, 0f));
                Part(_tip[i], PrimitiveType.Sphere, "palm", new Vector3(0f, -0.01f, 0f), new Vector3(0.075f, 0.11f, 0.045f), White);

                _hip[i] = Joint("hip" + n, _pelvis, new Vector3(side * 0.095f, -0.05f, 0f));
                Part(_hip[i], PrimitiveType.Sphere, "hipball", Vector3.zero, new Vector3(0.17f, 0.17f, 0.17f), White);
                Part(_hip[i], PrimitiveType.Capsule, "thigh", new Vector3(0f, -0.215f, 0f), new Vector3(0.16f, 0.25f, 0.16f), White);
                _knee[i] = Joint("knee" + n, _hip[i], new Vector3(0f, -Thigh, 0f));
                Part(_knee[i], PrimitiveType.Sphere, "kneeball", Vector3.zero, new Vector3(0.125f, 0.125f, 0.125f), White);
                Part(_knee[i], PrimitiveType.Capsule, "shin", new Vector3(0f, -0.20f, 0f), new Vector3(0.115f, 0.235f, 0.115f), White);
                _ankle[i] = Joint("ankle" + n, _knee[i], new Vector3(0f, -Shin, 0f));
                Part(_ankle[i], PrimitiveType.Sphere, "ankleball", Vector3.zero, new Vector3(0.085f, 0.085f, 0.085f), White);
                Part(_ankle[i], PrimitiveType.Sphere, "foot", new Vector3(0f, -0.015f, 0.055f), new Vector3(0.10f, 0.075f, 0.25f), White);
            }

            Pose(0f, 0f, 0f, 0f, false, false);
        }

        /// <summary>Moves the whole figure so its feet are this far below the
        /// avatar root (the root sits half the current height above the feet).</summary>
        public void SetFeet(float y) => _feet.localPosition = new Vector3(0f, y, 0f);

        /// <summary>A dead teammate: every colour darkened.</summary>
        public void SetDead(bool dead)
        {
            for (int i = 0; i < _mats.Count; i++)
            {
                var m = _mats[i];
                if (m == null || !m.HasProperty("_Color")) continue;
                var c = _base[i];
                m.color = dead ? new Color(c.r * 0.45f, c.g * 0.30f, c.b * 0.30f, 1f) : c;
            }
        }

        /// <param name="speed">Ground speed in m/s, negative when walking backwards.</param>
        /// <param name="crouch">0 standing .. 1 full crouch.</param>
        /// <param name="pitch">The peer's view pitch in degrees (positive looks down).</param>
        public void Pose(float dt, float speed, float crouch, float pitch, bool holdRight, bool holdLeft)
        {
            float aspd = Mathf.Abs(speed);
            float w = Mathf.Clamp01(aspd / 1.4f);   // walk weight
            // ~1.25 m per full stride cycle.
            _phase += dt * speed * 5.0f;
            if (_phase > 1000f || _phase < -1000f) _phase %= Mathf.PI * 2f;
            if (w < 0.02f)   // settle the legs together when standing still
                _phase = Mathf.Lerp(_phase, Mathf.Round(_phase / Mathf.PI) * Mathf.PI, 1f - Mathf.Exp(-4f * dt));

            _hold[1] = Mathf.MoveTowards(_hold[1], holdRight ? 1f : 0f, dt * 5f);
            _hold[0] = Mathf.MoveTowards(_hold[0], holdLeft ? 1f : 0f, dt * 5f);
            if (dt <= 0f) { _hold[1] = holdRight ? 1f : 0f; _hold[0] = holdLeft ? 1f : 0f; }

            // Pelvis: drops for the crouch, pushed back a little, small walk bob.
            float hipY = StandHip - crouch * CrouchDrop - 0.025f * w * Mathf.Abs(Mathf.Sin(_phase));
            _pelvis.localPosition = new Vector3(0f, hipY, -0.08f * crouch);
            _pelvis.localRotation = Quaternion.Euler(0f, Mathf.Sin(_phase) * 4f * w, 0f);

            // Legs: two-bone IK from the hip joint down to the ankle on the floor.
            float d = Mathf.Clamp(hipY - 0.05f - Ankle, 0.2f, Thigh + Shin - 0.001f);
            float alpha = Mathf.Acos(Mathf.Clamp((Thigh * Thigh + d * d - Shin * Shin) / (2f * Thigh * d), -1f, 1f)) * Mathf.Rad2Deg;
            float inner = Mathf.Acos(Mathf.Clamp((Thigh * Thigh + Shin * Shin - d * d) / (2f * Thigh * Shin), -1f, 1f)) * Mathf.Rad2Deg;
            float lean = crouch * 25f + w * 4f;
            for (int i = 0; i < 2; i++)
            {
                float ph = _phase + (i == 0 ? 0f : Mathf.PI);
                float swing = Mathf.Sin(ph) * 30f * w;                   // + = leg forward
                float lift = Mathf.Max(0f, Mathf.Cos(ph)) * 40f * w;     // knee bends on the forward swing
                float thighX = -alpha - swing;
                float kneeX = (180f - inner) + lift;
                _hip[i].localRotation = Quaternion.Euler(thighX, 0f, 0f);
                _knee[i].localRotation = Quaternion.Euler(kneeX, 0f, 0f);
                _ankle[i].localRotation = Quaternion.Euler(-(thighX + kneeX), 0f, 0f);   // sole flat
            }

            // Upper body: leans forward in a crouch, the head keeps the peer's view.
            _spine.localRotation = Quaternion.Euler(lean, -Mathf.Sin(_phase) * 6f * w, 0f);
            float p = Mathf.Clamp(pitch, -60f, 60f);
            _neck.localRotation = Quaternion.Euler(p * 0.3f - lean * 0.5f, 0f, 0f);
            _head.localRotation = Quaternion.Euler(p * 0.7f - lean * 0.5f, 0f, 0f);

            // Arms swing opposite the legs; a held item raises the arm in front.
            for (int i = 0; i < 2; i++)
            {
                float side = i == 0 ? -1f : 1f;
                float ph = _phase + (i == 0 ? Mathf.PI : 0f);
                float swing = Mathf.Sin(ph) * 26f * w;
                float freeSh = -swing + crouch * 15f - lean;
                float freeEl = -(10f + Mathf.Max(0f, Mathf.Sin(ph)) * 25f * w + crouch * 20f);
                float holdSh = -55f + p * 0.5f - lean;
                float holdEl = -30f;
                float h = _hold[i];
                _shoulder[i].localRotation = Quaternion.Euler(Mathf.Lerp(freeSh, holdSh, h), 0f, side * Mathf.Lerp(6f, 10f, h));
                _elbow[i].localRotation = Quaternion.Euler(Mathf.Lerp(freeEl, holdEl, h), 0f, -side * 6f * h);
            }
        }

        /// <summary>Lying face down under a bed (the avatar root is turned so
        /// the figure's up axis points the way it looks): head raised to look
        /// out, forearms on the floor in front of the face, legs straight with
        /// the toes pointing back, a slow breath in the back.</summary>
        public void PoseProne(float dt)
        {
            _phase += dt * 1.6f;
            if (_phase > 1000f) _phase %= Mathf.PI * 2f;
            float breath = Mathf.Sin(_phase) * 0.006f;
            _pelvis.localPosition = new Vector3(0f, StandHip, breath);
            _pelvis.localRotation = Quaternion.identity;
            _spine.localRotation = Quaternion.Euler(-4f, 0f, 0f);
            _neck.localRotation = Quaternion.Euler(-25f, 0f, 0f);
            _head.localRotation = Quaternion.Euler(-45f, 0f, 0f);
            for (int i = 0; i < 2; i++)
            {
                float side = i == 0 ? -1f : 1f;
                _hold[i] = 0f;
                // Upper arms forward past the head and out, forearms folded in
                // towards the face, lying on the floor.
                _shoulder[i].localRotation = Quaternion.Euler(-150f, side * 0f, side * 35f);
                _elbow[i].localRotation = Quaternion.Euler(0f, 0f, -side * 95f);
                _hip[i].localRotation = Quaternion.Euler(0f, 0f, side * 4f);
                _knee[i].localRotation = Quaternion.Euler(8f, 0f, 0f);
                _ankle[i].localRotation = Quaternion.Euler(60f, 0f, 0f);
            }
        }

        // ---- v0.19.0: ragdoll on death -----------------------------------------------
        //
        // Owner request: a killed player falls as a ragdoll, which then freezes so
        // nobody can kick it around. Each big bone gets a rigidbody, a capsule and a
        // CharacterJoint to its parent bone; after a few seconds the bodies go
        // kinematic and stop colliding. Undone (rest pose back) when they get up.

        private struct Rest { public Transform T; public Vector3 P; public Quaternion R; }
        private readonly List<Rest> _rest = new List<Rest>();
        private readonly List<Rigidbody> _bodies = new List<Rigidbody>();
        private readonly List<Component> _added = new List<Component>();
        public bool Ragdolled => _bodies.Count > 0;
        public bool RagdollFrozen { get; private set; }

        private Rigidbody Body(Transform t, Transform parent, float radius, float length, bool down, float mass, Collider[] ignore)
        {
            _rest.Add(new Rest { T = t, P = t.localPosition, R = t.localRotation });
            var rb = t.gameObject.AddComponent<Rigidbody>();
            rb.mass = mass;
            rb.linearDamping = 0.3f;
            rb.angularDamping = 0.6f;
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            var c = t.gameObject.AddComponent<CapsuleCollider>();
            c.radius = radius;
            c.height = Mathf.Max(length, radius * 2f);
            c.center = new Vector3(0f, (down ? -1f : 1f) * length * 0.5f, 0f);
            c.direction = 1;
            if (ignore != null) foreach (var o in ignore) { try { if (o != null) Physics.IgnoreCollision(c, o, true); } catch { } }
            foreach (var other in _added) { var oc = other.TryCast<Collider>(); if (oc != null) Physics.IgnoreCollision(c, oc, true); }
            _added.Add(c);
            if (parent != null)
            {
                var prb = parent.GetComponent<Rigidbody>();
                if (prb != null)
                {
                    var j = t.gameObject.AddComponent<CharacterJoint>();
                    j.connectedBody = prb;
                    j.enableProjection = true;
                    _added.Insert(0, j);
                }
            }
            _bodies.Add(rb);
            return rb;
        }

        /// <param name="push">Velocity given to the hips (the fall's direction).</param>
        /// <param name="ignore">Colliders the body must not touch (the local player).</param>
        public void StartRagdoll(Vector3 push, Collider[] ignore)
        {
            if (Ragdolled) return;
            RagdollFrozen = false;
            var hips = Body(_pelvis, null, 0.16f, 0.25f, false, 12f, ignore);
            Body(_spine, _pelvis, 0.17f, 0.50f, false, 14f, ignore);
            Body(_head, _spine, 0.12f, 0.25f, false, 5f, ignore);
            for (int i = 0; i < 2; i++)
            {
                Body(_shoulder[i], _spine, 0.06f, 0.28f, true, 2.5f, ignore);
                Body(_elbow[i], _shoulder[i], 0.05f, 0.30f, true, 2f, ignore);
                Body(_hip[i], _pelvis, 0.08f, 0.43f, true, 8f, ignore);
                Body(_knee[i], _hip[i], 0.065f, 0.47f, true, 5f, ignore);
            }
            hips.linearVelocity = push;
        }

        /// <summary>Stop the bodies where they lie: nothing moves them any more.</summary>
        public void FreezeRagdoll()
        {
            if (!Ragdolled || RagdollFrozen) return;
            RagdollFrozen = true;
            foreach (var rb in _bodies) { try { rb.isKinematic = true; rb.detectCollisions = false; } catch { } }
        }

        /// <summary>Back to the posable figure (alive again).</summary>
        public void EndRagdoll()
        {
            if (!Ragdolled) return;
            foreach (var rb in _bodies) { try { rb.isKinematic = true; } catch { } }
            foreach (var c in _added) { try { Object.Destroy(c); } catch { } }
            foreach (var rb in _bodies) { try { Object.Destroy(rb); } catch { } }
            _added.Clear(); _bodies.Clear();
            foreach (var r in _rest) { try { r.T.localPosition = r.P; r.T.localRotation = r.R; } catch { } }
            _rest.Clear();
            RagdollFrozen = false;
        }

        private static Transform Joint(string name, Transform parent, Vector3 localPos)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            return go.transform;
        }

        private Renderer Part(Transform joint, PrimitiveType type, string name, Vector3 localPos, Vector3 scale, Color color)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            var col = go.GetComponent<Collider>();
            if (col != null) Object.DestroyImmediate(col);
            go.transform.SetParent(joint, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = scale;
            var r = go.GetComponent<Renderer>();
            var m = MaterialFor(color);
            if (r != null && m != null) r.sharedMaterial = m;
            PartCount++;
            return r;
        }

        private Material MaterialFor(Color c)
        {
            if (_shader == null) return null;
            int key = c.GetHashCode();
            if (_byColor.TryGetValue(key, out var m)) return m;
            m = new Material(_shader);
            if (m.HasProperty("_Color")) m.color = c;
            // The Standard default (0.5) looks like wet plastic in the dark house.
            if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0.2f);
            if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0f);
            _byColor[key] = m;
            _mats.Add(m);
            _base.Add(c);
            return m;
        }
    }
}
