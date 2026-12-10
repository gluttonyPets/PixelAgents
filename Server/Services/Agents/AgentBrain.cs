using System.Text;
using System.Text.Json;
using Server.Models;

namespace Server.Services.Agents
{
    /// <summary>Una skill tal como la ve el agente al decidir.</summary>
    public sealed record SkillView(
        Guid ProjectId, string Name, string? Description,
        IReadOnlyList<string> Variables, int? MaxRunsPerDay, int UsedToday, string? State = null)
    {
        public int? Remaining => MaxRunsPerDay is null ? null : Math.Max(0, MaxRunsPerDay.Value - UsedToday);
    }

    /// <summary>Uso de skill que el agente decide hacer.</summary>
    public sealed record AgentAction(Guid ProjectId, string Prompt, Dictionary<string, string> Variables, string? Reason);

    /// <summary>Lo que devuelve el modelo del agente en cada turno.</summary>
    public sealed record AgentDecision(string Reply, IReadOnlyList<AgentAction> Actions, string? TasksUpdate,
        IReadOnlyList<ProposedChange> Changes);

    /// <summary>
    /// Parte pura del agente: construye el prompt (indicaciones + skills + cupo) e
    /// interpreta la respuesta JSON del modelo. Sin BD ni red, para poder testearla.
    /// </summary>
    public static class AgentBrain
    {
        public const string TriggerWake = "wake";
        public const string TriggerMessage = "message";

