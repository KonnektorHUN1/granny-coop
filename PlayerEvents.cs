using System;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// v0.19.0: things the local player does that the others' figure of them
    /// should act out (owner requests):
    ///  - a bad landing (FirstPersonController_Egen.PlayerLandBad /
    ///    afterPlayerFallHurt): the figure falls over and gets back up; sent as a
    ///    bit in the 20 Hz state while it lasts;
    ///  - going through the window (PlayerWindowController.jumpOut / jumpIn): the
    ///    game moves the player outside or inside in one step, so the figure just
    ///    vanished; now the others see it climb through.
    /// </summary>
    internal static class PlayerEvents
    {
        public const byte KWindow = 40;
        public const byte Out = 1, In = 2;
        public const float DownSec = 3f;

        public static float DownUntil = -1f;
        public static bool Down => Time.unscaledTime < DownUntil;
        public static Func<byte[], bool> Send = _ => false;
        public static bool Connected;

        private static bool _installed;
        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            var h = new HarmonyLib.Harmony("grannycoop.playerevents");
            var fpc = typeof(UnityStandardAssets.Characters.FirstPerson.FirstPersonController_Egen);
            Patch(h, fpc, "PlayerLandBad", nameof(FellPost));
            Patch(h, fpc, "afterPlayerFallHurt", nameof(FellPost));
            Patch(h, typeof(PlayerWindowController), "jumpOut", nameof(OutPost));
            Patch(h, typeof(PlayerWindowController), "jumpIn", nameof(InPost));
        }

        private static void Patch(HarmonyLib.Harmony h, Type t, string method, string post)
        {
            try
            {
                h.Patch(t.GetMethod(method, BindingFlags.Public | BindingFlags.Instance),
                        postfix: new HarmonyMethod(typeof(PlayerEvents).GetMethod(post, BindingFlags.NonPublic | BindingFlags.Static)));
                LoggerUtil.Log("COOP player: patched " + t.Name + "." + method);
            }
            catch (Exception e) { LoggerUtil.Log("COOP player: patch " + method + " FAILED: " + e.Message); }
        }

        private static void FellPost()
        {
            if (!Down) LoggerUtil.Log("COOP player: fell, getting up");
            DownUntil = Time.unscaledTime + DownSec;
        }

        private static void OutPost() => Window(Out);
        private static void InPost() => Window(In);

        private static float _windowAt = -9f;
        private static void Window(byte dir)
        {
            float now = Time.unscaledTime;
            if (now - _windowAt < 1f) return;
            _windowAt = now;
            LoggerUtil.Log("COOP player: climbs " + (dir == Out ? "out of" : "in through") + " the window");
            if (Connected) Send(new byte[] { KWindow, dir });
        }

        /// <summary>The window's inside and outside points (the same in every game).</summary>
        public static bool WindowPath(byte dir, out Vector3 from, out Vector3 to)
        {
            from = to = Vector3.zero;
            try
            {
                var a = UnityEngine.Object.FindObjectsByType<PlayerWindowController>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                if (a.Length == 0 || a[0].PlayerInPos == null || a[0].PlayerOutPos == null) return false;
                var i = a[0].PlayerInPos.position; var o = a[0].PlayerOutPos.position;
                from = dir == Out ? i : o; to = dir == Out ? o : i;
                return true;
            }
            catch { return false; }
        }
    }
}
