using System;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// v0.19.0, Granny's looks and what happens to her, the same for everyone.
    ///
    /// Animation: Granny's model is animated by a legacy Animation on her
    /// animationHolder, driven by her AI. A guest's Granny is pinned to the
    /// host's position but its own AI kept choosing clips (owner report: she
    /// walked in place while standing, and T-posed in the spectator view). The
    /// host sends the clip it plays; on a guest the AI's own Play/CrossFade calls
    /// on that Animation are skipped and the host's clip is played instead.
    ///
    /// Hits: EnemyAIGranny.grannyHitByGun / grannyHitByPepper / grannyHitByCar
    /// and the grannyHitByArrow / grannyFreeze coroutines run only in the game of
    /// the player whose shot, spray, car or trap hit her. A postfix tells the
    /// others, which run the same method on their Granny (owner report: "Granny
    /// dying is not synced").
    ///
    /// Hunt music: whoever she chases, every game played the hunt music (owner
    /// report). The host says whom she chases; everyone else's hunt music is muted.
    /// </summary>
    internal static class GrannySync
    {
        public const byte KHit = 30;
        public const byte Gun = 1, Arrow = 2, Pepper = 3, Car = 4, Freeze = 5;

        public static Func<byte[], bool> Send = _ => false;
        public static bool Connected;
        public static bool IsGuest;
        public static Func<EnemyAIGranny> Granny = () => null;

        private static bool _mirroring;
        private static readonly float[] _sentAt = new float[8];
        public static int HitsSent, HitsApplied;

        // ---- install --------------------------------------------------------

        private static bool _installed;
        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            var h = new HarmonyLib.Harmony("grannycoop.grannysync");
            Post(h, "grannyHitByGun", nameof(GunPost));
            Post(h, "grannyHitByPepper", nameof(PepperPost));
            Post(h, "grannyHitByCar", nameof(CarPost));
            Post(h, "grannyHitByArrow", nameof(ArrowPost));
            Post(h, "grannyFreeze", nameof(FreezePost));
            try
            {
                int n = 0;
                foreach (var m in typeof(Animation).GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != "Play" && m.Name != "CrossFade" && m.Name != "PlayQueued" && m.Name != "CrossFadeQueued" && m.Name != "Blend") continue;
                    try
                    {
                        h.Patch(m, prefix: new HarmonyMethod(typeof(GrannySync).GetMethod(nameof(AnimPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                        n++;
                    }
                    catch (Exception e) { LoggerUtil.Log("COOP granny anim: patch " + m.Name + " FAILED: " + e.Message); }
                }
                LoggerUtil.Log("COOP granny anim: patched " + n + " Animation methods");
            }
            catch (Exception e) { LoggerUtil.Log("COOP granny anim: patch FAILED: " + e.Message); }
        }

        private static void Post(HarmonyLib.Harmony h, string method, string post)
        {
            try
            {
                var m = typeof(EnemyAIGranny).GetMethod(method, BindingFlags.Public | BindingFlags.Instance);
                h.Patch(m, postfix: new HarmonyMethod(typeof(GrannySync).GetMethod(post, BindingFlags.NonPublic | BindingFlags.Static)));
                LoggerUtil.Log("COOP granny: patched " + method);
            }
            catch (Exception e) { LoggerUtil.Log("COOP granny: patch " + method + " FAILED: " + e.Message); }
        }

        // ---- hits -------------------------------------------------------------

        private static void GunPost() => Tell(Gun);
        private static void PepperPost() => Tell(Pepper);
        private static void CarPost() => Tell(Car);
        private static void ArrowPost() => Tell(Arrow);
        private static void FreezePost() => Tell(Freeze);

        private static void Tell(byte kind)
        {
            if (_mirroring || !Connected) return;
            // The game may call some of these on several frames in a row.
            float now = Time.unscaledTime;
            if (now - _sentAt[kind] < 2f) return;
            _sentAt[kind] = now;
            if (Send(new byte[] { KHit, kind })) HitsSent++;
            LoggerUtil.Log("COOP granny: hit here (" + Name(kind) + "), telling the others");
        }

        public static void OnHit(byte from, byte kind)
        {
            var ai = Granny();
            if (ai == null) return;
            _mirroring = true;
            try
            {
                switch (kind)
                {
                    case Gun: ai.grannyHitByGun(); break;
                    case Pepper: ai.grannyHitByPepper(); break;
                    case Car: ai.grannyHitByCar(); break;
                    case Arrow: ai.StartCoroutine(ai.grannyHitByArrow()); break;
                    case Freeze: ai.StartCoroutine(ai.grannyFreeze()); break;
                    default: return;
                }
                HitsApplied++;
                LoggerUtil.Log("COOP granny: player " + from + " hit her (" + Name(kind) + "), same here");
            }
            catch (Exception e) { LoggerUtil.Log("COOP granny: hit " + Name(kind) + " FAILED: " + e.GetType().Name + ": " + e.Message); }
            finally { _mirroring = false; }
        }

        private static string Name(byte k) => k == Gun ? "shotgun" : k == Arrow ? "crossbow" : k == Pepper ? "pepper spray" : k == Car ? "car" : k == Freeze ? "freeze trap" : "?";

        // ---- animation ----------------------------------------------------------

        private static Animation _anim;
        private static EnemyAIGranny _animOf;
        private static bool _ours;          // our own call: let it through
        private static string _hostClip;
        private static string _shown;
        public static int AnimSet;

        public static Animation AnimOf(EnemyAIGranny ai)
        {
            if (ai == null) return null;
            if (_animOf == ai && _anim != null) return _anim;
            try
            {
                _anim = ai.animationHolder != null ? ai.animationHolder.GetComponent<Animation>() : null;
                _animOf = ai;
            }
            catch { _anim = null; }
            return _anim;
        }

        private static bool AnimPrefix(Animation __instance)
        {
            if (!IsGuest || _ours || _hostClip == null || _anim == null) return true;
            try { return __instance.Pointer != _anim.Pointer; } catch { return true; }
        }

        /// <summary>Host: the clip Granny shows now (the heaviest enabled state).</summary>
        public static string PlayingClip(EnemyAIGranny ai)
        {
            var a = AnimOf(ai);
            if (a == null) return "";
            try
            {
                string best = ""; float w = -1f;
                var e = a.GetEnumerator();
                while (e.MoveNext())
                {
                    var st = e.Current != null ? e.Current.TryCast<AnimationState>() : null;
                    if (st == null || !st.enabled) continue;
                    if (st.weight > w) { w = st.weight; best = st.name; }
                }
                return best ?? "";
            }
            catch { return ""; }
        }

        public static void SetHostClip(string clip) { _hostClip = string.IsNullOrEmpty(clip) ? null : clip; }

        /// <summary>Guest, once per frame: show the host's clip.</summary>
        public static void ApplyGuest(EnemyAIGranny ai)
        {
            if (!IsGuest || _hostClip == null) return;
            var a = AnimOf(ai);
            if (a == null) return;
            _ours = true;
            try
            {
                if (a.GetClip(_hostClip) == null) return;
                if (_shown != _hostClip || !a.IsPlaying(_hostClip))
                {
                    a.CrossFade(_hostClip, 0.2f);
                    if (_shown != _hostClip) { AnimSet++; if (AnimSet <= 5 || AnimSet % 50 == 0) LoggerUtil.Log("COOP granny anim: host plays '" + _hostClip + "'"); }
                    _shown = _hostClip;
                }
            }
            catch { }
            finally { _ours = false; }
        }

        // ---- hunt music --------------------------------------------------------

        public const byte NobodyChased = 255;
        private static byte _chased = NobodyChased;
        private static bool _muted;
        public static void SetChased(byte id) { _chased = id; }

        /// <summary>Everyone, per frame: hunt music only for the chased player.</summary>
        public static void TickMusic(EnemyAIGranny ai, byte localId, bool connected)
        {
            if (ai == null) return;
            bool mute = connected && _chased != localId;
            if (mute == _muted) { if (!mute) return; }
            try
            {
                foreach (var go in new[] { ai.GrannyHuntMusicHolder, ai.GrannyHuntMusicHolderNightmare, ai.GrannyHuntMusicHolderHalloween, ai.GrannyHuntMusicHolderChristmas })
                {
                    if (go == null) continue;
                    foreach (var src in go.GetComponentsInChildren<AudioSource>(true))
                        if (src != null && src.mute != mute) src.mute = mute;
                }
            }
            catch { }
            if (mute != _muted) LoggerUtil.Log("COOP granny: hunt music " + (mute ? "muted (she chases player " + _chased + ")" : "on (she chases us)"));
            _muted = mute;
        }

        public static void Reset()
        {
            _anim = null; _animOf = null; _hostClip = null; _shown = null;
            _chased = NobodyChased; _muted = false;
        }

        public static string Status() => "gHit=" + HitsSent + "/" + HitsApplied + " gAnim=" + (_hostClip ?? "-") + " chased=" + (_chased == NobodyChased ? "-" : _chased.ToString());
    }
}
