using System.Text.Json.Serialization;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Google;
using Shouldly;
using GType = Google.GenAI.Types.Type;

namespace Ananke.Orchestration.Tests;

[TestFixture]
public class GeminiJsonSchemaConverterTests
{
    private enum Status { Pending, Active }

    private record WithNullableEnum
    {
        [System.ComponentModel.Description("Where it is")]
        public Status? State { get; init; }
    }

    [Test]
    public void Convert_ANullableEnumProperty_IsANullableStringEnum()
    {
        var state = JsonSchemaConverter.Convert(JsonSchemaGenerator.Generate<WithNullableEnum>()).Properties!["State"];

        state.Type.ShouldBe(GType.String);
        state.Enum.ShouldBe(["Pending", "Active"]);
        state.Nullable.ShouldBe(true);
        state.Description.ShouldBe("Where it is");
    }

    private record WithNullableNumberedEnum
    {
        [System.ComponentModel.Description("Where it is")]
        [JsonConverter(typeof(JsonNumberEnumConverter<Status>))]
        public Status? State { get; init; }
    }

    [Test]
    public void Convert_ANullableNumberedEnumProperty_IsDescribedByItsTextAndItsNumbers()
    {
        var state = JsonSchemaConverter.Convert(JsonSchemaGenerator.Generate<WithNullableNumberedEnum>()).Properties!["State"];

        state.Type.ShouldBe(GType.Integer);
        state.Nullable.ShouldBe(true);
        state.Description.ShouldBe("Where it is (0 = Pending, 1 = Active)");
    }

    [Test]
    public void Convert_AMap_SaysWhatItsValuesAreInTheDescription()
    {
        var schema = JsonSchemaConverter.Convert(
            """{"type":"object","description":"Scores","additionalProperties":{"type":"integer"}}""");

        schema.Type.ShouldBe(GType.Object);
        schema.Description.ShouldBe("""Scores (Each value matches the JSON Schema {"type":"integer"})""");
    }

    [TestCase("""{"anyOf":[{"type":"string","description":"a"},{"type":"null"}],"description":"a"}""", "a")]
    [TestCase("""{"anyOf":[{"type":"string","description":"a"},{"type":"null"}],"description":""}""", "a")]
    [TestCase("""{"anyOf":[{"type":"string","description":"a"},{"type":"null"}],"description":null}""", "a")]
    public void Convert_ADescriptionThatAddsNothingToTheBranch_IsNotJoined(string jsonSchema, string description)
    {
        JsonSchemaConverter.Convert(jsonSchema).Description.ShouldBe(description);
    }

    [TestCase("""{"type":"string","enum":["","a"]}""", new[] { "a" })]
    [TestCase("""{"type":"string","enum":[""]}""", null)]
    [TestCase("""{"type":"integer","enum":[1,2]}""", null)]
    public void Convert_AnEnumValueGeminiCannotTake_LeavesItOut(string jsonSchema, string[]? listed)
    {
        JsonSchemaConverter.Convert(jsonSchema).Enum.ShouldBe(listed);
    }

    [Test]
    public void Convert_AnyOfSeveralTypes_KeepsEachBranch()
    {
        var schema = JsonSchemaConverter.Convert(
            """{"anyOf":[{"type":"string"},{"type":"integer"},{"type":"null"}]}""");

        schema.AnyOf!.Select(s => s.Type).ShouldBe([GType.String, GType.Integer]);
        schema.Nullable.ShouldBe(true);
    }

    [Test]
    public void Convert_ATypeListWithNull_IsTheOtherTypeAndNullable()
    {
        var schema = JsonSchemaConverter.Convert("""{"type":["integer","null"]}""");

        schema.Type.ShouldBe(GType.Integer);
        schema.Nullable.ShouldBe(true);
    }
}
