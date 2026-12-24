using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Ui;
using static FabricTools.Tests.MockHttp;

namespace FabricTools.Tests;

[Collection(SerialConsoleTests.Name)]
public class FabricClientTests
{
    private const string OpLocation = "https://api.fabric.microsoft.com/v1/operations/op-1";
    private const string JobLocation = "https://api.fabric.microsoft.com/v1/workspaces/ws-1/items/it-1/jobs/instances/job-1";

    private static JsonObject O(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void GetWorkspace_Ok_SendsBearer()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"id":"ws","displayName":"W"}""")));
        using var client = http.Fabric();
        Assert.Equal("W", client.GetWorkspace("ws").Str("displayName"));
        Assert.Equal("Bearer tok", http.Requests[0].Authorization);
        Assert.EndsWith("/v1/workspaces/ws", http.Requests[0].Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Lro_PollsUntilSucceeded_ThenFetchesResult()
    {
        var n = 0;
        var http = new MockHttp(r =>
        {
            n++;
            if (r.Method == HttpMethod.Post && r.Path.EndsWith("/getDefinition", StringComparison.Ordinal))
            {
                return Respond(202, null, ("Location", OpLocation), ("x-ms-operation-id", "op-1"), ("Retry-After", "1"));
            }

            if (r.Path.EndsWith("/operations/op-1", StringComparison.Ordinal))
            {
                return Respond(200, n < 3 ? O("""{"status":"Running"}""") : O("""{"status":"Succeeded","error":null}"""));
            }

            if (r.Path.EndsWith("/operations/op-1/result", StringComparison.Ordinal))
            {
                return Respond(200, O("""{"definition":{"format":"ipynb","parts":[]}}"""));
            }

            return Respond(404, O("""{"message":"unexpected"}"""));
        });
        using var client = http.Fabric();
        var result = client.Request(HttpMethod.Post, "/workspaces/ws/notebooks/nb/getDefinition", new Dictionary<string, string> { ["format"] = "ipynb" });
        Assert.Equal("ipynb", result!["definition"]!["format"]!.GetValue<string>());
        Assert.Equal("ipynb", http.Requests[0].Query("format"));
        Assert.Equal([1, 1], http.Sleeps);
        Assert.Equal("application/json", http.Requests[0].ContentType?.Split(';')[0]);
    }

    [Fact]
    public void Lro_FailedRaisesWithServiceMessage()
    {
        var http = new MockHttp(r => r.Method == HttpMethod.Post
            ? Respond(202, null, ("x-ms-operation-id", "op-1"), ("Retry-After", "1"))
            : Respond(200, O("""{"status":"Failed","error":{"errorCode":"Boom","message":"nope"},"requestId":"r1"}""")));
        using var client = http.Fabric();
        var exc = Assert.Throws<FabricApiException>(() => client.Request(HttpMethod.Post, "/x"));
        Assert.Equal("nope", exc.BaseMessage);
        Assert.Equal("Boom", exc.ErrorCode);
        Assert.Equal("nope | errorCode=Boom | status=200 | requestId=r1", exc.Message);
    }

    [Fact]
    public void HttpError_RaisesWithCodeAndRequestId()
    {
        var http = new MockHttp(_ => Respond(404, O("""{"errorCode":"ItemNotFound","message":"missing","requestId":"req-1"}""")));
        using var client = http.Fabric();
        var exc = Assert.Throws<FabricApiException>(() => client.GetItem("ws", "item"));
        Assert.Equal("ItemNotFound", exc.ErrorCode);
        Assert.Equal("req-1", exc.RequestId);
        Assert.Contains("missing", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HttpError_NonJsonBodyUsesDefaultMessage()
    {
        var http = new MockHttp(_ => Text(500, "oops"));
        using var client = http.Fabric();
        var exc = Assert.Throws<FabricApiException>(() => client.GetItem("ws", "item"));
        Assert.Equal("Fabric API request failed with HTTP 500 | status=500", exc.Message);
        Assert.Equal("oops", exc.Details);
    }

    [Fact]
    public void Lro_DoesNotChangeActivityStatusMessage()
    {
        using var scope = new ConsoleScope();
        var http = new MockHttp(r => r.Method == HttpMethod.Post
            ? Respond(202, null, ("Location", OpLocation), ("x-ms-operation-id", "op-1"), ("Retry-After", "1"))
            : r.Path.EndsWith("/result", StringComparison.Ordinal) ? Respond(200, O("""{"ok":true}""")) : Respond(200, O("""{"status":"Succeeded"}""")));
        using var client = http.Fabric();
        using (ActivityStatus.Busy("notebook: downloading…"))
        {
            client.Request(HttpMethod.Post, "/workspaces/ws/notebooks/nb/getDefinition");
            Assert.Equal("notebook: downloading…", ActivityStatus.CurrentMessage);
        }

        Assert.Equal(["notebook: downloading…"], scope.Err.Lines);
    }

    [Fact]
    public void Lro_ReportsClampedPercent_AndClearsIt()
    {
        using var scope = new ConsoleScope(live: true);
        var states = new Queue<string>(
        [
            """{"status":"Running","percentComplete":null}""",
            """{"status":"Running","percentComplete":40}""",
            """{"status":"Running","percentComplete":150}""",
            """{"status":"Succeeded","percentComplete":100}""",
        ]);
        var http = new MockHttp(r => r.Method == HttpMethod.Post
            ? Respond(202, null, ("x-ms-operation-id", "op-1"), ("Retry-After", "1"))
            : r.Path.EndsWith("/result", StringComparison.Ordinal) ? Respond(200, O("""{"ok":true}""")) : Respond(200, O(states.Dequeue())));
        using var client = http.Fabric();
        using (ActivityStatus.Busy("deploying…"))
        {
            client.Request(HttpMethod.Post, "/x");
        }

        var output = scope.Live!.ToString();
        Assert.Contains("deploying… 40%", output, StringComparison.Ordinal);
        Assert.Contains("deploying… 100%", output, StringComparison.Ordinal);
        Assert.DoesNotContain("150%", output, StringComparison.Ordinal);
        Assert.Equal(40, FabricClient.OperationPercent(O("""{"percentComplete":40}""")));
        Assert.Null(FabricClient.OperationPercent(O("""{"percentComplete":true}""")));
        Assert.Equal(0, FabricClient.OperationPercent(O("""{"percentComplete":-5}""")));
    }

    [Fact]
    public void Lro_StatuslessPayloadIsFinalResource()
    {
        var http = new MockHttp(r => r.Method == HttpMethod.Post
            ? Respond(202, null, ("Location", OpLocation))
            : Respond(200, O("""{"id":"new"}""")));
        using var client = http.Fabric();
        Assert.Equal("new", client.Request(HttpMethod.Post, "/x").Str("id"));
        Assert.Equal([FabricClient.DefaultRetryAfterSeconds], http.Sleeps);
    }

    [Fact]
    public void Lro_ResultNotFoundReturnsStatePayload()
    {
        var http = new MockHttp(r => r.Method == HttpMethod.Post
            ? Respond(202, null, ("x-ms-operation-id", "op-1"))
            : r.Path.EndsWith("/result", StringComparison.Ordinal) ? Respond(404) : Respond(200, O("""{"status":"Succeeded"}""")));
        using var client = http.Fabric();
        Assert.Equal("Succeeded", client.Request(HttpMethod.Post, "/x").Str("status"));
    }

    [Fact]
    public void Lro_MissingHeadersRaises()
    {
        var http = new MockHttp(_ => Respond(202));
        using var client = http.Fabric();
        var exc = Assert.Throws<FabricApiException>(() => client.Request(HttpMethod.Post, "/x"));
        Assert.Contains("missing Location and x-ms-operation-id", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Request_NoWaitReturnsAcceptedEnvelope()
    {
        var http = new MockHttp(_ => Respond(202, null, ("Location", OpLocation), ("x-ms-operation-id", "op-1")));
        using var client = http.Fabric();
        var result = client.Request(HttpMethod.Post, "/x", wait: false);
        Assert.Equal("Accepted", result.Str("status"));
        Assert.Equal("op-1", result.Str("operationId"));
        Assert.Equal(OpLocation, result.Str("location"));
    }

    [Fact]
    public void InvalidJsonRaises()
    {
        var http = new MockHttp(_ => Text(200, "not json"));
        using var client = http.Fabric();
        var exc = Assert.Throws<FabricApiException>(() => client.GetWorkspace("ws"));
        Assert.Equal("Response was not valid JSON", exc.BaseMessage);
    }

    private static MockHttp ApplyChangesHttp(params string[] statuses)
    {
        var queue = new Queue<string>(statuses);
        MockHttp? http = null;
        http = new MockHttp(r =>
        {
            Assert.True(http!.Requests.Count <= 10, "apply changes kept polling");
            return r.Method == HttpMethod.Post
                ? Respond(202, null, ("Location", "https://api.fabric.microsoft.com/v1/workspaces/ws/items/df/jobs/instances/job-1"), ("Retry-After", "1"))
                : Respond(200, new JsonObject { ["id"] = "job-1", ["status"] = queue.Dequeue() });
        });
        return http;
    }

    [Fact]
    public void RunDataflowApplyChanges_PollsJobInstanceUntilCompleted()
    {
        var http = ApplyChangesHttp("InProgress", "Completed");
        using var client = http.Fabric();
        Assert.Equal("Completed", client.RunDataflowApplyChanges("ws", "df").Str("status"));
        Assert.EndsWith("/workspaces/ws/dataflows/df/jobs/applyChanges/instances", http.Requests[0].Path, StringComparison.Ordinal);
        Assert.Equal(string.Empty, http.Requests[0].Body);
        Assert.All(http.Requests.Skip(1), r => Assert.EndsWith("/workspaces/ws/items/df/jobs/instances/job-1", r.Path, StringComparison.Ordinal));
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal([1, FabricClient.DefaultRetryAfterSeconds], http.Sleeps);
    }

    [Fact]
    public void RunDataflowApplyChanges_FailedJobThrows()
    {
        var http = ApplyChangesHttp("InProgress", "Failed");
        using var client = http.Fabric();
        Assert.Throws<FabricApiException>(() => client.RunDataflowApplyChanges("ws", "df"));
    }

    [Fact]
    public void OperationAndJobStatuses_AreSeparate()
    {
        Assert.False(JobStatus.IsFailed(OperationStatus.Succeeded));
        Assert.NotEqual(JobStatus.Completed, OperationStatus.Succeeded);
        Assert.True(JobStatus.IsFailed("Deduped"));
        Assert.False(OperationStatus.IsFailed("Deduped"));
    }

    [Fact]
    public void ListWorkspaces_FollowsContinuationToken()
    {
        var http = new MockHttp(r => r.Query("continuationToken") is null
            ? Respond(200, O("""{"value":[{"id":"a"}],"continuationToken":"t1"}"""))
            : Respond(200, O("""{"value":[{"id":"b"}]}""")));
        using var client = http.Fabric();
        Assert.Equal(["a", "b"], client.ListWorkspaces().Select(w => w.Str("id")));
        Assert.Equal("t1", http.Requests[1].Query("continuationToken"));
    }

    [Fact]
    public void ListItems_PassesTypeAndKeepsItWhilePaging()
    {
        var http = new MockHttp(r => r.Query("continuationToken") is null
            ? Respond(200, O("""{"value":[{"id":"a"}],"continuationToken":"t1"}"""))
            : Respond(200, O("""{"value":[{"id":"b"}],"continuationToken":""}""")));
        using var client = http.Fabric();
        Assert.Equal(2, client.ListItems("ws", "Notebook").Count);
        Assert.All(http.Requests, r => Assert.Equal("Notebook", r.Query("type")));
    }

    [Fact]
    public void ListItems_EmptyTypeSendsNoQuery()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"value":[]}""")));
        using var client = http.Fabric();
        client.ListItems("ws", string.Empty);
        Assert.Equal(string.Empty, http.Requests[0].Uri.Query);
    }

    [Fact]
    public void ListPaginated_RejectsNonListValue()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"value":{"id":"a"}}""")));
        using var client = http.Fabric();
        var exc = Assert.Throws<FabricApiException>(() => client.ListWorkspaces());
        Assert.Contains("value is not a list", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunOnDemandItemJob_ParsesLocation()
    {
        var http = new MockHttp(_ => Respond(202, null, ("Location", JobLocation), ("Retry-After", "30")));
        using var client = http.Fabric();
        var job = client.RunOnDemandItemJob("ws-1", "it-1", "RunNotebook");
        Assert.Equal(HttpMethod.Post, http.Requests[0].Method);
        Assert.EndsWith("/workspaces/ws-1/items/it-1/jobs/RunNotebook/instances", http.Requests[0].Path, StringComparison.Ordinal);
        Assert.Equal(string.Empty, http.Requests[0].Body);
        Assert.Equal("job-1", job.JobInstanceId);
        Assert.Equal(JobLocation, job.Location);
        Assert.Equal(30, job.RetryAfter);
    }

    [Fact]
    public void RunOnDemandItemJob_SendsExecutionData()
    {
        var http = new MockHttp(_ => Respond(202, null, ("Location", JobLocation)));
        using var client = http.Fabric();
        client.RunOnDemandItemJob("ws-1", "it-1", "Refresh", O("""{"executeOption":"ApplyChangesIfNeeded"}"""));
        Assert.Equal("""{"executionData":{"executeOption":"ApplyChangesIfNeeded"}}""", http.Requests[0].Body);
    }

    [Fact]
    public void RunOnDemandItemJob_LocationWithoutInstanceId()
    {
        const string location = "https://api.fabric.microsoft.com/v1/workspaces/ws-1/items/it-1/jobs/instances?jobType=Execute";
        var http = new MockHttp(_ => Respond(202, null, ("Location", location)));
        using var client = http.Fabric();
        var job = client.RunOnDemandItemJob("ws-1", "it-1", "Execute");
        Assert.Null(job.JobInstanceId);
        Assert.Equal(location, job.Location);
    }

    [Fact]
    public void RunOnDemandItemJob_ErrorRaises()
    {
        var http = new MockHttp(_ => Respond(400, O("""{"errorCode":"InvalidJobType","message":"bad job"}""")));
        using var client = http.Fabric();
        Assert.Equal("InvalidJobType", Assert.Throws<FabricApiException>(() => client.RunOnDemandItemJob("ws-1", "it-1", "Nope")).ErrorCode);
    }

    private static ItemJobStart Job(string? instance = "job-1", string? location = JobLocation) =>
        new("ws-1", "it-1", "Pipeline", instance, location, 1);

    [Fact]
    public void WaitForItemJob_PollsUntilCompleted()
    {
        var states = new Queue<string>(["InProgress", "NotStarted", "Completed"]);
        var http = new MockHttp(_ => Respond(200, new JsonObject { ["status"] = states.Dequeue() }, ("Retry-After", "7")));
        using var client = http.Fabric();
        var polled = new List<string?>();
        var result = client.WaitForItemJob(Job(), p => polled.Add(p.Str("status")));
        Assert.Equal("Completed", result.Str("status"));
        Assert.Equal(["InProgress", "NotStarted"], polled);
        Assert.Equal([1, 7, 7], http.Sleeps);
        Assert.EndsWith("/workspaces/ws-1/items/it-1/jobs/instances/job-1", http.Requests[0].Path, StringComparison.Ordinal);
    }

    [Fact]
    public void WaitForItemJob_UsesLocationWithoutInstanceId()
    {
        const string location = "https://api.fabric.microsoft.com/v1/custom/poll";
        var http = new MockHttp(_ => Respond(200, O("""{"status":"Completed"}""")));
        using var client = http.Fabric();
        client.WaitForItemJob(Job(instance: null, location: location));
        Assert.Equal(location, http.Requests[0].Uri.ToString());
    }

    [Fact]
    public void WaitForItemJob_WithoutLocationRaises()
    {
        using var client = new MockHttp(_ => Respond(500)).Fabric();
        var exc = Assert.Throws<FabricApiException>(() => client.WaitForItemJob(Job(instance: null, location: null)));
        Assert.Contains("missing Location", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WaitForItemJob_FailedUsesFailureReason()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"status":"Failed","failureReason":{"message":"cell 3 failed","errorCode":"NotebookError","requestId":"rq"}}""")));
        using var client = http.Fabric();
        var exc = Assert.Throws<FabricApiException>(() => client.WaitForItemJob(Job()));
        Assert.Equal("cell 3 failed | errorCode=NotebookError | requestId=rq", exc.Message);
    }

    [Fact]
    public void WaitForItemJob_FailedWithoutReason()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"status":"Cancelled"}""")));
        using var client = http.Fabric();
        Assert.Equal("Fabric job cancelled", Assert.Throws<FabricApiException>(() => client.WaitForItemJob(Job())).Message);
    }

    [Fact]
    public void WaitForItemJob_DedupedRaises()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"status":"Deduped"}""")));
        using var client = http.Fabric();
        var exc = Assert.Throws<FabricApiException>(() => client.WaitForItemJob(Job()));
        Assert.Equal("Deduped", exc.ErrorCode);
        Assert.StartsWith("Fabric job skipped: another run of this job type is in progress", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryPipelineActivityRuns_Paginates()
    {
        var http = new MockHttp(r => r.Json!["continuationToken"] is null
            ? Respond(200, O("""{"value":[{"activityName":"A"}],"continuationToken":"next"}"""))
            : Respond(200, O("""{"value":[{"activityName":"B"},"junk"]}""")));
        using var client = http.Fabric();
        var runs = client.QueryPipelineActivityRuns("ws", "job", "2026-01-01T00:00:00Z", "2026-01-02T00:00:00Z");
        Assert.Equal(["A", "B"], runs.Select(r => r.Str("activityName")));
        Assert.EndsWith("/workspaces/ws/datapipelines/pipelineruns/job/queryactivityruns", http.Requests[0].Path, StringComparison.Ordinal);
        Assert.Equal("2026-01-01T00:00:00Z", http.Requests[0].Json.Str("lastUpdatedAfter"));
        Assert.Equal("next", http.Requests[1].Json.Str("continuationToken"));
    }

    [Fact]
    public void QueryPipelineActivityRuns_AcceptsBareList()
    {
        var http = new MockHttp(_ => Respond(200, JsonNode.Parse("""[{"activityName":"A"}]""")));
        using var client = http.Fabric();
        Assert.Single(client.QueryPipelineActivityRuns("ws", "job", "a", "b"));
    }
}
