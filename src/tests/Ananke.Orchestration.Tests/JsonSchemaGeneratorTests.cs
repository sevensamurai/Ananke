using System.Text.Json;
using System.Text.Json.Serialization;

using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Agents.Context;
using Ananke.Orchestration.Agents.Middleware;
using Ananke.Orchestration.Agents.Routing;
using Ananke.Orchestration.Planning;
using Shouldly;

namespace Ananke.Orchestration.Tests;

[TestFixture]
public class JsonSchemaGeneratorTests
{
    // ── Primitive types ──────────────────────────────────────────────────────

    private record Primitives
    {
        public string Text { get; init; } = string.Empty;
        public int Count { get; init; }
        public long BigNumber { get; init; }
        public double Rate { get; init; }
        public decimal Amount { get; init; }
        public bool Flag { get; init; }
    }

    [Test]
    public void Generate_FlatPrimitives_CorrectTypes()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(Primitives));

        var props = (Dictionary<string, object>)schema["properties"];
        ((string)((Dictionary<string, object>)props["Text"])["type"]).ShouldBe("string");
        ((string)((Dictionary<string, object>)props["Count"])["type"]).ShouldBe("integer");
        ((string)((Dictionary<string, object>)props["BigNumber"])["type"]).ShouldBe("integer");
        ((string)((Dictionary<string, object>)props["Rate"])["type"]).ShouldBe("number");
        ((string)((Dictionary<string, object>)props["Amount"])["type"]).ShouldBe("number");
        ((string)((Dictionary<string, object>)props["Flag"])["type"]).ShouldBe("boolean");
    }

    // ── Derived properties ───────────────────────────────────────────────────
    // Every property that is emitted is also marked required, so a computed one that cannot be set
    // is demanded from the model and can only be satisfied by declining to answer at all.

    [Test]
    public void Generate_ADerivedProperty_IsNeitherEmittedNorRequired()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(Operation));

        var properties = (Dictionary<string, object>)schema["properties"];
        var required = (List<string>)schema["required"];

        properties.ShouldNotContainKey(nameof(Operation.IsNamed));
        required.ShouldNotContain(nameof(Operation.IsNamed));
    }

    // ── Described properties ─────────────────────────────────────────────────
    // A field explained only in the prompt competes with everything else there and drifts from the
    // type. The schema is applied on every call, so the meaning of a step's answer lives there.

    [Test]
    public void Generate_TheReportAStepAnswersWith_DescribesEveryField()
    {
        var report = (Dictionary<string, object>)
            JsonSchemaGenerator.GenerateForType(typeof(PlanNodeReport))["properties"];
        var operation = (Dictionary<string, object>)
            JsonSchemaGenerator.GenerateForType(typeof(Operation))["properties"];
        var finding = (Dictionary<string, object>)
            JsonSchemaGenerator.GenerateForType(typeof(NodeFinding))["properties"];

        foreach (var (name, schema) in report.Concat(operation).Concat(finding))
        {
            ((Dictionary<string, object>)schema).ShouldContainKey(
                "description", $"{name} reaches the model with no meaning attached");
        }
    }

    [Test]
    public void Generate_AFinding_CarriesWhatItQuotesAsAListOfStrings()
    {
        var finding = (Dictionary<string, object>)
            JsonSchemaGenerator.GenerateForType(typeof(NodeFinding))["properties"];

        finding.ShouldContainKey(nameof(NodeFinding.Quotes));
        var quotes = (Dictionary<string, object>)finding[nameof(NodeFinding.Quotes)];

        quotes["type"].ShouldBe("array");
        ((Dictionary<string, object>)quotes["items"])["type"].ShouldBe("string");
    }

    // ── Nullable types ───────────────────────────────────────────────────────
    // A nullable value type carries the Nullable<T> wrapper; a nullable reference type carries only
    // an annotation, which NullabilityInfoContext reads off the property.

    private record Nullables
    {
        public int? MaybeCount { get; init; }
        public bool? MaybeFlag { get; init; }
        public double? MaybeRate { get; init; }
    }

    [Test]
    public void Generate_NullableValueTypes_IncludeNullType()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(Nullables));
        var props = (Dictionary<string, object>)schema["properties"];

        ((string[])((Dictionary<string, object>)props["MaybeCount"])["type"])
            .ShouldBe(["integer", "null"]);

        ((string[])((Dictionary<string, object>)props["MaybeFlag"])["type"])
            .ShouldBe(["boolean", "null"]);

        ((string[])((Dictionary<string, object>)props["MaybeRate"])["type"])
            .ShouldBe(["number", "null"]);
    }

    // ── Enum ─────────────────────────────────────────────────────────────────

    private enum Status { Pending, Active, Closed }

    private record WithEnum { public Status State { get; init; } }

    [Test]
    public void Generate_EnumProperty_IncludesEnumValues()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(WithEnum));
        var props = (Dictionary<string, object>)schema["properties"];
        var stateSchema = (Dictionary<string, object>)props["State"];

        ((string)stateSchema["type"]).ShouldBe("string");
        var enumValues = (object[])stateSchema["enum"];
        enumValues.ShouldContain("Pending");
        enumValues.ShouldContain("Active");
        enumValues.ShouldContain("Closed");
    }

    private record WithNullableEnum
    {
        public Status? State { get; init; }
        [System.ComponentModel.Description("Where it was")]
        public Status? Before { get; init; }
        public List<Status?> History { get; init; } = [];
    }

    [Test]
    public void Generate_ANullableEnumProperty_IsAnyOfTheEnumAndNull()
    {
        const string nullableStatus =
            """{"anyOf":[{"type":"string","enum":["Pending","Active","Closed"]},{"type":"null"}]""";

        var properties = JsonDocument.Parse(JsonSchemaGenerator.Generate<WithNullableEnum>())
            .RootElement.GetProperty("properties");

        properties.GetProperty("State").GetRawText().ShouldBe(nullableStatus + "}");
        properties.GetProperty("Before").GetRawText()
            .ShouldBe(nullableStatus + ""","description":"Where it was"}""");
        properties.GetProperty("History").GetProperty("items").GetRawText().ShouldBe(nullableStatus + "}");
    }

    [JsonConverter(typeof(LevelConverter))]
    private enum Level { Low, High, Highest = High }

    [JsonConverter(typeof(JsonNumberEnumConverter<Rank>))]
    private enum Rank { First = 1, Second }

    [JsonConverter(typeof(ReadOnlyConverter))]
    private enum Mark { Pass, Fail }

    [JsonConverter(typeof(VerdictConverter))]
    private enum Verdict { Unknown, Pass, Fail }

    [JsonConverter(typeof(AnswerConverter))]
    private enum Answer { None, Yes, No }

    private record WithPartlyWrittenEnums
    {
        public Verdict Verdict { get; init; }
        public Answer Answer { get; init; }
    }

    private record WithConvertedEnums
    {
        public Level Level { get; init; }
        public Level? Before { get; init; }
        public Rank Rank { get; init; }
        [System.ComponentModel.Description("Where it came")]
        public Rank Place { get; init; }
        public Rank? RankBefore { get; init; }
        public Mark Mark { get; init; }
    }

    [Test]
    public void Generate_AnEnumWithItsOwnConverter_ListsWhatTheConverterWrites()
    {
        var properties = JsonDocument.Parse(JsonSchemaGenerator.Generate<WithConvertedEnums>())
            .RootElement.GetProperty("properties");

        properties.GetProperty("Level").GetRawText().ShouldBe("""{"type":"string","enum":["l","h"]}""");
        properties.GetProperty("Before").GetRawText()
            .ShouldBe("""{"anyOf":[{"type":"string","enum":["l","h"]},{"type":"null"}]}""");
    }

    [Test]
    public void Generate_AnEnumWhoseConverterWritesNumbers_ListsAndNamesThem()
    {
        const string number = """{"type":"integer","enum":[1,2],"description":"1 = First, 2 = Second""" + "\"";

        var properties = JsonDocument.Parse(JsonSchemaGenerator.Generate<WithConvertedEnums>())
            .RootElement.GetProperty("properties");

        properties.GetProperty("Rank").GetRawText().ShouldBe(number + "}");
        properties.GetProperty("RankBefore").GetRawText()
            .ShouldBe($$"""{"anyOf":[{{number}}},{"type":"null"}]}""");
        properties.GetProperty("Place").GetProperty("description").GetString()
            .ShouldBe("Where it came (1 = First, 2 = Second)");
    }

    [Test]
    public void Generate_AnEnumWhoseConverterOnlyReads_ListsItsNames()
    {
        JsonDocument.Parse(JsonSchemaGenerator.Generate<WithConvertedEnums>())
            .RootElement.GetProperty("properties").GetProperty("Mark").GetRawText()
            .ShouldBe("""{"type":"string","enum":["Pass","Fail"]}""");
    }

    [Test]
    public void Generate_AnEnumWhoseConverterThrowsForAMember_ListsTheWordsOfTheOthers()
    {
        JsonDocument.Parse(JsonSchemaGenerator.Generate<WithPartlyWrittenEnums>())
            .RootElement.GetProperty("properties").GetProperty("Verdict").GetRawText()
            .ShouldBe("""{"type":"string","enum":["ok","ko"]}""");
    }

    [Test]
    public void Generate_AnEnumWhoseConverterWritesNullForAMember_ListsTheWordsAndNull()
    {
        JsonDocument.Parse(JsonSchemaGenerator.Generate<WithPartlyWrittenEnums>())
            .RootElement.GetProperty("properties").GetProperty("Answer").GetRawText()
            .ShouldBe("""{"anyOf":[{"type":"string","enum":["y","n"]},{"type":"null"}]}""");
    }

    private enum Step { Open, Closed }

    private record WithConvertedProperties
    {
        [JsonConverter(typeof(StepConverter))]
        public Step Step { get; init; }

        [JsonConverter(typeof(StepConverter))]
        public Step? Before { get; init; }

        [JsonConverter(typeof(NullableStepConverter))]
        public Step? Next { get; init; }

        [JsonConverter(typeof(JsonNumberEnumConverter<Step>))]
        [System.ComponentModel.Description("Where it ends")]
        public Step Last { get; init; }

        [JsonConverter(typeof(LevelWordConverter))]
        public Level Level { get; init; }

        [StepWords("open!", "closed!")]
        public Step Marked { get; init; }

        [JsonConverter(typeof(DelegatingConverter))]
        public Step Delegated { get; init; }

        public Step Plain { get; init; }
        public Step? PlainBefore { get; init; }
        public Level Typed { get; init; }
    }

    [TestCase("Step", """{"type":"string","enum":["o","c"]}""")]
    [TestCase("Before", """{"anyOf":[{"type":"string","enum":["o","c"]},{"type":"null"}]}""")]
    [TestCase("Next", """{"anyOf":[{"type":"string","enum":["o?","c?"]},{"type":"null"}]}""")]
    [TestCase("Last", """{"type":"integer","enum":[0,1],"description":"Where it ends (0 = Open, 1 = Closed)"}""")]
    [TestCase("Level", """{"type":"string","enum":["low","high"]}""")]
    [TestCase("Marked", """{"type":"string","enum":["open!","closed!"]}""")]
    [TestCase("Delegated", """{"type":"string","enum":["Open","Closed"]}""")]
    public void Generate_AnEnumPropertyWithItsOwnConverter_ListsWhatThatConverterWrites(string property, string schema)
    {
        JsonDocument.Parse(JsonSchemaGenerator.Generate<WithConvertedProperties>())
            .RootElement.GetProperty("properties").GetProperty(property).GetRawText().ShouldBe(schema);
    }

    [TestCase("Plain", """{"type":"string","enum":["Open","Closed"]}""")]
    [TestCase("PlainBefore", """{"anyOf":[{"type":"string","enum":["Open","Closed"]},{"type":"null"}]}""")]
    [TestCase("Typed", """{"type":"string","enum":["l","h"]}""")]
    public void Generate_AnEnumPropertyWithoutAConverter_ListsWhatItsTypeDoes(string property, string schema)
    {
        JsonDocument.Parse(JsonSchemaGenerator.Generate<WithConvertedProperties>())
            .RootElement.GetProperty("properties").GetProperty(property).GetRawText().ShouldBe(schema);
    }

    private sealed class StepConverter : JsonConverter<Step>
    {
        public override Step Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() == "c" ? Step.Closed : Step.Open;

        public override void Write(Utf8JsonWriter writer, Step value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value == Step.Closed ? "c" : "o");
    }

    private sealed class NullableStepConverter : JsonConverter<Step?>
    {
        public override Step? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() == "c?" ? Step.Closed : Step.Open;

        public override void Write(Utf8JsonWriter writer, Step? value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value == Step.Closed ? "c?" : "o?");
    }

    /// <summary>Leaves the value to the serializer, as a converter on a property may.</summary>
    private sealed class DelegatingConverter : JsonConverter<Step>
    {
        public override Step Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            JsonSerializer.Deserialize<Step>(ref reader, options);

        public override void Write(Utf8JsonWriter writer, Step value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, options);
    }

    /// <summary>Makes its converter itself, so it names no converter type.</summary>
    private sealed class StepWordsAttribute(string open, string closed) : JsonConverterAttribute
    {
        public override JsonConverter CreateConverter(Type typeToConvert) => new WordsConverter(open, closed);

        private sealed class WordsConverter(string open, string closed) : JsonConverter<Step>
        {
            public override Step Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                reader.GetString() == closed ? Step.Closed : Step.Open;

            public override void Write(Utf8JsonWriter writer, Step value, JsonSerializerOptions options) =>
                writer.WriteStringValue(value == Step.Closed ? closed : open);
        }
    }

    private sealed class LevelWordConverter : JsonConverter<Level>
    {
        public override Level Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() == "high" ? Level.High : Level.Low;

        public override void Write(Utf8JsonWriter writer, Level value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value == Level.High ? "high" : "low");
    }

    private sealed class VerdictConverter : JsonConverter<Verdict>
    {
        public override Verdict Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() == "ko" ? Verdict.Fail : Verdict.Pass;

        public override void Write(Utf8JsonWriter writer, Verdict value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value switch
            {
                Verdict.Pass => "ok",
                Verdict.Fail => "ko",
                _ => throw new ArgumentOutOfRangeException(nameof(value))
            });
    }

    private sealed class AnswerConverter : JsonConverter<Answer>
    {
        public override Answer Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() switch { "y" => Answer.Yes, "n" => Answer.No, _ => Answer.None };

        public override void Write(Utf8JsonWriter writer, Answer value, JsonSerializerOptions options)
        {
            if (value is Answer.None)
                writer.WriteNullValue();
            else
                writer.WriteStringValue(value is Answer.Yes ? "y" : "n");
        }
    }

    private sealed class LevelConverter : JsonConverter<Level>
    {
        public override Level Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() == "h" ? Level.High : Level.Low;

        public override void Write(Utf8JsonWriter writer, Level value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value == Level.High ? "h" : "l");
    }

    private sealed class ReadOnlyConverter : JsonConverter<Mark>
    {
        public override Mark Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Enum.Parse<Mark>(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, Mark value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    // ── Collection types ─────────────────────────────────────────────────────

    private record WithList { public List<string> Tags { get; init; } = []; }

    private record WithArray { public int[] Scores { get; init; } = []; }

    [Test]
    public void Generate_ListProperty_ArrayType()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(WithList));
        var props = (Dictionary<string, object>)schema["properties"];
        var tagsSchema = (Dictionary<string, object>)props["Tags"];

        ((string)tagsSchema["type"]).ShouldBe("array");
        var items = (Dictionary<string, object>)tagsSchema["items"];
        ((string)items["type"]).ShouldBe("string");
    }

    [Test]
    public void Generate_ArrayProperty_ArrayType()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(WithArray));
        var props = (Dictionary<string, object>)schema["properties"];
        var scoresSchema = (Dictionary<string, object>)props["Scores"];

        ((string)scoresSchema["type"]).ShouldBe("array");
        var items = (Dictionary<string, object>)scoresSchema["items"];
        ((string)items["type"]).ShouldBe("integer");
    }

    // ── Date/time ────────────────────────────────────────────────────────────

    private record WithDates
    {
        public DateTime CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; init; }
        public DateOnly BirthDate { get; init; }
    }

    [Test]
    public void Generate_DateTimeProperties_StringDateTimeFormat()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(WithDates));
        var props = (Dictionary<string, object>)schema["properties"];

        foreach (var key in new[] { "CreatedAt", "UpdatedAt" })
        {
            var propSchema = (Dictionary<string, object>)props[key];
            ((string)propSchema["type"]).ShouldBe("string");
            ((string)propSchema["format"]).ShouldBe("date-time");
        }
    }

    [Test]
    public void Generate_ADateOnlyProperty_IsADateRatherThanAnInstant()
    {
        // A model answering a date-time for a day writes a timestamp, and a DateOnly will not parse
        // one back.
        var schema = JsonSchemaGenerator.GenerateForType(typeof(WithDates));
        var props = (Dictionary<string, object>)schema["properties"];
        var birthDate = (Dictionary<string, object>)props["BirthDate"];

        ((string)birthDate["type"]).ShouldBe("string");
        ((string)birthDate["format"]).ShouldBe("date");
    }

    // ── Guid ─────────────────────────────────────────────────────────────────

    private record WithGuids
    {
        public Guid Id { get; init; }
        public Guid? ParentId { get; init; }
    }

    [Test]
    public void Generate_AGuidProperty_IsAUuidString()
    {
        var properties = JsonDocument.Parse(JsonSchemaGenerator.Generate<WithGuids>())
            .RootElement.GetProperty("properties");

        properties.GetProperty("Id").GetRawText().ShouldBe("""{"type":"string","format":"uuid"}""");
        properties.GetProperty("ParentId").GetRawText()
            .ShouldBe("""{"type":["string","null"],"format":"uuid"}""");
    }

    // ── Static properties ────────────────────────────────────────────────────

    private record WithStatic
    {
        public static WithStatic Empty { get; } = new();
        public string Name { get; init; } = string.Empty;
    }

    [Test]
    public void Generate_AStaticProperty_IsNeitherEmittedNorRequired()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(WithStatic));

        ((Dictionary<string, object>)schema["properties"]).Keys.ShouldBe(["Name"]);
        ((List<string>)schema["required"]).ShouldBe(["Name"]);
    }

    // ── What a field means ────────────────────────────────────────────────

    private record Described
    {
        // Fully qualified: NUnit has a Description attribute of its own, for naming a test.
        [System.ComponentModel.Description("Every option the step found, best first.")]
        public string Options { get; init; } = string.Empty;

        public string Plain { get; init; } = string.Empty;
    }

    [Test]
    public void Generate_ADescribedProperty_CarriesItsDescription()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(Described));
        var props = (Dictionary<string, object>)schema["properties"];

        ((string)((Dictionary<string, object>)props["Options"])["description"])
            .ShouldBe("Every option the step found, best first.");
    }

    [Test]
    public void Generate_APropertyWithNoDescription_CarriesNone() =>
        ((Dictionary<string, object>)((Dictionary<string, object>)
                JsonSchemaGenerator.GenerateForType(typeof(Described))["properties"])["Plain"])
            .ShouldNotContainKey("description");

    // ── Nullable reference types ──────────────────────────────────────────

    private record MaybeText
    {
        public string? Said { get; init; }
        public string Asked { get; init; } = string.Empty;
    }

    [Test]
    public void Generate_ANullableReferenceProperty_IncludesNullType()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(MaybeText));
        var props = (Dictionary<string, object>)schema["properties"];

        ((string[])((Dictionary<string, object>)props["Said"])["type"]).ShouldBe(["string", "null"]);
    }

    [Test]
    public void Generate_ANonNullableReferenceProperty_IsUnchanged()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(MaybeText));
        var props = (Dictionary<string, object>)schema["properties"];

        ((string)((Dictionary<string, object>)props["Asked"])["type"]).ShouldBe("string");
    }

    // ── Nested object ─────────────────────────────────────────────────────────

    private record Address { public string Street { get; init; } = string.Empty; }

    private record Person { public string Name { get; init; } = string.Empty; public Address Home { get; init; } = new(); }

    [Test]
    public void Generate_NestedObject_RecursiveSchema()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(Person));
        var props = (Dictionary<string, object>)schema["properties"];

        ((string)((Dictionary<string, object>)props["Name"])["type"]).ShouldBe("string");

        var homeSchema = (Dictionary<string, object>)props["Home"];
        ((string)homeSchema["type"]).ShouldBe("object");
        var homeProps = (Dictionary<string, object>)homeSchema["properties"];
        homeProps.ShouldContainKey("Street");
    }

    // ── All properties are required ────────────────────────────────────────

    [Test]
    public void Generate_RequiredArray_ContainsAllProperties()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(Primitives));
        var required = (List<string>)schema["required"];
        required.ShouldContain("Text");
        required.ShouldContain("Count");
        required.ShouldContain("Flag");
        required.Count.ShouldBe(6);
    }

    // ── additionalProperties = false ──────────────────────────────────────

    [Test]
    public void Generate_AdditionalPropertiesIsFalse()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(Primitives));
        ((bool)schema["additionalProperties"]).ShouldBeFalse();
    }

    // ── Dictionary ────────────────────────────────────────────────────────

    private record WithDictionary { public Dictionary<string, int> Counts { get; init; } = []; }

    private record WithReadOnlyDictionary { public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>(); }

    [Test]
    public void Generate_DictionaryProperty_UsesAdditionalProperties()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(WithDictionary));
        var props = (Dictionary<string, object>)schema["properties"];
        var countsSchema = (Dictionary<string, object>)props["Counts"];

        ((string)countsSchema["type"]).ShouldBe("object");
        var additionalProps = (Dictionary<string, object>)countsSchema["additionalProperties"];
        ((string)additionalProps["type"]).ShouldBe("integer");
    }

    [Test]
    public void Generate_ReadOnlyDictionaryProperty_UsesAdditionalProperties()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(WithReadOnlyDictionary));
        var props = (Dictionary<string, object>)schema["properties"];
        var labelsSchema = (Dictionary<string, object>)props["Labels"];

        ((string)labelsSchema["type"]).ShouldBe("object");
        var additionalProps = (Dictionary<string, object>)labelsSchema["additionalProperties"];
        ((string)additionalProps["type"]).ShouldBe("string");
    }

    // ── JsonIgnore ────────────────────────────────────────────────────────

    private record WithIgnored
    {
        public string Visible { get; init; } = string.Empty;
        [JsonIgnore] public string Hidden { get; init; } = string.Empty;
    }

    [Test]
    public void Generate_JsonIgnoreProperty_ExcludedFromSchema()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(WithIgnored));
        var props = (Dictionary<string, object>)schema["properties"];

        props.ShouldContainKey("Visible");
        props.ShouldNotContainKey("Hidden");

        var required = (List<string>)schema["required"];
        required.ShouldNotContain("Hidden");
    }

    // ── Recursive type depth guard ────────────────────────────────────────

    private class SelfReferencing
    {
        public string Name { get; init; } = string.Empty;
        public SelfReferencing? Child { get; init; }
    }

    [Test]
    public void Generate_RecursiveType_DoesNotThrow()
    {
        Should.NotThrow(() => JsonSchemaGenerator.GenerateForType(typeof(SelfReferencing)));
    }

    [Test]
    public void Generate_RecursiveType_StopsAtMaxDepth()
    {
        var schema = JsonSchemaGenerator.GenerateForType(typeof(SelfReferencing));

        // Walk as deep as the schema goes; must not be infinite
        static int MaxSchemaDepth(Dictionary<string, object> s, int current = 0)
        {
            if (!s.TryGetValue("properties", out var propsObj))
                return current;
            var props = (Dictionary<string, object>)propsObj;
            var deepest = current;
            foreach (var v in props.Values)
            {
                if (v is Dictionary<string, object> nested)
                    deepest = Math.Max(deepest, MaxSchemaDepth(nested, current + 1));
            }
            return deepest;
        }

        MaxSchemaDepth(schema).ShouldBeLessThanOrEqualTo(12); // generous bound above MaxDepth=10
    }
}
