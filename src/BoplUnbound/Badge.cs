using System;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace BoplUnbound
{
    /// <summary>
    /// "+ BoplUnbound v..." by the main menu's version number, above BoplFix's badge if there is one. A text of
    /// our own: the version label itself is never touched, because the game compares it between players.
    /// </summary>
    [HarmonyPatch(typeof(printText), "Awake")]
    internal static class Badge
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(printText __instance)
        {
            try
            {
                var version = __instance.GetComponent<TMP_Text>();
                if (!Plugin.ShowBadge.Value || version == null || version.transform.parent.Find("BoplUnboundBadge") != null) return;
                var parent = version.transform.parent;
                var fix = parent.Find("BoplFixBadge")?.GetComponent<TMP_Text>();

                var go = new GameObject("BoplUnboundBadge", typeof(RectTransform));
                go.transform.SetParent(parent, false);
                var t = go.AddComponent<TextMeshProUGUI>();
                t.font = version.font;
                t.fontSharedMaterial = version.fontSharedMaterial;
                t.fontSize = fix != null ? fix.fontSize : version.fontSize * 0.24f;
                t.color = new Color(0.04f, 0.3f, 0.63f);
                t.enableWordWrapping = false;
                t.alignment = TextAlignmentOptions.BottomRight;
                t.raycastTarget = false;
                t.text = "+ BoplUnbound v" + Plugin.Version;
                t.ForceMeshUpdate();

                Corner(version, out Vector3 top, out Vector3 bottom);
                float gap = (top.y - bottom.y) * 0.18f;
                bool above = true;
                if (fix != null)
                {
                    fix.ForceMeshUpdate();
                    Corner(fix, out Vector3 fixTop, out Vector3 fixBottom);
                    above = fixBottom.y >= bottom.y;
                    top.y = Mathf.Max(top.y, fixTop.y);
                    bottom.y = Mathf.Min(bottom.y, fixBottom.y);
                    if (above) gap *= 0.6f;
                }
                var rt = t.rectTransform;
                rt.anchorMin = version.rectTransform.anchorMin;
                rt.anchorMax = version.rectTransform.anchorMax;
                rt.sizeDelta = new Vector2(t.preferredWidth, t.preferredHeight);
                rt.pivot = new Vector2(1f, above ? 0f : 1f);
                rt.position = above ? top + Vector3.up * gap : bottom + Vector3.down * gap;
            }
            catch (Exception e) { Plugin.Log.LogWarning("Badge: " + e.Message); }
        }

        /// <summary>The right edge of what is really drawn (textBounds has padding), in world space.</summary>
        private static void Corner(TMP_Text t, out Vector3 top, out Vector3 bottom)
        {
            t.ForceMeshUpdate();
            float right = float.MinValue, high = float.MinValue, low = float.MaxValue;
            for (int i = 0; i < t.textInfo.characterCount; i++)
            {
                var c = t.textInfo.characterInfo[i];
                if (!c.isVisible) continue;
                right = Mathf.Max(right, c.topRight.x);
                high = Mathf.Max(high, c.ascender);
                low = Mathf.Min(low, c.descender);
            }
            if (right == float.MinValue) { right = t.textBounds.max.x; high = t.textBounds.max.y; low = t.textBounds.min.y; }
            top = t.transform.TransformPoint(new Vector3(right, high));
            bottom = t.transform.TransformPoint(new Vector3(right, low));
        }
    }
}
