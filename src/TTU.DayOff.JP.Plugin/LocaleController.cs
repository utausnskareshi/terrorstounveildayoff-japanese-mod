using System;
using System.Collections;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.Localization.Settings;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// Integrates Japanese into the game's own language selection:
    ///  - re-enables the developer's hidden "JAPANESE" language button (it already calls ChangeLocale(ja))
    ///  - remembers the Japanese choice in the plugin config instead of the game's PlayerPrefs "LocaleKey",
    ///    so removing the patch can never leave the game pointing at the (empty) vanilla Japanese locale.
    /// </summary>
    internal static class LocaleController
    {
        private const string PrefsKey = "LocaleKey";

        /// <summary>
        /// True when both language-menu methods are patched. Only then is the Japanese button shown: on its own,
        /// the game's ChangeLocale would save the Japanese choice in PlayerPrefs, which outlives the patch.
        /// </summary>
        public static bool Active { get; private set; }

        public static void Patch(Harmony harmony)
        {
            var selector = AccessTools.TypeByName("LocaleSelector");
            var start = selector != null ? AccessTools.Method(selector, "Start") : null;
            var change = selector != null ? AccessTools.Method(selector, "ChangeLocale", new[] { typeof(int) }) : null;
            if (start == null || change == null)
            {
                Plugin.Log.LogWarning("LocaleSelector.Start / ChangeLocale(int) not found; Japanese cannot be selected in this game build.");
                return;
            }
            harmony.Patch(change, prefix: new HarmonyMethod(typeof(LocaleController), nameof(ChangeLocalePrefix)));
            try
            {
                harmony.Patch(start, prefix: new HarmonyMethod(typeof(LocaleController), nameof(StartPrefix)));
            }
            catch
            {
                harmony.Unpatch(change, HarmonyPatchType.Prefix, harmony.Id); // all or nothing
                throw;
            }
            Active = true;
        }

        // LocaleSelector.Start(): vanilla reads PlayerPrefs "LocaleKey" and applies it.
        private static bool StartPrefix(MonoBehaviour __instance)
        {
            if (!Plugin.CfgJapaneseSelected.Value) return true;
            __instance.StartCoroutine(SelectJapanese());
            return false;
        }

        // LocaleSelector.ChangeLocale(int): called by the language buttons and by Start().
        private static bool ChangeLocalePrefix(MonoBehaviour __instance, int localeID)
        {
            __instance.StartCoroutine(ChangeLocaleRoutine(localeID));
            return false;
        }

        private static IEnumerator SelectJapanese()
        {
            yield return LocalizationSettings.InitializationOperation;
            var ja = FindLocale(LocaleState.JapaneseCode);
            if (ja == null)
            {
                // What the game's own Start() would have done: apply the language saved in PlayerPrefs.
                Plugin.Log.LogWarning("Japanese locale is not registered in this game build.");
                yield return ChangeLocaleRoutine(PlayerPrefs.GetInt(PrefsKey, 0));
                yield break;
            }
            if (LocalizationSettings.SelectedLocale != ja)
                LocalizationSettings.SelectedLocale = ja;
        }

        private static IEnumerator ChangeLocaleRoutine(int localeId)
        {
            yield return LocalizationSettings.InitializationOperation;
            var locales = LocalizationSettings.AvailableLocales.Locales;
            if (localeId < 0 || localeId >= locales.Count) yield break;
            var locale = locales[localeId];
            if (locale == null) yield break;

            if (locale.Identifier.Code == LocaleState.JapaneseCode)
            {
                RememberJapanese(true);
            }
            else
            {
                RememberJapanese(false);
                PlayerPrefs.SetInt(PrefsKey, localeId);
            }
            if (LocalizationSettings.SelectedLocale != locale)
                LocalizationSettings.SelectedLocale = locale;
        }

        // BepInEx writes the settings file when a value is set; the value itself is set first and holds for this session.
        // A file that cannot be written (read-only, locked) must not stop the language switch.
        private static void RememberJapanese(bool japanese)
        {
            try
            {
                Plugin.CfgJapaneseSelected.Value = japanese;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("The language choice could not be saved in the settings file: " + e.Message);
            }
        }

        private static Locale FindLocale(string code)
        {
            foreach (var l in LocalizationSettings.AvailableLocales.Locales)
                if (l != null && l.Identifier.Code == code) return l;
            return null;
        }

        /// <summary>Shows the developer's hidden Japanese language button in the given scene.</summary>
        public static void ActivateJapaneseButtons(Scene scene)
        {
            if (!Active || !scene.IsValid() || !scene.isLoaded) return;
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var button in root.GetComponentsInChildren<Button>(true))
                {
                    if (button.name.IndexOf("JAPANESE", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    bool changesLocale = false;
                    for (int i = 0; i < button.onClick.GetPersistentEventCount(); i++)
                    {
                        if (button.onClick.GetPersistentMethodName(i) == "ChangeLocale") changesLocale = true;
                    }
                    if (!changesLocale) continue;
                    if (!button.gameObject.activeSelf)
                    {
                        button.gameObject.SetActive(true);
                        Plugin.Log.LogInfo($"Enabled Japanese language button in scene '{scene.name}'.");
                    }
                    ShowJapaneseFlag(button.transform.parent);
                }
            }
        }

        /// <summary>
        /// The language grid already contains a hidden Japanese flag in the bottom-centre cell, where the vanilla game
        /// shows a globe icon and the "Select a language" caption. Show the flag and move that caption above the grid.
        /// </summary>
        private static void ShowJapaneseFlag(Transform menu)
        {
            if (menu == null) return;
            Image flag = null, globe = null;
            for (int i = 0; i < menu.childCount; i++)
            {
                var img = menu.GetChild(i).GetComponent<Image>();
                if (img == null || img.sprite == null) continue;
                if (img.sprite.name.StartsWith("Flag_of_Japan", StringComparison.OrdinalIgnoreCase)) flag = img;
                else if (img.sprite.name == "world") globe = img;
            }
            if (flag == null || flag.gameObject.activeSelf) return;
            flag.gameObject.SetActive(true);

            var flagRt = flag.rectTransform;
            if (globe == null || Vector2.Distance(globe.rectTransform.anchoredPosition, flagRt.anchoredPosition) > 200f) return;

            // Caption = the TMP text sitting just below the globe.
            TMPro.TMP_Text caption = null;
            for (int i = 0; i < menu.childCount; i++)
            {
                var t = menu.GetChild(i).GetComponent<TMPro.TMP_Text>();
                if (t == null) continue;
                if (Vector2.Distance(t.rectTransform.anchoredPosition, globe.rectTransform.anchoredPosition) < 250f) caption = t;
            }

            // Place globe + caption centred above the top row of flags.
            float top = flagRt.anchoredPosition.y; // bottom row y; top row is the mirror of it
            float y = Mathf.Abs(top) + 140f;
            var g = globe.rectTransform;
            g.localScale = g.localScale * 0.55f;
            if (caption != null)
            {
                var c = caption.rectTransform;
                caption.alignment = TMPro.TextAlignmentOptions.Center;
                c.anchoredPosition = new Vector2(flagRt.anchoredPosition.x + 40f, y);
                g.anchoredPosition = new Vector2(c.anchoredPosition.x - c.sizeDelta.x * 0.5f - 10f, y);
            }
            else
            {
                g.anchoredPosition = new Vector2(flagRt.anchoredPosition.x, y);
            }
            Plugin.Log.LogInfo("Japanese flag shown in the language menu.");
        }
    }
}
