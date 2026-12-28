namespace VrcTranslator;

public sealed record TranslationMemoryItem(string Source, string Target);

public sealed class TranslationContextBuffer
{
    public const int DefaultMaxEntries = 3;
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromMinutes(3);
    public const int DefaultMaxCharacters = 240;
    private const int MaxSourceCharacters = 120;
    private const int MaxTargetCharacters = 140;

    private readonly object gate = new();
    private readonly List<Entry> entries = [];
    private readonly int maxEntries;
    private readonly TimeSpan maxAge;
    private readonly int maxCharacters;
    private readonly Func<DateTimeOffset> clock;

    public TranslationContextBuffer(int maxEntries = DefaultMaxEntries, TimeSpan? maxAge = null,
        int maxCharacters = DefaultMaxCharacters, Func<DateTimeOffset>? clock = null)
    {
        if (maxEntries < 1) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        if (maxCharacters < 1) throw new ArgumentOutOfRangeException(nameof(maxCharacters));
        this.maxEntries = maxEntries;
        this.maxAge = maxAge ?? DefaultMaxAge;
        this.maxCharacters = maxCharacters;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public void Record(string source, IReadOnlyList<Translation> translations)
    {
        string normalizedSource = Normalize(source, MaxSourceCharacters);
        if (normalizedSource.Length == 0 || translations.Count == 0) return;

        var map = new Dictionary<string, string>(translations.Count, StringComparer.Ordinal);
        foreach (var translation in translations)
        {
            string target = Normalize(translation.Text, MaxTargetCharacters);
            if (target.Length > 0) map[translation.Language] = target;
        }
        if (map.Count == 0) return;

        var now = clock();
        lock (gate)
        {
            PruneLocked(now);
            entries.Add(new(now, normalizedSource, map));
            while (entries.Count > maxEntries) entries.RemoveAt(0);
        }
    }

    public string? BuildDeepLContext()
    {
        var now = clock();
        lock (gate)
        {
            PruneLocked(now);
            if (entries.Count == 0) return null;

            var selected = new List<string>(entries.Count);
            int totalLength = 0;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                string line = entries[i].Source;
                int extra = selected.Count == 0 ? line.Length : line.Length + 1;
                if (selected.Count > 0 && totalLength + extra > maxCharacters) break;
                if (selected.Count == 0 && line.Length > maxCharacters) break;
                selected.Add(line);
                totalLength += extra;
            }
            if (selected.Count == 0) return null;
            selected.Reverse();
            return string.Join('\n', selected);
        }
    }

    public IReadOnlyList<TranslationMemoryItem> BuildQwenTmList(string targetLanguage)
    {
        var now = clock();
        lock (gate)
        {
            PruneLocked(now);
            if (entries.Count == 0) return [];

            var selected = new List<TranslationMemoryItem>(entries.Count);
            int totalLength = 0;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (!entries[i].Translations.TryGetValue(targetLanguage, out string? target)) continue;
                int pairLength = entries[i].Source.Length + target.Length;
                if (selected.Count > 0 && totalLength + pairLength > maxCharacters) break;
                if (selected.Count == 0 && pairLength > maxCharacters) break;
                selected.Add(new(entries[i].Source, target));
                totalLength += pairLength;
            }
            if (selected.Count == 0) return [];
            selected.Reverse();
            return selected;
        }
    }

    public void Clear()
    {
        lock (gate) entries.Clear();
    }

    private void PruneLocked(DateTimeOffset now)
    {
        entries.RemoveAll(entry => now - entry.Timestamp > maxAge);
    }

    private static string Normalize(string text, int maxChars)
    {
        string flattened = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (flattened.Length <= maxChars) return flattened;
        return flattened[..maxChars].TrimEnd();
    }

    private readonly record struct Entry(DateTimeOffset Timestamp, string Source, Dictionary<string, string> Translations);
}
