using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// The TextMesh Pro counterpart of SubtitleLayout. A few one-line TMP texts are left-aligned in a box that the
    /// developer moved until the English line looked centred on screen: the hint shown while Escape is held, the
    /// flashlight hint, and the "The next morning" card, whose English line runs far past its narrow box. A Japanese
    /// line of another width starts where the English line starts and would sit off-centre (the card by a third of the
    /// screen), so while Japanese is shown it is kept centred where the English line was. So is a name centred by hand
    /// on a plate behind it (the save point tiles). A typewriter's line is placed by the whole line, so it does not move
    /// while it is being typed. Texts placed off-centre on purpose (a label next to its icon, menus) are left alone, and
    /// so are the dialogue boxes' lines (on world-space canvases: they line up with each other, not with the screen).
    /// </summary>
    internal static class TmpLayout
    {
        private sealed class Entry
        {
            public string LayoutText;
            public float AppliedShift;
            // A typewriter has written this text: what it holds may be part of a line.
            public bool Typed;
        }

        private static readonly Dictionary<TMP_Text, Entry> Entries = new Dictionary<TMP_Text, Entry>();
        private static readonly List<KeyValuePair<TMP_Text, Entry>> Changed = new List<KeyValuePair<TMP_Text, Entry>>();
        private static TextMeshProUGUI _ruler;

        /// <summary>
        /// Called whenever a TMP text gets Japanese text (or a typewriter types a Japanese line into it) while Japanese is
        /// selected. <paramref name="typed"/>: a typewriter wrote it.
        /// </summary>
        public static void Track(TMP_Text t, bool typed = false)
        {
            if (t == null) return;
            if (Entries.TryGetValue(t, out var e))
            {
                e.Typed |= typed;
                return;
            }
            if (SkipReason(t) != null) return;
            Entries[t] = new Entry { Typed = typed };
        }

        /// <summary>Why a text is never moved (null: it may be, depending on its lines).</summary>
        internal static string SkipReason(TMP_Text t)
        {
            if (!(t is TextMeshProUGUI) || IsRuler(t)) return "not a UI text";
            if (t.horizontalAlignment != HorizontalAlignmentOptions.Left) return "not left-aligned";
            if (t.enableAutoSizing) return "auto size";
            // A layout group puts its own position back.
            var parent = t.transform.parent;
            if (parent != null && parent.GetComponent<LayoutGroup>() != null) return "layout group";
            // A box that grows and shrinks with its line places the line by itself.
            var fitter = t.GetComponent<ContentSizeFitter>();
            if (fitter != null && fitter.enabled && fitter.horizontalFit != ContentSizeFitter.FitMode.Unconstrained) return "fits its line";
            return null;
        }

        /// <summary>The hidden text used to measure lines (never shown; dev tools skip it).</summary>
        internal static bool IsRuler(Component c) => !ReferenceEquals(_ruler, null) && ReferenceEquals(c, _ruler);

        /// <summary>The shift a text has been given (dev use).</summary>
        internal static float AppliedShift(TMP_Text t) => Entries.TryGetValue(t, out var e) ? e.AppliedShift : 0f;

        public static void LateUpdate()
        {
            if (Entries.Count == 0) return;
            foreach (var kv in Entries)
            {
                var t = kv.Key;
                if (t != null && t.isActiveAndEnabled && !ReferenceEquals(t.text, kv.Value.LayoutText)) Changed.Add(kv);
            }
            if (Changed.Count == 0) return;
            // Looking up an English line runs the localization system's pending callbacks, which can track more texts
            // (or revert them all): Entries may change while the changed texts are laid out.
            try
            {
                foreach (var kv in Changed)
                {
                    if (kv.Key != null) Apply(kv.Key, kv.Value);
                }
            }
            finally
            {
                Changed.Clear();
            }
        }

        private static void Apply(TMP_Text t, Entry e)
        {
            if (!SubtitleLayout.ScreenReady(t.rectTransform)) return; // looked at again on the next frame
            e.LayoutText = t.text;
            float shift = 0f;
            if (TryGetLines(t, e.Typed, out string english, out string japanese))
                shift = ComputeShift(t, english, japanese, e.AppliedShift, null);
            if (!Entries.TryGetValue(t, out var current) || current != e) return; // reverted meanwhile
            if (Mathf.Abs(shift - e.AppliedShift) > 0.01f)
            {
                t.rectTransform.anchoredPosition += new Vector2(shift - e.AppliedShift, 0f);
                e.AppliedShift = shift;
            }
        }

        /// <summary>
        /// The English and the Japanese text this component shows in full. A typewriter's text holds only the part typed
        /// so far: the whole lines of a TypewriterEffect on the text itself are known; those of the game's
        /// LocalizedTypewriter, or of a typewriter elsewhere (<paramref name="typed"/>), are not, so it is left alone.
        /// </summary>
        private static bool TryGetLines(TMP_Text t, bool typed, out string english, out string japanese)
        {
            if (TextPatcher.TryGetTypewriterText(t, out english, out japanese)) return true;
            english = japanese = null;
            if (typed || TypewriterGuard.HasTypewriter(t)) return false;
            japanese = t.text;
            return FontManager.ContainsJapanese(japanese) && SubtitleLayout.TryGetEnglish(t, out english);
        }

        /// <summary>
        /// The horizontal shift (in the parent's space) that puts the centre of the Japanese line where the centre of the
        /// English line was, or 0 when the text stays where it is: either text is not a single line, a line does not fit
        /// its box, or the English line was centred neither on screen nor on a plate (see <see cref="OnPlate"/>).
        /// <paramref name="appliedShift"/> is the shift the text already has. <paramref name="trace"/> (dev use) receives
        /// the measurements and the decision.
        /// </summary>
        internal static float ComputeShift(TMP_Text t, string english, string japanese, float appliedShift, StringBuilder trace)
        {
            english = RichText.OneLine(english);
            japanese = RichText.OneLine(japanese);
            if (english == null || japanese == null) return Skip(trace, "not one line");
            // The English line would be measured with the Japanese font (LocaleFontSwitcher texts with the
            // UseJapaneseFontForDialogue option).
            if (FontManager.IsJapaneseFont(t.font)) return Skip(trace, "Japanese primary font");
            var rt = t.rectTransform;
            float sx = rt.localScale.x;
            if (Mathf.Abs(sx) < 1e-5f)
            {
                trace?.Append("scale 0");
                return appliedShift; // not laid out: keep what it has
            }

            // The English line as it was drawn: the size and letter-spacing from before the Japanese adjustments.
            TextPatcher.TryGetOriginalFontSize(t, out float englishSize);
            if (!TextPatcher.TryGetOriginalSpacing(t, out float englishSpacing)) englishSpacing = t.characterSpacing;
            float enW = Width(t, english, englishSize, englishSpacing);
            float jaW = Width(t, japanese, t.fontSize, t.characterSpacing);
            if (!(enW > 0f) || !(jaW > 0f)) return Skip(trace, "not measured");
            trace?.Append("en=").Append(F(enW)).Append(" ja=").Append(F(jaW)).Append(' ');

            Rect r = rt.rect;
            Vector4 margin = t.margin;
            float room = r.width - margin.x - margin.z;
            bool wraps = t.textWrappingMode != TextWrappingModes.NoWrap && t.textWrappingMode != TextWrappingModes.PreserveWhitespaceNoWrap;
            // A wrapping text would break a longer line; a non-wrapping one only runs on past its box when it overflows.
            if ((wraps || t.overflowMode != TextOverflowModes.Overflow) && (enW > room + 1f || jaW > room + 1f))
                return Skip(trace, "wider than its box");

            // Everything below is in the parent's space, as the text would be without our shift.
            float lineLeft = rt.localPosition.x - appliedShift + (r.xMin + margin.x) * sx;
            float englishCentre = lineLeft + enW * 0.5f * sx;
            if (!SubtitleLayout.TryScreenOffset(rt, englishCentre, out float offset, trace)) return 0f;
            trace?.Append("centre=").Append(F(offset)).Append(' ');
            if (Mathf.Abs(offset) <= SubtitleLayout.CentredTolerance) trace?.Append("centred");
            else if (!OnPlate(t, lineLeft, enW * sx, trace)) return Skip(trace, "not centred");
            return (enW - jaW) * 0.5f * sx;
        }

        /// <summary>
        /// True when the English line was centred on a plate: a visible image just behind the line (a sibling of the
        /// text, or its parent) that holds the line and is not much wider or taller than it, like the name plates of the
        /// save point tiles. Only one of those tiles is in the middle of the screen; without this its label alone would
        /// keep centred. <paramref name="lineLeft"/> and <paramref name="lineWidth"/>: the English line in the parent's
        /// space.
        /// </summary>
        private static bool OnPlate(TMP_Text t, float lineLeft, float lineWidth, StringBuilder trace)
        {
            var rt = t.rectTransform;
            if (!(rt.parent is RectTransform parent) || !(lineWidth > 0f)) return false;
            Rect r = rt.rect;
            float sy = rt.localScale.y;
            float y1 = rt.localPosition.y + r.yMin * sy, y2 = rt.localPosition.y + r.yMax * sy;
            var line = new Rect(lineLeft, Mathf.Min(y1, y2), lineWidth, Mathf.Abs(y2 - y1));
            float maxHeight = 4f * t.fontSize * Mathf.Abs(sy);
            // The parent's rect is in the parent's own space, which is the space of the line.
            if (IsPlate(parent, parent.rect, line, maxHeight)) return Plate(trace, parent);
            for (int i = 0; i < parent.childCount; i++)
            {
                if (!(parent.GetChild(i) is RectTransform s) || s == rt || !s.gameObject.activeSelf) continue;
                if (Quaternion.Angle(s.localRotation, Quaternion.identity) > 0.5f) continue;
                Rect sr = s.rect;
                Vector3 p = s.localPosition, k = s.localScale;
                float xa = p.x + sr.xMin * k.x, xb = p.x + sr.xMax * k.x, ya = p.y + sr.yMin * k.y, yb = p.y + sr.yMax * k.y;
                var inParent = Rect.MinMaxRect(Mathf.Min(xa, xb), Mathf.Min(ya, yb), Mathf.Max(xa, xb), Mathf.Max(ya, yb));
                if (IsPlate(s, inParent, line, maxHeight)) return Plate(trace, s);
            }
            return false;
        }

        private static bool IsPlate(RectTransform candidate, Rect plate, Rect line, float maxHeight)
        {
            // A visible image (not a text, not a transparent click area) that no layout component resizes.
            var g = candidate.GetComponent<Graphic>();
            if (g == null || !g.enabled || g is TMP_Text || g is Text || g is TMP_SubMeshUI || g.color.a < 0.1f) return false;
            if (candidate.GetComponent<ContentSizeFitter>() != null || candidate.GetComponent<LayoutGroup>() != null) return false;
            float slack = 0.05f * plate.width;
            return plate.width <= 3f * line.width && plate.height <= maxHeight
                && plate.xMin <= line.xMin + slack && line.xMax <= plate.xMax + slack
                && plate.yMin < line.yMax && line.yMin < plate.yMax
                && Mathf.Abs(plate.center.x - line.center.x) <= slack;
        }

        private static bool Plate(StringBuilder trace, Component plate)
        {
            trace?.Append("on its plate ").Append(plate.name);
            return true;
        }

        private static float Skip(StringBuilder trace, string why)
        {
            trace?.Append(why);
            return 0f;
        }

        private static string F(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);

        /// <summary>
        /// Width of a line drawn with the text's font and style at the given size and letter-spacing. Measured on a
        /// hidden text of our own: measuring with the shown text itself would overwrite its internal buffers.
        /// </summary>
        private static float Width(TMP_Text t, string line, float size, float spacing)
        {
            if (t.font == null) return -1f;
            var ruler = Ruler();
            ruler.font = t.font;
            ruler.fontStyle = t.fontStyle;
            ruler.fontWeight = t.fontWeight;
            ruler.fontSize = size;
            ruler.characterSpacing = spacing;
            ruler.wordSpacing = t.wordSpacing;
            ruler.richText = t.richText;
            ruler.spriteAsset = t.spriteAsset;
            return ruler.GetPreferredValues(line).x;
        }

        private static TextMeshProUGUI Ruler()
        {
            if (_ruler != null) return _ruler;
            var go = new GameObject("TTU JP - text ruler", typeof(RectTransform));
            go.hideFlags = HideFlags.HideAndDontSave;
            Object.DontDestroyOnLoad(go);
            _ruler = go.AddComponent<TextMeshProUGUI>();
            // Inactive: never drawn, never rebuilt by the canvas system; measuring works all the same.
            go.SetActive(false);
            return _ruler;
        }

        public static void Revert()
        {
            foreach (var kv in Entries)
            {
                if (kv.Key != null && kv.Value.AppliedShift != 0f)
                    kv.Key.rectTransform.anchoredPosition -= new Vector2(kv.Value.AppliedShift, 0f);
            }
            Entries.Clear();
        }

        public static void Prune()
        {
            var dead = new List<TMP_Text>();
            foreach (var k in Entries.Keys)
            {
                if (k == null) dead.Add(k);
            }
            foreach (var k in dead) Entries.Remove(k);
        }
    }
}
