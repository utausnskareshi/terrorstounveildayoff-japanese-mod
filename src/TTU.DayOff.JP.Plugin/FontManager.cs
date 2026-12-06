using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.UI;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// Japanese glyph support.
    ///  - TextMeshPro: a dynamic SDF font asset is generated at runtime from the bundled Noto Sans JP (OFL)
    ///    (a Windows Japanese font if that fails) and registered as a global fallback while Japanese is selected,
    ///    so every TMP text can render Japanese.
    ///    Texts driven by the game's LocaleFontSwitcher switch to it as their primary font while Japanese is selected.
    ///  - Legacy uGUI Text: switched to a Japanese OS font while it displays Japanese.
    /// </summary>
    internal static class FontManager
    {
        private static TMP_FontAsset _jpFont;
        private static bool _failed;
        private static Font _legacyFont;
        private static bool _legacyFailed;
        private static FieldInfo _switcherText;
        private static readonly Dictionary<Text, Font> LegacyOriginalFonts = new Dictionary<Text, Font>();

        public static TMP_FontAsset JapaneseFont
        {
            get
            {
                EnsureCreated();
                return _jpFont;
            }
        }

        public static void Patch(Harmony harmony)
        {
            var switcher = AccessTools.TypeByName("LocaleFontSwitcher");
            if (switcher == null) return;
            _switcherText = AccessTools.Field(switcher, "text");
            var apply = AccessTools.Method(switcher, "ApplyFont", new[] { typeof(Locale) });
            if (apply != null)
                harmony.Patch(apply, postfix: new HarmonyMethod(typeof(FontManager), nameof(ApplyFontPostfix)));
        }

        // LocaleFontSwitcher.ApplyFont(Locale): vanilla only has fonts for "el" and "ru".
        private static void ApplyFontPostfix(MonoBehaviour __instance, Locale locale)
        {
            if (locale == null || locale.Identifier.Code != LocaleState.JapaneseCode) return;
            if (!Plugin.CfgPrimaryFontForSwitcherTexts.Value) return;
            var font = JapaneseFont;
            if (font == null || _switcherText == null) return;
            if (_switcherText.GetValue(__instance) is TMP_Text text && text != null && text.font != font)
                text.font = font;
        }

        /// <summary>Creates the Japanese TMP font once and makes it a global fallback (again, after a switch away).</summary>
        public static void EnsureCreated()
        {
            if (_jpFont == null && !_failed) Create();
            if (_jpFont == null) return;
            var global = TMP_Settings.fallbackFontAssets;
            if (global != null && !global.Contains(_jpFont)) global.Add(_jpFont);
        }

        /// <summary>
        /// Takes the Japanese font out of the global fallback list, so that English text gets the game's own fallback
        /// font again for characters like … and ’. Called when a scene loads while another language is selected: by then
        /// no Japanese text is left on screen (texts switch to English asynchronously right after a language change).
        /// </summary>
        public static void RemoveGlobalFallback()
        {
            if (_jpFont == null) return;
            var global = TMP_Settings.fallbackFontAssets;
            if (global != null && global.Remove(_jpFont)) Plugin.Log.LogInfo("Japanese TMP font removed from the fallback fonts.");
        }

        private static void Create()
        {
            // Without a font every Japanese character of TMP text would be a box: whatever goes wrong with the bundled
            // font, a Japanese Windows font is tried next.
            _jpFont = CreateFromBundledFile() ?? CreateFromWindowsFont();
            if (_jpFont == null)
            {
                _failed = true;
                Plugin.Log.LogError("No Japanese font is available; Japanese text cannot be displayed.");
                return;
            }

            // The font is usable from here on: a failure in the steps below only costs metrics or pre-rendered glyphs.
            try
            {
                _jpFont.name = "TTU JP - Japanese SDF";
                _jpFont.isMultiAtlasTexturesEnabled = true;
                Protect(_jpFont);
                Protect(_jpFont.material);
                if (_jpFont.atlasTextures != null)
                    foreach (var t in _jpFont.atlasTextures) Protect(t);
                ApplyMetrics(_jpFont);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Setting up the Japanese font failed (it is used as it is): " + e);
            }
            try
            {
                // Pre-render every glyph used by the translation so dialogue never hitches on first display.
                string chars = Plugin.Tr.AllCharacters + "「」『』（）、。！？…ー・：“”‘’";
                _jpFont.TryAddCharacters(chars, out string missing);
                if (_jpFont.atlasTextures != null)
                    foreach (var t in _jpFont.atlasTextures) Protect(t);
                Plugin.Log.LogInfo($"Japanese TMP font ready ({_jpFont.characterTable.Count} glyphs, {_jpFont.atlasTextures?.Length ?? 0} atlas page(s)" +
                                   (string.IsNullOrEmpty(missing) ? ")." : $", missing: {missing})."));
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Pre-rendering the Japanese characters failed (they are rendered when first shown): " + e);
            }
        }

        /// <summary>The bundled font ([Font] FontFile), or null (reason logged).</summary>
        private static TMP_FontAsset CreateFromBundledFile()
        {
            string file = null;
            try
            {
                // A path copied with Explorer's "Copy as path" comes with quotes; Path.Combine rejects them on Mono.
                file = ConfigValues.Unquote(Plugin.CfgFontFile.Value);
                if (file.Length == 0)
                {
                    Plugin.Log.LogError("No Japanese font file is set ([Font] FontFile).");
                    return null;
                }
                string path = Path.Combine(Plugin.PluginDir, file);
                if (!File.Exists(path))
                {
                    Plugin.Log.LogError("Japanese font file not found: " + path);
                    return null;
                }
                int size = Mathf.Clamp(Plugin.CfgFontSamplingSize.Value, 24, 128);
                int padding = Mathf.Max(4, size / 10);
                var font = TMP_FontAsset.CreateFontAsset(path, 0, size, padding, GlyphRenderMode.SDFAA, 2048, 2048);
                if (font == null) Plugin.Log.LogError("The Japanese font could not be loaded: " + path);
                return font;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"The Japanese font file '{file}' could not be loaded: {e}");
                return null;
            }
        }

        /// <summary>The first usable Japanese Windows font of [Font] LegacyOsFonts, or null.</summary>
        private static TMP_FontAsset CreateFromWindowsFont()
        {
            foreach (string family in OsFontNames())
            {
                try
                {
                    var font = TMP_FontAsset.CreateFontAsset(family, "Regular");
                    if (font == null) continue;
                    Plugin.Log.LogWarning($"Using the Windows font '{family}' for Japanese text instead.");
                    return font;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"The Windows font '{family}' could not be used: {e.Message}");
                }
            }
            return null;
        }

        private static string[] OsFontNames()
        {
            var names = new List<string>();
            foreach (string name in (Plugin.CfgLegacyOsFonts.Value ?? string.Empty).Split(','))
            {
                string n = ConfigValues.Unquote(name);
                if (n.Length > 0) names.Add(n);
            }
            return names.ToArray();
        }

        /// <summary>
        /// Noto Sans JP's vertical metrics (ascender 1.16 em + descender 0.29 em) make each line about 45% taller than
        /// the game's Latin fonts (about 1.0 em), which pushes Japanese text out of speech bubbles and boxes that were
        /// sized for English. Re-centre the line box on the CJK em box (0.88 em above / 0.12 em below the baseline)
        /// with a configurable line height, and draw the glyphs slightly smaller so Japanese takes up about as much
        /// room as the English it replaces.
        /// </summary>
        private static void ApplyMetrics(TMP_FontAsset font)
        {
            var fi = font.faceInfo;
            float em = fi.pointSize;
            if (em <= 0f) return;
            float lineHeight = Mathf.Clamp(Plugin.CfgLineHeight.Value, 1.0f, 1.6f);
            float extra = (lineHeight - 1.0f) * 0.5f;
            string before = FormattableString.Invariant($"asc={fi.ascentLine / em:0.###} desc={fi.descentLine / em:0.###} line={fi.lineHeight / em:0.###} scale={fi.scale:0.##}");
            fi.ascentLine = em * (0.88f + extra);
            fi.descentLine = -em * (0.12f + extra);
            fi.lineHeight = fi.ascentLine - fi.descentLine;
            fi.scale = Mathf.Clamp(Plugin.CfgFontScale.Value, 0.6f, 1.2f);
            font.faceInfo = fi;
            Plugin.Log.LogInfo(FormattableString.Invariant(
                $"Japanese font metrics: {before} -> asc={fi.ascentLine / em:0.###} desc={fi.descentLine / em:0.###} line={fi.lineHeight / em:0.###} scale={fi.scale:0.##}"));
        }

        private static void Protect(UnityEngine.Object o)
        {
            if (o != null) o.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        }

        /// <summary>Legacy uGUI Text: make sure it can draw Japanese (vanilla fonts are Latin-only).</summary>
        public static void FixLegacyText(Text text)
        {
            if (text == null || !Plugin.CfgLegacyTextUsesOsFont.Value) return;
            string s = text.text;
            if (string.IsNullOrEmpty(s) || !ContainsJapanese(s)) return;
            var font = LegacyFont;
            if (font == null || text.font == font) return;
            if (!LegacyOriginalFonts.ContainsKey(text)) LegacyOriginalFonts[text] = text.font;
            text.font = font;
        }

        /// <summary>The font a legacy Text used before it was switched to the Japanese OS font (null if unchanged).</summary>
        public static Font OriginalLegacyFont(Text text) =>
            text != null && LegacyOriginalFonts.TryGetValue(text, out var f) ? f : null;

        /// <summary>The OS font used for Japanese in legacy uGUI texts (null if unavailable).</summary>
        public static Font JapaneseLegacyFont => Plugin.CfgLegacyTextUsesOsFont.Value ? LegacyFont : null;

        public static void RestoreLegacyFonts()
        {
            foreach (var kv in LegacyOriginalFonts)
            {
                if (kv.Key != null) kv.Key.font = kv.Value;
            }
            LegacyOriginalFonts.Clear();
        }

        /// <summary>Forgets texts that were destroyed (with their scene).</summary>
        public static void Prune()
        {
            if (LegacyOriginalFonts.Count == 0) return;
            var dead = new List<Text>();
            foreach (var key in LegacyOriginalFonts.Keys)
            {
                if (key == null) dead.Add(key);
            }
            foreach (var key in dead) LegacyOriginalFonts.Remove(key);
        }

        private static Font LegacyFont
        {
            get
            {
                if (_legacyFont != null || _legacyFailed) return _legacyFont;
                try
                {
                    _legacyFont = Font.CreateDynamicFontFromOSFont(OsFontNames(), 32);
                    if (_legacyFont != null)
                    {
                        _legacyFont.name = "TTU JP - OS Japanese font";
                        Protect(_legacyFont);
                    }
                    else _legacyFailed = true;
                }
                catch (Exception e)
                {
                    _legacyFailed = true;
                    Plugin.Log.LogError("Failed to create the OS Japanese font: " + e);
                }
                return _legacyFont;
            }
        }

        /// <summary>True for the Japanese TMP font (without creating it).</summary>
        public static bool IsJapaneseFont(TMP_FontAsset font) => font != null && ReferenceEquals(font, _jpFont);

        public static bool ContainsJapanese(string s)
        {
            // A TMP text set to null reads back as null.
            if (s == null) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= '　' && c <= 'ヿ') || (c >= '一' && c <= '鿿') || (c >= '＀' && c <= '￯')) return true;
            }
            return false;
        }
    }
}
