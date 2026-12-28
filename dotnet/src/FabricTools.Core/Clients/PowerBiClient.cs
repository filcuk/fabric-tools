using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Auth;

namespace FabricTools.Clients;

/// <summary>Accepted semantic model (dataset) refresh request.</summary>
public sealed record DatasetRefreshStart(
    string GroupId,
    string DatasetId,
    string? RequestId,
    string? RefreshId,
    string? Location);

/// <summary>
/// Power BI REST client for Dataflow Gen1, reports, paginated reports and dataset refresh
/// (mirrors <c>fabric_tools.powerbi_client</c>).
/// </summary>
public sealed class PowerBiClient : IServiceClient
{
    public const string DefaultBaseUrl = "https://api.powerbi.com/v1.0/myorg";
    public const int DefaultRetryAfterSeconds = 2;
    public const int RefreshPollSeconds = 5;

    /// <summary>Refresh history <c>status</c> values that end in failure (<c>Unknown</c> = in progress).</summary>
    private static readonly HashSet<string> RefreshFailedStatuses = ["Failed", "Disabled", "Cancelled", "TimedOut"];

    private static readonly HashSet<string> PbixNameConflicts = ["Abort", "CreateOrOverwrite", "GenerateUniqueName", "Ignore", "Overwrite"];

    private readonly RestTransport _transport;
    private readonly Action<int>? _sleep;

    /// <summary>
    /// <paramref name="endpoints"/> defaults to <see cref="ServiceEndpoints.Resolve"/> (environment). Explicit
    /// <paramref name="baseUrl"/> / <paramref name="getToken"/> win; under an override the default token is the fake one.
    /// </summary>
    public PowerBiClient(
        TokenProvider? getToken = null,
        string? baseUrl = null,
        HttpMessageHandler? handler = null,
        Action<int>? sleep = null,
        TimeSpan? timeout = null,
        ServiceEndpoints? endpoints = null)
    {
        endpoints ??= ServiceEndpoints.Resolve();
        getToken ??= endpoints.Token is { } fake ? () => fake : TokenProviders.For(scope: AuthScopes.PowerBi);
        _transport = new RestTransport(getToken, handler, timeout);
        BaseUrl = (baseUrl ?? endpoints.PowerBiBaseUrl).TrimEnd('/');
        _sleep = sleep;
    }

    public string BaseUrl { get; }

    /// <summary>Acquire a token now so the first API call is not the first auth wait.</summary>
    public void EnsureAuthenticated() => _transport.EnsureAuthenticated();

    /// <summary>GET /groups/{groupId} (workspace metadata).</summary>
    public JsonObject GetGroup(string groupId) =>
        GetObject($"/groups/{groupId}", "Unexpected empty group response");

    /// <summary>GET /groups/{groupId}/dataflows.</summary>
    public IReadOnlyList<JsonObject> ListDataflows(string groupId) =>
        GetList($"/groups/{groupId}/dataflows", "Unexpected empty dataflows list response", "Dataflows list response missing 'value'");

    /// <summary>GET /groups/{groupId}/reports.</summary>
    public IReadOnlyList<JsonObject> ListReports(string groupId) =>
        GetList($"/groups/{groupId}/reports", "Unexpected empty reports list response", "Reports list response missing 'value'");

    /// <summary>Workspace reports whose <c>datasetId</c> matches <paramref name="datasetId"/>.</summary>
    public IReadOnlyList<JsonObject> ReportsBoundToDataset(string groupId, string datasetId) =>
        [.. ListReports(groupId).Where(r => (r.Text("datasetId") ?? string.Empty) == datasetId)];

    /// <summary>
    /// GET /groups/{groupId}/reports/{reportId}. Personal (My) workspaces reject group APIs with
    /// <c>GroupNotAccessible</c>; those fall back to GET /reports/{reportId}.
    /// </summary>
    public JsonObject GetReport(string groupId, string reportId)
    {
        var response = Get($"/groups/{groupId}/reports/{reportId}");
        if (response.StatusCode != 200 && response.Text.Contains("GroupNotAccessible", StringComparison.Ordinal))
        {
            response = Get($"/reports/{reportId}");
        }

        Expect(response, 200);
        return JsonOrNone(response) as JsonObject ?? throw new PowerBiApiException("Unexpected empty report response");
    }

