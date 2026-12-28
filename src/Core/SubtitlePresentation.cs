namespace VrcTranslator;

public sealed record SubtitleDisplayLine(string Text, bool IsMuted = false);

public sealed record SubtitleDisplay(IReadOnlyList<SubtitleDisplayLine> Lines)
{
    public static SubtitleDisplay Empty { get; } = new([]);
    public bool IsEmpty => Lines.Count == 0;
    public string CombinedText => Lines.Count == 0 ? "" : string.Join('\n', Lines.Select(line => line.Text));

    public bool ContentEquals(SubtitleDisplay? other)
    {
        if (other is null || Lines.Count != other.Lines.Count) return false;
        for (int i = 0; i < Lines.Count; i++)
            if (Lines[i] != other.Lines[i]) return false;
        return true;
    }
}

public sealed class SubtitlePresentation
{
    public const int MaxIncomingSentences = 3;
    private const int MaxIncomingCombinedChars = 180;

    private readonly List<IncomingCaption> incoming = [];
    private string? translations;
    private string? original;
    private TimeSpan? shownUntil;
    private TimeSpan? firstShowDeadline;

    public void Replace(VoiceResult result, TimeSpan? firstShowDeadline = null)
    {
        if (result.Translations.Count == 0) { ClearOutgoing(); return; }
        translations = Text(result, showOriginal: false);
        original = result.Original;
        shownUntil = null;
        this.firstShowDeadline = firstShowDeadline;
    }

    public void ReplaceIncoming(string text, TimeSpan readyAt, double seconds, long recognizedAt)
    {
        text = text.Trim().ReplaceLineEndings("\n");
        if (text.Length == 0) return;

        PruneIncoming(readyAt);
        incoming.Add(new("对方：" + text, readyAt + TimeSpan.FromSeconds(seconds), recognizedAt));
        int totalChars = 0;
        foreach (var entry in incoming) totalChars += entry.Text.Length;
        while (incoming.Count > MaxIncomingSentences || (incoming.Count > 1 && totalChars > MaxIncomingCombinedChars))
        {
            totalChars -= incoming[0].Text.Length;
            incoming.RemoveAt(0);
        }
    }

    public long? MarkShown(TimeSpan now, double seconds)
    {
        if (translations is not null)
        {
            firstShowDeadline = null;
            shownUntil ??= now + TimeSpan.FromSeconds(seconds);
            return null;
        }

        PruneIncoming(now);
        long? latestRecognizedAt = null;
        for (int i = 0; i < incoming.Count; i++)
        {
            if (incoming[i].RecognizedAt is not long recognizedAt) continue;
            incoming[i] = incoming[i] with { RecognizedAt = null };
            latestRecognizedAt = recognizedAt;
        }
        return latestRecognizedAt;
    }

    public SubtitleDisplay DisplayAt(TimeSpan now, bool showOriginal)
    {
        if (now >= shownUntil || now >= firstShowDeadline) ClearOutgoing();
        PruneIncoming(now);

        if (translations is not null)
        {
            if (!showOriginal || string.IsNullOrEmpty(original))
                return new([new(translations)]);
            return new([new(original, IsMuted: true), new(translations)]);
        }

        if (incoming.Count == 0) return SubtitleDisplay.Empty;
        var lines = new SubtitleDisplayLine[incoming.Count];
        for (int i = 0; i < incoming.Count; i++)
            lines[i] = new(incoming[i].Text, IsMuted: i < incoming.Count - 1);
        return new(lines);
    }

    public string? TextAt(TimeSpan now, SubtitleSettings settings)
    {
        if (!settings.Enabled) { Clear(); return null; }
        var display = DisplayAt(now, settings.ShowOriginal);
        return display.IsEmpty ? null : display.CombinedText;
    }

    public void Clear()
    {
        ClearOutgoing();
        ClearIncoming();
    }

    public void ClearIncoming() => incoming.Clear();

    public void ClearOutgoing()
    {
        translations = null;
        original = null;
        shownUntil = null;
        firstShowDeadline = null;
    }

    private void PruneIncoming(TimeSpan now)
    {
        for (int i = incoming.Count - 1; i >= 0; i--)
            if (now >= incoming[i].ExpiresAt) incoming.RemoveAt(i);
    }

    private readonly record struct IncomingCaption(string Text, TimeSpan ExpiresAt, long? RecognizedAt);

    public static string Text(VoiceResult result, bool showOriginal)
    {
        var lines = result.Translations.Select(item => item.Text);
        if (showOriginal) lines = lines.Prepend(result.Original);
        return string.Join('\n', lines);
    }
}
