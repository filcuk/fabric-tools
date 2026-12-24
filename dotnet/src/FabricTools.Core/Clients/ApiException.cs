namespace FabricTools.Clients;

/// <summary>
/// REST failure with service details. <see cref="Message"/> matches Python's <c>str(exc)</c>:
/// <c>message | errorCode=… | status=… | requestId=…</c>.
/// </summary>
public abstract class ApiException(
    string message,
    int? statusCode = null,
    string? errorCode = null,
    string? requestId = null,
    object? details = null,
    Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The bare service message (no suffixes).</summary>
    public string BaseMessage { get; } = message;

    public int? StatusCode { get; } = statusCode;

    public string? ErrorCode { get; } = errorCode;

    public string? RequestId { get; } = requestId;

    /// <summary>Parsed error body (<see cref="System.Text.Json.Nodes.JsonNode"/>) or raw text.</summary>
    public object? Details { get; } = details;

    public override string Message
    {
        get
        {
            var parts = new List<string> { BaseMessage };
            if (!string.IsNullOrEmpty(ErrorCode))
            {
                parts.Add($"errorCode={ErrorCode}");
            }

            if (StatusCode is { } status)
            {
                parts.Add($"status={status}");
            }

            if (!string.IsNullOrEmpty(RequestId))
            {
                parts.Add($"requestId={RequestId}");
            }

            return string.Join(" | ", parts);
        }
    }
}

/// <summary>Fabric API call or long-running operation failure.</summary>
public sealed class FabricApiException(
    string message,
    int? statusCode = null,
    string? errorCode = null,
    string? requestId = null,
    object? details = null,
    Exception? inner = null) : ApiException(message, statusCode, errorCode, requestId, details, inner);

/// <summary>Power BI API call or import failure.</summary>
public sealed class PowerBiApiException(
    string message,
    int? statusCode = null,
    string? errorCode = null,
    string? requestId = null,
    object? details = null,
    Exception? inner = null) : ApiException(message, statusCode, errorCode, requestId, details, inner);
