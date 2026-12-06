using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Localization.Components;
using UnityEngine.Localization.Settings;
using UnityEngine.UI;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// Subtitles are left-aligned texts that the developer moved by hand until each English line looked centred
    /// on screen. A Japanese line has a different width, so it would sit off-centre (by up to ~15% of the screen).
    /// While Japanese is shown, such a line (together with its speaker label) is kept centred where the English
    /// line was. Texts that were placed off-centre on purpose (objectives, hints, menus) are left alone, and so are
    /// texts on world-space canvases (see <see cref="TryScreenOffset"/>).
    /// </summary>
    internal static class SubtitleLayout
    {
        // How far from the screen centre an English line may sit and still count as a centred subtitle,
        // in units of a 1920-wide canvas (measured: subtitles ≤ 54, intentionally placed texts ≥ 66).
        internal const float CentredTolerance = 60f;

        private sealed class Entry
        {
            public string LayoutText;
            public float AppliedShift;
        }

        private static readonly Dictionary<Text, Entry> Entries = new Dictionary<Text, Entry>();
        private static readonly List<KeyValuePair<Text, Entry>> Changed = new List<KeyValuePair<Text, Entry>>();
        private static UnityEngine.Localization.Locale _english;

        /// <summary>Called whenever a legacy text gets Japanese text while Japanese is selected.</summary>
        public static void Track(Text t)
        {
            if (t == null || Entries.ContainsKey(t)) return;
            if (t.horizontalOverflow != HorizontalWrapMode.Overflow || t.resizeTextForBestFit) return;
            if (LegacyText.HorizontalAnchor(t.alignment) != 0f) return;
            if (t.transform.parent != null && t.transform.parent.GetComponent<Text>() != null) return; // speaker label
            Entries[t] = new Entry();
        }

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

        private static void Apply(Text t, Entry e)
        {
            if (!ScreenReady(t.rectTransform)) return; // looked at again on the next frame
            e.LayoutText = t.text;
            float shift = 0f;
            if (!string.IsNullOrEmpty(t.text) && FontManager.ContainsJapanese(t.text) && TryGetEnglish(t, out string english))
                shift = ComputeShift(t, english, e.AppliedShift);
            if (!Entries.TryGetValue(t, out var current) || current != e) return; // reverted meanwhile
            if (Mathf.Abs(shift - e.AppliedShift) > 0.01f)
            {
                t.rectTransform.anchoredPosition += new Vector2(shift - e.AppliedShift, 0f);
                e.AppliedShift = shift;
            }
        }

        private static float ComputeShift(Text t, string english, float appliedShift)
        {
            var rt = t.rectTransform;
            Rect r = rt.rect;
            float sx = rt.localScale.x;
            if (Mathf.Abs(sx) < 1e-5f) return appliedShift;

            // Everything below is in the parent's space, as the text would be without our shift.
            float origin = rt.localPosition.x - appliedShift;
            float lineLeft = origin + r.xMin * sx;
            float enRight = lineLeft + LegacyText.Width(t, english, FontManager.OriginalLegacyFont(t) ?? t.font) * sx;
            float jaRight = lineLeft + LegacyText.Width(t, t.text, t.font) * sx;
            float enLeft = lineLeft, jaLeft = lineLeft;

            var label = SpeakerLabels.LabelOf(t);
            if (label != null && label.gameObject.activeSelf && SpeakerLabels.TryGetEnglishLeft(label, out float labelEnLeft))
            {
                enLeft = Mathf.Min(enLeft, origin + labelEnLeft * sx);
                // The Japanese label ends where the line starts (see SpeakerLabels).
                jaLeft = lineLeft - LegacyText.Width(label, label.text, label.font) * label.rectTransform.localScale.x * sx;
            }

            float enCentre = (enLeft + enRight) * 0.5f;
            if (!IsScreenCentred(rt, enCentre)) return 0f;
            return enCentre - (jaLeft + jaRight) * 0.5f;
        }

        private static bool IsScreenCentred(RectTransform rt, float xInParent) =>
            TryScreenOffset(rt, xInParent, out float offset) && Mathf.Abs(offset) <= CentredTolerance;

        /// <summary>
        /// How far a point (x in the space of <paramref name="rt"/>'s parent) is from the centre of the screen, in units
        /// of a 1920-wide canvas. False when that cannot be told: the text is on no canvas; on a world-space canvas (a
        /// panel in the scene, or one carried in front of the camera like the dialogue boxes, whose lines line up with
        /// each other, not with the screen); or set in front of its camera canvas while that canvas cannot be projected
        /// (see <see cref="ScreenReady"/>). <paramref name="trace"/> (dev use) receives the reason.
        /// </summary>
        internal static bool TryScreenOffset(RectTransform rt, float xInParent, out float offset, StringBuilder trace = null)
        {
            offset = 0f;
            var root = RootCanvas(rt);
            if (root == null) return Fail(trace, "no canvas");
            if (root.renderMode == RenderMode.WorldSpace) return Fail(trace, "world-space canvas");
            var canvas = (RectTransform)root.transform;
            Rect c = canvas.rect;
            var cam = CameraOf(root);
            if (cam != null && !InCanvasPlane(rt, canvas))
            {
                // A camera canvas is drawn in perspective: a text set in front of its plane (the start screen's menus)
                // shows elsewhere than its x on the canvas says, so the point is projected through the camera.
                if (!Projectable(root, cam) || rt.parent == null) return Fail(trace, "camera canvas not ready");
                Vector3 screen = cam.WorldToScreenPoint(rt.parent.TransformPoint(new Vector3(xInParent, rt.localPosition.y, rt.localPosition.z)));
                Rect view = cam.pixelRect;
                if (screen.z <= 0f || view.width < 1f) return Fail(trace, "behind the camera");
                float width = c.width > 1f ? c.width : 1920f;
                offset = (screen.x - view.center.x) / view.width * width / UnitScale(root, c);
                trace?.Append("projected ");
                return true;
            }
            float x = xInParent;
            // Inactive canvases are left at scale 0, so walk up the hierarchy instead of using matrices.
            for (var cur = rt.parent; cur != null && cur != canvas; cur = cur.parent)
                x = x * cur.localScale.x + cur.localPosition.x;
            offset = (x - c.center.x) / UnitScale(root, c);
            return true;
        }

        /// <summary>
        /// False while a text cannot be placed yet and is to be looked at again on a later frame: it is set in front of a
        /// camera canvas (see <see cref="TryScreenOffset"/>) whose camera is off, or that has not been laid out since it
        /// was turned on.
        /// </summary>
        internal static bool ScreenReady(RectTransform rt)
        {
            var root = RootCanvas(rt);
            var cam = root != null ? CameraOf(root) : null;
            return cam == null || InCanvasPlane(rt, root.transform) || Projectable(root, cam);
        }

        private static bool Fail(StringBuilder trace, string why)
        {
            trace?.Append(why);
            return false;
        }

        private static Canvas RootCanvas(Component c)
        {
            var canvases = c.GetComponentsInParent<Canvas>(true);
            return canvases.Length == 0 ? null : canvases[canvases.Length - 1];
        }

        // The camera that draws a camera canvas (one without a camera is drawn as an overlay). Null for other canvases.
        private static Camera CameraOf(Canvas root) => root.renderMode == RenderMode.ScreenSpaceCamera ? root.worldCamera : null;

        private static bool Projectable(Canvas root, Camera cam) =>
            cam.isActiveAndEnabled && Mathf.Abs(root.transform.lossyScale.x) > 1e-9f;

        /// <summary>
        /// True when neither the text nor a parent up to the canvas is set out of the canvas's plane or turned: its x on
        /// the canvas is then where it shows on screen, as on an overlay. (A camera canvas's plane is about 900 of its
        /// units away from the camera: 10 units in front of it are 1%.)
        /// </summary>
        private static bool InCanvasPlane(Transform t, Transform canvas)
        {
            float z = 0f;
            for (var cur = t; cur != null && cur != canvas; cur = cur.parent)
            {
                if (Quaternion.Angle(cur.localRotation, Quaternion.identity) > 0.5f) return false;
                z = z * cur.localScale.z + cur.localPosition.z;
            }
            return Mathf.Abs(z) < 10f;
        }

        /// <summary>
        /// Size of the canvas's units compared with those of a 1920-wide canvas. A screen canvas that scales with the
        /// screen keeps the units of its reference resolution on every screen (only its width follows the aspect
        /// ratio, while centred texts keep their offsets); other canvases are compared by their width.
        /// </summary>
        private static float UnitScale(Canvas canvas, Rect rect)
        {
            var scaler = canvas.GetComponent<CanvasScaler>();
            if (canvas.renderMode != RenderMode.WorldSpace && scaler != null && scaler.enabled &&
                scaler.uiScaleMode == CanvasScaler.ScaleMode.ScaleWithScreenSize && scaler.referenceResolution.x > 1f)
                return scaler.referenceResolution.x / 1920f;
            return rect.width > 1f ? rect.width / 1920f : 1f;
        }

        /// <summary>
        /// The English text a component showed or would show: what TextPatcher replaced, or the English entry of its
        /// LocalizeStringEvent.
        /// </summary>
        internal static bool TryGetEnglish(Component t, out string english)
        {
            if (TextPatcher.TryGetOriginal(t, out english) && !string.IsNullOrEmpty(english)) return true;
            english = null;
            var lse = t.GetComponent<LocalizeStringEvent>();
            if (lse == null || !lse.enabled || lse.StringReference == null || lse.StringReference.IsEmpty) return false;
            try
            {
                if (_english == null)
                {
                    foreach (var l in LocalizationSettings.AvailableLocales.Locales)
                        if (l != null && l.Identifier.Code == "en") { _english = l; break; }
                }
                if (_english == null) return false;
                var s = lse.StringReference;
                english = LocalizationSettings.StringDatabase.GetLocalizedString(s.TableReference, s.TableEntryReference, _english);
            }
            catch (System.Exception)
            {
                english = null;
            }
            return !string.IsNullOrEmpty(english);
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
            var dead = new List<Text>();
            foreach (var k in Entries.Keys)
            {
                if (k == null) dead.Add(k);
            }
            foreach (var k in dead) Entries.Remove(k);
        }
    }

    /// <summary>Measuring helpers for legacy uGUI texts.</summary>
    internal static class LegacyText
    {
        private static readonly TextGenerator Generator = new TextGenerator();

        public static float HorizontalAnchor(TextAnchor a)
        {
            switch (a)
            {
                case TextAnchor.UpperCenter:
                case TextAnchor.MiddleCenter:
                case TextAnchor.LowerCenter:
                    return 0.5f;
                case TextAnchor.UpperRight:
                case TextAnchor.MiddleRight:
                case TextAnchor.LowerRight:
                    return 1f;
                default:
                    return 0f;
            }
        }

        /// <summary>Width of the widest line of <paramref name="s"/> drawn by <paramref name="t"/> with the given font.</summary>
        public static float Width(Text t, string s, Font font)
        {
            if (string.IsNullOrEmpty(s)) return 0f;
            var settings = t.GetGenerationSettings(Vector2.zero);
            if (font != null) settings.font = font;
            float max = 0f;
            foreach (string line in s.Split('\n'))
            {
                float w = Generator.GetPreferredWidth(line, settings) / t.pixelsPerUnit;
                if (w > max) max = w;
            }
            return max;
        }

        public static string FirstLine(string s)
        {
            int nl = s.IndexOf('\n');
            return nl >= 0 ? s.Substring(0, nl) : s;
        }
    }
}
