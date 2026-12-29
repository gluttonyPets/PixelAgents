using System.Text;
using Server.Models;

namespace Server.Services.Ai;

/// <summary>
/// Contrato entre un pipeline y su motor de tematicas: la peticion que recibe el motor, el
/// JSON que tiene que devolver y como se valida antes de que nada llegue a la cola.
/// </summary>
public static class ThemeEngineContract
{
    /// <summary>
    /// Entrada del motor. Es informacion, no instrucciones de como trabajar: eso lo deciden
    /// los modulos del motor.
    /// </summary>
    public static string BuildRequest(
        Project project, int count, string? brief,
        IReadOnlyList<string> alreadyPlanned, IReadOnlyList<string> history, DateOnly today)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"PETICION DE TEMATICAS para el pipeline \"{project.Name}\"");
        sb.AppendLine($"Fecha de hoy: {today:yyyy-MM-dd}");
        sb.AppendLine($"Tematicas que necesita: {count}. Cada una se convierte en una ejecucion que produce UNA sola pieza.");

        Section("Contexto del pipeline", project.Context);
        Section("Indicaciones", brief);
        Section("Ya planificadas o usadas hace poco (no repetir)", Lines(alreadyPlanned));
        Section("Historial de ejecuciones (no repetir)", Lines(history));
        return sb.ToString().TrimEnd();

        void Section(string title, string? body)
        {
            if (string.IsNullOrWhiteSpace(body)) return;
            sb.AppendLine().AppendLine($"{title}:").AppendLine(body.Trim());
        }

        static string Lines(IEnumerable<string> items) => string.Join("\n", items.Select(i => $"- {i}"));
    }

    /// <summary>
    /// Formato de la respuesta. El executor se lo anade a los modulos de texto terminales del
    /// motor, asi que el usuario no tiene que escribirlo en ningun prompt.
    /// </summary>
    public static string BuildOutputContract(
        int count, IReadOnlyList<ProjectVariable> variables,
        IReadOnlyDictionary<string, List<string>>? folderOptions = null) =>
        "FORMATO DE SALIDA OBLIGATORIO. Tu respuesta la lee otro programa: rellena la cola de tematicas de otro pipeline.\n"
        + "Cada elemento es una ejecucion sobre UN solo tema: \"tema\" es su titulo y \"prompt\" la descripcion "
        + "autocontenida de la unica pieza que debe producir. Los dos son obligatorios.\n\n"
        + PlannerSchema.BuildInstruction(count, variables, folderOptions, withTopic: true);

    /// <summary>Tematicas validas de una respuesta y por que se ha descartado el resto.</summary>
    public record ParseResult(List<PlannedPromptDraft> Drafts, List<string> Discarded);

    /// <summary>
    /// Valida la salida de los modulos terminales del motor. Solo pasan los elementos con tema
    /// y prompt que no repitan un tema ya conocido.
    /// </summary>
    public static ParseResult Parse(
        IEnumerable<string> outputs, int count, IReadOnlyList<ProjectVariable> variables,
        IReadOnlyDictionary<string, List<string>>? folderOptions, IEnumerable<string> knownTopics)
    {
        var drafts = new List<PlannedPromptDraft>();
        var discarded = new List<string>();
        var seen = knownTopics.Select(t => t.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var output in outputs)
        {
            foreach (var draft in PlannerSchema.ParseStrict(output, variables, folderOptions, discarded))
            {
                if (!seen.Add(draft.Topic!))
                    discarded.Add($"\"{draft.Topic}\": tema repetido");
                else if (drafts.Count >= count)
                    discarded.Add($"\"{draft.Topic}\": sobra, solo se pidieron {count}");
                else
                    drafts.Add(draft);
            }
        }

        return new ParseResult(drafts, discarded);
    }
}
