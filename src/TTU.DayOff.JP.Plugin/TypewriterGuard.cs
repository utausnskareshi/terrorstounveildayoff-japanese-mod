using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Localization.Components;

namespace TTU.DayOff.JP
{
    /// <summary>
    /// The game's speech bubbles carry a typewriter and a LocalizeStringEvent on the same text. The typewriter
    /// clears the text and types it one character at a time; when the LocalizeStringEvent receives its string only
    /// after that clear (a string table still loading, or a language switch while the bubble is open), it writes
    /// the whole line and the typewriter appends a second copy to it.
    /// While a typewriter is typing it owns its text: LocalizeStringEvent updates for that text are skipped, and
    /// any other write is undone before the next character is typed.
    /// TextPatcher also asks whether a write comes from a typewriter's own step (so a partly typed line is never
    /// matched against the translations) and whether the line it types is Japanese.
    /// </summary>
    internal static class TypewriterGuard
    {
        private static readonly Dictionary<Type, FieldInfo> TextFields = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, MethodInfo> TypeTextMethods = new Dictionary<Type, MethodInfo>();
        // Types with an OnDisable we can hook, so a stopped typewriter is always released.
        private static readonly HashSet<Type> ExclusiveTypes = new HashSet<Type>();
        private static readonly Dictionary<TMP_Text, MonoBehaviour> Typing = new Dictionary<TMP_Text, MonoBehaviour>();
        // The text a typewriter is writing at this moment (inside one step of its typing), and whether its line is Japanese.
        private static TMP_Text _writing;
        private static bool _writingJapanese;

        /// <summary>True while a typewriter itself writes the given text (one step of its typing, any typewriter type).</summary>
        public static bool IsTypewriterWrite(Component text) => !ReferenceEquals(_writing, null) && ReferenceEquals(text, _writing);

        /// <summary>True while a typewriter writes the given text and the line it types is Japanese.</summary>
        public static bool IsJapaneseTypewriterWrite(Component text) => _writingJapanese && IsTypewriterWrite(text);

        private static readonly string[] TypewriterTypeNames = { "LocalizedTypewriter", "TypewriterEffect" };

        /// <summary>
        /// True when an enabled typewriter of the game (either type, guarded or not) sits on the same object as the text.
        /// </summary>
        public static bool HasTypewriter(Component text)
        {
            if (text == null) return false;
            foreach (string name in TypewriterTypeNames)
            {
                if (text.GetComponent(name) is Behaviour b && b.enabled) return true;
            }
            return false;
        }

        public static void Patch(Harmony harmony)
        {
            var self = typeof(TypewriterGuard);
            foreach (string name in TypewriterTypeNames)
            {
                var type = AccessTools.TypeByName(name);
                if (type == null) continue;
                var field = AccessTools.Field(type, "textComponent");
                var typeText = AccessTools.DeclaredMethod(type, "TypeText", Type.EmptyTypes);
                if (field == null || typeText == null || typeText.ReturnType != typeof(IEnumerator)) continue;

                // A typewriter starts typing with StartCoroutine(TypeText()). TypeText only creates the iterator, and
                // the JIT copies such a small method into its callers, so a patch of TypeText itself is not reached
                // from a caller compiled before it (TextPatcher patches TypewriterEffect.Start first, and that compiles
                // Start). The guard is put around TypeText's result in every method that starts the typing instead.
                var starters = AccessTools.GetDeclaredMethods(type)
                    .Where(m => !m.IsStatic && !m.IsAbstract && m.GetMethodBody() != null &&
                                PatchProcessor.ReadMethodBody(m).Any(op => IsTypeText(op.Value, typeText)))
                    .ToList();
                if (starters.Count == 0) continue;
                TextFields[type] = field;
                TypeTextMethods[type] = typeText;
                foreach (var m in starters)
                    harmony.Patch(m, transpiler: new HarmonyMethod(self, nameof(WrapTypeTextTranspiler)));
                var onDisable = type.GetMethod("OnDisable",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null, Type.EmptyTypes, null);
                if (onDisable != null)
                {
                    harmony.Patch(onDisable, postfix: new HarmonyMethod(self, nameof(OnDisablePostfix)));
                    ExclusiveTypes.Add(type);
                }
            }

            var update = AccessTools.DeclaredMethod(typeof(LocalizeStringEvent), "UpdateString", new[] { typeof(string) });
            if (TextFields.Count == 0)
                Plugin.Log.LogWarning("The game's typewriters (TypeText and where it is started) were not found; typewriter texts are not guarded.");
            else if (ExclusiveTypes.Count == 0)
                Plugin.Log.LogWarning("No typewriter with OnDisable found; typewriter texts are only repaired, not protected.");
            else if (update == null)
                Plugin.Log.LogWarning("LocalizeStringEvent.UpdateString(string) not found; typewriter texts are only repaired, not protected.");
            else
                harmony.Patch(update, prefix: new HarmonyMethod(self, nameof(UpdateStringPrefix)));
        }

