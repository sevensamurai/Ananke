using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Xml;

namespace Ananke.Orchestration.Agents;

/// <summary>
/// Reads an enum by the names <see cref="JsonSchemaGenerator"/> asks for, or by its number.
/// </summary>
/// <remarks>
/// A converter in the options takes precedence over a <see cref="JsonConverterAttribute"/> on the type,
/// so an enum that has one is left to it.
/// </remarks>
internal sealed class SchemaEnumConverter : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) =>
        typeToConvert.IsEnum && !typeToConvert.IsDefined(typeof(JsonConverterAttribute), inherit: false);

    public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter?)Activator.CreateInstance(typeof(NameConverter<>).MakeGenericType(typeToConvert), options);

    /// <remarks>
    /// <see cref="JsonStringEnumConverter"/> and <see cref="Enum.Parse{TEnum}(string)"/> combine names listed
    /// with commas, which can give another member's value, so a string is read only when it is one name.
    /// </remarks>
    private sealed class NameConverter<TEnum>(JsonSerializerOptions options) : JsonConverter<TEnum>
        where TEnum : struct, Enum
    {
        private readonly JsonConverter<TEnum> _byNumber = JsonMetadataServices.GetEnumConverter<TEnum>(options);

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType is not JsonTokenType.String)
                return _byNumber.Read(ref reader, typeToConvert, options);

            var text = reader.GetString();

            if (!Enum.GetNames<TEnum>().Contains(text, StringComparer.OrdinalIgnoreCase))
                throw new JsonException($"'{text}' is not a {typeof(TEnum).Name}.");

            return Enum.TryParse<TEnum>(text, out var exact) ? exact : Enum.Parse<TEnum>(text!, ignoreCase: true);
        }

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());

        public override TEnum ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            _byNumber.ReadAsPropertyName(ref reader, typeToConvert, options);
    }
}

/// <summary>
/// Reads a <see cref="TimeSpan"/> as the ISO 8601 duration <see cref="JsonSchemaGenerator"/> asks for
/// (<c>PT1H30M</c>), or as the serializer's own <c>01:30:00</c>.
/// </summary>
internal sealed class SchemaDurationConverter : JsonConverter<TimeSpan>
{
    public override TimeSpan Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is not JsonTokenType.String
            || reader.GetString() is not { } text
            || !text.Contains('P'))
        {
            return JsonMetadataServices.TimeSpanConverter.Read(ref reader, typeToConvert, options);
        }

        try
        {
            // XmlConvert has no weeks, which ISO 8601 writes on their own: P2W.
            return text is ['P', .. var weeks, 'W']
                ? TimeSpan.FromDays(checked(7 * int.Parse(weeks, NumberStyles.None, CultureInfo.InvariantCulture)))
                : XmlConvert.ToTimeSpan(text);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            throw new JsonException($"'{text}' is not a duration.", ex);
        }
    }

    public override void Write(Utf8JsonWriter writer, TimeSpan value, JsonSerializerOptions options) =>
        JsonMetadataServices.TimeSpanConverter.Write(writer, value, options);
}
