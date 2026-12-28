using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VrcTranslator;

public static class Chatbox
{
    public const int MaxCharacters = 144;
    public const int MaxLines = 9;
    public const int MaxSplitChunks = 4;
    private const int EstimatedColumnsPerLine = 30;
    public static VoiceResult Example { get; } = new("今晚要不要一起去看海？",
        [new("EN-US", "Want to go see the ocean together tonight?"), new("JA", "今夜、一緒に海を見に行かない？")]);

    public static string Format(VoiceResult result) => Format(result, ChatboxContentMode.Bilingual);

    public static string Format(VoiceResult result, ChatboxContentMode mode)
    {
        string[] lines = BuildVoiceLines(result, mode);
        return FormatLines(lines);
    }

    public static IReadOnlyList<string> FormatChunks(VoiceResult result,
        ChatboxContentMode mode = ChatboxContentMode.Bilingual, bool splitLong = false)
    {
        string[] lines = BuildVoiceLines(result, mode);
        return FormatLinesToChunks(lines, splitLong);
    }

    public static string NormalizeManualText(string text) => text.ReplaceLineEndings("\n").Replace("\0", "").Trim();

    public static string FormatManual(string text, IReadOnlyList<Translation>? translations = null) =>
        FormatManual(text, translations, ChatboxContentMode.Bilingual);

    public static string FormatManual(string text, IReadOnlyList<Translation>? translations, ChatboxContentMode mode)
    {
        string[] lines = BuildManualLines(text, translations, mode, preserveAllOriginalLines: false);
        return FormatLines(lines);
    }

    public static IReadOnlyList<string> FormatManualChunks(string text, IReadOnlyList<Translation>? translations = null,
        ChatboxContentMode mode = ChatboxContentMode.Bilingual, bool splitLong = false)
    {
        string[] lines = BuildManualLines(text, translations, mode, preserveAllOriginalLines: splitLong);
        return FormatLinesToChunks(lines, splitLong);
    }

    private static string[] BuildVoiceLines(VoiceResult result, ChatboxContentMode mode)
    {
        IEnumerable<string> raw = mode switch
        {
            ChatboxContentMode.TranslationOnly => result.Translations.Select(item => item.Text),
            ChatboxContentMode.OriginalOnly => [result.Original],
            _ => new[] { result.Original }.Concat(result.Translations.Select(item => item.Text))
        };
        return raw.Select(Flatten).Where(line => line.Length > 0).ToArray();
    }

    private static string[] BuildManualLines(string text, IReadOnlyList<Translation>? translations,
        ChatboxContentMode mode, bool preserveAllOriginalLines)
    {
        string original = NormalizeManualText(text);
        if (mode == ChatboxContentMode.TranslationOnly)
        {
            return (translations ?? []).Select(item => Flatten(item.Text))
                .Where(line => line.Length > 0).ToArray();
        }
        if (original.Length == 0) return [];
        if (mode == ChatboxContentMode.OriginalOnly)
            return original.Split('\n');

        var translatedLines = (translations ?? []).Select(item => Flatten(item.Text))
            .Where(line => line.Length > 0).ToArray();
        if (!preserveAllOriginalLines)
        {
            translatedLines = translatedLines.Take(MaxLines - 1).ToArray();
            if (translatedLines.Length == 0) return original.Split('\n').Take(MaxLines).ToArray();
            int originalLineLimit = MaxLines - translatedLines.Length;
            // Retain room for translated lines, folding excess original line breaks into the last original line.
            string[] originalLines = original.Split('\n', originalLineLimit);
            if (originalLines[^1].Contains('\n')) originalLines[^1] = Flatten(originalLines[^1]);
            return [.. originalLines, .. translatedLines];
        }
        return [.. original.Split('\n'), .. translatedLines];
    }

