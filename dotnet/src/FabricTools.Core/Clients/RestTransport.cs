using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Auth;

namespace FabricTools.Clients;

/// <summary>Buffered HTTP response (status, headers, body).</summary>
public sealed class ApiResponse(int statusCode, IReadOnlyDictionary<string, string> headers, byte[] body)
{
    public int StatusCode { get; } = statusCode;

    public byte[] Body { get; } = body;

    public string Text => Encoding.UTF8.GetString(Body);

    /// <summary>Case-insensitive header lookup (response and content headers).</summary>
    public string? Header(string name) => headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// Synchronous HTTP plumbing shared by the Fabric and Power BI clients (the CLI is sequential, like the
/// Python httpx clients). Owns the <see cref="HttpClient"/> unless a handler is injected.
/// </summary>
internal sealed class RestTransport : IDisposable
{
    /// <summary>httpx's 60s is per read; .NET's timeout is total, so binary transfers get a longer cap.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(30);

    private readonly HttpClient _http;
    private readonly TokenProvider _getToken;
    private readonly TimeSpan _timeout;

    public RestTransport(TokenProvider getToken, HttpMessageHandler? handler, TimeSpan? timeout)
    {
        _getToken = getToken;
        _timeout = timeout ?? DefaultTimeout;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <summary>Wait between polls; Ctrl+C (<paramref name="cancel"/>) ends it at once. <paramref name="sleep"/> is the test hook.</summary>
    public static void Pause(int seconds, Action<int>? sleep, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        if (sleep is null)
        {
            cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds));
        }
        else
        {
            sleep(seconds);
        }

        cancel.ThrowIfCancellationRequested();
    }

    public void EnsureAuthenticated() => _getToken();

    public ApiResponse Send(
        HttpMethod method,
        string url,
        IReadOnlyDictionary<string, string>? query = null,
        HttpContent? content = null,
        bool acceptJson = true,
        TimeSpan? timeout = null,
        CancellationToken cancel = default)
    {
        using var request = new HttpRequestMessage(method, WithQuery(url, query));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _getToken());
        if (acceptJson)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        request.Content = content;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(timeout ?? _timeout);
        using var response = _http.Send(request, HttpCompletionOption.ResponseContentRead, cts.Token);
        using var buffer = new MemoryStream();
        response.Content.ReadAsStream(cts.Token).CopyTo(buffer);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers.Concat(response.Content.Headers))
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        if (response.Headers.Location is { } location)
        {
            headers["Location"] = location.IsAbsoluteUri ? location.AbsoluteUri : location.OriginalString;
        }

        return new ApiResponse((int)response.StatusCode, headers, buffer.ToArray());
    }

    public static StringContent JsonContent(JsonNode? body) =>
        new(body?.ToJsonString() ?? "null", Encoding.UTF8, "application/json");

    /// <summary>Zero-length body that still carries <c>Content-Type: application/json</c> (as httpx sends).</summary>
    public static ByteArrayContent EmptyJsonContent()
    {
        var content = new ByteArrayContent([]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    internal static string WithQuery(string url, IReadOnlyDictionary<string, string>? query)
    {
        if (query is null || query.Count == 0)
        {
            return url;
        }

        var pairs = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return url + (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + pairs;
    }

    /// <summary>Parsed JSON body, or <c>null</c> when empty; invalid JSON raises via <paramref name="error"/>.</summary>
    public static JsonNode? JsonOrNone(ApiResponse response, Func<string, int, object?, Exception> error)
    {
        if (response.Body.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(response.Body);
        }
        catch (JsonException)
        {
            throw error("Response was not valid JSON", response.StatusCode, response.Text);
        }
    }

    /// <summary>Error body as JSON when possible, else the raw text (or <c>null</c> when empty).</summary>
    public static object? ErrorDetails(ApiResponse response)
    {
        try
        {
            return response.Body.Length == 0 ? null : JsonNode.Parse(response.Body);
        }
        catch (JsonException)
        {
            return response.Text.Length == 0 ? null : response.Text;
        }
    }

    /// <summary><c>Retry-After</c> seconds (minimum 1); default when missing or not an integer.</summary>
    public static int ParseRetryAfter(string? value, int fallback)
    {
        if (string.IsNullOrEmpty(value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return fallback;
        }

        return Math.Max(parsed, 1);
    }

    /// <summary>Last path segment when the one before it is <paramref name="collection"/> (case-insensitive).</summary>
    public static string? IdAfterSegment(string? location, string collection)
    {
        if (string.IsNullOrEmpty(location))
        {
            return null;
        }

        var path = Uri.TryCreate(location, UriKind.Absolute, out var uri) ? uri.AbsolutePath : location.Split('?')[0];
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 && string.Equals(segments[^2], collection, StringComparison.OrdinalIgnoreCase)
            ? segments[^1]
            : null;
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Small helpers for dict-like JSON access (mirrors Python <c>dict.get</c> + isinstance checks).</summary>
public static class Json
{
    public static string? Str(this JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    public static JsonObject? Obj(this JsonNode? node, string key) => node is JsonObject obj ? obj[key] as JsonObject : null;

    public static JsonArray? Arr(this JsonNode? node, string key) => node is JsonObject obj ? obj[key] as JsonArray : null;

    /// <summary>Object entries of an array, skipping non-objects.</summary>
    public static IEnumerable<JsonObject> Objects(this JsonArray? array) => array?.OfType<JsonObject>() ?? [];

    /// <summary>Truthy string-ish value (like <c>str(x)</c> on a non-empty JSON scalar).</summary>
    public static string? Text(this JsonNode? node, string key)
    {
        if (node is not JsonObject obj || obj[key] is not JsonValue value)
        {
            return null;
        }

        var text = value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.Number => value.ToJsonString(),
            JsonValueKind.True => "True",
            _ => null,
        };
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
