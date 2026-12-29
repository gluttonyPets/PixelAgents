using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;

namespace Server.Services.Ai;

public record ThemeEngineResult(bool Success, int Added, string? Error = null);

/// <summary>
/// Pide tematicas al motor asignado a un pipeline: monta la peticion, ejecuta el pipeline
/// motor, valida su respuesta y anade a la cola solo lo que cumple el contrato.
/// </summary>
public class ThemeEngineService
{
    public const int MaxCount = 50;

    /// <summary>Espera antes de volver a pedir solo tras un fallo.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromHours(6);

    // Una peticion a la vez por pipeline: el rellenado automatico, el boton y la ejecucion
    // programada pueden coincidir y cada peticion cuesta una ejecucion entera del motor.
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();

    private readonly IPipelineExecutor _executor;
    private readonly ITenantDbContextFactory _factory;
    private readonly ILogger<ThemeEngineService> _log;

    public ThemeEngineService(
        IPipelineExecutor executor, ITenantDbContextFactory factory, ILogger<ThemeEngineService> log)
    {
        _executor = executor;
        _factory = factory;
        _log = log;
    }

    public static bool IsRunning(Guid projectId) =>
        Locks.TryGetValue(projectId, out var gate) && gate.CurrentCount == 0;

    /// <param name="onlyIfEmpty">No pide nada si la cola ya tiene pendientes, p. ej. porque los
    /// ha traido otra peticion mientras se esperaba el turno.</param>
    public async Task<ThemeEngineResult> RequestAsync(
        Guid projectId, string tenantDbName, bool onlyIfEmpty, CancellationToken ct = default)
    {
        var gate = Locks.GetOrAdd(projectId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var db = _factory.Create(tenantDbName);
            var engine = await db.ThemeEngines.FirstOrDefaultAsync(e => e.ProjectId == projectId, ct);
            if (engine is null) return new(false, 0, "Este pipeline no tiene motor de tematicas asignado");

            if (onlyIfEmpty && await HasPendingAsync(db, projectId, ct))
                return new(true, 0);

            ThemeEngineResult result;
            var discarded = new List<string>();
            try
            {
                result = await RunAsync(db, engine, tenantDbName, discarded, ct);
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // El servidor se apaga: no es un fallo del motor, se vuelve a pedir al arrancar.
                engine.NextAttemptAt = null;
                await db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Theme engine {Engine} failed for project {ProjectId}", engine.EngineProjectId, projectId);
                result = new(false, 0, ex.Message);
            }

            // Se relee: el usuario puede haber cambiado o quitado el motor mientras corria.
            db.ChangeTracker.Clear();
            var current = await db.ThemeEngines.FirstOrDefaultAsync(e => e.ProjectId == projectId, ct);
            if (current is not null)
            {
                var now = DateTime.UtcNow;
                current.LastRunAt = now;
                current.LastAddedCount = result.Added;
                current.LastError = result.Error;
                current.LastDiscarded = discarded.Count == 0 ? null : string.Join("\n", discarded);
                current.NextAttemptAt = result.Success ? null : now + RetryDelay;
                await db.SaveChangesAsync(ct);
            }
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ThemeEngineResult> RunAsync(
        UserDbContext db, ThemeEngine engine, string tenantDbName, List<string> discarded, CancellationToken ct)
    {
        if (await ValidateAsync(db, engine.EngineProjectId, ct) is { } problem)
            return new(false, 0, problem);

        var project = await db.Projects.FirstAsync(p => p.Id == engine.ProjectId, ct);
        var request = await BuildRequestAsync(db, project, engine.Count, engine.Brief, ct);

        // Contexto propio: el executor llena el change tracker con toda la ejecucion.
        await using var engineDb = _factory.Create(tenantDbName);
        // useHistory:false: lo que no hay que repetir es del pipeline principal y ya va en la peticion.
        var execution = await _executor.ExecuteAsync(
            engine.EngineProjectId, request.Input, engineDb, tenantDbName, ct,
            useHistory: false, outputContract: request.Contract);

        if (!string.Equals(execution.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            return new(false, 0, $"El pipeline motor termino con estado '{execution.Status}'. Mira su historial.");

        var engineProject = await engineDb.Projects.AsNoTracking()
            .Include(p => p.ProjectModules).ThenInclude(pm => pm.AiModule)
            .FirstAsync(p => p.Id == engine.EngineProjectId, ct);
        var steps = await PipelineOutput.LoadTerminalStepsAsync(engineDb, engineProject, execution.Id, ct);

        var parsed = ThemeEngineContract.Parse(
            steps.Select(ReadText).Where(t => t.Length > 0),
            engine.Count, request.Variables, request.Folders, request.KnownTopics);
        discarded.AddRange(parsed.Discarded);

        if (parsed.Drafts.Count == 0)
            return new(false, 0, "El motor no devolvio ninguna tematica valida con el formato pedido.");

        await PlannedPromptQueue.AppendAsync(db, engine.ProjectId, parsed.Drafts, ct);
        _log.LogInformation("Theme engine {Engine} added {Count} topic(s) to project {ProjectId}",
            engine.EngineProjectId, parsed.Drafts.Count, engine.ProjectId);
        return new(true, parsed.Drafts.Count);
    }

    public record Request(
        string Input, string Contract, IReadOnlyList<string> KnownTopics,
        IReadOnlyList<ProjectVariable> Variables, IReadOnlyDictionary<string, List<string>> Folders);

    /// <summary>Lo que se envia al motor; la pantalla lo usa tambien como vista previa.</summary>
    public static async Task<Request> BuildRequestAsync(
        UserDbContext db, Project project, int count, string? brief, CancellationToken ct = default)
    {
        var variables = await db.ProjectVariables
            .Where(v => v.ProjectId == project.Id)
            .OrderBy(v => v.SortOrder).ThenBy(v => v.CreatedAt)
            .ToListAsync(ct);
        var folders = await PromptPlannerService.LoadFolderOptionsAsync(db, project.Id, variables, ct);
        var known = await PromptPlannerService.LoadPlannedTopicsAsync(db, project.Id, includePending: true, ct);
        var history = await PromptPlannerService.LoadExecutionHistoryAsync(db, project.Id, ct);

        return new(
            ThemeEngineContract.BuildRequest(
                project, count, brief, known, history, DateOnly.FromDateTime(DateTime.UtcNow)),
            ThemeEngineContract.BuildOutputContract(count, variables, folders),
            known, variables, folders);
    }

    /// <summary>Motivo por el que un pipeline no puede hacer de motor, o null si puede.</summary>
    public static async Task<string?> ValidateAsync(UserDbContext db, Guid engineProjectId, CancellationToken ct = default)
    {
        var engine = await db.Projects.AsNoTracking()
            .Include(p => p.ProjectModules).ThenInclude(pm => pm.AiModule)
            .FirstOrDefaultAsync(p => p.Id == engineProjectId && p.DeletedAt == null, ct);
        if (engine is null) return "El pipeline motor ya no existe o esta en la papelera.";

        var active = engine.ProjectModules.Where(pm => pm.IsActive).ToList();
        if (active.All(pm => pm.AiModule.ModuleType == "Start"))
            return $"'{engine.Name}' no tiene ningun modulo que genere tematicas.";
        if (active.Count(pm => pm.AiModule.ModuleType == "Start") != 1)
            return $"'{engine.Name}' necesita un modulo de Inicio para recibir la peticion.";

        var pausing = PipelineOutput.FindPausingTypes(active);
        return pausing.Count == 0
            ? null
            : $"'{engine.Name}' contiene modulos que esperan a una persona ({string.Join(", ", pausing)}). Un motor tiene que correr solo.";
    }

    public static Task<bool> HasPendingAsync(UserDbContext db, Guid projectId, CancellationToken ct = default) =>
        db.PlannedPrompts.AnyAsync(p => p.ProjectId == projectId && p.Status == PlannedPromptStatus.Pending, ct);

    private static string ReadText(StepExecution step)
    {
        if (string.IsNullOrWhiteSpace(step.OutputData)) return "";
        try { return JsonSerializer.Deserialize<StepOutput>(step.OutputData, AiJson.Compact)?.Content ?? ""; }
        catch (JsonException) { return ""; }
    }
}