    private static IReadOnlyList<string> FormatLinesToChunks(string[] lines, bool splitLong)
    {
        if (lines.Length == 0) return [];
        if (!splitLong)
        {
            string formatted = FormatLines(lines.Take(MaxLines).ToArray());
            return formatted.Length == 0 ? [] : [formatted];
        }
        if (FitsSingleChunk(lines))
            return [string.Join('\n', lines)];

        var segments = new Queue<string>(lines);
        var chunks = new List<string>(MaxSplitChunks);
        while (segments.Count > 0 && chunks.Count < MaxSplitChunks)
        {
            bool isLastChunk = chunks.Count == MaxSplitChunks - 1;
            if (isLastChunk)
            {
                var remaining = segments.ToArray();
                segments.Clear();
                if (FitsSingleChunk(remaining))
                {
                    chunks.Add(string.Join('\n', remaining));
                }
                else
                {
                    string capped = FormatLines(remaining.Take(MaxLines).ToArray());
                    if (remaining.Length > MaxLines && !capped.EndsWith('…'))
                        capped = EnsureEllipsis(capped);
                    if (capped.Length > 0) chunks.Add(capped);
                }
                break;
            }

            var current = new List<string>();
            int usedChars = 0;
            int usedRows = 0;
            while (segments.Count > 0)
            {
                string next = segments.Peek();
                int separator = current.Count == 0 ? 0 : 1;
                int rows = EstimatedRows(next);
                if (usedChars + separator + next.Length <= MaxCharacters && usedRows + rows <= MaxLines)
                {
                    segments.Dequeue();
                    current.Add(next);
                    usedChars += separator + next.Length;
                    usedRows += rows;
                    continue;
                }
                if (current.Count > 0) break;

                // Single line exceeds one chunk: split cleanly on word/punctuation/grapheme boundaries.
                var (head, tail) = SplitSingleLine(next, MaxCharacters, MaxLines * EstimatedColumnsPerLine);
                segments.Dequeue();
                current.Add(head);
                if (tail.Length > 0)
                {
                    var rest = new Queue<string>(segments.Count + 1);
                    rest.Enqueue(tail);
                    while (segments.Count > 0) rest.Enqueue(segments.Dequeue());
                    segments = rest;
                }
                break;
            }
            if (current.Count > 0) chunks.Add(string.Join('\n', current));
        }
        return chunks;
    }

    private static bool FitsSingleChunk(string[] lines)
    {
        if (lines.Length == 0 || lines.Length > MaxLines) return false;
        int totalChars = lines.Length - 1;
        int totalRows = 0;
        foreach (string line in lines)
        {
            totalChars += line.Length;
            totalRows += EstimatedRows(line);
            if (totalChars > MaxCharacters || totalRows > MaxLines) return false;
        }
        return true;
    }

