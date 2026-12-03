using System.Text;

namespace VrcTranslator;

public sealed record RecognitionCorrection(string From, string To);
public sealed record TranslationTerm(string Source, string TargetLanguage, string Target);

public sealed class TerminologySettings
{
    public const int MaxContextCharacters = 200;
    public const int MaxTermsPerRequest = 8;
    private static readonly char[] MultiPatternSeparators = [',', '，', ';', '；', '、'];
    private static readonly Dictionary<char, RecognitionCorrection[]> BuiltinCorrectionsByInitial =
        BuildIndex(BuiltinCorrectionDictionary.Rules);
    private static readonly Dictionary<char, RecognitionCorrection[]> EmptyCorrectionsByInitial = [];

    public static TerminologySettings Empty { get; } = new();

    private readonly Dictionary<char, RecognitionCorrection[]> correctionsByInitial;
    private readonly Dictionary<string, TranslationTerm[]> termsByLanguage;

    public TerminologySettings(string? context = null, IReadOnlyList<RecognitionCorrection>? corrections = null,
        IReadOnlyList<TranslationTerm>? terms = null, bool useBuiltinCorrections = true)
    {
        Context = (context ?? "").Trim().ReplaceLineEndings("\n");
        if (Context.EnumerateRunes().Count() > MaxContextCharacters)
            throw new FormatException($"识别上下文最多 {MaxContextCharacters} 字。");

        UseBuiltinCorrections = useBuiltinCorrections;

        var seenCorrections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Corrections = Array.AsReadOnly((corrections ?? []).Select(item =>
        {
            string from = Phrase(item?.From, "误识别");
            string to = Phrase(item?.To, "正确写法");
            if (!seenCorrections.Add(from)) throw new FormatException("同一个误识别词只能设置一条纠错规则。");
            return new RecognitionCorrection(from, to);
        }).ToArray());
        correctionsByInitial = BuildEffectiveIndex(Corrections, UseBuiltinCorrections);

        var seenTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Terms = Array.AsReadOnly((terms ?? []).Select(item =>
        {
            string source = Phrase(item?.Source, "术语原词");
            string language = Settings.NormalizeTarget(item?.TargetLanguage);
            string target = Phrase(item?.Target, "指定译法");
            if (!seenTerms.Add(language + "\t" + source)) throw new FormatException("同一个原词在同一目标语言只能设置一种译法。");
            return new TranslationTerm(source, language, target);
        }).ToArray());
        termsByLanguage = Terms.GroupBy(item => item.TargetLanguage, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.Source.Length).ToArray(), StringComparer.Ordinal);
    }

    public string Context { get; }
    public IReadOnlyList<RecognitionCorrection> Corrections { get; }
    public IReadOnlyList<TranslationTerm> Terms { get; }
    public bool UseBuiltinCorrections { get; }

    public string Correct(string text, out int count)
    {
        count = 0;
        if (text.Length == 0 || correctionsByInitial.Count == 0) return text;
        StringBuilder? result = null;
        int copied = 0;
        for (int offset = 0; offset < text.Length; offset++)
        {
            if (!correctionsByInitial.TryGetValue(char.ToUpperInvariant(text[offset]), out var candidates)) continue;
            foreach (var rule in candidates)
            {
                if (!text.AsSpan(offset).StartsWith(rule.From, StringComparison.OrdinalIgnoreCase) ||
                    !HasBoundaries(text, offset, rule.From)) continue;
                int end = offset + rule.From.Length;
                if (text.AsSpan(offset, rule.From.Length).SequenceEqual(rule.To.AsSpan()))
                {
                    offset = end - 1;
                    break;
                }
                result ??= new StringBuilder(text.Length);
                result.Append(text.AsSpan(copied, offset - copied)).Append(rule.To);
                copied = end;
                offset = end - 1;
                count++;
                break;
            }
        }
        return result is null ? text : result.Append(text.AsSpan(copied)).ToString();
    }

    public static IReadOnlyList<RecognitionCorrection> ParseCorrectionLines(IEnumerable<string> lines)
    {
        var rules = new List<RecognitionCorrection>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int lineNumber = 0;
        foreach (string rawLine in lines)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            string[] row = !rawLine.Contains('\t') ? rawLine.Split('→', 2) : rawLine.Split('\t');
            if (row.Length != 2 || string.IsNullOrWhiteSpace(row[0]) || string.IsNullOrWhiteSpace(row[1]))
                throw new FormatException($"识别纠错第 {lineNumber} 行格式无效。请按页面示例填写。");

            string to = Phrase(row[1], "正确写法");
            string[] patterns = row[0].Split(MultiPatternSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (patterns.Length == 0)
                throw new FormatException($"识别纠错第 {lineNumber} 行格式无效。请按页面示例填写。");

            foreach (string pattern in patterns)
            {
                string from = Phrase(pattern, "误识别");
                if (!seen.Add(from))
                    throw new FormatException($"识别纠错第 {lineNumber} 行包含重复的误识别词「{from}」。");
                rules.Add(new RecognitionCorrection(from, to));
            }
        }
        return rules;
    }

    public static string[] FormatCorrectionLines(IReadOnlyList<RecognitionCorrection> corrections)
    {
        if (corrections.Count == 0) return [];
        var order = new List<string>();
        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var rule in corrections)
        {
            if (!grouped.TryGetValue(rule.To, out var patterns))
            {
                patterns = [];
                grouped[rule.To] = patterns;
                order.Add(rule.To);
            }
            patterns.Add(rule.From);
        }
        return order.Select(to => $"{string.Join("、", grouped[to])} → {to}").ToArray();
    }

    private static Dictionary<char, RecognitionCorrection[]> BuildEffectiveIndex(
        IReadOnlyList<RecognitionCorrection> userCorrections, bool useBuiltinCorrections)
    {
        if (!useBuiltinCorrections)
            return userCorrections.Count == 0 ? EmptyCorrectionsByInitial : BuildIndex(userCorrections);
        if (userCorrections.Count == 0)
            return BuiltinCorrectionsByInitial;

        var merged = new Dictionary<string, RecognitionCorrection>(
            BuiltinCorrectionDictionary.Rules.Count + userCorrections.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var rule in BuiltinCorrectionDictionary.Rules)
            merged[rule.From] = rule;
        foreach (var rule in userCorrections)
            merged[rule.From] = rule;
        return BuildIndex(merged.Values);
    }

    private static Dictionary<char, RecognitionCorrection[]> BuildIndex(IEnumerable<RecognitionCorrection> rules) =>
        rules.GroupBy(item => char.ToUpperInvariant(item.From[0]))
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.From.Length).ToArray());

    public IReadOnlyList<TranslationTerm> MatchTerms(string text, string targetLanguage)
    {
        if (!termsByLanguage.TryGetValue(targetLanguage, out var candidates)) return [];
        List<TranslationTerm>? matches = null;
        foreach (var term in candidates)
        {
            if (IndexOfPhrase(text, term.Source) < 0) continue;
            (matches ??= new(MaxTermsPerRequest)).Add(term);
            if (matches.Count == MaxTermsPerRequest) break;
        }
        return matches is null ? [] : matches;
    }

    internal static int IndexOfPhrase(string text, string phrase)
    {
        int offset = text.IndexOf(phrase, StringComparison.OrdinalIgnoreCase);
        while (offset >= 0 && !HasBoundaries(text, offset, phrase))
            offset = text.IndexOf(phrase, offset + 1, StringComparison.OrdinalIgnoreCase);
        return offset;
    }

    private static bool HasBoundaries(string text, int offset, string term)
    {
        int end = offset + term.Length;
        return (offset == 0 || !IsLatinWordChar(term[0]) || !IsLatinWordChar(text[offset - 1])) &&
            (end == text.Length || !IsLatinWordChar(term[^1]) || !IsLatinWordChar(text[end]));
    }

    private static bool IsLatinWordChar(char ch) => char.IsAsciiLetterOrDigit(ch) || ch == '_';

    private static string Phrase(string? value, string field)
    {
        string text = value?.Trim() ?? "";
        if (text.Length == 0 || text.AsSpan().IndexOfAny('\u2028', '\u2029') >= 0 || text.Any(char.IsControl))
            throw new FormatException($"{field}必须为非空的单行文字。");
        return text;
    }
}
