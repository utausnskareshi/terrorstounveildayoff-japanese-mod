using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Localization;
using UnityEngine.Localization.Settings;
using UnityEngine.Localization.Tables;
using UnityEngine.ResourceManagement;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// Tracks the currently selected locale without forcing Unity Localization to initialize early
    /// (touching LocalizationSettings.Instance before the settings asset is loaded would create an empty default).
    /// </summary>
    internal static class LocaleState
    {
        public const string JapaneseCode = "ja";

        private static readonly FieldInfo SelectedLocaleField = AccessTools.Field(typeof(LocalizationSettings), "m_SelectedLocaleAsync");
        // Reads the field without boxing the handle (Poll runs every frame); null if it cannot be created.
        private static readonly AccessTools.FieldRef<LocalizationSettings, AsyncOperationHandle<Locale>> SelectedLocaleRef = CreateSelectedLocaleRef();
        private static bool _subscribed;
        private static string _lastCode;

        public static bool IsJapanese { get; private set; }

        /// <summary>
        /// False when this Unity Localization has no readable selected-locale field (renamed or changed by a game update).
        /// Then the plugin cannot tell when Japanese is shown, so it must not offer it: Japanese tables without the
        /// Japanese font, the English fallback and the text fixes would be worse than no Japanese at all.
        /// </summary>
        public static bool CanTrack => SelectedLocaleField != null && SelectedLocaleField.FieldType == typeof(AsyncOperationHandle<Locale>);

        /// <summary>Raised on the main thread when the selected locale switches to/from Japanese.</summary>
        public static event Action<bool> JapaneseChanged;

        public static void Poll()
        {
            if (!LocalizationSettings.HasSettings) return;
            if (!_subscribed)
            {
                _subscribed = true;
                LocalizationSettings.SelectedLocaleChanged += _ => Poll();
            }

            string code = null;
            try
            {
                AsyncOperationHandle<Locale> handle = default;
                if (SelectedLocaleRef != null) handle = SelectedLocaleRef(LocalizationSettings.Instance);
                else if (SelectedLocaleField != null) handle = (AsyncOperationHandle<Locale>)SelectedLocaleField.GetValue(LocalizationSettings.Instance);
                if (handle.IsValid() && handle.IsDone && handle.Result != null) code = handle.Result.Identifier.Code;
            }
            catch (Exception)
            {
                // fall through with code == null
            }

            if (code == _lastCode) return;
            _lastCode = code;
            bool ja = code == JapaneseCode;
            if (ja == IsJapanese) return;
            IsJapanese = ja;
            Plugin.Log.LogInfo($"Selected locale: {code ?? "(none)"}");
            try { JapaneseChanged?.Invoke(ja); }
            catch (Exception e) { Plugin.Log.LogError(e); }
        }

        private static AccessTools.FieldRef<LocalizationSettings, AsyncOperationHandle<Locale>> CreateSelectedLocaleRef()
        {
            try
            {
                return SelectedLocaleField != null && SelectedLocaleField.FieldType == typeof(AsyncOperationHandle<Locale>)
                    ? AccessTools.FieldRefAccess<LocalizationSettings, AsyncOperationHandle<Locale>>(SelectedLocaleField)
                    : null;
            }
            catch (Exception)
            {
                return null; // Poll falls back to FieldInfo.GetValue
            }
        }
    }

    /// <summary>
    /// Installs the Japanese table provider and post-processor into the string database as soon as the settings
    /// asset exists, and enables an English fallback for untranslated entries while Japanese is selected.
    /// </summary>
    internal static class LocalizationHook
    {
        private static bool _installed;
        private static bool? _originalUseFallback;

        public static void Patch(Harmony harmony)
        {
            // Install as early as possible: right when the LocalizationSettings asset is enabled.
            var onEnable = AccessTools.Method(typeof(LocalizationSettings), "OnEnable");
            if (onEnable != null)
                harmony.Patch(onEnable, postfix: new HarmonyMethod(typeof(LocalizationHook), nameof(SettingsOnEnablePostfix)));
        }

        private static void SettingsOnEnablePostfix() => TryInstall();

        public static void TryInstall()
        {
            if (_installed) return;
            try
            {
                if (!LocalizationSettings.HasSettings) return;
                var db = LocalizationSettings.StringDatabase;
                if (db == null) return;
                if (!(db.TableProvider is JaTableProvider))
                    db.TableProvider = new JaTableProvider(db.TableProvider);
                // Tables marked "Preload" are loaded straight from Addressables (the game ships empty Japanese
                // tables for some collections); the post-processor fills those in place.
                if (!(db.TablePostprocessor is JaTablePostprocessor))
                    db.TablePostprocessor = new JaTablePostprocessor(db.TablePostprocessor);
                _installed = true;
                Plugin.Log.LogInfo("Japanese string-table provider installed.");
            }
            catch (Exception e)
            {
                _installed = true;
                Plugin.Log.LogError("Failed to install the Japanese table provider: " + e);
            }
        }

        /// <summary>
        /// While Japanese is selected, entries without a translation fall back to English instead of showing
        /// "No translation found". The original setting is restored for every other language.
        /// </summary>
        public static void SetJapaneseMode(bool japanese)
        {
            try
            {
                if (!LocalizationSettings.HasSettings) return;
                var db = LocalizationSettings.StringDatabase;
                if (db == null) return;
                if (japanese)
                {
                    EnsureEnglishFallback();
                    if (_originalUseFallback == null) _originalUseFallback = db.UseFallback;
                    db.UseFallback = true;
                }
                else if (_originalUseFallback != null)
                {
                    db.UseFallback = _originalUseFallback.Value;
                    _originalUseFallback = null;
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Could not configure the English fallback: " + e.Message);
            }
        }

        private static bool _warmedUp;

        /// <summary>
        /// Builds every Japanese string table once, right after Japanese is selected (normally on the title
        /// screen). The game preloads its English tables, so English dialogue is ready the moment a speech bubble
        /// appears; doing the same for Japanese keeps the typewriter bubbles from showing a line twice.
        /// </summary>
        public static void WarmUpJapaneseTables()
        {
            if (_warmedUp || !_installed) return;
            try
            {
                if (!LocalizationSettings.HasSettings) return;
                Locale ja = null;
                foreach (var l in LocalizationSettings.AvailableLocales.Locales)
                {
                    if (l != null && l.Identifier.Code == LocaleState.JapaneseCode) { ja = l; break; }
                }
                if (ja == null) return;
                _warmedUp = true;
                var db = LocalizationSettings.StringDatabase;
                int count = 0;
                foreach (string name in Plugin.Tr.TableNames)
                {
                    // One table that cannot be requested must not keep the others from being prepared.
                    try
                    {
                        db.GetTableAsync(name, ja);
                        count++;
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning($"Preparing the Japanese string table '{name}' failed: {e.Message}");
                    }
                }
                Plugin.Log.LogInfo($"Preparing {count} Japanese string tables.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Preparing the Japanese string tables failed: " + e.Message);
            }
        }

        private static void EnsureEnglishFallback()
        {
            Locale ja = null, en = null;
            foreach (var l in LocalizationSettings.AvailableLocales.Locales)
            {
                if (l == null) continue;
                if (l.Identifier.Code == LocaleState.JapaneseCode) ja = l;
                else if (l.Identifier.Code == "en") en = l;
            }
            if (ja == null || en == null || ja.Metadata.HasMetadata<UnityEngine.Localization.Metadata.FallbackLocale>()) return;
            ja.Metadata.AddMetadata(new UnityEngine.Localization.Metadata.FallbackLocale(en));
        }
    }

    /// <summary>
    /// Fills Japanese string tables that the game loads from its own Addressables content (empty in the game's
    /// current version). Only empty or missing entries are filled: Japanese text the game itself ships (after an
    /// update) is kept, never overwritten.
    /// </summary>
    internal sealed class JaTablePostprocessor : ITablePostprocessor
    {
        private readonly ITablePostprocessor _inner;
        private static bool _gameTextReported;

        public JaTablePostprocessor(ITablePostprocessor inner)
        {
            _inner = inner;
        }

        public void PostprocessTable(LocalizationTable table)
        {
            if (_inner != null)
            {
                try { _inner.PostprocessTable(table); }
                catch (Exception e) { Plugin.Log.LogError(e); }
            }
            if (!(table is StringTable st) || JaTableProvider.IsBuilt(st)) return;
            if (st.LocaleIdentifier.Code != LocaleState.JapaneseCode || st.SharedData == null) return;
            try
            {
                string name = st.TableCollectionName;
                int translated = 0, missing = 0, kept = 0;
                foreach (var shared in st.SharedData.Entries)
                {
                    bool has = Plugin.Tr.TryGetTableEntry(name, shared.Id, out string ja);
                    var entry = st.GetEntry(shared.Id);
                    // Text that is not ours (a table filled earlier holds our own text) came with the game: keep it.
                    if (entry != null && !string.IsNullOrEmpty(entry.Value) && !(has && entry.Value == ja))
                    {
                        kept++;
                        continue;
                    }
                    if (has)
                    {
                        if (entry == null) st.AddEntry(shared.Id, ja);
                        else entry.Value = ja;
                        translated++;
                    }
                    else
                    {
                        missing++;
                        if (Plugin.CfgLogUntranslated.Value) Untranslated.ReportTableEntry(name, shared.Id, shared.Key);
                    }
                }
                if (kept > 0 && !_gameTextReported)
                {
                    _gameTextReported = true;
                    Plugin.Log.LogWarning($"The game's own Japanese table '{name}' already contains text; it is kept and only empty entries " +
                                          "are filled. This version of the patch was made for a game without Japanese text.");
                }
                Plugin.Log.LogInfo($"Filled Japanese table '{name}': {translated} translated, {missing} without translation" +
                                   (kept > 0 ? $", {kept} kept from the game." : "."));
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Filling Japanese table '{st.name}' failed: {e}");
            }
        }
    }

    /// <summary>
    /// Supplies Japanese StringTables at runtime. The game ships a registered (but empty) "ja" locale;
    /// for every table requested for that locale we clone the English table's shared key data and fill
    /// in the Japanese text from ja.json (falling back to English for anything untranslated).
    /// Other locales are untouched and load from the game's own Addressables content.
    /// A table built here does not contain Japanese text the game itself might ship for it in a later version: that
    /// text could only be read by loading the game's table first, and a table requested on the first switch to
    /// Japanese has to be answered at once when its English table is loaded (see ProvideJapanese). Tables loaded
    /// by the game itself keep such text (JaTablePostprocessor).
    /// </summary>
    internal sealed class JaTableProvider : ITableProvider
    {
        private readonly ITableProvider _inner;
        private readonly Dictionary<string, StringTable> _built = new Dictionary<string, StringTable>(StringComparer.Ordinal);
        private static readonly HashSet<StringTable> BuiltTables = new HashSet<StringTable>();

        public static bool IsBuilt(StringTable table) => BuiltTables.Contains(table);

        public JaTableProvider(ITableProvider inner)
        {
            _inner = inner;
        }

        public AsyncOperationHandle<TTable> ProvideTableAsync<TTable>(string tableCollectionName, Locale locale) where TTable : LocalizationTable
        {
            if (locale != null && locale.Identifier.Code == LocaleState.JapaneseCode && typeof(TTable) == typeof(StringTable))
            {
                try
                {
                    return ProvideJapanese<TTable>(tableCollectionName, locale);
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError($"Japanese table '{tableCollectionName}' could not be provided: {e}");
                }
            }
            return _inner != null ? _inner.ProvideTableAsync<TTable>(tableCollectionName, locale) : default;
        }

        private AsyncOperationHandle<TTable> ProvideJapanese<TTable>(string name, Locale ja) where TTable : LocalizationTable
        {
            var rm = Addressables.ResourceManager;
            if (_built.TryGetValue(name, out var cached) && cached != null)
                return rm.CreateCompletedOperation(cached as TTable, null);

            Locale en = null;
            foreach (var l in LocalizationSettings.AvailableLocales.Locales)
            {
                if (l != null && l.Identifier.Code == "en") { en = l; break; }
            }
            if (en == null)
            {
                Plugin.Log.LogWarning("English locale not found; cannot build Japanese tables.");
                return default;
            }

            var enOp = LocalizationSettings.StringDatabase.GetTableAsync(name, en);
            // Keep the English table alive independently of the Japanese one.
            rm.Acquire(enOp);
            // When the English table is already loaded, answer synchronously like a preloaded table would.
            // A table delivered a frame late lets LocalizeStringEvent overwrite text that LocalizedTypewriter
            // has just cleared, which makes the line appear twice.
            if (enOp.IsDone) return Completed<TTable>(rm, name, enOp, ja);
            return rm.CreateChainOperation<TTable, StringTable>(enOp, op => Completed<TTable>(rm, name, op, ja));
        }

        private AsyncOperationHandle<TTable> Completed<TTable>(ResourceManager rm, string name,
            AsyncOperationHandle<StringTable> english, Locale ja) where TTable : LocalizationTable
        {
            StringTable built = null;
            try
            {
                if (_built.TryGetValue(name, out var cached) && cached != null)
                {
                    built = cached; // requested twice (by name and by reference) while the English table was loading
                }
                else if (english.Status == AsyncOperationStatus.Succeeded && english.Result != null)
                {
                    built = Build(name, english.Result, ja);
                    _built[name] = built;
                }
            }
            catch (Exception e)
            {
                // Never leave the request pending: a failed operation makes the game load its own table instead.
                Plugin.Log.LogError($"Building Japanese table '{name}' failed: {e}");
                built = null;
            }
            return rm.CreateCompletedOperation(built as TTable, built == null ? $"Japanese table '{name}' could not be built" : null);
        }

        private static StringTable Build(string name, StringTable english, Locale ja)
        {
            var table = ScriptableObject.CreateInstance<StringTable>();
            table.name = name + "_ja";
            table.hideFlags = HideFlags.DontUnloadUnusedAsset;
            table.SharedData = english.SharedData;
            table.LocaleIdentifier = ja.Identifier;

            int translated = 0, fallback = 0;
            foreach (var kv in english)
            {
                string value;
                if (Plugin.Tr.TryGetTableEntry(name, kv.Key, out value))
                {
                    translated++;
                }
                else
                {
                    value = kv.Value != null ? kv.Value.Value : string.Empty;
                    if (!string.IsNullOrEmpty(value)) fallback++;
                    if (Plugin.CfgLogUntranslated.Value && !string.IsNullOrEmpty(value))
                        Untranslated.Report($"table {name}/{kv.Key}", value);
                }
                var entry = table.AddEntry(kv.Key, value);
                if (kv.Value != null && kv.Value.IsSmart) entry.IsSmart = true;
            }
            BuiltTables.Add(table);
            Plugin.Log.LogInfo($"Built Japanese table '{name}': {translated} translated, {fallback} English fallback.");
            return table;
        }
    }
}
