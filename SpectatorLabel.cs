using System;
using UnityEngine;
using UnityEngine.UI;

namespace GrannyCoop
{
    /// <summary>
    /// "Spectating: name" at the bottom centre while a dead player waits for the
    /// rest of the team (v0.10.0). The font is the one the game's own UI Text
    /// uses most, so it looks like part of the game.
    /// </summary>
    internal sealed class SpectatorLabel
    {
        private GameObject _root;
        private Text _text;
        private Il2CppTMPro.TextMeshProUGUI _tmp;
        private string _shown;
        private Font _font;
        private bool _fontLogged;

        public void Show(string name) => ShowText("Spectating: " + (string.IsNullOrEmpty(name) ? "teammate" : name));

        public void ShowText(string want)
        {
            try
            {
                if (_root == null) Create();
                if (_root == null) return;
                if (!_root.activeSelf) _root.SetActive(true);
                if (_shown != want)
                {
                    if (_tmp != null) _tmp.text = want; else _text.text = want;
                    _shown = want;
                }
            }
            catch (Exception e)
            {
                LoggerUtil.Log("COOP label FAILED: " + e.GetType().Name + ": " + e.Message);
                _root = null;
            }
        }

        public void Hide()
        {
            try { if (_root != null && _root.activeSelf) _root.SetActive(false); }
            catch { _root = null; }
        }

        public void Destroy()
        {
            try { if (_root != null) UnityEngine.Object.Destroy(_root); } catch { }
            _root = null;
            _text = null;
            _tmp = null;
            _shown = null;
        }

        /// <summary>The game draws its own text with TextMeshPro (no UI Text in
        /// the gameplay scene uses anything but Unity's built-in font), so its
        /// TMP font asset is the one that matches; the one most used by live
        /// TMP texts wins, then any loaded asset that is not TMP's default.</summary>
        private Il2CppTMPro.TMP_FontAsset GameTmpFont()
        {
            try
            {
                var counts = new System.Collections.Generic.Dictionary<string, int>();
                var byName = new System.Collections.Generic.Dictionary<string, Il2CppTMPro.TMP_FontAsset>();
                foreach (var t in Resources.FindObjectsOfTypeAll<Il2CppTMPro.TMP_Text>())
                {
                    if (t == null || t.font == null) continue;
                    var n = t.font.name;
                    counts[n] = counts.TryGetValue(n, out var c) ? c + 1 : 1;
                    byName[n] = t.font;
                }
                var assets = Resources.FindObjectsOfTypeAll<Il2CppTMPro.TMP_FontAsset>();
                var sb = new System.Text.StringBuilder();
                foreach (var kv in counts) sb.Append(kv.Key).Append('=').Append(kv.Value).Append(' ');
                sb.Append("| assets:");
                foreach (var a in assets) if (a != null) sb.Append(' ').Append(a.name);
                LoggerUtil.Log("COOP label: TMP fonts in use " + sb);

                string best = null; int bestN = 0;
                foreach (var kv in counts)
                    if (kv.Value > bestN && !kv.Key.StartsWith("LiberationSans")) { best = kv.Key; bestN = kv.Value; }
                if (best != null) return byName[best];
                foreach (var a in assets)
                    if (a != null && !a.name.StartsWith("LiberationSans")) return a;
            }
            catch (Exception e) { LoggerUtil.Log("COOP label TMP scan FAILED: " + e.Message); }
            return null;
        }

        private Font GameFont()
        {
            if (_font != null) return _font;
            try
            {
                var counts = new System.Collections.Generic.Dictionary<string, int>();
                var byName = new System.Collections.Generic.Dictionary<string, Font>();
                var texts = Resources.FindObjectsOfTypeAll<Text>();
                foreach (var t in texts)
                {
                    if (t == null || t.font == null) continue;
                    var n = t.font.name;
                    if (n.StartsWith("GrannyCoop")) continue;
                    counts[n] = counts.TryGetValue(n, out var c) ? c + 1 : 1;
                    byName[n] = t.font;
                }
                string best = null; int bestN = 0;
                foreach (var kv in counts) if (kv.Value > bestN) { best = kv.Key; bestN = kv.Value; }
                if (best != null) _font = byName[best];
                try
                {
                    var all = Resources.FindObjectsOfTypeAll<Font>();
                    var fs = new System.Text.StringBuilder();
                    foreach (var f in all) if (f != null) fs.Append(' ').Append(f.name);
                    LoggerUtil.Log("COOP label: loaded Font assets:" + fs);
                    if (_font == null || _font.name == "LegacyRuntime")
                        foreach (var f in all)
                            if (f != null && f.name != "LegacyRuntime" && f.name != "Arial") { _font = f; break; }
                }
                catch { }
                if (!_fontLogged)
                {
                    _fontLogged = true;
                    var sb = new System.Text.StringBuilder();
                    foreach (var kv in counts) sb.Append(kv.Key).Append('=').Append(kv.Value).Append(' ');
                    LoggerUtil.Log("COOP label: UI fonts " + sb + "-> using '" + (best ?? "builtin") + "'");
                }
            }
            catch (Exception e) { LoggerUtil.Log("COOP label font scan FAILED: " + e.Message); }
            if (_font == null)
            {
                try { _font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); } catch { }
            }
            return _font;
        }

        private void Create()
        {
            _root = new GameObject("GrannyCoop_SpectatorLabel");
            UnityEngine.Object.DontDestroyOnLoad(_root);
            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32000;
            var scaler = _root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            var go = new GameObject("text");
            go.transform.SetParent(_root.transform, false);

            var tmpFont = GameTmpFont();
            if (tmpFont != null)
            {
                _tmp = go.AddComponent<Il2CppTMPro.TextMeshProUGUI>();
                _tmp.font = tmpFont;
                _tmp.fontSize = 46f;
                _tmp.alignment = Il2CppTMPro.TextAlignmentOptions.Center;
                _tmp.color = Color.white;
                _tmp.enableWordWrapping = false;
                _tmp.raycastTarget = false;
                _tmp.outlineWidth = 0.2f;
                _tmp.outlineColor = new Color32(0, 0, 0, 220);
                var trt = _tmp.rectTransform;
                trt.anchorMin = new Vector2(0.5f, 0f);
                trt.anchorMax = new Vector2(0.5f, 0f);
                trt.pivot = new Vector2(0.5f, 0f);
                trt.anchoredPosition = new Vector2(0f, 70f);
                trt.sizeDelta = new Vector2(1400f, 80f);
                LoggerUtil.Log("COOP label: created (TMP font '" + tmpFont.name + "')");
                return;
            }

            _text = go.AddComponent<Text>();
            _text.font = GameFont();
            _text.fontSize = 46;
            _text.alignment = TextAnchor.MiddleCenter;
            _text.color = Color.white;
            _text.horizontalOverflow = HorizontalWrapMode.Overflow;
            _text.raycastTarget = false;
            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.85f);
            outline.effectDistance = new Vector2(2f, -2f);

            var rt = _text.rectTransform;
            rt.anchorMin = new Vector2(0.5f, 0f);
            rt.anchorMax = new Vector2(0.5f, 0f);
            rt.pivot = new Vector2(0.5f, 0f);
            rt.anchoredPosition = new Vector2(0f, 70f);
            rt.sizeDelta = new Vector2(1400f, 80f);
            LoggerUtil.Log("COOP label: created");
        }
    }
}
