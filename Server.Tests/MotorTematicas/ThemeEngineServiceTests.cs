using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Server.Data;
using Server.Models;
using Server.Services;
using Server.Services.Ai;
using Server.Services.Ai.Handlers;
using Server.Services.Scheduler;
using Xunit;

namespace Server.Tests.MotorTematicas;

public class ThemeEngineServiceTests
{
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly Guid _main = Guid.NewGuid();
    private readonly Guid _engine = Guid.NewGuid();
    private readonly Guid _terminal = Guid.NewGuid();
    private readonly Mock<IPipelineExecutor> _executor = new();
    private string? _sentInput;
    private string? _sentContract;

    private UserDbContext Db() =>
        new(new DbContextOptionsBuilder<UserDbContext>().UseInMemoryDatabase(_dbName).Options);

    private async Task SeedAsync(string output, string status = "Completed", string? extraModuleType = null)
    {
        await using var db = Db();
        var now = DateTime.UtcNow;
        db.Projects.AddRange(
            new Project { Id = _main, Name = "Mascotas", Context = "Perros y gatos", CreatedAt = now, UpdatedAt = now },
            new Project { Id = _engine, Name = "Buscador", CreatedAt = now, UpdatedAt = now });
        AddModule(Guid.NewGuid(), "Start");
        AddModule(_terminal, "Text");
        if (extraModuleType is not null) AddModule(Guid.NewGuid(), extraModuleType);
        db.PlannedPrompts.Add(new PlannedPrompt
        {
            Id = Guid.NewGuid(), ProjectId = _main, OrderIndex = 4, Topic = "Huellas", Content = "x",
            Status = PlannedPromptStatus.Used, CreatedAt = now, UpdatedAt = now,
        });
        db.ThemeEngines.Add(new ThemeEngine
        {
            ProjectId = _main, EngineProjectId = _engine, Count = 2, Brief = "Solo perros", UpdatedAt = now,
        });
        await db.SaveChangesAsync();

        _executor.Setup(e => e.ExecuteAsync(_engine, It.IsAny<string?>(), It.IsAny<UserDbContext>(), "t",
                It.IsAny<CancellationToken>(), false, It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<IReadOnlyList<ProducedFile>?>(), It.IsAny<string?>()))
            .Returns(async (Guid id, string? input, UserDbContext d, string _, CancellationToken _, bool _,
                IReadOnlyDictionary<string, string>? _, IReadOnlyList<ProducedFile>? _, string? contract) =>
            {
                (_sentInput, _sentContract) = (input, contract);
                var execution = new ProjectExecution
                {
                    Id = Guid.NewGuid(), ProjectId = id, Status = status, WorkspacePath = "w", CreatedAt = DateTime.UtcNow,
                };
                d.ProjectExecutions.Add(execution);
                d.StepExecutions.Add(new StepExecution
                {
                    Id = Guid.NewGuid(), ExecutionId = execution.Id, ProjectModuleId = _terminal, Status = "Completed",
                    OutputData = JsonSerializer.Serialize(new StepOutput { Type = "text", Content = output }, AiJson.Compact),
                    CreatedAt = DateTime.UtcNow,
                });
                await d.SaveChangesAsync();
                return execution;
            });

        void AddModule(Guid id, string type) => db.ProjectModules.Add(new ProjectModule
        {
            Id = id, ProjectId = _engine, IsActive = true, CreatedAt = now, UpdatedAt = now,
            AiModule = new AiModule
            {
                Id = Guid.NewGuid(), Name = type, ModuleType = type, ProviderType = "System", ModelName = type,
                CreatedAt = now, UpdatedAt = now,
            },
        });
    }

    private Task<ThemeEngineResult> RequestAsync(bool onlyIfEmpty = true)
    {
        var factory = new Mock<ITenantDbContextFactory>();
        factory.Setup(f => f.Create("t")).Returns(Db);
        return new ThemeEngineService(_executor.Object, factory.Object, NullLogger<ThemeEngineService>.Instance)
            .RequestAsync(_main, "t", onlyIfEmpty);
    }

    private void VerifyRuns(int times) => _executor.Verify(e => e.ExecuteAsync(
        It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<UserDbContext>(), It.IsAny<string>(),
        It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
        It.IsAny<IReadOnlyList<ProducedFile>?>(), It.IsAny<string?>()), Times.Exactly(times));

    [Fact]
    public async Task ColaVacia_PideAlMotorYEncolaAlFinal()
    {
        await SeedAsync("""{"prompts":[{"tema":"Hierba","prompt":"Por que comen hierba"},{"tema":"huellas","prompt":"repe"}]}""");

        var result = await RequestAsync();

        Assert.True(result.Success);
        Assert.Contains("Perros y gatos", _sentInput);
        Assert.Contains("Solo perros", _sentInput);
        Assert.Contains("- Huellas", _sentInput);
        Assert.Contains("\"prompts\"", _sentContract);

        await using var db = Db();
        var added = await db.PlannedPrompts.SingleAsync(p => p.Status == PlannedPromptStatus.Pending);
        Assert.Equal((_main, "Hierba", 5), (added.ProjectId, added.Topic, added.OrderIndex));
        var engine = await db.ThemeEngines.SingleAsync();
        Assert.Equal(1, engine.LastAddedCount);
        Assert.Null(engine.LastError);
        Assert.Contains("repetido", engine.LastDiscarded);

        // Ya hay pendientes: el rellenado automatico no vuelve a gastar una ejecucion.
        Assert.True((await RequestAsync()).Success);
        VerifyRuns(1);
    }

    [Theory]
    [InlineData("Te propongo hablar de gatos", "Completed")]
    [InlineData("""[{"tema":"A","prompt":"a"}]""", "Failed")]
    public async Task MotorFalla_NoEncolaNadaYEsperaParaReintentar(string output, string status)
    {
        await SeedAsync(output, status);

        Assert.False((await RequestAsync()).Success);

        await using var db = Db();
        Assert.False(await ThemeEngineService.HasPendingAsync(db, _main));
        Assert.NotNull((await db.ThemeEngines.SingleAsync()).LastError);
        Assert.Empty(await ThemeEngineBackgroundService.LoadDueAsync(db, DateTime.UtcNow));
        Assert.Single(await ThemeEngineBackgroundService.LoadDueAsync(db, DateTime.UtcNow + ThemeEngineService.RetryDelay));
    }

    [Fact]
    public async Task MotorConPasoHumano_SeRechazaSinEjecutarlo()
    {
        await SeedAsync("[]", extraModuleType: "Interaction");

        Assert.Contains("Interaction", (await RequestAsync()).Error);
        VerifyRuns(0);
    }
}
