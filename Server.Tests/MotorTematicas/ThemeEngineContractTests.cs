using Server.Models;
using Server.Services.Ai;
using Xunit;

namespace Server.Tests.MotorTematicas;

public class ThemeEngineContractTests
{
    private static readonly List<ProjectVariable> Variables =
        [new() { Id = Guid.NewGuid(), Key = "tematica", Description = "Tema del video" }];

    private static ThemeEngineContract.ParseResult Parse(string output, int count = 10, params string[] known) =>
        ThemeEngineContract.Parse([output], count, Variables, null, known);

    [Theory]
    [InlineData("""{"prompts":[{"tema":"A","prompt":"Video de A","variables":{"TEMATICA":"a","otra":"x"}}]}""")]
    [InlineData("""[{"tema":"A","prompt":"Video de A","variables":{"tematica":"a"}}]""")]
    [InlineData("```json\n[{\"tema\":\"A\",\"prompt\":\"Video de A\",\"variables\":{\"tematica\":\"a\"}}]\n```")]
    [InlineData("""Aqui van: {"prompts":[{"tema":"A","prompt":"Video de A","variables":{"tematica":"a"}}]}""")]
    public void RespuestaValida_TraeTemaPromptYVariablesDeclaradas(string output)
    {
        var result = Parse(output);

        var draft = Assert.Single(result.Drafts);
        Assert.Equal(("A", "Video de A"), (draft.Topic, draft.Content));
        Assert.Equal(new Dictionary<string, string> { ["tematica"] = "a" }, draft.Variables);
        Assert.Empty(result.Discarded);
    }

    [Fact]
    public void ElementosQueNoCumplen_SeDescartanConMotivo()
    {
        var result = Parse(
            """{"prompts":["suelto",{"tema":"Sin prompt"},{"prompt":"Sin tema"},{"tema":"Vale","prompt":"ok"},{"tema":"vale","prompt":"repe"},{"tema":"Ya hecho","prompt":"x"}]}""",
            10, "ya hecho");

        Assert.Equal("Vale", Assert.Single(result.Drafts).Topic);
        Assert.Equal(5, result.Discarded.Count);
    }

    [Fact]
    public void MasDeLasPedidas_SeRecortan()
    {
        var result = Parse("""[{"tema":"A","prompt":"a"},{"tema":"B","prompt":"b"}]""", 1);

        Assert.Equal("A", Assert.Single(result.Drafts).Topic);
        Assert.Contains("sobra", Assert.Single(result.Discarded));
    }

    [Theory]
    [InlineData("Te propongo hablar de gatos")]
    [InlineData("")]
    [InlineData("{roto}")]
    [InlineData("""{"temas":[]}""")]
    [InlineData("""{"prompts":"A"}""")]
    public void RespuestaSinFormato_NoTraeNadaYDiceElMotivo(string output)
    {
        var result = Parse(output);

        Assert.Empty(result.Drafts);
        Assert.Single(result.Discarded);
    }
}
