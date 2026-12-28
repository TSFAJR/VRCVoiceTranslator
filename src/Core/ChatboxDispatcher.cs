namespace VrcTranslator;

public readonly record struct ChatboxDispatchItem(string Text, int Port, int ChunkIndex, int ChunkTotal);

public sealed class ChatboxDispatcher(TimeSpan? minInterval = null)
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(1500);

    private readonly TimeSpan interval = minInterval ?? DefaultInterval;
    private readonly Queue<ChatboxDispatchItem> queue = new();
    private TimeSpan? lastSentAt;

    public int PendingCount => queue.Count;

    public int Enqueue(IReadOnlyList<string> chunks, int port, bool replaceQueued = true)
    {
        var valid = chunks.Where(chunk => !string.IsNullOrWhiteSpace(chunk)).ToArray();
        if (valid.Length == 0) return 0;
        if (replaceQueued) queue.Clear();
        for (int i = 0; i < valid.Length; i++)
            queue.Enqueue(new(valid[i], port, i + 1, valid.Length));
        return valid.Length;
    }

    public bool TryDequeueReady(TimeSpan now, out ChatboxDispatchItem item)
    {
        if (queue.Count == 0 || (lastSentAt is { } last && now - last < interval))
        {
            item = default;
            return false;
        }
        item = queue.Dequeue();
        lastSentAt = now;
        return true;
    }

    public void Clear() => queue.Clear();
}
