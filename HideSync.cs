using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// Hiding spots (v0.13.0). The game has one script per spot, each with its
    /// own PlayerHiding flag: bedButton / bedButton2 / bedButton3 (under the
    /// beds), coffinButton (cellar coffin), coffinButtonBackyard, insideCarButton.
    /// The coffin scripts turn their coffinLock (the lid) to lockRotXUpp while
    /// the player is inside (ISIL, build 26572705).
    /// Each end sends which spot its player is in. While the peer occupies a
    /// spot, this end's script for that spot is switched off (nobody else can
    /// hide there) and a coffin's lid is shown closed; the peer's avatar is not
    /// drawn, and the host's Granny does not see a hidden guest.
    /// </summary>
    internal sealed class HideSync
    {
        public const byte None = 255;

        private sealed class Spot
        {
            public string Name;
            public MonoBehaviour Script;
            public Func<bool> Hiding;
            public GameObject Lid;
            public float LidClosedX, LidOpenX;
            public Transform BedCam;   // v0.17.0: beds only, where the hider's eye is
        }

        private readonly List<Spot> _spots = new List<Spot>();
        private bool _bound;
        private float _bindAccum, _sendAccum;
        private byte _remote = None, _shownRemote = None, _lastSent = 254;

        public byte Local { get; private set; } = None;
        public bool Bound => _bound;
        private readonly List<Transform> _views = new List<Transform>();

        /// <summary>v0.13.1: the spots' own objects (hiding views, cameras,
        /// player positions) are per player; WorldSync must not copy them.</summary>
        public bool IsHideObject(GameObject go)
        {
            if (go == null) return false;
            var t = go.transform;
            foreach (var v in _views) { try { if (v != null && (t == v || t.IsChildOf(v))) return true; } catch { } }
            return false;
        }

        private void AddViews(params GameObject[] gos)
        {
            foreach (var g in gos) { try { if (g != null) _views.Add(g.transform); } catch { } }
        }
        public byte Remote => _remote;

        private static Transform CamOf(GameObject go)
        {
            try { return go != null ? go.transform : null; } catch { return null; }
        }

        /// <summary>v0.17.0: the peer hides under a bed; the eye point and the
        /// way that bed's hiding view looks (out from under the bed).</summary>
        public bool RemoteUnderBed(out Vector3 eye, out Vector3 look)
        {
            eye = Vector3.zero; look = Vector3.forward;
            if (_remote == None || _remote >= _spots.Count) return false;
            var cam = _spots[_remote].BedCam;
            if (cam == null) return false;
            try { eye = cam.position; look = cam.forward; return true; } catch { return false; }
        }
        public bool RemoteHiding => _remote != None;

        public void Reset()
        {
            Unapply();
            _spots.Clear();
            _views.Clear();
            _bound = false;
            _remote = None; _shownRemote = None; _lastSent = 254;
            Local = None;
        }

        private void Bind()
        {
            _bound = true;
            try
            {
                foreach (var b in UnityEngine.Object.FindObjectsByType<bedButton>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "bed1", Script = x, Hiding = () => x.PlayerHiding, BedCam = CamOf(x.underBedCam) }); AddViews(x.underBed, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<bedButton2>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "bed2", Script = x, Hiding = () => x.PlayerHiding, BedCam = CamOf(x.underBedCam) }); AddViews(x.underBed, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<bedButton3>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "bed3", Script = x, Hiding = () => x.PlayerHiding, BedCam = CamOf(x.underBedCam) }); AddViews(x.underBed, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<coffinButton>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "coffin", Script = x, Hiding = () => x.PlayerHiding, Lid = x.coffinLock, LidClosedX = x.lockRotXUpp, LidOpenX = x.lockRotXNer }); AddViews(x.inCoffin, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<coffinButtonBackyard>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "coffinBY", Script = x, Hiding = () => x.PlayerHiding, Lid = x.coffinLock, LidClosedX = x.lockRotXUpp, LidOpenX = x.lockRotXNer }); AddViews(x.inCoffin, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<insideCarButton>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "car", Script = x, Hiding = () => x.PlayerHiding }); AddViews(x.inCoffin, x.underBedCam, x.playerPosition); }
                var sb = new System.Text.StringBuilder();
                foreach (var s in _spots) sb.Append(' ').Append(s.Name).Append(s.Lid != null ? "(lid)" : "");
                LoggerUtil.Log("COOP hide: " + _spots.Count + " spots:" + sb);
                foreach (var s in _spots)
                    if (s.BedCam != null)
                        LoggerUtil.Log("COOP hide: " + s.Name + " under-bed eye " + s.BedCam.position + " looking " + s.BedCam.forward);
            }
            catch (Exception e) { LoggerUtil.Log("COOP hide: bind FAILED: " + e.GetType().Name + ": " + e.Message); }
        }

        public void Tick(float dt, bool inScene, bool connected, Func<byte[], bool> send)
        {
            if (!inScene) return;
            if (!_bound)
            {
                _bindAccum += dt;
                if (_bindAccum < 5f) return;
                Bind();
            }

            byte local = None;
            for (int i = 0; i < _spots.Count; i++)
            {
                bool h = false;
                try { h = _spots[i].Hiding(); } catch { }
                if (h) { local = (byte)i; break; }
            }
            if (local != Local)
            {
                LoggerUtil.Log("COOP hide: local player " + (local == None ? "left the hiding spot" : "hides in " + _spots[local].Name));
                Local = local;
            }

            _sendAccum += dt;
            if (connected && (local != _lastSent || _sendAccum > 2f))
            {
                _sendAccum = 0f;
                _lastSent = local;
                send(new byte[] { 6, local });
            }
            if (!connected) _remote = None;

            if (_remote != _shownRemote) Apply();
        }

        public void OnMessage(byte spot)
        {
            if (spot != None && spot >= _spots.Count) spot = None;
            if (spot != _remote)
                LoggerUtil.Log("COOP hide: peer " + (spot == None ? "left the hiding spot" : "hides in " + _spots[spot].Name));
            _remote = spot;
        }

        private void Apply()
        {
            Unapply();
            _shownRemote = _remote;
            if (_remote == None) return;
            var s = _spots[_remote];
            try
            {
                // Taken: nobody else can hide here (unless we already are).
                if (Local != _remote) s.Script.enabled = false;
                if (s.Lid != null)
                {
                    var e = s.Lid.transform.localEulerAngles;
                    s.Lid.transform.localEulerAngles = new Vector3(s.LidClosedX, e.y, e.z);
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP hide: apply FAILED: " + e.Message); }
        }

        private void Unapply()
        {
            if (_shownRemote == None || _shownRemote >= _spots.Count) { _shownRemote = None; return; }
            var s = _spots[_shownRemote];
            try
            {
                s.Script.enabled = true;
                if (s.Lid != null && Local != _shownRemote)
                {
                    var e = s.Lid.transform.localEulerAngles;
                    s.Lid.transform.localEulerAngles = new Vector3(s.LidOpenX, e.y, e.z);
                }
            }
            catch { }
            _shownRemote = None;
        }

        /// <summary>QA (--coop-hidetest): hide in the first spot the game's own
        /// way is not reachable headless, so set the flag the button sets.</summary>
        public void QaHide(int idx, bool on)
        {
            if (idx >= _spots.Count) return;
            try
            {
                var s = _spots[idx];
                if (s.Script is bedButton b1) b1.PlayerHiding = on;
                else if (s.Script.TryCast<bedButton>() is bedButton b) b.PlayerHiding = on;
                else if (s.Script.TryCast<coffinButton>() is coffinButton c) c.PlayerHiding = on;
                LoggerUtil.Log("COOP hide QA: " + (on ? "hide in " : "leave ") + s.Name);
            }
            catch (Exception e) { LoggerUtil.Log("COOP hide QA FAILED: " + e.Message); }
        }

        public int SpotIndex(string name)
        {
            for (int i = 0; i < _spots.Count; i++) if (_spots[i].Name == name) return i;
            return -1;
        }

        public string Status() => "hide=" + (Local == None ? "-" : _spots[Local].Name) + "/" + (_remote == None ? "-" : (_remote < _spots.Count ? _spots[_remote].Name : "?"));
    }
}
