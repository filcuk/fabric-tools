using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Auth;
using FabricTools.Ui;

namespace FabricTools.Clients;

/// <summary>
/// Accepted on-demand item job (Job Scheduler 202 response), or a listed run to attach to (<paramref name="StartedAt"/> set).
/// </summary>
public sealed record ItemJobStart(
    string WorkspaceId,
    string ItemId,
    string JobType,
    string? JobInstanceId,
    string? Location,
    int RetryAfter,
    DateTimeOffset? StartedAt = null);

/// <summary>Fabric Core REST client with long-running-operation polling (mirrors <c>fabric_tools.client</c>).</summary>
public sealed class FabricClient : IServiceClient
{
    public const string DefaultBaseUrl = "https://api.fabric.microsoft.com/v1";
    public const int DefaultRetryAfterSeconds = 5;
    private readonly RestTransport _transport;
    private readonly Action<int>? _sleep;

    /// <summary>
    /// <paramref name="endpoints"/> defaults to <see cref="ServiceEndpoints.Resolve"/> (environment). Explicit
    /// <paramref name="baseUrl"/> / <paramref name="getToken"/> win; under an override the default token is the fake one.
    /// </summary>
    public FabricClient(
        TokenProvider? getToken = null,
        string? baseUrl = null,
        HttpMessageHandler? handler = null,
        Action<int>? sleep = null,
        TimeSpan? timeout = null,
        ServiceEndpoints? endpoints = null)
    {
        endpoints ??= ServiceEndpoints.Resolve();
        getToken ??= endpoints.Token is { } fake ? () => fake : TokenProviders.For(scope: AuthScopes.Fabric);
        _transport = new RestTransport(getToken, handler, timeout);
        BaseUrl = (baseUrl ?? endpoints.FabricBaseUrl).TrimEnd('/');
        _sleep = sleep;
    }

    public string BaseUrl { get; }

    /// <summary>Acquire a token now so the first API call is not the first auth wait.</summary>
    public void EnsureAuthenticated() => _transport.EnsureAuthenticated();

    /// <summary>Send a request. With <paramref name="wait"/>, 202 responses are polled to completion.</summary>
    public JsonNode? Request(
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string>? query = null,
        JsonNode? json = null,
        bool wait = true)
    {
        var response = Send(method, path, query, json);
        if (wait && response.StatusCode == 202)
        {
            return WaitForOperation(response);
        }

        if (response.StatusCode is 200 or 201)
        {
            return JsonOrNone(response);
        }

        if (response.StatusCode == 202)
        {
            return new JsonObject
            {
                ["status"] = "Accepted",
                ["operationId"] = response.Header("x-ms-operation-id"),
                ["location"] = response.Header("Location"),
            };
        }

        throw ApiError(response);
    }

    /// <summary>GET /workspaces/{workspaceId}.</summary>
    public JsonObject GetWorkspace(string workspaceId) =>
        Request(HttpMethod.Get, $"/workspaces/{workspaceId}") as JsonObject
        ?? throw new FabricApiException("Unexpected empty workspace response");

    /// <summary>GET /workspaces (all pages).</summary>
    public IReadOnlyList<JsonObject> ListWorkspaces() => ListPaginated("/workspaces");

    /// <summary>GET /workspaces/{workspaceId}/items/{itemId}.</summary>
    public JsonObject GetItem(string workspaceId, string itemId) =>
        Request(HttpMethod.Get, $"/workspaces/{workspaceId}/items/{itemId}") as JsonObject
        ?? throw new FabricApiException("Unexpected empty item response");

    /// <summary>GET /workspaces/{workspaceId}/items (all pages; optional Fabric <c>type</c> filter).</summary>
    public IReadOnlyList<JsonObject> ListItems(string workspaceId, string? type = null) =>
        ListPaginated(
            $"/workspaces/{workspaceId}/items",
            string.IsNullOrEmpty(type) ? null : new Dictionary<string, string> { ["type"] = type });

