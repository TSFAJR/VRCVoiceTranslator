using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace VrcTranslator;

public sealed class ServiceException(string message) : Exception(message);
internal sealed class BailianConnectionException(string message, int status) : Exception(message)
{
    public bool CanRetry => status is not (400 or 401 or 403 or 404);
}

public readonly record struct RecognizedSentence(string Text, int? EndMilliseconds);

public sealed class BailianClient
{
    public const string Model = "qwen-audio-3.1-asr-flash-message";
    private const int FrameBytes = 3200;
    private readonly Func<Settings, CancellationToken, Task<WebSocket>> connect;
    private readonly TimeSpan startupTimeout;
    private readonly TimeSpan startupRetryAfter;
    private readonly TimeSpan finalHedgeAfter;
    private readonly Action<string>? log;

    public BailianClient(Func<Settings, CancellationToken, Task<WebSocket>>? connect = null, TimeSpan? startupTimeout = null,
        Action<string>? log = null, TimeSpan? startupRetryAfter = null, TimeSpan? finalHedgeAfter = null)
    {
        this.connect = connect ?? ConnectAsync;
        this.startupTimeout = startupTimeout ?? TimeSpan.FromSeconds(8);
        this.startupRetryAfter = startupRetryAfter ??
            (this.startupTimeout >= TimeSpan.FromSeconds(3) ? TimeSpan.FromMilliseconds(950) : Timeout.InfiniteTimeSpan);
        this.finalHedgeAfter = finalHedgeAfter ?? TimeSpan.FromMilliseconds(1250);
        this.log = log;
    }

    public async Task<string> RecognizeAsync(Settings settings, IAsyncEnumerable<byte[]> audio, CancellationToken cancellation,
        Action<int>? onCorrectionCount = null)
    {
        string original = await RecognizeCoreAsync(settings, audio, onSentence: null, onStarted: null, cancellation).ConfigureAwait(false);
        string corrected = settings.Terminology.Correct(original, out int count);
        onCorrectionCount?.Invoke(count);
        return corrected;
    }

    public async Task StreamSentencesAsync(Settings settings, IAsyncEnumerable<byte[]> audio,
        Action<RecognizedSentence> onSentence, CancellationToken cancellation, Action? onStarted = null) =>
        _ = await RecognizeCoreAsync(settings, audio, onSentence, onStarted, cancellation).ConfigureAwait(false);