    /// <summary>
    /// GET …/reports/{reportId}/Export → PBIX bytes. <paramref name="downloadType"/> is <c>IncludeModel</c>
    /// (thick) or <c>LiveConnect</c> (thin). Paginated reports use <see cref="ExportReportDefinition"/>.
    /// </summary>
    public byte[] ExportReport(string groupId, string reportId, string downloadType = "IncludeModel")
    {
        if (downloadType is not ("IncludeModel" or "LiveConnect"))
        {
            throw new ArgumentException("download_type must be 'IncludeModel' or 'LiveConnect'", nameof(downloadType));
        }

        var response = _transport.Send(
            HttpMethod.Get,
            Url($"/groups/{groupId}/reports/{reportId}/Export"),
            new Dictionary<string, string> { ["downloadType"] = downloadType },
            timeout: RestTransport.TransferTimeout);
        Expect(response, 200);
        return response.Body;
    }

    /// <summary>GET …/reports/{reportId}/Export → RDL bytes (paginated reports; no <c>downloadType</c>).</summary>
    public byte[] ExportReportDefinition(string groupId, string reportId)
    {
        var response = _transport.Send(HttpMethod.Get, Url($"/groups/{groupId}/reports/{reportId}/Export"), timeout: RestTransport.TransferTimeout);
        Expect(response, 200);
        return response.Body;
    }

    /// <summary>DELETE /groups/{groupId}/reports/{reportId}.</summary>
    public void DeleteReport(string groupId, string reportId) =>
        Expect(Send(HttpMethod.Delete, $"/groups/{groupId}/reports/{reportId}"), 200, 204);

    /// <summary>
    /// Import a paginated report <c>.rdl</c>. <paramref name="nameConflict"/> is <c>Abort</c> (create) or
    /// <c>Overwrite</c> (replace by name); <c>.rdl</c> is appended to the display name when missing.
    /// Returns the completed Import when <paramref name="wait"/> (see <see cref="ReportIdFromImport"/>).
    /// </summary>
    public JsonObject ImportPaginatedReport(string groupId, byte[] rdl, string displayName, string nameConflict = "Abort", bool wait = true)
    {
        if (nameConflict is not ("Abort" or "Overwrite"))
        {
            throw new ArgumentException("name_conflict must be 'Abort' or 'Overwrite' for paginated reports", nameof(nameConflict));
        }

        var datasetDisplayName = displayName.Trim();
        if (datasetDisplayName.Length == 0)
        {
            throw new ArgumentException("display_name must be non-empty", nameof(displayName));
        }

        if (!datasetDisplayName.EndsWith(".rdl", StringComparison.OrdinalIgnoreCase))
        {
            datasetDisplayName += ".rdl";
        }

        return Import(
            groupId,
            new Dictionary<string, string> { ["datasetDisplayName"] = datasetDisplayName, ["nameConflict"] = nameConflict },
            "file",
            datasetDisplayName,
            rdl,
            "application/octet-stream",
            wait);
    }

    /// <summary>
    /// Import a <c>.pbix</c>. With <paramref name="skipReport"/>, only the semantic model is imported.
    /// </summary>
    public JsonObject ImportPbix(
        string groupId,
        byte[] pbix,
        string datasetDisplayName,
        string nameConflict = "Abort",
        bool skipReport = false,
        bool wait = true)
    {
        if (!PbixNameConflicts.Contains(nameConflict))
        {
            throw new ArgumentException(
                "name_conflict must be one of: " + string.Join(", ", PbixNameConflicts.Order(StringComparer.Ordinal)),
                nameof(nameConflict));
        }

        var query = new Dictionary<string, string> { ["datasetDisplayName"] = datasetDisplayName, ["nameConflict"] = nameConflict };
        if (skipReport)
        {
            query["skipReport"] = "true";
        }

        var fileName = datasetDisplayName.EndsWith(".pbix", StringComparison.OrdinalIgnoreCase) ? datasetDisplayName : datasetDisplayName + ".pbix";
        return Import(groupId, query, "file", fileName, pbix, "application/octet-stream", wait);
    }