    private static (string Head, string Tail) SplitSingleLine(string line, int maxChars, int maxColumns)
    {
        int end = 0;
        int boundary = 0;
        int width = 0;
        var elements = StringInfo.GetTextElementEnumerator(line);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            int next = elements.ElementIndex + element.Length;
            if (element == " " && elements.ElementIndex > 0) boundary = elements.ElementIndex;
            int nextWidth = width + ColumnWidth(element);
            if (next > maxChars || nextWidth > maxColumns) break;
            width = nextWidth;
            if (char.IsPunctuation(element, 0)) boundary = next;
            end = next;
        }
        if (end == 0)
        {
            elements = StringInfo.GetTextElementEnumerator(line);
            if (elements.MoveNext()) end = elements.GetTextElement().Length;
            else return ("", "");
        }
        if (boundary > 0 && boundary >= end * 2 / 3) end = boundary;
        return (line[..end].TrimEnd(), line[end..].TrimStart());
    }

    private static string EnsureEllipsis(string text)
    {
        if (text.Length == 0) return "…";
        string[] lines = text.Split('\n');
        int last = lines.Length - 1;
        int otherRows = 0;
        for (int i = 0; i < last; i++) otherRows += EstimatedRows(lines[i]);
        if (text.Length < MaxCharacters)
        {
            string candidate = lines[last] + '…';
            if (otherRows + EstimatedRows(candidate) <= MaxLines)
            {
                lines[last] = candidate;
                return string.Join('\n', lines);
            }
        }
        var elements = StringInfo.GetTextElementEnumerator(lines[last]);
        int lastStart = 0;
        while (elements.MoveNext()) lastStart = elements.ElementIndex;
        lines[last] = lines[last][..lastStart].TrimEnd() + '…';
        return string.Join('\n', lines);
    }

    private static string FormatLines(string[] lines)
    {
        if (lines.Length == 0) return "";
        if (lines.Length > MaxLines) lines = lines[..MaxLines];

        int remaining = MaxCharacters - (lines.Length - 1);
        var budgets = new int[lines.Length];
        while (remaining > 0)
        {
            bool assigned = false;
            for (int i = 0; i < lines.Length && remaining > 0; i++)
            {
                if (budgets[i] == lines[i].Length) continue;
                budgets[i]++;
                remaining--;
                assigned = true;
            }
            if (!assigned) break;
        }
        // Reserve one visible row per explicit line before allocating space for wrapping.
        // SteamVR/VRChat can render different font metrics, so this is a conservative estimate.
        var desiredRows = lines.Select((line, i) =>
            Math.Max(1, (EstimatedWidth(Truncate(line, budgets[i], int.MaxValue)) + EstimatedColumnsPerLine - 1) / EstimatedColumnsPerLine)).ToArray();
        var rows = Enumerable.Repeat(1, lines.Length).ToArray();
        int unusedRows = MaxLines - lines.Length;
        while (unusedRows > 0)
        {
            bool assigned = false;
            for (int i = 0; i < rows.Length && unusedRows > 0; i++)
            {
                if (rows[i] == desiredRows[i]) continue;
                rows[i]++;
                unusedRows--;
                assigned = true;
            }
            if (!assigned) break;
        }
        return string.Join('\n', lines.Select((line, index) => Truncate(line, budgets[index], rows[index] * EstimatedColumnsPerLine)));
    }

    private static string Flatten(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Select(word => word.Replace("\0", "")).Where(word => word.Length != 0));

    private static string Truncate(string line, int budget, int columns)
    {
        if (line.Length <= budget && EstimatedWidth(line) <= columns) return line;
        int end = 0;
        int boundary = 0;
        int width = 0;
        var elements = StringInfo.GetTextElementEnumerator(line);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            int next = elements.ElementIndex + element.Length;
            if (element == " " && elements.ElementIndex > 0) boundary = elements.ElementIndex;
            width += ColumnWidth(element);
            if (next >= budget || width >= columns) break;
            if (char.IsPunctuation(element, 0)) boundary = next;
            end = next;
        }
        if (boundary > 0 && boundary >= end * 2 / 3) end = boundary;
        return line[..end].TrimEnd() + '…';
    }

    private static int EstimatedRows(string line) =>
        Math.Max(1, (EstimatedWidth(line) + EstimatedColumnsPerLine - 1) / EstimatedColumnsPerLine);

    private static int EstimatedWidth(string value)
    {
        int width = 0;
        var elements = StringInfo.GetTextElementEnumerator(value);
        while (elements.MoveNext()) width += ColumnWidth(elements.GetTextElement());
        return width;
    }

    private static int ColumnWidth(string element) => element[0] is >= '\u2E80' and <= '\uD7AF' or >= '\uF900' and <= '\uFAFF' or
        >= '\uFF01' and <= '\uFF60' || char.IsHighSurrogate(element[0]) ? 2 : 1;

    public static byte[] Encode(string text)
    {
        using var packet = new MemoryStream();
        WriteString(packet, "/chatbox/input");
        WriteString(packet, ",sTF");
        WriteString(packet, text);
        return packet.ToArray();
    }

    private static void WriteString(Stream packet, string value)
    {
        byte[] data = Encoding.UTF8.GetBytes(value);
        packet.Write(data);
        int padding = 4 - data.Length % 4;
        for (int i = 0; i < padding; i++) packet.WriteByte(0);
    }

    public static void Send(string text, int port)
    {
        using var socket = new UdpClient(AddressFamily.InterNetwork);
        byte[] packet = Encode(text);
        socket.Send(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, port));
    }
}