    private async Task<string> RecognizeCoreAsync(Settings settings, IAsyncEnumerable<byte[]> audio,
        Action<RecognizedSentence>? onSentence, Action? onStarted, CancellationToken cancellation)
    {
        if (BailianEndpoints.ConfigurationError(settings) is { } error) throw new ServiceException(error);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        startup.CancelAfter(startupTimeout);
        var hotwords = settings.RecognitionHotwordsEnabled ? settings.RecognitionHotwords : null;
        bool incoming = onSentence is not null;
        string source = incoming ? "来话" : "麦克风";
        object payload = RunPayload(settings, incoming, hotwords);
        bool canHedgeFinal = !incoming && finalHedgeAfter > TimeSpan.Zero && finalHedgeAfter != Timeout.InfiniteTimeSpan;
        using var recordedPcm = canHedgeFinal ? new MemoryStream() : null;
        AttemptSession? primary = null;
        try
        {
            primary = await StartHedgingAttemptAsync(settings, payload, onSentence, source, lifetime.Token, startup.Token).ConfigureAwait(false);
            startup.CancelAfter(Timeout.InfiniteTimeSpan);
            if (log is not null)
            {
                int strong = hotwords?.Values.Count(weight => weight == RecognitionVocabulary.StrongWeight) ?? 0;
                string context = settings.Terminology.Context.Length > 0 ? "已附带" : "无";
                log($"{source}识别任务已启动 · 请求附带热词 {hotwords?.Count ?? 0} 条（加强 {strong} 条），上下文{context}。");
            }
            onStarted?.Invoke();

            primary.Sender = SendAudioAsync(primary.Socket!, primary.Id, audio, primary.Finishing, recordedPcm, primary.Scope.Token);
            var first = await Task.WhenAny(primary.Sender, primary.Receiver!).ConfigureAwait(false);
            if (first == primary.Sender)
            {
                await primary.Sender.ConfigureAwait(false);
                if (incoming)
                    return await primary.Receiver!.WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token).ConfigureAwait(false);
                if (!canHedgeFinal)
                    return await primary.Receiver!.ConfigureAwait(false);
                return await AwaitFinalWithHedgeAsync(primary, payload, settings,
                    recordedPcm!.GetBuffer().AsMemory(0, (int)recordedPcm.Length), lifetime.Token).ConfigureAwait(false);
            }
            string result = await primary.Receiver!.ConfigureAwait(false);
            await primary.Sender.ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && startup.IsCancellationRequested)
        {
            throw new ServiceException("百炼连接或任务启动超时。");
        }
        catch (BailianConnectionException exception) when (onSentence is null)
        { throw new ServiceException(exception.Message); }
        catch (TimeoutException) when (onSentence is not null)
        { throw new ServiceException("百炼未及时结束来话识别任务。"); }
        catch (WebSocketException exception) when (!cancellation.IsCancellationRequested)
        {
            throw new ServiceException($"百炼 WebSocket 失败（{exception.WebSocketErrorCode}{HttpStatus(exception)}）。");
        }
        catch (JsonException) { throw new ServiceException("百炼返回了无法解析的事件。"); }
        finally
        {
            lifetime.Cancel();
            if (primary is not null) await primary.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<AttemptSession> StartHedgingAttemptAsync(Settings settings, object payload,
        Action<RecognizedSentence>? onSentence, string source, CancellationToken lifetimeToken, CancellationToken startupToken)
    {
        var first = new AttemptSession(lifetimeToken);
        AttemptSession? second = null;
        AttemptSession? chosen = null;
        int winnerSlot = 0;
        bool Claim(AttemptSession attempt, int slot)
        {
            if (Interlocked.CompareExchange(ref winnerSlot, slot, 0) != 0) return false;
            Volatile.Write(ref attempt.Selected, 1);
            return true;
        }
        try
        {
            var firstTask = OpenAttemptAsync(first, payload, settings, onSentence, () => Claim(first, 1), startupToken);
            bool canHedge = startupRetryAfter > TimeSpan.Zero && startupRetryAfter < startupTimeout;
            if (!canHedge)
            {
                await firstTask.ConfigureAwait(false);
                return chosen = first;
            }

            using (var hedgeTimer = CancellationTokenSource.CreateLinkedTokenSource(startupToken))
            {
                var initial = await Task.WhenAny(firstTask, Task.Delay(startupRetryAfter, hedgeTimer.Token)).ConfigureAwait(false);
                hedgeTimer.Cancel();
                if (initial == firstTask)
                {
                    if (firstTask.IsCompletedSuccessfully) return chosen = first;
                    if (!CanRetryStartupFailure(firstTask.Exception?.InnerException, startupToken))
                        await firstTask.ConfigureAwait(false);
                }
            }

            log?.Invoke($"{source}识别启动较慢，正在重试连接。");
            second = new AttemptSession(lifetimeToken);
            var secondTask = OpenAttemptAsync(second, payload, settings, onSentence, () => Claim(second, 2), startupToken);
            if (firstTask.IsCompleted)
            {
                await secondTask.ConfigureAwait(false);
                return chosen = second;
            }

            var finished = await Task.WhenAny(firstTask, secondTask).WaitAsync(startupToken).ConfigureAwait(false);
            if (finished.IsCompletedSuccessfully)
            {
                chosen = finished == firstTask ? first : second;
                return chosen;
            }
            if (!CanRetryStartupFailure(finished.Exception?.InnerException, startupToken))
                await finished.ConfigureAwait(false);

            var remainingTask = finished == firstTask ? secondTask : firstTask;
            await remainingTask.WaitAsync(startupToken).ConfigureAwait(false);
            chosen = finished == firstTask ? second : first;
            return chosen;
        }
        finally
        {
            if (first != chosen) await first.DisposeAsync().ConfigureAwait(false);
            if (second is not null && second != chosen) await second.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool CanRetryStartupFailure(Exception? error, CancellationToken startupToken) =>
        !startupToken.IsCancellationRequested && error is WebSocketException or BailianConnectionException { CanRetry: true };

    private async Task OpenAttemptAsync(AttemptSession attempt, object payload, Settings settings,
        Action<RecognizedSentence>? onSentence, Func<bool> claimWinner, CancellationToken startupToken)
    {
        using var connectScope = CancellationTokenSource.CreateLinkedTokenSource(startupToken, attempt.Scope.Token);
        attempt.Socket = await connect(settings, connectScope.Token).ConfigureAwait(false);
        await SendJsonAsync(attempt.Socket, "run-task", attempt.Id, payload, connectScope.Token).ConfigureAwait(false);
        Action<RecognizedSentence>? gated = onSentence is null ? null : sentence =>
        {
            if (Volatile.Read(ref attempt.Selected) != 0) onSentence(sentence);
        };
        attempt.Receiver = ReceiveResultsAsync(attempt.Socket, attempt.Id, attempt.Ready, attempt.Finishing.Task, gated, claimWinner, attempt.Scope.Token);
        var startedOrEnded = await Task.WhenAny(attempt.Ready.Task, attempt.Receiver).WaitAsync(connectScope.Token).ConfigureAwait(false);
        if (startedOrEnded == attempt.Receiver) _ = await attempt.Receiver.ConfigureAwait(false);
    }

    private async Task<string> AwaitFinalWithHedgeAsync(AttemptSession primary, object payload, Settings settings,
        ReadOnlyMemory<byte> pcm, CancellationToken lifetimeToken)
    {
        using (var hedgeTimer = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken))
        {
            var settled = await Task.WhenAny(primary.Receiver!, Task.Delay(finalHedgeAfter, hedgeTimer.Token)).ConfigureAwait(false);
            hedgeTimer.Cancel();
            if (settled == primary.Receiver)
            {
                if (primary.Receiver!.IsCompletedSuccessfully || lifetimeToken.IsCancellationRequested ||
                    primary.Receiver.Exception?.InnerException is not WebSocketException)
                {
                    return await primary.Receiver.ConfigureAwait(false);
                }
            }
        }

        log?.Invoke("麦克风识别等待结果较慢，已并发发起备用识别。");
        await using var backup = new AttemptSession(lifetimeToken);
        var backupTask = RunReplayAttemptAsync(backup, payload, settings, pcm, lifetimeToken);
        if (primary.Receiver!.IsCompleted)
            return await backupTask.ConfigureAwait(false);

        var firstDone = await Task.WhenAny(primary.Receiver, backupTask).ConfigureAwait(false);
        if (firstDone.IsCompletedSuccessfully)
        {
            if (firstDone == backupTask) log?.Invoke("备用识别已率先返回结果。");
            return await firstDone.ConfigureAwait(false);
        }
        var other = firstDone == primary.Receiver ? backupTask : primary.Receiver;
        if (firstDone == backupTask && other == primary.Receiver) return await primary.Receiver.ConfigureAwait(false);
        string fallback = await backupTask.ConfigureAwait(false);
        log?.Invoke("备用识别已率先返回结果。");
        return fallback;
    }

    private async Task<string> RunReplayAttemptAsync(AttemptSession backup, object payload, Settings settings,
        ReadOnlyMemory<byte> pcm, CancellationToken lifetimeToken)
    {
        using var replayStartup = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, backup.Scope.Token);
        replayStartup.CancelAfter(startupTimeout);
        await OpenAttemptAsync(backup, payload, settings, onSentence: null, static () => true, replayStartup.Token).ConfigureAwait(false);
        replayStartup.CancelAfter(Timeout.InfiniteTimeSpan);
        for (int offset = 0; offset < pcm.Length; offset += FrameBytes)
        {
            int size = Math.Min(FrameBytes, pcm.Length - offset);
            await backup.Socket!.SendAsync(pcm.Slice(offset, size), WebSocketMessageType.Binary, true, backup.Scope.Token).ConfigureAwait(false);
        }
        backup.Finishing.TrySetResult();
        await SendJsonAsync(backup.Socket!, "finish-task", backup.Id, new { input = new { } }, backup.Scope.Token).ConfigureAwait(false);
        return await backup.Receiver!.ConfigureAwait(false);
    }

    private sealed class AttemptSession(CancellationToken parent) : IAsyncDisposable
    {
        public readonly CancellationTokenSource Scope = CancellationTokenSource.CreateLinkedTokenSource(parent);
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly string Id = Guid.NewGuid().ToString();
        public WebSocket? Socket;
        public Task<string>? Receiver;
        public Task? Sender;
        public int Selected;

        public async ValueTask DisposeAsync()
        {
            Scope.Cancel();
            Socket?.Abort();
            await ObserveAsync(Sender).ConfigureAwait(false);
            await ObserveAsync(Receiver).ConfigureAwait(false);
            Socket?.Dispose();
            Scope.Dispose();
        }
    }

    internal static string HttpStatus(WebSocketException exception)
    {
        if (exception.InnerException is HttpRequestException { StatusCode: { } status }) return $" / HTTP {(int)status}";
        return "";
    }

    internal static async Task<WebSocket> ConnectAsync(Settings settings, CancellationToken cancellation)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Authorization", $"Bearer {settings.BailianApiKey}");
            socket.Options.CollectHttpResponseDetails = true;
            await socket.ConnectAsync(BailianEndpoints.Audio(settings), cancellation).ConfigureAwait(false);
            return socket;
        }
        catch (WebSocketException) when ((int)socket.HttpStatusCode > 0)
        {
            int status = (int)socket.HttpStatusCode;
            socket.Dispose();
            throw new BailianConnectionException($"百炼握手失败（HTTP {status}）。", status);
        }
        catch { socket.Dispose(); throw; }
    }

    private static object RunPayload(Settings settings, bool incoming, IReadOnlyDictionary<string, int>? hotwords)
    {
        var parameters = new Dictionary<string, object>
        {
            ["format"] = "pcm", ["sample_rate"] = 16000,
            ["vad_model"] = incoming ? "far_field_meeting_16k" : "near_meeting_16k",
            ["heartbeat"] = true,
            ["disfluency_removal_enabled"] = false, ["intermediate_result_enabled"] = false
        };
        if (incoming)
        {
            parameters["max_sentence_silence"] = settings.IncomingSentenceSilenceMs;
            if (settings.IncomingStrongerNoiseFilter) parameters["speech_noise_threshold"] = 0.1;
        }
        string? hint = settings.SourceLanguage switch
        {
            SourceLanguage.Chinese => "zh", SourceLanguage.English => "en",
            SourceLanguage.Japanese => "ja", SourceLanguage.Korean => "ko", _ => null
        };
        if (hint is not null) parameters["language_hints"] = new[] { hint };
        if (hotwords is { Count: > 0 }) parameters["vocabulary"] = hotwords;
        string context = settings.Terminology.Context;
        object input = context.Length == 0 ? new { } : new
        {
            context = new[] { new { role = "user", content = new[] { new { type = "input_text", text = context } } } }
        };
        return new { task_group = "audio", task = "asr", function = "recognition", model = Model, parameters, input };
    }

    internal static Task SendJsonAsync(WebSocket socket, string action, string id, object payload, CancellationToken cancellation)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { header = new { action, task_id = id, streaming = "duplex" }, payload });
        return socket.SendAsync(new ArraySegment<byte>(json), WebSocketMessageType.Text, true, cancellation);
    }

    private static async Task SendAudioAsync(WebSocket socket, string id, IAsyncEnumerable<byte[]> audio,
        TaskCompletionSource finishing, MemoryStream? recordedPcm, CancellationToken cancellation)
    {
        var frame = new byte[FrameBytes];
        int used = 0;
        await foreach (byte[] chunk in audio.WithCancellation(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            recordedPcm?.Write(chunk, 0, chunk.Length);
            int offset = 0;
            while (offset < chunk.Length)
            {
                int count = Math.Min(chunk.Length - offset, frame.Length - used);
                Buffer.BlockCopy(chunk, offset, frame, used, count);
                offset += count;
                used += count;
                if (used < frame.Length) continue;
                await socket.SendAsync(new ArraySegment<byte>(frame), WebSocketMessageType.Binary, true, cancellation).ConfigureAwait(false);
                used = 0;
            }
        }
        if (used > 0)
            await socket.SendAsync(new ArraySegment<byte>(frame, 0, used), WebSocketMessageType.Binary, true, cancellation).ConfigureAwait(false);
        finishing.TrySetResult();
        await SendJsonAsync(socket, "finish-task", id, new { input = new { } }, cancellation).ConfigureAwait(false);
    }

    private static async Task<string> ReceiveResultsAsync(WebSocket socket, string id, TaskCompletionSource ready,
        Task finishing, Action<RecognizedSentence>? onSentence, Func<bool> claimWinner, CancellationToken cancellation)
    {
        var sentences = onSentence is null ? new SortedDictionary<int, string>() : null;
        int lastReported = 0;
        var bytes = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            var frame = await socket.ReceiveAsync(new ArraySegment<byte>(bytes), cancellation).ConfigureAwait(false);
            if (frame.MessageType != WebSocketMessageType.Text)
                throw new ServiceException("百炼连接提前关闭或返回了非文本事件。");
            message.Write(bytes, 0, frame.Count);
            if (message.Length > 1024 * 1024) throw new ServiceException("百炼事件过大。");
            if (!frame.EndOfMessage) continue;

            using var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            message.SetLength(0);
            if (!Property(json.RootElement, "header", out var header) ||
                !Text(header, "task_id", out var taskId) || taskId != id || !Text(header, "event", out var type)) continue;
            switch (type)
            {
                case "task-started":
                    if (claimWinner()) ready.TrySetResult();
                    break;
                case "task-failed":
                    Text(header, "error_code", out var code);
                    throw new ServiceException($"百炼识别失败（{SafeCode(code)}）。");
                case "result-generated":
                    if (Property(json.RootElement, "payload", out var payload) &&
                        Property(payload, "output", out var output) && Property(output, "sentence", out var sentence) &&
                        !True(sentence, "heartbeat") && True(sentence, "sentence_end") &&
                        Property(sentence, "sentence_id", out var number) && number.ValueKind == JsonValueKind.Number &&
                        number.TryGetInt32(out int index) && index > 0 && Text(sentence, "text", out var content) &&
                        !string.IsNullOrWhiteSpace(content))
                    {
                        if (sentences is not null) sentences[index] = content.Trim();
                        else if (index > lastReported)
                        {
                            lastReported = index;
                            int? end = Property(sentence, "end_time", out var timestamp) &&
                                timestamp.ValueKind == JsonValueKind.Number && timestamp.TryGetInt32(out int milliseconds) &&
                                milliseconds >= 0 ? milliseconds : null;
                            onSentence!(new(content.Trim(), end));
                        }
                    }
                    break;
                case "task-finished":
                    if (!finishing.IsCompleted) throw new ServiceException("百炼任务在提交前结束。");
                    return sentences is null ? "" : JoinSentences(sentences.Values);
            }
        }
    }

    private static string JoinSentences(IEnumerable<string> sentences)
    {
        var text = new StringBuilder();
        foreach (string sentence in sentences)
        {
            if (text.Length > 0 && !IsEastAsian(text[^1]) && !IsEastAsian(sentence[0])) text.Append(' ');
            text.Append(sentence);
        }
        return text.ToString();
    }

    private static bool IsEastAsian(char ch) => ch is >= '\u2E80' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7AF' or >= '\uFF00' and <= '\uFFEF';

    internal static bool Property(JsonElement element, string name, out JsonElement child)
    {
        child = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out child);
    }

    internal static bool Text(JsonElement element, string name, out string value)
    {
        value = "";
        if (!Property(element, name, out var child) || child.ValueKind != JsonValueKind.String) return false;
        value = child.GetString()!;
        return true;
    }

    private static bool True(JsonElement element, string name) => Property(element, name, out var child) && child.ValueKind == JsonValueKind.True;

    internal static string SafeCode(string code) => code.Length is > 0 and <= 64 &&
        code.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') ? code : "未知错误";

    private static async Task ObserveAsync(Task? task)
    {
        if (task is null) return;
        try { await task.ConfigureAwait(false); }
        catch (Exception) { /* The primary protocol failure is propagated by RecognizeAsync. */ }
    }
}
