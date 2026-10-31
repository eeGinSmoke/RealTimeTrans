namespace RealTimeTrans.Pipeline;

/// <summary>
/// Decides whether a sentence is already in the target language and can skip translation.
/// It compares writing systems, so it only works where the target's script tells languages apart.
/// French and German share Latin letters with English, so those targets always translate.
/// </summary>
public static class TargetLanguageText
{
    /// <summary>Source language code for speech that mixes Chinese and English.</summary>
    public const string MixedSourceCode = "multi";

    // A sentence counts as target language when target units outnumber foreign ones by this much,
    // so a Chinese sentence with an English term or two still shows as it is.
    private const int TargetUnitsPerForeignUnit = 2;

    private enum Script { None, Han, Kana, Hangul, Cyrillic, Arabic, Latin }

    public static string? CodeFromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        if (Has(name, "chinese") || Has(name, "中文")) return "zh";
        if (Has(name, "english")) return "en";
        if (Has(name, "japanese") || Has(name, "日本語")) return "ja";
        if (Has(name, "korean") || Has(name, "한국어")) return "ko";
        if (Has(name, "french") || Has(name, "français")) return "fr";
        if (Has(name, "german") || Has(name, "deutsch")) return "de";
        if (Has(name, "russian") || Has(name, "русский")) return "ru";
        if (Has(name, "arabic") || Has(name, "العربية")) return "ar";
        return null;

        static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
    }

    public static bool NeedsTranslation(string text, string? targetCode, string? sourceCode)
    {
        var (target, foreign, hasKana) = CountUnits(text, targetCode, sourceCode);
        if (target == null)
            return true;

        // Han alone can't be told from Chinese, so Japanese output must show kana to count as Japanese.
        if (targetCode == "ja" && !hasKana)
            return target + foreign > 0;

        return foreign > 0 && target < foreign * TargetUnitsPerForeignUnit;
    }

    private static (int? Target, int Foreign, bool HasKana) CountUnits(string text, string? targetCode, string? sourceCode)
    {
        var targetScripts = targetCode switch
        {
            "zh" => new[] { Script.Han },
            "ja" => new[] { Script.Han, Script.Kana },
            "ko" => new[] { Script.Hangul },
            "ru" => new[] { Script.Cyrillic },
            "ar" => new[] { Script.Arabic },

            // Latin only identifies English when the speech is known to be Chinese and English.
            "en" when sourceCode == MixedSourceCode => new[] { Script.Latin },
            _ => null,
        };
        if (targetScripts == null)
            return (null, 0, false);

        int target = 0, foreign = 0;
        var hasKana = false;
        var previous = Script.None;

        foreach (var c in text)
        {
            var script = Classify(c);
            hasKana |= script == Script.Kana;

            // Each Han or kana character is a unit; a run of any other script is one word.
            var startsUnit = script != Script.None &&
                             (script is Script.Han or Script.Kana || script != previous);
            if (startsUnit)
            {
                if (Array.IndexOf(targetScripts, script) >= 0)
                    target++;
                else
                    foreign++;
            }
            previous = script;
        }

        return (target, foreign, hasKana);
    }

    private static Script Classify(char c)
    {
        if (c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿' or >= '豈' and <= '﫿')
            return Script.Han;
        if (c is >= '぀' and <= 'ヿ')
            return Script.Kana;
        if (c is >= '가' and <= '힯' or >= 'ᄀ' and <= 'ᇿ')
            return Script.Hangul;
        if (c is >= 'Ѐ' and <= 'ӿ')
            return Script.Cyrillic;
        if (c is >= '؀' and <= 'ۿ' && char.IsLetter(c))
            return Script.Arabic;
        if (char.IsAsciiLetter(c) || c is >= 'À' and <= 'ɏ' && char.IsLetter(c))
            return Script.Latin;
        return Script.None;
    }
}
