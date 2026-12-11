using System;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// Shared death (v0.10.0): the day only ends when every player is caught.
    ///
    /// The game's catch coroutines (playerCaught.faceGranny and its siblings)
    /// call the virtual endDay.EndDay() at the start of the catch and hand the
    /// result to StartCoroutine; that coroutine fades to black, resets the
    /// house and starts the next day (ISIL, build 26572705). A prefix keeps the
    /// call and returns an empty enumerator while a teammate is still alive, so
    /// the game's own grab and ragdoll play out but the day does not move on.
    /// When the last player is caught, or the peer is gone, the kept endDay is
    /// started for real; the last player's own call passes straight through,
    /// so both ends run their EndDay within one message of each other.
    ///
    /// A second prefix stops EnemyAIGranny.Playercaught from catching a player
    /// who is already dead and waiting (Granny would otherwise grab the body
    /// again on the host, or the guest's local AI would on the guest).
    /// </summary>
    internal static class DeathHold
    {
        /// <summary>Seconds of the game's own grab/ragdoll before the
        /// spectator view takes over (the fade used to start ~6-8 s in).</summary>
        public const float GrabSec = 6f;
        /// <summary>v0.16.0: Granny is let go only after her whole kill.</summary>
        public const float KillSec = 9f;

        public static bool Enabled;      // connected and in the gameplay scene
        public static bool LocalDead;    // CatchSync's view of the local player

        public static bool Held { get; private set; }
        public static float HeldFor => Held ? Time.unscaledTime - _heldAt : 0f;
        public static int Holds { get; private set; }
        public static int Releases { get; private set; }
        public static int BlockedCatches { get; private set; }

        private static endDay _kept;
        private static int _heldCalls;
        private static float _heldAt;
        private static bool _passing;
        private static bool _installed;
        private static HarmonyLib.Harmony _harmony;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                _harmony = new HarmonyLib.Harmony("grannycoop.deathhold");
                var endDayM = typeof(endDay).GetMethod("EndDay", BindingFlags.Public | BindingFlags.Instance);
                var caughtM = typeof(EnemyAIGranny).GetMethod("Playercaught", BindingFlags.Public | BindingFlags.Instance);
                _harmony.Patch(endDayM, prefix: new HarmonyMethod(typeof(DeathHold).GetMethod(nameof(EndDayPrefix),
                    BindingFlags.NonPublic | BindingFlags.Static)));
                _harmony.Patch(caughtM, prefix: new HarmonyMethod(typeof(DeathHold).GetMethod(nameof(PlayercaughtPrefix),
                    BindingFlags.NonPublic | BindingFlags.Static)));
                LoggerUtil.Log("COOP deathhold: patched endDay.EndDay and EnemyAIGranny.Playercaught");
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP deathhold: patch FAILED: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static Il2CppSystem.Collections.IEnumerator Empty()
        {
            return new Il2CppSystem.Collections.ArrayList().GetEnumerator();
        }

        private static bool EndDayPrefix(endDay __instance, ref Il2CppSystem.Collections.IEnumerator __result)
        {
            try
            {
                if (_passing || !Enabled || PeerDead()) return true;
                _kept = __instance;
                if (!Held)
                {
                    Held = true;
                    _heldAt = Time.unscaledTime;
                    Holds++;
                }
                __result = Empty();
                _heldCalls++;
                if (_heldCalls == 1 || _heldCalls % 200 == 0)
                    LoggerUtil.Log("COOP deathhold: day end held, a teammate is still alive (call #" + _heldCalls + ")");
                return false;
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP deathhold: EndDay prefix FAILED, letting the day end: " + e.Message);
                return true;
            }
        }

        private static bool PlayercaughtPrefix(EnemyAIGranny __instance, ref Il2CppSystem.Collections.IEnumerator __result)
        {
            try
            {
                if (!Enabled || !(Held || LocalDead)) return true;
                BlockedCatches++;
                if (BlockedCatches <= 3 || BlockedCatches % 50 == 0)
                    LoggerUtil.Log("COOP deathhold: Granny's catch skipped, the local player is already dead (#" + BlockedCatches + ")");
                __result = Empty();
                return false;
            }
            catch { return true; }
        }

        /// <summary>Set by the mod each frame: is the peer caught right now?</summary>
        public static Func<bool> PeerDead = () => false;

        /// <summary>Runs just before the held day end starts (the host puts its
        /// body's Player tags back first).</summary>
        public static Action BeforeRelease;

        /// <summary>Once per frame: release the held day when nobody is left
        /// alive, or when there is nobody to wait for.</summary>
        public static void Tick(bool connected, bool peerDead)
        {
            if (!Held) return;
            if (connected && !peerDead) return;
            Release(connected ? "every player is caught" : "the other player is gone");
        }

        private static void Release(string why)
        {
            Held = false;
            _heldCalls = 0;
            Releases++;
            var e = _kept;
            _kept = null;
            if (e == null) { LoggerUtil.Log("COOP deathhold: release with no kept endDay (" + why + ")"); return; }
            try { BeforeRelease?.Invoke(); } catch { }
            _passing = true;
            try
            {
                e.StartCoroutine(e.EndDay());
                LoggerUtil.Log("COOP deathhold: day end released (" + why + ")");
            }
            catch (Exception ex)
            {
                LoggerUtil.Log("COOP deathhold: release FAILED: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally { _passing = false; }
        }

        /// <summary>v0.19.2: this game is a day behind the host's (it dropped out
        /// while the others went on): run the game's own end of day once.</summary>
        public static bool ForceEndDay(string why)
        {
            try
            {
                var a = UnityEngine.Object.FindObjectsByType<endDay>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                if (a.Length == 0) return false;
                var e = a[0];
                _passing = true;
                try { e.StartCoroutine(e.EndDay()); }
                finally { _passing = false; }
                LoggerUtil.Log("COOP deathhold: day ended to catch up (" + why + ")");
                return true;
            }
            catch (Exception ex) { LoggerUtil.Log("COOP deathhold: catch-up FAILED: " + ex.Message); return false; }
        }

        /// <summary>v0.16.0: a revive - the held day end is dropped, not run.</summary>
        public static void Cancel()
        {
            if (!Held) return;
            Held = false;
            _heldCalls = 0;
            _kept = null;
            LoggerUtil.Log("COOP deathhold: held day end dropped (revived)");
        }

        /// <summary>Scene change: whatever was held belongs to the old scene.</summary>
        public static void Reset()
        {
            if (Held) LoggerUtil.Log("COOP deathhold: scene change drops the held day end");
            Held = false;
            _heldCalls = 0;
            _kept = null;
        }

        public static string Status()
        {
            return "hold=" + (Held ? HeldFor.ToString("F0") + "s" : "no") +
                   " holds=" + Holds + " rel=" + Releases + " blk=" + BlockedCatches;
        }
    }
}
