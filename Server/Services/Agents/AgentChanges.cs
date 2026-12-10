using System.Text;
using System.Text.Json;
using Cronos;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Ai;
using Server.Services.Scheduler;

namespace Server.Services.Agents
{
    /// <summary>Cambio tal como lo devuelve el modelo, antes de validarlo.</summary>
    public sealed record ProposedChange(string Type, Guid ProjectId, string PayloadJson, string? Reason);

    /// <summary>
    /// Cambios que un agente puede proponer sobre los pipelines que tiene como skill: su
    /// programacion, su cola del planificador y sus ajustes. La estructura del pipeline
    /// (modulos, conexiones, variables) queda fuera a proposito: no hay tipo para tocarla.
    ///
    /// La misma rutina sirve para describir el cambio al proponerlo (sin tocar nada) y
    /// para aplicarlo al aprobarlo, asi que se valida dos veces contra el estado real.
    /// </summary>
    public static class AgentChanges
    {
        public const string DefaultTimeZone = "Europe/Madrid";
        private const int MaxQueueInPrompt = 10;

        // ─────────────────────────── estado que ve el agente ───────────────────────────

        /// <summary>Programacion, cola y ajustes de cada pipeline, como texto para el prompt.</summary>
        public static async Task<Dictionary<Guid, string>> BuildStatesAsync(UserDbContext db, IReadOnlyCollection<Guid> projectIds,
            CancellationToken ct = default)
        {
            var projects = await db.Projects.Where(p => projectIds.Contains(p.Id)).ToListAsync(ct);
            var schedules = await db.ProjectSchedules.Where(s => projectIds.Contains(s.ProjectId)).ToListAsync(ct);
            var queue = await db.PlannedPrompts
                .Where(q => projectIds.Contains(q.ProjectId) && q.Status == PlannedPromptStatus.Pending)
                .OrderBy(q => q.OrderIndex).ToListAsync(ct);

            var result = new Dictionary<Guid, string>();
            foreach (var p in projects)
            {
                var sb = new StringBuilder();
                sb.AppendLine("ajustes:");
                sb.AppendLine($"  nombre: {p.Name}");
                sb.AppendLine($"  descripcion: {Short(p.Description, 300) ?? "(vacia)"}");
                sb.AppendLine($"  contexto: {Short(p.Context, 600) ?? "(vacio)"}");
                sb.AppendLine($"  fijado: {YesNo(p.IsPinned)}, de prueba: {YesNo(p.IsTestProject)}, aprendizaje: {YesNo(p.LearningEnabled)}");

                var s = schedules.FirstOrDefault(x => x.ProjectId == p.Id);
                if (s is null)
                    sb.AppendLine("programacion: ninguna");
                else
                {
                    sb.AppendLine($"programacion: cron \"{s.CronExpression}\" ({s.TimeZone}), {(s.IsEnabled ? "activa" : "pausada")}"
                        + (s.NextRunAt is { } n ? $", proxima {n:yyyy-MM-dd HH:mm} UTC" : ""));
                    sb.AppendLine($"  usa la cola: {YesNo(s.UsePromptQueue)}, autoplanificar temas: {YesNo(s.AutoPlanTopics)}, historial: {YesNo(s.UseHistory)}");
                    if (!string.IsNullOrWhiteSpace(s.UserInput)) sb.AppendLine($"  input fijo: {Short(s.UserInput, 300)}");
                    if (!string.IsNullOrWhiteSpace(s.VariablesJson)) sb.AppendLine($"  variables: {s.VariablesJson}");
                }

                var q = queue.Where(x => x.ProjectId == p.Id).ToList();
                sb.AppendLine($"cola del planificador: {q.Count} pendiente(s)");
                foreach (var item in q.Take(MaxQueueInPrompt))
                    sb.AppendLine($"  - planned_id {item.Id} (#{item.OrderIndex + 1})"
                        + (item.Topic is null ? "" : $" tema \"{item.Topic}\"")
                        + $": {Short(item.Content, 200)}"
                        + (string.IsNullOrWhiteSpace(item.VariablesJson) ? "" : $" variables {item.VariablesJson}"));
                if (q.Count > MaxQueueInPrompt) sb.AppendLine($"  ... y {q.Count - MaxQueueInPrompt} mas");
                result[p.Id] = sb.ToString().TrimEnd();
            }
            return result;
        }

