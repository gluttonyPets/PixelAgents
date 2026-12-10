using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Agents;
using Xunit;

namespace Server.Tests.Agentes;

/// <summary>
/// Cambios que un agente propone sobre sus skills (programacion, cola del planificador y
/// ajustes): se describen sin tocar nada y solo se aplican al confirmarlos, revalidando.
/// </summary>
public class AgentChangesTests
{
    private static UserDbContext CreateDb(string name) =>
        new(new DbContextOptionsBuilder<UserDbContext>().UseInMemoryDatabase(name).Options);

    private static async Task<(Guid ProjectId, Guid QueuedId, Guid UsedId)> SeedAsync(UserDbContext db, bool withSchedule)
    {
        var projectId = Guid.NewGuid();
        var queued = Guid.NewGuid();
        var used = Guid.NewGuid();
        var now = DateTime.UtcNow;
        db.Projects.Add(new Project { Id = projectId, Name = "Post diario", Context = "Marca de moda", CreatedAt = now, UpdatedAt = now });
        db.ProjectModules.Add(new ProjectModule { Id = Guid.NewGuid(), ProjectId = projectId, AiModuleId = Guid.NewGuid() });
        if (withSchedule)
            db.ProjectSchedules.Add(new ProjectSchedule
            {
                Id = Guid.NewGuid(), ProjectId = projectId, CronExpression = "0 9 * * *", TimeZone = "Europe/Madrid",
                IsEnabled = true, UsePromptQueue = true, CreatedAt = now, UpdatedAt = now,
            });
        db.PlannedPrompts.Add(new PlannedPrompt { Id = queued, ProjectId = projectId, OrderIndex = 0, Content = "Post de otono", Topic = "Otono", CreatedAt = now, UpdatedAt = now });
        db.PlannedPrompts.Add(new PlannedPrompt { Id = used, ProjectId = projectId, OrderIndex = 1, Content = "Ya usado", Status = PlannedPromptStatus.Used, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return (projectId, queued, used);
    }

    private static AgentChange Change(string type, Guid projectId, object payload) => new()
    {
        Id = Guid.NewGuid(), Type = type, ProjectId = projectId, PayloadJson = JsonSerializer.Serialize(payload),
        Summary = "", CreatedAt = DateTime.UtcNow,
    };

    [Fact]
    public async Task Estado_IncluyeProgramacionColaYAjustes()
    {
        await using var db = CreateDb(nameof(Estado_IncluyeProgramacionColaYAjustes));
        var (pid, queued, used) = await SeedAsync(db, withSchedule: true);

        var state = (await AgentChanges.BuildStatesAsync(db, [pid]))[pid];

        Assert.Contains("cron \"0 9 * * *\" (Europe/Madrid), activa", state);
        Assert.Contains("usa la cola: si", state);
        Assert.Contains($"planned_id {queued}", state);
        Assert.Contains("tema \"Otono\"", state);
        Assert.DoesNotContain(used.ToString(), state); // solo las pendientes
        Assert.Contains("contexto: Marca de moda", state);
    }

    [Fact]
    public async Task CrearProgramacion_DescribirNoTocaYAplicarLaCrea()
    {
        await using var db = CreateDb(nameof(CrearProgramacion_DescribirNoTocaYAplicarLaCrea));
        var (pid, _, _) = await SeedAsync(db, withSchedule: false);
        var change = Change(AgentChangeTypes.ScheduleSet, pid, new { cron = "0 10 * * 1-5", time_zone = "Europe/Madrid", use_prompt_queue = true });

        var (summary, error) = await AgentChanges.DescribeAsync(db, change.Type, pid, change.PayloadJson);
        Assert.Null(error);
        Assert.Contains("Crear la programacion", summary);
        Assert.Contains("cron: 0 10 * * 1-5", summary);
        Assert.False(await db.ProjectSchedules.AnyAsync());

        Assert.Null(await AgentChanges.ApplyAsync(db, change));
        var s = await db.ProjectSchedules.SingleAsync();
        Assert.Equal("0 10 * * 1-5", s.CronExpression);
        Assert.True(s.UsePromptQueue);
        Assert.NotNull(s.NextRunAt);
    }

    [Fact]
    public async Task CambiarProgramacion_SoloTocaLoIndicado()
    {
        await using var db = CreateDb(nameof(CambiarProgramacion_SoloTocaLoIndicado));
        var (pid, _, _) = await SeedAsync(db, withSchedule: true);

        Assert.Null(await AgentChanges.ApplyAsync(db, Change(AgentChangeTypes.ScheduleSet, pid, new { enabled = false })));

        var s = await db.ProjectSchedules.SingleAsync();
        Assert.False(s.IsEnabled);
        Assert.Null(s.NextRunAt);
        Assert.Equal("0 9 * * *", s.CronExpression);
        Assert.True(s.UsePromptQueue);
    }

    [Fact]
    public async Task CronInvalido_SeRechaza()
    {
        await using var db = CreateDb(nameof(CronInvalido_SeRechaza));
        var (pid, _, _) = await SeedAsync(db, withSchedule: true);
        var (_, error) = await AgentChanges.DescribeAsync(db, AgentChangeTypes.ScheduleSet, pid, """{"cron":"cada dia"}""");
        Assert.Contains("no es valido", error);
    }

    [Fact]
    public async Task SinCambiosReales_SeRechaza()
    {
        await using var db = CreateDb(nameof(SinCambiosReales_SeRechaza));
        var (pid, _, _) = await SeedAsync(db, withSchedule: true);
        var (_, error) = await AgentChanges.DescribeAsync(db, AgentChangeTypes.ScheduleSet, pid, """{"cron":"0 9 * * *"}""");
        Assert.Contains("ya esta asi", error);
    }

    [Fact]
    public async Task BorrarProgramacion()
    {
        await using var db = CreateDb(nameof(BorrarProgramacion));
        var (pid, _, _) = await SeedAsync(db, withSchedule: true);
        Assert.Null(await AgentChanges.ApplyAsync(db, Change(AgentChangeTypes.ScheduleDelete, pid, new { })));
        Assert.False(await db.ProjectSchedules.AnyAsync());
    }

    [Fact]
    public async Task Cola_AnadirEditarYQuitar()
    {
        await using var db = CreateDb(nameof(Cola_AnadirEditarYQuitar));
        var (pid, queued, _) = await SeedAsync(db, withSchedule: true);

        Assert.Null(await AgentChanges.ApplyAsync(db, Change(AgentChangeTypes.PlannedAdd, pid,
            new { content = "Post de invierno", topic = "Invierno", variables = new { tematica = "invierno" } })));
        var added = await db.PlannedPrompts.SingleAsync(p => p.Topic == "Invierno");
        Assert.Equal(2, added.OrderIndex); // al final de la cola
        Assert.Contains("invierno", added.VariablesJson);

        Assert.Null(await AgentChanges.ApplyAsync(db, Change(AgentChangeTypes.PlannedUpdate, pid,
            new { planned_id = queued.ToString(), content = "Post de otono con calabazas" })));
        var edited = await db.PlannedPrompts.SingleAsync(p => p.Id == queued);
        Assert.Equal("Post de otono con calabazas", edited.Content);
        Assert.Equal("Otono", edited.Topic); // lo no indicado se conserva

        Assert.Null(await AgentChanges.ApplyAsync(db, Change(AgentChangeTypes.PlannedDelete, pid, new { planned_id = queued.ToString() })));
        Assert.False(await db.PlannedPrompts.AnyAsync(p => p.Id == queued));
    }

    [Fact]
    public async Task Cola_NoSeTocaLoYaUsado()
    {
        await using var db = CreateDb(nameof(Cola_NoSeTocaLoYaUsado));
        var (pid, _, used) = await SeedAsync(db, withSchedule: true);
        var (_, error) = await AgentChanges.DescribeAsync(db, AgentChangeTypes.PlannedDelete, pid,
            JsonSerializer.Serialize(new { planned_id = used.ToString() }));
        Assert.Contains("ya se uso", error);
    }

    [Fact]
    public async Task Ajustes_CambianNombreYContextoSinTocarLaEstructura()
    {
        await using var db = CreateDb(nameof(Ajustes_CambianNombreYContextoSinTocarLaEstructura));
        var (pid, _, _) = await SeedAsync(db, withSchedule: false);

        var change = Change(AgentChangeTypes.SettingsUpdate, pid, new { name = "Post diario moda", context = "Marca de moda sostenible", learning_enabled = false });
        var (summary, _) = await AgentChanges.DescribeAsync(db, change.Type, pid, change.PayloadJson);
        Assert.Contains("nombre: Post diario -> Post diario moda", summary);

        Assert.Null(await AgentChanges.ApplyAsync(db, change));
        var p = await db.Projects.SingleAsync();
        Assert.Equal("Post diario moda", p.Name);
        Assert.Equal("Marca de moda sostenible", p.Context);
        Assert.False(p.LearningEnabled);
        Assert.Equal(1, await db.ProjectModules.CountAsync());
    }

    [Fact]
    public void Validacion_SoloSkillsTiposConocidosYAjustesAPeticion()
    {
        var skill = Guid.NewGuid();
        var skills = new HashSet<Guid> { skill };
        Assert.Contains("no es una skill", AgentChanges.ValidateBasic(new ProposedChange(AgentChangeTypes.PlannedAdd, Guid.NewGuid(), "{}", null), skills, true));
        Assert.Contains("desconocido", AgentChanges.ValidateBasic(new ProposedChange("module_delete", skill, "{}", null), skills, true));
        Assert.Contains("solo se cambian si te lo pide", AgentChanges.ValidateBasic(new ProposedChange(AgentChangeTypes.SettingsUpdate, skill, "{}", null), skills, false));
        Assert.Null(AgentChanges.ValidateBasic(new ProposedChange(AgentChangeTypes.SettingsUpdate, skill, "{}", null), skills, true));
        Assert.Null(AgentChanges.ValidateBasic(new ProposedChange(AgentChangeTypes.ScheduleSet, skill, "{}", null), skills, false));
    }

    [Fact]
    public void Decision_LeeLosCambios()
    {
        var pid = Guid.NewGuid();
        var d = AgentBrain.ParseDecision($$"""
            {"reply":"ok","actions":[],"changes":[{"type":"Planned_Add","project_id":"{{pid}}","content":"x","reason":"falta contenido"},{"type":"planned_add","project_id":"mal"}]}
            """);
        var c = Assert.Single(d.Changes);
        Assert.Equal(AgentChangeTypes.PlannedAdd, c.Type);
        Assert.Equal(pid, c.ProjectId);
        Assert.Equal("falta contenido", c.Reason);
        Assert.Contains("\"content\":\"x\"", c.PayloadJson);
    }
}
