using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;

namespace MoreTino;

/// Postfix on LocManager.SetLanguage. When the active language is English, walk
/// every loaded LocTable and rewrite "tion" -> "tino" / "Tion" -> "Tino" /
/// "TION" -> "TINO" in
/// every value, mutating the underlying _translations dict in place.
///
/// Mirrors BaseLib.Patches.Localization.ModelLocPatch's reflection trick: the
/// _translations field is private, so we grab it via AccessTools once and reuse.
///
/// Known PoC limitation: BaseLib injects mod-added card/potion/etc. loc into
/// these same dicts later (postfix on ModelDb.Init). Mod content added after
/// SetLanguage runs will keep its original "tion" spellings. Add a second hook
/// on ModelDb.Init postfix if we need that coverage.
[HarmonyPatch(typeof(LocManager), nameof(LocManager.SetLanguage))]
internal static class LocManagerSetLanguagePatch
{
    private static readonly FieldInfo TablesField =
        AccessTools.Field(typeof(LocManager), "_tables");

    private static readonly FieldInfo TranslationsField =
        AccessTools.Field(typeof(LocTable), "_translations");

    [HarmonyPostfix]
    private static void Postfix(LocManager __instance)
    {
        if (__instance.Language != "eng")
        {
            return;
        }

        var tables = (Dictionary<string, LocTable>?)TablesField.GetValue(__instance);
        if (tables == null)
        {
            MainFile.Logger.Warn("MoreTino: LocManager._tables was null; nothing to rewrite.");
            return;
        }

        int totalRewritten = 0;
        int totalEntries = 0;
        foreach (var (tableName, locTable) in tables)
        {
            var dict = (Dictionary<string, string>?)TranslationsField.GetValue(locTable);
            if (dict == null) continue;

            int beforeCount = totalRewritten;
            // Snapshot keys so we can mutate values during iteration.
            foreach (var key in dict.Keys.ToList())
            {
                var original = dict[key];
                var transformed = Rewrite(original);
                if (!ReferenceEquals(original, transformed))
                {
                    dict[key] = transformed;
                    totalRewritten++;
                }
                totalEntries++;
            }

            int delta = totalRewritten - beforeCount;
            if (delta > 0)
            {
                MainFile.Logger.Info($"MoreTino: rewrote {delta} entries in table '{tableName}'.");
            }
        }

        MainFile.Logger.Info(
            $"MoreTino: rewrote {totalRewritten}/{totalEntries} loc entries across {tables.Count} tables (eng).");
    }

    /// Rewrites "tion" -> "tino" / "Tion" -> "Tino" / "TION" -> "TINO" only in spans that render
    /// as user-visible English text. Two kinds of context are skipped:
    ///
    /// 1. BBCode tag interiors ("[...]") — tag names and attributes like
    ///    "[icon=potion]" must be preserved or the tag stops resolving.
    ///
    /// 2. SmartFormat placeholder selector/formatter slots. A placeholder
    ///    has the shape "{selector[:formatter[:literal_options]]}". The
    ///    selector (e.g. "exceptionType" in main_menu_ui.MOD_ERROR.EXCEPTION)
    ///    and formatter name (e.g. "plural", "cond", "choose") must be
    ///    preserved verbatim — rewriting them breaks lookups. But the
    ///    literal_options slot (after the second ':') contains user-facing
    ///    English: "{Potions:plural:potion|potions}" needs to render as
    ///    "potinos" when count != 1, otherwise plural-bearing strings like
    ///    Phial Holster's relic description leak unrewritten "potions".
    ///
    /// To distinguish the slots we track a per-brace-depth count of colons
    /// seen at that depth. Rewriting is enabled outside braces, or at depths
    /// where we're past the second colon. Nested braces inside literal
    /// options (e.g. "{Persist:cond:>1?[blue]{Persist}[/blue] |}") get their
    /// own depth frame, so the inner selector is still preserved.
    ///
    /// Returns the same string instance (reference-equal) when no
    /// substitution occurred, so the caller can cheaply skip the dict write.
    ///
    /// Also preserves "additional" (and its case/suffix variants) -- without
    /// this guard "additional" -> "additinoal" reads worse than the joke is
    /// worth, and the word appears in a lot of card text.
    ///
    /// Symmetric reversed rule: "noit" -> "onit" / "Noit" -> "Onit" / "NOIT" -> "ONIT". The
    /// Reflections event title is "Reflections snoitcelfeR" (intentional
    /// mirror flavor), so without this the forward half rewrites to
    /// "Reflectinos" but the reversed half stays "snoitcelfeR" — visibly
    /// inconsistent. Reversing the rewrite produces "sonitcelfeR".
    ///
    /// Limitation: SmartFormat's "{{" / "}}" literal-brace escape is
    /// treated as opening/closing two placeholders, so any "tion" inside
    /// "{{...}}" is left alone. Vanilla loc strings don't appear to use
    /// this construct; revisit if it shows up.
    internal static string Rewrite(string value)
    {
        if (value.IndexOf("tion", System.StringComparison.OrdinalIgnoreCase) < 0
            && value.IndexOf("noit", System.StringComparison.OrdinalIgnoreCase) < 0)
        {
            return value;
        }

        var sb = new System.Text.StringBuilder(value.Length);
        var colonsAtDepth = new List<int>();
        bool inBracket = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '{':
                    colonsAtDepth.Add(0);
                    sb.Append(c);
                    continue;
                case '}':
                    if (colonsAtDepth.Count > 0) colonsAtDepth.RemoveAt(colonsAtDepth.Count - 1);
                    sb.Append(c);
                    continue;
                case '[':
                    inBracket = true;
                    sb.Append(c);
                    continue;
                case ']':
                    inBracket = false;
                    sb.Append(c);
                    continue;
                case ':':
                    if (colonsAtDepth.Count > 0) colonsAtDepth[^1]++;
                    sb.Append(c);
                    continue;
            }

