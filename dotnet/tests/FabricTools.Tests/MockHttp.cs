using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;

namespace FabricTools.Tests;

/// <summary>Captured request (body read eagerly, since the message is disposed after sending).</summary>
public sealed record SeenRequest(HttpMethod Method, Uri Uri, string Body, string? ContentType, string? Authorization)
{
    public string Path => Uri.AbsolutePath;

    public string? Query(string key) =>
        System.Web.HttpUtility.ParseQueryString(Uri.Query)[key];

    public JsonNode? Json => Body.Length == 0 ? null : JsonNode.Parse(Body);
}

/// <summary>Synchronous fake transport (mirrors httpx.MockTransport in the pytest suite).</summary>
public sealed class MockHttp(Func<SeenRequest, HttpResponseMessage> handler) : HttpMessageHandler
{
    public List<SeenRequest> Requests { get; } = [];

    public List<int> Sleeps { get; } = [];

    public void Sleep(int seconds) => Sleeps.Add(seconds);

    public FabricClient Fabric() => new(() => "tok", handler: this, sleep: Sleep);

    public PowerBiClient PowerBi() => new(() => "tok", handler: this, sleep: Sleep);

    public static HttpResponseMessage Respond(int status, JsonNode? json = null, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        if (json is not null)
        {
            response.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
        }

        foreach (var (name, value) in headers)
        {
            if (name.Equals("Location", StringComparison.OrdinalIgnoreCase))
            {
                response.Headers.Location = new Uri(value, UriKind.RelativeOrAbsolute);
            }
            else
            {
                response.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return response;
    }

    public static HttpResponseMessage Bytes(int status, byte[] body)
    {
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body) };
    }

    public static HttpResponseMessage Text(int status, string text)
    {
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text) };
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
        var seen = new SeenRequest(
            request.Method,
            request.RequestUri!,
            body,
            request.Content?.Headers.ContentType?.ToString(),
            request.Headers.Authorization?.ToString());
        Requests.Add(seen);
        return handler(seen);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Send(request, cancellationToken));
}
