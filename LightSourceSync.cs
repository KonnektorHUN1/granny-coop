using System;
using Il2Cpp;
using UnityEngine;

namespace GrannyCoop
{
    /// <summary>
    /// Lantern / flashlight (v0.12.0).
    ///
    /// The game (ISIL, build 26572705): lanternController / flashlightController
    /// keep playerHaveLantern / playerHaveFlashlight, and every Update set their
    /// in-hand object (lanternPlayer / flashlightPlayer: model plus Light) active
    /// while the player and PlayerEyes are active and the flag is set; there is
    /// no on/off switch. pickupLantern / pickupFlashlight raycast for an object
    /// tagged "lykta" / "flashlight" and Destroy it on pickup. Which of the two
    /// exists is the Light sources option, which the lobby syncs.
    ///
    /// Here: the local flag rides in the 20 Hz state packet; the peer's avatar
    /// carries a copy of this end's own in-hand object (the game's model and its
    /// real Light) in its left hand. Each player picks up their own light source
    /// (v0.12.2): the world pickup stays in every player's world.
    /// </summary>
    internal sealed class LightSourceSync
    {
        public const byte None = 0, Lantern = 1, Flashlight = 2;

        private lanternController _lantern;
        private flashlightController _flash;
        private float _bindAccum;
        private bool _bindLogged;

        private byte _remoteShown = 255;
        private GameObject _hidden;
        private string _hiddenTag;

        public byte Local { get; private set; }

        public void Reset()
        {
            Restore();
            _lantern = null; _flash = null;
            _bindLogged = false;
            _remoteShown = 255;
            _hideWant = null;
            Local = None;
        }

