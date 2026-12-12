using System.Text.RegularExpressions;

namespace Local_AI_Translate;

/// <summary>
/// Eine Sprache. Code wie bei TranslateGemma (ISO 639-1), EnglishName = Name im Prompt, Name = Anzeige in der Sprache der
/// Oberfläche (NameDe bzw. NameEn, sonst EnglishName), Display = Name in der Zielliste (TargetName bzw. TargetNameEn).
/// </summary>
internal sealed record Language(string Code, string NameDe, string EnglishName, string? TargetName = null, string? NameEn = null, string? TargetNameEn = null)
{
    public string Name => Lang.IsGerman ? NameDe : NameEn ?? EnglishName;
    public string Display => Lang.IsGerman ? TargetName ?? NameDe : TargetNameEn ?? Name;
    public override string ToString() => Display;
}

/// <summary>
/// Sprachliste und Spracherkennung. Erkannt wird offline und ohne Zusatzpaket: zuerst über die Schrift
/// (Kana, Hangul, Kyrillisch …), bei lateinischer Schrift über häufige Wörter und Sonderzeichen.
/// Bei sehr kurzen oder unklaren Texten liefert die Erkennung null – dann bestimmt das Modell selbst.
/// </summary>
internal static class Languages
{
    public const string RomajiCode = "ja-Latn";

    public static readonly Language German = new("de", "Deutsch", "German");
    public static readonly Language English = new("en", "Englisch", "English");
    public static readonly Language Japanese = new("ja", "Japanisch", "Japanese", "Japanisch (Kanji)", TargetNameEn: "Japanese (Kanji)");
    public static readonly Language Romaji = new(RomajiCode, "Japanisch (Rōmaji)", "Japanese written in Latin letters (Hepburn romaji)", NameEn: "Japanese (Rōmaji)");

    /// <summary>Auswahl der Zielsprachen (kurz gehalten).</summary>
    public static readonly Language[] Targets = { German, English, Japanese, Romaji };

    /// <summary>Alle Sprachen, die als Quelle erkannt oder von Hand gewählt werden können.</summary>
    public static readonly Language[] Sources =
    {
        German, English, Japanese,
        new("fr", "Französisch", "French"), new("es", "Spanisch", "Spanish"), new("it", "Italienisch", "Italian"),
        new("pt", "Portugiesisch", "Portuguese"), new("nl", "Niederländisch", "Dutch"), new("pl", "Polnisch", "Polish"),
        new("cs", "Tschechisch", "Czech"), new("sv", "Schwedisch", "Swedish"), new("da", "Dänisch", "Danish"),
        new("no", "Norwegisch", "Norwegian"), new("fi", "Finnisch", "Finnish"), new("hu", "Ungarisch", "Hungarian"),
        new("ro", "Rumänisch", "Romanian"), new("tr", "Türkisch", "Turkish"), new("ru", "Russisch", "Russian"),
        new("uk", "Ukrainisch", "Ukrainian"), new("el", "Griechisch", "Greek"), new("zh", "Chinesisch", "Chinese"),
        new("ko", "Koreanisch", "Korean"), new("ar", "Arabisch", "Arabic"), new("he", "Hebräisch", "Hebrew"),
        new("th", "Thailändisch", "Thai"), new("hi", "Hindi", "Hindi"),
    };

    public static Language? Source(string code) => Sources.FirstOrDefault(s => s.Code == code);
    /// <summary>
    /// Schrift einer Sprache (ISO 639-1): Sprachen mit derselben Schrift kann eine OCR auch ohne eigenes Sprachpaket
    /// lesen, nur ungenauer (z. B. Englisch mit dem deutschen Paket).
    /// </summary>
    public static string Script(string code) => code.Split('-')[0] switch
    {
        "ru" or "uk" => "Cyrl",
        "el" => "Grek", "zh" => "Hani", "ja" => "Jpan", "ko" => "Hang", "ar" => "Arab", "he" => "Hebr", "th" => "Thai",
        "hi" => "Deva",
        _ => "Latn",
    };

    public static Language Target(string code) => Targets.FirstOrDefault(s => s.Code == code) ?? German;

    /// <summary>
    /// Ist der Text schon in der Zielsprache, wird in die andere der beiden Standardsprachen übersetzt
    /// (Haupt- ↔ Zweitsprache, z. B. Deutsch ↔ Englisch). Japanisch → Rōmaji bleibt (das ist eine Umschrift).
    /// </summary>
    public static Language EffectiveTarget(Language? source, Language target, Language primary, Language secondary)
    {
        if (source == null || source.Code != target.Code) return target;
        return target.Code == primary.Code ? secondary : primary;
    }

    // ---------------------------------------------------------------- Erkennung

