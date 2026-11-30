using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// The well winch (v0.17.1, rewritten in v0.17.2 after "the winch can't be
    /// cranked by any player").
    ///
    /// What the game does (Cpp2IL ISIL of build 26572705, 2026-11-30):
    ///   - <c>playerVevar</c> sits on the player's "BrunnsvevRay" object. Each
    ///     Update it raycasts from the view; when it hits the "brunnsvev" tag and
    ///     <c>vevInPlace</c> (the handle is on the well) and not <c>noMoreVev</c>
    ///     (rope already up), it shows the crank button, and while its
    ///     <c>playSound</c> flag is set it rotates <c>winch</c> (BrunnVevPinne)
    ///     and translates <c>rope</c> (BrunnRep) up by deltaTime.
    ///   - <c>vevaBrunnsVev</c> sets <c>playerVevar.playSound</c> while the crank
    ///     key/button is held, so <c>playSound</c> = "this player is cranking".
    ///   - <c>stopRopeTrigger</c> ends it at the top.
    ///
    /// v0.17.1 mirrored every field of that script (including <c>enabled</c>
    /// and <c>vevInPlace</c>) and re-applied the peer's copy every frame, so a
    /// player whose handle was placed got <c>vevInPlace=false</c> written back
    /// and could not crank. Now:
    ///   - only the rope and winch transforms move, and only while the sending
    ///     player is cranking (<c>playSound</c>), plus one final pose;
    ///   - the receiver applies each message once; nothing is held;
    ///   - <c>vevInPlace</c> and <c>noMoreVev</c> only ever go false -> true
    ///     from the peer (handle placed / rope up for everybody).
    /// </summary>
    internal sealed class WellSync
    {
        public const byte KPose = 20, KReq = 21;   // KReq is no longer sent (kept for old peers)
        private const float SendInterval = 1f / 15f;
        private const int MaxParts = 64;

        private object _script;
        private PropertyInfo _cranking;   // playSound
        private PropertyInfo _inPlace;    // vevInPlace
        private PropertyInfo _noMore;     // noMoreVev
        private readonly List<Transform> _parts = new List<Transform>();
        private bool _found;
        private int _tries;
        private float _clock, _scanAt, _sendAccum;
        private bool _wasCranking;
        private bool _lastInPlace, _lastNoMore;
        public int Sent, Recv, Applied;
        /// <summary>QA (--coop-welltest, host): 40 s after binding, 4 s of fake
        /// cranking: the rope and winch are moved here and sent as a crank.</summary>
        public bool QaTest;
        private float _qaAt = -1f;

        public void Reset()
        {
            _script = null; _cranking = _inPlace = _noMore = null; _parts.Clear();
            _found = false; _tries = 0; _clock = _scanAt = _sendAccum = 0f;
            _wasCranking = false; _lastInPlace = _lastNoMore = false;
            Sent = Recv = Applied = 0;
        }

        private void Find()
        {
            _tries++;
            try
            {
                var asm = typeof(Il2Cpp.EnemyAIGranny).Assembly;
                Type wellType = asm.GetType("Il2Cpp.playerVevar");
                if (wellType == null)
                    foreach (var t in asm.GetTypes())
                        if (t.Name == "playerVevar") { wellType = t; break; }
                if (wellType == null) { if (_tries == 1) LoggerUtil.Log("COOP well: no playerVevar type"); return; }

                MonoBehaviour inst = null;
                foreach (var mb in UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (mb == null) continue;
                    string n;
                    try { n = mb.GetIl2CppType().Name; } catch { continue; }
                    if (n != "playerVevar") continue;
                    if (inst == null || (!inst.isActiveAndEnabled && mb.isActiveAndEnabled)) inst = mb;
                }
                if (inst == null) { if (_tries == 1) LoggerUtil.Log("COOP well: no playerVevar in the scene (yet)"); return; }
                _script = Activator.CreateInstance(wellType, inst.Pointer);

                const BindingFlags F = BindingFlags.Public | BindingFlags.Instance;
                _cranking = wellType.GetProperty("playSound", F);
                _inPlace = wellType.GetProperty("vevInPlace", F);
                _noMore = wellType.GetProperty("noMoreVev", F);
                if (_cranking != null && _cranking.PropertyType != typeof(bool)) _cranking = null;
                if (_inPlace != null && _inPlace.PropertyType != typeof(bool)) _inPlace = null;
                if (_noMore != null && _noMore.PropertyType != typeof(bool)) _noMore = null;

                var seen = new HashSet<IntPtr>();
                foreach (var name in new[] { "rope", "winch" })
                {
                    Transform root = null;
                    try
                    {
                        var v = wellType.GetProperty(name, F)?.GetValue(_script);
                        if (v is GameObject g) root = g.transform;
                        else if (v is Component c) root = c.transform;
                    }
                    catch { }
                    if (root == null) continue;
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                        if (t != null && _parts.Count < MaxParts && seen.Add(t.Pointer)) _parts.Add(t);
                }
                _lastInPlace = ReadBool(_inPlace);
                _lastNoMore = ReadBool(_noMore);
                _found = _cranking != null && _parts.Count > 0;
                LoggerUtil.Log("COOP well: bound playerVevar on '" + inst.gameObject.name + "' parts=" + _parts.Count +
                               " cranking=" + (_cranking != null ? "playSound" : "-") +
                               " inPlace=" + (_inPlace != null ? _lastInPlace.ToString() : "-") +
                               " noMore=" + (_noMore != null ? _lastNoMore.ToString() : "-") + (_found ? "" : " (not synced)"));
            }
            catch (Exception e) { LoggerUtil.Log("COOP well: find FAILED: " + e.GetType().Name + ": " + e.Message); }
        }

        private bool ReadBool(PropertyInfo p)
        {
            if (p == null || _script == null) return false;
            try { return (bool)p.GetValue(_script); } catch { return false; }
        }

        public void LateTick(float dt, CoopRole role, bool connected, Func<byte[], bool> send)
        {
            if (role == CoopRole.Off) return;
            _clock += dt;
            if (!_found)
            {
                if (_tries >= 20 || _clock < _scanAt) return;
                _scanAt = _clock + 3f;
                Find();
                if (!_found) return;
            }
            if (!connected) { _wasCranking = false; return; }

            bool cranking = ReadBool(_cranking);
            if (QaTest && role == CoopRole.Host)
            {
                if (_qaAt < 0f) _qaAt = _clock + 40f;
                float k = _clock - _qaAt;
                if (k >= 0f && k < 4f)
                {
                    cranking = true;
                    try { _parts[0].Translate(Vector3.up * dt * 0.3f); if (_parts.Count > 1) _parts[_parts.Count - 1].Rotate(0f, 0f, 200f * dt); } catch { }
                    if (_inPlace != null && !ReadBool(_inPlace)) try { _inPlace.SetValue(_script, true); } catch { }
                    if (k < dt * 2f) LoggerUtil.Log("COOP welltest: cranking from rope " + _parts[0].localPosition);
                }
                else if (k >= 4f && k < 4f + dt * 1.5f) LoggerUtil.Log("COOP welltest: stopped, rope " + _parts[0].localPosition);
            }
            bool inPlace = ReadBool(_inPlace), noMore = ReadBool(_noMore);
            bool flagsNew = (inPlace && !_lastInPlace) || (noMore && !_lastNoMore);
            _lastInPlace = inPlace; _lastNoMore = noMore;

            _sendAccum += dt;
            if (cranking && _sendAccum >= SendInterval) { _sendAccum = 0f; SendPose(send, inPlace, noMore); }
            else if ((!cranking && _wasCranking) || flagsNew) SendPose(send, inPlace, noMore);   // final pose / handle placed / rope up
            if (cranking && !_wasCranking) LoggerUtil.Log("COOP well: local player cranks");
            _wasCranking = cranking;
        }

        private void SendPose(Func<byte[], bool> send, bool inPlace, bool noMore)
        {
            using (var ms = new System.IO.MemoryStream(64 + _parts.Count * 30))
            using (var w = new System.IO.BinaryWriter(ms))
            {
                w.Write(KPose);
                w.Write((byte)2);                               // format 2 (v0.17.2)
                w.Write((byte)((inPlace ? 1 : 0) | (noMore ? 2 : 0)));
                w.Write((byte)_parts.Count);
                foreach (var t in _parts)
                {
                    var p = t.localPosition; var r = t.localRotation;
                    w.Write(p.x); w.Write(p.y); w.Write(p.z);
                    w.Write(r.x); w.Write(r.y); w.Write(r.z); w.Write(r.w);
                }
                if (send(ms.ToArray())) Sent++;
            }
        }

        public void OnMessage(byte kind, MsgReader r, CoopRole role, Func<byte[], bool> send)
        {
            Recv++;
            if (!_found || kind != KPose) return;
            if (r.Byte() != 2) return;                          // v0.17.1 format: ignore
            int flags = r.Byte();
            int n = r.Byte();
            if (n != _parts.Count)
            {
                if (Recv < 3) LoggerUtil.Log("COOP well: part count differs (peer " + n + ", here " + _parts.Count + "), ignored");
                return;
            }
            // Our own player is cranking: ours wins for now; the peer gets it.
            if (ReadBool(_cranking)) return;
            for (int i = 0; i < n; i++)
            {
                var p = new Vector3(r.Float(), r.Float(), r.Float());
                var q = new Quaternion(r.Float(), r.Float(), r.Float(), r.Float());
                try { var t = _parts[i]; if (t != null) { t.localPosition = p; t.localRotation = q; } } catch { }
            }
            try
            {
                if ((flags & 1) != 0 && _inPlace != null && !ReadBool(_inPlace)) { _inPlace.SetValue(_script, true); _lastInPlace = true; LoggerUtil.Log("COOP well: handle placed by the peer"); }
                if ((flags & 2) != 0 && _noMore != null && !ReadBool(_noMore)) { _noMore.SetValue(_script, true); _lastNoMore = true; LoggerUtil.Log("COOP well: rope is up (peer)"); }
            }
            catch { }
            if (Applied++ == 0) LoggerUtil.Log("COOP well: following the peer's winch");
            if (Applied % 15 == 0 || Applied < 3) LoggerUtil.Log("COOP well: peer rope -> " + (_parts.Count > 0 ? _parts[0].localPosition.ToString() : "-"));
        }

        public string Status()
        {
            return "well=" + (_found ? (_wasCranking ? "crank" : "ok") : "-") + " wellTx=" + Sent + " wellRx=" + Recv;
        }
    }
}
