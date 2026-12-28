using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Compat;

namespace FabricTools.Setup;

/// <summary>GitHub Releases could not be queried, parsed or downloaded.</summary>
public sealed class UpdateCheckException(string message, Exception? inner = null, bool timedOut = false) : Exception(message, inner)
{
    public bool TimedOut { get; } = timedOut;
}

/// <summary>The running (or installed) version compared with the newest release.</summary>
public sealed record UpdateCheckResult(
    string Current,
    string Latest,
    bool UpdateAvailable,
    string? ReleaseUrl,
    string TagName,
    bool Prerelease = false,
    string? AssetUrl = null);

/// <summary>GitHub Releases queries (mirrors <c>update_check.py</c>).</summary>
public static class UpdateCheck
{
    public const string ReleasesUrl = "https://api.github.com/repos/filcuk/fabric-tools/releases";
    public const string ReleaseExeName = "fabric-tools.exe";

    /// <summary>Preferred download: the exe zipped, about 40% of its size.</summary>
    public const string ReleaseZipName = "fabric-tools.zip";

    private const string NoReleases = "no GitHub releases found for filcuk/fabric-tools";
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DownloadStallTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Compare <paramref name="current"/> (default: this build) with the newest stable or hotfix release. Reads the release
    /// list rather than <c>/releases/latest</c>, so hotfix tags are seen even when GitHub's "latest" points elsewhere.
    /// </summary>
    public static UpdateCheckResult Check(string? current = null, HttpMessageHandler? handler = null)
    {
        var installed = ReleaseVersion.Normalize(current ?? AppVersion.Current);
        var newest = SelectNewest(FetchReleases(handler));
        return newest with { Current = installed, UpdateAvailable = ReleaseVersion.IsNewer(newest.Latest, installed) };
    }