    /// <summary>
    /// Dataflow Apply Changes job, waited (UI Save / publish for refresh). The <c>Location</c> is a job instance,
    /// so it is polled with <see cref="WaitForItemJob"/> (ends on <c>Completed</c>), not as an operation. User
    /// identity only; this Fabric API does not support service principals.
    /// </summary>
    public JsonObject RunDataflowApplyChanges(string workspaceId, string dataflowId) =>
        WaitForItemJob(StartItemJob(
            $"/workspaces/{workspaceId}/dataflows/{dataflowId}/jobs/applyChanges/instances",
            workspaceId,
            dataflowId,
            "ApplyChanges",
            body: null));

    /// <summary>POST …/items/{id}/jobs/{jobType}/instances (no wait); poll with <see cref="WaitForItemJob"/>.</summary>
    public ItemJobStart RunOnDemandItemJob(string workspaceId, string itemId, string jobType, JsonObject? executionData = null)
    {
        var body = executionData is { Count: > 0 } ? new JsonObject { ["executionData"] = executionData.DeepClone() } : null;
        return StartItemJob($"/workspaces/{workspaceId}/items/{itemId}/jobs/{jobType}/instances", workspaceId, itemId, jobType, body);
    }

    private ItemJobStart StartItemJob(string path, string workspaceId, string itemId, string jobType, JsonObject? body)
    {
        var response = Send(HttpMethod.Post, path, json: body);
        if (response.StatusCode is not (200 or 201 or 202))
        {
            throw ApiError(response);
        }

        var location = response.Header("Location");
        location = string.IsNullOrEmpty(location) ? null : location;
        return new ItemJobStart(
            workspaceId,
            itemId,
            jobType,
            RestTransport.IdAfterSegment(location, "instances"),
            location,
            RestTransport.ParseRetryAfter(response.Header("Retry-After"), DefaultRetryAfterSeconds));
    }

    /// <summary>GET …/items/{id}/jobs/instances/{jobInstanceId}.</summary>
    public JsonObject GetItemJobInstance(string workspaceId, string itemId, string jobInstanceId) =>
        Request(HttpMethod.Get, $"/workspaces/{workspaceId}/items/{itemId}/jobs/instances/{jobInstanceId}") as JsonObject
        ?? throw new FabricApiException("Unexpected empty job instance response");

    /// <summary>GET …/items/{id}/jobs/instances (all pages, any job type; the order is not documented).</summary>
    public IReadOnlyList<JsonObject> ListItemJobInstances(string workspaceId, string itemId) =>
        ListPaginated($"/workspaces/{workspaceId}/items/{itemId}/jobs/instances");

    /// <summary>
    /// Poll an item job until <c>Completed</c>. <c>Failed</c> / <c>Cancelled</c> / <c>Deduped</c> raise.
    /// <paramref name="onPoll"/> receives each non-terminal payload.
    /// </summary>
    public JsonObject WaitForItemJob(ItemJobStart job, Action<JsonObject>? onPoll = null, CancellationToken cancel = default)
    {
        string stateUrl;
        if (!string.IsNullOrEmpty(job.JobInstanceId))
        {
            stateUrl = $"{BaseUrl}/workspaces/{job.WorkspaceId}/items/{job.ItemId}/jobs/instances/{job.JobInstanceId}";
        }
        else if (!string.IsNullOrEmpty(job.Location))
        {
            stateUrl = job.Location;
        }
        else
        {
            throw new FabricApiException("Job response missing Location header; cannot poll job status", statusCode: 202);
        }

        var retryAfter = job.RetryAfter;
        while (true)
        {
            RestTransport.Pause(retryAfter, _sleep, cancel);
            var response = _transport.Send(HttpMethod.Get, stateUrl, cancel: cancel);
            retryAfter = RestTransport.ParseRetryAfter(response.Header("Retry-After"), DefaultRetryAfterSeconds);
            if (response.StatusCode != 200)
            {
                throw ApiError(response);
            }

            if (JsonOrNone(response) is not JsonObject payload)
            {
                throw new FabricApiException("Unexpected empty job instance response");
            }

            var status = payload.Str("status");
            if (status == JobStatus.Completed)
            {
                return payload;
            }

            if (JobStatus.IsFailed(status))
            {
                throw JobFailure(payload, status);
            }

            onPoll?.Invoke(payload);
        }
    }

