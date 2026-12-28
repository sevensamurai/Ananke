using System.Text.Json;
using Google.GenAI.Types;
using GType = Google.GenAI.Types.Type;

namespace Ananke.Orchestration.Google;

/// <summary>
/// Converts a standard JSON Schema string into Google GenAI's <see cref="Schema"/> type tree.
/// Handles the common subset used by Ananke: object, array, string, number, integer, boolean, enum, and anyOf.
/// </summary>
internal static class JsonSchemaConverter
{
    /// <summary>
    /// Parses a JSON Schema string and converts it to a Google <see cref="Schema"/>.
    /// </summary>
    public static Schema Convert(string jsonSchema)
    {
        using var doc = JsonDocument.Parse(jsonSchema);
        return ConvertElement(doc.RootElement);
    }

    private static Schema ConvertElement(JsonElement element)
    {
        var schema = element.TryGetProperty("anyOf", out var anyOfProp) && anyOfProp.ValueKind == JsonValueKind.Array
            ? ConvertAnyOf(anyOfProp)
            : new Schema();

        if (element.TryGetProperty("type", out var typeProp))
        {
            var types = typeProp.ValueKind == JsonValueKind.Array
                ? typeProp.EnumerateArray().Select(t => t.GetString()).ToList()
                : [typeProp.GetString()];

            if (types.Contains("null"))
                schema.Nullable = true;

            schema.Type = types.FirstOrDefault(t => t is not "null") switch
            {
                "string" => GType.String,
                "number" => GType.Number,
                "integer" => GType.Integer,
                "boolean" => GType.Boolean,
                "array" => GType.Array,
                "object" => GType.Object,
                _ => GType.String
            };
        }

        // A branch folded into this schema keeps what it said: an enum's numbers are named only there.
        if (element.TryGetProperty("description", out var descProp) && descProp.GetString() is { Length: > 0 } text)
            schema.Description = schema.Description is { } branch && branch != text
                ? $"{text} ({branch})"
                : text;

        // The Gemini API takes no additionalProperties, so the description says what a map's values are.
        if (element.TryGetProperty("additionalProperties", out var valueProp) && valueProp.ValueKind == JsonValueKind.Object)
        {
            var note = $"Each value matches the JSON Schema {valueProp.GetRawText()}";
            schema.Description = schema.Description is { } own ? $"{own} ({note})" : note;
        }

        if (element.TryGetProperty("title", out var titleProp))
            schema.Title = titleProp.GetString();

        if (element.TryGetProperty("enum", out var enumProp) && enumProp.ValueKind == JsonValueKind.Array)
        {
            // Gemini's enum holds only strings, and it refuses a request with an empty one.
            var values = enumProp.EnumerateArray()
                .Where(e => e.ValueKind is JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(value => value.Length > 0)
                .ToList();

            if (values.Count > 0)
                schema.Enum = values;
        }

        if (element.TryGetProperty("properties", out var propsProp) && propsProp.ValueKind == JsonValueKind.Object)
        {
            schema.Properties = new Dictionary<string, Schema>();
            foreach (var prop in propsProp.EnumerateObject())
                schema.Properties[prop.Name] = ConvertElement(prop.Value);
        }

        if (element.TryGetProperty("required", out var reqProp) && reqProp.ValueKind == JsonValueKind.Array)
        {
            schema.Required = reqProp.EnumerateArray()
                .Select(e => e.GetString()!)
                .ToList();
        }

        if (element.TryGetProperty("items", out var itemsProp))
            schema.Items = ConvertElement(itemsProp);

        return schema;
    }

    /// <summary>
    /// Gemini says null with <see cref="Schema.Nullable"/>, not with a branch, so a null branch sets that
    /// and the only branch left, when there is one, is the schema itself.
    /// </summary>
    private static Schema ConvertAnyOf(JsonElement anyOf)
    {
        var branches = anyOf.EnumerateArray().Where(b => !IsNull(b)).Select(ConvertElement).ToList();
        var schema = branches is [var only] ? only : new Schema { AnyOf = branches };

        if (anyOf.EnumerateArray().Any(IsNull))
            schema.Nullable = true;

        return schema;
    }

    private static bool IsNull(JsonElement branch) =>
        branch.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("null");
}