        /// <summary>Instrucciones del prompt sobre como proponer cambios.</summary>
        public const string PromptInstructions = @"[Cambios en tus skills]
Puedes proponer cambios en la programacion, la cola del planificador y los ajustes de los pipelines que tienes como skill. Nunca se aplican solos: tu responsable los confirma uno a uno. No puedes tocar la estructura del pipeline (modulos, conexiones, variables). Los ajustes (settings_update) solo si tu responsable te lo pide.
Cada cambio va en ""changes"" con ""type"", ""project_id"", ""reason"" y sus campos (omite los que no cambian):
- schedule_set: cron (5 campos), time_zone, enabled, user_input, use_prompt_queue, auto_plan_topics, use_history, variables {clave: valor}. Crea la programacion si no existe (entonces cron es obligatorio).
- schedule_delete: borra la programacion.
- planned_add: content, topic, variables. Anade una ejecucion al final de la cola.
- planned_update: planned_id y content, topic o variables.
- planned_delete: planned_id.
- settings_update: name, description, context, is_pinned, is_test, learning_enabled.";

        // ─────────────────────────── validacion y aplicacion ───────────────────────────

        /// <summary>Comprobaciones que no necesitan BD. Devuelve el motivo del rechazo o null.</summary>
        public static string? ValidateBasic(ProposedChange change, IReadOnlySet<Guid> skillIds, bool requestedByUser)
        {
            if (!AgentChangeTypes.All.Contains(change.Type))
                return $"tipo de cambio desconocido ({change.Type})";
            if (!skillIds.Contains(change.ProjectId))
                return "ese pipeline no es una skill del agente";
            if (change.Type == AgentChangeTypes.SettingsUpdate && !requestedByUser)
                return "los ajustes solo se cambian si te lo pide tu responsable";
            return null;
        }

        /// <summary>Describe el cambio contra el estado actual sin tocar nada.</summary>
        public static Task<(string? Summary, string? Error)> DescribeAsync(UserDbContext db, string type, Guid projectId,
            string payloadJson, CancellationToken ct = default) =>
            RunAsync(db, type, projectId, payloadJson, apply: false, ct);

        /// <summary>Aplica el cambio (y guarda). Devuelve el error o null.</summary>
        public static async Task<string?> ApplyAsync(UserDbContext db, AgentChange change, CancellationToken ct = default)
        {
            var (_, error) = await RunAsync(db, change.Type, change.ProjectId, change.PayloadJson, apply: true, ct);
            return error;
        }

        private static async Task<(string? Summary, string? Error)> RunAsync(UserDbContext db, string type, Guid projectId,
            string payloadJson, bool apply, CancellationToken ct)
        {
            JsonElement payload;
            try { payload = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson).RootElement; }
            catch (JsonException) { return (null, "los datos del cambio no son JSON valido"); }

            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.DeletedAt == null, ct);
            if (project is null) return (null, "el pipeline no existe o esta en la papelera");
            var p = new Payload(payload);

