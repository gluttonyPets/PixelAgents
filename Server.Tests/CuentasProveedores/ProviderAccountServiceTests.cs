using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Data;
using Server.Models;
using Server.Services;
using Server.Services.ProviderAccounts;
using Xunit;

namespace Server.Tests.CuentasProveedores;

public class ProviderAccountServiceTests : ITenantDbContextFactory
{
    private const string NoCredit = "OpenAI 429: insufficient_quota";

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly FakeHttp _http = new(HttpStatusCode.OK, "{}");
    private readonly ProviderAccountService _service;
    private readonly Guid _keyId = Guid.NewGuid();
    private readonly Guid _projectId = Guid.NewGuid();

    public ProviderAccountServiceTests()
    {
        _service = new(this, new ProviderAccountChecker(_http), NullLogger<ProviderAccountService>.Instance);
        using var db = Create("t");
        db.ApiKeys.Add(new ApiKey { Id = _keyId, Name = "Principal", ProviderType = "OpenAI", EncryptedKey = "k" });
        db.ApiKeys.Add(new ApiKey { Id = Guid.NewGuid(), Name = "Drive", ProviderType = "GoogleDrive", EncryptedKey = "{}" });
        db.Projects.Add(new Project { Id = _projectId, Name = "Diario" });
        db.ProjectModules.Add(Node(_projectId, "OpenAI", "Text", _keyId));
        db.ProjectSchedules.Add(new ProjectSchedule
        {
            Id = Guid.NewGuid(), ProjectId = _projectId, CronExpression = "0 9 * * *", NextRunAt = DateTime.UtcNow.AddHours(1),
        });
        db.SaveChanges();
    }

    private static ProjectModule Node(Guid projectId, string provider, string type, Guid? keyId, string? config = null) => new()
    {
        Id = Guid.NewGuid(), ProjectId = projectId, IsActive = true, Configuration = config,
        AiModule = new AiModule { Id = Guid.NewGuid(), Name = type, ProviderType = provider, ModuleType = type, ModelName = "m", ApiKeyId = keyId },
    };

    private async Task ChangeAsync(Action<UserDbContext> change)
    {
        await using var db = Create("t");
        change(db);
        await db.SaveChangesAsync();
    }

    public UserDbContext Create(string dbName) =>
        new(new DbContextOptionsBuilder<UserDbContext>().UseInMemoryDatabase(_dbName).Options);

    private async Task<ProviderAccountResponse> AccountAsync()
    {
        await using var db = Create("t");
        return Assert.Single(await ProviderAccountService.ListAsync(db));
    }

    [Fact]
    public async Task UnPasoSinSaldo_LevantaElAviso_YAlRecargarSeQuita()
    {
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", NoCredit);
        var account = await AccountAsync();
        Assert.True(account.IsAlert);
        Assert.Equal(ProviderAccountState.Depleted, account.State);

        await _service.CheckAsync("t", onlyDue: false);
        Assert.False((await AccountAsync()).IsAlert);
    }

    [Fact]
    public async Task ElAvisoDiceQuePipelineProgramadoVaAFallar()
    {
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", NoCredit);
        Assert.Equal("Diario", Assert.Single((await AccountAsync()).ScheduledUses).ProjectName);
    }

    public static TheoryData<string> SinEjecucionPrevista => new() { "pausada", "papelera", "inactivo", "saltado", "otra-clave" };

    [Theory, MemberData(nameof(SinEjecucionPrevista))]
    public async Task SiNingunPipelineProgramadoUsaLaClave_NoAvisa(string caso)
    {
        await ChangeAsync(db =>
        {
            var node = db.ProjectModules.Include(m => m.AiModule).Single();
            switch (caso)
            {
                case "pausada": db.ProjectSchedules.Single().IsEnabled = false; break;
                case "papelera": db.Projects.Single().DeletedAt = DateTime.UtcNow; break;
                case "inactivo": node.IsActive = false; break;
                case "saltado": node.Configuration = """{"skipped":true}"""; break;
                case "otra-clave": node.AiModule.ApiKeyId = null; break;
            }
        });
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", NoCredit);

        var account = await AccountAsync();
        Assert.False(account.IsAlert);
        Assert.Equal(ProviderAccountState.Depleted, account.State); // Configuracion y Uso lo siguen enseñando.
    }