        private void Bind(float dt)
        {
            if (_lantern != null && _flash != null) return;
            _bindAccum += dt;
            if (_bindAccum < 1f) return;
            _bindAccum = 0f;
            try
            {
                if (_lantern == null)
                {
                    var l = UnityEngine.Object.FindObjectsByType<lanternController>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    if (l.Length > 0) _lantern = l[0];
                }
                if (_flash == null)
                {
                    var f = UnityEngine.Object.FindObjectsByType<flashlightController>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    if (f.Length > 0) _flash = f[0];
                }
                if (!_bindLogged && (_lantern != null || _flash != null))
                {
                    _bindLogged = true;
                    LoggerUtil.Log("COOP light: bound lantern=" + Describe(_lantern != null ? _lantern.lanternPlayer : null) +
                                   " flashlight=" + Describe(_flash != null ? _flash.flashlightPlayer : null));
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP light: bind FAILED: " + e.Message); }
        }

        private static string Describe(GameObject go)
        {
            if (go == null) return "-";
            try
            {
                var lights = go.GetComponentsInChildren<Light>(true);
                string l = lights.Length > 0 ? lights[0].type + " range=" + lights[0].range.ToString("F1") + " int=" + lights[0].intensity.ToString("F1") : "no light";
                return "'" + go.name + "' layer=" + go.layer + " lights=" + lights.Length + " (" + l + ") scale=" + go.transform.lossyScale;
            }
            catch { return go.name; }
        }

        /// <summary>Per frame in the gameplay scene: read the local flag and dress
        /// the peer's avatar.</summary>
        public void Tick(float dt, System.Collections.Generic.IEnumerable<RemoteAvatar> avatars)
        {
            Bind(dt);
            try
            {
                Local = _lantern != null && _lantern.playerHaveLantern ? Lantern
                      : _flash != null && _flash.playerHaveFlashlight ? Flashlight : None;
            }
            catch { Local = None; }

            if (avatars == null) return;
            foreach (var avatar in avatars)
            {
                if (avatar == null) continue;
                byte remote = avatar.LightKnown ? avatar.LightHeld : None;
                if (remote == avatar.LightShown) continue;
                avatar.LightShown = remote;
                GameObject src = null;
                try
                {
                    if (remote == Lantern && _lantern != null) src = _lantern.lanternPlayer;
                    else if (remote == Flashlight && _flash != null) src = _flash.flashlightPlayer;
                }
                catch { }
                avatar.SetLeftHand(src, remote == Flashlight);
                LoggerUtil.Log("COOP light: player " + avatar.Id + " holds " + Name(remote));

                // Their pickup is gone from their world; take it out of ours.
                // v0.12.2: each player takes their own light source (owner
                // request), so the world pickup is no longer hidden here.
                _hideWant = null;
                Restore();
            }

            // The world may still be loading when the first packet arrives.
            if (_hideWant != null && _hidden == null)
            {
                _hideAccum += dt;
                if (_hideAccum >= 2f && _hideTries < 15)
                {
                    _hideAccum = 0f;
                    _hideTries++;
                    if (Hide(_hideWant)) _hideWant = null;
                }
            }
        }

        private string _hideWant;
        private int _hideTries;
        private float _hideAccum = 99f;

        private bool Hide(string tag)
        {
            Restore();
            try
            {
                var objs = GameObject.FindGameObjectsWithTag(tag);
                if (objs.Length == 0) { if (_hideTries <= 1 || _hideTries == 15) LoggerUtil.Log("COOP light: no world '" + tag + "' to hide (try " + _hideTries + ")"); return false; }
                _hidden = objs[0];
                _hiddenTag = tag;
                _hidden.SetActive(false);
                LoggerUtil.Log("COOP light: hid world pickup '" + _hidden.name + "' (" + tag + ")");
                return true;
            }
            catch (Exception e) { LoggerUtil.Log("COOP light: hide FAILED: " + e.Message); return false; }
        }

        private void Restore()
        {
            if (_hidden == null) return;
            try { _hidden.SetActive(true); LoggerUtil.Log("COOP light: world pickup '" + _hidden.name + "' back"); } catch { }
            _hidden = null;
            _hiddenTag = null;
        }

        /// <summary>QA (--coop-lighttest): take the light source the way a pickup
        /// leaves the game - the controller's flag set, the world object gone.</summary>
        public bool QaTake()
        {
            try
            {
                if (_lantern != null && GameObject.FindGameObjectsWithTag("lykta").Length > 0)
                {
                    _lantern.playerHaveLantern = true;
                    foreach (var o in GameObject.FindGameObjectsWithTag("lykta")) UnityEngine.Object.Destroy(o);
                    LoggerUtil.Log("COOP light QA: took the lantern");
                    return true;
                }
                if (_flash != null && GameObject.FindGameObjectsWithTag("flashlight").Length > 0)
                {
                    _flash.playerHaveFlashlight = true;
                    foreach (var o in GameObject.FindGameObjectsWithTag("flashlight")) UnityEngine.Object.Destroy(o);
                    LoggerUtil.Log("COOP light QA: took the flashlight");
                    return true;
                }
                LoggerUtil.Log("COOP light QA: no light source in the world (lykta=" +
                               GameObject.FindGameObjectsWithTag("lykta").Length + " flashlight=" +
                               GameObject.FindGameObjectsWithTag("flashlight").Length + ")");
            }
            catch (Exception e) { LoggerUtil.Log("COOP light QA FAILED: " + e.Message); }
            return false;
        }

        /// <summary>v0.16.0, spectator: show the teammate's light in the view model
        /// (called after the controllers' Update, which follow our own flags).</summary>
        public void ViewModel(byte which)
        {
            try
            {
                if (_lantern != null && _lantern.lanternPlayer != null) _lantern.lanternPlayer.SetActive(which == Lantern);
                if (_flash != null && _flash.flashlightPlayer != null) _flash.flashlightPlayer.SetActive(which == Flashlight);
            }
            catch { }
        }

        public static string Name(byte b) => b == Lantern ? "lantern" : b == Flashlight ? "flashlight" : "nothing";
    }
}
