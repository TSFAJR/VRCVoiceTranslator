using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VrcTranslator;

public readonly record struct AppVersion(int Major, int Minor, int Patch, int? ReleaseCandidate = null) : IComparable<AppVersion>
{
    private static readonly Regex VersionPattern = new(
        @"\A[vV]?(\d+)\.(\d+)\.(\d+)(?:[-.]?rc(\d+))?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static bool TryParse(string? value, out AppVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        int plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0) trimmed = trimmed[..plusIndex];
        var match = VersionPattern.Match(trimmed);
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups[1].Value, out int major) ||
            !int.TryParse(match.Groups[2].Value, out int minor) ||
            !int.TryParse(match.Groups[3].Value, out int patch))
            return false;
        int? rc = null;
        if (match.Groups[4].Success)
        {
            if (!int.TryParse(match.Groups[4].Value, out int parsedRc) || parsedRc < 0) return false;
            rc = parsedRc;
        }
        version = new(major, minor, patch, rc);
        return true;
    }

    public static AppVersion Parse(string value) =>
        TryParse(value, out var version) ? version : throw new FormatException($"无法解析版本号：{value}");

    public static AppVersion CurrentFromAssembly(Assembly? assembly = null)
    {
        assembly ??= Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;
        string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (TryParse(info, out var parsed)) return parsed;
        var numeric = assembly.GetName().Version;
        if (numeric is not null)
            return new(Math.Max(0, numeric.Major), Math.Max(0, numeric.Minor), Math.Max(0, numeric.Build));
        return new(0, 0, 0);
    }

    public int CompareTo(AppVersion other)
    {
        int cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;
        if (ReleaseCandidate == other.ReleaseCandidate) return 0;
        if (ReleaseCandidate is null) return 1;
        if (other.ReleaseCandidate is null) return -1;
        return ReleaseCandidate.Value.CompareTo(other.ReleaseCandidate.Value);
    }

    public static bool operator <(AppVersion left, AppVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(AppVersion left, AppVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(AppVersion left, AppVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(AppVersion left, AppVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() =>
        ReleaseCandidate is { } rc ? $"{Major}.{Minor}.{Patch}rc{rc}" : $"{Major}.{Minor}.{Patch}";
}

public sealed record UpdateAsset(string Name, string DownloadUrl, long Size, string? ExpectedSha256);

public sealed record UpdateCheckResult(
    AppVersion CurrentVersion,
    AppVersion LatestVersion,
    string TagName,
    string Title,
    string ReleaseNotes,
    string HtmlUrl,
    UpdateAsset? Installer)
{
    public bool HasUpdate => LatestVersion > CurrentVersion;
}

public readonly record struct UpdateDownloadProgress(long BytesReceived, long? TotalBytes);

public sealed class GitHubReleaseUpdater : IDisposable
{
    public const string DefaultLatestReleaseUrl = "https://api.github.com/repos/TSFAJR/VRCVoiceTranslator/releases/latest";
    public const string DefaultReleasesPageUrl = "https://github.com/TSFAJR/VRCVoiceTranslator/releases";
    public const long MaxInstallerBytes = 200L * 1024 * 1024;
    private const int MaxRedirects = 5;
    private const int MaxMetadataBytes = 2 * 1024 * 1024;

    private static readonly HashSet<string> TrustedMetadataHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "github.com"
    };

    private static readonly HashSet<string> TrustedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    private readonly HttpClient http;
    private readonly bool ownsClient;
    private readonly string latestReleaseUrl;

    public GitHubReleaseUpdater(HttpClient? http = null, string? latestReleaseUrl = null)
    {
        if (http is null)
        {
            this.http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
            })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            ownsClient = true;
        }
        else
        {
            this.http = http;
            ownsClient = false;
        }
        this.latestReleaseUrl = string.IsNullOrWhiteSpace(latestReleaseUrl) ? DefaultLatestReleaseUrl : latestReleaseUrl;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(AppVersion currentVersion, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await GetTrustedAsync(
            latestReleaseUrl,
            TrustedMetadataHosts,
            currentVersion,
            acceptGitHubJson: true,
            HttpCompletionOption.ResponseContentRead,
            timeout.Token).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new ServiceException($"检查更新失败（HTTP {(int)response.StatusCode}）。");

        if (response.Content.Headers.ContentLength is > MaxMetadataBytes)
            throw new ServiceException("更新信息响应过大。");

        string json = await ReadBoundedStringAsync(response, MaxMetadataBytes, timeout.Token).ConfigureAwait(false);
        return ParseRelease(currentVersion, json);
    }

    public async Task<string> DownloadInstallerAsync(
        UpdateAsset asset,
        string destinationDirectory,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellation)
    {
        if (!IsSafeInstallerFileName(asset.Name))
            throw new ServiceException("更新安装包文件名无效。");
        _ = ValidateTrustedHttpsUri(asset.DownloadUrl, TrustedDownloadHosts, "更新安装包");

        Directory.CreateDirectory(destinationDirectory);
        string targetPath = Path.Combine(destinationDirectory, asset.Name);
        string tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        if (File.Exists(targetPath) && asset.ExpectedSha256 is { } cachedHash)
        {
            string actual = await ComputeFileSha256Async(targetPath, cancellation).ConfigureAwait(false);
            if (string.Equals(actual, cachedHash, StringComparison.OrdinalIgnoreCase))
            {
                long size = new FileInfo(targetPath).Length;
                progress?.Report(new(size, size));
                return targetPath;
            }
        }

        using var response = await GetTrustedAsync(
            asset.DownloadUrl,
            TrustedDownloadHosts,
            currentVersion: null,
            acceptGitHubJson: false,
            HttpCompletionOption.ResponseHeadersRead,
            cancellation).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new ServiceException($"下载更新安装包失败（HTTP {(int)response.StatusCode}）。");

        long? totalBytes = response.Content.Headers.ContentLength ?? (asset.Size > 0 ? asset.Size : null);
        if (totalBytes is > MaxInstallerBytes)
            throw new ServiceException("更新安装包体积超出安全限制。");

        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var remote = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false))
            await using (var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long received = 0;
                long lastReportedBytes = 0;
                long lastReportedTick = Environment.TickCount64;
                progress?.Report(new(0, totalBytes));

                while (true)
                {
                    int read = await remote.ReadAsync(buffer, cancellation).ConfigureAwait(false);
                    if (read == 0) break;
                    received += read;
                    if (received > MaxInstallerBytes)
                        throw new ServiceException("更新安装包体积超出安全限制。");

                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);

                    long nowTick = Environment.TickCount64;
                    if (received - lastReportedBytes >= 65536 || nowTick - lastReportedTick >= 100)
                    {
                        progress?.Report(new(received, totalBytes));
                        lastReportedBytes = received;
                        lastReportedTick = nowTick;
                    }
                }

                await file.FlushAsync(cancellation).ConfigureAwait(false);
                progress?.Report(new(received, totalBytes ?? received));
            }

            if (asset.ExpectedSha256 is { } expectedHash)
            {
                string computed = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (!string.Equals(computed, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new ServiceException("安装包 SHA-256 校验失败，已取消安装。");
            }

            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public static void CleanOldInstallers(string updatesDirectory, string? keepFilePath = null)
    {
        if (!Directory.Exists(updatesDirectory)) return;
        string? keepFull = keepFilePath is null ? null : Path.GetFullPath(keepFilePath);
        try
        {
            foreach (string file in Directory.EnumerateFiles(updatesDirectory))
            {
                if (keepFull is not null && string.Equals(Path.GetFullPath(file), keepFull, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    TryDeleteFile(file);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private async Task<HttpResponseMessage> GetTrustedAsync(
        string initialUrl,
        HashSet<string> allowedHosts,
        AppVersion? currentVersion,
        bool acceptGitHubJson,
        HttpCompletionOption completion,
        CancellationToken cancellation)
    {
        Uri current = ValidateTrustedHttpsUri(initialUrl, allowedHosts, "GitHub 更新");
        for (int hops = 0; hops <= MaxRedirects; hops++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            string versionText = currentVersion?.ToString() ?? "updater";
            request.Headers.UserAgent.ParseAdd($"VRCVoiceTranslator/{versionText}");
            if (acceptGitHubJson)
            {
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            }

            var response = await http.SendAsync(request, completion, cancellation).ConfigureAwait(false);
            if (!IsRedirect(response.StatusCode)) return response;

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null)
                throw new ServiceException("更新服务返回了空的重定向地址。");

            var next = location.IsAbsoluteUri ? location : new Uri(current, location);
            current = ValidateTrustedHttpsUri(next.ToString(), allowedHosts, "GitHub 更新重定向");
        }
        throw new ServiceException("更新请求重定向次数过多。");
    }

    private static UpdateCheckResult ParseRelease(AppVersion currentVersion, string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            string tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString()?.Trim() ?? "" : "";
            if (!AppVersion.TryParse(tag, out var latest))
                throw new ServiceException($"无法识别最新发布版本号：{tag}");

            string title = root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()?.Trim() ?? tag
                : tag;
            string notes = root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String
                ? bodyProp.GetString()?.Trim() ?? ""
                : "";
            string htmlUrl = DefaultReleasesPageUrl;
            if (root.TryGetProperty("html_url", out var htmlProp) && htmlProp.ValueKind == JsonValueKind.String)
            {
                string? candidate = htmlProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(candidate) && TryValidateTrustedHttpsUri(candidate, TrustedMetadataHosts, out var validHtml))
                    htmlUrl = validHtml.ToString();
            }

            UpdateAsset? installer = null;
            UpdateAsset? fallbackInstaller = null;
            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in assetsProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                    if (!IsSafeInstallerFileName(name)) continue;

                    bool preferred = name.StartsWith("VRCVoiceTranslator-Setup-", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith("-win-x64.exe", StringComparison.OrdinalIgnoreCase);
                    bool fallback = name.Contains("Setup", StringComparison.OrdinalIgnoreCase) &&
                        name.Contains("win-x64", StringComparison.OrdinalIgnoreCase);
                    if (!preferred && !fallback) continue;

                    string url = item.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String
                        ? u.GetString()?.Trim() ?? ""
                        : "";
                    if (!TryValidateTrustedHttpsUri(url, TrustedDownloadHosts, out var validDownload)) continue;

                    long size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out long parsedSize) ? parsedSize : 0;
                    string? sha256 = ExtractSha256(item);
                    var asset = new UpdateAsset(name, validDownload.ToString(), size, sha256);
                    if (preferred)
                    {
                        installer = asset;
                        break;
                    }
                    fallbackInstaller ??= asset;
                }
            }

            return new(currentVersion, latest, tag, title, notes, htmlUrl, installer ?? fallbackInstaller);
        }
        catch (JsonException)
        {
            throw new ServiceException("GitHub 更新信息格式无效。");
        }
    }

    private static string? ExtractSha256(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out var digestProp) || digestProp.ValueKind != JsonValueKind.String)
            return null;
        string? digest = digestProp.GetString()?.Trim();
        if (digest is null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            return null;
        string hex = digest[7..].Trim();
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex.ToLowerInvariant() : null;
    }

    private static bool IsSafeInstallerFileName(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        Path.GetFileName(name) == name &&
        !name.Contains('/') &&
        !name.Contains('\\') &&
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    private static bool TryValidateTrustedHttpsUri(string url, HashSet<string> allowedHosts, out Uri uri)
    {
        uri = default!;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo)) return false;
        if (!parsed.IsDefaultPort && parsed.Port != 443) return false;
        if (!allowedHosts.Contains(parsed.Host.TrimEnd('.'))) return false;
        uri = parsed;
        return true;
    }

    private static Uri ValidateTrustedHttpsUri(string url, HashSet<string> allowedHosts, string label) =>
        TryValidateTrustedHttpsUri(url, allowedHosts, out var valid)
            ? valid
            : throw new ServiceException($"{label}地址不是受信任的 GitHub HTTPS 来源。");

    private static async Task<string> ReadBoundedStringAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellation)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[16384];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false);
            if (read == 0) break;
            if (memory.Length + read > maxBytes)
                throw new ServiceException("更新信息响应过大。");
            memory.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(memory.ToArray());
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] buffer = new byte[81920];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false);
            if (read == 0) break;
            hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (ownsClient) http.Dispose();
    }
}
