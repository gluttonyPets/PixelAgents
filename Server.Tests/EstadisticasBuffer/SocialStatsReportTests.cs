using Server.Models;
using Server.Services.Ai;
using Server.Services.Ai.Handlers;
using Server.Services.Instagram;
using Xunit;

namespace Server.Tests.EstadisticasBuffer;

public class SocialStatsReportTests
{
    private static readonly DateTime To = new(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc);

    private static BufferPostStats Post(string id, string text, double views, double watched, double? seconds) =>
        new(id, text, To.AddDays(-2),
            [new("views", "Views", views, "count"), new("averageTimeWatched", "Avg", watched, "count")], To, seconds);

    private static string Format(params BufferPostStats[] posts) => SocialStatsReport.Format(
        "tiktok · Mascotas",
        new BufferChannelStats(To.AddDays(-30), To, [new("views", null, 1100, "count")], [.. posts], To, false),
        new Dictionary<string, string> { ["b"] = "Gatos que amasan" });

    [Fact]
    public void OrdenaPorVistas_ConTemaYPorcentajeVisto()
    {
        var rows = Format(Post("a", "uno | dos\ntres", 100, 0, 20), Post("b", "gatos", 1000, 5, 20))
            .Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("| 2026")).ToList();

        Assert.Equal("| 2026-12-27 | Gatos que amasan | gatos | 1000 | 5 | 20 | 25% |", rows[0]);
        // Sin tiempo visto no se inventa el porcentaje, y el texto no rompe la tabla.
        Assert.Equal("| 2026-12-27 | - | uno / dos tres | 100 | - | 20 | - |", rows[1]);
    }

    [Fact]
    public void SinVideos_NoSaleLaColumnaDePorcentaje() =>
        Assert.DoesNotContain("% medio visto", Format(Post("a", "foto", 100, 0, null)));

    [Fact]
    public void SinPublicaciones_LoDice() => Assert.Contains("No hay publicaciones", Format());

    [Fact]
    public void ElModulo_ArrancaSinEntradas()
    {
        var node = new ProjectModule
        {
            Id = Guid.NewGuid(),
            AiModule = new AiModule { Id = Guid.NewGuid(), Name = "Estadisticas", ModuleType = SocialStatsModuleHandler.Type },
        };
        var graph = ExecutionGraph.Build([node], []);
        graph.MarkInitialReadyNodes();

        Assert.Equal(node.Id, Assert.Single(graph.GetReadyNodes()).ModuleId);
        Assert.Equal(SocialStatsModuleHandler.OutputPort, Assert.Single(graph.Nodes[node.Id].OutputPorts).PortId);
    }
}
