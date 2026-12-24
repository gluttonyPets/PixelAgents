using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Server.Data;
using Server.Models;
using Server.Services;
using Server.Services.Agents;
using Server.Services.Ai;
using Server.Services.Telegram;
using Xunit;

namespace Server.Tests.Agentes;

/// <summary>
/// Turno completo de un agente contra una BD en memoria y un modelo falso: respeta el cupo
/// diario, pide aprobacion cuando esta configurado y lanza la skill al aprobarla.
/// </summary>
public class AgentRuntimeTests
{
    private const string Tenant = "tenant";

    private sealed class OkHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1}}") };
        }
    }

    /// <summary>Modelo falso: devuelve siempre la misma respuesta y guarda lo que recibe.</summary>
    private sealed class FakeProvider(string reply) : IAiProvider
    {
        public List<AiExecutionContext> Calls { get; } = [];
        public string ProviderType => "OpenAI";
        public IEnumerable<string> SupportedModuleTypes => ["Text"];
        public Task<AiResult> ExecuteAsync(AiExecutionContext context)
        {
            Calls.Add(context);
            return Task.FromResult(new AiResult { Success = true, TextOutput = reply });
        }
        public Task<(bool Valid, string? Error)> ValidateKeyAsync(string apiKey) => Task.FromResult((true, (string?)null));
    }

    private sealed record Env(AgentRuntime Runtime, FakeProvider Provider, Mock<IPipelineExecutor> Executor,
        OkHandler Telegram, string DbName, Guid AgentId, Guid ProjectId);

    private static UserDbContext CreateDb(string name) =>
        new(new DbContextOptionsBuilder<UserDbContext>().UseInMemoryDatabase(name).Options);

    private static async Task<Env> BuildAsync(string dbName, bool requireApproval, int? maxPerDay, string modelReply,
        int alreadyUsedToday = 0)
    {
        var agentId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var connId = Guid.NewGuid();
        await using (var db = CreateDb(dbName))
        {
            db.ApiKeys.Add(new ApiKey { Id = Guid.NewGuid(), Name = "k", ProviderType = "OpenAI", EncryptedKey = "sk", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.MessagingConnections.Add(new MessagingConnection { Id = connId, Name = "bot", Provider = "telegram", BotToken = "TOKEN", ChatId = "555", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.Projects.Add(new Project { Id = projectId, Name = "Post diario", SkillDescription = "Publica un post", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.Agents.Add(new Agent
            {
                Id = agentId, Name = "CM", Role = "Community manager", RequireApproval = requireApproval,
                MessagingConnectionId = connId, TimeZone = "UTC", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            db.AgentSkills.Add(new AgentSkill { Id = Guid.NewGuid(), AgentId = agentId, ProjectId = projectId, MaxRunsPerDay = maxPerDay, CreatedAt = DateTime.UtcNow });
            for (var i = 0; i < alreadyUsedToday; i++)
                db.AgentSkillRuns.Add(new AgentSkillRun { Id = Guid.NewGuid(), AgentId = agentId, ProjectId = projectId, Status = AgentRunStatus.Completed, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();

            // Descripcion al dia: el turno no debe intentar regenerarla.
            var (project, blueprint) = (await SkillDescriptionService.LoadBlueprintAsync(db, projectId))!.Value;
            project.SkillDescriptionHash = SkillDescriptionService.Hash(blueprint);
            await db.SaveChangesAsync();
        }

        var reply = modelReply.Replace("{SKILL}", projectId.ToString());
        var provider = new FakeProvider(reply);
        var registry = new Mock<IAiProviderRegistry>();
        registry.Setup(r => r.GetProvider("OpenAI")).Returns(provider);
        var factory = new Mock<ITenantDbContextFactory>();
        factory.Setup(f => f.Create(Tenant)).Returns(() => CreateDb(dbName));
        var executor = new Mock<IPipelineExecutor>();
        executor.Setup(e => e.ExecuteAsync(projectId, It.IsAny<string?>(), It.IsAny<UserDbContext>(), Tenant,
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<IReadOnlyList<Server.Services.Ai.Handlers.ProducedFile>?>()))
            .ReturnsAsync(new ProjectExecution { Id = Guid.NewGuid(), ProjectId = projectId, Status = "Completed", WorkspacePath = "/tmp", ExecutionSummary = "Post publicado" });
        var telegramHttp = new OkHandler();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(factory.Object);
        services.AddSingleton(registry.Object);
        services.AddSingleton(executor.Object);
        services.AddSingleton(new TelegramService(new HttpClient(telegramHttp)));
        services.AddScoped<SkillDescriptionService>();
        var sp = services.BuildServiceProvider();

        var runtime = new AgentRuntime(sp.GetRequiredService<IServiceScopeFactory>(), new ExecutionCancellationService(),
            new ConfigurationBuilder().Build(), NullLogger<AgentRuntime>.Instance);
        return new Env(runtime, provider, executor, telegramHttp, dbName, agentId, projectId);
    }

    private const string LaunchReply = """{"reply":"Voy","actions":[{"skill_id":"{SKILL}","prompt":"Post de otono","reason":"toca"}],"tasks_update":null}""";

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100 && !await condition(); i++) await Task.Delay(20);
    }

    [Fact]
    public async Task Autonomo_LanzaLaSkillYAvisa()
    {
        var env = await BuildAsync(nameof(Autonomo_LanzaLaSkillYAvisa), requireApproval: false, maxPerDay: 2, LaunchReply);

        var reply = await env.Runtime.WakeAsync(Tenant, env.AgentId);

        Assert.Contains("Lanzo Post diario", reply);
        await WaitForAsync(async () =>
        {
            await using var db = CreateDb(env.DbName);
            return await db.AgentSkillRuns.AnyAsync(r => r.Status == AgentRunStatus.Completed);
        });
        await using var check = CreateDb(env.DbName);
        var run = await check.AgentSkillRuns.SingleAsync();
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("Post de otono", run.Prompt);
        env.Executor.Verify(e => e.ExecuteAsync(env.ProjectId, "Post de otono", It.IsAny<UserDbContext>(), Tenant,
            It.IsAny<CancellationToken>(), true, It.IsAny<IReadOnlyDictionary<string, string>?>(),
            It.IsAny<IReadOnlyList<Server.Services.Ai.Handlers.ProducedFile>?>()), Times.Once);
        Assert.Contains(env.Telegram.Bodies, b => b.Contains("Post publicado"));

        // El modelo recibio las indicaciones y la skill con su cupo.
        var system = (string)env.Provider.Calls[0].Configuration["systemPrompt"];
        Assert.Contains("Community manager", system);
        Assert.Contains("te quedan 2 de 2 usos hoy", system);
    }

    private static async Task DeclareUrlAsync(Env env, string? saved = null)
    {
        await using var db = CreateDb(env.DbName);
        db.ProjectVariables.Add(new ProjectVariable
        {
            Id = Guid.NewGuid(), ProjectId = env.ProjectId, Key = "url_web", Description = "Web a analizar",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        (await db.AgentSkills.SingleAsync()).VariablesJson = saved;
        await db.SaveChangesAsync();
    }

    private static void VerifyLaunchedWithUrl(Env env, string url) =>
        env.Executor.Verify(e => e.ExecuteAsync(env.ProjectId, It.IsAny<string?>(), It.IsAny<UserDbContext>(), Tenant,
            It.IsAny<CancellationToken>(), true,
            It.Is<IReadOnlyDictionary<string, string>?>(v => v != null && v["url_web"] == url),
            It.IsAny<IReadOnlyList<Server.Services.Ai.Handlers.ProducedFile>?>()), Times.Once);

    private static Task WaitForCompletedAsync(Env env) => WaitForAsync(async () =>
    {
        await using var db = CreateDb(env.DbName);
        return await db.AgentSkillRuns.AnyAsync(r => r.Status == AgentRunStatus.Completed);
    });

    private const string SaveAndLaunch = """{"reply":"Voy","save_variables":[{"skill_id":"{SKILL}","variables":{"url_web":"https://a.es","otra":"x"}}],"actions":[{"skill_id":"{SKILL}","prompt":"Analiza"}]}""";

    [Fact]
    public async Task VariableSinValor_NoLanzaYLaPregunta()
    {
        var env = await BuildAsync(nameof(VariableSinValor_NoLanzaYLaPregunta), false, null, LaunchReply);
        await DeclareUrlAsync(env);

        var reply = await env.Runtime.WakeAsync(Tenant, env.AgentId);

        Assert.Contains("me falta el valor de: url_web (Web a analizar)", reply);
        env.Executor.VerifyNoOtherCalls();
        Assert.Contains("[sin valor guardado]", (string)env.Provider.Calls[0].Configuration["systemPrompt"]);
    }

    [Fact]
    public async Task VariableQueDaElResponsable_SeGuardaYLanzaEnElMismoTurno()
    {
        var env = await BuildAsync(nameof(VariableQueDaElResponsable_SeGuardaYLanzaEnElMismoTurno), false, null, SaveAndLaunch);
        await DeclareUrlAsync(env);

        var reply = await env.Runtime.HandleUserMessageAsync(Tenant, env.AgentId, "https://a.es");
        await WaitForCompletedAsync(env);

        Assert.Contains("url_web = https://a.es", reply);
        VerifyLaunchedWithUrl(env, "https://a.es");
        await using var db = CreateDb(env.DbName);
        var saved = ExecutionVariables.Parse((await db.AgentSkills.SingleAsync()).VariablesJson);
        Assert.Equal("https://a.es", Assert.Single(saved).Value); // "otra" no es una variable del pipeline
    }

    [Fact]
    public async Task VariableGuardada_SeUsaSinVolverAPreguntar()
    {
        var env = await BuildAsync(nameof(VariableGuardada_SeUsaSinVolverAPreguntar), false, null, LaunchReply);
        await DeclareUrlAsync(env, """{"url_web":"https://a.es"}""");

        await env.Runtime.WakeAsync(Tenant, env.AgentId);
        await WaitForCompletedAsync(env);

        VerifyLaunchedWithUrl(env, "https://a.es");
    }

    [Fact]
    public async Task AlDespertar_ElAgenteNoGuardaVariables()
    {
        var env = await BuildAsync(nameof(AlDespertar_ElAgenteNoGuardaVariables), false, null, SaveAndLaunch);
        await DeclareUrlAsync(env);

        Assert.Contains("me falta el valor", await env.Runtime.WakeAsync(Tenant, env.AgentId));
        await using var db = CreateDb(env.DbName);
        Assert.Null((await db.AgentSkills.SingleAsync()).VariablesJson);
    }

    [Fact]
    public async Task SinCupo_NoLanzaYLoRegistra()
    {
        var env = await BuildAsync(nameof(SinCupo_NoLanzaYLoRegistra), requireApproval: false, maxPerDay: 1, LaunchReply, alreadyUsedToday: 1);

        var reply = await env.Runtime.WakeAsync(Tenant, env.AgentId);

        Assert.Contains("sin cupo", reply);
        await using var db = CreateDb(env.DbName);
        Assert.Equal(1, await db.AgentSkillRuns.CountAsync(r => r.Status == AgentRunStatus.Blocked));
        env.Executor.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task VariasAccionesEnUnTurno_NoPasanDelCupo()
    {
        var two = """{"reply":"","actions":[{"skill_id":"{SKILL}","prompt":"uno"},{"skill_id":"{SKILL}","prompt":"dos"}]}""";
        var env = await BuildAsync(nameof(VariasAccionesEnUnTurno_NoPasanDelCupo), requireApproval: true, maxPerDay: 1, two);

        await env.Runtime.WakeAsync(Tenant, env.AgentId);

        await using var db = CreateDb(env.DbName);
        Assert.Equal(1, await db.AgentSkillRuns.CountAsync(r => r.Status == AgentRunStatus.PendingApproval));
        Assert.Equal(1, await db.AgentSkillRuns.CountAsync(r => r.Status == AgentRunStatus.Blocked));
    }

    [Fact]
    public async Task ConAprobacion_ProponeConBotonesYLanzaAlAprobar()
    {
        var env = await BuildAsync(nameof(ConAprobacion_ProponeConBotonesYLanzaAlAprobar), requireApproval: true, maxPerDay: null, LaunchReply);

        await env.Runtime.WakeAsync(Tenant, env.AgentId);

        Guid runId;
        await using (var db = CreateDb(env.DbName))
        {
            var run = await db.AgentSkillRuns.SingleAsync();
            Assert.Equal(AgentRunStatus.PendingApproval, run.Status);
            runId = run.Id;
        }
        Assert.Contains(env.Telegram.Bodies, b => b.Contains("inline_keyboard") && b.Contains(AgentRuntime.CallbackApprove + runId.ToString("N")));
        env.Executor.VerifyNoOtherCalls();

        var result = await env.Runtime.ResolveApprovalAsync(Tenant, runId, approved: true);
        Assert.Contains("Aprobado", result);
        await WaitForAsync(async () =>
        {
            await using var db = CreateDb(env.DbName);
            return await db.AgentSkillRuns.AnyAsync(r => r.Status == AgentRunStatus.Completed);
        });
        await using var check = CreateDb(env.DbName);
        Assert.Equal(AgentRunStatus.Completed, (await check.AgentSkillRuns.SingleAsync()).Status);

        // Una segunda pulsacion no vuelve a lanzarla.
        Assert.Contains("ya estaba resuelta", await env.Runtime.ResolveApprovalAsync(Tenant, runId, approved: true));
    }

    [Fact]
    public async Task CambioEnLaCola_SeProponeConBotonesYSeAplicaAlConfirmar()
    {
        var reply = """{"reply":"Propongo un tema","actions":[],"changes":[{"type":"planned_add","project_id":"{SKILL}","content":"Post de invierno","reason":"la cola esta vacia"}]}""";
        var env = await BuildAsync(nameof(CambioEnLaCola_SeProponeConBotonesYSeAplicaAlConfirmar), false, null, reply);

        await env.Runtime.WakeAsync(Tenant, env.AgentId);

        Guid changeId;
        await using (var db = CreateDb(env.DbName))
        {
            var change = await db.AgentChanges.SingleAsync();
            Assert.Equal(AgentChangeStatus.Pending, change.Status);
            Assert.Contains("Post de invierno", change.Summary);
            Assert.False(await db.PlannedPrompts.AnyAsync()); // nada se aplica sin confirmar
            changeId = change.Id;
        }
        Assert.Contains(env.Telegram.Bodies, b => b.Contains(AgentRuntime.CallbackChangeApprove + changeId.ToString("N")));
        // El agente vio el estado de la skill (sin programacion, cola vacia).
        Assert.Contains("programacion: ninguna", (string)env.Provider.Calls[0].Configuration["systemPrompt"]);

        Assert.Contains("Hecho", await env.Runtime.ResolveChangeAsync(Tenant, changeId, approved: true));
        await using (var db = CreateDb(env.DbName))
        {
            Assert.Equal(AgentChangeStatus.Applied, (await db.AgentChanges.SingleAsync()).Status);
            Assert.Equal("Post de invierno", (await db.PlannedPrompts.SingleAsync()).Content);
        }
        Assert.Contains("ya estaba resuelto", await env.Runtime.ResolveChangeAsync(Tenant, changeId, approved: true));
    }

    [Fact]
    public async Task Ajustes_AlDespertarNoSeProponen()
    {
        var reply = """{"reply":"","actions":[],"changes":[{"type":"settings_update","project_id":"{SKILL}","name":"Otro nombre"}]}""";
        var env = await BuildAsync(nameof(Ajustes_AlDespertarNoSeProponen), false, null, reply);

        var text = await env.Runtime.WakeAsync(Tenant, env.AgentId);

        Assert.Contains("solo se cambian si te lo pide", text);
        await using var db = CreateDb(env.DbName);
        Assert.False(await db.AgentChanges.AnyAsync());
    }

    [Fact]
    public async Task CambioRechazado_NoSeAplica()
    {
        var reply = """{"reply":"","actions":[],"changes":[{"type":"settings_update","project_id":"{SKILL}","name":"Otro nombre"}]}""";
        var env = await BuildAsync(nameof(CambioRechazado_NoSeAplica), false, null, reply);

        await env.Runtime.HandleUserMessageAsync(Tenant, env.AgentId, "Renombra el pipeline");
        Guid id;
        await using (var db = CreateDb(env.DbName)) id = (await db.AgentChanges.SingleAsync()).Id;

        await env.Runtime.ResolveChangeAsync(Tenant, id, approved: false);
        await using var check = CreateDb(env.DbName);
        Assert.Equal(AgentChangeStatus.Rejected, (await check.AgentChanges.SingleAsync()).Status);
        Assert.Equal("Post diario", (await check.Projects.SingleAsync()).Name);
    }

    [Fact]
    public async Task Mensaje_PuedeAjustarLasTareas_PeroUnDespertarNo()
    {
        var update = """{"reply":"Hecho","actions":[],"tasks_update":"Publicar dos veces al dia"}""";
        var env = await BuildAsync(nameof(Mensaje_PuedeAjustarLasTareas_PeroUnDespertarNo), false, null, update);

        await env.Runtime.WakeAsync(Tenant, env.AgentId);
        await using (var db = CreateDb(env.DbName))
            Assert.Null((await db.Agents.SingleAsync()).Tasks);

        await env.Runtime.HandleUserMessageAsync(Tenant, env.AgentId, "Publica dos veces al dia");
        await using (var db = CreateDb(env.DbName))
        {
            Assert.Equal("Publicar dos veces al dia", (await db.Agents.SingleAsync()).Tasks);
            var roles = await db.AgentMessages.OrderBy(m => m.CreatedAt).Select(m => m.Role).ToListAsync();
            Assert.Contains("user", roles);
            Assert.Contains("agent", roles);
        }
    }
}
