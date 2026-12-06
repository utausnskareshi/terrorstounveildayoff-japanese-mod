using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine.SceneManagement;

namespace TTU.DayOff.JP
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInProcess("Terrors to Unveil - Day Off.exe")]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "ttu.dayoff.japanese";
        public const string PluginName = "Terrors to Unveil - Day Off Japanese Patch";
        public const string PluginVersion = "1.0.0";

        internal static Plugin Instance { get; private set; }
        internal static ManualLogSource Log { get; private set; }
        internal static Translation Tr { get; private set; } = Translation.Empty;
        internal static string PluginDir { get; private set; }

        internal static ConfigEntry<bool> CfgJapaneseSelected;
        internal static ConfigEntry<string> CfgFontFile;
        internal static ConfigEntry<int> CfgFontSamplingSize;
        internal static ConfigEntry<float> CfgFontScale;
        internal static ConfigEntry<float> CfgLineHeight;
        internal static ConfigEntry<float> CfgCharacterSpacingScale;
        internal static ConfigEntry<bool> CfgPrimaryFontForSwitcherTexts;
        internal static ConfigEntry<bool> CfgLegacyTextUsesOsFont;
        internal static ConfigEntry<string> CfgLegacyOsFonts;
        internal static ConfigEntry<bool> CfgLogUntranslated;

        /// <summary>
        /// Extra diagnostic logging for the developer's in-game test harness, which is not part of this source code:
        /// always false here.
        /// </summary>
        internal static bool DevEnabled => false;

        private Harmony _harmony;
        private bool _lateUpdateFailed;
        private bool _tmpLayoutFailed;

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            // Nothing is hooked into the game before the settings, the translation and the locale tracking are ready:
            // if any of them fails, the game stays exactly as it is without the patch.
            try
            {
                PluginDir = Path.GetDirectoryName(Info.Location);
                BindConfig();
            }
            catch (Exception e)
            {
                TurnOff("Could not read the settings (BepInEx\\config\\" + PluginGuid + ".cfg)", e);
                return;
            }

            try
            {
                Tr = Translation.Load(Path.Combine(PluginDir, "ja.json"));
                foreach (string warning in Tr.Warnings) Log.LogWarning("ja.json: " + warning);
                Log.LogInfo($"Loaded translation v{Tr.Version} (game build {Tr.GameBuild}): {Tr.TableEntryCount} table entries, {Tr.TextCount} texts.");
            }
            catch (Exception e)
            {
                TurnOff("Could not load ja.json", e);
                return;
            }

            try
            {
                if (!LocaleState.CanTrack)
                {
                    TurnOff("The selected language cannot be read in this version of the game (LocalizationSettings.m_SelectedLocaleAsync " +
                            "is missing or has changed), so Japanese is not offered", null);
                    return;
                }
            }
            catch (Exception e)
            {
                TurnOff("Unity Localization could not be inspected", e);
                return;
            }

            try
            {
                Hook();
            }
            catch (Exception e)
            {
                // Not expected (each step handles its own errors). Undo what is hooked so far.
                try { _harmony?.UnpatchSelf(); }
                catch (Exception u) { Log.LogError("Removing the patches failed: " + u); }
                LocaleState.JapaneseChanged -= OnJapaneseChanged;
                SceneManager.sceneLoaded -= OnSceneLoaded;
                TurnOff("Starting the patch failed", e);
            }
        }

        private void TurnOff(string reason, Exception e)
        {
            Log.LogError(reason + "; the game will stay in its original language." + (e != null ? " " + e : string.Empty));
            Tr = Translation.Empty;
            enabled = false; // no Update/LateUpdate: nothing is hooked into the game
        }

        private void BindConfig()
        {
            // BepInEx writes the settings file on every Bind: bind without writing, so that a read-only or locked file
            // does not stop the patch, and write it once at the end. If that fails, the values read from it still apply.
            bool saveOnSet = Config.SaveOnConfigSet;
            Config.SaveOnConfigSet = false;
            try
            {
                BindEntries();
                // Before the write below: BepInEx would write a quoted font path back in a form it misreads later.
                ConfigValues.StoreUnquoted(CfgFontFile);
            }
            finally
            {
                Config.SaveOnConfigSet = saveOnSet;
            }
            try
            {
                Config.Save();
            }
            catch (Exception e)
            {
                Log.LogWarning($"The settings file could not be written ({e.Message}); a language chosen in the game will not be remembered.");
            }
        }

        private void BindEntries()
        {
            CfgJapaneseSelected = Config.Bind("General", "JapaneseSelected", true,
                "日本語が選択されているか（ゲーム内の言語メニューで切り替えると自動で更新されます）。\n" +
                "Whether Japanese is the selected language. Updated automatically by the in-game language menu.");
            CfgFontFile = Config.Bind("Font", "FontFile", "NotoSansJP-Regular.otf",
                "日本語表示に使うフォントファイル（プラグインフォルダ内）。 Font file for Japanese text (in the plugin folder).");
            CfgFontSamplingSize = Config.Bind("Font", "SamplingPointSize", 64,
                "フォントアトラスの解像度（大きいほど高精細・メモリ増）。 SDF sampling point size.");
            CfgFontScale = Config.Bind("Font", "Scale", 0.9f,
                "日本語の文字の大きさの倍率（英語用の枠に収まるよう標準は少し小さめ）。 Relative size of Japanese glyphs.");
            CfgLineHeight = Config.Bind("Font", "LineHeight", 1.15f,
                "日本語テキストの行の高さ（文字サイズに対する倍率、1.0～1.6）。 Line height of Japanese text in em (1.0-1.6).");
            CfgCharacterSpacingScale = Config.Bind("Font", "CharacterSpacingScale", 0.2f,
                "英語用に広げてある字間を日本語表示時に何倍にするか（0で詰める、1で元のまま）。 Scale applied to wide letter-spacing while Japanese is shown.");
            CfgPrimaryFontForSwitcherTexts = Config.Bind("Font", "UseJapaneseFontForDialogue", false,
                "会話テキストの基本フォント自体を日本語フォントに切り替える（false: ゲームのフォントと光彩効果を保ったまま日本語を表示）。\n" +
                "Use the Japanese font as primary font for dialogue texts (false keeps the game's font and glow material).");
            CfgLegacyTextUsesOsFont = Config.Bind("Font", "LegacyTextUsesOsFont", true,
                "旧式UIテキストで日本語を表示する際にWindowsの日本語フォントを使う。 Use a Windows Japanese font for legacy UI texts.");
            CfgLegacyOsFonts = Config.Bind("Font", "LegacyOsFonts", "Yu Gothic UI,Meiryo UI,Meiryo,MS UI Gothic,MS Gothic",
                "旧式UIテキスト用のWindowsフォント候補（先頭から順に使用）。 Candidate OS fonts for legacy UI texts.");
            CfgLogUntranslated = Config.Bind("Debug", "LogUntranslated", false,
                "日本語表示中に見つかった未翻訳の英語を BepInEx/TTU_DayOff_JP_untranslated.txt に記録する。");
        }

        private void Hook()
        {
            _harmony = new Harmony(PluginGuid);
            TryPatch("localization", LocalizationHook.Patch);
            TryPatch("language menu", LocaleController.Patch);
            TryPatch("fonts", FontManager.Patch);
            TryPatch("texts", TextPatcher.Patch);
            TryPatch("typewriters", TypewriterGuard.Patch);

            LocaleState.JapaneseChanged += OnJapaneseChanged;
            SceneManager.sceneLoaded += OnSceneLoaded;
            LocalizationHook.TryInstall(); // last: the string tables are only changed once everything else is in place
            Log.LogInfo($"{PluginName} {PluginVersion} initialized.");
        }

        private void TryPatch(string what, Action<Harmony> patch)
        {
            try
            {
                patch(_harmony);
            }
            catch (Exception e)
            {
                Log.LogError($"Patching '{what}' failed (this feature is disabled): {e}");
            }
        }

        private void Update()
        {
            LocalizationHook.TryInstall();
            LocaleState.Poll();
        }

        private void LateUpdate()
        {
            if (!LocaleState.IsJapanese) return;
            try
            {
                SubtitleLayout.LateUpdate();
                SpeakerLabels.LateUpdate();
            }
            catch (Exception e)
            {
                // Layout only: the next frame tries again. Logged once, not every frame.
                if (!_lateUpdateFailed) Log.LogError("Subtitle layout failed: " + e);
                _lateUpdateFailed = true;
            }
            try
            {
                TmpLayout.LateUpdate();
            }
            catch (Exception e)
            {
                if (!_tmpLayoutFailed) Log.LogError("Text layout failed: " + e);
                _tmpLayoutFailed = true;
            }
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            try
            {
                LocalizationHook.TryInstall();
                LocaleState.Poll();
                LocaleController.ActivateJapaneseButtons(scene);
                TextPatcher.Prune();
                TypewriterGuard.Prune();
                FontManager.Prune();
                if (LocaleState.IsJapanese)
                {
                    FontManager.EnsureCreated();
                    TextPatcher.ApplyAll();
                }
                else
                {
                    FontManager.RemoveGlobalFallback();
                }
            }
            catch (Exception e)
            {
                Log.LogError($"Scene '{scene.name}' processing failed: {e}");
            }
        }

        private static void OnJapaneseChanged(bool japanese)
        {
            LocalizationHook.SetJapaneseMode(japanese);
            if (japanese)
            {
                LocalizationHook.WarmUpJapaneseTables();
                FontManager.EnsureCreated();
                TextPatcher.ApplyAll();
            }
            else
            {
                TextPatcher.RevertAll();
            }
        }
    }
}
