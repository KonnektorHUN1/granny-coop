using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// v0.19.0: house mechanics the other syncs never saw (owner playtest list).
    ///
    /// 1. Method mirror. Some mechanisms run only in the game of the player who
    ///    used them: the cellar elevator (elevatorController.ElevatorGo /
    ///    CallElevatorDown / DoorsCloseOpen), the cellar's sliding number tiles
    ///    (plattaflyttas.MovePlatta), the spider dying (spiderControll.spiderIsDead).
    ///    A postfix tells the others which object it was (its index among the
    ///    objects of that type, ordered by hierarchy path) and they call the same
    ///    method on their copy.
    /// 2. One-way flags, OR-ed between all games every second: the playhouse
    ///    cogwheels (PlayHouseLock.kugg1OK / kugg2OK: its Update opens the little
    ///    window once both are in) and the steel door's plate (SkjutplattaDoor).
    /// 3. The remote control's lock (UseRemote): on unlock the game re-tags the
    ///    door, swaps the lock objects and turns the lamp green, only here. The
    ///    others get the tag, the objects' active states and the lamp colour.
    /// 4. Spiders (host owns them, like Granny): the attic spider (spiderControll)
    ///    and the cellar's mother spider (MomSpiderHead). The host sends their
    ///    poses and animation state; a guest pins its copies there (its own AI
    ///    still decides whether its player gets bitten, as with Granny).
    /// 5. Granny's bear traps: only the host's Granny drops them (a guest's own
    ///    dropBearTrap is skipped); each new trap is announced with an id and the
    ///    guests place one too; a trap gone anywhere goes everywhere.
    /// 6. Crossbow darts: a dart flying in one game is copied, as a visual only,
    ///    into the others (its hit on Granny is mirrored by GrannySync).
    /// </summary>
    internal static class WorldExtras
    {
        public const byte KCall = 32, KFlags = 33, KRemote = 34, KActors = 35, KTrap = 36, KTrapGone = 37, KDart = 38, KWeapon = 39;

        public static Func<byte[], bool> Send = _ => false;
        public static bool Connected, IsHost, InScene;
        public static Func<EnemyAIGranny> Granny = () => null;
        public static int Calls, CallsApplied, FlagFixes, ActorsIn, TrapsOut, TrapsIn, DartsOut, DartsIn;

        // ---- object index --------------------------------------------------------

        private static string PathOf(Transform t)
        {
            var parts = new List<string>();
            try { for (var x = t; x != null; x = x.parent) parts.Add(x.name); } catch { }
            parts.Reverse();
            return string.Join("/", parts);
        }

        private sealed class Kind
        {
            public string Name;
            public Func<MonoBehaviour[]> Find;
            public MonoBehaviour[] Cached = new MonoBehaviour[0];
            public float CachedAt = -99f;
            public string[] Methods = new string[0];
            public PropertyInfo[] Flags = new PropertyInfo[0];
            public bool[] Last = new bool[0];   // flattened per instance x flag
        }

        private static readonly List<Kind> _kinds = new List<Kind>();

        private static Kind K<T>(string[] methods, string[] flags) where T : MonoBehaviour
        {
            var k = new Kind
            {
                Name = typeof(T).Name,
                Find = () =>
                {
                    var a = UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    return a.Select(x => (MonoBehaviour)x).OrderBy(x => PathOf(x.transform), StringComparer.Ordinal).ToArray();
                },
                Methods = methods ?? new string[0],
                Flags = (flags ?? new string[0]).Select(f => typeof(T).GetProperty(f, BindingFlags.Public | BindingFlags.Instance)).Where(p => p != null).ToArray(),
            };
            _kinds.Add(k);
            return k;
        }

        private static MonoBehaviour[] Instances(Kind k)
        {
            float now = Time.unscaledTime;
            if (now - k.CachedAt > 5f || k.Cached.Any(x => x == null))
            {
                try { k.Cached = k.Find(); } catch { k.Cached = new MonoBehaviour[0]; }
                k.CachedAt = now;
            }
            return k.Cached;
        }

        // ---- install ---------------------------------------------------------------

        private static bool _installed;
        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            K<elevatorController>(new[] { "ElevatorGo", "CallElevatorDown", "DoorsCloseOpen" }, null);
            K<plattaflyttas>(new[] { "MovePlatta" }, null);
            K<spiderControll>(new[] { "spiderIsDead" }, new[] { "spiderDead" });
            K<PlayHouseLock>(null, new[] { "kugg1OK", "kugg2OK" });
            K<PickUp>(null, new[] { "kugg1OK", "kugg2OK" });   // the playhouse cogwheels live here
            K<SkjutplattaDoor>(null, new[] { "doorUnlocked", "doorUnlockedArrow" });

            var h = new HarmonyLib.Harmony("grannycoop.worldextras");
            var post = new HarmonyMethod(typeof(WorldExtras).GetMethod(nameof(CallPost), BindingFlags.NonPublic | BindingFlags.Static));
            int n = 0;
            for (int ki = 0; ki < _kinds.Count; ki++)
            {
                var k = _kinds[ki];
                var t = typeof(Il2Cpp.EnemyAIGranny).Assembly.GetType("Il2Cpp." + k.Name);
                foreach (var m in k.Methods)
                {
                    try { h.Patch(t.GetMethod(m, BindingFlags.Public | BindingFlags.Instance), postfix: post); n++; }
                    catch (Exception e) { LoggerUtil.Log("COOP extras: patch " + k.Name + "." + m + " FAILED: " + e.Message); }
                }
            }
            try
            {
                h.Patch(typeof(EnemyAIGranny).GetMethod("dropBearTrap", BindingFlags.Public | BindingFlags.Instance),
                        prefix: new HarmonyMethod(typeof(WorldExtras).GetMethod(nameof(DropTrapPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                n++;
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: patch dropBearTrap FAILED: " + e.Message); }
            LoggerUtil.Log("COOP extras: patched " + n + " methods");
        }

        public static void Reset()
        {
            foreach (var k in _kinds) { k.Cached = new MonoBehaviour[0]; k.CachedAt = -99f; k.Last = new bool[0]; }
            _flagAt = 0f;
            _remote = null; _remoteSeen = false; _remoteUnlocked = false;
            _actors.Clear(); _actorsBound = false; _actorAt = 0f;
            _traps.Clear(); _trapPtr.Clear(); _trapScanAt = 0f; _nextTrap = 1; _trapsPrimed = false; _qaStep = 0;
            _darts.Clear(); _dartScanAt = 0f; _dartTpl = null;
            _inv = null; _pick = null; _hadShot = _hadBow = _lastShot = _lastBow = false; _shotKnown = _bowKnown = -1;
        }

        // ---- 1. method mirror -------------------------------------------------------

        private static bool _mirroring;
        private static readonly Dictionary<int, float> _callAt = new Dictionary<int, float>();
        private static readonly Dictionary<int, float> _gotAt = new Dictionary<int, float>();

        private static void CallPost(MonoBehaviour __instance, MethodBase __originalMethod)
        {
            if (_mirroring || !Connected || __instance == null || __originalMethod == null) return;
            try
            {
                string tn = __originalMethod.DeclaringType.Name;
                for (int ki = 0; ki < _kinds.Count; ki++)
                {
                    var k = _kinds[ki];
                    if (k.Name != tn) continue;
                    int mi = Array.IndexOf(k.Methods, __originalMethod.Name);
                    if (mi < 0) return;
                    var inst = Instances(k);
                    int ii = -1;
                    for (int i = 0; i < inst.Length; i++) if (inst[i] != null && inst[i].Pointer == __instance.Pointer) { ii = i; break; }
                    if (ii < 0) { k.CachedAt = -99f; inst = Instances(k); for (int i = 0; i < inst.Length; i++) if (inst[i] != null && inst[i].Pointer == __instance.Pointer) { ii = i; break; } }
                    if (ii < 0) return;
                    // Some of these run on several frames in a row: one message.
                    int key = (ki << 24) | (mi << 16) | ii;
                    float now = Time.unscaledTime;
                    if (_callAt.TryGetValue(key, out var at) && now - at < 0.5f) return;
                    _callAt[key] = now;
                    // The game ran it here on its own just after a player's call
                    // arrived (an elevator's automatic return): not news.
                    if (_gotAt.TryGetValue(key, out var got) && now - got < 3f) return;
                    if (Send(new byte[] { KCall, (byte)ki, (byte)mi, (byte)ii, (byte)(ii >> 8) })) Calls++;
                    LoggerUtil.Log("COOP extras: " + k.Name + "#" + ii + "." + __originalMethod.Name + " here, telling the others");
                    return;
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: call post FAILED: " + e.Message); }
        }

        private static void OnCall(byte from, MsgReader r)
        {
            int ki = r.Byte(), mi = r.Byte(), ii = r.Byte() | (r.Byte() << 8);
            if (ki >= _kinds.Count) return;
            var k = _kinds[ki];
            if (mi >= k.Methods.Length) return;
            var inst = Instances(k);
            if (ii >= inst.Length || inst[ii] == null) { LoggerUtil.Log("COOP extras: no " + k.Name + "#" + ii + " here"); return; }
            var mb = inst[ii];
            int key = (ki << 24) | (mi << 16) | ii;
            float tnow = Time.unscaledTime;
            _gotAt[key] = tnow;
            // It already ran here a moment ago (everyone's game did it at once).
            if (_callAt.TryGetValue(key, out var mine) && tnow - mine < 3f) { LoggerUtil.Log("COOP extras: " + k.Name + "#" + ii + "." + k.Methods[mi] + " already ran here"); return; }
            _mirroring = true;
            try
            {
                var t = typeof(Il2Cpp.EnemyAIGranny).Assembly.GetType("Il2Cpp." + k.Name);
                var typed = Activator.CreateInstance(t, mb.Pointer);
                var res = t.GetMethod(k.Methods[mi], BindingFlags.Public | BindingFlags.Instance).Invoke(typed, null);
                if (res is Il2CppSystem.Collections.IEnumerator en) mb.StartCoroutine(en);
                CallsApplied++;
                LoggerUtil.Log("COOP extras: player " + from + " used " + k.Name + "#" + ii + "." + k.Methods[mi] + ", same here");
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: " + k.Name + "." + k.Methods[mi] + " FAILED: " + (e.InnerException ?? e).Message); }
            finally { _mirroring = false; }
        }

        // ---- 2. one-way flags -----------------------------------------------------------

        private static float _flagAt;

        private static void TickFlags(float now)
        {
            if (now < _flagAt) return;
            bool resync = (int)(now / 5f) != (int)(_flagAt / 5f);
            _flagAt = now + 1f;
            for (int ki = 0; ki < _kinds.Count; ki++)
            {
                var k = _kinds[ki];
                if (k.Flags.Length == 0) continue;
                var inst = Instances(k);
                if (k.Last.Length != inst.Length * k.Flags.Length) k.Last = new bool[inst.Length * k.Flags.Length];
                for (int i = 0; i < inst.Length && i < 255; i++)
                {
                    if (inst[i] == null) continue;
                    object typed;
                    try { typed = Activator.CreateInstance(inst[i].GetType() == typeof(MonoBehaviour) ? k.Flags[0].DeclaringType : inst[i].GetType(), inst[i].Pointer); } catch { continue; }
                    byte mask = 0; bool changed = false;
                    for (int f = 0; f < k.Flags.Length && f < 8; f++)
                    {
                        bool v = false;
                        try { v = (bool)k.Flags[f].GetValue(typed); } catch { }
                        if (v) mask |= (byte)(1 << f);
                        int li = i * k.Flags.Length + f;
                        if (v && !k.Last[li]) { changed = true; LoggerUtil.Log("COOP extras: " + k.Name + "#" + i + "." + k.Flags[f].Name + " set here"); }
                        k.Last[li] = v;
                    }
                    if (mask != 0 && (changed || resync)) Send(new byte[] { KFlags, (byte)ki, (byte)i, mask });
                }
            }
        }

        private static void OnFlags(byte from, MsgReader r)
        {
            int ki = r.Byte(), i = r.Byte(), mask = r.Byte();
            if (ki >= _kinds.Count) return;
            var k = _kinds[ki];
            var inst = Instances(k);
            if (i >= inst.Length || inst[i] == null) return;
            object typed;
            try { typed = Activator.CreateInstance(k.Flags[0].DeclaringType, inst[i].Pointer); } catch { return; }
            for (int f = 0; f < k.Flags.Length && f < 8; f++)
            {
                if ((mask & (1 << f)) == 0) continue;
                try
                {
                    if ((bool)k.Flags[f].GetValue(typed)) continue;
                    k.Flags[f].SetValue(typed, true);
                    FlagFixes++;
                    LoggerUtil.Log("COOP extras: player " + from + " set " + k.Name + "#" + i + "." + k.Flags[f].Name + ", same here");
                }
                catch { }
            }
        }

        // ---- 3. remote-control lock -------------------------------------------------------

        private static UseRemote _remote;
        private static bool _remoteSeen, _remoteUnlocked, _remoteApplying;

        private static GameObject[] RemoteParts(UseRemote u) =>
            new[] { u.doorLock, u.doorLockCollider, u.doorLockOpen, u.doorLockClosed };

        private static void TickRemote()
        {
            if (_remote == null)
            {
                if (_remoteSeen) return;
                _remoteSeen = true;
                try { var a = UnityEngine.Object.FindObjectsByType<UseRemote>(FindObjectsInactive.Include, FindObjectsSortMode.None); if (a.Length > 0) _remote = a[0]; } catch { }
                if (_remote == null) return;
                try { _remoteUnlocked = _remote.doorUnlocked; } catch { }
            }
            bool now;
            try { now = _remote.doorUnlocked; } catch { _remote = null; return; }
            if (now && !_remoteUnlocked && !_remoteApplying)
            {
                try
                {
                    using (var ms = new System.IO.MemoryStream())
                    using (var w = new System.IO.BinaryWriter(ms))
                    {
                        w.Write(KRemote);
                        w.Write(_remote.door != null ? _remote.door.tag : "");
                        byte act = 0; var parts = RemoteParts(_remote);
                        for (int i = 0; i < parts.Length; i++) if (parts[i] != null && parts[i].activeSelf) act |= (byte)(1 << i);
                        w.Write(act);
                        Color c = Color.green;
                        try { if (_remote.lamp != null) c = _remote.lamp.material.color; } catch { }
                        w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a);
                        Send(ms.ToArray());
                    }
                    LoggerUtil.Log("COOP extras: remote lock opened here (door tag '" + (_remote.door != null ? _remote.door.tag : "-") + "')");
                }
                catch (Exception e) { LoggerUtil.Log("COOP extras: remote send FAILED: " + e.Message); }
            }
            _remoteUnlocked = now;
        }

        private static void OnRemote(byte from, MsgReader r)
        {
            string tag = r.Str(); int act = r.Byte();
            var c = new Color(r.Float(), r.Float(), r.Float(), r.Float());
            if (_remote == null) { _remoteSeen = false; TickRemote(); }
            if (_remote == null) return;
            _remoteApplying = true;
            try
            {
                _remote.doorUnlocked = true;
                _remoteUnlocked = true;
                if (!string.IsNullOrEmpty(tag) && _remote.door != null) _remote.door.tag = tag;
                var parts = RemoteParts(_remote);
                for (int i = 0; i < parts.Length; i++) if (parts[i] != null) parts[i].SetActive((act & (1 << i)) != 0);
                try { if (_remote.lamp != null) _remote.lamp.material.color = c; } catch { }
                LoggerUtil.Log("COOP extras: player " + from + " opened the remote lock, same here (tag '" + tag + "')");
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: remote apply FAILED: " + e.Message); }
            finally { _remoteApplying = false; }
        }

        // ---- 4. spiders (host-owned actors) -------------------------------------------------

        private sealed class Actor
        {
            public string Name;
            public Transform T;
            public Animator Anim;
            public Animation Legacy;
            public bool HasTarget;
            public Vector3 Pos; public Quaternion Rot;
            public int State; public string Clip;
            public int ShownState; public string ShownClip;
        }

        private static readonly List<Actor> _actors = new List<Actor>();
        private static bool _actorsBound;
        private static float _actorAt, _actorBindAt;

        private static void BindActors(float now)
        {
            if (_actorsBound || now < _actorBindAt) return;
            _actorBindAt = now + 3f;
            try
            {
                var sp = UnityEngine.Object.FindObjectsByType<spiderControll>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                    .OrderBy(x => PathOf(x.transform), StringComparer.Ordinal).ToArray();
                var mom = UnityEngine.Object.FindObjectsByType<MomSpiderHead>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                    .OrderBy(x => PathOf(x.transform), StringComparer.Ordinal).ToArray();
                if (sp.Length == 0 && mom.Length == 0) return;
                foreach (var s in sp)
                    _actors.Add(new Actor { Name = "spider", T = s.transform, Anim = s.spider2AnimHolder, Legacy = s.gameObject.GetComponentInChildren<Animation>(true) });
                foreach (var m in mom)
                {
                    _actors.Add(new Actor { Name = "momspider", T = m.transform, Anim = m.gameObject.GetComponentInChildren<Animator>(true), Legacy = m.gameObject.GetComponentInChildren<Animation>(true) });
                    if (!IsHost) { try { if (m.agent != null) m.agent.enabled = false; } catch { } }
                }
                _actorsBound = true;
                LoggerUtil.Log("COOP extras: spiders bound: " + string.Join(", ", _actors.Select(a => a.Name + "(" + (a.Anim != null ? "animator" : a.Legacy != null ? "animation" : "no anim") + ")")));
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: spider bind FAILED: " + e.Message); _actors.Clear(); }
        }

        private static string Playing(Animation a)
        {
            if (a == null) return "";
            try
            {
                string best = ""; float w = -1f;
                var e = a.GetEnumerator();
                while (e.MoveNext())
                {
                    var st = e.Current != null ? e.Current.TryCast<AnimationState>() : null;
                    if (st != null && st.enabled && st.weight > w) { w = st.weight; best = st.name; }
                }
                return best ?? "";
            }
            catch { return ""; }
        }

        private static void TickActorsHost(float now)
        {
            if (!_actorsBound || now < _actorAt) return;
            _actorAt = now + 0.1f;
            using (var ms = new System.IO.MemoryStream())
            using (var w = new System.IO.BinaryWriter(ms))
            {
                w.Write(KActors); w.Write((byte)_actors.Count);
                foreach (var a in _actors)
                {
                    Vector3 p = Vector3.zero; Quaternion q = Quaternion.identity; int st = 0; string clip = "";
                    try { p = a.T.position; q = a.T.rotation; } catch { }
                    try { if (a.Anim != null && a.Anim.isActiveAndEnabled) st = a.Anim.GetCurrentAnimatorStateInfo(0).fullPathHash; } catch { }
                    clip = Playing(a.Legacy);
                    w.Write(p.x); w.Write(p.y); w.Write(p.z); w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
                    w.Write(st); w.Write(clip);
                }
                Send(ms.ToArray());
            }
        }

        private static void OnActors(MsgReader r)
        {
            if (IsHost) return;
            int n = r.Byte();
            for (int i = 0; i < n; i++)
            {
                var p = new Vector3(r.Float(), r.Float(), r.Float());
                var q = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
                int st = (int)r.U32(); string clip = r.Str();
                if (i >= _actors.Count) continue;
                var a = _actors[i];
                if (!a.HasTarget) LoggerUtil.Log("COOP extras: following the host's " + a.Name);
                a.HasTarget = true; a.Pos = p; a.Rot = q; a.State = st; a.Clip = clip;
            }
            ActorsIn++;
        }

        /// <summary>Guest, LateUpdate: the spiders where the host has them.</summary>
        public static void LateTick(float dt)
        {
            if (IsHost || !InScene) return;
            float k = 1f - Mathf.Exp(-15f * dt);
            foreach (var a in _actors)
            {
                if (!a.HasTarget || a.T == null) continue;
                try
                {
                    var t = a.T;
                    bool snap = (t.position - a.Pos).sqrMagnitude > 9f;
                    t.SetPositionAndRotation(snap ? a.Pos : Vector3.Lerp(t.position, a.Pos, k), snap ? a.Rot : Quaternion.Slerp(t.rotation, a.Rot, k));
                    if (a.Anim != null && a.State != 0 && a.State != a.ShownState)
                    {
                        if (a.Anim.HasState(0, a.State)) a.Anim.CrossFadeInFixedTime(a.State, 0.15f, 0);
                        a.ShownState = a.State;
                    }
                    if (a.Legacy != null && !string.IsNullOrEmpty(a.Clip) && a.Clip != a.ShownClip)
                    {
                        if (a.Legacy.GetClip(a.Clip) != null) a.Legacy.CrossFade(a.Clip, 0.15f);
                        a.ShownClip = a.Clip;
                    }
                }
                catch { }
            }
        }

        // ---- 5. Granny's bear traps ------------------------------------------------------

        private sealed class Trap { public uint Id; public GameObject Go; }
        private static readonly Dictionary<uint, Trap> _traps = new Dictionary<uint, Trap>();
        private static readonly HashSet<IntPtr> _trapPtr = new HashSet<IntPtr>();
        private static float _trapScanAt;
        private static uint _nextTrap = 1;
        private static bool _trapsPrimed;

        private static bool DropTrapPrefix(ref Il2CppSystem.Collections.IEnumerator __result)
        {
            // A guest's own Granny never drops traps; the host's do, for everyone.
            if (!Connected || IsHost) return true;
            __result = new Il2CppSystem.Collections.ArrayList().GetEnumerator();
            return false;
        }

        private static void TickTraps(float now)
        {
            if (now < _trapScanAt) return;
            _trapScanAt = now + 0.5f;
            BearTrap[] all;
            try { all = UnityEngine.Object.FindObjectsByType<BearTrap>(FindObjectsInactive.Exclude, FindObjectsSortMode.None); } catch { return; }
            var live = new HashSet<IntPtr>();
            foreach (var b in all)
            {
                if (b == null) continue;
                IntPtr p = b.gameObject.Pointer;
                live.Add(p);
                if (_trapPtr.Contains(p)) continue;
                _trapPtr.Add(p);
                // Traps already in the scene at start are the house's own.
                if (!_trapsPrimed || !IsHost) continue;
                uint id = _nextTrap++;
                _traps[id] = new Trap { Id = id, Go = b.gameObject };
                var t = b.transform;
                using (var ms = new System.IO.MemoryStream())
                using (var w = new System.IO.BinaryWriter(ms))
                {
                    w.Write(KTrap); w.Write(id); w.Write(b.gameObject.name ?? "");
                    var pp = t.position; var q = t.rotation;
                    w.Write(pp.x); w.Write(pp.y); w.Write(pp.z); w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
                    if (Send(ms.ToArray())) TrapsOut++;
                }
                LoggerUtil.Log("COOP extras: Granny dropped a trap at " + t.position + ", id " + id);
            }
            _trapsPrimed = true;
            foreach (var tr in _traps.Values.ToList())
            {
                bool alive;
                try { alive = tr.Go != null && tr.Go.activeInHierarchy && live.Contains(tr.Go.Pointer); } catch { alive = false; }
                if (alive) continue;
                _traps.Remove(tr.Id);
                Send(new byte[] { KTrapGone, (byte)tr.Id, (byte)(tr.Id >> 8), (byte)(tr.Id >> 16), (byte)(tr.Id >> 24) });
                LoggerUtil.Log("COOP extras: trap " + tr.Id + " gone here, telling the others");
            }
        }

        private static void OnTrap(MsgReader r)
        {
            uint id = r.U32(); string name = r.Str();
            var p = new Vector3(r.Float(), r.Float(), r.Float());
            var q = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
            if (_traps.ContainsKey(id)) return;
            var ai = Granny();
            GameObject tpl = null;
            try { tpl = ai != null ? (name.ToLowerInvariant().Contains("organic") && ai.bearTrapOrganic != null ? ai.bearTrapOrganic : ai.bearTrap) : null; } catch { }
            if (tpl == null) { LoggerUtil.Log("COOP extras: no bear trap to copy here"); return; }
            try
            {
                var go = UnityEngine.Object.Instantiate(tpl, p, q);
                go.SetActive(true);
                _trapPtr.Add(go.Pointer);
                _traps[id] = new Trap { Id = id, Go = go };
                TrapsIn++;
                LoggerUtil.Log("COOP extras: host's Granny dropped trap " + id + " at " + p + ", placed here");
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: trap copy FAILED: " + e.Message); }
        }

        private static void OnTrapGone(MsgReader r)
        {
            uint id = r.U32();
            if (!_traps.TryGetValue(id, out var tr)) return;
            _traps.Remove(id);
            try { if (tr.Go != null) UnityEngine.Object.Destroy(tr.Go); } catch { }
            LoggerUtil.Log("COOP extras: trap " + id + " gone on the peer, removed here");
        }

        // ---- 6. crossbow darts ---------------------------------------------------------------

        private static readonly HashSet<IntPtr> _darts = new HashSet<IntPtr>();
        private static float _dartScanAt;
        private static Rigidbody _dartTpl;

        private static void TickDarts(float now)
        {
            if (now < _dartScanAt) return;
            _dartScanAt = now + 0.05f;
            arrowHit[] all;
            try { all = UnityEngine.Object.FindObjectsByType<arrowHit>(FindObjectsInactive.Exclude, FindObjectsSortMode.None); } catch { return; }
            foreach (var a in all)
            {
                if (a == null) continue;
                var go = a.gameObject;
                if (!_darts.Add(go.Pointer)) continue;
                if (go.name.StartsWith("GrannyCoop")) continue;
                var rb = go.GetComponent<Rigidbody>();
                if (rb == null) continue;
                Vector3 v; try { v = rb.linearVelocity; } catch { continue; }
                if (v.sqrMagnitude < 4f) continue;   // lying around, not flying
                var t = go.transform; var p = t.position; var q = t.rotation;
                using (var ms = new System.IO.MemoryStream())
                using (var w = new System.IO.BinaryWriter(ms))
                {
                    w.Write(KDart);
                    w.Write(p.x); w.Write(p.y); w.Write(p.z); w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
                    w.Write(v.x); w.Write(v.y); w.Write(v.z);
                    if (Send(ms.ToArray())) DartsOut++;
                }
                LoggerUtil.Log("COOP extras: dart fired here at " + p + " v=" + v.magnitude.ToString("F1"));
            }
        }

        private static void OnDart(byte from, MsgReader r)
        {
            var p = new Vector3(r.Float(), r.Float(), r.Float());
            var q = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
            var v = new Vector3(r.Float(), r.Float(), r.Float());
            if (_dartTpl == null)
            {
                try { var sa = UnityEngine.Object.FindObjectsByType<ShootArrow>(FindObjectsInactive.Include, FindObjectsSortMode.None); if (sa.Length > 0) _dartTpl = sa[0].arrow; } catch { }
            }
            if (_dartTpl == null) { LoggerUtil.Log("COOP extras: no dart to copy here"); return; }
            try
            {
                var rb = UnityEngine.Object.Instantiate(_dartTpl, p, q);
                var go = rb.gameObject;
                go.name = "GrannyCoop_Dart";
                go.tag = "Untagged";
                _darts.Add(go.Pointer);
                // A picture of the shot only: the hit itself is the shooter's.
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true)) { try { mb.enabled = false; } catch { } }
                foreach (var c in go.GetComponentsInChildren<Collider>(true)) { try { c.isTrigger = false; } catch { } }
                go.SetActive(true);
                rb.isKinematic = false;
                rb.linearVelocity = v;
                UnityEngine.Object.Destroy(go, 3f);
                DartsIn++;
                LoggerUtil.Log("COOP extras: player " + from + " fired a dart, shown here");
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: dart copy FAILED: " + e.Message); }
        }

        // ---- 7. loaded weapons ----------------------------------------------------------------
        //
        // Whether the shotgun (InventoryController / PickUp.oldShotgunLoaded) and the
        // crossbow (InventoryController.armborstArrowOK) are loaded is kept by the
        // holder's game only. The holder says so; whoever picks the weapon up next
        // gets it as it was (owner report: "when the shotgun is loaded it's not synced").

        private static InventoryController _inv;
        private static PickUp _pick;
        private static float _weapAt;
        private static bool _hadShot, _hadBow, _lastShot, _lastBow;
        private static int _shotKnown = -1, _bowKnown = -1;   // -1 unknown, 0/1 last loaded state anyone reported

        private static void TickWeapons(float now)
        {
            if (now < _weapAt) return;
            _weapAt = now + 0.3f;
            try
            {
                if (_inv == null) { var a = UnityEngine.Object.FindObjectsByType<InventoryController>(FindObjectsInactive.Include, FindObjectsSortMode.None); if (a.Length > 0) _inv = a[0]; }
                if (_pick == null) { var a = UnityEngine.Object.FindObjectsByType<PickUp>(FindObjectsInactive.Include, FindObjectsSortMode.None); if (a.Length > 0) _pick = a[0]; }
                if (_inv == null) return;
                bool haveShot = _inv.haveoldShotgun, haveBow = _inv.havearmborst;
                bool shot = _inv.oldShotgunLoaded || (_pick != null && _pick.oldShotgunLoaded);
                bool bow = _inv.armborstArrowOK;
                if (haveShot && !_hadShot && _shotKnown >= 0 && shot != (_shotKnown == 1))
                {
                    shot = _shotKnown == 1;
                    _inv.oldShotgunLoaded = shot; if (_pick != null) _pick.oldShotgunLoaded = shot;
                    LoggerUtil.Log("COOP extras: picked up the shotgun " + (shot ? "loaded" : "empty") + ", as its last holder left it");
                }
                if (haveBow && !_hadBow && _bowKnown >= 0 && bow != (_bowKnown == 1))
                {
                    bow = _bowKnown == 1;
                    _inv.armborstArrowOK = bow;
                    LoggerUtil.Log("COOP extras: picked up the crossbow " + (bow ? "loaded" : "empty") + ", as its last holder left it");
                }
                if (haveShot && (shot != _lastShot || !_hadShot)) { _shotKnown = shot ? 1 : 0; Send(new byte[] { KWeapon, 1, (byte)_shotKnown }); }
                if (haveBow && (bow != _lastBow || !_hadBow)) { _bowKnown = bow ? 1 : 0; Send(new byte[] { KWeapon, 2, (byte)_bowKnown }); }
                _hadShot = haveShot; _hadBow = haveBow; _lastShot = shot; _lastBow = bow;
            }
            catch { _inv = null; _pick = null; }
        }

        private static void OnWeapon(byte from, MsgReader r)
        {
            int which = r.Byte(), loaded = r.Byte();
            if (which == 1) _shotKnown = loaded; else if (which == 2) _bowKnown = loaded;
            LoggerUtil.Log("COOP extras: player " + from + "'s " + (which == 1 ? "shotgun" : "crossbow") + " is " + (loaded == 1 ? "loaded" : "empty"));
        }

        // ---- frame + messages --------------------------------------------------------------

        public static void Tick()
        {
            if (!InScene) return;
            float now = Time.unscaledTime;
            BindActors(now);
            if (!Connected) return;
            TickFlags(now);
            TickRemote();
            TickDarts(now);
            TickWeapons(now);
            TickTraps(now);
            if (IsHost) TickActorsHost(now);
        }

        public static bool OnMessage(byte kind, MsgReader r)
        {
            switch (kind)
            {
                case KCall: OnCall(r.From, r); return true;
                case KFlags: OnFlags(r.From, r); return true;
                case KRemote: OnRemote(r.From, r); return true;
                case KActors: OnActors(r); return true;
                case KTrap: if (!IsHost) OnTrap(r); return true;
                case KTrapGone: OnTrapGone(r); return true;
                case KDart: OnDart(r.From, r); return true;
                case KWeapon: OnWeapon(r.From, r); return true;
            }
            return false;
        }

        // ---- QA (--coop-extrastest) ------------------------------------------------------------

        private static int _qaStep;
        public static void QaTick(float sceneClock, Transform player)
        {
            if (!Connected) return;
            try
            {
                if (_qaStep == 0 && sceneClock > 45f)
                {
                    _qaStep = 1;
                    var e = UnityEngine.Object.FindObjectsByType<elevatorController>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    LoggerUtil.Log("COOP extras QA: elevators=" + e.Length);
                    if (e.Length > 0) e[0].DoorsCloseOpen();
                }
                if (_qaStep == 1 && sceneClock > 50f)
                {
                    _qaStep = 2;
                    var t = Instances(_kinds[1]);
                    LoggerUtil.Log("COOP extras QA: tiles=" + t.Length);
                    if (t.Length > 0) new plattaflyttas(t[0].Pointer).MovePlatta();
                }
                if (_qaStep == 2 && sceneClock > 55f)
                {
                    _qaStep = 3;
                    var p = UnityEngine.Object.FindObjectsByType<PlayHouseLock>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    LoggerUtil.Log("COOP extras QA: playhouse locks=" + p.Length);
                    if (p.Length > 0) { p[0].kugg1OK = true; p[0].kugg2OK = true; }
                }
                if (_qaStep == 3 && sceneClock > 60f)
                {
                    _qaStep = 4;
                    var ai = Granny();
                    if (ai != null && IsHost) { LoggerUtil.Log("COOP extras QA: Granny drops a trap"); ai.StartCoroutine(ai.dropBearTrap()); }
                }
                if (_qaStep == 4 && sceneClock > 70f)
                {
                    _qaStep = 5;
                    var sa = UnityEngine.Object.FindObjectsByType<ShootArrow>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    if (sa.Length > 0 && sa[0].arrow != null && player != null)
                    {
                        var rb = UnityEngine.Object.Instantiate(sa[0].arrow, player.position + Vector3.up * 3f + player.forward, player.rotation);
                        rb.gameObject.SetActive(true);
                        rb.isKinematic = false;
                        rb.linearVelocity = player.forward * 25f;
                        LoggerUtil.Log("COOP extras QA: fired a dart (" + rb.gameObject.name + ")");
                    }
                    else LoggerUtil.Log("COOP extras QA: no crossbow dart template");
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras QA FAILED: " + e.Message); }
        }

        public static string Status() =>
            "xCall=" + Calls + "/" + CallsApplied + " xFlag=" + FlagFixes + " spiders=" + _actors.Count + (ActorsIn > 0 ? "(following)" : "") +
            " traps=" + _traps.Count + " trapOut/In=" + TrapsOut + "/" + TrapsIn + " darts=" + DartsOut + "/" + DartsIn;
    }
}