    private static JsonArray FetchReleases(HttpMessageHandler? handler)
    {
        try
        {
            using var http = NewClient(handler, "application/vnd.github+json");
            http.Timeout = CheckTimeout;
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesUrl + "?per_page=30");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            using var response = http.Send(request);
            using var reader = new StreamReader(response.Content.ReadAsStream());
            var body = reader.ReadToEnd();
            if ((int)response.StatusCode == 404)
            {
                throw new UpdateCheckException(NoReleases);
            }

            if (RateLimitMessage(response) is { } limited)
            {
                throw new UpdateCheckException(limited);
            }

            if ((int)response.StatusCode >= 400)
            {
                throw new UpdateCheckException($"GitHub API error HTTP {(int)response.StatusCode}: {ApiMessage(body)}");
            }

            return JsonNode.Parse(body) as JsonArray ?? throw new UpdateCheckException("unexpected GitHub release response shape");
        }
        catch (JsonException exc)
        {
            throw new UpdateCheckException("GitHub release response was not JSON", exc);
        }
        catch (OperationCanceledException exc)
        {
            throw new UpdateCheckException("failed to reach GitHub: the request timed out", exc, timedOut: true);
        }
        catch (Exception exc) when (exc is HttpRequestException or IOException)
        {
            throw new UpdateCheckException($"failed to reach GitHub: {Describe(exc)}", exc);
        }
    }

    /// <summary>
    /// GitHub allows 60 unauthenticated API requests an hour per public IP, so a shared office or VPN address runs out
    /// (HTTP 403 or 429 with <c>x-ratelimit-remaining: 0</c>).
    /// </summary>
    private static string? RateLimitMessage(HttpResponseMessage response)
    {
        if ((int)response.StatusCode is not (403 or 429)
            || Header(response, "x-ratelimit-remaining") != "0")
        {
            return null;
        }

        var message = "GitHub API rate limit reached for this network";
        return long.TryParse(Header(response, "x-ratelimit-reset"), NumberStyles.None, CultureInfo.InvariantCulture, out var reset)
            ? $"{message}; resets at {DateTimeOffset.FromUnixTimeSeconds(reset).ToLocalTime():HH:mm}"
            : message;
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()?.Trim() : null;

    /// <summary>The <c>message</c> of a GitHub JSON error body, else the start of the body.</summary>
    private static string ApiMessage(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject json && Text(json["message"]) is { } message)
            {
                return message;
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. a proxy error page): fall through to the raw text.
        }

        return Head(body.Trim());
    }

    /// <summary>The exception message plus the innermost cause (TLS / socket errors hide the useful part there).</summary>
    private static string Describe(Exception exc)
    {
        var inner = exc;
        while (inner.InnerException is not null)
        {
            inner = inner.InnerException;
        }

        return ReferenceEquals(inner, exc) || exc.Message.Contains(inner.Message, StringComparison.Ordinal)
            ? exc.Message
            : $"{exc.Message} ({inner.Message})";
    }

    /// <summary>Highest non-draft release, ignoring pre-releases and tags that are not versions (e.g. <c>latest</c>).</summary>
    private static UpdateCheckResult SelectNewest(JsonArray releases) =>
        releases.OfType<JsonObject>()
            .Where(r => !IsTrue(r["draft"]))
            .Select(r => (Release: r, Tag: Text(r["tag_name"]) ?? string.Empty))
            .Select(r => (r.Release, r.Tag, Version: ReleaseVersion.TryParse(r.Tag)))
            .Where(r => r.Version is { IsPrerelease: false })
            .OrderByDescending(r => r.Version)
            .Select(r => new UpdateCheckResult(
                string.Empty,
                ReleaseVersion.Normalize(r.Tag),
                false,
                Text(r.Release["html_url"]),
                r.Tag,
                IsTrue(r.Release["prerelease"]),
                AssetUrl(r.Release, ReleaseZipName) ?? AssetUrl(r.Release, ReleaseExeName)))
            .FirstOrDefault() ?? throw new UpdateCheckException(NoReleases);

    private static string? AssetUrl(JsonObject release, string name) =>
        (release["assets"] as JsonArray)?.OfType<JsonObject>()
            .Where(a => Text(a["name"]) == name)
            .Select(a => Text(a["browser_download_url"]))
            .FirstOrDefault(url => url is not null);

    /// <summary>Download the release exe to <paramref name="exe"/>, unpacking it when the asset is a zip.</summary>
    public static void DownloadExe(string url, string exe, HttpMessageHandler? handler = null, Action<int>? percent = null)
    {
        if (!url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            Download(url, exe, handler, percent);
            return;
        }

        var zip = Path.ChangeExtension(exe, ".zip");
        var partial = exe + ".partial";
        try
        {
            Download(url, zip, handler, percent);
            using (var archive = ZipFile.OpenRead(zip))
            {
                var entry = archive.GetEntry(ReleaseExeName)
                    ?? throw new UpdateCheckException($"the downloaded zip has no {ReleaseExeName}");
                entry.ExtractToFile(partial, overwrite: true);
            }

            File.Move(partial, exe, overwrite: true);
        }
        catch (Exception exc) when (exc is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new UpdateCheckException($"failed to unzip download: {exc.Message}", exc);
        }
        finally
        {
            FileTree.TryDelete(partial);
            FileTree.TryDelete(zip);
        }
    }

    /// <summary>Stream a release asset to <paramref name="destination"/>, which is replaced only when the download is complete.</summary>
    public static void Download(string url, string destination, HttpMessageHandler? handler = null, Action<int>? percent = null)
    {
        var partial = destination + ".partial";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var http = NewClient(handler, "application/octet-stream");
            http.Timeout = Timeout.InfiniteTimeSpan;
            using var stall = new CancellationTokenSource(DownloadStallTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = http.Send(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            using var body = response.Content.ReadAsStream(stall.Token);
            if ((int)response.StatusCode >= 400)
            {
                using var reader = new StreamReader(body);
                throw new UpdateCheckException($"download failed HTTP {(int)response.StatusCode}: {Head(reader.ReadToEnd())}");
            }

            using (var file = File.Create(partial))
            {
                Copy(body, file, response.Content.Headers.ContentLength, stall, percent);
            }

            File.Move(partial, destination, overwrite: true);
        }
        catch (OperationCanceledException exc)
        {
            throw new UpdateCheckException("failed to download release: the download stalled", exc, timedOut: true);
        }
        catch (HttpRequestException exc)
        {
            throw new UpdateCheckException($"failed to download release: {exc.Message}", exc);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            throw new UpdateCheckException($"failed to save download: {exc.Message}", exc);
        }
        finally
        {
            FileTree.TryDelete(partial);
        }
    }

    private static void Copy(Stream body, FileStream file, long? length, CancellationTokenSource stall, Action<int>? percent)
    {
        var buffer = new byte[128 * 1024];
        long done = 0;
        var shown = -1;
        while (true)
        {
            stall.CancelAfter(DownloadStallTimeout);
            var read = body.ReadAsync(buffer, stall.Token).AsTask().GetAwaiter().GetResult();
            if (read == 0)
            {
                break;
            }

            file.Write(buffer, 0, read);
            done += read;
            if (length is > 0 && (int)(done * 100 / length.Value) is var now && now != shown)
            {
                shown = now;
                percent?.Invoke(now);
            }
        }

        if (length is { } expected && done != expected)
        {
            throw new IOException($"got {done} of {expected} bytes");
        }
    }

    private static HttpClient NewClient(HttpMessageHandler? handler, string accept)
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.DefaultRequestHeaders.Accept.ParseAdd(accept);
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"fabric-tools/{AppVersion.Current}");
        return http;
    }

    private static string Head(string text) => text.Length <= 200 ? text : text[..200];

    internal static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text.Trim().Length > 0 ? text.Trim() : null;

    internal static bool IsTrue(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}