    private static readonly Dictionary<string, HashSet<string>> CommonWords = new()
    {
        ["de"] = Words("der die und in den von zu das mit sich des auf für ist im dem nicht ein eine als auch es an werden aus er hat dass sie nach wird bei einer um am sind noch wie einem über einen so zum war haben nur oder aber vor zur bis mehr durch man ich wir ihr mir mich kann wenn"),
        ["en"] = Words("the of and to in is that for it as was with be by on not he this are or his from at which but have an they you were her she there been has their we will would what all if can my your about " +
            // Umgangssprache (Comics, Chats): ohne diese Wörter gewinnt bei „GONNA DIE HERE“ das deutsche „die“
            "here there today now just get got go going gonna wanna let don won i me us our everyone nowhere yes no oh hey why how who where when"),
        ["fr"] = Words("le la les de des et est un une du en que qui dans pour pas sur au avec ce il elle sont ne se plus par je nous vous mais ou cette aux été être"),
        ["es"] = Words("el la los las de del y en que es un una por con para no se lo como más pero sus le ya este porque esta son entre cuando muy sin sobre también hay"),
        ["it"] = Words("il lo la le gli di del della e che è un una per con non si sono da in al dei come ma più anche ho questo nel alla"),
        ["pt"] = Words("o a os as de do da dos das e que é um uma para com não se em no na por mais como mas foi ao ele ela são você também"),
        ["nl"] = Words("de het een en van is dat in te op voor niet met zijn er aan ook als bij om maar wat dan nog die was wordt worden heeft"),
        ["pl"] = Words("i w się na nie z do jest że to o a jak ale po co tak za od jego przez są czy być może już"),
        ["cs"] = Words("a se na je že v to s z do o jako ale pro jsem jsou není by tak jeho když již nebo také"),
        ["sv"] = Words("och i att det som en på är av för med till den har de inte om ett men var jag från sig"),
        ["da"] = Words("og i at det er en til på med af for den ikke som de har jeg var om et men fra sig"),
        ["no"] = Words("og i det er som på til en av for med at ikke den har de jeg var om et men fra seg"),
        ["fi"] = Words("ja on ei se että hän oli ovat mutta tai kun niin kuin myös jo vain tämä olla minä sinä"),
        ["hu"] = Words("a az és hogy nem is egy van meg de ez csak már mint volt lesz vagy"),
        ["ro"] = Words("și în de la cu nu că o pe un este a din care pentru mai sunt ce se"),
        ["tr"] = Words("ve bir bu da de için ile çok ne o gibi daha ama var mı ben sen değil olarak kadar"),
    };

    /// <summary>Sonderzeichen, die stark auf eine Sprache hindeuten (Zeichen → Sprache).</summary>
    private static readonly (string Chars, string Code)[] MarkerChars =
    {
        ("äöüß", "de"), ("ñ¿¡", "es"), ("ãõ", "pt"), ("łąężśźćń", "pl"), ("řěů", "cs"), ("ğşı", "tr"),
        ("őű", "hu"), ("ășț", "ro"), ("øæ", "no"), ("å", "sv"), ("èêàç", "fr"),
    };

    private static HashSet<string> Words(string s) => new(s.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static readonly Regex WordRegex = new(@"\p{L}+", RegexOptions.Compiled);

    public static Language? Detect(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Length > 4000) text = text[..4000];

        // 1. Schrift
        int letters = 0, kana = 0, han = 0, hangul = 0, cyrillic = 0, arabic = 0, hebrew = 0, greek = 0, thai = 0, devanagari = 0;
        bool ukrainian = false;
        foreach (char c in text)
        {
            if (!char.IsLetter(c)) continue;
            letters++;
            if (c is >= '぀' and <= 'ヿ') kana++;
            else if (c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿') han++;
            else if (c is >= '가' and <= '힯' or >= 'ᄀ' and <= 'ᇿ') hangul++;
            else if (c is >= 'Ѐ' and <= 'ӿ') { cyrillic++; if ("іїєґІЇЄҐ".Contains(c)) ukrainian = true; }
            else if (c is >= '؀' and <= 'ۿ') arabic++;
            else if (c is >= '֐' and <= '׿') hebrew++;
            else if (c is >= 'Ͱ' and <= 'Ͽ') greek++;
            else if (c is >= '฀' and <= '๿') thai++;
            else if (c is >= 'ऀ' and <= 'ॿ') devanagari++;
        }
        if (letters == 0) return null;
        double share(int n) => n / (double)letters;
        if (kana > 0 && share(kana + han) > 0.3) return Japanese;
        if (share(han) > 0.3) return Source("zh");
        if (share(hangul) > 0.3) return Source("ko");
        if (share(cyrillic) > 0.3) return Source(ukrainian ? "uk" : "ru");
        if (share(arabic) > 0.3) return Source("ar");
        if (share(hebrew) > 0.3) return Source("he");
        if (share(greek) > 0.3) return Source("el");
        if (share(thai) > 0.3) return Source("th");
        if (share(devanagari) > 0.3) return Source("hi");

        // 2. Lateinische Schrift: häufige Wörter zählen, Sonderzeichen geben Bonuspunkte
        var scores = CommonWords.Keys.ToDictionary(k => k, _ => 0.0);
        int wordCount = 0;
        foreach (Match m in WordRegex.Matches(text.ToLowerInvariant()))
        {
            wordCount++;
            foreach (var (code, list) in CommonWords)
                if (list.Contains(m.Value)) scores[code] += 1;
        }
        string lower = text.ToLowerInvariant();
        foreach (var (chars, code) in MarkerChars)
        {
            int n = lower.Count(chars.Contains);
            if (n > 0) scores[code] += Math.Min(3, n) * 0.7;
        }
        // Dänisch/Norwegisch/Schwedisch teilen die meisten Wörter: å kommt in allen dreien vor
        if (lower.Contains('å')) { scores["da"] += 0.3; scores["no"] += 0.3; }

        var sorted = scores.OrderByDescending(p => p.Value).ToList();
        double best = sorted[0].Value, second = sorted[1].Value;
        if (best < 1) return null;                                   // nichts Eindeutiges (z. B. ein einzelnes Wort)
        if (wordCount >= 4 && best - second < 0.5 && best < wordCount * 0.15) return null;   // zu knapp
        return Source(sorted[0].Key);
    }
}
