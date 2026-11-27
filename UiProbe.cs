using System;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

namespace GrannyCoop
{
    /// <summary>QA (--coop-uidump): press Play in the menu, then log the UI tree
    /// of the settings page and save a screenshot, to place the co-op lobby
    /// controls next to the game's own.</summary>
    internal sealed class UiProbe
    {
        private int _frames = -1;
        private bool _done;
        private float _clickAt;

        public void Tick(string scene, Action<string> click)
        {
            if (_done || scene != "Menu") return;
            if (_frames < 0) { _frames = 0; return; }
            _frames++;
            if (_frames == 240) { click("Play"); _clickAt = Time.unscaledTime; }
            if (_clickAt > 0f && Time.unscaledTime - _clickAt > 2.5f) { Dump("after-play"); _done = true; }
        }

        private static void Dump(string tag)
        {
            try
            {
                // Roots of every button, active or not: whatever holds the menu.
                var buttons = UnityEngine.Object.FindObjectsByType<Button>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                var roots = new System.Collections.Generic.List<Transform>();
                foreach (var b in buttons)
                {
                    if (b == null) continue;
                    var r = b.transform.root;
                    if (!roots.Contains(r)) roots.Add(r);
                }
                LoggerUtil.Log("COOP uidump " + tag + ": " + buttons.Length + " buttons, " + roots.Count + " roots, screen " +
                               Screen.width + "x" + Screen.height);
                foreach (var r in roots) Walk(r, 0);
                LoggerUtil.Log("COOP uidump done");
            }
            catch (Exception e) { LoggerUtil.Log("COOP uidump FAILED: " + e.Message); }
        }

        private static void Walk(Transform t, int depth)
        {
            if (depth > 14 || !t.gameObject.activeInHierarchy) return;
            var sb = new StringBuilder();
            sb.Append(' ', depth * 2).Append(t.name);
            try
            {
                var rt = t.GetComponent<RectTransform>();
                if (rt != null) sb.Append(" pos=" + rt.anchoredPosition + " size=" + rt.sizeDelta + " amin=" + rt.anchorMin + " amax=" + rt.anchorMax);
                var txt = t.GetComponent<Text>();
                if (txt != null) sb.Append(" TEXT='" + txt.text + "' size=" + txt.fontSize);
                var img = t.GetComponent<Image>();
                if (img != null) sb.Append(" IMG=" + (img.sprite != null ? img.sprite.name : "-"));
                if (t.GetComponent<Button>() != null) sb.Append(" [Button]");
                var tg = t.GetComponent<Toggle>();
                if (tg != null) sb.Append(" [Toggle on=" + tg.isOn + "]");
                var dd = t.GetComponent<Dropdown>();
                if (dd != null) sb.Append(" [Dropdown value=" + dd.value + "]");
            }
            catch (Exception e) { sb.Append(" !" + e.Message); }
            LoggerUtil.Log("COOP uidump " + sb);
            for (int i = 0; i < t.childCount; i++) Walk(t.GetChild(i), depth + 1);
        }
    }
}