    /// <summary>
    /// POST …/datapipelines/pipelineruns/{jobInstanceId}/queryactivityruns (ISO-8601 UTC bounds). Collects
    /// all pages; accepts a bare list or a <c>value</c> + <c>continuationToken</c> envelope.
    /// </summary>
    public IReadOnlyList<JsonObject> QueryPipelineActivityRuns(string workspaceId, string jobInstanceId, string updatedAfter, string updatedBefore)
    {
        var path = $"/workspaces/{workspaceId}/datapipelines/pipelineruns/{jobInstanceId}/queryactivityruns";
        var body = new JsonObject
        {
            ["filters"] = new JsonArray(),
            ["orderBy"] = new JsonArray(new JsonObject { ["orderBy"] = "ActivityRunStart", ["order"] = "ASC" }),
            ["lastUpdatedAfter"] = updatedAfter,
            ["lastUpdatedBefore"] = updatedBefore,
        };
        var runs = new List<JsonObject>();
        while (true)
        {
            var result = Request(HttpMethod.Post, path, json: body, wait: false);
            if (result is JsonArray list)
            {
                runs.AddRange(list.Objects());
                break;
            }

            if (result is not JsonObject envelope)
            {
                break;
            }

            runs.AddRange(envelope.Arr("value").Objects());
            var token = envelope.Str("continuationToken");
            if (string.IsNullOrEmpty(token))
            {
                break;
            }

            body = (JsonObject)body.DeepClone();
            body["continuationToken"] = token;
        }

        return runs;
    }

    private List<JsonObject> ListPaginated(string path, IReadOnlyDictionary<string, string>? query = null)
    {
        var items = new List<JsonObject>();
        var current = query is null ? null : new Dictionary<string, string>(query);
        while (true)
        {
            if (Request(HttpMethod.Get, path, current is { Count: > 0 } ? current : null) is not JsonObject result)
            {
                throw new FabricApiException($"Unexpected empty list response for {path}");
            }

            var page = result["value"];
            if (page is not null and not JsonArray)
            {
                throw new FabricApiException($"Unexpected list response for {path}: value is not a list");
            }

            foreach (var entry in page as JsonArray ?? [])
            {
                items.Add(entry as JsonObject ?? throw new FabricApiException($"Unexpected list entry for {path}: expected object"));
            }

            var token = result.Str("continuationToken");
            if (string.IsNullOrEmpty(token))
            {
                break;
            }

            current = query is null ? [] : new Dictionary<string, string>(query);
            current["continuationToken"] = token;
        }

        return items;
    }

    /// <summary>Poll a 202 Accepted response until the operation finishes; return the result body.</summary>
    internal JsonNode? WaitForOperation(ApiResponse response)
    {
        if (response.StatusCode is 200 or 201)
        {
            return JsonOrNone(response);
        }

        if (response.StatusCode != 202)
        {
            throw ApiError(response);
        }

        var operationId = response.Header("x-ms-operation-id");
        var location = response.Header("Location");
        var retryAfter = RestTransport.ParseRetryAfter(response.Header("Retry-After"), DefaultRetryAfterSeconds);
        if (string.IsNullOrEmpty(location) && string.IsNullOrEmpty(operationId))
        {
            throw new FabricApiException("LRO response missing Location and x-ms-operation-id headers", statusCode: 202);
        }

        var stateUrl = string.IsNullOrEmpty(location) ? $"{BaseUrl}/operations/{operationId}" : location;
        try
        {
            return PollOperation(stateUrl, string.IsNullOrEmpty(operationId) ? null : operationId, retryAfter);
        }
        finally
        {
            ActivityStatus.SetPercent(null);
        }
    }

