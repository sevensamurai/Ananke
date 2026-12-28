using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Ananke.Orchestration.Agents;

public static class JsonSchemaGenerator
{
    private const int MaxDepth = 10;

    /// <summary>
    /// Reads the <c>?</c> a reference type carries, which <see cref="Nullable.GetUnderlyingType"/>
    /// cannot: that annotation lives on the property, not on the type.
    /// </summary>
    private static readonly NullabilityInfoContext Nullability = new();

    /// <summary>
    /// The enum converter a reply is read with, for a property's converter that leaves its value to the serializer.
    /// </summary>
    private static readonly JsonSerializerOptions PropertyJson = new()
    {
        Converters = { new SchemaEnumConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static string Generate<T>() =>
        JsonSerializer.Serialize(GenerateForType(typeof(T)));

    public static Dictionary<string, object> GenerateForType(Type type) =>
        GenerateForType(type, depth: 0);

    private static Dictionary<string, object> GenerateForType(Type type, int depth)
    {
        if (depth > MaxDepth)
            return new Dictionary<string, object> { ["type"] = "object" };

        var properties = new Dictionary<string, object>();
        var required = new List<string>();

        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead))
        {
            if (prop.GetCustomAttribute<JsonIgnoreAttribute>() is not null)
                continue;

            var propName = GetJsonPropertyName(prop);
            properties[propName] = Described(prop, depth + 1);
            required.Add(propName);
        }

        return new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
            ["additionalProperties"] = false
        };
    }

    private static string GetJsonPropertyName(PropertyInfo prop)
    {
        var attr = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
        return attr?.Name ?? prop.Name;
    }

    /// <summary>
    /// One property's schema: its type, what it means, and whether it may be left out.
    /// </summary>
    /// <remarks>
    /// <b>What a field means belongs in the schema, not in a paragraph of the prompt.</b> A
    /// schema-constrained reply is shaped by its schema on every call; a sentence explaining the same
    /// field is read once, competes with everything else in the prompt, and drifts from the type.
    /// </remarks>
    private static Dictionary<string, object> Described(PropertyInfo prop, int depth)
    {
        var underlying = Nullable.GetUnderlyingType(prop.PropertyType);
        var actual = underlying ?? prop.PropertyType;

        // The serializer reads a property through its own converter before its type's.
        var schema = actual.IsEnum && prop.GetCustomAttribute<JsonConverterAttribute>(inherit: false) is { } declared
            ? EnumSchema(actual, underlying is not null, WrittenByPropertyConverter(declared, prop.PropertyType, actual))
            : GetPropertySchema(prop.PropertyType, depth);

        // A reference type's ? is an annotation on the property, so it is read here rather than in
        // GetPropertySchema, which sees only the type — as a dictionary's values and an array's
        // elements do.
        if (underlying is null
            && !prop.PropertyType.IsValueType
            && Nullability.Create(prop).ReadState is NullabilityState.Nullable
            && schema.TryGetValue("type", out var typed)
            && typed is string only)
        {
            schema["type"] = new[] { only, "null" };
        }

        if (prop.GetCustomAttribute<DescriptionAttribute>() is { Description.Length: > 0 } described)
        {
            schema["description"] = schema.TryGetValue("description", out var values)
                ? $"{described.Description} ({values})"
                : described.Description;
        }

        return schema;
    }

    internal static Dictionary<string, object> GetPropertySchema(Type type) =>
        GetPropertySchema(type, depth: 0);

    private static Dictionary<string, object> GetPropertySchema(Type type, int depth)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        var isNullable = underlying is not null;
        var actual = underlying ?? type;

        // Primitives
        if (actual == typeof(string))
            return Typed("string", isNullable);

        if (actual == typeof(int) || actual == typeof(long) ||
            actual == typeof(short) || actual == typeof(byte))
            return Typed("integer", isNullable);

        if (actual == typeof(double) || actual == typeof(float) || actual == typeof(decimal))
            return Typed("number", isNullable);

        if (actual == typeof(bool))
            return Typed("boolean", isNullable);

        // Date / time. A DateOnly is a day, and a model answering an instant for one writes a
        // timestamp that will not parse back into it.
        if (actual == typeof(DateOnly))
            return TypedWithFormat("string", "date", isNullable);

        if (actual == typeof(DateTime) || actual == typeof(DateTimeOffset))
            return TypedWithFormat("string", "date-time", isNullable);

        if (actual == typeof(TimeSpan))
            return TypedWithFormat("string", "duration", isNullable);

        if (actual == typeof(Guid))
            return TypedWithFormat("string", "uuid", isNullable);

        // Enum
        if (actual.IsEnum)
            return EnumSchema(actual, isNullable, WrittenByOwnConverter(actual));

        // Dictionary<TKey, TValue> → additionalProperties
        var dictValueType = GetDictionaryValueType(actual);
        if (dictValueType is not null)
        {
            return new Dictionary<string, object>
            {
                ["type"] = isNullable ? new object[] { "object", "null" } : (object)"object",
                ["additionalProperties"] = GetPropertySchema(dictValueType, depth + 1)
            };
        }

        // Array / collection
        var elementType = GetCollectionElementType(actual);
        if (elementType is not null)
        {
            return new Dictionary<string, object>
            {
                ["type"] = isNullable ? new object[] { "array", "null" } : (object)"array",
                ["items"] = GetPropertySchema(elementType, depth + 1)
            };
        }

        // Depth guard for nested objects
        if (depth >= MaxDepth)
            return new Dictionary<string, object> { ["type"] = "object" };

        // Nested object (non-primitive class or struct, not abstract, not object itself)
        if (!actual.IsPrimitive && actual != typeof(object) && !actual.IsAbstract &&
            (actual.IsClass || (actual.IsValueType && !actual.IsEnum)))
        {
            return GenerateForType(actual, depth + 1);
        }

        return Typed("string", isNullable);
    }

    /// <summary>
    /// An enum's schema: what its converter writes for each member, or its names when that is nothing.
    /// </summary>
    private static Dictionary<string, object> EnumSchema(
        Type enumType, bool isNullable, List<(object Member, JsonElement Value)> written)
    {
        var allowsNull = isNullable || written.Any(w => w.Value.ValueKind is JsonValueKind.Null);

        string[] words = [.. written
            .Where(w => w.Value.ValueKind is JsonValueKind.String)
            .Select(w => w.Value.GetString()!)
            .Distinct()];

        var numbers = written
            .Where(w => w.Value.ValueKind is JsonValueKind.Number)
            .DistinctBy(w => w.Value.GetRawText())
            .ToList();

        // A number does not say which member it is, so the description does.
        var named = words.Length == 0 && numbers.Count > 0
            ? new Dictionary<string, object>
            {
                ["type"] = "integer",
                ["enum"] = numbers.Select(w => (object)w.Value).ToArray(),
                ["description"] = string.Join(", ", numbers.Select(w => $"{w.Value.GetRawText()} = {w.Member}"))
            }
            : new Dictionary<string, object>
            {
                ["type"] = "string",
                ["enum"] = (words.Length > 0 ? words : Enum.GetNames(enumType)).Cast<object>().ToArray()
            };

        // An enum list allows only the values in it, whatever the type beside it says, so null
        // is a branch of its own.
        return allowsNull
            ? new Dictionary<string, object> { ["anyOf"] = new[] { named, Typed("null", isNullable: false) } }
            : named;
    }

    /// <summary>
    /// What the converter an enum type declares writes for each member; empty for a type that declares none.
    /// </summary>
    private static List<(object Member, JsonElement Value)> WrittenByOwnConverter(Type enumType) =>
        enumType.IsDefined(typeof(JsonConverterAttribute), inherit: false)
            ? Written(enumType, member => JsonSerializer.SerializeToElement(member, enumType))
            : [];

    /// <summary>What the converter an enum property declares writes for each member.</summary>
    /// <remarks>
    /// The converter is set on a property, not in the options: one that leaves its value to the serializer
    /// would be called again from there without end.
    /// </remarks>
    private static List<(object Member, JsonElement Value)> WrittenByPropertyConverter(
        JsonConverterAttribute declared, Type propertyType, Type enumType) =>
        Written(enumType, member =>
        {
            var converter = declared.ConverterType is { } converterType
                ? (JsonConverter)Activator.CreateInstance(converterType)!
                : declared.CreateConverter(propertyType)!;

            // A nullable property takes a converter of the enum or of its nullable.
            var holder = JsonTypeInfo.CreateJsonTypeInfo<PropertyHolder>(PropertyJson);
            var value = holder.CreateJsonPropertyInfo(converter.CanConvert(propertyType) ? propertyType : enumType, "value");
            value.CustomConverter = converter;
            value.Get = _ => member;
            holder.Properties.Add(value);

            return JsonSerializer.SerializeToElement(new PropertyHolder(), holder).GetProperty("value");
        });

    /// <summary>
    /// What <paramref name="write"/> gives for each member, which is what its converter reads back. A member
    /// it throws for is left out, so this is empty for a converter that only reads.
    /// </summary>
    private static List<(object Member, JsonElement Value)> Written(Type enumType, Func<object, JsonElement> write)
    {
        var written = new List<(object Member, JsonElement Value)>();

        foreach (object member in Enum.GetValues(enumType))
        {
            try
            {
                written.Add((member, write(member)));
            }
            catch (Exception)
            {
                // A converter may refuse a member with any exception, and a schema can be made without it.
            }
        }

        return written;
    }

    /// <summary>The object a property's converter is run on.</summary>
    private sealed class PropertyHolder;

    private static Type? GetDictionaryValueType(Type type)
    {
        if (!type.IsGenericType)
            return null;

        var def = type.GetGenericTypeDefinition();
        if (def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>) ||
            def == typeof(IReadOnlyDictionary<,>))
            return type.GetGenericArguments()[1];

        return null;
    }

    private static Type? GetCollectionElementType(Type type)
    {
        if (type.IsArray)
            return type.GetElementType();

        if (!type.IsGenericType)
            return null;

        var def = type.GetGenericTypeDefinition();
        if (def == typeof(List<>) || def == typeof(IList<>) ||
            def == typeof(IReadOnlyList<>) || def == typeof(IEnumerable<>) ||
            def == typeof(ICollection<>) || def == typeof(IReadOnlyCollection<>))
            return type.GetGenericArguments()[0];

        return null;
    }

    private static Dictionary<string, object> Typed(string jsonType, bool isNullable) =>
        new() { ["type"] = isNullable ? new[] { jsonType, "null" } : (object)jsonType };

    private static Dictionary<string, object> TypedWithFormat(string jsonType, string format, bool isNullable) =>
        new()
        {
            ["type"] = isNullable ? new[] { jsonType, "null" } : (object)jsonType,
            ["format"] = format
        };
}
