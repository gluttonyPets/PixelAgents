using System.Text;
using static Client.Models.ExecutionLogExporter;

namespace Client.Models;

/// <summary>Textos con los que se ensenan los codigos de un agente, en la pagina y en su log.</summary>
public static class AgentLabels
{
    public static string Role(string role) => role switch { "user" => "Tu", "agent" => "Agente", _ => "Sistema" };

    public static string RunStatus(string status) => status switch
    {
        "PendingApproval" => "Pendiente",
        "Rejected" => "Rechazada",
        "Running" => "En curso",
        "Completed" => "Completada",
        "Failed" => "Fallida",
        "Blocked" => "Bloqueada",
        _ => status,
    };

    public static string ChangeType(string type) => type switch
    {
        "schedule_set" => "Programacion",
        "schedule_delete" => "Borrar programacion",
        "planned_add" => "Anadir a la cola",
        "planned_update" => "Editar la cola",
        "planned_delete" => "Quitar de la cola",
        "settings_update" => "Ajustes",
        _ => type,
    };

    public static string ChangeStatus(string status) => status switch
    {
        "Pending" => "Pendiente",
        "Applied" => "Aplicado",
        "Rejected" => "Rechazado",
        "Failed" => "No aplicado",
        _ => status,
    };
}

/// <summary>
/// Escribe en texto plano el historial de un agente: su configuracion, la conversacion,
/// las skills que ha usado (con prompt, motivo y error) y los cambios que ha propuesto.
/// Mismo formato que el log de una ejecucion (<see cref="ExecutionLogExporter"/>): horas
/// en local, en orden cronologico y sin recortar textos.
/// </summary>
public static class AgentLogExporter
{
    /// <summary>Nombre de fichero sugerido: `log-agente-&lt;nombre&gt;-&lt;fecha&gt;.txt`.</summary>
    public static string SuggestFileName(string agentName, DateTime nowUtc)
        => $"log-agente-{PipelineExporter.Slugify(agentName)}-{nowUtc.ToLocalTime():yyyyMMdd-HHmm}.txt";

    public static string ToText(AgentDetailResponse agent, AgentActivityResponse activity)
    {
        var sb = new StringBuilder();

        sb.AppendLine("================================================================");
        sb.AppendLine(" PixelAgents - Log de agente");
        sb.AppendLine("================================================================");
        Field(sb, "Agente", agent.Name);
        Field(sb, "Agente id", agent.Id.ToString());
        Field(sb, "Estado", agent.IsEnabled ? "Activo" : "En pausa");
        Field(sb, "Autonomia", agent.RequireApproval ? "Pide aprobacion" : "Trabaja solo");
        Field(sb, "Modelo", agent.ModelName is null ? "(por defecto)" : $"{agent.ModelProvider} / {agent.ModelName}");
        Field(sb, "Despertar", agent.WakeEnabled ? $"{agent.WakeCron} ({agent.TimeZone})" : "(desactivado)");
        Field(sb, "Ultimo despertar", agent.LastWakeAt is { } last ? Moment(last) : "-");
        Field(sb, "Proximo despertar", agent.WakeEnabled && agent.NextWakeAt is { } next ? Moment(next) : "-");
        Field(sb, "Skills", agent.Skills.Count == 0 ? "(ninguna)" : string.Join(", ", agent.Skills.Select(s => s.ProjectName)));
        Field(sb, "Exportado", Moment(DateTime.UtcNow));

        Section(sb, "INDICACIONES");
        Block(sb, "Rol", agent.Role);
        Block(sb, "Tareas", agent.Tasks);
        Block(sb, "Responsabilidades", agent.Responsibilities);
        Block(sb, "Otras", agent.ExtraInstructions);

        Section(sb, $"CONVERSACION ({activity.Messages.Count})");
        if (activity.Messages.Count == 0) sb.AppendLine("(sin mensajes)");
        foreach (var m in activity.Messages.OrderBy(m => m.CreatedAt))
            Block(sb, $"{Moment(m.CreatedAt)} [{AgentLabels.Role(m.Role)}]", m.Content);

        Section(sb, $"SKILLS USADAS ({activity.Runs.Count})");
        if (activity.Runs.Count == 0) sb.AppendLine("(ninguna)");
        foreach (var r in activity.Runs.OrderBy(r => r.CreatedAt))
        {
            sb.AppendLine();
            sb.AppendLine($"{Moment(r.CreatedAt)} {r.ProjectName}");
            Field(sb, "  Estado", $"{AgentLabels.RunStatus(r.Status)} ({r.Status})");
            Field(sb, "  Fin", r.FinishedAt is { } end ? Moment(end) : "(sin terminar)");
            Field(sb, "  Duracion", Duration(r.CreatedAt, r.FinishedAt));
            Field(sb, "  Proyecto id", r.ProjectId.ToString());
            if (r.ExecutionId is { } executionId) Field(sb, "  Ejecucion", executionId.ToString());
            Block(sb, "  Motivo", r.Reason);
            Block(sb, "  Prompt", r.Prompt);
            Block(sb, "  Error", r.Error);
        }

        var changes = activity.Changes ?? [];
        Section(sb, $"CAMBIOS PROPUESTOS ({changes.Count})");
        if (changes.Count == 0) sb.AppendLine("(ninguno)");
        foreach (var c in changes.OrderBy(c => c.CreatedAt))
        {
            sb.AppendLine();
            sb.AppendLine($"{Moment(c.CreatedAt)} {AgentLabels.ChangeType(c.Type)} - {c.ProjectName}");
            Field(sb, "  Estado", $"{AgentLabels.ChangeStatus(c.Status)} ({c.Status})");
            if (c.ResolvedAt is { } resolved) Field(sb, "  Resuelto", Moment(resolved));
            Block(sb, "  Cambio", c.Summary);
            Block(sb, "  Motivo", c.Reason);
            Block(sb, "  Error", c.Error);
        }

        return sb.ToString();
    }
}
