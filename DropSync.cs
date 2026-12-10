using System;
using System.Collections.Generic;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// Dropped items (v0.14.0). A drop in the game instantiates a fresh copy of
    /// the item (e.g. "Vas(Clone)") with the item's tag; picking one up raycasts
    /// for that tag and destroys the object (PickUp, build 26572705). Neither is
    /// part of the house's own objects, so WorldSync cannot see them, and
    /// matching them to inventory names (ItemSync) missed most items.
    /// Here: any active object carrying an item tag that is not one of the
    /// house's own objects is a dropped item. Its dropper announces it (tag,
    /// name, pose) and streams its pose while it falls; the peer makes a copy of
    /// its own object with that tag at the same place. When either end's copy
    /// disappears (picked up), the other end removes its own.
    /// </summary>
    internal sealed class DropSync
    {
        public const byte KSpawn = 7, KMove = 8, KDespawn = 9, KList = 11;

        public static string[] Tags => ItemTags;
        private static readonly string[] ItemTags =
        {
            "wrench", "woodenstick", "wheelcrank", "weaponkey", "vas2", "vas", "topplock", "teddy",
            "tb4", "tb3", "tb2", "tb1", "stortkugg", "spiderkey", "specialkey", "sparkplug",
            "shotgunp3", "shotgunp2", "shotgunp1", "shotgun", "screwdriver", "safekey", "rustypadlockkey",
            "remotecontrol", "playhousekey", "planka", "pepperspray", "message", "melon", "meat",
            "kugg2", "kugg1", "hanglockkey", "hammer", "gascan", "freezetrap", "exitkey", "deadrat",
            "christmasbomb", "chaincutter", "carkey", "carbattery", "camera", "brunnsvevpickup", "book",
            "birdseed", "battery", "avbitare", "arrow", "armborst", "ammo", "bluekabel",
        };

        private sealed class Inst
        {
            public uint Id;
            public GameObject Go;
            public bool Mine;
            public Vector3 SentPos;
            public Quaternion SentRot;
            public float SeenAt;
            public bool Announced;
            public float LastSend;
            public Vector3 TargetPos;     // remote copies glide to the dropper's pose
            public Quaternion TargetRot;
            public bool HasTarget;
            public string Tag;
            public string Name;
        }

        // v0.15.0: ids picked up here (or removed on the peer's word), so a
        // late or repeated list does not bring them back.
        private readonly Dictionary<uint, float> _dead = new Dictionary<uint, float>();
        private float _listAt;
        public int Reconciled;

        private readonly List<string> _tags = new List<string>();
        private readonly Dictionary<uint, Inst> _byId = new Dictionary<uint, Inst>();
        private readonly Dictionary<IntPtr, Inst> _byPtr = new Dictionary<IntPtr, Inst>();
        private bool _tagsChecked;
        private uint _next = 1;
        private float _scanAccum;
        public int Spawned, Despawned, Announced, MovesIn;

        public Func<GameObject, bool> IsHouseObject = _ => false;
        public Func<string, string, GameObject> Template = (t, n) => null;

        public void Reset()
        {
            foreach (var i in _byId.Values)
                if (!i.Mine) { try { if (i.Go != null) UnityEngine.Object.Destroy(i.Go); } catch { } }
            _byId.Clear(); _byPtr.Clear();
            _dead.Clear();
            _scanAccum = 0f;
            try { if (_tplRoot != null) UnityEngine.Object.Destroy(_tplRoot); } catch { }
            _tplRoot = null; _tpl.Clear(); _tags.Clear(); _tagsChecked = false;
        }

        // One hidden copy per item tag, made while the house still has all its
        // items: a pickup destroys the object, and the peer may drop that item
        // here later.
        private GameObject _tplRoot;
        private readonly Dictionary<string, GameObject> _tpl = new Dictionary<string, GameObject>();

        private GameObject Tpl(string tag, string name)
        {
            // v0.19.1: the item's own model by name (darts), or a shared scene item's.
            var shared = WorldExtras.TemplateFor(tag, name);
            if (shared != null) return shared;
            var live = Template(tag, name);
            if (live != null) return live;
            return _tpl.TryGetValue(tag ?? "", out var t) ? t : null;
        }

        private void MakeTemplates()
        {
            try
            {
                _tplRoot = new GameObject("GrannyCoop_DropTemplates");
                _tplRoot.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_tplRoot);
                foreach (var tag in _tags)
                {
                    var src = Template(tag, null);
                    if (src == null) continue;
                    var c = UnityEngine.Object.Instantiate(src, _tplRoot.transform);
                    c.name = src.name;
                    c.transform.localScale = src.transform.lossyScale;
                    _tpl[tag] = c;
                }
                LoggerUtil.Log("COOP drops: templates for " + _tpl.Count + " item tags");
            }
            catch (Exception e) { LoggerUtil.Log("COOP drops: templates FAILED: " + e.Message); }
        }

        private void CheckTags()
        {
            _tagsChecked = true;
            foreach (var t in ItemTags)
            {
                try { GameObject.FindGameObjectsWithTag(t); _tags.Add(t); }
                catch { }   // a tag the build does not define
            }
            LoggerUtil.Log("COOP drops: " + _tags.Count + " item tags of " + ItemTags.Length);
            MakeTemplates();
        }

        private static bool Foreign(GameObject go)
        {
            try
            {
                var root = go.transform.root;
                string n = root.name;
                if (n == "Player" || n == "HandHoldObjects" || n.StartsWith("GrannyCoop")) return true;
                if (go.name.StartsWith("Coop") || go.name.StartsWith("GrannyCoop")) return true;
            }
            catch { return true; }
            return false;
        }

        public void Tick(float dt, bool ready, byte side, Func<byte[], bool> send)
        {
            if (!ready) return;
            if (!_tagsChecked) CheckTags();
            float now = Time.unscaledTime;

            // Remote copies: glide between the dropper's updates every frame
            // (v0.14.1; owner playtest: falling drops looked laggy).
            float k = 1f - Mathf.Exp(-25f * dt);
            foreach (var i in _byId.Values)
            {
                if (i.Mine || !i.HasTarget || i.Go == null) continue;
                try
                {
                    var t = i.Go.transform;
                    t.SetPositionAndRotation(Vector3.Lerp(t.position, i.TargetPos, k), Quaternion.Slerp(t.rotation, i.TargetRot, k));
                }
                catch { }
            }

            // Our own drops: stream the pose while it moves, 30 times a second.
            foreach (var i in _byId.Values)
            {
                if (!i.Mine || i.Go == null || !i.Announced) continue;
                try
                {
                    var t = i.Go.transform;
                    if (now - i.LastSend > 0.033f &&
                        ((t.position - i.SentPos).sqrMagnitude > 0.0001f || Quaternion.Angle(t.rotation, i.SentRot) > 1f))
                    {
                        i.LastSend = now;
                        i.SentPos = t.position; i.SentRot = t.rotation;
                        send(PoseBody(KMove, i.Id, null, null, t));
                    }
                }
                catch { }
            }

            _scanAccum += dt;
            if (_scanAccum < 0.1f) return;   // v0.14.1: catch a drop early in its fall
            _scanAccum = 0f;

            var seen = new HashSet<IntPtr>();
            foreach (var tag in _tags)
            {
                GameObject[] found;
                try { found = GameObject.FindGameObjectsWithTag(tag); } catch { continue; }
                foreach (var go in found)
                {
                    if (go == null) continue;
                    IntPtr p = go.Pointer;
                    seen.Add(p);
                    if (_byPtr.ContainsKey(p)) continue;
                    if (IsHouseObject(go) || Foreign(go)) continue;
                    // A new item object we did not make: our player dropped it.
                    var inst = new Inst { Id = ((uint)side << 24) | _next++, Go = go, Mine = true, SeenAt = now };
                    _byId[inst.Id] = inst; _byPtr[p] = inst;
                }
            }

            var gone = new List<Inst>();
            foreach (var i in _byId.Values)
            {
                bool alive;
                try { alive = i.Go != null && i.Go.activeInHierarchy; } catch { alive = false; }
                if (!alive) { gone.Add(i); continue; }
                if (i.Mine && !i.Announced)
                {
                    i.Announced = true;
                    i.LastSend = now;
                    var t = i.Go.transform;
                    i.SentPos = t.position; i.SentRot = t.rotation;
                    string tg = "";
                    try { tg = i.Go.tag; } catch { }
                    i.Tag = tg; i.Name = i.Go.name;
                    if (send(PoseBody(KSpawn, i.Id, tg, i.Go.name, t))) Announced++;
                    string pth = ""; try { for (var x = t; x != null; x = x.parent) pth = "/" + x.name + pth; } catch { }
                    LoggerUtil.Log("COOP drops: local drop " + i.Go.name + " (" + tg + ") at " + t.position + " id=" + i.Id.ToString("X") + " path=" + pth);
                }
            }
            foreach (var i in gone)
            {
                _byId.Remove(i.Id);
                _dead[i.Id] = now;
                foreach (var kv in new List<KeyValuePair<IntPtr, Inst>>(_byPtr)) if (kv.Value == i) _byPtr.Remove(kv.Key);
                if (i.Mine && !i.Announced) continue;
                send(new byte[] { KDespawn, (byte)i.Id, (byte)(i.Id >> 8), (byte)(i.Id >> 16), (byte)(i.Id >> 24) });
                LoggerUtil.Log("COOP drops: item id=" + i.Id.ToString("X") + " gone here (picked up), telling the peer");
            }
        }

        /// <summary>v0.15.0: every 5 s, the drops this end made (id, tag, name,
        /// pose). The peer creates any it is missing, drops any of ours it still
        /// has that are not listed, and tells us again about ids it picked up.</summary>
        public void TickList(float now, byte side, Func<byte[], bool> send)
        {
            if (now < _listAt) return;
            _listAt = now + 5f;
            foreach (var k in new List<uint>(_dead.Keys)) if (now - _dead[k] > 60f) _dead.Remove(k);
            using (var ms = new System.IO.MemoryStream())
            using (var bw = new System.IO.BinaryWriter(ms))
            {
                bw.Write(KList); bw.Write((uint)side);
                var mine = new List<Inst>();
                foreach (var i in _byId.Values) if (i.Mine && i.Announced && i.Go != null) mine.Add(i);
                bw.Write((byte)Math.Min(40, mine.Count));
                for (int n = 0; n < mine.Count && n < 40; n++)
                {
                    var i = mine[n];
                    Transform t; try { t = i.Go.transform; } catch { continue; }
                    bw.Write(i.Id); bw.Write(i.Tag ?? ""); bw.Write(i.Name ?? "");
                    var p = t.position; var q = t.rotation;
                    bw.Write(p.x); bw.Write(p.y); bw.Write(p.z); bw.Write(q.x); bw.Write(q.y); bw.Write(q.z); bw.Write(q.w);
                }
                // Ids we picked up recently that the peer made: say so again.
                var picked = new List<uint>();
                foreach (var k in _dead.Keys) if ((k >> 24) != side) picked.Add(k);
                bw.Write((byte)Math.Min(40, picked.Count));
                for (int n = 0; n < picked.Count && n < 40; n++) bw.Write(picked[n]);
                send(ms.ToArray());
            }
        }

        private void OnList(MsgReader r)
        {
            uint side = r.U32();
            int n = r.Byte();
            var listed = new HashSet<uint>();
            for (int k = 0; k < n; k++)
            {
                uint id = r.U32(); string tag = r.Str(); string name = r.Str();
                var pos = new Vector3(r.Float(), r.Float(), r.Float());
                var rot = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
                listed.Add(id);
                if (_dead.ContainsKey(id)) continue;   // we picked it up; our despawn will be repeated below
                if (!_byId.TryGetValue(id, out var inst))
                {
                    Reconciled++;
                    LoggerUtil.Log("COOP drops: resync - missing drop id=" + id.ToString("X") + " " + name);
                    Spawn(id, tag, name, pos, rot);
                }
                else { inst.TargetPos = pos; inst.TargetRot = rot; inst.HasTarget = true; }
            }
            // The peer's drops we still have but it no longer lists: picked up there.
            foreach (var i in new List<Inst>(_byId.Values))
            {
                if (i.Mine || (i.Id >> 24) != side || listed.Contains(i.Id)) continue;
                Reconciled++;
                LoggerUtil.Log("COOP drops: resync - drop id=" + i.Id.ToString("X") + " is gone on the peer, removing");
                Remove(i.Id);
            }
            // Ids of ours the peer says it picked up.
            int m = r.Byte();
            for (int k = 0; k < m; k++)
            {
                uint id = r.U32();
                if (_byId.TryGetValue(id, out var mine) && mine.Mine)
                {
                    Reconciled++;
                    LoggerUtil.Log("COOP drops: resync - peer picked up id=" + id.ToString("X") + ", removing ours");
                    Remove(id);
                }
            }
        }

        private void Remove(uint id)
        {
            if (!_byId.TryGetValue(id, out var d)) return;
            _byId.Remove(id);
            foreach (var kv in new List<KeyValuePair<IntPtr, Inst>>(_byPtr)) if (kv.Value == d) _byPtr.Remove(kv.Key);
            _dead[id] = Time.unscaledTime;
            try { if (d.Go != null) UnityEngine.Object.Destroy(d.Go); } catch { }
        }

        private static byte[] PoseBody(byte kind, uint id, string tag, string name, Transform t)
        {
            using (var ms = new System.IO.MemoryStream())
            using (var bw = new System.IO.BinaryWriter(ms))
            {
                bw.Write(kind); bw.Write(id);
                if (kind == KSpawn) { bw.Write(tag ?? ""); bw.Write(name ?? ""); }
                var p = t.position; var q = t.rotation;
                bw.Write(p.x); bw.Write(p.y); bw.Write(p.z);
                bw.Write(q.x); bw.Write(q.y); bw.Write(q.z); bw.Write(q.w);
                return ms.ToArray();
            }
        }

        public void OnMessage(byte kind, MsgReader r)
        {
            if (kind == KList) { OnList(r); return; }
            uint id = r.U32();
            if (kind == KDespawn)
            {
                if (_byId.ContainsKey(id))
                {
                    Remove(id);
                    Despawned++;
                    LoggerUtil.Log("COOP drops: peer picked up id=" + id.ToString("X") + ", removed here");
                }
                else
                {
                    // v0.19.0 (owner report: a quick drop and pick-up duplicated the
                    // item): the pick-up overtook the drop. Remember it, so the late
                    // drop does not leave a copy lying here.
                    _dead[id] = Time.unscaledTime;
                }
                return;
            }
            string tag = kind == KSpawn ? r.Str() : null;
            string name = kind == KSpawn ? r.Str() : null;
            var pos = new Vector3(r.Float(), r.Float(), r.Float());
            var rot = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());

            if (_dead.ContainsKey(id)) return;
            if (!_byId.TryGetValue(id, out var inst))
            {
                if (kind != KSpawn) return;
                inst = Spawn(id, tag, name, pos, rot);
                if (inst == null) return;
            }
            if (kind == KSpawn && !inst.HasTarget)
            {
                try { inst.Go.transform.SetPositionAndRotation(pos, rot); } catch { }
            }
            inst.TargetPos = pos; inst.TargetRot = rot; inst.HasTarget = true;
            if (kind == KMove) MovesIn++;
        }

        private Inst Spawn(uint id, string tag, string name, Vector3 pos, Quaternion rot)
        {
            Inst inst;
            {
                var tpl = Tpl(tag, name);
                if (tpl == null) { LoggerUtil.Log("COOP drops: no '" + tag + "' object here to copy for " + name); return null; }
                GameObject go;
                try
                {
                    go = UnityEngine.Object.Instantiate(tpl, pos, rot);
                    go.name = name;
                    go.transform.SetParent(null, true);
                    go.transform.localScale = tpl.transform.lossyScale;
                    go.SetActive(true);
                    // v0.19.1 (owner report: a dropped key was invisible for the
                    // other player): the model copied may have its mesh switched
                    // off or on a hidden child; show every mesh of the copy.
                    foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r == null) continue;
                        r.enabled = true;
                        for (var t = r.transform; t != null && t != go.transform; t = t.parent)
                            if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
                    }
                    // Its pose comes from the dropper; local physics would drift.
                    foreach (var rb in go.GetComponentsInChildren<Rigidbody>(true)) { rb.isKinematic = true; }
                    // v0.19.1: a copied dart must not hit Granny again here (the
                    // shooter's hit is mirrored by GrannySync).
                    foreach (var ah in go.GetComponentsInChildren<Il2Cpp.arrowHit>(true)) { try { ah.enabled = false; } catch { } }
                }
                catch (Exception e) { LoggerUtil.Log("COOP drops: copy FAILED for " + name + ": " + e.Message); return null; }
                inst = new Inst { Id = id, Go = go, Mine = false, Announced = true, Tag = tag, Name = name };
                _byId[id] = inst; _byPtr[go.Pointer] = inst;
                Spawned++;
                LoggerUtil.Log("COOP drops: peer dropped " + name + " (" + tag + ") at " + pos + ", copied '" + tpl.name + "', meshes shown " + go.GetComponentsInChildren<Renderer>(false).Length);
            }
            try { inst.Go.transform.SetPositionAndRotation(pos, rot); } catch { }
            inst.TargetPos = pos; inst.TargetRot = rot; inst.HasTarget = true;
            return inst;
        }

        public string Status() => $"drops={_byId.Count} dAnn={Announced} dSpawn={Spawned} dGone={Despawned} dMoves={MovesIn} dFix={Reconciled}";
    }
}
