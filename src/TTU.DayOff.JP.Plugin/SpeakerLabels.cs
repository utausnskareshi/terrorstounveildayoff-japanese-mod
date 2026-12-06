using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// Some subtitles show the speaker as a separate coloured label ("Boss:") placed by hand just left of the
    /// English line. The Japanese line and name have different widths, so the label would overlap the line or
    /// float away from it. While Japanese is shown, each label's right edge is kept at the left edge of its
    /// subtitle's first line; the original position is restored for other languages.
    /// </summary>
    internal static class SpeakerLabels
    {
        private sealed class State
        {
            public Vector2 Original; // anchoredPosition as the developer placed it

            // What the last placement was made for: nothing is measured again until one of these changes.
            public bool Placed;
            public string SubtitleText, LabelText;
            public Font SubtitleFont, LabelFont;
            public int SubtitleSize, LabelSize;
            public float PixelsPerUnit, LabelScale;
            public Rect SubtitleRect, LabelRect;
            public Vector2 Position;
        }

        private static readonly Dictionary<Text, State> Labels = new Dictionary<Text, State>();

        /// <summary>"Boss:", "Dave:", ... (short name followed by a colon).</summary>
        public static bool IsSpeakerLabel(string english)
        {
            if (string.IsNullOrEmpty(english)) return false;
            string s = english.Trim();
            if (s.Length < 2 || s.Length > 16 || s[s.Length - 1] != ':') return false;
            for (int i = 0; i < s.Length - 1; i++)
            {
                char c = s[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == ' ' || c == '.' || c == '\'' || c == '-')) return false;
            }
            return true;
        }

        public static void Register(Text label)
        {
            if (label == null || Labels.ContainsKey(label)) return;
            if (ParentText(label) == null) return;
            var state = new State { Original = label.rectTransform.anchoredPosition };
            Labels[label] = state;
            if (label.isActiveAndEnabled) Place(label, state);
        }

        /// <summary>Called every frame (after the game's Update) while Japanese is selected.</summary>
        public static void LateUpdate()
        {
            if (Labels.Count == 0) return;
            foreach (var kv in Labels)
            {
                if (kv.Key != null && kv.Key.isActiveAndEnabled) Place(kv.Key, kv.Value);
            }
        }

        /// <summary>The registered speaker label of a subtitle, if any.</summary>
        public static Text LabelOf(Text subtitle)
        {
            if (Labels.Count == 0 || subtitle == null) return null;
            foreach (var label in Labels.Keys)
            {
                if (label != null && label.transform.parent == subtitle.transform) return label;
            }
            return null;
        }

        /// <summary>Left edge of the English label as the developer placed it, in the subtitle's local space.</summary>
        public static bool TryGetEnglishLeft(Text label, out float left)
        {
            left = 0f;
            if (!Labels.TryGetValue(label, out var state) || !TextPatcher.TryGetOriginal(label, out string english)) return false;
            var rt = label.rectTransform;
            float originalX = rt.localPosition.x - (rt.anchoredPosition.x - state.Original.x);
            float width = LegacyText.Width(label, english, FontManager.OriginalLegacyFont(label) ?? label.font);
            Rect lr = rt.rect;
            left = originalX + (lr.xMin + (lr.width - width) * LegacyText.HorizontalAnchor(label.alignment)) * rt.localScale.x;
            return true;
        }

        private static Text ParentText(Text label)
        {
            var parent = label.transform.parent;
            return parent != null ? parent.GetComponent<Text>() : null;
        }

        private static void Place(Text label, State s)
        {
            var subtitle = ParentText(label);
            if (subtitle == null) return;
            var rt = label.rectTransform;
            string subtitleText = subtitle.text, labelText = label.text;
            Rect sr = subtitle.rectTransform.rect, lr = rt.rect;
            if (s.Placed && ReferenceEquals(subtitleText, s.SubtitleText) && ReferenceEquals(labelText, s.LabelText) &&
                ReferenceEquals(subtitle.font, s.SubtitleFont) && ReferenceEquals(label.font, s.LabelFont) &&
                subtitle.fontSize == s.SubtitleSize && label.fontSize == s.LabelSize &&
                subtitle.pixelsPerUnit == s.PixelsPerUnit && rt.localScale.x == s.LabelScale &&
                sr == s.SubtitleRect && lr == s.LabelRect && rt.anchoredPosition == s.Position)
                return; // nothing changed since the last placement

            if (!string.IsNullOrEmpty(subtitleText) && !string.IsNullOrEmpty(labelText) && FontManager.ContainsJapanese(labelText))
            {
                // Left edge of the subtitle's first line, in the subtitle's local space.
                float lineWidth = LegacyText.Width(subtitle, LegacyText.FirstLine(subtitleText), subtitle.font);
                float textLeft = sr.xMin + (sr.width - lineWidth) * LegacyText.HorizontalAnchor(subtitle.alignment);

                // Right edge of the label's text, in the label's local space.
                float labelWidth = LegacyText.Width(label, labelText, label.font);
                float labelRight = lr.xMin + (lr.width - labelWidth) * LegacyText.HorizontalAnchor(label.alignment) + labelWidth;

                // The full-width colon carries its own spacing, so the label can end right where the line starts.
                float dx = textLeft - labelRight * rt.localScale.x - rt.localPosition.x;
                if (Mathf.Abs(dx) > 0.01f) rt.anchoredPosition += new Vector2(dx, 0f);
            }

            s.Placed = true;
            s.SubtitleText = subtitleText;
            s.LabelText = labelText;
            s.SubtitleFont = subtitle.font;
            s.LabelFont = label.font;
            s.SubtitleSize = subtitle.fontSize;
            s.LabelSize = label.fontSize;
            s.PixelsPerUnit = subtitle.pixelsPerUnit;
            s.LabelScale = rt.localScale.x;
            s.SubtitleRect = sr;
            s.LabelRect = lr;
            s.Position = rt.anchoredPosition;
        }

        public static void Revert()
        {
            foreach (var kv in Labels)
            {
                if (kv.Key != null) kv.Key.rectTransform.anchoredPosition = kv.Value.Original;
            }
            Labels.Clear();
        }

        /// <summary>Drops entries for destroyed objects (called on scene load).</summary>
        public static void Prune()
        {
            var dead = new List<Text>();
            foreach (var k in Labels.Keys)
            {
                if (k == null) dead.Add(k);
            }
            foreach (var k in dead) Labels.Remove(k);
        }
    }
}