        public static string BuildSystemPrompt(Agent agent, IReadOnlyList<SkillView> skills, DateTime localNow)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Eres \"{agent.Name}\", un agente autonomo de PixelAgents. Hablas con tu responsable por Telegram.");
            sb.AppendLine($"Fecha y hora local: {localNow:yyyy-MM-dd HH:mm} ({agent.TimeZone}).");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(agent.Role)) sb.AppendLine($"[Actua como]\n{agent.Role!.Trim()}\n");
            if (!string.IsNullOrWhiteSpace(agent.Tasks)) sb.AppendLine($"[Tus tareas]\n{agent.Tasks!.Trim()}\n");
            if (!string.IsNullOrWhiteSpace(agent.Responsibilities)) sb.AppendLine($"[De que te responsabilizas]\n{agent.Responsibilities!.Trim()}\n");
            if (!string.IsNullOrWhiteSpace(agent.ExtraInstructions)) sb.AppendLine($"[Indicaciones adicionales]\n{agent.ExtraInstructions!.Trim()}\n");

            sb.AppendLine("[Tus skills]");
            if (skills.Count == 0)
                sb.AppendLine("No tienes skills asignadas: solo puedes conversar.");
            foreach (var s in skills)
            {
                var quota = s.MaxRunsPerDay is null
                    ? $"sin limite diario (usada {s.UsedToday} hoy)"
                    : $"te quedan {s.Remaining} de {s.MaxRunsPerDay} usos hoy";
                sb.AppendLine($"- id: {s.ProjectId}");
                sb.AppendLine($"  nombre: {s.Name}");
                sb.AppendLine($"  cupo: {quota}");
                if (s.Variables.Count > 0) sb.AppendLine($"  variables: {string.Join(", ", s.Variables)}");
                sb.AppendLine($"  descripcion: {(string.IsNullOrWhiteSpace(s.Description) ? "(sin descripcion)" : s.Description!.Trim().Replace("\n", "\n  "))}");
                if (!string.IsNullOrWhiteSpace(s.State))
                    sb.AppendLine($"  {s.State!.Replace("\n", "\n  ")}");
            }
            sb.AppendLine();
            sb.AppendLine(@"[Como trabajas]
- Usar una skill o no es decision tuya: usala solo si ayuda a tus tareas. Nunca superes su cupo.
- Una skill se lanza con un prompt: escribelo completo y concreto, es lo unico que recibira.
- Si no hay nada util que hacer, no hagas nada y dilo en una frase.
- Si tu responsable te pide cambiar tus tareas, devuelve en tasks_update el texto completo de las nuevas tareas.
");
            if (skills.Count > 0)
                sb.AppendLine(AgentChanges.PromptInstructions).AppendLine();
            sb.AppendLine(@"Responde SOLO con un objeto JSON, sin texto alrededor:
{""reply"": ""mensaje para tu responsable"", ""actions"": [{""skill_id"": ""id"", ""prompt"": ""..."", ""variables"": {""clave"": ""valor""}, ""reason"": ""por que""}], ""changes"": [{""type"": ""planned_add"", ""project_id"": ""id"", ""content"": ""..."", ""reason"": ""por que""}], ""tasks_update"": null}");
            return sb.ToString();
        }

        /// <summary>Entrada del turno: conversacion reciente + lo que lo dispara.</summary>
        public static string BuildInput(IEnumerable<AgentMessage> history, string trigger, string? userText,
            IEnumerable<string> recentRuns)
        {
            var sb = new StringBuilder();
            var runs = recentRuns.ToList();
            if (runs.Count > 0)
            {
                sb.AppendLine("[Usos recientes de tus skills]");
                foreach (var r in runs) sb.AppendLine($"- {r}");
                sb.AppendLine();
            }

            var msgs = history.ToList();
            if (msgs.Count > 0)
            {
                sb.AppendLine("[Conversacion reciente]");
                foreach (var m in msgs)
                {
                    var who = m.Role switch { "user" => "Responsable", "agent" => "Tu", _ => "Sistema" };
                    sb.AppendLine($"{who} ({m.CreatedAt:yyyy-MM-dd HH:mm} UTC): {m.Content}");
                }
                sb.AppendLine();
            }

            if (trigger == TriggerWake)
                sb.AppendLine("[Ahora] Te acabas de despertar segun tu horario. Revisa tus tareas y decide que hacer.");
            else
                sb.AppendLine($"[Ahora] Tu responsable te escribe:\n{userText}");
            return sb.ToString();
        }

        /// <summary>
        /// Interpreta la respuesta del modelo. Si no es JSON valido, todo el texto se toma
        /// como respuesta y no se ejecuta nada: mejor no actuar que actuar mal.
        /// </summary>
        public static AgentDecision ParseDecision(string? raw)
        {
            var json = AgentAi.ExtractJsonObject(raw);
            if (json is null)
                return new AgentDecision(raw?.Trim() ?? "", [], null, []);

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var reply = root.TryGetProperty("reply", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";

                string? tasksUpdate = null;
                if (root.TryGetProperty("tasks_update", out var t) && t.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(t.GetString()))
                    tasksUpdate = t.GetString()!.Trim();

                var actions = new List<AgentAction>();
                if (root.TryGetProperty("actions", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in arr.EnumerateArray())
                    {
                        if (a.ValueKind != JsonValueKind.Object) continue;
                        if (!a.TryGetProperty("skill_id", out var idEl) || idEl.ValueKind != JsonValueKind.String
                            || !Guid.TryParse(idEl.GetString(), out var id))
                            continue;
                        var prompt = a.TryGetProperty("prompt", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
                        var reason = a.TryGetProperty("reason", out var re) && re.ValueKind == JsonValueKind.String ? re.GetString() : null;
                        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (a.TryGetProperty("variables", out var v) && v.ValueKind == JsonValueKind.Object)
                            foreach (var prop in v.EnumerateObject())
                                if (prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                                    vars[prop.Name] = prop.Value.ToString();
                        actions.Add(new AgentAction(id, prompt.Trim(), vars, reason));
                    }
                }

                var changes = new List<ProposedChange>();
                if (root.TryGetProperty("changes", out var carr) && carr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in carr.EnumerateArray())
                    {
                        if (c.ValueKind != JsonValueKind.Object) continue;
                        var type = c.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(type)) continue;
                        if (!c.TryGetProperty("project_id", out var pEl) || pEl.ValueKind != JsonValueKind.String
                            || !Guid.TryParse(pEl.GetString(), out var pid))
                            continue;
                        var reason = c.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
                        changes.Add(new ProposedChange(type!.Trim().ToLowerInvariant(), pid, c.GetRawText(), reason));
                    }
                }

                return new AgentDecision(reply.Trim(), actions, tasksUpdate, changes);
            }
            catch (JsonException)
            {
                return new AgentDecision(raw?.Trim() ?? "", [], null, []);
            }
        }

        /// <summary>Inicio del dia local del agente, en UTC. El cupo diario se cuenta desde aqui.</summary>
        public static DateTime LocalDayStartUtc(DateTime utcNow, string timeZone)
        {
            var tz = FindTimeZone(timeZone);
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), tz);
            var startLocal = DateTime.SpecifyKind(local.Date, DateTimeKind.Unspecified);
            // Medianoche puede no existir (cambio de hora): se avanza hasta una hora valida.
            while (tz.IsInvalidTime(startLocal)) startLocal = startLocal.AddMinutes(30);
            return TimeZoneInfo.ConvertTimeToUtc(startLocal, tz);
        }

        public static DateTime ToLocal(DateTime utcNow, string timeZone) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), FindTimeZone(timeZone));

        public static TimeZoneInfo FindTimeZone(string? timeZone)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(timeZone) ? "UTC" : timeZone); }
            catch { return TimeZoneInfo.Utc; }
        }

        /// <summary>
        /// Valida una accion contra las skills asignadas y su cupo. Devuelve el motivo del
        /// rechazo o null si se puede lanzar.
        /// </summary>
        public static string? Validate(AgentAction action, IReadOnlyDictionary<Guid, SkillView> skills)
        {
            if (!skills.TryGetValue(action.ProjectId, out var skill))
                return "esa skill no esta asignada al agente";
            if (string.IsNullOrWhiteSpace(action.Prompt))
                return "el prompt esta vacio";
            if (skill.Remaining is 0)
                return $"sin cupo hoy ({skill.MaxRunsPerDay}/dia)";
            return null;
        }
    }
}
