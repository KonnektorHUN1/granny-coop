using System;
using System.Collections.Generic;
using Il2Cpp;
using UnityEngine;
using UnityEngine.AI;

namespace GrannyCoop
{
    /// <summary>
    /// v0.20.0: more than one Granny (owner request: "a button where the host
    /// chooses how many grannies are in the game").
    ///
    /// The host picks 1-4 in the lobby. Every game copies the scene's Granny
    /// (Instantiate: her own children - eye, sight trigger, animation, agent -
    /// come along; references to the house, waypoints and player stay shared)
    /// as many extra times. On the host the copies run their own AI, each with
    /// its own GrannyArbiter so it can chase any player. On a guest the copies
    /// are pinned to the host's (agent off, position, facing and clip from the
    /// host, 20 Hz), and their AI still decides whether it catches the local
    /// player - the same model as the first Granny.
    /// </summary>
    internal static class GrannyCrowd
    {
        public const byte KExtras = 44;
        public const int Max = 4;

        /// <summary>How many Grannies in total (the lobby's choice, host's for a guest).</summary>
        public static int Want = 1;
        public static readonly List<EnemyAIGranny> Extras = new List<EnemyAIGranny>();
        private static readonly HashSet<IntPtr> _extraPtr = new HashSet<IntPtr>();
        private static readonly List<Vector3> _home = new List<Vector3>();
        private static bool _spawned;
        private static float _sceneAt = -1f, _dayWas = -2f, _sendAt;
        private static Vector3 _startPos;

        // Guest: the host's pose per extra.
        private sealed class Target { public bool Has; public Vector3 Pos; public float Yaw; public string Clip; public byte Chased = 255; }
        private static readonly List<Target> _targets = new List<Target>();

        public static bool IsExtra(EnemyAIGranny ai)
        {
            try { return ai != null && _extraPtr.Contains(ai.Pointer); } catch { return false; }
        }

        /// <summary>0 for the scene's own Granny, 1.. for the copies, -1 unknown.</summary>
        public static int IndexOf(EnemyAIGranny ai, EnemyAIGranny original)
        {
            if (ai == null) return -1;
            try
            {
                if (original != null && ai.Pointer == original.Pointer) return 0;
                for (int i = 0; i < Extras.Count; i++) if (Extras[i] != null && Extras[i].Pointer == ai.Pointer) return i + 1;
            }
            catch { }
            return -1;
        }

        public static EnemyAIGranny At(int index, EnemyAIGranny original)
        {
            if (index == 0) return original;
            int i = index - 1;
            return i >= 0 && i < Extras.Count ? Extras[i] : null;
        }

        public static void Reset()
        {
            Extras.Clear(); _extraPtr.Clear(); _home.Clear(); _targets.Clear();
            _spawned = false; _sceneAt = -1f; _dayWas = -2f; _started.Clear(); _runAt = 0f;
        }

        /// <summary>Every game, per frame in the gameplay scene: make the copies once
        /// the scene has settled; put them back home on a new day.</summary>
        public static void Tick(EnemyAIGranny original, bool isHost)
        {
            if (original == null) return;
            float now = Time.unscaledTime;
            if (_sceneAt < 0f) { _sceneAt = now; try { _startPos = original.transform.position; } catch { } }
            // Copy her once she is up and walking in the house (owner test: copies
            // made while she still waited at her start spot never got going).
            if (!_spawned && Want > 1 && now - _sceneAt > 4f)
            {
                bool going = false;
                try { going = original.GrannyMoving || (original.transform.position - _startPos).sqrMagnitude > 9f; } catch { }
                if (going || now - _sceneAt > 90f) Spawn(original, isHost);
            }
            if (!_spawned || Extras.Count == 0) return;
            if (isHost) KeepRunning(original);

            float day = ReviveState.Day();
            if (_dayWas > -2f && day != _dayWas) SendHome();
            _dayWas = day;
        }