    private JsonNode? PollOperation(string stateUrl, string? operationId, int retryAfter)
    {
        while (true)
        {
            RestTransport.Pause(retryAfter, _sleep);
            var state = _transport.Send(HttpMethod.Get, stateUrl);
            retryAfter = RestTransport.ParseRetryAfter(state.Header("Retry-After"), retryAfter);
            if (state.StatusCode is not (200 or 201))
            {
                throw ApiError(state);
            }

            var payload = JsonOrNone(state);
            var status = payload.Str("status");

            // Some Location URLs eventually return the final resource (no status field).
            if (status is null)
            {
                return payload;
            }

            if (status == OperationStatus.Succeeded)
            {
                return FetchOperationResult(operationId, state, payload);
            }

            if (OperationStatus.IsFailed(status))
            {
                var error = payload.Obj("error");
                var message = error.Str("message") is { Length: > 0 } m ? m : "Fabric long-running operation failed";
                var errorCode = error.Str("errorCode") is { Length: > 0 } c ? c : error.Str("code");
                throw new FabricApiException(message, state.StatusCode, errorCode, payload.Str("requestId"), (object?)error ?? payload);
            }

            if (OperationPercent(payload) is { } percent)
            {
                ActivityStatus.SetPercent(percent);
            }

            // Still running: prefer Location from the latest response when present.
            if (state.Header("Location") is { Length: > 0 } next)
            {
                stateUrl = next;
            }
        }
    }

    private JsonNode? FetchOperationResult(string? operationId, ApiResponse state, JsonNode? statePayload)
    {
        var resultUrl = operationId is not null ? $"{BaseUrl}/operations/{operationId}/result" : state.Header("Location");
        if (string.IsNullOrEmpty(resultUrl))
        {
            return statePayload;
        }

        var result = _transport.Send(HttpMethod.Get, resultUrl);
        if (result.StatusCode == 404)
        {
            // Some LROs have no result payload.
            return statePayload;
        }

        if (result.StatusCode is not (200 or 201))
        {
            throw ApiError(result);
        }

        return JsonOrNone(result);
    }

    internal static int? OperationPercent(JsonNode? payload)
    {
        if (payload is not JsonObject obj || obj["percentComplete"] is not JsonValue value
            || value.GetValueKind() != JsonValueKind.Number || !value.TryGetValue<int>(out var percent))
        {
            return null;
        }

        return Math.Clamp(percent, 0, 100);
    }

    private static FabricApiException JobFailure(JsonObject payload, string status)
    {
        var reason = payload.Obj("failureReason");
        var message = $"Fabric job {status.ToLowerInvariant()}";
        string? errorCode = null;
        if (status == "Deduped")
        {
            message = "Fabric job skipped: another run of this job type is in progress";
            errorCode = "Deduped";
        }

        string? requestId = null;
        if (reason is not null)
        {
            message = reason.Str("message") is { Length: > 0 } m ? m : message;
            errorCode = reason.Str("errorCode") is { Length: > 0 } c ? c : errorCode;
            requestId = reason.Str("requestId");
        }

        return new FabricApiException(message, errorCode: errorCode, requestId: requestId, details: payload);
    }

    private ApiResponse Send(HttpMethod method, string path, IReadOnlyDictionary<string, string>? query = null, JsonNode? json = null)
    {
        var url = path.StartsWith("http", StringComparison.Ordinal) ? path : $"{BaseUrl}/{path.TrimStart('/')}";
        HttpContent? content = json is not null ? RestTransport.JsonContent(json)
            : method == HttpMethod.Get || method == HttpMethod.Delete ? null
            : RestTransport.EmptyJsonContent();
        return _transport.Send(method, url, query, content);
    }

    private static JsonNode? JsonOrNone(ApiResponse response) =>
        RestTransport.JsonOrNone(response, (message, status, details) => new FabricApiException(message, status, details: details));

    private static FabricApiException ApiError(ApiResponse response)
    {
        var details = RestTransport.ErrorDetails(response);
        var message = $"Fabric API request failed with HTTP {response.StatusCode}";
        string? errorCode = null;
        string? requestId = null;
        if (details is JsonObject obj)
        {
            message = obj.Str("message") is { Length: > 0 } m ? m : message;
            errorCode = obj.Str("errorCode");
            requestId = obj.Str("requestId");
        }

        return new FabricApiException(message, response.StatusCode, errorCode, requestId, details);
    }

    public void Dispose() => _transport.Dispose();
}
