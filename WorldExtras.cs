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
        public const byte KCall = 32, KFlags = 33, KRemote = 34, KActors = 35, KTrap = 36, KTrapGone = 37, KDart = 38, KWeapon = 39, KTrigger = 41, KShared = 42;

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
            /// <summary>v0.19.2: what a set flag means in the world, kept true here.</summary>
            public Action<object, int> OnTrue;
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
            // v0.19.2 (owner report: a shotgun part put on the table vanished for
            // both players): the table keeps which parts are in, and shows them.
            var shot = K<DeliverShotgunParts>(null, new[] { "shotgunPart1", "shotgunPart2", "shotgunPart3" });
            shot.OnTrue = (o, f) =>
            {
                var d = (DeliverShotgunParts)o;
                var table = f == 0 ? d.shotgunPart1Table : f == 1 ? d.shotgunPart2Table : d.shotgunPart3Table;
                if (table != null && !table.activeSelf) { table.SetActive(true); LoggerUtil.Log("COOP extras: shotgun part " + (f + 1) + " shown on the table"); }
            };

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
            // v0.19.1: scares that start when a player walks into a trigger
            // (owner report: Slendrina's mother crawling out from behind the
            // bookshelf was only seen by the player who set it off).
            TK<momStartCrawl>();
            TK<MomTeleport>();
            var tpost = new HarmonyMethod(typeof(WorldExtras).GetMethod(nameof(TriggerPost), BindingFlags.NonPublic | BindingFlags.Static));
            foreach (var k in _triggers)
            {
                try
                {
                    var t = typeof(Il2Cpp.EnemyAIGranny).Assembly.GetType("Il2Cpp." + k.Name);
                    h.Patch(t.GetMethod("OnTriggerEnter", BindingFlags.Public | BindingFlags.Instance), postfix: tpost);
                    n++;
                }
                catch (Exception e) { LoggerUtil.Log("COOP extras: patch " + k.Name + ".OnTriggerEnter FAILED: " + e.Message); }
            }
            LoggerUtil.Log("COOP extras: patched " + n + " methods");
        }

        public static void Reset()
        {
            foreach (var k in _kinds) { k.Cached = new MonoBehaviour[0]; k.CachedAt = -99f; k.Last = new bool[0]; }
            foreach (var k in _triggers) { k.Cached = new MonoBehaviour[0]; k.CachedAt = -99f; }
            _shared.Clear(); _sharedPtr.Clear(); _sharedBound = false; _sharedBindAt = 0f;
            foreach (var t in _sharedTpl.Values) { try { if (t != null) UnityEngine.Object.Destroy(t); } catch { } }
            _sharedTpl.Clear(); _tplByName.Clear();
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

        // ---- 1c. shared scene items (v0.19.1) ------------------------------------------------
        //
        // The key Slendrina's mother drops (momCrawl.carve) is a hidden object that
        // every game switches on by itself when she dies. It was taken for a fresh
        // drop and copied to the others, so each game had two keys, and picking one
        // up left the other lying (owner report). Now these are one shared item:
        // DropSync leaves them alone, and when one is picked up (gone) in any game
        // it goes in every game - also if that game only switches it on later.

        private sealed class Shared { public GameObject Go; public bool WasActive; public bool PeerGone; public string Tag; public string Root; public bool Detached; public PropertyInfo Have; }
        private static readonly List<Shared> _shared = new List<Shared>();
        private static readonly HashSet<IntPtr> _sharedPtr = new HashSet<IntPtr>();
        private static readonly Dictionary<string, GameObject> _sharedTpl = new Dictionary<string, GameObject>();
        private static GameObject _sharedTplRoot;
        private static bool _sharedBound;
        private static float _sharedBindAt;

        private static readonly Dictionary<string, GameObject> _tplByName = new Dictionary<string, GameObject>();
        private static readonly HashSet<string> SharedRoots = new HashSet<string> { "OldMom_Crawl" };

        private static void BindShared(float now)
        {
            if (_sharedBound || now < _sharedBindAt) return;
            _sharedBindAt = now + 3f;
            try
            {
                // Items hidden inside an event's own object at the start: each game
                // switches its copy on when the event plays (the mother carries
                // OldMom_Crawl/SpiderMomKeyParent/SpiderMomKeyHolder/SpiderKey).
                // Not the house's other hidden item copies: those are the random
                // item spots, which ItemSync's placement handles.
                var tags = new HashSet<string>(DropSync.Tags);
                var hidden = new List<GameObject>();
                foreach (var t in UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (t == null) continue;
                    var g = t.gameObject;
                    string tg; try { tg = g.tag; } catch { continue; }
                    if (!tags.Contains(tg) || g.activeInHierarchy) continue;
                    if (!SharedRoots.Contains(t.root.name)) continue;
                    hidden.Add(g);
                }
                hidden = hidden.OrderBy(g => PathOf(g.transform), StringComparer.Ordinal).ToList();
                if (_sharedTplRoot == null) { _sharedTplRoot = new GameObject("GrannyCoop_SharedTemplates"); _sharedTplRoot.SetActive(false); }
                // The crossbow dart's model, for dropped/flying darts.
                try
                {
                    var sa = UnityEngine.Object.FindObjectsByType<ShootArrow>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    if (sa.Length > 0 && sa[0].arrow != null) _tplByName[sa[0].arrow.gameObject.name] = sa[0].arrow.gameObject;
                }
                catch { }
                foreach (var key in hidden)
                {
                    string tag = ""; try { tag = key.tag; } catch { }
                    var have = typeof(InventoryController).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(p => p.PropertyType == typeof(bool) && string.Equals(p.Name, "have" + tag, StringComparison.OrdinalIgnoreCase));
                    _shared.Add(new Shared { Go = key, WasActive = key.activeInHierarchy, Tag = tag, Root = key.transform.root.name, Have = have });
                    foreach (var t in key.GetComponentsInChildren<Transform>(true)) _sharedPtr.Add(t.gameObject.Pointer);
                    if (!string.IsNullOrEmpty(tag) && tag != "Untagged" && !_sharedTpl.ContainsKey(tag))
                    {
                        var c = UnityEngine.Object.Instantiate(key, _sharedTplRoot.transform);
                        c.name = key.name;
                        c.transform.localScale = key.transform.lossyScale;
                        c.SetActive(true);   // under an inactive root: still hidden
                        _sharedTpl[tag] = c;
                        if (!_tplByName.ContainsKey(key.name)) _tplByName[key.name] = c;
                    }
                }
                _sharedBound = true;
                LoggerUtil.Log("COOP extras: shared items: " + string.Join(", ", _shared.Select(s => s.Go.name + "(" + s.Tag + ")")));
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: shared bind FAILED: " + e.Message); }
        }

        /// <summary>DropSync: one of the shared items (not a drop of ours).</summary>
        public static bool IsShared(GameObject go)
        {
            if (go == null || _sharedPtr.Count == 0) return false;
            try { return _sharedPtr.Contains(go.Pointer); } catch { return false; }
        }

        /// <summary>DropSync: a clean model to copy for a dropped item with this tag.</summary>
        public static GameObject SharedTemplate(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return null;
            return _sharedTpl.TryGetValue(tag, out var t) && t != null ? t : null;
        }

        /// <summary>DropSync: the right model for a dropped item, by its name first
        /// (a flying dart is "ShootArrowParent(Clone)"; copying any object with the
        /// arrow tag gave a syringe), then by a shared item's tag.</summary>
        public static GameObject TemplateFor(string tag, string name)
        {
            string b = name ?? "";
            if (b.EndsWith("(Clone)")) b = b.Substring(0, b.Length - 7);
            if (_tplByName.TryGetValue(b, out var byName) && byName != null) return byName;
            return SharedTemplate(tag);
        }

        private static void TickShared()
        {
            for (int i = 0; i < _shared.Count; i++)
            {
                var s = _shared[i];
                bool alive;
                try { alive = s.Go != null && s.Go.activeInHierarchy; } catch { alive = false; }
                if (alive && s.PeerGone)
                {
                    // Someone has it already; our game only now dropped its copy.
                    try { UnityEngine.Object.Destroy(s.Go); } catch { }
                    s.Go = null; s.WasActive = false;
                    LoggerUtil.Log("COOP extras: shared item " + i + " appeared here but was already picked up, removed");
                    continue;
                }
                if (alive)
                {
                    try { if (s.Go.transform.root.name != s.Root) s.Detached = true; } catch { }
                }
                // Gone here: picked up only if it had left the mother first, or our
                // player now has it (not when she is removed with the key still on her).
                bool picked = false;
                if (s.WasActive && !alive && !s.PeerGone)
                {
                    picked = s.Detached;
                    if (!picked && s.Have != null)
                    {
                        try
                        {
                            if (_inv == null) { var a = UnityEngine.Object.FindObjectsByType<InventoryController>(FindObjectsInactive.Include, FindObjectsSortMode.None); if (a.Length > 0) _inv = a[0]; }
                            picked = _inv != null && (bool)s.Have.GetValue(_inv);
                        }
                        catch { }
                    }
                    if (!picked) LoggerUtil.Log("COOP extras: shared item " + i + " went away here without a pick-up (left alone)");
                }
                if (picked)
                {
                    s.PeerGone = true;
                    Send(new byte[] { KShared, (byte)i, 0 });
                    LoggerUtil.Log("COOP extras: shared item " + i + " (" + s.Tag + ") picked up here, telling the others");
                }
                s.WasActive = alive;
            }
        }

        private static void OnShared(byte from, MsgReader r)
        {
            int i = r.Byte(), state = r.Byte();
            if (i >= _shared.Count || state != 0) return;
            var s = _shared[i];
            if (s.PeerGone) return;
            s.PeerGone = true;
            bool alive;
            try { alive = s.Go != null && s.Go.activeInHierarchy; } catch { alive = false; }
            if (alive) { try { UnityEngine.Object.Destroy(s.Go); } catch { } s.Go = null; }
            s.WasActive = false;
            LoggerUtil.Log("COOP extras: player " + from + " picked up shared item " + i + " (" + s.Tag + ")" + (alive ? ", removed here" : ""));
        }

        // ---- 1b. trigger mirror (v0.19.1) ---------------------------------------------------
        //
        // When the local player walks into one of these triggers, the others run
        // the same OnTriggerEnter with their own player's collider, so the scare
        // plays in every game exactly as the game itself plays it.

        private static readonly List<Kind> _triggers = new List<Kind>();
        public static Func<Collider> LocalPlayerCollider = () => null;
        public static Func<GameObject, bool> IsIndexed = _ => false;
        public static Func<GameObject> LocalPlayer = () => null;

        private static void TK<T>() where T : MonoBehaviour
        {
            _triggers.Add(new Kind
            {
                Name = typeof(T).Name,
                Find = () =>
                {
                    var a = UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    return a.Select(x => (MonoBehaviour)x).OrderBy(x => PathOf(x.transform), StringComparer.Ordinal).ToArray();
                },
            });
        }

        private static void TriggerPost(MonoBehaviour __instance, Collider other, MethodBase __originalMethod)
        {
            if (_mirroring || !Connected || __instance == null || other == null || __originalMethod == null) return;
            try
            {
                // Only our own player walking in counts (not a dropped item, not Granny).
                var me = LocalPlayer();
                if (me == null || !other.transform.IsChildOf(me.transform)) return;
                string tn = __originalMethod.DeclaringType.Name;
                for (int ki = 0; ki < _triggers.Count; ki++)
                {
                    var k = _triggers[ki];
                    if (k.Name != tn) continue;
                    var inst = Instances(k);
                    int ii = -1;
                    for (int i = 0; i < inst.Length; i++) if (inst[i] != null && inst[i].Pointer == __instance.Pointer) { ii = i; break; }
                    if (ii < 0) { k.CachedAt = -99f; inst = Instances(k); for (int i = 0; i < inst.Length; i++) if (inst[i] != null && inst[i].Pointer == __instance.Pointer) { ii = i; break; } }
                    if (ii < 0) return;
                    int key = (0x40 << 24) | (ki << 16) | ii;
                    float now = Time.unscaledTime;
                    if (_callAt.TryGetValue(key, out var at) && now - at < 2f) return;
                    _callAt[key] = now;
                    if (_gotAt.TryGetValue(key, out var got) && now - got < 3f) return;
                    if (Send(new byte[] { KTrigger, (byte)ki, (byte)ii, (byte)(ii >> 8) })) Calls++;
                    LoggerUtil.Log("COOP extras: walked into " + k.Name + "#" + ii + ", telling the others");
                    return;
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: trigger post FAILED: " + e.Message); }
        }

        private static void OnTrigger(byte from, MsgReader r)
        {
            int ki = r.Byte(), ii = r.Byte() | (r.Byte() << 8);
            if (ki >= _triggers.Count) return;
            var k = _triggers[ki];
            var inst = Instances(k);
            if (ii >= inst.Length || inst[ii] == null) { LoggerUtil.Log("COOP extras: no " + k.Name + "#" + ii + " here"); return; }
            int key = (0x40 << 24) | (ki << 16) | ii;
            float tnow = Time.unscaledTime;
            _gotAt[key] = tnow;
            if (_callAt.TryGetValue(key, out var mine) && tnow - mine < 3f) return;
            var col = LocalPlayerCollider();
            if (col == null) { LoggerUtil.Log("COOP extras: no local player collider for " + k.Name); return; }
            _mirroring = true;
            try
            {
                var t = typeof(Il2Cpp.EnemyAIGranny).Assembly.GetType("Il2Cpp." + k.Name);
                var typed = Activator.CreateInstance(t, inst[ii].Pointer);
                t.GetMethod("OnTriggerEnter", BindingFlags.Public | BindingFlags.Instance).Invoke(typed, new object[] { col });
                CallsApplied++;
                string extra = "";
                try { var sc = typed as momStartCrawl; if (sc != null && sc.momCrawl != null) extra = " (crawling mother active=" + sc.momCrawl.activeSelf + ")"; } catch { }
                LoggerUtil.Log("COOP extras: player " + from + " walked into " + k.Name + "#" + ii + ", same here" + extra);
            }
            catch (Exception e) { LoggerUtil.Log("COOP extras: " + k.Name + " trigger FAILED: " + (e.InnerException ?? e).Message); }
            finally { _mirroring = false; }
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
                        if (v && k.OnTrue != null) { try { k.OnTrue(typed, f); } catch { } }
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
                    if (k.OnTrue != null) { try { k.OnTrue(typed, f); } catch { } }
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
                    // v0.19.1: DropSync streams the flying dart itself (a dart is an
                    // item); counted here only, not sent twice.
                    DartsOut++;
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
            BindShared(now);
            if (!Connected) return;
            TickShared();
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
                case KTrigger: OnTrigger(r.From, r); return true;
                case KShared: OnShared(r.From, r); return true;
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
                if (_qaStep == 5 && sceneClock > 80f)
                {
                    _qaStep = 6;
                    var sc = UnityEngine.Object.FindObjectsByType<momStartCrawl>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    var col = LocalPlayerCollider();
                    LoggerUtil.Log("COOP extras QA: bookshelf triggers=" + sc.Length + " collider=" + (col != null ? col.name + "/" + col.tag : "-") +
                                   (sc.Length > 0 ? " momCrawl active=" + (sc[0].momCrawl != null && sc[0].momCrawl.activeSelf) : ""));
                    if (sc.Length > 0 && col != null)
                    {
                        sc[0].OnTriggerEnter(col);
                        LoggerUtil.Log("COOP extras QA: walked into the bookshelf trigger, momCrawl active=" + (sc[0].momCrawl != null && sc[0].momCrawl.activeSelf));
                    }
                }
                if (_qaStep == 6 && sceneClock > 125f)
                {
                    _qaStep = 7;
                    // Drop a key the way the game does after a pick-up: a fresh copy in the world.
                    var s = _shared.FirstOrDefault(x => !string.IsNullOrEmpty(x.Tag));
                    var tpl = s != null ? SharedTemplate(s.Tag) : null;
                    if (tpl != null && player != null)
                    {
                        var c = UnityEngine.Object.Instantiate(tpl, player.position + player.forward * 1.5f + Vector3.up * 2f, Quaternion.identity);
                        c.name = tpl.name + "(Clone)";
                        c.transform.SetParent(null, true);
                        c.SetActive(true);
                        LoggerUtil.Log("COOP extras QA: dropped a copy of the key (" + s.Tag + ")");
                    }
                    else LoggerUtil.Log("COOP extras QA: no shared key to drop");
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

        /// <summary>QA (--coop-shotguntest): 60 s in, shotgun part 2 goes on the table here.</summary>
        public static void QaShotgun(float sceneClock)
        {
            if (_qaShotDone || sceneClock < 60f || !Connected) return;
            _qaShotDone = true;
            var d = UnityEngine.Object.FindObjectsByType<DeliverShotgunParts>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            LoggerUtil.Log("COOP extras QA: shotgun tables=" + d.Length);
            if (d.Length > 0) { d[0].shotgunPart2 = true; if (d[0].shotgunPart2Table != null) d[0].shotgunPart2Table.SetActive(true); LoggerUtil.Log("COOP extras QA: put shotgun part 2 on the table"); }
        }
        private static bool _qaShotDone;

        /// <summary>QA (--coop-keytest): 115 s in, pick up the mother's key here.</summary>
        public static void QaKey(float sceneClock, bool pick)
        {
            if (!Connected) return;
            if (!_qaKeyShown && sceneClock > 100f)
            {
                _qaKeyShown = true;
                var k = _shared.FirstOrDefault(x => x.Go != null);
                LoggerUtil.Log("COOP extras QA: the mother drops her key here (" + (k != null ? PathOf(k.Go.transform) : "none") + ")");
                if (k != null && !k.Go.activeInHierarchy)
                {
                    for (var t = k.Go.transform; t != null; t = t.parent) if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
                    k.Go.transform.SetParent(null, true);   // falls out of her mouth
                }
            }
            if (!pick || _qaKeyDone || sceneClock < 115f) return;
            _qaKeyDone = true;
            var s = _shared.FirstOrDefault(x => x.Go != null && x.Go.activeInHierarchy);
            LoggerUtil.Log("COOP extras QA: keys " + string.Join(",", _shared.Select(x => x.Go != null && x.Go.activeInHierarchy ? "lying" : "-")));
            if (s != null)
            {
                LoggerUtil.Log("COOP extras QA: picking up the key");
                try { if (s.Have != null && _inv != null) s.Have.SetValue(_inv, true); } catch { }
                UnityEngine.Object.Destroy(s.Go);
            }
        }
        private static bool _qaKeyDone, _qaKeyShown;
        public static void QaReset() { _qaShotDone = false; }

        public static string Status() =>
            "xCall=" + Calls + "/" + CallsApplied + " xFlag=" + FlagFixes + " spiders=" + _actors.Count + (ActorsIn > 0 ? "(following)" : "") +
            " traps=" + _traps.Count + " trapOut/In=" + TrapsOut + "/" + TrapsIn + " darts=" + DartsOut + "/" + DartsIn;
    }
}