    /// <summary>Resolve a dataflow by id from the workspace list (name / metadata).</summary>
    public JsonObject GetDataflow(string groupId, string dataflowId) =>
        ListDataflows(groupId).FirstOrDefault(d => ((d.Text("objectId") ?? d.Text("id")) == dataflowId))
        ?? throw new PowerBiApiException($"Dataflow {dataflowId} not found in group {groupId}", 404, "DataflowNotFound");

    /// <summary>GET /groups/{groupId}/dataflows/{dataflowId} → model.json.</summary>
    public JsonObject GetDataflowDefinition(string groupId, string dataflowId) =>
        GetObject($"/groups/{groupId}/dataflows/{dataflowId}", "Unexpected empty dataflow definition response");

    /// <summary>DELETE /groups/{groupId}/dataflows/{dataflowId}.</summary>
    public void DeleteDataflow(string groupId, string dataflowId) =>
        Expect(Send(HttpMethod.Delete, $"/groups/{groupId}/dataflows/{dataflowId}"), 200, 204);

    /// <summary>Import a Gen1 dataflow from <c>model.json</c> bytes (see <see cref="DataflowIdFromImport"/>).</summary>
    public JsonObject CreateDataflowFromModel(string groupId, byte[] modelJson, string nameConflict = "Abort", bool wait = true)
    {
        if (nameConflict is not ("Abort" or "GenerateUniqueName"))
        {
            throw new ArgumentException("name_conflict must be 'Abort' or 'GenerateUniqueName' for dataflows", nameof(nameConflict));
        }

        return Import(
            groupId,
            new Dictionary<string, string> { ["datasetDisplayName"] = "model.json", ["nameConflict"] = nameConflict },
            "model.json",
            "model.json",
            modelJson,
            "application/json",
            wait);
    }

    /// <summary>Poll GET /groups/{groupId}/imports/{importId} until <c>Succeeded</c> or <c>Failed</c>.</summary>
    public JsonObject WaitForImport(string groupId, string importId)
    {
        while (true)
        {
            RestTransport.Pause(DefaultRetryAfterSeconds, _sleep);
            var response = Get($"/groups/{groupId}/imports/{importId}");
            Expect(response, 200);
            if (JsonOrNone(response) is not JsonObject payload)
            {
                throw new PowerBiApiException("Unexpected empty import status response");
            }

            var state = payload.Str("importState");
            if (state == "Succeeded")
            {
                return payload;
            }

            if (state == "Failed")
            {
                var error = payload.Obj("error");
                var message = "Power BI import failed";
                string? errorCode = null;
                if (error is not null)
                {
                    errorCode = error.Str("code");
                    var details = error.Arr("details");
                    if (details is { Count: > 0 })
                    {
                        if (details[0].Text("message") is { } first)
                        {
                            message = first;
                        }
                    }
                    else if (!string.IsNullOrEmpty(errorCode))
                    {
                        message = $"Power BI import failed ({errorCode})";
                    }
                }

                throw new PowerBiApiException(message, response.StatusCode, errorCode, details: (object?)error ?? payload);
            }

            // Publishing or an unknown non-terminal state: keep polling.
        }
    }

    /// <summary>
    /// POST …/datasets/{datasetId}/refreshes (standard refresh, no wait). <c>NoNotification</c> is the only
    /// option a service principal may use.
    /// </summary>
    public DatasetRefreshStart RefreshDataset(string groupId, string datasetId, string notifyOption = "NoNotification")
    {
        var response = Send(
            HttpMethod.Post,
            $"/groups/{groupId}/datasets/{datasetId}/refreshes",
            json: new JsonObject { ["notifyOption"] = notifyOption });
        Expect(response, 200, 202);
        var location = NullIfEmpty(response.Header("Location"));
        return new DatasetRefreshStart(
            groupId,
            datasetId,
            NullIfEmpty(response.Header("x-ms-request-id")),
            RestTransport.IdAfterSegment(location, "refreshes"),
            location);
    }

