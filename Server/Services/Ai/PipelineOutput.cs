using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;

namespace Server.Services.Ai;

/// <summary>
/// Lo que comparten quienes usan un pipeline como si fuera una funcion (nodo Sub-proyecto y
/// motor de tematicas): comprobar que puede correr sin una persona y leer su resultado.
/// </summary>
public static class PipelineOutput
{
    /// <summary>Modulos que pausan la ejecucion esperando a una persona.</summary>
    private static readonly HashSet<string> PausingTypes =
        new(StringComparer.OrdinalIgnoreCase) { "Interaction", "Checkpoint" };

    public static List<string> FindPausingTypes(IEnumerable<ProjectModule> activeModules) => activeModules
        .Select(pm => pm.AiModule.ModuleType)
        .Where(PausingTypes.Contains)
        .Distinct()
        .ToList();

    /// <summary>
    /// Pasos completados de los modulos terminales (activos y sin conexion saliente). Si no
    /// hay ninguno, el ultimo paso completado.
    /// </summary>
    public static async Task<List<StepExecution>> LoadTerminalStepsAsync(
        UserDbContext db, Project project, Guid executionId, CancellationToken ct)
    {
        var modulesWithOutgoing = (await db.ModuleConnections
            .Where(c => c.ProjectId == project.Id)
            .Select(c => c.FromModuleId)
            .ToListAsync(ct)).ToHashSet();

        // Start solo seria terminal en un proyecto vacio.
        var terminalIds = project.ProjectModules
            .Where(pm => pm.IsActive
                && pm.AiModule.ModuleType != "Start"
                && !modulesWithOutgoing.Contains(pm.Id))
            .Select(pm => pm.Id)
            .ToHashSet();

        var steps = await db.StepExecutions
            .Include(s => s.Files)
            .Where(s => s.ExecutionId == executionId && s.Status == "Completed")
            .ToListAsync(ct);

        var terminal = steps.Where(s => terminalIds.Contains(s.ProjectModuleId)).ToList();
        if (terminal.Count == 0 && steps.Count > 0)
            terminal = [steps.OrderBy(s => s.CompletedAt).Last()];
        return terminal;
    }
}
