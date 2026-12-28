using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VrcTranslator;

public enum VrBindingMode { Chord, TwoActions }
public enum SourceLanguage { Chinese, English, Japanese, Korean, Auto }
public enum AppearanceMode { System, Light, Dark }
public sealed record WindowLayout(int Width, int Height, bool Maximized = false);

public enum TranslationProvider
{
    DeepL,
    [JsonStringEnumMemberName("qwen-mt-flash")] QwenMtFlash,
    [JsonStringEnumMemberName("qwen-mt-lite")] QwenMtLite
}

public enum ChatboxContentMode { Bilingual, TranslationOnly, OriginalOnly }

public sealed record Settings
{
    public const int MinIncomingSentenceSilenceMs = 200;
    public const int MaxIncomingSentenceSilenceMs = 6000;
    public AppearanceMode Appearance { get; init; } = AppearanceMode.System;
    public WindowLayout? Window { get; init; }
    public string? MicrophoneId { get; init; }
    public string? IncomingPlaybackDeviceId { get; init; }
    public bool IncomingStrongerNoiseFilter { get; init; }
    public int IncomingSentenceSilenceMs { get; init; } = 300;
    public int KeyboardVirtualKey { get; init; } = 0x77;
    public VrBindingMode VrBinding { get; init; } = VrBindingMode.Chord;
    public bool LaunchWithSteamVr { get; init; }
    public bool AutoCheckUpdates { get; init; } = true;
    public bool ExperimentalVrInputOverride { get; init; }
    public int MaxRecordingSeconds { get; init; } = 12;
    public string BailianWorkspaceId { get; init; } = "";
    public BailianRegion BailianRegion { get; init; }
    public string BailianApiKey { get; init; } = "";
    public string DeepLApiKey { get; init; } = "";
    public TranslationProvider TranslationProvider { get; init; }
    public SourceLanguage SourceLanguage { get; init; } = SourceLanguage.Chinese;
    public bool RecognitionHotwordsEnabled { get; init; } = true;
    public IReadOnlyDictionary<string, int> RecognitionHotwords { get; init; } = new Dictionary<string, int>();
    public TerminologySettings Terminology { get; init; } = TerminologySettings.Empty;
    public string[] TargetLanguages { get; init; } = ["EN-US", "JA"];
    public bool ChatboxEnabled { get; init; } = true;
    public ChatboxContentMode ChatboxMode { get; init; } = ChatboxContentMode.Bilingual;
    public bool ChatboxSplitLongMessages { get; init; } = true;
    public int OscPort { get; init; } = 9000;
    public SubtitleSettings Subtitles { get; init; } = new();
    public DesktopSubtitleSettings DesktopSubtitles { get; init; } = new();
    public SpeechSettings Speech { get; init; } = new();

    public Settings Validate()
    {
        if (!Enum.IsDefined(Appearance)) throw new FormatException("界面外观设置无效。");
        if (KeyboardVirtualKey is < 0x08 or > 0xFE) throw new FormatException("键盘虚拟键码超出范围。");
        if (!Enum.IsDefined(VrBinding) || !Enum.IsDefined(SourceLanguage)) throw new FormatException("输入模式或语音语言无效。");
        if (!Enum.IsDefined(BailianRegion) || !Enum.IsDefined(TranslationProvider)) throw new FormatException("百炼地域或翻译服务无效。");
        if (!Enum.IsDefined(ChatboxMode)) throw new FormatException("Chatbox 发送内容模式无效。");
        if (IncomingSentenceSilenceMs is < MinIncomingSentenceSilenceMs or > MaxIncomingSentenceSilenceMs)
            throw new FormatException($"来话断句间隔应为 {MinIncomingSentenceSilenceMs}–{MaxIncomingSentenceSilenceMs} 毫秒。");
        if (MaxRecordingSeconds is < 1 or > 60) throw new FormatException("录音上限应为 1–60 秒。");
        if (OscPort is < 1 or > 65535) throw new FormatException("OSC 端口应为 1–65535。");
        if (BailianWorkspaceId is null || BailianApiKey is null || DeepLApiKey is null || TargetLanguages is null || Subtitles is null || DesktopSubtitles is null || Speech is null)
            throw new FormatException("必填配置字段不能为 null。");
        string[] targets = TargetLanguages.Select(NormalizeTarget).Distinct(StringComparer.Ordinal).ToArray();
        Subtitles.Validate();
        DesktopSubtitles.Validate();
        if (RecognitionHotwords is null) throw new FormatException("识别热词不能为 null。");
        if (Terminology is null) throw new FormatException("术语设置不能为 null。");
        return this with { BailianWorkspaceId = BailianEndpoints.NormalizeWorkspaceId(BailianWorkspaceId), BailianApiKey = BailianApiKey.Trim(),
            DeepLApiKey = DeepLApiKey.Trim(), TargetLanguages = targets, Speech = Speech.Validate(),
            RecognitionHotwords = RecognitionVocabulary.Normalize(RecognitionHotwords) };
    }

    public static string NormalizeTarget(string? language)
    {
        string code = language?.Trim().ToUpperInvariant() ?? "";
        if (!Regex.IsMatch(code, @"\A[A-Z]{2,3}(?:-[A-Z]{2,4})?\z", RegexOptions.CultureInvariant))
            throw new FormatException("请输入目标语言代码，例如 EN-US 或 JA。");
        return code;
    }
}

public sealed record SubtitleSettings
{
    public bool Enabled { get; init; } = true;
    public bool ShowOriginal { get; init; }
    public double DurationSeconds { get; init; } = 3;
    public int FontPercent { get; init; } = 100;
    public int OpacityPercent { get; init; } = 90;
    public double DownAngleDegrees { get; init; } = 22;
    public double DistanceMeters { get; init; } = 1.5;