    /// <summary>
    /// GET …/datasets/{datasetId}/refreshes (newest first); a null <paramref name="top"/> uses the service default (60).
    /// </summary>
    public IReadOnlyList<JsonObject> ListDatasetRefreshes(string groupId, string datasetId, int? top = 10) =>
        GetList(
            $"/groups/{groupId}/datasets/{datasetId}/refreshes",
            "Unexpected empty refresh history response",
            "Refresh history response missing 'value'",
            top is { } count ? new Dictionary<string, string> { ["$top"] = count.ToString(CultureInfo.InvariantCulture) } : null);

    /// <summary>
    /// Poll refresh history until the started refresh completes. Matches the entry by <c>requestId</c>
    /// (refresh id from Location, or <c>x-ms-request-id</c>); <paramref name="onPoll"/> receives the
    /// in-progress entry, or <c>null</c> before it appears.
    /// </summary>
    public JsonObject WaitForDatasetRefresh(DatasetRefreshStart refresh, int pollSeconds = RefreshPollSeconds, Action<JsonObject?>? onPoll = null, CancellationToken cancel = default)
    {
        var wanted = new[] { refresh.RefreshId, refresh.RequestId }.Where(id => !string.IsNullOrEmpty(id)).ToHashSet();
        if (wanted.Count == 0)
        {
            throw new PowerBiApiException("Refresh response missing request id; cannot poll refresh status");
        }

        while (true)
        {
            RestTransport.Pause(pollSeconds, _sleep, cancel);
            var entry = ListDatasetRefreshes(refresh.GroupId, refresh.DatasetId)
                .FirstOrDefault(e => wanted.Contains(e.Text("requestId") ?? string.Empty));
            var status = entry?.Str("status");
            if (status == "Completed")
            {
                return entry!;
            }

            if (entry is not null && status is not null && RefreshFailedStatuses.Contains(status))
            {
                throw RefreshFailure(entry, status);
            }

            onPoll?.Invoke(entry);
        }
    }

    /// <summary>
    /// History entry with <paramref name="requestId"/>, or null. A refresh that was only just accepted may not be listed yet,
    /// so look a few times.
    /// </summary>
    public JsonObject? FindDatasetRefresh(string groupId, string datasetId, string requestId, int attempts = 3)
    {
        for (var attempt = 1; ; attempt++)
        {
            var entry = ListDatasetRefreshes(groupId, datasetId, top: null)
                .FirstOrDefault(e => string.Equals(e.Text("requestId"), requestId, StringComparison.OrdinalIgnoreCase));
            if (entry is not null || attempt >= attempts)
            {
                return entry;
            }

            RestTransport.Pause(RefreshPollSeconds, _sleep);
        }
    }

    /// <summary>Raise unless a refresh that has ended is <c>Completed</c>.</summary>
    public static void CheckFinishedRefresh(JsonObject entry)
    {
        var status = entry.Str("status");
        if (status == "Completed")
        {
            return;
        }

        throw status is not null && RefreshFailedStatuses.Contains(status)
            ? RefreshFailure(entry, status)
            : new PowerBiApiException("Semantic model refresh ended in an unknown state", details: entry);
    }

    /// <summary>GET /groups/{groupId}/imports/{importId}.</summary>
    public JsonObject GetImport(string groupId, string importId) =>
        GetObject($"/groups/{groupId}/imports/{importId}", "Unexpected empty import response");

    /// <summary>Created dataflow object id from a completed Import payload.</summary>
    public static string? DataflowIdFromImport(JsonObject import) =>
        import.Arr("dataflows").Objects()
            .Select(d => d.Text("objectId") ?? d.Text("id") ?? d.Text("targetDataflowId"))
            .FirstOrDefault(id => id is not null);

    /// <summary>Created / updated report id from a completed Import payload.</summary>
    public static string? ReportIdFromImport(JsonObject import) => ReportAndDatasetIdsFromImport(import).ReportId;

    /// <summary><c>(reportId, datasetId)</c> from a completed Import payload.</summary>
    public static (string? ReportId, string? DatasetId) ReportAndDatasetIdsFromImport(JsonObject import) =>
        (import.Arr("reports").Objects().Select(r => r.Text("id")).FirstOrDefault(id => id is not null),
         import.Arr("datasets").Objects().Select(d => d.Text("id")).FirstOrDefault(id => id is not null));

