namespace VrcTranslator;

public sealed record SpeechLanguageInfo(SpeechVoiceLanguages Flag, string HintCode, string Name, string SampleText);

public static class SpeechLanguages
{
    public static IReadOnlyList<SpeechLanguageInfo> All { get; } = Array.AsReadOnly<SpeechLanguageInfo>(
    [
        new(SpeechVoiceLanguages.Chinese, "zh", "中文", "太好了，终于能听见彼此的声音了！"),
        new(SpeechVoiceLanguages.English, "en", "英语", "Great, we can finally hear each other!"),
        new(SpeechVoiceLanguages.Japanese, "ja", "日语", "やった、やっとお互いの声が聞こえるね！"),
        new(SpeechVoiceLanguages.Korean, "ko", "韩语", "좋아, 드디어 서로의 목소리가 들리네!"),
        new(SpeechVoiceLanguages.Russian, "ru", "俄语", "Отлично, наконец-то мы слышим друг друга!"),
        new(SpeechVoiceLanguages.French, "fr", "法语", "Super, on peut enfin s'entendre !"),
        new(SpeechVoiceLanguages.German, "de", "德语", "Super, endlich können wir uns hören!"),
        new(SpeechVoiceLanguages.Portuguese, "pt", "葡萄牙语", "Que bom, finalmente conseguimos nos ouvir!"),
        new(SpeechVoiceLanguages.Thai, "th", "泰语", "ดีจัง ในที่สุดเราก็ได้ยินเสียงกันแล้ว!"),
        new(SpeechVoiceLanguages.Indonesian, "id", "印度尼西亚语", "Bagus, akhirnya kita bisa saling mendengar!"),
        new(SpeechVoiceLanguages.Vietnamese, "vi", "越南语", "Tuyệt quá, cuối cùng chúng ta cũng nghe thấy nhau rồi!"),
        new(SpeechVoiceLanguages.Spanish, "es", "西班牙语", "¡Genial, por fin podemos escucharnos!"),
        new(SpeechVoiceLanguages.Italian, "it", "意大利语", "Fantastico, finalmente possiamo sentirci!"),
        new(SpeechVoiceLanguages.Malay, "ms", "马来语", "Bagus, akhirnya kita dapat mendengar suara masing-masing!"),
        new(SpeechVoiceLanguages.Filipino, "tl", "菲律宾语", "Ang galing, sa wakas maririnig na natin ang isa't isa!"),
        new(SpeechVoiceLanguages.Arabic, "ar", "阿拉伯语", "رائع، أخيرًا يمكننا سماع بعضنا البعض!")
    ]);

    private static readonly Dictionary<string, SpeechLanguageInfo> ByHintCode =
        All.ToDictionary(info => info.HintCode, StringComparer.OrdinalIgnoreCase);

    public static SpeechLanguageInfo? FromHintCode(string? hintCode)
    {
        if (string.IsNullOrWhiteSpace(hintCode)) return null;
        return ByHintCode.GetValueOrDefault(hintCode.Trim());
    }

    public static SpeechLanguageInfo? FromTargetCode(string? targetCode)
    {
        if (string.IsNullOrWhiteSpace(targetCode)) return null;
        string normalized = targetCode.Trim().ToUpperInvariant() switch
        {
            "EN-US" or "EN-GB" or "EN" => "en",
            "ZH-HANS" or "ZH-HANT" or "ZH" or "YUE" => "zh",
            "PT-BR" or "PT-PT" or "PT" => "pt",
            "FIL" or "TL" => "tl",
            var code => code.ToLowerInvariant()
        };
        return ByHintCode.GetValueOrDefault(normalized);
    }

    public static SpeechLanguageInfo? FromSourceLanguage(SourceLanguage source) => source switch
    {
        SourceLanguage.Chinese => ByHintCode["zh"],
        SourceLanguage.English => ByHintCode["en"],
        SourceLanguage.Japanese => ByHintCode["ja"],
        SourceLanguage.Korean => ByHintCode["ko"],
        _ => null
    };

    public static string FormatFlags(SpeechVoiceLanguages languages)
    {
        if (languages == SpeechVoiceLanguages.None) return "无";
        if ((languages & SpeechVoiceLanguages.All) == SpeechVoiceLanguages.All) return "全部 16 种语言";
        var names = new List<string>(All.Count);
        foreach (var info in All)
        {
            if (languages.HasFlag(info.Flag)) names.Add(info.Name);
        }
        if (names.Count == 0) return "无";
        return names.Count > 5
            ? $"{string.Join("、", names.Take(3))} 等 {names.Count} 种语言"
            : string.Join("、", names);
    }
}
