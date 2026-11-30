using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// Escaping together (v0.16.0). The game's ways out (ISIL, build 26572705):
    ///   door   - CheckExitDoor.openExitdoor(), which fades and loads "EndScene"
    ///            (startEndScene's cutscene, then "Menu");
    ///   car    - checkTheCar.startEngine(); the drive-out ends in theEndCarEscape
    ///            (end text, then "Menu");
    ///   cellar - escapeSpiderCellarTrigger.OnTriggerEnter -> escapeCam().
    /// A way out only opens while the teammate is within reach (or dead - then
    /// they are left behind). The teammate's game runs the same escape at the same
    /// moment; a dead teammate goes back to the menu with the escaper, and the
    /// escaper's end screen names them: "LEFT BEHIND: name".
    /// </summary>
    internal static class EscapeSync
    {
        public const byte KEscape = 13;
        public const byte Door = 1, Car = 2, Cellar = 3;
        public const float Reach = 6f;

        /// <summary>v0.18.0: one other player, as the escape needs to know them.</summary>
        public struct Mate { public string Name; public bool Dead; public bool Known; public Vector3 Pos; }

        // Set by the mod every frame.
        public static bool Connected;
        public static bool LocalDead;
        public static Func<List<Mate>> Mates = () => new List<Mate>();
        public static Func<Vector3?> LocalPos = () => null;
        public static Func<byte[], bool> Send = _ => false;

        public static string Message;          // shown on screen while MessageUntil
        public static float MessageUntil;
        public static string LeftBehind;       // escaper's end screen
        public static bool PeerEscaped;        // we are the one left behind
        public static byte Escaping;           // our own escape in progress (kind)
        private static bool _passing;
        private static bool _installed;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                var h = new HarmonyLib.Harmony("grannycoop.escape");
                Patch(h, typeof(CheckExitDoor), "openExitdoor", nameof(DoorPrefix));
                Patch(h, typeof(checkTheCar), "startEngine", nameof(CarPrefix));
                Patch(h, typeof(escapeSpiderCellarTrigger), "OnTriggerEnter", nameof(CellarPrefix));
                LoggerUtil.Log("COOP escape: patched door, car and cellar escapes");
            }
            catch (Exception e) { LoggerUtil.Log("COOP escape: patch FAILED: " + e.GetType().Name + ": " + e.Message); }
        }

        private static void Patch(HarmonyLib.Harmony h, Type t, string method, string prefix)
        {
            var m = t.GetMethod(method, BindingFlags.Public | BindingFlags.Instance);
            h.Patch(m, prefix: new HarmonyMethod(typeof(EscapeSync).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static)));
        }

        public static void Reset()
        {
            Escaping = 0;
            Message = null;
        }

        private static Il2CppSystem.Collections.IEnumerator Empty() => new Il2CppSystem.Collections.ArrayList().GetEnumerator();

        /// <summary>May this end escape now? Says why not on screen.</summary>
        private static bool Gate(byte kind)
        {
            if (_passing || !Connected || LocalDead) return true;
            // v0.18.0: every living teammate must be within reach; the dead are
            // left behind.
            var me = LocalPos();
            var far = new List<string>();
            int living = 0;
            foreach (var m in Mates())
            {
                if (m.Dead) continue;
                living++;
                if (me.HasValue && m.Known && Vector3.Distance(me.Value, m.Pos) <= Reach) continue;
                far.Add(m.Name + " (" + (me.HasValue && m.Known ? Vector3.Distance(me.Value, m.Pos).ToString("F1") + " m)" : "not in reach)"));
            }
            if (far.Count == 0) return true;
            Message = living == 1 ? "Your teammate must be with you to escape" : "All your teammates must be with you to escape";
            MessageUntil = Time.unscaledTime + 3f;
            LoggerUtil.Log("COOP escape: " + Name(kind) + " blocked, too far: " + string.Join(", ", far));
            return false;
        }

        private static void Began(byte kind)
        {
            if (_passing) return;   // the peer's escape we are mirroring
            Escaping = kind;
            var dead = new List<string>();
            if (Connected) foreach (var m in Mates()) if (m.Dead && !string.IsNullOrEmpty(m.Name)) dead.Add(m.Name);
            LeftBehind = dead.Count > 0 ? string.Join(" & ", dead) : null;
            LoggerUtil.Log("COOP escape: " + Name(kind) + " escape started" + (LeftBehind != null ? ", " + LeftBehind + " is left behind" : ""));
            if (Connected) for (int i = 0; i < 3; i++) Send(new byte[] { KEscape, kind });
        }

        private static bool DoorPrefix(CheckExitDoor __instance, ref Il2CppSystem.Collections.IEnumerator __result)
        {
            if (!Gate(Door)) { __result = Empty(); return false; }
            Began(Door);
            return true;
        }

        private static bool CarPrefix(checkTheCar __instance, ref Il2CppSystem.Collections.IEnumerator __result)
        {
            if (!Gate(Car)) { __result = Empty(); return false; }
            Began(Car);
            return true;
        }

        private static bool CellarPrefix(escapeSpiderCellarTrigger __instance, Collider other)
        {
            try { if (other == null || other.gameObject.tag != "Player") return true; } catch { return true; }
            if (!Gate(Cellar)) return false;
            Began(Cellar);
            return true;
        }

        /// <summary>The teammate escaped: run the same escape here, or, if this
        /// player is dead, stay behind and follow them to the menu.</summary>
        public static void OnMessage(byte kind, string who, GameObject localPlayer)
        {
            if (Escaping != 0 || PeerEscaped) return;
            if (LocalDead)
            {
                PeerEscaped = true;
                Message = who + " escaped - you were left behind";
                MessageUntil = Time.unscaledTime + 30f;
                LoggerUtil.Log("COOP escape: peer escaped by " + Name(kind) + ", we are left behind");
                return;
            }
            Escaping = kind;
            LoggerUtil.Log("COOP escape: peer escaped by " + Name(kind) + ", escaping with them");
            _passing = true;
            try
            {
                if (kind == Door)
                {
                    var d = UnityEngine.Object.FindObjectsByType<CheckExitDoor>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    if (d.Length > 0) d[0].StartCoroutine(d[0].openExitdoor());
                }
                else if (kind == Car)
                {
                    // The driver's drive-out ends in theEndCarEscape; show ours.
                    var c = UnityEngine.Object.FindObjectsByType<theEndCarEscape>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    if (c.Length > 0) c[0].gameObject.SetActive(true);
                }
                else if (kind == Cellar)
                {
                    var t = UnityEngine.Object.FindObjectsByType<escapeSpiderCellarTrigger>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    var col = localPlayer != null ? localPlayer.GetComponent<Collider>() : null;
                    if (t.Length > 0 && col != null) t[0].OnTriggerEnter(col);
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP escape: mirror FAILED: " + e.GetType().Name + ": " + e.Message); }
            finally { _passing = false; }
        }

        /// <summary>Car: the start only gates; the escape itself is the end
        /// sequence, which the driver reports when it begins.</summary>
        private static bool _carEndSeen;
        public static void Tick(string scene)
        {
            if (scene != "Scene") { _carEndSeen = false; return; }
            if (Escaping != Car || _carEndSeen) return;
            try
            {
                var c = UnityEngine.Object.FindObjectsByType<theEndCarEscape>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                if (c.Length > 0 && !_passing)
                {
                    _carEndSeen = true;
                    if (Connected) for (int i = 0; i < 3; i++) Send(new byte[] { KEscape, Car });
                    LoggerUtil.Log("COOP escape: car drove out");
                }
            }
            catch { }
        }

        /// <summary>Is an end text on screen (door, car or cellar ending)?</summary>
        public static bool EndTextUp()
        {
            try
            {
                foreach (var s in UnityEngine.Object.FindObjectsByType<startEndScene>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if ((s.theEndText1 != null && s.theEndText1.activeInHierarchy) || (s.theEndText2 != null && s.theEndText2.activeInHierarchy)) return true;
                foreach (var c in UnityEngine.Object.FindObjectsByType<theEndCarEscape>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (c.theEndTextImage != null && c.theEndTextImage.activeInHierarchy) return true;
                foreach (var t in UnityEngine.Object.FindObjectsByType<escapeSpiderCellarTrigger>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (t.theEndText != null && t.theEndText.activeInHierarchy) return true;
            }
            catch { }
            return false;
        }

        // ---- escape progress (v0.16.0) -----------------------------------------
        //
        // The exit door checks its own lock flags (CheckExitDoor.lampa1ok ...
        // extraLockPlaced) and the car its repair flags (checkTheCar.batteryOK,
        // topplockOK, sparkplugOK, fuelOK). Whoever removes a lock or fits a part
        // sets them in their own game only, so players who split the work could
        // never leave. They only ever go false -> true: each end sends its set
        // and the other adds it to its own.
        public const byte KProgress = 14;
        private static float _progAt;
        private static uint _sentMask = 0xFFFFFFFF;

        private static uint ReadMask(CheckExitDoor d, checkTheCar c)
        {
            uint m = 0;
            if (d != null)
            {
                if (d.lampa1ok) m |= 1u << 0; if (d.lampa2ok) m |= 1u << 1; if (d.planka1Bort) m |= 1u << 2;
                if (d.planka2Bort) m |= 1u << 3; if (d.hangLockBort) m |= 1u << 4; if (d.DpadlockBort) m |= 1u << 5;
                if (d.batteryLockOk) m |= 1u << 6; if (d.extremeLockOk) m |= 1u << 7; if (d.extraLockOK) m |= 1u << 8;
                if (d.extraLockPlaced) m |= 1u << 9;
            }
            if (c != null)
            {
                if (c.batteryOK) m |= 1u << 16; if (c.topplockOK) m |= 1u << 17;
                if (c.sparkplugOK) m |= 1u << 18; if (c.fuelOK) m |= 1u << 19;
            }
            return m;
        }

        private static void WriteMask(CheckExitDoor d, checkTheCar c, uint m)
        {
            if (d != null)
            {
                if ((m & 1u << 0) != 0) d.lampa1ok = true; if ((m & 1u << 1) != 0) d.lampa2ok = true;
                if ((m & 1u << 2) != 0) d.planka1Bort = true; if ((m & 1u << 3) != 0) d.planka2Bort = true;
                if ((m & 1u << 4) != 0) d.hangLockBort = true; if ((m & 1u << 5) != 0) d.DpadlockBort = true;
                if ((m & 1u << 6) != 0) d.batteryLockOk = true; if ((m & 1u << 7) != 0) d.extremeLockOk = true;
                if ((m & 1u << 8) != 0) d.extraLockOK = true; if ((m & 1u << 9) != 0) d.extraLockPlaced = true;
            }
            if (c != null)
            {
                if ((m & 1u << 16) != 0) c.batteryOK = true; if ((m & 1u << 17) != 0) c.topplockOK = true;
                if ((m & 1u << 18) != 0) c.sparkplugOK = true; if ((m & 1u << 19) != 0) c.fuelOK = true;
            }
        }

        private static CheckExitDoor Door1() { var a = UnityEngine.Object.FindObjectsByType<CheckExitDoor>(FindObjectsInactive.Include, FindObjectsSortMode.None); return a.Length > 0 ? a[0] : null; }
        private static checkTheCar Car1() { var a = UnityEngine.Object.FindObjectsByType<checkTheCar>(FindObjectsInactive.Include, FindObjectsSortMode.None); return a.Length > 0 ? a[0] : null; }

        public static void TickProgress(string scene)
        {
            if (scene != "Scene") { _sentMask = 0xFFFFFFFF; return; }
            float now = Time.unscaledTime;
            if (now < _progAt) return;
            _progAt = now + 1f;
            try
            {
                uint m = ReadMask(Door1(), Car1());
                // On a change at once, and every 5 s anyway (resync).
                if (m != _sentMask || (int)(now * 10) % 50 < 10)
                {
                    if (m != _sentMask && _sentMask != 0xFFFFFFFF) LoggerUtil.Log("COOP escape: progress now 0x" + m.ToString("X"));
                    _sentMask = m;
                    if (Connected) Send(new byte[] { KProgress, (byte)m, (byte)(m >> 8), (byte)(m >> 16), (byte)(m >> 24) });
                }
            }
            catch { }
        }

        public static void OnProgress(uint m)
        {
            try
            {
                var d = Door1(); var c = Car1();
                uint before = ReadMask(d, c);
                if ((before | m) == before) return;
                WriteMask(d, c, m);
                LoggerUtil.Log("COOP escape: teammate's progress 0x" + (m & ~before).ToString("X") + " added (now 0x" + ReadMask(d, c).ToString("X") + ")");
            }
            catch (Exception e) { LoggerUtil.Log("COOP escape: progress FAILED: " + e.Message); }
        }

        /// <summary>QA: all door locks off, as if the players had removed them.</summary>
        public static void QaUnlockDoor()
        {
            var d = Door1(); if (d == null) return;
            d.lampa1ok = d.lampa2ok = d.planka1Bort = d.planka2Bort = d.hangLockBort = true;
            d.DpadlockBort = d.batteryLockOk = d.extremeLockOk = d.extraLockOK = true;
            LoggerUtil.Log("COOP escape QA: door locks marked removed on this end");
        }

        public static string Name(byte k) => k == Door ? "door" : k == Car ? "car" : k == Cellar ? "cellar" : "?";
    }
}