    private JsonObject Import(
        string groupId,
        Dictionary<string, string> query,
        string partName,
        string fileName,
        byte[] bytes,
        string contentType,
        bool wait)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        // Match httpx: form-data; name="…"; filename="…" (no RFC 5987 filename*).
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = Quote(partName),
            FileName = Quote(fileName),
        };
        var form = new MultipartFormDataContent { file };

        var response = _transport.Send(HttpMethod.Post, Url($"/groups/{groupId}/imports"), query, form, timeout: RestTransport.TransferTimeout);
        Expect(response, 200, 202);
        var payload = JsonOrNone(response) as JsonObject;
        var importId = payload?.Text("id");
        if (payload is null || importId is null)
        {
            throw new PowerBiApiException("Import response missing import id", response.StatusCode, details: payload);
        }

        return wait ? WaitForImport(groupId, importId) : payload;
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>Error code and description from a refresh history entry's <c>serviceExceptionJson</c>.</summary>
    public static (string? Code, string? Description) RefreshError(JsonObject entry)
    {
        if (entry.Str("serviceExceptionJson") is not { } raw || raw.Trim().Length == 0)
        {
            return (null, null);
        }

        try
        {
            var parsed = JsonNode.Parse(raw);
            return (NullIfEmpty(parsed.Str("errorCode")), NullIfEmpty(parsed.Str("errorDescription")?.Trim()));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static PowerBiApiException RefreshFailure(JsonObject entry, string status)
    {
        var (errorCode, description) = RefreshError(entry);
        var message = description
            ?? $"Semantic model refresh {status.ToLowerInvariant()}" + (errorCode is null ? string.Empty : $" ({errorCode})");
        return new PowerBiApiException(message, errorCode: errorCode, requestId: entry.Str("requestId"), details: entry);
    }

    private JsonObject GetObject(string path, string emptyMessage)
    {
        var response = Get(path);
        Expect(response, 200);
        return JsonOrNone(response) as JsonObject ?? throw new PowerBiApiException(emptyMessage);
    }

    private List<JsonObject> GetList(string path, string emptyMessage, string missingValueMessage, IReadOnlyDictionary<string, string>? query = null)
    {
        var response = Get(path, query);
        Expect(response, 200);
        if (JsonOrNone(response) is not JsonObject result)
        {
            throw new PowerBiApiException(emptyMessage);
        }

        if (result["value"] is not JsonArray value)
        {
            throw new PowerBiApiException(missingValueMessage);
        }

        return [.. value.Objects()];
    }

    private ApiResponse Get(string path, IReadOnlyDictionary<string, string>? query = null) => Send(HttpMethod.Get, path, query);

    private ApiResponse Send(HttpMethod method, string path, IReadOnlyDictionary<string, string>? query = null, JsonNode? json = null) =>
        _transport.Send(method, Url(path), query, json is null ? null : RestTransport.JsonContent(json));

    private string Url(string path) => $"{BaseUrl}/{path.TrimStart('/')}";

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static void Expect(ApiResponse response, params int[] ok)
    {
        if (!ok.Contains(response.StatusCode))
        {
            throw ApiError(response);
        }
    }

    private static JsonNode? JsonOrNone(ApiResponse response) =>
        RestTransport.JsonOrNone(response, (message, status, details) => new PowerBiApiException(message, status, details: details));

    private static PowerBiApiException ApiError(ApiResponse response)
    {
        var details = RestTransport.ErrorDetails(response);
        var message = $"Power BI API request failed with HTTP {response.StatusCode}";
        string? errorCode = null;
        string? requestId = null;
        if (details is JsonObject obj)
        {
            if (obj.Obj("error") is { } error)
            {
                message = error.Str("message") is { Length: > 0 } m ? m : message;
                errorCode = error.Str("code") is { Length: > 0 } c ? c : error.Str("errorCode");
            }
            else
            {
                message = obj.Str("message") is { Length: > 0 } m ? m : message;
                errorCode = obj.Str("errorCode") is { Length: > 0 } c ? c : obj.Str("code");
            }

            requestId = obj.Str("requestId");
        }

        return new PowerBiApiException(message, response.StatusCode, errorCode, requestId, details);
    }

    public void Dispose() => _transport.Dispose();
}