        // Every "call TypeText()" becomes "call TypeText(); ldarg.0; call Wrap": the new iterator is on the stack, the
        // typewriter ("this") is pushed, and Wrap leaves the iterator to start in their place.
        private static IEnumerable<CodeInstruction> WrapTypeTextTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            TypeTextMethods.TryGetValue(original.DeclaringType, out var typeText);
            var wrap = AccessTools.Method(typeof(TypewriterGuard), nameof(Wrap));
            foreach (var ci in instructions)
            {
                yield return ci;
                if (typeText != null && (ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && IsTypeText(ci.operand, typeText))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, wrap);
                }
            }
        }

        private static bool IsTypeText(object operand, MethodInfo typeText) =>
            operand is MethodInfo m && m.MethodHandle == typeText.MethodHandle;

        private static IEnumerator Wrap(IEnumerator inner, MonoBehaviour typewriter)
        {
            if (inner == null || typewriter == null) return inner;
            var type = typewriter.GetType();
            if (!TextFields.TryGetValue(type, out var field)) return inner;
            return Guard(typewriter, field, ExclusiveTypes.Contains(type), inner);
        }

        private static IEnumerator Guard(MonoBehaviour typewriter, FieldInfo field, bool exclusive, IEnumerator inner)
        {
            var target = field.GetValue(typewriter) as TMP_Text;
            if (target != null && exclusive) Typing[target] = typewriter;
            // Decided once, before the first step: that is when TypewriterEffect copies the lines it types.
            bool japaneseLine = TextPatcher.TypewriterLineIsJapanese(typewriter);
            if (Plugin.DevEnabled)
                Plugin.Log.LogInfo($"[typewriter] {typewriter.name} ({typewriter.GetType().Name}): typing guarded" +
                                   (LocaleState.IsJapanese ? (japaneseLine ? ", Japanese line." : ", non-Japanese line.") : "."));
            string expected = null;
            float started = Time.unscaledTime;
            bool typing = false;
            while (true)
            {
                if (target != null && expected != null && target.text != expected)
                {
                    if (Plugin.DevEnabled)
                        Plugin.Log.LogInfo($"[typewriter] {typewriter.name}: undid a write made while typing.");
                    Write(target, expected, japaneseLine);
                }

                bool more;
                var outer = _writing;
                bool outerJapanese = _writingJapanese;
                _writing = target;
                _writingJapanese = japaneseLine;
                try
                {
                    more = inner.MoveNext();
                    // The game's typewriters add one character per step, and TMP shows an unfinished rich-text tag
                    // ("<align=cen") as text: a tag in a translation is written in one step instead. Only for a
                    // Japanese line while Japanese is selected; anything else is typed exactly as the game types it.
                    for (int n = 0; more && target != null && n < RichText.MaxTagLength && japaneseLine && LocaleState.IsJapanese && RichText.EndsInsideTag(target.text); n++)
                        more = inner.MoveNext();
                }
                catch
                {
                    Release(target, typewriter);
                    throw;
                }
                finally
                {
                    _writing = outer;
                    _writingJapanese = outerJapanese;
                }
                if (!more) break;

                if (target != null)
                {
                    expected = target.text;
                    if (!typing && !string.IsNullOrEmpty(expected))
                    {
                        typing = true;
                        float delay = Time.unscaledTime - started;
                        if (Plugin.DevEnabled && delay > 0.5f)
                            Plugin.Log.LogInfo($"[typewriter] {typewriter.name}: started typing {delay:0.00}s after it was shown.");
                    }
                }
                yield return inner.Current;
            }
            Release(target, typewriter);
        }

        private static void Write(TMP_Text target, string text, bool japaneseLine)
        {
            var outer = _writing;
            bool outerJapanese = _writingJapanese;
            _writing = target;
            _writingJapanese = japaneseLine;
            try
            {
                target.text = text;
            }
            finally
            {
                _writing = outer;
                _writingJapanese = outerJapanese;
            }
        }

        private static void Release(TMP_Text target, MonoBehaviour typewriter)
        {
            if (target != null && Typing.TryGetValue(target, out var current) && current == typewriter)
                Typing.Remove(target);
        }

        private static void OnDisablePostfix(MonoBehaviour __instance)
        {
            if (Typing.Count == 0) return;
            TMP_Text key = null;
            foreach (var kv in Typing)
            {
                if (kv.Value == __instance) { key = kv.Key; break; }
            }
            if (!ReferenceEquals(key, null)) Typing.Remove(key);
        }

        // LocalizeStringEvent → TMP_Text.text. Skipped while a typewriter types the same text (it shows the
        // same string itself; this only removes a stray full copy that would end up in front of the typed one).
        private static bool UpdateStringPrefix(LocalizeStringEvent __instance)
        {
            if (Typing.Count == 0 || __instance == null) return true;
            var tmp = __instance.GetComponent<TMP_Text>();
            if (tmp == null || !Typing.TryGetValue(tmp, out var typewriter)) return true;
            if (typewriter == null || !typewriter.isActiveAndEnabled)
            {
                Typing.Remove(tmp);
                return true;
            }
            return !TargetsText(__instance, tmp);
        }

        private static bool TargetsText(LocalizeStringEvent e, TMP_Text tmp)
        {
            var ev = e.OnUpdateString;
            if (ev == null) return false;
            for (int i = 0; i < ev.GetPersistentEventCount(); i++)
            {
                if (ev.GetPersistentTarget(i) == tmp) return true;
            }
            return false;
        }

        /// <summary>Drops entries for destroyed objects (called on scene load).</summary>
        public static void Prune()
        {
            var dead = new List<TMP_Text>();
            foreach (var kv in Typing)
            {
                if (kv.Key == null || kv.Value == null) dead.Add(kv.Key);
            }
            foreach (var k in dead) Typing.Remove(k);
        }
    }
}
