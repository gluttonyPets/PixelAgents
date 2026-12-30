using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Data;
using Server.Models;
using Server.Services;
using Server.Services.Ai;
using Server.Services.Usage;
using Xunit;

namespace Server.Tests.Uso;

public class UsageTests : ITenantDbContextFactory
{
    private static readonly DateTime Now = new(2026, 6, 15, 22, 30, 0, DateTimeKind.Utc);

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly FakeProvider _provider = new();
    private readonly AiProviderRegistry _registry;

    public UsageTests() =>
        _registry = new AiProviderRegistry([_provider], new AiUsageRecorder(this, NullLogger<AiUsageRecorder>.Instance));

    public UserDbContext Create(string dbName) =>
        new(new DbContextOptionsBuilder<UserDbContext>().UseInMemoryDatabase(_dbName).Options);

    private sealed class FakeProvider : IAiProvider
    {
        public Func<AiResult> Reply = () => AiResult.Ok("hola");
        public string ProviderType => "OpenAI";
        public IEnumerable<string> SupportedModuleTypes => ["Text"];
        public Task<AiResult> ExecuteAsync(AiExecutionContext context) => Task.FromResult(Reply());
    }

    private Task<AiResult> CallAsync() => _registry.GetProvider("OpenAI")!.ExecuteAsync(new AiExecutionContext
    {
        ModuleType = "Text", ModelName = "gpt", ApiKey = "secreta", Input = "x",
    });

    [Fact]
    public async Task CadaLlamada_GuardaTokensCosteClaveYPipeline()
    {
        Guid keyId = Guid.NewGuid(), projectId = Guid.NewGuid();
        await using (var seed = Create("t"))
        {
            seed.ApiKeys.Add(new ApiKey { Id = keyId, Name = "K", ProviderType = "OpenAI", EncryptedKey = "secreta" });
            await seed.SaveChangesAsync();
        }
        _provider.Reply = () => new AiResult
        {
            Success = true, EstimatedCost = 0.25m,
            Metadata = new() { ["inputTokens"] = 100, ["outputTokens"] = 20, ["cachedInputTokens"] = 40 },
        };

        using (AiUsageScope.Begin("t", AiUsageSource.Pipeline, projectId)) await CallAsync();

        await using var db = Create("t");
        var record = await db.AiUsageRecords.SingleAsync();
        Assert.Equal((100L, 20L, 40L, 0.25m), (record.InputTokens, record.OutputTokens, record.CachedInputTokens, record.Cost));
        Assert.Equal((keyId, projectId, true), (record.ApiKeyId, record.ProjectId, record.Success));
    }

    [Fact]
    public async Task SiElProveedorLanza_SeApuntaElFalloYSeRelanza()
    {
        _provider.Reply = () => throw new TransientProviderException("503", new HttpRequestException());
        using var scope = AiUsageScope.Begin("t", AiUsageSource.Agent);
        await Assert.ThrowsAsync<TransientProviderException>(CallAsync);

        await using var db = Create("t");
        Assert.False((await db.AiUsageRecords.SingleAsync()).Success);
    }

    [Fact]
    public async Task FueraDeUnAmbito_NoSeRegistra()
    {
        using (AiUsageScope.Begin("t", AiUsageSource.Agent)) { }
        await CallAsync();
        await using var db = Create("t");
        Assert.Empty(db.AiUsageRecords);
    }

    [Fact]
    public async Task AmbitosEnParalelo_NoSeMezclan()
    {
        var projects = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToList();
        await Task.WhenAll(projects.Select(async id =>
        {
            using var scope = AiUsageScope.Begin("t", AiUsageSource.Pipeline, id);
            await Task.Yield();
            await CallAsync();
        }));
        await using var db = Create("t");
        Assert.Equal(projects.OrderBy(p => p), (await db.AiUsageRecords.ToListAsync()).Select(r => r.ProjectId!.Value).OrderBy(p => p));
    }

    private static AiUsageRecord Record(DateTime at, string provider, string model, decimal cost, bool success = true) => new()
    {
        Id = Guid.NewGuid(), CreatedAt = at, Provider = provider, ModelName = model, Kind = "Text",
        Source = AiUsageSource.Pipeline, Success = success, InputTokens = 10, OutputTokens = 5, Cost = cost,
    };

    private async Task<UsageReport> ReportAsync(int offset = 0, string? provider = null)
    {
        await using (var db = Create("t"))
        {
            db.AiUsageRecords.AddRange(
                Record(Now, "OpenAI", "a", 1m), Record(Now.AddDays(-1), "OpenAI", "b", 2m, success: false),
                Record(Now.AddDays(-2), "Google", "c", 4m),
                Record(Now.AddDays(-8), "OpenAI", "a", 8m), Record(Now.AddDays(-30), "OpenAI", "a", 16m));
            await db.SaveChangesAsync();
        }
        await using var read = Create("t");
        return await UsageReportService.BuildAsync(read, 7, offset, provider, Now);
    }

    [Fact]
    public async Task ElInforme_SumaElPeriodoYLoComparaConElAnterior()
    {
        var report = await ReportAsync();
        Assert.Equal((3, 1, 30L, 7m), (report.Totals.Calls, report.Totals.Failed, report.Totals.InputTokens, report.Totals.Cost));
        Assert.Equal(8m, report.Previous.Cost);
        Assert.Equal(["Google", "OpenAI"], report.Providers.Select(p => p.Provider));
        Assert.Equal(["c", "b", "a"], report.Models.Select(m => m.Model));
        Assert.Equal(new DateOnly(2026, 6, 9), report.From);
        Assert.Null(Assert.Single(report.Pipelines).Name);
    }

    [Fact]
    public async Task ElFiltro_NoQuitaLosDemasProveedoresDeLaLista()
    {
        var report = await ReportAsync(provider: "Google");
        Assert.Equal(4m, report.Totals.Cost);
        Assert.Equal("c", Assert.Single(report.Models).Model);
        Assert.Equal(2, report.Providers.Count);
    }

    [Fact]
    public async Task LosDias_SonLosDelUsuario()
    {
        // 22:30 UTC del 15 ya es dia 16 en Madrid.
        var report = await ReportAsync(offset: 120);
        Assert.Equal(new DateOnly(2026, 6, 16), report.To);
        Assert.Equal(new DateOnly(2026, 6, 16), report.Days[^1].Day);
    }
}
