using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GrannyCoop
{
    /// <summary>
    /// Generic world sync (v0.13.0). Most of what players do to the house shows
    /// up as one of three things, whichever game script caused it (PickUp's
    /// ~100 tag cases, triggerFallFloor, BastuTrigger, ...):
    ///   1. a world object switches on or off (or is destroyed),
    ///   2. an Animation on a world object starts a clip,
    ///   3. a rigidbody gets knocked and moves.
    /// Each end watches the objects under an allow-list of world roots and
    /// reports what changed. The host is the authority: a guest's change goes to
    /// the host as a request, the host applies it and broadcasts it, and the host
    /// re-sends its whole active/clip/pose table every few seconds so a guest
    /// that missed something (or rolled a different random layout) converges.
    /// Objects that flip by themselves are found at runtime and left alone.
    /// Doors (DoorSync), the item have-flags (ItemSync), players, Granny, UI and
    /// per-player effects are outside this.
    /// </summary>
    internal sealed class WorldSync
    {
        private const byte KActive = 1, KClip = 2, KBody = 3, KRest = 4;
        private const float ScanInterval = 0.2f;
        private const float SnapshotInterval = 4f;
        private const float BodyInterval = 1f / 15f;

        // Roots that hold the shared house (from the v0.12 world probe).
        private static readonly HashSet<string> Roots = new HashSet<string>
        {
            "HouseBakedReady", "GrannyHouse8Update", "HouseUpdateVind4", "UsefulObjects",
            "Alla tavelbitar", "TavlaBitar", "AllBatterys", "ShotgunInDropPieces", "ShotgunInPiecesBord",
            "ShotgunBord", "MoreAmmo", "Ammo_Garage", "exitdoor", "PlankaOverHole", "HoleGaller",
            "StopColliderHole", "Microwave", "AllaMoveObject", "GrannyHelaHuset", "StealDoor",
            "Skruvar Spider Cellar", "EscapeSpiderCellarScene", "AllPadlockCodes",
            "PepperSpray", "BeartrapFunction", "OldMom_Hang", "BloodFloor", "BloodFloor2",
            "BloodBed", "CrowBurDead", "CrowEatDead", "AllBloodSlime", "All doors", "JumpOutWindow",
        };
        // Physics is not synced for these (items have their own placement sync;
        // the window root holds the player's jump camera).
        private static readonly HashSet<string> NoBodyRoots = new HashSet<string> { "UsefulObjects", "JumpOutWindow" };
        private static readonly HashSet<string> NoActiveRoots = new HashSet<string> { "JumpOutWindow" };

        private sealed class Obj
        {
            public GameObject Go;
            public uint Hash;
            public string Path;
            public string Root;
            public bool Active;
            public string Tag;            // v0.14.0: tagged objects only (null = not tracked)
            public float PendingUntil;    // v0.15.0, guest: our change is re-sent until the host's table shows it
            public byte PendingVal;
            public float TagPendingUntil;
            public float TagRemoteUntil;
            public bool Gone;
            public int Flips;
            public float FlipWindow;
            public bool Noisy;
            public float RemoteUntil;     // ignore local detection until (we applied a remote value)
            public float LocalAt = -99f;  // last local change (a snapshot does not undo it)
            public int SnapFixes;
        }

        private sealed class Anim
        {
            public Animation A;
            public uint Hash;
            public string Path;
            public string[] Clips;
            public bool[] Playing;
            public string Last;           // last clip started (host: authoritative)
            public float RemoteUntil;
            public bool Door;
        }

        private sealed class Body
        {
            public Rigidbody R;
            public uint Hash;
            public string Path;
            public bool OrigKinematic;
            public Vector3 LastPos;
            public Quaternion LastRot;
            public bool Moved;            // left its start pose at some point
            public byte Owner;            // 0 none, 1 local, 2 remote
            public float Quiet;           // seconds asleep while we own it
            public float RemoteSeen;
            public Vector3 TargetPos;
            public Quaternion TargetRot;
            public bool HaveTarget;
            public bool RemoteKinematic;
            public Vector3 RestPos;       // where it last rested (start, local rest, remote placement)
            public Quaternion RestRot;
            public float IgnoreUntil;     // settling after a hand-back is not a knock
        }

        private readonly List<Obj> _objs = new List<Obj>();
        private readonly Dictionary<uint, Obj> _objByHash = new Dictionary<uint, Obj>();
        private readonly List<Anim> _anims = new List<Anim>();
        private readonly Dictionary<uint, Anim> _animByHash = new Dictionary<uint, Anim>();
        private readonly List<Body> _bodies = new List<Body>();
        private readonly Dictionary<uint, Body> _bodyByHash = new Dictionary<uint, Body>();

        private bool _indexed;
        private readonly HashSet<IntPtr> _ptrs = new HashSet<IntPtr>();
        private const byte KTag = 10;
        public int AppliedTags;
        private float _settle, _scanAccum, _snapAccum, _bodyAccum;
        private int _snapPart;
        public int Sent, Recv, AppliedActive, AppliedClips, AppliedBodies, NoisyCount;

        public Func<GameObject, bool> IsDoorObject;   // DoorSync owns these animations
        public Func<bool> DoorsReady = () => true;
        // v0.13.1: per-player things the house contains - hiding views (owner
        // playtest: hiding pulled both players in) and the items ItemSync owns
        // (a dropped item vanished for the other player).
        public Func<GameObject, bool> IsExcluded = _ => false;

        public bool Ready => _indexed;

        public void Reset()
        {
            _objs.Clear(); _objByHash.Clear();
            _anims.Clear(); _animByHash.Clear();
            _bodies.Clear(); _bodyByHash.Clear();
            _ptrs.Clear();
            _indexed = false;
            _lateDone = false;
            _settle = _scanAccum = _snapAccum = _bodyAccum = 0f;
            _snapPart = 0;
        }

        // ---- index ------------------------------------------------------------

        private static string PathOf(Transform t)
        {
            // Name plus sibling index at every level: the house repeats names
            // (LitetBord, Loda2Parent (3), ...).
            var parts = new List<string>();
            int guard = 0;
            while (t != null && guard++ < 32)
            {
                // v0.14.1: the ordinal among same-named siblings, not the sibling
                // index: an object destroyed before indexing (an item picked up
                // early) shifted every later sibling's index and so its hash.
                int ord = 0;
                var par = t.parent;
                if (par != null)
                {
                    int idx = t.GetSiblingIndex();
                    for (int i = 0; i < idx; i++) { try { if (par.GetChild(i).name == t.name) ord++; } catch { } }
                }
                parts.Add(t.name + "#" + ord);
                t = t.parent;
            }
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static uint Fnv(string s)
        {
            uint h = 2166136261u;
            foreach (char c in s) { h ^= c; h *= 16777619u; }
            return h;
        }

        private bool Skip(Transform t)
        {
            try
            {
                if (t.GetComponentInParent<Camera>(true) != null) return true;
                if (IsExcluded(t.gameObject)) return true;
            }
            catch { }
            return false;
        }

        private bool _lateDone;

        /// <summary>Doors (DoorSync) and hiding-spot views (HideSync) are known a
        /// few seconds after the index: take them out then.</summary>
        private void LateExclusions()
        {
            _lateDone = true;
            int objs = 0, tags = 0, anims = 0;
            foreach (var o in _objs)
            {
                if (o.Go == null) continue;
                try
                {
                    if (!o.Noisy && IsExcluded(o.Go)) { o.Noisy = true; objs++; }
                    if (o.Tag != null && IsDoorObject != null && IsDoorObject(o.Go)) { o.Tag = null; tags++; }
                }
                catch { }
            }
            foreach (var a in _anims)
            {
                try { if (!a.Door && a.A != null && IsDoorObject != null && IsDoorObject(a.A.gameObject)) { a.Door = true; anims++; } }
                catch { }
            }
            LoggerUtil.Log($"COOP world: late exclusions: {objs} hiding-spot objects, {tags} door tags, {anims} door animations");
        }

        private void Index()
        {
            _indexed = true;
            var dupes = new HashSet<uint>();
            int roots = 0;
            try
            {
                foreach (var r in SceneManager.GetActiveScene().GetRootGameObjects())
                {
                    if (!Roots.Contains(r.name)) continue;
                    roots++;
                    string root = r.name;
                    foreach (var t in r.GetComponentsInChildren<Transform>(true))
                    {
                        if (NoActiveRoots.Contains(root)) break;
                        if (Skip(t)) continue;
                        var o = new Obj { Go = t.gameObject, Path = PathOf(t), Root = root };
                        o.Hash = Fnv(o.Path);
                        o.Active = o.Go.activeSelf;
                        // Interactables keep their state in their tag (the sauna
                        // lever bastuspakOn/Off, its bar bastubomNere/Uppe, ...).
                        // Doors stay with DoorSync.
                        try
                        {
                            string tg = o.Go.tag;
                            if (tg != "Untagged" && !(IsDoorObject != null && IsDoorObject(o.Go))) o.Tag = tg;
                        }
                        catch { }
                        if (_objByHash.ContainsKey(o.Hash)) { dupes.Add(o.Hash); continue; }
                        _ptrs.Add(o.Go.Pointer);
                        _objByHash[o.Hash] = o;
                        _objs.Add(o);
                    }
                    foreach (var an in r.GetComponentsInChildren<Animation>(true))
                    {
                        var a = new Anim { A = an, Path = PathOf(an.transform) };
                        a.Hash = Fnv("anim:" + a.Path);
                        a.Door = IsDoorObject != null && IsDoorObject(an.gameObject);
                        var names = new List<string>();
                        try
                        {
                            var e = an.GetEnumerator();
                            while (e.MoveNext())
                            {
                                var st = e.Current.TryCast<AnimationState>();
                                if (st != null) names.Add(st.name);
                            }
                        }
                        catch { }
                        a.Clips = names.ToArray();
                        a.Playing = new bool[a.Clips.Length];
                        for (int i = 0; i < a.Clips.Length; i++)
                        {
                            try { a.Playing[i] = an.IsPlaying(a.Clips[i]); } catch { }
                        }
                        if (_animByHash.ContainsKey(a.Hash)) continue;
                        _animByHash[a.Hash] = a;
                        _anims.Add(a);
                    }
                    if (NoBodyRoots.Contains(root)) continue;
                    foreach (var rb in r.GetComponentsInChildren<Rigidbody>(true))
                    {
                        var b = new Body { R = rb, Path = PathOf(rb.transform) };
                        b.Hash = Fnv("body:" + b.Path);
                        b.OrigKinematic = rb.isKinematic;
                        b.LastPos = rb.transform.position;
                        b.LastRot = rb.transform.rotation;
                        b.RestPos = b.LastPos; b.RestRot = b.LastRot;
                        if (_bodyByHash.ContainsKey(b.Hash)) continue;
                        _bodyByHash[b.Hash] = b;
                        _bodies.Add(b);
                    }
                }
                foreach (var h in dupes) { if (_objByHash.TryGetValue(h, out var o)) { _objs.Remove(o); _objByHash.Remove(h); } }
            }
            catch (Exception e) { LoggerUtil.Log("COOP world: index FAILED: " + e.GetType().Name + ": " + e.Message); }
            int doors = 0; foreach (var a in _anims) if (a.Door) doors++;
            LoggerUtil.Log($"COOP world: indexed {roots} roots, {_objs.Count} objects ({dupes.Count} ambiguous), " +
                           $"{_anims.Count} animations ({doors} doors left to DoorSync), {_bodies.Count} bodies");
        }

        // ---- per frame ------------------------------------------------------------

        public void Tick(float dt, GameObject player, CoopRole role, bool connected, Func<byte[], bool> send)
        {
            if (!_indexed)
            {
                // v0.14.1: index as soon as the scene is there, before anyone can
                // pick something up (owner playtest: a vase taken in the first
                // seconds was never in the host's table and stayed on the guest).
                // Door and hiding-spot exclusions follow once those are mapped.
                _settle += dt;
                if (_settle < 1f) return;
                Index();
                if (role == CoopRole.Host) _snapAccum = SnapshotInterval; // first table right away
            }
            if (!_lateDone && DoorsReady()) LateExclusions();
            if (!connected) return;

            float now = Time.unscaledTime;
            TickBodies(dt, now, role, send);

            _scanAccum += dt;
            if (_scanAccum >= ScanInterval)
            {
                _scanAccum = 0f;
                ScanActive(now, role, send);
                ScanClips(now, role, send);
                ScanTags(now, send);
                if (role == CoopRole.Join) ResendPending(now, send);
            }

            if (role == CoopRole.Host)
            {
                _snapAccum += dt;
                if (_snapAccum >= SnapshotInterval)
                {
                    _snapAccum = 0f;
                    SendSnapshotPart(send);
                }
            }
        }

        private void ScanTags(float now, Func<byte[], bool> send)
        {
            foreach (var o in _objs)
            {
                if (o.Tag == null || o.Gone) continue;
                string tg;
                try { if (o.Go == null) continue; tg = o.Go.tag; } catch { continue; }
                if (tg == o.Tag) continue;
                o.Tag = tg;
                if (now < o.TagRemoteUntil) continue;
                if (send(TagBody(o.Hash, tg, false))) Sent++;
                o.LocalAt = now;
                o.TagPendingUntil = now + 20f;
                LoggerUtil.Log("COOP world: local tag " + tg + " on " + Short(o.Path));
            }
        }

        private float _resendAt;
        public int Resent;

        /// <summary>v0.15.0, guest: a request can be lost (packet loss, a hitch);
        /// re-send what the host's table does not show yet, every 2 s.</summary>
        private void ResendPending(float now, Func<byte[], bool> send)
        {
            if (now < _resendAt) return;
            _resendAt = now + 2f;
            var list = new List<(uint, byte)>();
            foreach (var o in _objs)
            {
                if (o.PendingUntil > now) list.Add((o.Hash, o.PendingVal));
                if (o.TagPendingUntil > now && o.Tag != null && send(TagBody(o.Hash, o.Tag, false))) Resent++;
            }
            for (int i = 0; i < list.Count; i += 80)
            {
                int n = Math.Min(80, list.Count - i);
                var body = new byte[2 + n * 5];
                body[0] = KActive; body[1] = (byte)n;
                for (int k = 0; k < n; k++)
                {
                    BitConverter.GetBytes(list[i + k].Item1).CopyTo(body, 2 + k * 5);
                    body[6 + k * 5] = list[i + k].Item2;
                }
                if (send(body)) Resent += n;
            }
        }

        private static byte[] TagBody(uint hash, string tag, bool snap)
        {
            using (var ms = new System.IO.MemoryStream())
            using (var bw = new System.IO.BinaryWriter(ms))
            {
                bw.Write(KTag); bw.Write(hash); bw.Write(tag ?? ""); bw.Write((byte)(snap ? 1 : 0));
                return ms.ToArray();
            }
        }

        /// <summary>v0.14.0, DropSync: is this one of the house's own objects?</summary>
        public bool IsIndexed(GameObject go)
        {
            try { return go != null && _ptrs.Contains(go.Pointer); } catch { return false; }
        }

        /// <summary>v0.14.0, DropSync: an object of the house with this tag, to copy
        /// for an item the peer dropped (the name match wins).</summary>
        public GameObject Template(string tag, string name)
        {
            GameObject any = null;
            string baseName = name ?? "";
            if (baseName.EndsWith("(Clone)")) baseName = baseName.Substring(0, baseName.Length - 7);
            foreach (var o in _objs)
            {
                if (o.Go == null) continue;
                try
                {
                    if (o.Go.tag != tag) continue;
                    if (o.Go.name == baseName) return o.Go;
                    if (any == null) any = o.Go;
                }
                catch { }
            }
            return any;
        }

        private void ScanActive(float now, CoopRole role, Func<byte[], bool> send)
        {
            List<(uint, byte)> changes = null;
            foreach (var o in _objs)
            {
                if (o.Gone || o.Noisy) continue;
                bool a;
                bool gone = false;
                try { if (o.Go == null) { gone = true; a = false; } else a = o.Go.activeSelf; }
                catch { gone = true; a = false; }
                if (gone) o.Gone = true;
                if (a == o.Active && !gone) continue;
                o.Active = a;
                if (now < o.RemoteUntil) continue;     // our own apply of a remote value
                // Objects that flip by themselves (decor, blinking lights) are noise.
                if (now - o.FlipWindow > 20f) { o.FlipWindow = now; o.Flips = 0; }
                if (++o.Flips > 4)
                {
                    o.Noisy = true;
                    NoisyCount++;
                    LoggerUtil.Log("COOP world: '" + o.Path + "' flips by itself, left out");
                    continue;
                }
                o.LocalAt = now;
                if (role == CoopRole.Join) { o.PendingUntil = now + 20f; o.PendingVal = (byte)(a ? 1 : 0); }
                (changes ??= new List<(uint, byte)>()).Add((o.Hash, (byte)(a ? 1 : 0)));
            }
            if (changes == null) return;
            for (int i = 0; i < changes.Count; i += 80)
            {
                int n = Math.Min(80, changes.Count - i);
                var body = new byte[2 + n * 5];
                body[0] = KActive; body[1] = (byte)n;
                for (int k = 0; k < n; k++)
                {
                    BitConverter.GetBytes(changes[i + k].Item1).CopyTo(body, 2 + k * 5);
                    body[6 + k * 5] = changes[i + k].Item2;
                }
                if (send(body)) Sent++;
            }
            if (changes.Count <= 6)
                foreach (var c in changes)
                    if (_objByHash.TryGetValue(c.Item1, out var o))
                        LoggerUtil.Log($"COOP world: local {(c.Item2 == 1 ? "on " : "off")} {Short(o.Path)}");
        }

        private void ScanClips(float now, CoopRole role, Func<byte[], bool> send)
        {
            foreach (var a in _anims)
            {
                if (a.Door || a.Clips.Length == 0) continue;
                for (int i = 0; i < a.Clips.Length; i++)
                {
                    bool p;
                    try { if (a.A == null) { p = false; } else p = a.A.IsPlaying(a.Clips[i]); }
                    catch { p = false; }
                    bool started = p && !a.Playing[i];
                    a.Playing[i] = p;
                    if (!started || now < a.RemoteUntil) continue;
                    a.Last = a.Clips[i];
                    var body = ClipBody(a.Hash, a.Clips[i]);
                    if (send(body)) Sent++;
                    LoggerUtil.Log("COOP world: local clip " + a.Clips[i] + " on " + Short(a.Path));
                }
            }
        }

        private static byte[] ClipBody(uint hash, string clip)
        {
            using (var ms = new System.IO.MemoryStream())
            using (var bw = new System.IO.BinaryWriter(ms))
            {
                bw.Write(KClip); bw.Write(hash); bw.Write(clip ?? ""); bw.Write((byte)0);
                return ms.ToArray();
            }
        }

        // ---- physics ------------------------------------------------------------------

        private void TickBodies(float dt, float now, CoopRole role, Func<byte[], bool> send)
        {
            _bodyAccum += dt;
            bool sendNow = _bodyAccum >= BodyInterval;
            if (sendNow) _bodyAccum = 0f;
            foreach (var b in _bodies)
            {
                if (b.R == null) continue;
                Transform t;
                try { t = b.R.transform; } catch { continue; }

                if (b.Owner == 2)
                {
                    // Follow the owner's stream; give the body back after a silence.
                    if (b.HaveTarget)
                    {
                        float k = 1f - Mathf.Exp(-20f * dt);
                        t.position = Vector3.Lerp(t.position, b.TargetPos, k);
                        t.rotation = Quaternion.Slerp(t.rotation, b.TargetRot, k);
                    }
                    if (now - b.RemoteSeen > 3f) Release(b);
                    b.LastPos = t.position; b.LastRot = t.rotation;
                    continue;
                }

                bool moving;
                try
                {
                    moving = !b.R.isKinematic && !b.R.IsSleeping() &&
                             ((t.position - b.LastPos).sqrMagnitude > 0.0004f || Quaternion.Angle(t.rotation, b.LastRot) > 1f);
                }
                catch { continue; }

                if (b.Owner == 0 && moving &&
                    (now < b.IgnoreUntil ||
                     ((t.position - b.RestPos).sqrMagnitude < 0.0025f && Quaternion.Angle(t.rotation, b.RestRot) < 5f)))
                    moving = false;   // settling, or wobbling in place

                if (b.Owner == 0 && moving)
                {
                    b.Owner = 1; b.Quiet = 0f; b.Moved = true;
                    LoggerUtil.Log("COOP world: local body moving " + Short(b.Path));
                }
                if (b.Owner == 1)
                {
                    if (moving) b.Quiet = 0f; else b.Quiet += dt;
                    if (sendNow && send(BodyBody(KBody, b, t))) Sent++;
                    if (b.Quiet > 1f)
                    {
                        b.Owner = 0;
                        b.RestPos = t.position; b.RestRot = t.rotation;
                        if (send(BodyBody(KRest, b, t))) Sent++;
                        LoggerUtil.Log("COOP world: local body at rest " + Short(b.Path) + " " + t.position);
                    }
                }
                b.LastPos = t.position; b.LastRot = t.rotation;
            }
        }

        private static byte[] BodyBody(byte kind, Body b, Transform t)
        {
            var body = new byte[1 + 4 + 28 + 1];
            body[0] = kind;
            BitConverter.GetBytes(b.Hash).CopyTo(body, 1);
            var p = t.position; var q = t.rotation;
            BitConverter.GetBytes(p.x).CopyTo(body, 5); BitConverter.GetBytes(p.y).CopyTo(body, 9); BitConverter.GetBytes(p.z).CopyTo(body, 13);
            BitConverter.GetBytes(q.x).CopyTo(body, 17); BitConverter.GetBytes(q.y).CopyTo(body, 21);
            BitConverter.GetBytes(q.z).CopyTo(body, 25); BitConverter.GetBytes(q.w).CopyTo(body, 29);
            bool kin = false; try { kin = b.R.isKinematic; } catch { }
            body[33] = (byte)(kin ? 1 : 0);
            return body;
        }

        private void Release(Body b)
        {
            if (b.Owner != 2) return;
            b.Owner = 0;
            b.HaveTarget = false;
            b.RestPos = b.TargetPos; b.RestRot = b.TargetRot;
            b.IgnoreUntil = Time.unscaledTime + 2f;
            try
            {
                b.R.transform.position = b.TargetPos;
                b.R.transform.rotation = b.TargetRot;
                b.R.isKinematic = b.RemoteKinematic;
                if (!b.RemoteKinematic) b.R.Sleep();
            }
            catch { }
        }

        // ---- snapshots (host) ----------------------------------------------------------

        private void SendSnapshotPart(Func<byte[], bool> send)
        {
            foreach (var o in _objs)
                if (o.Tag != null && !o.Gone && send(TagBody(o.Hash, o.Tag, true))) Sent++;
            // Actives in chunks of 200, the clip table and the moved bodies.
            int chunks = 0;
            for (int i = 0; i < _objs.Count; i += 200)
            {
                int n = Math.Min(200, _objs.Count - i);
                var list = new List<(uint, byte)>(n);
                for (int k = i; k < i + n; k++)
                {
                    var o = _objs[k];
                    if (o.Noisy) continue;
                    list.Add((o.Hash, (byte)(o.Active && !o.Gone ? 1 : 0)));
                }
                var body = new byte[3 + list.Count * 5];
                body[0] = KActive; body[1] = (byte)Math.Min(255, list.Count); body[2] = 0;
                // count can exceed 255: use a 16-bit count in bytes 1..2
                BitConverter.GetBytes((ushort)list.Count).CopyTo(body, 1);
                body[0] = KActive | 0x80;   // snapshot flavour: 16-bit count
                for (int k = 0; k < list.Count; k++)
                {
                    BitConverter.GetBytes(list[k].Item1).CopyTo(body, 3 + k * 5);
                    body[7 + k * 5] = list[k].Item2;
                }
                if (send(body)) { Sent++; chunks++; }
            }
            foreach (var a in _anims)
            {
                if (a.Door || a.Last == null) continue;
                var body = ClipBody(a.Hash, a.Last);
                body[body.Length - 1] = 1;   // snapshot: jump to the end, do not replay
                if (send(body)) Sent++;
            }
            foreach (var b in _bodies)
            {
                if (!b.Moved || b.Owner != 0 || b.R == null) continue;
                if (send(BodyBody(KRest, b, b.R.transform))) Sent++;
            }
        }

        // ---- receive ------------------------------------------------------------------

        public Action<byte, byte> OnHide;   // kind 6: (from, spot) a player's hiding spot (HideSync)
        public Action<byte, byte> OnRevive; // kind 12: (from, target) a teammate revived a player (v0.16.0)
        public Action<byte, byte> OnEscape; // kind 13: (from, kind) a teammate escaped (v0.16.0)
        public Action<byte, byte, byte> OnGrannyHit; // kind 30: (from, kind, which Granny) a player hit Granny (v0.19.0, index v0.20.0)
        public Action<byte, byte> OnWindow;    // kind 40: (from, dir) a player climbed through the window (v0.19.0)
        public Action<byte, int> OnDay;        // kind 43: (from, day) the host's day (v0.19.2)
        public const byte KDay = 43;
        public Action<byte, MsgReader> OnDrop;   // kinds 7-9: DropSync
        public Action<byte, MsgReader> OnWell;   // kinds 20-21: WellSync (v0.17.1)

        public void OnMessage(MsgReader r, CoopRole role, Func<byte[], bool> send)
        {
            byte kind = r.Byte();
            if (kind == 6) { OnHide?.Invoke(r.From, r.Byte()); return; }
            if (kind == 12) { OnRevive?.Invoke(r.From, r.Byte()); return; }
            if (kind == EscapeSync.KEscape) { OnEscape?.Invoke(r.From, r.Byte()); return; }
            if (kind == GrannySync.KHit) { byte hk = r.Byte(); byte hi = r.Byte(); OnGrannyHit?.Invoke(r.From, hk, hi); return; }
            if (kind == GrannyCrowd.KExtras) { GrannyCrowd.OnExtras(r); return; }
            if (kind == PlayerEvents.KWindow) { OnWindow?.Invoke(r.From, r.Byte()); return; }
            if (kind == KDay) { int d = r.Byte() | (r.Byte() << 8); OnDay?.Invoke(r.From, d); return; }
            if (kind >= WorldExtras.KCall && kind <= WorldExtras.KShared && kind != PlayerEvents.KWindow) { WorldExtras.OnMessage(kind, r); return; }
            if (kind == EscapeSync.KProgress) { uint pm = r.Byte() | ((uint)r.Byte() << 8) | ((uint)r.Byte() << 16) | ((uint)r.Byte() << 24); EscapeSync.OnProgress(pm); return; }
            if ((kind >= DropSync.KSpawn && kind <= DropSync.KDespawn) || kind == DropSync.KList) { OnDrop?.Invoke(kind, r); return; }
            if (kind == WellSync.KPose || kind == WellSync.KReq) { OnWell?.Invoke(kind, r); return; }
            if (!_indexed) return;
            if (kind == KTag)
            {
                uint th = r.U32(); string tg = r.Str(); bool tsnap = r.Byte() == 1;
                if (!_objByHash.TryGetValue(th, out var to) || to.Tag == null || to.Gone) return;
                if (tsnap && role == CoopRole.Host) return;
                if (tsnap && to.TagPendingUntil > Time.unscaledTime)
                {
                    if (tg == to.Tag) to.TagPendingUntil = 0f;
                    return;
                }
                if (tsnap && Time.unscaledTime - to.LocalAt < 2.5f) return;
                string cur;
                try { cur = to.Go.tag; } catch { return; }
                if (cur == tg) return;
                try { to.Go.tag = tg; } catch (Exception e) { LoggerUtil.Log("COOP world: tag FAILED " + tg + ": " + e.Message); return; }
                to.Tag = tg;
                to.TagRemoteUntil = Time.unscaledTime + 1f;
                AppliedTags++;
                LoggerUtil.Log($"COOP world: {(tsnap ? "snapshot" : "remote")} tag {tg} on {Short(to.Path)}");
                return;
            }
            Recv++;
            float now = Time.unscaledTime;
            if ((kind & 0x7F) == KActive)
            {
                bool snap = (kind & 0x80) != 0;
                int n = snap ? (r.Byte() | (r.Byte() << 8)) : r.Byte();
                var echo = role == CoopRole.Host && !snap ? new List<(uint, byte)>() : null;
                int changed = 0;
                for (int i = 0; i < n; i++)
                {
                    uint h = r.U32(); bool on = r.Byte() != 0;
                    if (!_objByHash.TryGetValue(h, out var o) || o.Noisy) continue;
                    if (snap && role == CoopRole.Host) continue;
                    if (snap && o.PendingUntil > now)
                    {
                        // The host's table shows our change: confirmed.
                        if ((on ? 1 : 0) == o.PendingVal) { o.PendingUntil = 0f; continue; }
                        continue;   // still on its way (re-sent every 2 s)
                    }
                    if (snap && now - o.LocalAt < 2.5f) continue;
                    if (o.Gone) continue;
                    bool cur;
                    try { cur = o.Go.activeSelf; } catch { continue; }
                    if (cur == on) continue;
                    try { o.Go.SetActive(on); } catch { continue; }
                    o.Active = on;
                    o.RemoteUntil = now + 1f;
                    changed++;
                    AppliedActive++;
                    echo?.Add((h, (byte)(on ? 1 : 0)));
                    if (!snap || o.SnapFixes++ < 3) LoggerUtil.Log($"COOP world: {(snap ? "snapshot" : "remote")} {(on ? "on " : "off")} {Short(o.Path)}");
                    // A guest object the host's table keeps correcting is driven by
                    // the guest's own game every frame: stop fighting it.
                    if (snap && o.SnapFixes > 3 && !o.Noisy)
                    {
                        o.Noisy = true; NoisyCount++;
                        LoggerUtil.Log("COOP world: '" + Short(o.Path) + "' keeps reverting here, left out");
                    }
                }
                if (snap && changed > 0) LoggerUtil.Log("COOP world: snapshot changed " + changed + " objects");
                // Host: a guest's change is now the world; tell the guest it stuck
                // (and any later guest) by the next snapshot - nothing else to do.
            }
            else if (kind == KClip)
            {
                uint h = r.U32(); string clip = r.Str(); bool snap = r.Byte() == 1;
                if (!_animByHash.TryGetValue(h, out var a) || a.Door || a.A == null) return;
                if (snap && a.Last == clip) return;
                if (snap && role == CoopRole.Host) return;
                a.Last = clip;
                a.RemoteUntil = now + 0.5f;
                try
                {
                    if (snap)
                    {
                        // Show the end pose without replaying sounds or the motion.
                        var st = a.A[clip];
                        if (st != null && st.clip != null) st.clip.SampleAnimation(a.A.gameObject, st.length);
                    }
                    else a.A.Play(clip);
                    for (int i = 0; i < a.Clips.Length; i++) if (a.Clips[i] == clip) a.Playing[i] = !snap;
                    AppliedClips++;
                    LoggerUtil.Log($"COOP world: remote clip {clip}{(snap ? " (end pose)" : "")} on {Short(a.Path)}");
                }
                catch (Exception e) { LoggerUtil.Log("COOP world: clip FAILED " + clip + ": " + e.Message); }
                // Host echoes a guest's clip so a third state never forms (one guest today).
            }
            else if (kind == KBody || kind == KRest)
            {
                uint h = r.U32();
                var p = new Vector3(r.Float(), r.Float(), r.Float());
                var q = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
                bool kin = r.Byte() == 1;
                if (!_bodyByHash.TryGetValue(h, out var b) || b.R == null) return;
                // Both ends knocked the same thing: the host's motion wins.
                if (b.Owner == 1 && role == CoopRole.Host) return;
                var t = b.R.transform;
                if (kind == KRest && b.Owner == 0)
                {
                    // A snapshot or the end of a remote move: snap if it is off.
                    if ((t.position - p).sqrMagnitude < 0.0025f && Quaternion.Angle(t.rotation, q) < 3f) return;
                }
                if (b.Owner != 2)
                {
                    b.Owner = 2;
                    try { b.R.isKinematic = true; } catch { }
                    LoggerUtil.Log("COOP world: remote body " + Short(b.Path) + (kind == KRest ? " placed" : " moving"));
                }
                b.TargetPos = p; b.TargetRot = q; b.HaveTarget = true;
                b.RemoteKinematic = kin;
                b.RemoteSeen = now;
                b.Moved = true;
                AppliedBodies++;
                if (kind == KRest) Release(b);
            }
        }

        private static string Short(string path)
        {
            var parts = path.Split('/');
            for (int i = 0; i < parts.Length; i++) { int k = parts[i].LastIndexOf('#'); if (k > 0) parts[i] = parts[i].Substring(0, k); }
            return parts.Length <= 3 ? string.Join("/", parts) : parts[0] + "/../" + parts[parts.Length - 2] + "/" + parts[parts.Length - 1];
        }

        /// <summary>QA (--coop-worldtest): play one prop clip, shove one body.</summary>
        public void QaPlayClip(string clip)
        {
            foreach (var a in _anims)
            {
                if (a.Door || a.A == null) continue;
                foreach (var c in a.Clips)
                    if (c == clip) { try { a.A.Play(c); LoggerUtil.Log("COOP world QA: played " + c + " on " + Short(a.Path)); } catch { } return; }
            }
            LoggerUtil.Log("COOP world QA: no clip " + clip);
        }

        public void QaShove(string root)
        {
            foreach (var b in _bodies)
            {
                if (b.R == null || !b.Path.StartsWith(root + "#")) continue;
                try
                {
                    if (b.R.isKinematic) continue;
                    b.R.WakeUp();
                    b.R.AddForce(new Vector3(0f, 2f, 3f), ForceMode.VelocityChange);
                    LoggerUtil.Log("COOP world QA: shoved " + Short(b.Path) + " from " + b.R.transform.position);
                    return;
                }
                catch { }
            }
            LoggerUtil.Log("COOP world QA: nothing to shove in " + root);
        }

        public string Status()
        {
            int owned = 0, remote = 0;
            foreach (var b in _bodies) { if (b.Owner == 1) owned++; else if (b.Owner == 2) remote++; }
            return $"world={(_indexed ? _objs.Count + "/" + _anims.Count + "/" + _bodies.Count : "-")} wSent={Sent} wRecv={Recv} " +
                   $"wAct={AppliedActive} wClip={AppliedClips} wTag={AppliedTags} wBody={AppliedBodies} wResent={Resent} noisy={NoisyCount} own={owned}/{remote}";
        }

        /// <summary>QA: fingerprint of the non-noisy active flags.</summary>
        public string Fingerprint()
        {
            if (!_indexed) return "not-ready";
            uint h = 2166136261u; int n = 0;
            foreach (var o in _objs)
            {
                if (o.Noisy) continue;
                bool a = !o.Gone && o.Go != null && o.Go.activeSelf;
                h ^= o.Hash; h *= 16777619u; h ^= a ? 1u : 0u; h *= 16777619u; n++;
            }
            return n + ":" + h.ToString("X8");
        }
    }
}