        private static void Spawn(EnemyAIGranny original, bool isHost)
        {
            _spawned = true;
            int n = Mathf.Clamp(Want, 1, Max) - 1;
            var src = original.gameObject;
            var basePos = original.transform.position;
            for (int i = 0; i < n; i++)
            {
                try
                {
                    // Around her, on the navmesh, so the copies do not stand inside her.
                    var p = basePos + Quaternion.Euler(0f, 120f * i + 60f, 0f) * Vector3.forward * 3f;
                    if (NavMesh.SamplePosition(p, out var hit, 6f, NavMesh.AllAreas)) p = hit.position;
                    else p = basePos;
                    var go = UnityEngine.Object.Instantiate(src, p, original.transform.rotation);
                    go.name = src.name + " (Coop " + (i + 1) + ")";
                    var ai = go.GetComponent<EnemyAIGranny>();
                    if (ai == null) { UnityEngine.Object.Destroy(go); continue; }
                    Extras.Add(ai);
                    _extraPtr.Add(ai.Pointer);
                    _home.Add(p);
                    _targets.Add(new Target());
                    if (!isHost)
                    {
                        foreach (var a in go.GetComponentsInChildren<NavMeshAgent>(true)) { try { a.enabled = false; } catch { } }
                    }
                    else
                    {
                        // Off on a patrol of her own.
                        try { ai.newNav(); } catch { }
                    }
                }
                catch (Exception e) { LoggerUtil.Log("COOP grannies: copy " + (i + 1) + " FAILED: " + e.GetType().Name + ": " + e.Message); }
            }
            LoggerUtil.Log("COOP grannies: " + (Extras.Count + 1) + " Grannies in this house (" + Extras.Count + " copies)" + (isHost ? "" : ", following the host's"));
        }

        // Host: a fresh copy came up with its AI and agent switched off (owner test:
        // en=False, nav=False - the house's start-of-day script only switches on
        // the Granny it knows). Switch them on and get each onto the navmesh.
        private static float _runAt;
        private static readonly HashSet<IntPtr> _started = new HashSet<IntPtr>();

        private static void KeepRunning(EnemyAIGranny original)
        {
            float now = Time.unscaledTime;
            if (now < _runAt) return;
            _runAt = now + 1f;
            bool origOn = true;
            try { origOn = original.enabled; } catch { }
            for (int i = 0; i < Extras.Count; i++)
            {
                var ai = Extras[i];
                if (ai == null) continue;
                try
                {
                    if (origOn && !ai.enabled) ai.enabled = true;
                    var nav = ai.navComponent;
                    if (nav == null) continue;
                    if (!nav.enabled) nav.enabled = true;
                    if (!nav.isOnNavMesh)
                    {
                        var p = ai.transform.position;
                        if (NavMesh.SamplePosition(p, out var hit, 8f, NavMesh.AllAreas)) nav.Warp(hit.position);
                        else if (NavMesh.SamplePosition(original.transform.position, out var hit2, 8f, NavMesh.AllAreas)) nav.Warp(hit2.position);
                    }
                    if (nav.isOnNavMesh && _started.Add(ai.Pointer))
                    {
                        nav.isStopped = false;
                        if (nav.speed < 0.1f) nav.speed = original.navComponent != null ? original.navComponent.speed : 2.3f;
                        ai.newNav();
                        LoggerUtil.Log("COOP grannies: copy " + (i + 1) + " is walking (" + Describe(ai) + ")");
                    }
                }
                catch (Exception e) { LoggerUtil.Log("COOP grannies: copy " + (i + 1) + " start FAILED: " + e.Message); }
            }
        }

        private static void SendHome()
        {
            for (int i = 0; i < Extras.Count; i++)
            {
                var ai = Extras[i];
                if (ai == null) continue;
                try
                {
                    var nav = ai.navComponent;
                    if (nav != null && nav.enabled && nav.isOnNavMesh) nav.Warp(_home[i]);
                    else ai.transform.position = _home[i];
                    ai.StopAllCoroutines();
                    ai.playerGetCaught = false; ai.attackingPlayer = false; ai.seePlayer = false; ai.huntPlayer = false;
                    ai.newNav();
                }
                catch { }
            }
            LoggerUtil.Log("COOP grannies: new day, the copies go back to where they started");
        }

        // ---- host -> guests -----------------------------------------------------------