    public void Validate()
    {
        if (!double.IsFinite(DurationSeconds) || DurationSeconds is < 0.5 or > 30 ||
            FontPercent is < 50 or > 200 || OpacityPercent is < 10 or > 100 ||
            !double.IsFinite(DownAngleDegrees) || DownAngleDegrees is < -30 or > 60 ||
            !double.IsFinite(DistanceMeters) || DistanceMeters is < 0.5 or > 5)
            throw new FormatException("VR 字幕参数超出设置范围。");
    }
}

public sealed record DesktopSubtitleSettings
{
    public bool Enabled { get; init; }
    public bool ClickThrough { get; init; }
    public bool ShowOriginal { get; init; } = true;
    public int FontSize { get; init; } = 18;
    public int OpacityPercent { get; init; } = 85;
    public int Width { get; init; } = 640;
    public int? X { get; init; }
    public int? Y { get; init; }

    public void Validate()
    {
        if (FontSize is < 12 or > 42 || OpacityPercent is < 20 or > 100 || Width is < 280 or > 1600)
            throw new FormatException("桌面字幕参数超出设置范围。");
    }
}

public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public string Path { get; } = path;

    public Settings Load()
    {
        if (!File.Exists(Path))
        {
            var defaults = new Settings();
            Save(defaults);
            return defaults;
        }
        return ReadExisting();
    }

    public Settings Save(Settings settings)
    {
        settings = settings.Validate();
        // Protect a malformed file, including one hand-edited while the app is running.
        if (File.Exists(Path)) _ = ReadExisting();
        WriteAtomically(stream => JsonSerializer.Serialize(stream, settings, JsonOptions));
        return settings;
    }

    public void SaveWindow(WindowLayout layout)
    {
        if (!File.Exists(Path)) { Save(new Settings { Window = layout }); return; }
        // Geometry is saved independently of the settings form. Preserve external edits and unknown fields.
        using var document = ReadExistingDocument(out _);
        WriteAtomically(stream =>
        {
            using var writer = new Utf8JsonWriter(stream, new() { Indented = true });
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
                if (!property.Name.Equals("window", StringComparison.OrdinalIgnoreCase)) property.WriteTo(writer);
            writer.WritePropertyName("window");
            JsonSerializer.Serialize(writer, layout, JsonOptions);
            writer.WriteEndObject();
        });
    }

    public void SaveDesktopSubtitlePosition(int? x, int? y)
    {
        if (!File.Exists(Path)) { Save(new Settings { DesktopSubtitles = new() { X = x, Y = y } }); return; }
        using var document = ReadExistingDocument(out var current);
        WriteAtomically(stream =>
        {
            using var writer = new Utf8JsonWriter(stream, new() { Indented = true });
            writer.WriteStartObject();
            JsonElement? existingDesktop = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("desktopSubtitles", StringComparison.OrdinalIgnoreCase))
                    existingDesktop = property.Value;
                else
                    property.WriteTo(writer);
            }
            writer.WritePropertyName("desktopSubtitles");
            if (existingDesktop is { ValueKind: JsonValueKind.Object } desktopObj)
            {
                writer.WriteStartObject();
                foreach (var property in desktopObj.EnumerateObject())
                {
                    if (!property.Name.Equals("x", StringComparison.OrdinalIgnoreCase) &&
                        !property.Name.Equals("y", StringComparison.OrdinalIgnoreCase))
                        property.WriteTo(writer);
                }
                if (x is { } xv) writer.WriteNumber("x", xv);
                else writer.WriteNull("x");
                if (y is { } yv) writer.WriteNumber("y", yv);
                else writer.WriteNull("y");
                writer.WriteEndObject();
            }
            else
            {
                JsonSerializer.Serialize(writer, current.DesktopSubtitles with { X = x, Y = y }, JsonOptions);
            }
            writer.WriteEndObject();
        });
    }

    private void WriteAtomically(Action<Stream> write)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        string temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private Settings ReadExisting()
    {
        using var document = ReadExistingDocument(out var settings);
        return settings;
    }

    private JsonDocument ReadExistingDocument(out Settings settings)
    {
        JsonDocument? document = null;
        try
        {
            using var stream = File.OpenRead(Path);
            document = JsonDocument.Parse(stream);
            settings = Decode(document.RootElement);
            return document;
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            document?.Dispose();
            string reason = exception is JsonException json
                ? $"JSON 解析失败，字段 {json.Path ?? "$"}，第 {(json.LineNumber ?? 0) + 1} 行，字节位置 {json.BytePositionInLine ?? 0}。"
                : exception.Message;
            throw new FormatException($"{Path}{Environment.NewLine}{reason}");
        }
        catch
        {
            document?.Dispose();
            throw;
        }
    }

    private static Settings Decode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new FormatException("配置的根必须是 JSON 对象。");
        var settings = root.Deserialize<Settings>(JsonOptions)!;
        bool hasWorkspace = false, hasRegion = false;
        string? previousEndpoint = null;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals("bailianWorkspaceId", StringComparison.OrdinalIgnoreCase)) hasWorkspace = true;
            if (property.Name.Equals("bailianRegion", StringComparison.OrdinalIgnoreCase)) hasRegion = true;
            if (property.Name.Equals("bailianEndpoint", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                previousEndpoint = property.Value.GetString();
        }
        if (!hasWorkspace && BailianEndpoints.ReadLegacyWorkspace(previousEndpoint) is { } legacy)
            settings = settings with { BailianWorkspaceId = legacy.Id, BailianRegion = hasRegion ? settings.BailianRegion : legacy.Region };
        return settings.Validate();
    }
}
