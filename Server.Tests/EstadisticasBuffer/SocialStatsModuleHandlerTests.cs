using System.Net;
using Microsoft.EntityFrameworkCore;
using Moq;
using Server.Data;
using Server.Models;
using Server.Services;
using Server.Services.Ai;
using Server.Services.Ai.Handlers;
using Server.Services.Instagram;
using Xunit;

namespace Server.Tests.EstadisticasBuffer;

/// <summary>El modulo lee las cuentas asignadas en los ajustes del pipeline, y solo esas.</summary>
public class SocialStatsModuleHandlerTests
{
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly SocialConnection _tiktok = Connection("TikTok Stats", "tiktok", "nueva");
    private readonly SocialConnection _threads = Connection("Threads", "threads", "antigua");

    [Fact]
    public async Task UsaLaCuentaDelPipeline_AunqueElNodoGuardeOtraDeAntes()
    {
        var result = await RunAsync(
            new Project { Id = Guid.NewGuid(), TikTokConnectionId = _tiktok.Id },
            new() { ["connectionId"] = _threads.Id.ToString() });

        Assert.Equal(ModuleResultStatus.Completed, result.Status);
        Assert.Contains("tiktok", result.Output!.Content);
        Assert.DoesNotContain("threads", result.Output.Content);
    }

    [Fact]
    public async Task UnaCuentaSinPermiso_NoImpideLeerLasDemas()
    {
        var result = await RunAsync(new Project
        {
            Id = Guid.NewGuid(), TikTokConnectionId = _tiktok.Id, ThreadsConnectionId = _threads.Id,
        });

        Assert.Equal(ModuleResultStatus.Completed, result.Status);
        Assert.Contains("sin datos de: Threads", result.Output!.Summary);
    }

    [Fact]
    public async Task SiNoSePuedeLeerNinguna_FallaDiciendoQueCuentaYQuePermiso()
    {
        var result = await RunAsync(new Project { Id = Guid.NewGuid(), ThreadsConnectionId = _threads.Id });

        Assert.Equal(ModuleResultStatus.Failed, result.Status);
        Assert.Contains("\"Threads\"", result.Error);
        Assert.Contains("insights:read", result.Error);
    }

    [Fact]
    public async Task SinCuentasAsignadas_MandaALosAjustesDelPipeline()
    {
        var result = await RunAsync(new Project { Id = Guid.NewGuid() });

        Assert.Equal(ModuleResultStatus.Failed, result.Status);
        Assert.Contains("Ajustes del pipeline", result.Error);
    }

    private static SocialConnection Connection(string name, string platform, string key) => new()
    {
        Id = Guid.NewGuid(), Name = name, Platform = platform, ApiKey = key, ChannelId = "ch", ChannelName = "gluttonypets",
    };

    private UserDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<UserDbContext>().UseInMemoryDatabase(_dbName).Options);

    private async Task<ModuleResult> RunAsync(Project project, Dictionary<string, object>? config = null)
    {
        project.Name = "test";
        await using (var db = CreateDb())
        {
            db.SocialConnections.AddRange(_tiktok, _threads);
            await db.SaveChangesAsync();
        }
        var factory = new Mock<ITenantDbContextFactory>();
        factory.Setup(f => f.Create(It.IsAny<string>())).Returns(CreateDb);

        var node = new ProjectModule
        {
            Id = Guid.NewGuid(),
            AiModule = new AiModule { Id = Guid.NewGuid(), Name = "Estadisticas", ModuleType = SocialStatsModuleHandler.Type },
        };
        return await new SocialStatsModuleHandler(new BufferMetricsService(new HttpClient(new FakeBuffer())), factory.Object)
            .ExecuteAsync(new ModuleExecutionContext
            {
                Node = new ModuleNode(node),
                Graph = new ExecutionGraph(),
                Execution = new ProjectExecution { Id = Guid.NewGuid() },
                Project = project,
                TenantDbName = "tenant_test",
                WorkspacePath = "/tmp",
                MediaRoot = "/tmp",
                Config = config ?? [],
            });
    }

    /// <summary>Buffer de mentira: la clave "antigua" publica, pero no puede leer estadisticas.</summary>
    private sealed class FakeBuffer : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            var json = body.Contains("organizations")
                ? """{"data":{"account":{"organizations":[{"id":"o"}]}}}"""
                : request.Headers.Authorization!.Parameter == "antigua"
                    ? """{"errors":[{"message":"Insufficient scope. Required: insights:read. Granted: posts:write."}],"data":null}"""
                    : body.Contains("aggregatedPostMetrics")
                        ? """{"data":{"aggregatedPostMetrics":{"metrics":[]}}}"""
                        : """{"data":{"posts":{"edges":[],"pageInfo":{"hasNextPage":false}}}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