    [Theory]
    [InlineData("subpipeline")]
    [InlineData("motor")]
    [InlineData("planificador")]
    [InlineData("condicional")]
    public async Task UnaClaveUsadaDeFormaIndirecta_TambienAvisa(string caso)
    {
        var other = Guid.NewGuid();
        await ChangeAsync(db =>
        {
            db.ProjectModules.RemoveRange(db.ProjectModules);
            db.Projects.Add(new Project { Id = other, Name = "Otro" });
            db.ProjectModules.Add(Node(other, "OpenAI", "Text", _keyId));
            var schedule = db.ProjectSchedules.Single();
            switch (caso)
            {
                case "subpipeline":
                    var child = Node(_projectId, "System", "SubProject", null);
                    child.SubProjectId = other;
                    db.ProjectModules.Add(child);
                    break;
                case "motor":
                    schedule.UsePromptQueue = true;
                    db.ThemeEngines.Add(new ThemeEngine { ProjectId = _projectId, EngineProjectId = other });
                    break;
                case "planificador":
                    schedule.UsePromptQueue = schedule.AutoPlanTopics = true;
                    break;
                case "condicional":
                    db.ProjectModules.Add(Node(_projectId, "System", "Conditional", null,
                        """{"condition":"habla de gatos","conditionMode":"ai"}"""));
                    break;
            }
        });
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", NoCredit);
        Assert.True((await AccountAsync()).IsAlert);
    }

    [Fact]
    public async Task Buffer_SoloAvisaSiElPipelinePublicaEnEsaRed()
    {
        Guid tiktok = Guid.NewGuid(), threads = Guid.NewGuid();
        await ChangeAsync(db =>
        {
            foreach (var (id, platform) in new[] { (tiktok, "tiktok"), (threads, "threads") })
                db.SocialConnections.Add(new SocialConnection { Id = id, Name = platform, Platform = platform, ApiKey = "b", ChannelId = "c" });
            var project = db.Projects.Single();
            project.TikTokConnectionId = tiktok;
            project.ThreadsConnectionId = threads;
            db.ProjectModules.Add(Node(_projectId, "System", "Publish", null, """{"provider":"tiktok"}"""));
        });
        foreach (var id in new[] { tiktok, threads })
            await _service.ReportFailureAsync("t", id, ProviderAccountChecker.Buffer, "Buffer: Access token is not valid");

        await using var read = Create("t");
        var alert = Assert.Single(await ProviderAccountService.ListAsync(read), a => a.IsAlert);
        Assert.Equal(tiktok, alert.SourceId);
    }

    [Fact]
    public async Task PocoSaldo_NoAvisaPorqueTodaviaNoFalla()
    {
        await ChangeAsync(db => db.ProviderAccountStatuses.Add(
            new ProviderAccountStatus { SourceId = _keyId, State = ProviderAccountState.Low, CheckedAt = DateTime.UtcNow }));
        Assert.False((await AccountAsync()).IsAlert);
    }

    [Fact]
    public async Task UnErrorDeLaPeticion_NoAvisa()
    {
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", "OpenAI 400: invalid image size");
        Assert.Null((await AccountAsync()).State);
    }

    [Fact]
    public async Task SiElProveedorNoResponde_ElAvisoSeMantiene()
    {
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", NoCredit);
        _http.Status = HttpStatusCode.ServiceUnavailable;
        await _service.CheckAsync("t", onlyDue: false);
        Assert.True((await AccountAsync()).IsAlert);
    }

    [Fact]
    public async Task RecienComprobada_NoSeVuelveAPreguntar()
    {
        await _service.CheckAsync("t", onlyDue: true);
        await _service.CheckAsync("t", onlyDue: true);
        Assert.Equal(1, _http.Calls);
    }

    [Fact]
    public async Task ConexionesConElMismoToken_SePreguntanUnaVez()
    {
        await using (var db = Create("t"))
        {
            foreach (var platform in new[] { "tiktok", "threads" })
                db.SocialConnections.Add(new SocialConnection
                {
                    Id = Guid.NewGuid(), Name = platform, Platform = platform, ApiKey = "buffer", ChannelId = platform,
                });
            await db.SaveChangesAsync();
        }

        await _service.CheckAsync("t", onlyDue: false);

        Assert.Equal(2, _http.Calls); // OpenAI + Buffer
        await using var check = Create("t");
        Assert.All(await ProviderAccountService.ListAsync(check), a => Assert.Equal("ok", a.State));
    }

    [Fact]
    public async Task AlBorrarLaClave_SeBorraSuEstado()
    {
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", NoCredit);
        await using (var db = Create("t"))
        {
            db.ApiKeys.Remove(await db.ApiKeys.SingleAsync(k => k.Id == _keyId));
            await db.SaveChangesAsync();
        }

        await _service.CheckAsync("t", onlyDue: true);

        await using var after = Create("t");
        Assert.Empty(after.ProviderAccountStatuses);
    }
}
