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
            public Transform View;     // v0.19.0: the hiding view's camera (beds, coffins, car)
            public bool Open;          // v0.20.0: several players may be in it at once (the car)
        }

        private readonly List<Spot> _spots = new List<Spot>();
        private bool _bound;
        private float _bindAccum, _sendAccum;
        // v0.18.0: each other player's spot, by player id; the spots now shown taken.
        private readonly Dictionary<byte, byte> _remote = new Dictionary<byte, byte>();
        private readonly HashSet<byte> _shown = new HashSet<byte>();
        private bool _dirty;
        private byte _lastSent = 254;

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
        /// <summary>The spot player id hides in, or None.</summary>
        public byte RemoteSpot(byte id) => _remote.TryGetValue(id, out var s) ? s : None;

        private static Transform CamOf(GameObject go)
        {
            try { return go != null ? go.transform : null; } catch { return null; }
        }

        /// <summary>v0.17.0: the peer hides under a bed; the eye point and the
        /// way that bed's hiding view looks (out from under the bed).</summary>
        public bool RemoteUnderBed(byte id, out Vector3 eye, out Vector3 look)
        {
            eye = Vector3.zero; look = Vector3.forward;
            byte spot = RemoteSpot(id);
            if (spot == None || spot >= _spots.Count) return false;
            var cam = _spots[spot].BedCam;
            if (cam == null) return false;
            try { eye = cam.position; look = cam.forward; return true; } catch { return false; }
        }
        public bool RemoteHiding(byte id) => RemoteSpot(id) != None;

        /// <summary>v0.19.0: the view a hidden player sees from their spot
        /// (for the spectator camera), or null.</summary>
        public Transform RemoteView(byte id)
        {
            byte spot = RemoteSpot(id);
            if (spot == None || spot >= _spots.Count) return null;
            return _spots[spot].View;
        }

        /// <summary>A player left the session: its spot is free again.</summary>
        public void Forget(byte id) { if (_remote.Remove(id)) _dirty = true; }

        public void Reset()
        {
            Unapply();
            _spots.Clear();
            _views.Clear();
            _bound = false;
            _remote.Clear(); _shown.Clear(); _dirty = false; _lastSent = 254;
            Local = None;
        }

        private void Bind()
        {
            _bound = true;
            try
            {
                foreach (var b in UnityEngine.Object.FindObjectsByType<bedButton>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "bed1", Script = x, Hiding = () => x.PlayerHiding, BedCam = CamOf(x.underBedCam), View = CamOf(x.underBedCam) }); AddViews(x.underBed, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<bedButton2>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "bed2", Script = x, Hiding = () => x.PlayerHiding, BedCam = CamOf(x.underBedCam), View = CamOf(x.underBedCam) }); AddViews(x.underBed, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<bedButton3>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "bed3", Script = x, Hiding = () => x.PlayerHiding, BedCam = CamOf(x.underBedCam), View = CamOf(x.underBedCam) }); AddViews(x.underBed, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<coffinButton>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "coffin", Script = x, Hiding = () => x.PlayerHiding, Lid = x.coffinLock, LidClosedX = x.lockRotXUpp, LidOpenX = x.lockRotXNer, View = CamOf(x.underBedCam) }); AddViews(x.inCoffin, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<coffinButtonBackyard>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "coffinBY", Script = x, Hiding = () => x.PlayerHiding, Lid = x.coffinLock, LidClosedX = x.lockRotXUpp, LidOpenX = x.lockRotXNer, View = CamOf(x.underBedCam) }); AddViews(x.inCoffin, x.underBedCam, x.playerPosition); }
                foreach (var b in UnityEngine.Object.FindObjectsByType<insideCarButton>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                { var x = b; _spots.Add(new Spot { Name = "car", Script = x, Hiding = () => x.PlayerHiding, View = CamOf(x.underBedCam), Open = true }); AddViews(x.inCoffin, x.underBedCam, x.playerPosition); }
                var sb = new System.Text.StringBuilder();
                foreach (var s in _spots) sb.Append(' ').Append(s.Name).Append(s.Lid != null ? "(lid)" : "");
                LoggerUtil.Log("COOP hide: " + _spots.Count + " spots:" + sb);
                foreach (var s in _spots)
                {
                    if (s.View == null) continue;
                    string ahead = "-";
                    try { if (Physics.Raycast(s.View.position, s.View.forward, out var hit, 50f)) ahead = hit.distance.ToString("F2") + " " + hit.collider.name; } catch { }
                    LoggerUtil.Log("COOP hide: " + s.Name + " view '" + s.View.name + "' at " + s.View.position + " looking " + s.View.forward +
                                   " active=" + s.View.gameObject.activeSelf +
                                   " ahead=" + ahead);
                }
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
            if (!connected && _remote.Count > 0) { _remote.Clear(); _dirty = true; }

            if (_dirty) Apply();
        }

        public void OnMessage(byte from, byte spot)
        {
            if (spot != None && spot >= _spots.Count) spot = None;
            byte before = RemoteSpot(from);
            if (spot != before)
                LoggerUtil.Log("COOP hide: player " + from + " " + (spot == None ? "left the hiding spot" : "hides in " + _spots[spot].Name));
            if (spot == None) _remote.Remove(from); else _remote[from] = spot;
            if (spot != before) _dirty = true;
        }

        private void Apply()
        {
            _dirty = false;
            Unapply();
            foreach (var spot in _remote.Values)
            {
                if (spot >= _spots.Count || !_shown.Add(spot)) continue;
                var s = _spots[spot];
                try
                {
                    // Taken: nobody else can hide here (unless we already are).
                    // v0.20.0 (owner request): the car is also the car escape, so it
                    // stays open to everyone - nobody is locked out of driving away.
                    if (Local != spot && !s.Open) s.Script.enabled = false;
                    if (s.Lid != null)
                    {
                        var e = s.Lid.transform.localEulerAngles;
                        s.Lid.transform.localEulerAngles = new Vector3(s.LidClosedX, e.y, e.z);
                    }
                }
                catch (Exception e) { LoggerUtil.Log("COOP hide: apply FAILED: " + e.Message); }
            }
        }

        private void Unapply()
        {
            foreach (var spot in _shown)
            {
                if (spot >= _spots.Count) continue;
                var s = _spots[spot];
                try
                {
                    s.Script.enabled = true;
                    if (s.Lid != null && Local != spot)
                    {
                        var e = s.Lid.transform.localEulerAngles;
                        s.Lid.transform.localEulerAngles = new Vector3(s.LidOpenX, e.y, e.z);
                    }
                }
                catch { }
            }
            _shown.Clear();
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

        public string Status()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _remote) sb.Append(sb.Length > 0 ? "," : "").Append(kv.Key).Append(':').Append(kv.Value < _spots.Count ? _spots[kv.Value].Name : "?");
            return "hide=" + (Local == None ? "-" : _spots[Local].Name) + "/" + (sb.Length > 0 ? sb.ToString() : "-");
        }
    }
}
