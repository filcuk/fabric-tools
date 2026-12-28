using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.Pipeline;

/// <summary>
/// <c>--parameter</c> values for <c>pipeline run</c>, converted to the types the pipeline declares in
/// <c>properties.parameters</c> of <c>pipeline-content.json</c>.
/// </summary>
public static class PipelineParameters
{
    /// <summary>Reads the definition of <paramref name="target"/> and builds <c>executionData.parameters</c>.</summary>
    public static JsonObject Build(FabricClient client, Target target, IReadOnlyList<JobParameter> parameters)
    {
        var payloads = PipelineDefinition.PartPayloads(PipelineOps.GetDefinition(client, target.WorkspaceId, target.ItemId!));
        JsonNode? content = null;
        if (payloads.TryGetValue(PipelineDefinition.ContentPart, out var bytes) && bytes.Length > 0)
        {
            try
            {
                content = JsonNode.Parse(bytes);
            }
            catch (JsonException exc)
            {
                throw new ParseException($"cannot read the pipeline parameters: {exc.Message}");
            }
        }

        return Convert(Declared(content), parameters);
    }

    /// <summary>Declared parameter name → type (lower case; empty when the declaration has none).</summary>
    public static Dictionary<string, string> Declared(JsonNode? content)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (content.Obj("properties").Obj("parameters") is { } declared)
        {
            foreach (var (name, spec) in declared)
            {
                result[name] = (spec.Str("type") ?? string.Empty).ToLowerInvariant();
            }
        }

        return result;
    }

    /// <summary><c>{name: value}</c> with each value converted to its declared type.</summary>
    public static JsonObject Convert(IReadOnlyDictionary<string, string> declared, IReadOnlyList<JobParameter> parameters)
    {
        var result = new JsonObject();
        foreach (var parameter in parameters)
        {
            if (!declared.TryGetValue(parameter.Name, out var type))
            {
                throw new ParseException(declared.Count == 0
                    ? $"--parameter {parameter.Name}: the pipeline declares no parameters."
                    : $"--parameter {parameter.Name}: the pipeline has no such parameter; it declares "
                      + string.Join(", ", declared.Keys.Order(StringComparer.Ordinal)) + ".");
            }

            result[parameter.Name] = Value(parameter, type);
        }

        return result;
    }

    private static JsonNode Value(JobParameter parameter, string declared)
    {
        // A suffix must agree with the declaration; secure strings take :string, and a whole number fits a float.
        var asCli = declared switch
        {
            "securestring" => "string",
            "string" or "int" or "float" or "bool" => declared,
            _ => null,
        };
        if (parameter.Type is { } given && given != asCli && !(given == "int" && asCli == "float"))
        {
            throw new ParseException($"--parameter {parameter.Name}: the pipeline declares it as {declared}, not {given}.");
        }

        if (asCli is not null)
        {
            return ItemJobParameters.TypedValue(parameter, asCli);
        }

        if (declared is "array" or "object")
        {
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(parameter.Raw);
            }
            catch (JsonException)
            {
                parsed = null;
            }

            return (declared == "array" ? parsed is JsonArray : parsed is JsonObject)
                ? parsed!
                : throw new ParseException($"--parameter {parameter.Name}: '{parameter.Raw}' is not a JSON {declared}.");
        }

        // A type this tool does not know: let the service decide.
        return JsonValue.Create(parameter.Raw);
    }
}
