using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GrannyCoop
{
    /// <summary>QA (--coop-worldprobe): inventory of the gameplay scene for the
    /// generic world sync - root objects, object / Animation / Rigidbody counts
    /// per root - and every activeSelf flip, clip start and rigidbody wake-up
    /// that happens with nobody touching anything (the noise to exclude).</summary>
    internal sealed class WorldProbe2
    {
        private float _clock;
        private bool _indexed;
        private readonly List<GameObject> _objs = new List<GameObject>();
        private readonly List<string> _paths = new List<string>();
        private bool[] _active;
        private readonly List<Animation> _anims = new List<Animation>();
        private readonly List<string> _animPaths = new List<string>();
        private bool[] _animPlaying;
        private readonly List<Rigidbody> _bodies = new List<Rigidbody>();
        private readonly List<string> _bodyPaths = new List<string>();
        private bool[] _bodyAwake;
        private float _scanAccum;
        private int _flips, _clipStarts, _wakes;

        public void Reset() { _clock = 0f; _indexed = false; _objs.Clear(); _paths.Clear(); _anims.Clear(); _animPaths.Clear(); _bodies.Clear(); _bodyPaths.Clear(); }

        private static string PathOf(Transform t)
        {
            var s = t.name; var p = t.parent; int g = 0;
            while (p != null && g++ < 20) { s = p.name + "/" + s; p = p.parent; }
            return s;
        }

        // v0.16 probe: what a catch changes on the player, and where the view
        // model lives (for revive and the POV spectator).
        private float _catchAt = -1f;
        private int _catchLogs;
        private static string Desc(GameObject go)
        {
            if (go == null) return "null";
            try
            {
                var t = go.transform;
                var comps = new System.Text.StringBuilder();
                foreach (var c in go.GetComponents<Component>()) if (c != null) comps.Append(c.GetIl2CppType().Name).Append(',');
                return PathOf(t) + " act=" + go.activeSelf + "/" + go.activeInHierarchy + " lpos=" + t.localPosition + " leul=" + t.localEulerAngles + " pos=" + t.position + " [" + comps + "]";
            }
            catch (Exception e) { return "!" + e.Message; }
        }

        private void LogPlayerState(string tag)
        {
            try
            {
                var fps = UnityEngine.Object.FindObjectsByType<UnityStandardAssets.Characters.FirstPerson.FirstPersonController_Egen>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                foreach (var f in fps)
                    LoggerUtil.Log($"COOP wprobe {tag} fps en={f.enabled} caught={f.playerCaught} restart={f.playerRestart} crouch={f.playerCrouch} menu={f.menuEnabled} cam={(f.m_Camera != null ? PathOf(f.m_Camera) : "-")} origCam={f.m_OriginalCameraPosition} go={Desc(f.gameObject)}");
                var cc = UnityEngine.Object.FindObjectsByType<CharacterController>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                foreach (var c in cc) LoggerUtil.Log($"COOP wprobe {tag} cc en={c.enabled} {Desc(c.gameObject)}");
                foreach (var name in new[] { "Player", "HandHoldObjects", "PlayerInBed" })
                {
                    var g = GameObject.Find(name);
                    LoggerUtil.Log($"COOP wprobe {tag} root {name}: {Desc(g)}");
                }
                var cam = Camera.main;
                LoggerUtil.Log($"COOP wprobe {tag} Camera.main: {(cam != null ? Desc(cam.gameObject) + " fov=" + cam.fieldOfView : "none")}");
                foreach (var pc in UnityEngine.Object.FindObjectsByType<Il2Cpp.playerCaught>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    LoggerUtil.Log($"COOP wprobe {tag} playerCaught grab={pc.grannyTakePlayer} timer={pc.timer} stopFOV={pc.stopFOV} startFOV={pc.startFOV} playerStop={(pc.playerStop != null ? pc.playerStop.activeSelf.ToString() : "-")} seeHolder={(pc.seeHolder != null ? pc.seeHolder.activeSelf.ToString() : "-")} dooropener={(pc.dooropener != null ? pc.dooropener.activeSelf.ToString() : "-")} footsteps={(pc.footstepScriptHolder != null ? pc.footstepScriptHolder.activeSelf.ToString() : "-")}");
                foreach (var l in UnityEngine.Object.FindObjectsByType<Il2Cpp.lanternController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    LoggerUtil.Log($"COOP wprobe {tag} lantern hand: {Desc(l.lanternPlayer)} eyes={Desc(l.PlayerEyes)}");
                foreach (var l in UnityEngine.Object.FindObjectsByType<Il2Cpp.flashlightController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    LoggerUtil.Log($"COOP wprobe {tag} flashlight hand: {Desc(l.flashlightPlayer)}");
                var vh = GameObject.Find("HandHoldObjects/VasHand");
                LoggerUtil.Log($"COOP wprobe {tag} VasHand: {Desc(vh)}");
            }
            catch (Exception e) { LoggerUtil.Log("COOP wprobe player state FAILED: " + e.GetType().Name + ": " + e.Message); }
        }

        public void Tick(string scene, float dt)
        {
            if (scene != "Scene") return;
            _clock += dt;
            if (_clock > 22f && _catchLogs == 0) { _catchLogs = 1; LogPlayerState("alive"); }
            try
            {
                bool caught = false;
                foreach (var pc in UnityEngine.Object.FindObjectsByType<Il2Cpp.playerCaught>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)) if (pc.grannyTakePlayer) caught = true;
                if (caught && _catchAt < 0f) { _catchAt = _clock; LogPlayerState("caught+0"); }
                if (_catchAt >= 0f && _catchLogs == 1 && _clock - _catchAt > 3f) { _catchLogs = 2; LogPlayerState("caught+3"); }
                if (_catchAt >= 0f && _catchLogs == 2 && _clock - _catchAt > 6.5f) { _catchLogs = 3; LogPlayerState("caught+6.5"); }
            }
            catch { }
            if (!_indexed && _clock > 25f) Index();
            if (!_indexed) return;
            _scanAccum += dt;
            if (_scanAccum < 0.25f) return;
            _scanAccum = 0f;
            for (int i = 0; i < _objs.Count; i++)
            {
                var go = _objs[i];
                if (go == null) continue;
                bool a;
                try { a = go.activeSelf; } catch { continue; }
                if (a != _active[i])
                {
                    _active[i] = a; _flips++;
                    if (_flips <= 300) LoggerUtil.Log($"COOP wprobe flip t={_clock:F0} {(a ? "ON " : "off")} {_paths[i]}");
                }
            }
            for (int i = 0; i < _anims.Count; i++)
            {
                var an = _anims[i];
                if (an == null) continue;
                bool p;
                try { p = an.isPlaying; } catch { continue; }
                if (p && !_animPlaying[i])
                {
                    _clipStarts++;
                    string clip = "?";
                    try { clip = an.clip != null ? an.clip.name : "-"; } catch { }
                    if (_clipStarts <= 200) LoggerUtil.Log($"COOP wprobe anim t={_clock:F0} {_animPaths[i]} default={clip}");
                }
                _animPlaying[i] = p;
            }
            for (int i = 0; i < _bodies.Count; i++)
            {
                var b = _bodies[i];
                if (b == null) continue;
                bool w;
                try { w = !b.isKinematic && !b.IsSleeping(); } catch { continue; }
                if (w && !_bodyAwake[i])
                {
                    _wakes++;
                    if (_wakes <= 200) LoggerUtil.Log($"COOP wprobe wake t={_clock:F0} {_bodyPaths[i]}");
                }
                _bodyAwake[i] = w;
            }
        }

        private void Index()
        {
            _indexed = true;
            try
            {
                var roots = SceneManager.GetActiveScene().GetRootGameObjects();
                LoggerUtil.Log("COOP wprobe: " + roots.Length + " roots");
                foreach (var r in roots)
                {
                    int n0 = _objs.Count, a0 = _anims.Count, b0 = _bodies.Count;
                    foreach (var t in r.GetComponentsInChildren<Transform>(true))
                    {
                        _objs.Add(t.gameObject);
                        _paths.Add(PathOf(t));
                    }
                    foreach (var an in r.GetComponentsInChildren<Animation>(true))
                    {
                        _anims.Add(an); _animPaths.Add(PathOf(an.transform));
                    }
                    foreach (var b in r.GetComponentsInChildren<Rigidbody>(true))
                    {
                        _bodies.Add(b); _bodyPaths.Add(PathOf(b.transform));
                    }
                    int kin = 0;
                    for (int i = b0; i < _bodies.Count; i++) if (_bodies[i].isKinematic) kin++;
                    LoggerUtil.Log($"COOP wprobe root '{r.name}' active={r.activeSelf} objs={_objs.Count - n0} anims={_anims.Count - a0} " +
                                   $"bodies={_bodies.Count - b0} (kinematic {kin})");
                }
                _active = new bool[_objs.Count];
                for (int i = 0; i < _objs.Count; i++) _active[i] = _objs[i].activeSelf;
                _animPlaying = new bool[_anims.Count];
                _bodyAwake = new bool[_bodies.Count];
                for (int i = 0; i < _bodies.Count; i++) _bodyAwake[i] = !_bodies[i].isKinematic && !_bodies[i].IsSleeping();
                // v0.14: where the sauna pieces sit.
                foreach (var tb in UnityEngine.Object.FindObjectsByType<Il2Cpp.TriggerBastuOn>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    LoggerUtil.Log("COOP wprobe sauna: TriggerBastuOn at " + PathOf(tb.transform) + " activeInHierarchy=" + tb.gameObject.activeInHierarchy + " steam=" + (tb.bastuSteam != null ? PathOf(tb.bastuSteam.transform) + " active=" + tb.bastuSteam.activeSelf : "-"));
                foreach (var tb in UnityEngine.Object.FindObjectsByType<Il2Cpp.TriggerBastuOff>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    LoggerUtil.Log("COOP wprobe sauna: TriggerBastuOff at " + PathOf(tb.transform) + " activeInHierarchy=" + tb.gameObject.activeInHierarchy);
                // Clip inventory for the animated props.
                foreach (var an in _anims)
                {
                    var names = new System.Text.StringBuilder();
                    try
                    {
                        var e = an.GetEnumerator();
                        while (e.MoveNext())
                        {
                            var st = e.Current.TryCast<AnimationState>();
                            if (st != null) names.Append(st.name).Append(' ');
                        }
                    }
                    catch (Exception ex) { names.Append("!" + ex.Message); }
                    LoggerUtil.Log("COOP wprobe clips " + PathOf(an.transform) + ": " + names);
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP wprobe index FAILED: " + e.GetType().Name + ": " + e.Message); }
        }
    }
}