            bool inLiteralSlot = colonsAtDepth.Count == 0 || colonsAtDepth[^1] >= 2;
            bool plainText = inLiteralSlot && !inBracket;
            if (plainText
                && MatchCased(value, i, "tion", out var tionCase)
                && !IsInsideAdditional(value, i))
            {
                sb.Append(ApplyCase("tino", tionCase));
                i += 3; // for-loop increment handles the +4th
                continue;
            }
            if (plainText && MatchCased(value, i, "noit", out var noitCase))
            {
                sb.Append(ApplyCase("onit", noitCase));
                i += 3;
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private enum WordCase { Lower, Capitalized, Upper }

    /// True when value[start..start+4) is `lower` in one of three casings:
    /// all lowercase ("tion"), capitalized ("Tion"), or ALL CAPS ("TION", e.g.
    /// the Battleworn Dummy's "LETHAL HUMILIATION"). Mixed casings like "tIoN"
    /// don't match and are left alone.
    private static bool MatchCased(string value, int start, string lower, out WordCase wordCase)
    {
        wordCase = WordCase.Lower;
        if (start + lower.Length > value.Length) return false;
        string span = value.Substring(start, lower.Length);
        if (span == lower) return true;
        string cap = char.ToUpperInvariant(lower[0]) + lower.Substring(1);
        if (span == cap) { wordCase = WordCase.Capitalized; return true; }
        if (span == lower.ToUpperInvariant()) { wordCase = WordCase.Upper; return true; }
        return false;
    }

    private static string ApplyCase(string lower, WordCase wordCase) => wordCase switch
    {
        WordCase.Upper => lower.ToUpperInvariant(),
        WordCase.Capitalized => char.ToUpperInvariant(lower[0]) + lower.Substring(1),
        _ => lower,
    };

    /// True when the "tion" starting at tionStart is the middle of "additional"
    /// (or any case-variant). Catches "additional", "Additional", and the
    /// suffix forms like "additionally"/"additionals" -- anything where "tion"
    /// is preceded by "addi" and followed by "al". Case-insensitive on the
    /// surrounding letters so it also handles a hypothetical all-caps
    /// "ADDITIONAL" if/when ALL_CAPS rewrite support is added.
    private static bool IsInsideAdditional(string value, int tionStart)
    {
        if (tionStart < 4 || tionStart + 6 > value.Length) return false;
        return char.ToLowerInvariant(value[tionStart - 4]) == 'a'
            && char.ToLowerInvariant(value[tionStart - 3]) == 'd'
            && char.ToLowerInvariant(value[tionStart - 2]) == 'd'
            && char.ToLowerInvariant(value[tionStart - 1]) == 'i'
            && char.ToLowerInvariant(value[tionStart + 4]) == 'a'
            && char.ToLowerInvariant(value[tionStart + 5]) == 'l';
    }
}
