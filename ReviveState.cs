using System;
using System.Collections.Generic;
using UnityEngine;
using UnityStandardAssets.Characters.FirstPerson;

namespace GrannyCoop
{
    /// <summary>
    /// What a catch changes on the player, and how a revive puts it back
    /// (v0.16.1). From the ISIL of build 26572705:
    ///  - FirstPersonController_Egen.PlayerGetsCaught sets playerCaught and
    ///    ragdollIsHere and instantiates playerRagdoll (the body) at
    ///    playerRagdollSP; the camera then follows that body - a revived player's
    ///    view snapped back to where they died;
    ///  - playerCaught.faceGranny keeps turning the eye to Granny until the new
    ///    day, and calls into Footsteps, playerInBeartrap, InventoryController and
    ///    soundEffects, and hides the trap bar and the bed / coffin / car buttons
    ///    - a revived player could not pick anything up.
    /// So while alive, the enabled state of every script under the player, its
    /// hands and the game controller, and the active state of the objects the
    /// catch touches, are recorded; a revive restores exactly that, stops the
    /// catch coroutines and removes the body.
    /// </summary>
    internal sealed class ReviveState
    {
        private readonly List<(Behaviour, bool)> _behaviours = new List<(Behaviour, bool)>();
        private readonly List<(GameObject, bool)> _objects = new List<(GameObject, bool)>();
        private float _at;

        public void Reset() { _behaviours.Clear(); _objects.Clear(); _at = 0f; }

        /// <summary>Every 2 s while alive and playing.</summary>
        public void Record(bool alive, GameObject player)
        {
            if (!alive || player == null || !player.activeSelf) return;
            float now = Time.unscaledTime;
            if (now < _at) return;
            _at = now + 2f;
            _behaviours.Clear(); _objects.Clear();
            try
            {
                foreach (var rootName in new[] { "Player", "HandHoldObjects", "GameController" })
                {
                    var root = GameObject.Find(rootName);
                    if (root == null) continue;
                    foreach (var b in root.GetComponentsInChildren<MonoBehaviour>(true))
                    {
                        if (b == null) continue;
                        _behaviours.Add((b, b.enabled));
                    }
                }
                foreach (var pc in UnityEngine.Object.FindObjectsByType<Il2Cpp.playerCaught>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    foreach (var go in new[] { pc.trapBar, pc.bedButton1, pc.bedButton2, pc.bedButton3, pc.CoffinButton1,
                                               pc.CoffinButton2, pc.CarButton, pc.playerStop, pc.seeHolder, pc.dooropener,
                                               pc.footstepScriptHolder, pc.playerHukaKnapp, pc.MainCam })
                        if (go != null) _objects.Add((go, go.activeSelf));
                }
            }
            catch { }
        }

        public bool Has => _behaviours.Count > 0;

        /// <summary>Undo the catch. Returns a line for the log.</summary>
        public string Restore(GameObject player)
        {
            int beh = 0, objs = 0, bodies = 0;
            try
            {
                foreach (var pc in UnityEngine.Object.FindObjectsByType<Il2Cpp.playerCaught>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    try { pc.StopAllCoroutines(); } catch { }
                    pc.grannyTakePlayer = false; pc.spiderBitePlayer = false; pc.explodingPlayer = false;
                    pc.playerFallDead = false; pc.momSpiderEat = false;
                    pc.stopFOV = false; pc.startFOV = false; pc.timer = 0f;
                }
                foreach (var f in UnityEngine.Object.FindObjectsByType<FirstPersonController_Egen>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    // The body the catch spawned: the camera follows it while
                    // ragdollIsHere is set.
                    string body = f.playerRagdoll != null ? f.playerRagdoll.name + "(Clone)" : null;
                    if (body != null)
                    {
                        foreach (var t in UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                        {
                            if (t == null || t.parent != null || t.name != body) continue;
                            UnityEngine.Object.Destroy(t.gameObject);
                            bodies++;
                        }
                    }
                    f.ragdollIsHere = false;
                    f.playerCaught = false;
                    f.playerRestart = false;
                    try { f.resetPlayerMovement(); } catch { }
                    try { f.enableMouse(); } catch { }
                    try { f.resetMouse(); } catch { }
                }
                foreach (var (b, en) in _behaviours)
                {
                    try { if (b != null && b.enabled != en) { b.enabled = en; beh++; } } catch { }
                }
                foreach (var (go, act) in _objects)
                {
                    try { if (go != null && go.activeSelf != act) { go.SetActive(act); objs++; } } catch { }
                }
                var camT = player != null ? player.transform.Find("CameraShakeAnim/CameraPivot/Main Camera") : null;
                if (camT != null)
                {
                    camT.gameObject.SetActive(true);
                    camT.localPosition = new Vector3(0f, 0.14f, 0f);
                    camT.localRotation = Quaternion.identity;
                }
                if (player != null && !player.activeSelf) player.SetActive(true);
            }
            catch (Exception e) { return "restore FAILED: " + e.GetType().Name + ": " + e.Message; }
            return $"restored {beh} scripts, {objs} objects, removed {bodies} body";
        }

        /// <summary>The game's own dead-body model, for the teammate's corpse.</summary>
        public static GameObject SpawnBody(Vector3 feet, float yaw)
        {
            try
            {
                foreach (var f in UnityEngine.Object.FindObjectsByType<FirstPersonController_Egen>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (f.playerRagdoll == null) continue;
                    var go = UnityEngine.Object.Instantiate(f.playerRagdoll.gameObject, feet + Vector3.up * 0.4f, Quaternion.Euler(0f, yaw, 0f));
                    go.name = "GrannyCoop_TeammateBody";
                    go.SetActive(true);
                    // Its scripts would fade or remove it, or act on our player.
                    foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true)) if (mb != null) mb.enabled = false;
                    // v0.16.2: the ragdoll carries the dead player's death camera;
                    // on the teammate's end it took over the screen (black).
                    int cams = 0;
                    foreach (var c in go.GetComponentsInChildren<Camera>(true)) if (c != null) { UnityEngine.Object.Destroy(c); cams++; }
                    foreach (var l in go.GetComponentsInChildren<AudioListener>(true)) if (l != null) UnityEngine.Object.Destroy(l);
                    LoggerUtil.Log("COOP revive: body copy, " + cams + " camera(s) removed");
                    var parts = new System.Text.StringBuilder();
                    foreach (var t in go.GetComponentsInChildren<Transform>(true))
                    {
                        parts.Append(t.name).Append('[');
                        foreach (var c in t.GetComponents<Component>()) if (c != null) parts.Append(c.GetIl2CppType().Name).Append(',');
                        parts.Append("] ");
                    }
                    LoggerUtil.Log("COOP revive: body parts: " + parts);
                    foreach (var rb in go.GetComponentsInChildren<Rigidbody>(true)) { rb.isKinematic = false; rb.WakeUp(); }
                    return go;
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP revive: body FAILED: " + e.Message); }
            return null;
        }

        /// <summary>Which day it is (startNewDay.daysCounter).</summary>
        public static float Day()
        {
            try
            {
                var a = UnityEngine.Object.FindObjectsByType<Il2Cpp.startNewDay>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                if (a.Length > 0) return a[0].daysCounter;
            }
            catch { }
            return -1f;
        }
    }
}
