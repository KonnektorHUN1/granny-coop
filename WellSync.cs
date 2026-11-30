using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// v0.17.1: the well (player report: "when using the winch handle to pull up
    /// the rope from the well it wasn't synced").
    ///
    /// The game's well lives on a script whose class name is not known here (no
    /// runtime dump on the dev PC); global-metadata shows one class with the
    /// fields <c>playerVevar</c> (player cranks), <c>brunnsVevButton</c>,
    /// <c>rope</c>, <c>winch</c>, <c>noMoreVev</c>, <c>vevInPlace</c>,
    /// <c>brunnsLjud</c>. So the class is found at runtime by reflection over the
    /// game assembly (any type with both <c>rope</c> and <c>winch</c>), and what
    /// moves is mirrored generically:
    ///   - the local transform pose + activeSelf of every Transform under
    ///     <c>rope</c>, <c>winch</c> and the script's other well-named objects;
    ///   - the script's well-named bool/int/float fields (never "player*").
    /// The end whose player cranks (playerVevar, or any pose change while it
    /// does not hold the peer's state) streams the pose at ~15 Hz; the other
    /// end applies it and keeps re-applying it in LateUpdate, so the game's own
    /// well script cannot pull it back, until its own player cranks.
    /// Runs in LateUpdate: compare first (did the game move it this frame?),
    /// then re-apply the held remote pose.
    /// UNVERIFIED in a real run: see notes/SESSION-NOTES-2026-11-30.md.
    /// </summary>
    internal sealed class WellSync
    {
        public const byte KPose = 20, KReq = 21;
        private const float SendInterval = 1f / 15f;
        private const float DriveTail = 3f;
        private const int MaxParts = 200;
        private const int Chunk = 18;

        private static readonly Regex WellName = new Regex("rope|winch|bucket|hink|brunn|vev", RegexOptions.IgnoreCase);
        private static readonly Regex SkipObj = new Regex("button|text|ljud|sound", RegexOptions.IgnoreCase);

        private struct Pose
        {
            public Vector3 P; public Quaternion R; public Vector3 S; public bool A;
        }

        private object _script;
        private PropertyInfo _gate;            // playerVevar (bool) if readable
        private readonly List<PropertyInfo> _vals = new List<PropertyInfo>();
        private readonly List<Transform> _parts = new List<Transform>();
        private Pose[] _seen;                  // pose after our last look / write
        private float[] _seenVals;
        private Pose[] _held;                  // the peer's pose, re-applied while not driving
        private float[] _heldVals;
        private bool _holding;
        private bool _found;
        private int _tries;
        private float _scanAt;
        private float _clock, _driveUntil, _sendAccum;
        private bool _dirty, _finalPending;
        private bool _requested;
        public int Sent, Recv, Applied;

        public bool Ready => _found;

        public void Reset()
        {
            _script = null; _gate = null; _vals.Clear(); _parts.Clear();
            _seen = null; _seenVals = null; _held = null; _heldVals = null;
            _holding = false; _found = false; _tries = 0; _scanAt = 0f;
            _clock = _driveUntil = _sendAccum = 0f; _dirty = _finalPending = false; _requested = false;
            Sent = Recv = Applied = 0;
        }

        // ---- discovery ------------------------------------------------------

        private void Find()
        {
            _tries++;
            try
            {
                var asm = typeof(Il2Cpp.EnemyAIGranny).Assembly;
                Type wellType = null;
                foreach (var t in asm.GetTypes())
                {
                    if (t.GetProperty("rope", BindingFlags.Public | BindingFlags.Instance) != null &&
                        t.GetProperty("winch", BindingFlags.Public | BindingFlags.Instance) != null)
                    { wellType = t; break; }
                }
                if (wellType == null)
                {
                    if (_tries == 1) LoggerUtil.Log("COOP well: no game type with rope+winch fields");
                    return;
                }

                MonoBehaviour inst = null;
                var all = UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                foreach (var mb in all)
                {
                    if (mb == null) continue;
                    string n;
                    try { n = mb.GetIl2CppType().Name; } catch { continue; }
                    if (n != wellType.Name) continue;
                    if (inst == null || (!inst.isActiveAndEnabled && mb.isActiveAndEnabled)) inst = mb;
                }
                if (inst == null)
                {
                    if (_tries == 1) LoggerUtil.Log("COOP well: type " + wellType.Name + " has no instance in the scene (yet)");
                    return;
                }
                _script = Activator.CreateInstance(wellType, inst.Pointer);

                bool dedicated = WellName.IsMatch(wellType.Name);
                var roots = new List<Transform>();
                var log = new System.Text.StringBuilder();
                foreach (var p in wellType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
                    string pn = p.Name;
                    var pt = p.PropertyType;
                    if (pt == typeof(bool) || pt == typeof(float) || pt == typeof(int))
                    {
                        if (string.Equals(pn, "playerVevar", StringComparison.OrdinalIgnoreCase) && pt == typeof(bool)) { _gate = p; continue; }
                        if (pn.IndexOf("player", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        if (!p.CanWrite) continue;
                        if (!dedicated && !WellName.IsMatch(pn)) continue;
                        if (_vals.Count >= 16) continue;
                        _vals.Add(p);
                        log.Append(" val:").Append(pn);
                    }
                    else if (WellName.IsMatch(pn) && !SkipObj.IsMatch(pn))
                    {
                        Transform tr = null;
                        try
                        {
                            var v = p.GetValue(_script);
                            if (v is GameObject g) tr = g.transform;
                            else if (v is Component c) tr = c.transform;
                        }
                        catch { }
                        if (tr != null) { roots.Add(tr); log.Append(" obj:").Append(pn).Append('=').Append(tr.name); }
                    }
                }

                var seen = new HashSet<IntPtr>();
                foreach (var r in roots)
                {
                    foreach (var t in r.GetComponentsInChildren<Transform>(true))
                    {
                        if (t == null || _parts.Count >= MaxParts) continue;
                        if (seen.Add(t.Pointer)) _parts.Add(t);
                    }
                }
                _seen = new Pose[_parts.Count];
                for (int i = 0; i < _parts.Count; i++) _seen[i] = Read(_parts[i]);
                _seenVals = ReadVals();
                _found = _parts.Count > 0 || _vals.Count > 0;
                LoggerUtil.Log("COOP well: bound " + wellType.Name + " on '" + inst.gameObject.name + "' parts=" + _parts.Count +
                               " vals=" + _vals.Count + " gate=" + (_gate != null ? "playerVevar" : "-") +
                               " dedicated=" + dedicated + log);
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP well: find FAILED: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static Pose Read(Transform t)
        {
            return new Pose { P = t.localPosition, R = t.localRotation, S = t.localScale, A = t.gameObject.activeSelf };
        }

        private float[] ReadVals()
        {
            var v = new float[_vals.Count];
            for (int i = 0; i < _vals.Count; i++)
            {
                try
                {
                    object o = _vals[i].GetValue(_script);
                    if (o is bool b) v[i] = b ? 1f : 0f;
                    else if (o is int n) v[i] = n;
                    else if (o is float f) v[i] = f;
                }
                catch { }
            }
            return v;
        }

        private void WriteVals(float[] v)
        {
            for (int i = 0; i < _vals.Count && i < v.Length; i++)
            {
                try
                {
                    var pt = _vals[i].PropertyType;
                    if (pt == typeof(bool)) _vals[i].SetValue(_script, v[i] > 0.5f);
                    else if (pt == typeof(int)) _vals[i].SetValue(_script, (int)Math.Round(v[i]));
                    else _vals[i].SetValue(_script, v[i]);
                }
                catch { }
            }
        }

        private static bool Same(Pose a, Pose b)
        {
            return a.A == b.A && (a.P - b.P).sqrMagnitude < 1e-6f && (a.S - b.S).sqrMagnitude < 1e-6f &&
                   Quaternion.Angle(a.R, b.R) < 0.1f;
        }

        private bool LocalGate()
        {
            if (_gate == null) return true;
            try { return (bool)_gate.GetValue(_script); } catch { return false; }
        }

        // ---- per frame (LateUpdate) ----------------------------------------

        public void LateTick(float dt, CoopRole role, bool connected, Func<byte[], bool> send)
        {
            if (role == CoopRole.Off) return;
            _clock += dt;
            if (!_found)
            {
                if (_tries >= 30 || _clock < _scanAt) return;
                _scanAt = _clock + 3f;
                Find();
                if (!_found) return;
            }
            if (connected && role == CoopRole.Join && !_requested)
            {
                _requested = true;
                if (send(new[] { KReq })) Sent++;
            }

            bool gate = LocalGate();
            if (gate) _driveUntil = _clock + DriveTail;
            bool driving = _clock < _driveUntil;

            // 1. Did the game move anything since we last looked / wrote?
            bool changed = false;
            for (int i = 0; i < _parts.Count; i++)
            {
                var t = _parts[i];
                if (t == null) continue;
                var now = Read(t);
                if (!Same(now, _seen[i])) { changed = true; _seen[i] = now; }
            }
            var vals = ReadVals();
            for (int i = 0; i < vals.Length; i++)
                if (Math.Abs(vals[i] - _seenVals[i]) > 1e-4f) { changed = true; }
            _seenVals = vals;

            if (changed)
            {
                if (_holding && (driving || _gate == null))
                {
                    _holding = false;
                    LoggerUtil.Log("COOP well: local player took the winch");
                }
                if (!_holding) { _dirty = true; _finalPending = true; }
            }

            // 2. Hold the peer's state against the game's own well script.
            if (_holding) ApplyHeld();

            // 3. Stream ours while it changes, then once more when it settles.
            _sendAccum += dt;
            if (connected && _sendAccum >= SendInterval)
            {
                _sendAccum = 0f;
                if (_dirty) { _dirty = false; SendAll(send); }
                else if (_finalPending && !driving) { _finalPending = false; SendAll(send); }
            }
        }

        private void ApplyHeld()
        {
            if (_held == null) return;
            for (int i = 0; i < _parts.Count && i < _held.Length; i++)
            {
                var t = _parts[i];
                if (t == null) continue;
                try
                {
                    var h = _held[i];
                    if (t.gameObject.activeSelf != h.A) t.gameObject.SetActive(h.A);
                    t.localPosition = h.P; t.localRotation = h.R; t.localScale = h.S;
                    _seen[i] = h;
                }
                catch { }
            }
            if (_heldVals != null) { WriteVals(_heldVals); _seenVals = (float[])_heldVals.Clone(); }
        }

        // ---- wire -------------------------------------------------------------

        private void SendAll(Func<byte[], bool> send)
        {
            int n = _parts.Count;
            int start = 0;
            do
            {
                int cnt = Math.Min(Chunk, n - start);
                using (var ms = new System.IO.MemoryStream(900))
                using (var w = new System.IO.BinaryWriter(ms))
                {
                    w.Write(KPose);
                    w.Write((ushort)n);
                    w.Write((byte)_seenVals.Length);
                    foreach (var v in _seenVals) w.Write(v);
                    w.Write((byte)cnt);
                    for (int i = start; i < start + cnt; i++)
                    {
                        var p = _seen[i];
                        w.Write((ushort)i);
                        w.Write((byte)(p.A ? 1 : 0));
                        w.Write(p.P.x); w.Write(p.P.y); w.Write(p.P.z);
                        w.Write(p.R.x); w.Write(p.R.y); w.Write(p.R.z); w.Write(p.R.w);
                        w.Write(p.S.x); w.Write(p.S.y); w.Write(p.S.z);
                    }
                    if (send(ms.ToArray())) Sent++;
                }
                start += cnt;
            } while (start < n);
        }

        public void OnMessage(byte kind, MsgReader r, CoopRole role, Func<byte[], bool> send)
        {
            Recv++;
            if (!_found) return;
            if (kind == KReq)
            {
                if (role == CoopRole.Host) SendAll(send);
                return;
            }
            if (kind != KPose) return;
            int total = r.Byte() | (r.Byte() << 8);
            if (total != _parts.Count)
            {
                if (Recv < 3) LoggerUtil.Log("COOP well: part count differs (peer " + total + ", here " + _parts.Count + "), ignored");
                return;
            }
            // Our player is cranking right now: ours wins, the peer will get it.
            if (_clock < _driveUntil && _gate != null) return;

            int nv = r.Byte();
            var vals = new float[nv];
            for (int i = 0; i < nv; i++) vals[i] = r.Float();
            int cnt = r.Byte();
            if (_held == null || _held.Length != _parts.Count)
            {
                _held = new Pose[_parts.Count];
                for (int i = 0; i < _parts.Count; i++) _held[i] = _seen[i];
            }
            for (int k = 0; k < cnt; k++)
            {
                int idx = r.Byte() | (r.Byte() << 8);
                var p = new Pose
                {
                    A = r.Byte() != 0,
                    P = new Vector3(r.Float(), r.Float(), r.Float()),
                    R = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float()),
                    S = new Vector3(r.Float(), r.Float(), r.Float()),
                };
                if (idx < _held.Length) _held[idx] = p;
            }
            if (nv == _vals.Count) _heldVals = vals;
            if (!_holding) LoggerUtil.Log("COOP well: following the peer's winch");
            _holding = true;
            _dirty = _finalPending = false;
            Applied++;
            ApplyHeld();
        }

        public string Status()
        {
            return "well=" + (_found ? (_holding ? "held" : "own") : "-") + " wellTx=" + Sent + " wellRx=" + Recv;
        }
    }
}
