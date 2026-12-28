using System.Text;

namespace VrcTranslator;

public sealed class ActivityLog
{
    public const long DefaultMaxFileBytes = 512 * 1024;
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(7);
    public const int DefaultMaxHistoryChars = 64 * 1024;
    private const int MaxEntryChars = 4096;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object guard = new();
    private readonly string path;
    private readonly string oldPath;
    private readonly long maxFileBytes;
    private readonly TimeSpan maxAge;
    private readonly int maxHistoryChars;
    private readonly Func<DateTimeOffset> clock;

    public ActivityLog(string path, long maxFileBytes = DefaultMaxFileBytes, TimeSpan? maxAge = null,
        int maxHistoryChars = DefaultMaxHistoryChars, Func<DateTimeOffset>? clock = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("日志路径不能为空。", nameof(path));
        if (maxFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        if (maxHistoryChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxHistoryChars));

        this.path = path;
        oldPath = path + ".old";
        this.maxFileBytes = maxFileBytes;
        this.maxAge = maxAge ?? DefaultMaxAge;
        this.maxHistoryChars = maxHistoryChars;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        Cleanup();
    }

    public void Cleanup()
    {
        lock (guard)
        {
            CleanupLocked(clock());
        }
    }

    public string ReadHistory()
    {
        lock (guard)
        {
            CleanupLocked(clock());
            long maxReadBytes = Math.Max(1024L, (long)maxHistoryChars * 4);
            string previous = ReadTail(oldPath, maxReadBytes);
            string current = ReadTail(path, maxReadBytes);
            string combined = previous.Length > 0 && current.Length > 0 && !previous.EndsWith('\n')
                ? previous + Environment.NewLine + current
                : previous + current;

            if (combined.Length <= maxHistoryChars) return combined;
            int cut = combined.Length - maxHistoryChars;
            int newline = combined.IndexOf('\n', cut);
            if (newline >= 0 && newline + 1 < combined.Length) return combined[(newline + 1)..];
            return combined[cut..];
        }
    }

    public void Write(string message)
    {
        lock (guard)
        {
            try
            {
                var now = clock();
                string normalized = (message ?? "").ReplaceLineEndings(" ");
                if (normalized.Length > MaxEntryChars) normalized = normalized[..MaxEntryChars] + '…';
                string entry = $"{now.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff zzz}  {normalized}{Environment.NewLine}";
                int entryBytes = Utf8NoBom.GetByteCount(entry);

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                CleanupExpiredLocked(oldPath, now);
                if (File.Exists(path))
                {
                    if (IsExpired(path, now))
                    {
                        TryDelete(path);
                    }
                    else if (new FileInfo(path).Length + entryBytes > maxFileBytes)
                    {
                        File.Move(path, oldPath, overwrite: true);
                    }
                }
                File.AppendAllText(path, entry, Utf8NoBom);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Log write failed: 0x{error.HResult:X8}");
            }
        }
    }

    public void Clear()
    {
        lock (guard)
        {
            TryDelete(oldPath);
            TryDelete(path);
        }
    }

    private void CleanupLocked(DateTimeOffset now)
    {
        try
        {
            if (File.Exists(oldPath))
            {
                if (IsExpired(oldPath, now) || new FileInfo(oldPath).Length > maxFileBytes * 2)
                    TryDelete(oldPath);
            }
            if (File.Exists(path))
            {
                if (IsExpired(path, now))
                    TryDelete(path);
                else if (new FileInfo(path).Length > maxFileBytes)
                    File.Move(path, oldPath, overwrite: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void CleanupExpiredLocked(string file, DateTimeOffset now)
    {
        if (File.Exists(file) && IsExpired(file, now)) TryDelete(file);
    }

    private bool IsExpired(string file, DateTimeOffset now) =>
        now - new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero) > maxAge;

    private static string ReadTail(string file, long maxBytes)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length == 0) return "";
            bool truncated = stream.Length > maxBytes;
            if (truncated) stream.Seek(-maxBytes, SeekOrigin.End);
            using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: !truncated);
            string text = reader.ReadToEnd();
            if (!truncated) return text;
            int newline = text.IndexOf('\n');
            return newline >= 0 && newline + 1 < text.Length ? text[(newline + 1)..] : text;
        }
        catch (FileNotFoundException) { return ""; }
        catch (DirectoryNotFoundException) { return ""; }
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