/// <summary>Once-per-day result cache, shared with the Python CLI (<c>cache\update-check.json</c>). Best effort.</summary>
public sealed class UpdateCache(string path)
{
    public const string FileName = "update-check.json";

    public string Path { get; } = path;

    public static UpdateCache Default(Func<string, string?>? getEnv = null)
    {
        var local = (getEnv ?? Environment.GetEnvironmentVariable)("LOCALAPPDATA");
        var root = string.IsNullOrEmpty(local)
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache")
            : local;
        return new UpdateCache(System.IO.Path.Combine(root, SetupPaths.RootName, SetupPaths.CacheName, FileName));
    }

    /// <summary>The result stored on <paramref name="day"/>, or null.</summary>
    public UpdateCheckResult? Load(DateOnly day)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path)) is not JsonObject json
                || UpdateCheck.Text(json["checked_on"]) != Stamp(day)
                || UpdateCheck.Text(json["current"]) is not { } current
                || UpdateCheck.Text(json["latest"]) is not { } latest
                || UpdateCheck.Text(json["tag_name"]) is not { } tag)
            {
                return null;
            }

            return new UpdateCheckResult(
                current,
                latest,
                UpdateCheck.IsTrue(json["update_available"]),
                UpdateCheck.Text(json["release_url"]),
                tag,
                UpdateCheck.IsTrue(json["prerelease"]),
                UpdateCheck.Text(json["asset_url"]));
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Save(UpdateCheckResult result, DateOnly day)
    {
        var json = new JsonObject
        {
            ["checked_on"] = Stamp(day),
            ["current"] = result.Current,
            ["latest"] = result.Latest,
            ["update_available"] = result.UpdateAvailable,
            ["release_url"] = result.ReleaseUrl,
            ["tag_name"] = result.TagName,
            ["prerelease"] = result.Prerelease,
            ["asset_url"] = result.AssetUrl,
        };
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(Path, PyJson.Dumps(json, sortKeys: true) + "\n");
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            // Never fail the caller over a cache.
        }
    }

    private static string Stamp(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>
/// One background check per process and per day, for the notice after a command. It never delays the command: a check that has
/// not finished by then is dropped, and failures are silent.
/// </summary>
public sealed class BackgroundUpdateCheck(
    UpdateCache? cache = null,
    Func<UpdateCheckResult>? check = null,
    string? current = null,
    DateOnly? today = null,
    Func<string, string?>? getEnv = null,
    bool? winget = null)
{
    private readonly UpdateCache _cache = cache ?? UpdateCache.Default(getEnv);
    private readonly string _current = current ?? AppVersion.Current;
    private readonly DateOnly _today = today ?? DateOnly.FromDateTime(DateTime.Today);
    private readonly bool _winget = winget ?? WingetInstall.IsWingetPath(Installer.SingleFileExe());
    private UpdateCheckResult? _cached;
    private Task<UpdateCheckResult?>? _running;

    public static bool IsDisabled(Func<string, string?>? getEnv = null) =>
        ReadOnlyGuard.IsTruthy((getEnv ?? Environment.GetEnvironmentVariable)(EnvInfo.DisableUpdateCheckEnv));

    /// <summary>The running check (tests wait for it).</summary>
    internal Task? Running => _running;

    public void Start()
    {
        if (IsDisabled(getEnv) || _running is not null || _cached is not null)
        {
            return;
        }

        _cached = _cache.Load(_today);
        if (_cached is null)
        {
            _running = Task.Run(() =>
            {
                try
                {
                    return (check ?? (() => UpdateCheck.Check(_current)))();
                }
                catch (UpdateCheckException)
                {
                    return null;
                }
            });
        }
    }

    /// <summary>Text for a finished check that found a newer version, once.</summary>
    public string? ConsumeNotice()
    {
        var result = _cached;
        if (result is null && _running is { IsCompletedSuccessfully: true, Result: { } fresh })
        {
            result = fresh;
            _cache.Save(fresh, _today);
        }

        _running = null;
        _cached = null;
        return result is null ? null : Notice(result, _current, _winget);
    }

    /// <summary>
    /// Compares again with the running version: a cached result may predate an update done earlier the same day.
    /// </summary>
    internal static string? Notice(UpdateCheckResult result, string current, bool winget = false)
    {
        if (ReleaseVersion.TryParse(result.Latest) is not { } latest
            || ReleaseVersion.TryParse(current) is not { } running
            || latest.CompareTo(running) <= 0)
        {
            return null;
        }

        string?[] lines =
        [
            $"Update available: {result.Latest} (you have {current}).",
            result.Prerelease ? "Pre-release may include breaking CLI changes — review release notes." : null,
            winget ? "Run: " + WingetInstall.Upgrade : "Run: fabric-tools setup update",
            result.ReleaseUrl,
        ];
        return string.Join('\n', lines.OfType<string>());
    }
}
