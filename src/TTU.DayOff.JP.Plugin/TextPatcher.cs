using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// Translates text that the game does not route through Unity Localization (labels typed directly into
    /// scenes, the non-localized TypewriterEffect, ...). Strings are matched by hash, never by stored English.
    /// Everything is reverted when the player switches back to another language.
    /// </summary>
    internal static class TextPatcher
    {
        private static readonly Dictionary<Component, string> Originals = new Dictionary<Component, string>();
        private static readonly Dictionary<MonoBehaviour, string[]> TypewriterOriginals = new Dictionary<MonoBehaviour, string[]>();
        private static readonly Dictionary<TMP_Text, float> SpacingOriginals = new Dictionary<TMP_Text, float>();
        private static readonly Dictionary<TMP_Text, Vector2> LineSpacingOriginals = new Dictionary<TMP_Text, Vector2>();
        private static readonly Dictionary<TMP_Text, Vector2> FontSizeOriginals = new Dictionary<TMP_Text, Vector2>(); // x: before, y: applied
        private static Type _typewriterType;
        private static FieldInfo _typewriterParagraphs;
        private static FieldInfo _typewriterText;
        private static FieldInfo _adjusterText;
        private static FieldInfo _adjusterFontSize;
        private static FieldInfo _adjusterParagraphSpacing;
        private static bool _applying;

        public static void Patch(Harmony harmony)
        {
            var self = typeof(TextPatcher);
            harmony.Patch(AccessTools.PropertySetter(typeof(TMP_Text), nameof(TMP_Text.text)),
                prefix: new HarmonyMethod(self, nameof(SetTextPrefix)),
                postfix: new HarmonyMethod(self, nameof(TmpSetTextPostfix)));
            harmony.Patch(AccessTools.PropertySetter(typeof(Text), nameof(Text.text)),
                prefix: new HarmonyMethod(self, nameof(SetTextPrefix)),
                postfix: new HarmonyMethod(self, nameof(LegacySetTextPostfix)));

            foreach (var t in new[] { typeof(TextMeshProUGUI), typeof(TextMeshPro), typeof(Text) })
            {
                var onEnable = AccessTools.DeclaredMethod(t, "OnEnable");
                if (onEnable != null)
                    harmony.Patch(onEnable, postfix: new HarmonyMethod(self, nameof(OnEnablePostfix)));
            }

            var typewriter = AccessTools.TypeByName("TypewriterEffect");
            if (typewriter != null)
            {
                _typewriterType = typewriter;
                _typewriterParagraphs = AccessTools.Field(typewriter, "fullTextParagraphs");
                _typewriterText = AccessTools.Field(typewriter, "textComponent");
                var start = AccessTools.Method(typewriter, "Start");
                if (start != null && _typewriterParagraphs != null)
                    harmony.Patch(start, prefix: new HarmonyMethod(self, nameof(TypewriterStartPrefix)));
            }

            var adjuster = AccessTools.TypeByName("LocalizedTextAdjuster");
            if (adjuster != null)
            {
                _adjusterText = AccessTools.Field(adjuster, "textComponent");
                var apply = AccessTools.DeclaredMethod(adjuster, "ApplySettings");
                if (apply != null && _adjusterText != null)
                    harmony.Patch(apply, postfix: new HarmonyMethod(self, nameof(TextAdjusterPostfix)));

                _adjusterFontSize = AccessTools.Field(adjuster, "originalFontSize");
                _adjusterParagraphSpacing = AccessTools.Field(adjuster, "originalParagraphSpacing");
                var adjusterStart = AccessTools.DeclaredMethod(adjuster, "Start");
                if (adjusterStart != null && _adjusterText != null &&
                    _adjusterFontSize?.FieldType == typeof(float) && _adjusterParagraphSpacing?.FieldType == typeof(float))
                    harmony.Patch(adjusterStart, postfix: new HarmonyMethod(self, nameof(TextAdjusterStartPostfix)));
            }
        }

        // TMP_Text.text / Text.text setters: catches strings assigned at runtime.
        private static void SetTextPrefix(Component __instance, ref string value)
        {
            if (_applying || !LocaleState.IsJapanese) return;
            // A typewriter rebuilds its line one character at a time (text += c). Part of a line is not a text of its
            // own: matched against the translations it could become a short word, and the next character would be
            // added to that word.
            if (value != null && !TypewriterGuard.IsTypewriterWrite(__instance) && Plugin.Tr.TryTranslateText(value, out string ja))
            {
                Originals[__instance] = value;
                value = ja;
            }
            else if (Originals.Count > 0 && (value == null || !FontManager.ContainsJapanese(value)))
            {
                // The game now shows a text of its own: switching back must not put the old English over it.
                Originals.Remove(__instance);
            }
        }

        private static void LegacySetTextPostfix(Text __instance)
        {
            if (!LocaleState.IsJapanese) return;
            FontManager.FixLegacyText(__instance);
            SubtitleLayout.Track(__instance);
        }

        // Also runs for text that Unity Localization (LocalizeStringEvent) and the typewriters assign.
        // A typewriter's own step is decided by the whole line it types, not by the part typed so far: a Japanese line
        // that starts with "…" or a digit would otherwise be typed with the English spacing and size until its first
        // kana, and then shrink in the middle of the line. A line left in English keeps the English layout.
        private static void TmpSetTextPostfix(TMP_Text __instance)
        {
            if (!LocaleState.IsJapanese) return;
            bool japaneseLine = TypewriterGuard.IsJapaneseTypewriterWrite(__instance);
            AdjustSpacing(__instance, japaneseLine);
            if (japaneseLine || FontManager.ContainsJapanese(__instance.text))
                TmpLayout.Track(__instance, TypewriterGuard.IsTypewriterWrite(__instance));
        }

        public static void AdjustSpacing(TMP_Text t) => AdjustSpacing(t, false);

        /// <summary>
        /// Many texts use wide letter-spacing as a style for English. Applied to Japanese it spreads every
        /// character apart and pushes lines out of their boxes, so it is reduced while Japanese is shown.
        /// Some speech bubbles also pull their lines together with negative line/paragraph spacing so that seven
        /// lines of lowercase English fit; full-height Japanese characters would overlap, so that is relaxed.
        /// Applied when the text shows Japanese, or always with japaneseLine (a typewriter typing a Japanese line:
        /// the line is Japanese even before its first Japanese character has been typed).
        /// </summary>
        public static void AdjustSpacing(TMP_Text t, bool japaneseLine)
        {
            if (t == null) return;
            string s = t.text;
            if (!japaneseLine && (string.IsNullOrEmpty(s) || !FontManager.ContainsJapanese(s))) return;

            float spacing = t.characterSpacing;
            if (spacing > 0f && !SpacingOriginals.ContainsKey(t))
            {
                SpacingOriginals[t] = spacing;
                t.characterSpacing = spacing * Mathf.Clamp01(Plugin.CfgCharacterSpacingScale.Value);
            }

            // Checked on every update: the game's LocalizedTextAdjuster puts its own value back on language changes.
            if (RelaxLineSpacing(t.lineSpacing, t.paragraphSpacing, out float line, out float paragraph))
            {
                if (!LineSpacingOriginals.ContainsKey(t)) LineSpacingOriginals[t] = new Vector2(t.lineSpacing, t.paragraphSpacing);
                t.lineSpacing = line;
                t.paragraphSpacing = paragraph;
            }
            if (LineSpacingOriginals.TryGetValue(t, out var original)) FitFontSize(t, original);
        }

        /// <summary>
        /// Relaxed line spacing makes a block of Japanese lines taller than the English block it replaces, and the
        /// game puts reply options right under those speech bubbles. The font is made smaller by the amount that keeps
        /// a three-line block as tall as it was in English (the game's own LocalizedTextAdjuster does the same for
        /// Greek and Russian). The size depends only on the text's settings, never on its content, so it does not
        /// change while a typewriter adds characters.
        /// </summary>
        private static void FitFontSize(TMP_Text t, Vector2 originalSpacing)
        {
            if (t.enableAutoSizing) return;
            float size = t.fontSize;
            // Already applied? (LocalizedTextAdjuster resets the size on language changes; then it is applied again.)
            if (FontSizeOriginals.TryGetValue(t, out var state) && Mathf.Abs(size - state.y) < 0.001f) return;
            float scale = BlockHeightScale(t.font, originalSpacing.x, originalSpacing.y, t.lineSpacing, t.paragraphSpacing);
            if (scale > 0.995f) return;
            FontSizeOriginals[t] = new Vector2(size, size * scale);
            t.fontSize = size * scale;
        }

        /// <summary>Smallest font scale used to make relaxed Japanese lines fit the height of the English text.</summary>
        public const float MinJapaneseFontScale = 0.75f;

        /// <summary>
        /// Font scale that makes a three-line block with the relaxed spacing as tall as with the original spacing.
        /// Uses only the font's line metrics (measuring with TMP would overwrite the text's internal buffers).
        /// </summary>
        public static float BlockHeightScale(TMP_FontAsset font, float line, float paragraph, float newLine, float newParagraph)
        {
            float advance = 1.1f; // natural line advance in em
            if (font != null)
            {
                var face = font.faceInfo;
                if (face.pointSize > 0f)
                {
                    float a = face.lineHeight * (face.scale > 0f ? face.scale : 1f) / face.pointSize;
                    if (a >= 0.8f && a <= 2f) advance = a;
                }
            }
            // The first line is about 1 em tall; each further line adds the advance plus the spacing (1/100 em).
            float english = 1f + 2f * Mathf.Max(0.1f, advance + (line + paragraph) / 100f);
            float japanese = 1f + 2f * Mathf.Max(0.1f, advance + (newLine + newParagraph) / 100f);
            return Mathf.Clamp(english / japanese, MinJapaneseFontScale, 1f);
        }

        /// <summary>The font size a text had before it was scaled for Japanese (dev/measurement use).</summary>
        public static bool TryGetOriginalFontSize(TMP_Text t, out float size)
        {
            if (FontSizeOriginals.TryGetValue(t, out var v) && Mathf.Abs(t.fontSize - v.y) < 0.001f) { size = v.x; return true; }
            size = t.fontSize;
            return false;
        }

        /// <summary>The tightest spacing between Japanese lines (TMP units: 1/100 em), about a 10% gap.</summary>
        public const float MinJapaneseLineSpacing = -14f;

        public static bool RelaxLineSpacing(float line, float paragraph, out float newLine, out float newParagraph)
        {
            newLine = Mathf.Max(line, MinJapaneseLineSpacing);
            newParagraph = paragraph;
            if (paragraph < 0f && newLine + paragraph < MinJapaneseLineSpacing) newParagraph = MinJapaneseLineSpacing - newLine;
            return newLine != line || newParagraph != paragraph;
        }

        /// <summary>The line/paragraph spacing a text had before it was relaxed for Japanese (dev/measurement use).</summary>
        public static bool TryGetOriginalLineSpacing(TMP_Text t, out float line, out float paragraph)
        {
            if (LineSpacingOriginals.TryGetValue(t, out var v)) { line = v.x; paragraph = v.y; return true; }
            line = t.lineSpacing;
            paragraph = t.paragraphSpacing;
            return false;
        }

        // LocalizedTextAdjuster.ApplySettings (game script): resets font size and paragraph spacing per language.
        private static void TextAdjusterPostfix(MonoBehaviour __instance)
        {
            if (!LocaleState.IsJapanese || _adjusterText == null) return;
            if (_adjusterText.GetValue(__instance) is TMP_Text t) AdjustSpacing(t);
        }

        // LocalizedTextAdjuster.Start (game script) remembers the text's font size and paragraph spacing and writes them
        // back on every language change. A text shown in Japanese before Start already has the Japanese values: give
        // the adjuster the English ones, or switching to another language would keep the Japanese size and spacing.
        private static void TextAdjusterStartPostfix(MonoBehaviour __instance)
        {
            if (!(_adjusterText.GetValue(__instance) is TMP_Text t)) return;
            if (FontSizeOriginals.TryGetValue(t, out var size) && Mathf.Abs(t.fontSize - size.y) < 0.001f)
                _adjusterFontSize.SetValue(__instance, size.x);
            if (LineSpacingOriginals.TryGetValue(t, out var spacing))
            {
                RelaxLineSpacing(spacing.x, spacing.y, out _, out float paragraph);
                if (t.paragraphSpacing == paragraph) _adjusterParagraphSpacing.SetValue(__instance, spacing.y);
            }
        }

        /// <summary>The letter-spacing a text had before it was reduced for Japanese (dev/measurement use).</summary>
        public static bool TryGetOriginalSpacing(TMP_Text t, out float spacing) => SpacingOriginals.TryGetValue(t, out spacing);

        private static void OnEnablePostfix(Component __instance)
        {
            if (LocaleState.IsJapanese) TryApply(__instance);
        }

        // TypewriterEffect (not localized by the game) types fullTextParagraphs one character at a time, once, from Start.
        // Not supported: a language change while one is typing (or in its last wait). The game copies the paragraphs
        // before it types and TypewriterGuard puts back the last typed state, so that text stays in the language it
        // started in until the scene is loaded again. The game's language buttons are only on screens without such
        // typewriters.
        private static void TypewriterStartPrefix(MonoBehaviour __instance)
        {
            if (LocaleState.IsJapanese) TranslateTypewriter(__instance);
        }

        private static void TranslateTypewriter(MonoBehaviour typewriter)
        {
            if (!(_typewriterParagraphs.GetValue(typewriter) is string[] paragraphs)) return;
            string[] translated = null;
            for (int i = 0; i < paragraphs.Length; i++)
            {
                if (Plugin.Tr.TryTranslateText(paragraphs[i], out string ja))
                {
                    if (translated == null) translated = (string[])paragraphs.Clone();
                    translated[i] = ja;
                }
                else if (Plugin.CfgLogUntranslated.Value && TextKey.HasAsciiLetter(paragraphs[i]) && !FontManager.ContainsJapanese(paragraphs[i]))
                {
                    Untranslated.Report("TypewriterEffect " + typewriter.name, paragraphs[i]);
                }
            }
            if (translated == null) return;
            if (!TypewriterOriginals.ContainsKey(typewriter)) TypewriterOriginals[typewriter] = paragraphs;
            _typewriterParagraphs.SetValue(typewriter, translated);

            // Typed out before the switch to Japanese: Start does not run again, so swap the finished text.
            if (_typewriterText?.GetValue(typewriter) is TMP_Text tmp && tmp.text == Typed(paragraphs))
            {
                Originals[tmp] = tmp.text;
                SetText(tmp, Typed(translated));
            }
        }

        /// <summary>
        /// Whether a typewriter types a Japanese line (asked only while Japanese is selected, or together with that).
        /// TypewriterEffect types its own lines: translated in Start, or left in English where there is no
        /// translation. LocalizedTypewriter types strings from the string tables of the selected language.
        /// </summary>
        public static bool TypewriterLineIsJapanese(MonoBehaviour typewriter)
        {
            if (_typewriterType == null || _typewriterParagraphs == null || !_typewriterType.IsInstanceOfType(typewriter))
                return true;
            if (_typewriterParagraphs.GetValue(typewriter) is string[] paragraphs)
            {
                foreach (string p in paragraphs)
                {
                    if (p != null && FontManager.ContainsJapanese(p)) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Everything an enabled TypewriterEffect on this text types, in English and as translated: the whole lines,
        /// however much of them has been typed so far. False when there is no such typewriter, or it types no
        /// translation.
        /// </summary>
        public static bool TryGetTypewriterText(TMP_Text t, out string english, out string japanese)
        {
            english = japanese = null;
            if (t == null || _typewriterType == null || _typewriterParagraphs == null) return false;
            if (!(t.GetComponent(_typewriterType) is MonoBehaviour typewriter) || !typewriter.enabled) return false;
            if (_typewriterText?.GetValue(typewriter) is TMP_Text target && target != t) return false; // types another text
            if (!TypewriterOriginals.TryGetValue(typewriter, out var paragraphs) ||
                !(_typewriterParagraphs.GetValue(typewriter) is string[] translated)) return false;
            english = Typed(paragraphs);
            japanese = Typed(translated);
            return true;
        }

        /// <summary>What TypewriterEffect leaves in its text once it has typed every paragraph.</summary>
        private static string Typed(string[] paragraphs)
        {
            var sb = new System.Text.StringBuilder();
            foreach (string p in paragraphs) sb.Append(p).Append('\n');
            return sb.ToString();
        }

        public static void TryApply(Component c)
        {
            if (c == null) return;
            string current = GetText(c);
            if (string.IsNullOrEmpty(current)) return;
            if (Plugin.Tr.TryTranslateText(current, out string ja))
            {
                if (ja == current) return;
                Originals[c] = current;
                SetText(c, ja);
                if (c is Text label && SpeakerLabels.IsSpeakerLabel(current)) SpeakerLabels.Register(label);
            }
            else if (Plugin.CfgLogUntranslated.Value && TextKey.HasAsciiLetter(current) && !FontManager.ContainsJapanese(current))
            {
                Untranslated.Report(DescribePath(c.transform), current);
            }
            if (c is Text legacy)
            {
                FontManager.FixLegacyText(legacy);
                if (FontManager.ContainsJapanese(legacy.text)) SubtitleLayout.Track(legacy);
            }
            else if (c is TMP_Text tmp)
            {
                AdjustSpacing(tmp);
                if (FontManager.ContainsJapanese(tmp.text)) TmpLayout.Track(tmp);
            }
        }

        /// <summary>Translate every text component that belongs to a loaded scene (active or not).</summary>
        public static void ApplyAll()
        {
            foreach (var t in Resources.FindObjectsOfTypeAll<TMP_Text>())
                if (t != null && t.gameObject.scene.IsValid()) TryApply(t);
            foreach (var t in Resources.FindObjectsOfTypeAll<Text>())
                if (t != null && t.gameObject.scene.IsValid()) TryApply(t);
            if (_typewriterType != null && _typewriterParagraphs != null)
            {
                foreach (var o in Resources.FindObjectsOfTypeAll(_typewriterType))
                    if (o is MonoBehaviour mb && mb != null && mb.gameObject.scene.IsValid()) TranslateTypewriter(mb);
            }
        }

        public static void RevertAll()
        {
            foreach (var kv in TypewriterOriginals)
            {
                if (kv.Key == null) continue;
                // Typed out in Japanese: put the English text back (unless it is in Originals, restored below).
                if (_typewriterParagraphs.GetValue(kv.Key) is string[] current && _typewriterText?.GetValue(kv.Key) is TMP_Text tmp &&
                    !Originals.ContainsKey(tmp) && tmp.text == Typed(current))
                {
                    SetText(tmp, Typed(kv.Value));
                }
                _typewriterParagraphs.SetValue(kv.Key, kv.Value);
            }
            TypewriterOriginals.Clear();
            foreach (var kv in Originals)
            {
                if (kv.Key != null) SetText(kv.Key, kv.Value);
            }
            Originals.Clear();
            foreach (var kv in SpacingOriginals)
            {
                if (kv.Key != null) kv.Key.characterSpacing = kv.Value;
            }
            SpacingOriginals.Clear();
            // Only values that are still ours are put back: on a switch to Greek or Russian the game's
            // LocalizedTextAdjuster may already have set its own size and spacing.
            foreach (var kv in LineSpacingOriginals)
            {
                if (kv.Key == null) continue;
                RelaxLineSpacing(kv.Value.x, kv.Value.y, out float line, out float paragraph);
                if (kv.Key.lineSpacing != line || kv.Key.paragraphSpacing != paragraph) continue;
                kv.Key.lineSpacing = kv.Value.x;
                kv.Key.paragraphSpacing = kv.Value.y;
            }
            LineSpacingOriginals.Clear();
            foreach (var kv in FontSizeOriginals)
            {
                if (kv.Key != null && Mathf.Abs(kv.Key.fontSize - kv.Value.y) < 0.001f) kv.Key.fontSize = kv.Value.x;
            }
            FontSizeOriginals.Clear();
            SpeakerLabels.Revert();
            SubtitleLayout.Revert();
            TmpLayout.Revert();
            FontManager.RestoreLegacyFonts();
        }

        /// <summary>Drops bookkeeping for destroyed objects (called on scene load).</summary>
        public static void Prune()
        {
            var dead = new List<Component>();
            foreach (var k in Originals.Keys) if (k == null) dead.Add(k);
            foreach (var k in dead) Originals.Remove(k);
            var deadTw = new List<MonoBehaviour>();
            foreach (var k in TypewriterOriginals.Keys) if (k == null) deadTw.Add(k);
            foreach (var k in deadTw) TypewriterOriginals.Remove(k);
            var deadSp = new List<TMP_Text>();
            foreach (var k in SpacingOriginals.Keys) if (k == null) deadSp.Add(k);
            foreach (var k in deadSp) SpacingOriginals.Remove(k);
            var deadLs = new List<TMP_Text>();
            foreach (var k in LineSpacingOriginals.Keys) if (k == null) deadLs.Add(k);
            foreach (var k in deadLs) LineSpacingOriginals.Remove(k);
            var deadFs = new List<TMP_Text>();
            foreach (var k in FontSizeOriginals.Keys) if (k == null) deadFs.Add(k);
            foreach (var k in deadFs) FontSizeOriginals.Remove(k);
            SpeakerLabels.Prune();
            SubtitleLayout.Prune();
            TmpLayout.Prune();
        }

        private static string GetText(Component c)
        {
            if (c is TMP_Text tmp) return tmp.text;
            if (c is Text legacy) return legacy.text;
            return null;
        }

        private static void SetText(Component c, string value)
        {
            _applying = true;
            try
            {
                if (c is TMP_Text tmp) tmp.text = value;
                else if (c is Text legacy) legacy.text = value;
            }
            finally
            {
                _applying = false;
            }
        }

        /// <summary>English paragraphs of a TypewriterEffect that has been translated (dev/measurement use).</summary>
        public static string[] TypewriterEnglish(MonoBehaviour typewriter) =>
            TypewriterOriginals.TryGetValue(typewriter, out var paragraphs) ? paragraphs : null;

        /// <summary>English text a component showed before it was translated (dev/measurement use).</summary>
        public static bool TryGetOriginal(Component c, out string english) => Originals.TryGetValue(c, out english);

        public static string DescribePath(Transform t)
        {
            if (t == null) return "?";
            var parts = new List<string>();
            for (var cur = t; cur != null && parts.Count < 12; cur = cur.parent) parts.Add(cur.name);
            parts.Reverse();
            return t.gameObject.scene.name + ":" + string.Join("/", parts.ToArray());
        }
    }
}