            (string? Summary, string? Error) result = type switch
            {
                AgentChangeTypes.ScheduleSet => await ScheduleSetAsync(db, project, p, apply, ct),
                AgentChangeTypes.ScheduleDelete => await ScheduleDeleteAsync(db, project, apply, ct),
                AgentChangeTypes.PlannedAdd => await PlannedAddAsync(db, project, p, apply, ct),
                AgentChangeTypes.PlannedUpdate => await PlannedUpdateAsync(db, project, p, apply, ct),
                AgentChangeTypes.PlannedDelete => await PlannedDeleteAsync(db, project, p, apply, ct),
                AgentChangeTypes.SettingsUpdate => SettingsUpdate(project, p, apply),
                _ => (null, $"tipo de cambio desconocido ({type})"),
            };
            if (apply && result.Error is null) await db.SaveChangesAsync(ct);
            return result;
        }

        private static async Task<(string?, string?)> ScheduleSetAsync(UserDbContext db, Project project, Payload p, bool apply, CancellationToken ct)
        {
            var s = await db.ProjectSchedules.FirstOrDefaultAsync(x => x.ProjectId == project.Id, ct);
            var cron = p.Str("cron")?.Trim() ?? s?.CronExpression;
            if (string.IsNullOrWhiteSpace(cron)) return (null, "para crear la programacion hace falta el cron");
            try { CronExpression.Parse(cron); }
            catch { return (null, $"el cron \"{cron}\" no es valido (5 campos)"); }
            var tz = p.Str("time_zone")?.Trim() ?? s?.TimeZone ?? DefaultTimeZone;
            try { TimeZoneInfo.FindSystemTimeZoneById(tz); }
            catch { return (null, $"zona horaria desconocida ({tz})"); }

            var enabled = p.Bool("enabled") ?? s?.IsEnabled ?? true;
            var userInput = p.Has("user_input") ? Clean(p.Str("user_input")) : s?.UserInput;
            var useQueue = p.Bool("use_prompt_queue") ?? s?.UsePromptQueue ?? false;
            var autoPlan = p.Bool("auto_plan_topics") ?? s?.AutoPlanTopics ?? false;
            var useHistory = p.Bool("use_history") ?? s?.UseHistory ?? true;
            var vars = p.Has("variables") ? ExecutionVariables.Serialize(p.Vars("variables")) : s?.VariablesJson;

            var diff = new List<string>();
            Diff(diff, "cron", s?.CronExpression, cron);
            Diff(diff, "zona", s?.TimeZone, tz);
            Diff(diff, "activa", s is null ? null : YesNo(s.IsEnabled), YesNo(enabled));
            Diff(diff, "input fijo", s?.UserInput, userInput);
            Diff(diff, "usa la cola", s is null ? null : YesNo(s.UsePromptQueue), YesNo(useQueue));
            Diff(diff, "autoplanificar temas", s is null ? null : YesNo(s.AutoPlanTopics), YesNo(autoPlan));
            Diff(diff, "historial", s is null ? null : YesNo(s.UseHistory), YesNo(useHistory));
            Diff(diff, "variables", s?.VariablesJson, vars);
            if (diff.Count == 0) return (null, "la programacion ya esta asi");

            var summary = (s is null ? $"Crear la programacion de \"{project.Name}\": " : $"Cambiar la programacion de \"{project.Name}\": ")
                + string.Join("; ", diff);

            if (apply)
            {
                var now = DateTime.UtcNow;
                if (s is null)
                {
                    s = new ProjectSchedule { Id = Guid.NewGuid(), ProjectId = project.Id, CreatedAt = now };
                    db.ProjectSchedules.Add(s);
                }
                s.CronExpression = cron;
                s.TimeZone = tz;
                s.IsEnabled = enabled;
                s.UserInput = userInput;
                s.UsePromptQueue = useQueue;
                s.AutoPlanTopics = autoPlan;
                s.UseHistory = useHistory;
                s.VariablesJson = vars;
                s.NextRunAt = enabled ? SchedulerBackgroundService.ComputeNextRun(cron, tz, now) : null;
                s.UpdatedAt = now;
            }
            return (summary, null);
        }

        private static async Task<(string?, string?)> ScheduleDeleteAsync(UserDbContext db, Project project, bool apply, CancellationToken ct)
        {
            var s = await db.ProjectSchedules.FirstOrDefaultAsync(x => x.ProjectId == project.Id, ct);
            if (s is null) return (null, "el pipeline no tiene programacion");
            if (apply) db.ProjectSchedules.Remove(s);
            return ($"Borrar la programacion de \"{project.Name}\" (cron \"{s.CronExpression}\", {s.TimeZone})", null);
        }

        private static async Task<(string?, string?)> PlannedAddAsync(UserDbContext db, Project project, Payload p, bool apply, CancellationToken ct)
        {
            var content = Clean(p.Str("content"));
            if (content is null) return (null, "la ejecucion planificada necesita un prompt (content)");
            var topic = PlannerSchema.NormalizeTopic(p.Str("topic"));
            var vars = ExecutionVariables.Serialize(p.Vars("variables"));

            if (apply)
            {
                var maxOrder = await db.PlannedPrompts.Where(x => x.ProjectId == project.Id)
                    .Select(x => (int?)x.OrderIndex).MaxAsync(ct) ?? -1;
                var now = DateTime.UtcNow;
                db.PlannedPrompts.Add(new PlannedPrompt
                {
                    Id = Guid.NewGuid(), ProjectId = project.Id, OrderIndex = maxOrder + 1,
                    Content = content, Topic = topic, VariablesJson = vars,
                    Status = PlannedPromptStatus.Pending, CreatedAt = now, UpdatedAt = now,
                });
            }
            return ($"Anadir a la cola de \"{project.Name}\""
                + (topic is null ? "" : $" el tema \"{topic}\"")
                + $": {Short(content, 400)}" + (vars is null ? "" : $" (variables {vars})"), null);
        }

        private static async Task<(string?, string?)> PlannedUpdateAsync(UserDbContext db, Project project, Payload p, bool apply, CancellationToken ct)
        {
            var (item, error) = await FindPendingAsync(db, project, p, ct);
            if (item is null) return (null, error);

            var content = p.Has("content") ? Clean(p.Str("content")) : item.Content;
            if (content is null) return (null, "el prompt no puede quedar vacio");
            var topic = p.Has("topic") ? PlannerSchema.NormalizeTopic(p.Str("topic")) : item.Topic;
            var vars = p.Has("variables") ? ExecutionVariables.Serialize(p.Vars("variables")) : item.VariablesJson;

            var diff = new List<string>();
            Diff(diff, "prompt", item.Content, content);
            Diff(diff, "tema", item.Topic, topic);
            Diff(diff, "variables", item.VariablesJson, vars);
            if (diff.Count == 0) return (null, "esa ejecucion planificada ya esta asi");

            if (apply)
            {
                item.Content = content;
                item.Topic = topic;
                item.VariablesJson = vars;
                item.UpdatedAt = DateTime.UtcNow;
            }
            return ($"Editar la ejecucion #{item.OrderIndex + 1} de la cola de \"{project.Name}\": {string.Join("; ", diff)}", null);
        }

        private static async Task<(string?, string?)> PlannedDeleteAsync(UserDbContext db, Project project, Payload p, bool apply, CancellationToken ct)
        {
            var (item, error) = await FindPendingAsync(db, project, p, ct);
            if (item is null) return (null, error);
            if (apply) db.PlannedPrompts.Remove(item);
            return ($"Quitar de la cola de \"{project.Name}\" la ejecucion #{item.OrderIndex + 1}"
                + (item.Topic is null ? "" : $" (\"{item.Topic}\")") + $": {Short(item.Content, 200)}", null);
        }

        private static async Task<(PlannedPrompt?, string?)> FindPendingAsync(UserDbContext db, Project project, Payload p, CancellationToken ct)
        {
            if (!Guid.TryParse(p.Str("planned_id"), out var id)) return (null, "falta planned_id o no es valido");
            var item = await db.PlannedPrompts.FirstOrDefaultAsync(x => x.Id == id && x.ProjectId == project.Id, ct);
            if (item is null) return (null, "esa ejecucion planificada no existe en ese pipeline");
            if (item.Status != PlannedPromptStatus.Pending) return (null, "esa ejecucion planificada ya se uso o se salto");
            return (item, null);
        }

        private static (string?, string?) SettingsUpdate(Project project, Payload p, bool apply)
        {
            var name = p.Has("name") ? Clean(p.Str("name")) : project.Name;
            if (name is null) return (null, "el nombre no puede quedar vacio");
            if (name.Length > 200) return (null, "el nombre pasa de 200 caracteres");
            var description = p.Has("description") ? Clean(p.Str("description")) : project.Description;
            if (description?.Length > 2000) return (null, "la descripcion pasa de 2000 caracteres");
            var context = p.Has("context") ? Clean(p.Str("context")) : project.Context;
            var pinned = p.Bool("is_pinned") ?? project.IsPinned;
            var test = p.Bool("is_test") ?? project.IsTestProject;
            var learning = p.Bool("learning_enabled") ?? project.LearningEnabled;

            var diff = new List<string>();
            Diff(diff, "nombre", project.Name, name);
            Diff(diff, "descripcion", project.Description, description);
            Diff(diff, "contexto", project.Context, context);
            Diff(diff, "fijado", YesNo(project.IsPinned), YesNo(pinned));
            Diff(diff, "de prueba", YesNo(project.IsTestProject), YesNo(test));
            Diff(diff, "aprendizaje", YesNo(project.LearningEnabled), YesNo(learning));
            if (diff.Count == 0) return (null, "los ajustes ya estan asi");

            if (apply)
            {
                project.Name = name;
                project.Description = description;
                project.Context = context;
                project.IsPinned = pinned;
                project.IsTestProject = test;
                project.LearningEnabled = learning;
                project.UpdatedAt = DateTime.UtcNow;
            }
            return ($"Cambiar los ajustes de \"{project.Name}\": {string.Join("; ", diff)}", null);
        }

        // ─────────────────────────── helpers ───────────────────────────

        /// <summary>Acceso tolerante a los campos que escribe el modelo.</summary>
        private readonly struct Payload(JsonElement root)
        {
            public bool Has(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out _);

            public string? Str(string name) =>
                root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v)
                    ? v.ValueKind switch
                    {
                        JsonValueKind.String => v.GetString(),
                        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.ToString(),
                        _ => null,
                    }
                    : null;

            public bool? Bool(string name)
            {
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var v)) return null;
                return v.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String when bool.TryParse(v.GetString(), out var b) => b,
                    _ => null,
                };
            }

            public Dictionary<string, string> Vars(string name)
            {
                var map = ExecutionVariables.NewMap();
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object)
                    foreach (var prop in v.EnumerateObject())
                        if (prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                            map[prop.Name] = prop.Value.ToString();
                return map;
            }
        }

        private static void Diff(List<string> diff, string label, string? before, string? after)
        {
            if (string.Equals(before ?? "", after ?? "", StringComparison.Ordinal)) return;
            diff.Add(before is null ? $"{label}: {Short(after, 300) ?? "(vacio)"}"
                : $"{label}: {Short(before, 150) ?? "(vacio)"} -> {Short(after, 300) ?? "(vacio)"}");
        }

        private static string YesNo(bool b) => b ? "si" : "no";
        private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        private static string? Short(string? s, int max) =>
            string.IsNullOrWhiteSpace(s) ? null : s.Length <= max ? s : s[..max] + "...";
    }
}
