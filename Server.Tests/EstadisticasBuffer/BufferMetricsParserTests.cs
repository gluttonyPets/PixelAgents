using Server.Services.Instagram;
using Xunit;

namespace Server.Tests.EstadisticasBuffer;

public class BufferMetricsParserTests
{
    [Fact]
    public void ParseAggregate_LeeMetricasYFecha()
    {
        const string json = """
        {"data":{"aggregatedPostMetrics":{
            "metrics":[
                {"type":"postCount","value":12,"unit":"count"},
                {"type":"reactions","value":340.0,"unit":"count"},
                {"type":"engagementRate","value":4.25,"unit":"percentage"}
            ],
            "metricsUpdatedAt":"2026-12-14T06:00:00Z"}}}
        """;

        var (metrics, updatedAt) = BufferMetricsParser.ParseAggregate(json);

        Assert.Equal(3, metrics.Count);
        Assert.Equal(12, metrics.Single(m => m.Type == "postCount").Value);
        Assert.Equal("percentage", metrics.Single(m => m.Type == "engagementRate").Unit);
        Assert.Equal(new DateTime(2026, 12, 14, 6, 0, 0, DateTimeKind.Utc), updatedAt);
    }

    [Fact]
    public void ParseAggregate_SinPostsDevuelveFechaNula()
    {
        const string json = """{"data":{"aggregatedPostMetrics":{"metrics":[],"metricsUpdatedAt":null}}}""";

        var (metrics, updatedAt) = BufferMetricsParser.ParseAggregate(json);

        Assert.Empty(metrics);
        Assert.Null(updatedAt);
    }

    [Fact]
    public void ParsePostsPage_LeePostsYPaginacion()
    {
        const string json = """
        {"data":{"posts":{
            "pageInfo":{"endCursor":"abc","hasNextPage":true},
            "edges":[
                {"node":{"id":"p1","text":"Hola","dueAt":"2026-12-10T10:00:00Z","metricsUpdatedAt":null,
                    "metrics":[{"type":"reactions","name":"Likes","value":5,"unit":"count"}]}},
                {"node":{"id":"p2","text":"Sin metricas","dueAt":null,"metrics":null}}
            ]}}}
        """;

        var page = BufferMetricsParser.ParsePostsPage(json);

        Assert.True(page.HasNextPage);
        Assert.Equal("abc", page.EndCursor);
        Assert.Equal(2, page.Posts.Count);
        Assert.Equal("Likes", page.Posts[0].Metrics[0].Name);
        Assert.Equal(new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc), page.Posts[0].SentAt);
        Assert.Null(page.Posts[1].SentAt);
        Assert.Empty(page.Posts[1].Metrics);
    }

    [Fact]
    public void ParseFirstOrganizationId_SinOrganizacionesDevuelveNull()
    {
        Assert.Null(BufferMetricsParser.ParseFirstOrganizationId("""{"data":{"account":{"organizations":[]}}}"""));
        Assert.Equal("org1", BufferMetricsParser.ParseFirstOrganizationId(
            """{"data":{"account":{"organizations":[{"id":"org1"}]}}}"""));
    }

    [Fact]
    public void ThrowOnErrors_LanzaConLosMensajes()
    {
        const string json = """{"errors":[{"message":"insightsRead scope required"}],"data":null}""";

        var ex = Assert.Throws<HttpRequestException>(() => BufferMetricsParser.ThrowOnErrors(json));
        Assert.Contains("insightsRead", ex.Message);
    }

    [Fact]
    public void BuildPostsQuery_EscapaCadenasYAnadeCursor()
    {
        var q = BufferMetricsService.BuildPostsQuery("org\"1", "ch1", "cur");

        Assert.Contains("organizationId: \"org\\\"1\"", q);
        Assert.Contains("after: \"cur\"", q);
        Assert.Contains("status: [sent]", q);
        Assert.Contains("channelIds: [\"ch1\"]", q);
    }

    [Fact]
    public void BuildAggregateQuery_UsaFechasIsoUtc()
    {
        var q = BufferMetricsService.BuildAggregateQuery("org", "ch",
            new DateTime(2026, 11, 15, 8, 30, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 15, 8, 30, 0, DateTimeKind.Utc));

        Assert.Contains("startDateTime: \"2026-11-15T08:30:00Z\"", q);
        Assert.Contains("endDateTime: \"2026-12-15T08:30:00Z\"", q);
    }

    [Theory]
    [InlineData("""{"id":"a","video":{"durationMs":21500}}""", 21.5)]
    [InlineData("""{"id":"a","video":{"durationMs":21}}""", 21.0)]
    [InlineData("""{"id":"a"}""", null)]
    public void ParsePostsPage_LeeFechaRealYDuracionDelVideo(string asset, double? seconds)
    {
        var json = """
        {"errors":[{"message":"un asset sin procesar"}],"data":{"posts":{"edges":[{"node":{"id":"p1","text":"x",
            "sentAt":"2026-12-10T10:05:00Z","dueAt":"2026-12-10T10:00:00Z","assets":[ASSET],"metrics":[]}}]}}}
        """.Replace("ASSET", asset);

        BufferMetricsParser.ThrowOnErrors(json); // Error parcial: hay datos, no se tira la respuesta.
        var post = Assert.Single(BufferMetricsParser.ParsePostsPage(json).Posts);

        Assert.Equal(seconds, post.VideoSeconds);
        Assert.Equal(5, post.SentAt!.Value.Minute);
    }
}