        /// <summary>Host, 20 Hz: every copy's pose, clip and whom it chases.</summary>
        public static void SendExtras(Func<byte[], bool> send, Func<int, byte> chasedOf)
        {
            if (Extras.Count == 0) return;
            float now = Time.unscaledTime;
            if (now < _sendAt) return;
            _sendAt = now + 0.05f;
            using (var ms = new System.IO.MemoryStream())
            using (var w = new System.IO.BinaryWriter(ms))
            {
                w.Write(KExtras); w.Write((byte)Extras.Count);
                for (int i = 0; i < Extras.Count; i++)
                {
                    var ai = Extras[i];
                    Vector3 p = Vector3.zero; float yaw = 0f; string clip = "";
                    try { p = ai.transform.position; yaw = ai.transform.eulerAngles.y; clip = GrannySync.PlayingClip(ai, false); } catch { }
                    w.Write(p.x); w.Write(p.y); w.Write(p.z); w.Write(yaw); w.Write(clip ?? "");
                    w.Write(chasedOf(i + 1));
                }
                send(ms.ToArray());
            }
        }

        public static void OnExtras(MsgReader r)
        {
            int n = r.Byte();
            for (int i = 0; i < n; i++)
            {
                var p = new Vector3(r.Float(), r.Float(), r.Float());
                float yaw = r.Float(); string clip = r.Str(); byte chased = r.Byte();
                if (i >= _targets.Count) continue;
                var t = _targets[i];
                t.Has = true; t.Pos = p; t.Yaw = yaw; t.Clip = clip; t.Chased = chased;
            }
        }

        /// <summary>Does any copy chase this player (host's word, on a guest)?</summary>
        public static bool AnyChases(byte id)
        {
            foreach (var t in _targets) if (t.Has && t.Chased == id) return true;
            return false;
        }

        /// <summary>Guest, LateUpdate: the copies where the host has them.</summary>
        public static void ApplyGuest(float dt)
        {
            for (int i = 0; i < Extras.Count && i < _targets.Count; i++)
            {
                var ai = Extras[i]; var t = _targets[i];
                if (ai == null || !t.Has) continue;
                try
                {
                    var tr = ai.transform;
                    float a = Vector3.Distance(tr.position, t.Pos) > 2.5f ? 1f : 1f - Mathf.Exp(-18f * dt);
                    tr.position = Vector3.Lerp(tr.position, t.Pos, a);
                    tr.rotation = Quaternion.Slerp(tr.rotation, Quaternion.Euler(0f, t.Yaw, 0f), 1f - Mathf.Exp(-12f * dt));
                    GrannySync.ApplyClip(ai, t.Clip);
                }
                catch { }
            }
        }

        public static string Describe(EnemyAIGranny ai)
        {
            if (ai == null) return "-";
            try
            {
                var nav = ai.navComponent;
                return "en=" + ai.enabled + "/" + ai.gameObject.activeInHierarchy +
                       " nav=" + (nav != null ? (nav.enabled + " on=" + nav.isOnNavMesh + " stop=" + nav.isStopped + " spd=" + nav.speed.ToString("F1") + " path=" + nav.hasPath + " dest=" + nav.destination) : "-") +
                       " target=" + (ai.target != null ? ai.target.name : "-") + " moving=" + ai.GrannyMoving +
                       " startWalk=" + ai.startWalk + " wpStart=" + ai.waypointStart + " wpStop=" + ai.waypointStop + " wpWait=" + ai.waypointWaitTime +
                       " search=" + ai.startTimerSearch + " see=" + ai.seePlayer + " hunt=" + ai.huntPlayer + " caught=" + ai.playerGetCaught;
            }
            catch (Exception e) { return "err " + e.Message; }
        }

        public static string Status()
        {
            var sb = new System.Text.StringBuilder("grannies=" + (Extras.Count + 1) + "/" + Want);
            foreach (var e in Extras) { try { var p = e.transform.position; sb.Append(" g@" + p.x.ToString("F1") + "," + p.y.ToString("F1") + "," + p.z.ToString("F1")); } catch { } }
            return sb.ToString();
        }
    }
}
