using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Ai;
using Server.Services.Telegram;

namespace Server.Services.Agents
{
    /// <summary>
    /// Ejecuta los turnos de un agente: al despertarse o al recibir un mensaje monta el
    /// prompt (indicaciones, skills con su cupo, conversacion reciente), pide la decision
    /// al modelo y la aplica: responde por Telegram y lanza (o propone) las skills.
    /// Singleton: cada operacion abre su propio scope y DbContext.
    /// </summary>
    public class AgentRuntime
    {
        private const int HistoryMessages = 20;
        private const int RecentRuns = 10;
        private const int MaxReplyTokens = 4000;

        // Resultados completos que ve el agente: los ultimos usos terminados, sin repetir
        // skill, acotados para que un pipeline con salidas enormes no dispare el coste del turno.
        private const int ResultRuns = 2;
        private const int ResultDays = 7;
        private const int ResultRunChars = 14000;
        private const int ResultStepChars = 9000;

        /// <summary>Prefijo del callback_data de los botones de aprobacion de los agentes.</summary>
        public const string CallbackApprove = "ag:ok:";
        public const string CallbackReject = "ag:no:";
        /// <summary>Prefijo de los botones de confirmacion de cambios (programacion, cola, ajustes).</summary>
        public const string CallbackChangeApprove = "ag:cy:";
        public const string CallbackChangeReject = "ag:cn:";

        private readonly IServiceScopeFactory _scopes;
        private readonly ExecutionCancellationService _cancellation;
        private readonly IConfiguration _config;
        private readonly ILogger<AgentRuntime> _log;

        // Un turno a la vez por agente: un despertar y un mensaje simultaneos no deben
        // decidir sobre el mismo cupo a la vez.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

        public AgentRuntime(IServiceScopeFactory scopes, ExecutionCancellationService cancellation,
            IConfiguration config, ILogger<AgentRuntime> log)
        {
            _scopes = scopes;
            _cancellation = cancellation;
            _config = config;
            _log = log;
        }

        // ─────────────────────────── entradas ───────────────────────────

        /// <summary>Mensaje del responsable (Telegram o el chat de la web). Devuelve la respuesta.</summary>
        public Task<string> HandleUserMessageAsync(string tenantDbName, Guid agentId, string text, CancellationToken ct = default) =>
            RunTurnAsync(tenantDbName, agentId, AgentBrain.TriggerMessage, text, ct);

        /// <summary>Despertar programado (o manual desde la web). Devuelve la respuesta.</summary>
        public Task<string> WakeAsync(string tenantDbName, Guid agentId, CancellationToken ct = default) =>
            RunTurnAsync(tenantDbName, agentId, AgentBrain.TriggerWake, null, ct);

        /// <summary>Cuenta los resultados de las skills que han terminado y aun no se han
        /// contado. Sin nada pendiente no hace nada.</summary>
        public Task<string> ReportResultsAsync(string tenantDbName, Guid agentId, CancellationToken ct = default) =>
            RunTurnAsync(tenantDbName, agentId, AgentBrain.TriggerResult, null, ct);

        /// <summary>Agentes con alguna skill terminada sin contar (p. ej. tras aprobar una pausa).</summary>
        public static async Task<List<Guid>> AgentsWithResultsAsync(UserDbContext db, CancellationToken ct = default)
        {
            var waiting = await db.AgentSkillRuns.Where(r => r.ReportPending).Select(r => r.AgentId).Distinct().ToListAsync(ct);
            foreach (var agentId in waiting) await SyncRunningRunsAsync(db, agentId, ct);
            return await db.AgentSkillRuns.Where(r => r.ReportPending && r.Status != AgentRunStatus.Running)
                .Select(r => r.AgentId).Distinct().ToListAsync(ct);
        }

        /// <summary>Respuesta a una propuesta pendiente (boton de Telegram o la web).</summary>
        public async Task<string> ResolveApprovalAsync(string tenantDbName, Guid runId, bool approved, CancellationToken ct = default)
        {
            using var scope = _scopes.CreateScope();
            var factory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
            await using var db = factory.Create(tenantDbName);

            var run = await db.AgentSkillRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
            if (run is null) return "Esa propuesta ya no existe.";
            if (run.Status != AgentRunStatus.PendingApproval)
                return "Esa propuesta ya estaba resuelta.";

            var agent = await db.Agents.Include(a => a.MessagingConnection).FirstOrDefaultAsync(a => a.Id == run.AgentId, ct);
            var projectName = await db.Projects.Where(p => p.Id == run.ProjectId).Select(p => p.Name).FirstOrDefaultAsync(ct) ?? "skill";

            if (!approved)
            {
                run.Status = AgentRunStatus.Rejected;
                run.FinishedAt = DateTime.UtcNow;
                AddMessage(db, run.AgentId, "system", $"Propuesta rechazada: {projectName}.");
                await db.SaveChangesAsync(ct);
                return $"Rechazado: {projectName}.";
            }

            // El cupo se reservo al proponer; aun asi el pipeline puede haberse borrado.
            var stillAssigned = await db.AgentSkills.AnyAsync(s => s.AgentId == run.AgentId && s.ProjectId == run.ProjectId
                && s.Project.DeletedAt == null, ct);
            if (!stillAssigned || agent is null)
            {
                run.Status = AgentRunStatus.Blocked;
                run.Error = "La skill ya no esta asignada al agente.";
                run.FinishedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return "No se puede lanzar: la skill ya no esta asignada al agente.";
            }

            run.Status = AgentRunStatus.Running;
            await db.SaveChangesAsync(ct);
            StartRunsInBackground(tenantDbName, agent.Id, [run.Id]);
            return $"Aprobado: lanzando {projectName}.";
        }

        /// <summary>Confirmacion de un cambio propuesto (boton de Telegram o la web).</summary>
        public async Task<string> ResolveChangeAsync(string tenantDbName, Guid changeId, bool approved, CancellationToken ct = default)
        {
            using var scope = _scopes.CreateScope();
            await using var db = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>().Create(tenantDbName);

            var change = await db.AgentChanges.FirstOrDefaultAsync(c => c.Id == changeId, ct);
            if (change is null) return "Ese cambio ya no existe.";
            if (change.Status != AgentChangeStatus.Pending) return "Ese cambio ya estaba resuelto.";

            change.ResolvedAt = DateTime.UtcNow;
            if (!approved)
            {
                change.Status = AgentChangeStatus.Rejected;
                AddMessage(db, change.AgentId, "system", $"Cambio rechazado: {change.Summary}");
                await db.SaveChangesAsync(ct);
                return $"Rechazado: {change.Summary}";
            }

            // Se revalida contra el estado de ahora: la cola o la programacion pueden haber
            // cambiado desde que se propuso, y la skill puede haberse quitado.
            var stillAssigned = await db.AgentSkills.AnyAsync(s => s.AgentId == change.AgentId && s.ProjectId == change.ProjectId, ct);
            var error = stillAssigned ? await AgentChanges.ApplyAsync(db, change, ct) : "ese pipeline ya no es una skill del agente";
            if (error is not null)
            {
                // ApplyAsync no guarda si falla; se descarta lo que pudiera quedar a medias.
                db.ChangeTracker.Clear();
                var fresh = await db.AgentChanges.FirstAsync(c => c.Id == changeId, ct);
                fresh.Status = AgentChangeStatus.Failed;
                fresh.Error = error;
                fresh.ResolvedAt = DateTime.UtcNow;
                AddMessage(db, change.AgentId, "system", $"No se pudo aplicar: {change.Summary} ({error})");
                await db.SaveChangesAsync(ct);
                return $"No se pudo aplicar: {error}.";
            }

            change.Status = AgentChangeStatus.Applied;
            AddMessage(db, change.AgentId, "system", $"Cambio aplicado: {change.Summary}");
            await db.SaveChangesAsync(ct);
            return $"Hecho: {change.Summary}";
        }

        // ─────────────────────────── turno ───────────────────────────

        private async Task<string> RunTurnAsync(string tenantDbName, Guid agentId, string trigger, string? userText, CancellationToken ct)
        {
            var gate = _locks.GetOrAdd(agentId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                using var scope = _scopes.CreateScope();
                var sp = scope.ServiceProvider;
                await using var db = sp.GetRequiredService<ITenantDbContextFactory>().Create(tenantDbName);
                var registry = sp.GetRequiredService<IAiProviderRegistry>();
                var descriptions = sp.GetRequiredService<SkillDescriptionService>();
                var telegram = sp.GetRequiredService<TelegramService>();

                var agent = await db.Agents.Include(a => a.MessagingConnection).FirstOrDefaultAsync(a => a.Id == agentId, ct);
                if (agent is null) return "Agente no encontrado.";

                await SyncRunningRunsAsync(db, agentId, ct);
                var delivered = await DeliverResultsAsync(db, telegram, agent, ct);
                if (trigger == AgentBrain.TriggerResult && (!delivered || !agent.IsEnabled)) return "";

                var now = DateTime.UtcNow;
                var skills = await LoadSkillViewsAsync(db, descriptions, tenantDbName, agent, now, ct);

                var history = await db.AgentMessages.Where(m => m.AgentId == agentId)
                    .OrderByDescending(m => m.CreatedAt).Take(HistoryMessages).ToListAsync(ct);
                history.Reverse();
                var recentRuns = await RecentRunLinesAsync(db, agentId, ct);

                if (trigger == AgentBrain.TriggerMessage)
                    AddMessage(db, agentId, "user", userText ?? "");
                else if (trigger == AgentBrain.TriggerWake)
                    agent.LastWakeAt = now;

                var model = await AgentAi.ResolveModelAsync(db, agent.ModelProvider, agent.ModelName,
                    AgentSettingKeys.DefaultAgentProvider, AgentSettingKeys.DefaultAgentModel, ct);
                if (model is null)
                {
                    const string noModel = "No tengo modelo configurado: elige uno en el agente o en Configuracion > Agentes (o anade una API key de OpenAI, Anthropic o Google).";
                    AddMessage(db, agentId, "agent", noModel);
                    await db.SaveChangesAsync(ct);
                    await SendAsync(telegram, agent, noModel);
                    return noModel;
                }

                var system = AgentBrain.BuildSystemPrompt(agent, skills, AgentBrain.ToLocal(now, agent.TimeZone));
                var input = AgentBrain.BuildInput(history, trigger, userText, recentRuns,
                    await ResultsTextAsync(db, agentId, now, ct));
                var (text, error) = await AgentAi.CompleteAsync(db, registry, model.Value.Provider, model.Value.Model,
                    system, input, MaxReplyTokens, ct);

                if (text is null)
                {
                    var failMsg = $"No he podido pensar ahora mismo: {error}";
                    AddMessage(db, agentId, "system", failMsg);
                    await db.SaveChangesAsync(ct);
                    await SendAsync(telegram, agent, failMsg);
                    return failMsg;
                }

                var decision = AgentBrain.ParseDecision(text);
                if (AgentBrain.IsEmptyPromise(decision) || AgentBrain.IsUnfinished(decision))
                {
                    _log.LogWarning("[Agent] Respuesta sin contenido de {Agent}, se repite: {Raw}", agent.Name, Short(text, 2000));
                    var (retry, _) = await AgentAi.CompleteAsync(db, registry, model.Value.Provider, model.Value.Model,
                        system, AgentBrain.BuildCorrection(input, decision), MaxReplyTokens, ct);
                    if (retry is not null) decision = AgentBrain.ParseDecision(retry);
                    if (AgentBrain.IsUnfinished(decision))
                        decision = decision with { Reply = decision.Reply + "\n\n(Aviso: mi respuesta ha salido incompleta. Pidemela otra vez.)" };
                    else if (AgentBrain.IsEmptyPromise(decision))
                        decision = decision with { Reply = decision.Reply + "\n\n(Aviso: no he lanzado ninguna skill, asi que no hay nada en marcha por este mensaje.)" };
                }

                var lines = new List<string>();
                if (!string.IsNullOrWhiteSpace(decision.Reply)) lines.Add(decision.Reply);

                // Solo el responsable puede cambiar las tareas, nunca un despertar.
                if (decision.TasksUpdate is not null && trigger == AgentBrain.TriggerMessage)
                {
                    agent.Tasks = decision.TasksUpdate;
                    agent.UpdatedAt = now;
                    lines.Add("(He actualizado mis tareas.)");
                }

                var byId = skills.ToDictionary(s => s.ProjectId);

                // Igual que las tareas: solo se recuerda lo que dice el responsable. Va antes
                // que las acciones para que la skill pueda lanzarse en este mismo turno.
                if (trigger == AgentBrain.TriggerMessage)
                    foreach (var save in decision.SaveVariables)
                        if (byId.TryGetValue(save.ProjectId, out var target)
                            && await SaveVariablesAsync(db, agentId, target, save.Variables, ct) is { } saved)
                        {
                            byId[save.ProjectId] = target with { SavedVariables = saved.All };
                            lines.Add($"(Guardado para {target.Name}: {string.Join(", ", saved.Changed)}.)");
                        }

                var toStart = new List<Guid>();
                var proposals = new List<(AgentSkillRun Run, string Name)>();
                foreach (var action in decision.Actions)
                {
                    var rejection = AgentBrain.Validate(action, byId);
                    var name = byId.TryGetValue(action.ProjectId, out var sv) ? sv.Name : action.ProjectId.ToString();
                    // Lo que el agente indique para este uso manda sobre lo guardado.
                    var variables = ExecutionVariables.Merge(sv?.SavedVariables, action.Variables);
                    // Contar un resultado no encadena skills: se podrian llamar sin fin.
                    if (trigger == AgentBrain.TriggerResult)
                    {
                        if (rejection is null) lines.Add($"Siguiente paso que propongo: {name}: {Short(action.Prompt, 200)}. Dimelo y lo lanzo.");
                        continue;
                    }
                    var run = new AgentSkillRun
                    {
                        Id = Guid.NewGuid(),
                        AgentId = agentId,
                        ProjectId = action.ProjectId,
                        Prompt = action.Prompt,
                        VariablesJson = ExecutionVariables.Serialize(variables),
                        Reason = action.Reason,
                        CreatedAt = now,
                    };

                    if (rejection is not null)
                    {
                        // Una skill no asignada no se registra: no es un pipeline del agente.
                        if (sv is null) { lines.Add($"(No puedo usar {name}: {rejection}.)"); continue; }
                        run.Status = AgentRunStatus.Blocked;
                        run.Error = rejection;
                        run.FinishedAt = now;
                        db.AgentSkillRuns.Add(run);
                        lines.Add($"(No puedo usar {name}: {rejection}.)");
                        continue;
                    }

                    if (AgentBrain.AskForMissing(sv!, variables) is { } question)
                    {
                        run.Status = AgentRunStatus.Blocked;
                        run.Error = question;
                        run.FinishedAt = now;
                        db.AgentSkillRuns.Add(run);
                        lines.Add(question);
                        continue;
                    }

                    byId[action.ProjectId] = sv! with { UsedToday = sv.UsedToday + 1 };
                    if (agent.RequireApproval)
                    {
                        run.Status = AgentRunStatus.PendingApproval;
                        proposals.Add((run, name));
                    }
                    else
                    {
                        run.Status = AgentRunStatus.Running;
                        toStart.Add(run.Id);
                        lines.Add($"Lanzo {name}: {Short(action.Prompt, 200)}");
                    }
                    db.AgentSkillRuns.Add(run);
                }

                // Cambios en programacion, cola o ajustes: siempre esperan confirmacion.
                var skillIds = skills.Select(s => s.ProjectId).ToHashSet();
                var changeProposals = new List<AgentChange>();
                foreach (var proposed in decision.Changes)
                {
                    var rejection = AgentChanges.ValidateBasic(proposed, skillIds, trigger == AgentBrain.TriggerMessage);
                    string? summary = null;
                    if (rejection is null)
                        (summary, rejection) = await AgentChanges.DescribeAsync(db, proposed.Type, proposed.ProjectId, proposed.PayloadJson, ct);
                    if (rejection is not null)
                    {
                        lines.Add($"(No puedo proponer ese cambio: {rejection}.)");
                        continue;
                    }
                    var change = new AgentChange
                    {
                        Id = Guid.NewGuid(), AgentId = agentId, ProjectId = proposed.ProjectId, Type = proposed.Type,
                        PayloadJson = proposed.PayloadJson, Summary = summary!, Reason = proposed.Reason,
                        Status = AgentChangeStatus.Pending, CreatedAt = now,
                    };
                    db.AgentChanges.Add(change);
                    changeProposals.Add(change);
                }

                if ((agent.RequireApproval && proposals.Count > 0 || changeProposals.Count > 0) && agent.MessagingConnection is null)
                    lines.Add("(Tengo propuestas pendientes de confirmar en la pagina del agente.)");

                var reply = lines.Count > 0 ? string.Join("\n\n", lines) : "Nada que hacer por ahora.";
                AddMessage(db, agentId, "agent", reply);
                agent.UpdatedAt = now;
                await db.SaveChangesAsync(ct);

                await SendAsync(telegram, agent, reply);
                foreach (var (run, name) in proposals)
                {
                    var text2 = $"Propongo usar \"{name}\".\n\nPrompt: {Short(run.Prompt ?? "", 1500)}"
                        + (string.IsNullOrWhiteSpace(run.Reason) ? "" : $"\n\nMotivo: {run.Reason}");
                    await SendWithButtonsAsync(telegram, agent, text2,
                    [
                        ("Aprobar", CallbackApprove + run.Id.ToString("N")),
                        ("Rechazar", CallbackReject + run.Id.ToString("N")),
                    ]);
                }

                foreach (var change in changeProposals)
                {
                    var text3 = $"Propongo un cambio:\n\n{change.Summary}"
                        + (string.IsNullOrWhiteSpace(change.Reason) ? "" : $"\n\nMotivo: {change.Reason}");
                    await SendWithButtonsAsync(telegram, agent, text3,
                    [
                        ("Confirmar", CallbackChangeApprove + change.Id.ToString("N")),
                        ("Rechazar", CallbackChangeReject + change.Id.ToString("N")),
                    ]);
                }

                StartRunsInBackground(tenantDbName, agentId, toStart);
                return reply;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Guarda en la skill los valores de las variables que el pipeline declara. Devuelve
        /// todos los guardados y los que cambian, o null si no habia nada que guardar.
        /// </summary>
        private static async Task<(Dictionary<string, string> All, List<string> Changed)?> SaveVariablesAsync(
            UserDbContext db, Guid agentId, SkillView skill, IReadOnlyDictionary<string, string> values, CancellationToken ct)
        {
            var row = await db.AgentSkills.FirstOrDefaultAsync(s => s.AgentId == agentId && s.ProjectId == skill.ProjectId, ct);
            if (row is null) return null;

            var all = ExecutionVariables.Parse(row.VariablesJson);
            var changed = new List<string>();
            foreach (var key in skill.Variables)
            {
                if (!values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)) continue;
                value = value.Trim();
                if (all.TryGetValue(key, out var current) && current == value) continue;
                all[key] = value;
                changed.Add($"{key} = {value}");
            }
            if (changed.Count == 0) return null;

            row.VariablesJson = ExecutionVariables.Serialize(all);
            return (all, changed);
        }

        /// <summary>Skills del agente con su descripcion y lo usado hoy. Genera al vuelo las
        /// descripciones que falten y en segundo plano las desactualizadas.</summary>
        private static async Task<List<SkillView>> LoadSkillViewsAsync(UserDbContext db, SkillDescriptionService descriptions,
            string tenantDbName, Agent agent, DateTime now, CancellationToken ct)
        {
            var assigned = await db.AgentSkills
                .Where(s => s.AgentId == agent.Id && s.Project.DeletedAt == null)
                .Select(s => new { s.ProjectId, s.MaxRunsPerDay, s.VariablesJson })
                .ToListAsync(ct);
            var ids = assigned.Select(a => a.ProjectId).ToList();

            var stale = new List<Guid>();
            foreach (var id in ids)
            {
                var hasDescription = await db.Projects.AnyAsync(p => p.Id == id && p.SkillDescription != null, ct);
                if (!hasDescription)
                    await descriptions.GenerateAsync(db, id, force: false, ct);
                else if (await SkillDescriptionService.IsStaleAsync(db, id, ct))
                    stale.Add(id);
            }
            descriptions.GenerateInBackground(tenantDbName, stale);

            var projects = await db.Projects.Where(p => ids.Contains(p.Id))
                .Select(p => new { p.Id, p.Name, p.SkillDescription }).ToListAsync(ct);
            var variables = await db.ProjectVariables.Where(v => ids.Contains(v.ProjectId))
                .OrderBy(v => v.SortOrder).Select(v => new { v.ProjectId, v.Key, v.Description }).ToListAsync(ct);

            var dayStart = AgentBrain.LocalDayStartUtc(now, agent.TimeZone);
            var used = await db.AgentSkillRuns
                .Where(r => r.AgentId == agent.Id && r.CreatedAt >= dayStart && AgentRunStatus.CountsTowardsQuota.Contains(r.Status))
                .GroupBy(r => r.ProjectId)
                .Select(g => new { ProjectId = g.Key, Count = g.Count() })
                .ToListAsync(ct);

            // El agente ve la programacion, la cola y los ajustes de cada skill para poder
            // tenerlos en cuenta y proponer cambios.
            var states = await AgentChanges.BuildStatesAsync(db, ids, ct);

            return assigned
                .Select(a =>
                {
                    var p = projects.First(x => x.Id == a.ProjectId);
                    var own = variables.Where(v => v.ProjectId == a.ProjectId).ToList();
                    var varDescriptions = ExecutionVariables.NewMap();
                    foreach (var v in own) varDescriptions[v.Key] = v.Description ?? "";
                    return new SkillView(a.ProjectId, p.Name, p.SkillDescription,
                        own.Select(v => v.Key).ToList(),
                        a.MaxRunsPerDay, used.FirstOrDefault(u => u.ProjectId == a.ProjectId)?.Count ?? 0,
                        states.GetValueOrDefault(a.ProjectId),
                        ExecutionVariables.Parse(a.VariablesJson), varDescriptions);
                })
                .OrderBy(s => s.Name)
                .ToList();
        }

        private static async Task<List<string>> RecentRunLinesAsync(UserDbContext db, Guid agentId, CancellationToken ct)
        {
            var runs = await db.AgentSkillRuns.Where(r => r.AgentId == agentId)
                .OrderByDescending(r => r.CreatedAt).Take(RecentRuns)
                .Join(db.Projects, r => r.ProjectId, p => p.Id, (r, p) => new { r.CreatedAt, r.Status, r.Prompt, p.Name, r.Error, r.ExecutionId })
                .ToListAsync(ct);
            return runs.Select(r => $"{r.CreatedAt:yyyy-MM-dd HH:mm} UTC - {r.Name} - "
                + (r.Status == AgentRunStatus.Running && r.ExecutionId != null ? "en pausa, esperando que una persona la apruebe" : r.Status)
                + (string.IsNullOrWhiteSpace(r.Prompt) ? "" : $" - prompt: {Short(r.Prompt!, 120)}")
                + (string.IsNullOrWhiteSpace(r.Error) ? "" : $" - error: {Short(r.Error!, 120)}")).ToList();
        }

        /// <summary>Anota en la conversacion (y en Telegram) las skills terminadas que aun no
        /// se habian contado. Devuelve si habia alguna.</summary>
        private async Task<bool> DeliverResultsAsync(UserDbContext db, TelegramService telegram, Agent agent, CancellationToken ct)
        {
            var runs = await db.AgentSkillRuns
                .Where(r => r.AgentId == agent.Id && r.ReportPending && r.Status != AgentRunStatus.Running)
                .OrderBy(r => r.FinishedAt).ToListAsync(ct);
            if (runs.Count == 0) return false;

            var messages = new List<string>();
            foreach (var run in runs)
            {
                var name = await db.Projects.Where(p => p.Id == run.ProjectId).Select(p => p.Name).FirstOrDefaultAsync(ct) ?? "(pipeline borrado)";
                if (run.Status == AgentRunStatus.Failed && string.IsNullOrWhiteSpace(run.Error))
                    run.Error = await db.StepExecutions
                        .Where(s => s.ExecutionId == run.ExecutionId && s.ErrorMessage != null && s.ErrorMessage != "")
                        .OrderByDescending(s => s.CreatedAt).Select(s => s.ErrorMessage).FirstOrDefaultAsync(ct);
                var summary = await db.ProjectExecutions.Where(e => e.Id == run.ExecutionId)
                    .Select(e => e.ExecutionSummary).FirstOrDefaultAsync(ct);

                var message = run.Status == AgentRunStatus.Completed ? $"Terminado: {name}." : $"Ha fallado: {name}.";
                if (!string.IsNullOrWhiteSpace(run.Error)) message += $" {Short(run.Error!, 500)}";
                if (!string.IsNullOrWhiteSpace(summary)) message += $"\n\n{Short(summary!, 2500)}";
                if (ProjectLink(run.ProjectId) is { } link) message += $"\n\n{link}";

                AddMessage(db, agent.Id, "system", message);
                messages.Add(message);
                run.ReportPending = false;
            }
            await db.SaveChangesAsync(ct);
            foreach (var message in messages) await SendAsync(telegram, agent, message);
            return true;
        }

        /// <summary>Lo que produjeron los ultimos usos terminados, paso a paso, para que el
        /// agente trabaje con el contenido y no solo con el resumen.</summary>
        private static async Task<string> ResultsTextAsync(UserDbContext db, Guid agentId, DateTime now, CancellationToken ct)
        {
            var since = now.AddDays(-ResultDays);
            var finished = await db.AgentSkillRuns
                .Where(r => r.AgentId == agentId && r.ExecutionId != null && r.FinishedAt >= since
                    && (r.Status == AgentRunStatus.Completed || r.Status == AgentRunStatus.Failed))
                .OrderByDescending(r => r.FinishedAt).Take(RecentRuns)
                .Join(db.Projects, r => r.ProjectId, p => p.Id, (r, p) => new { r.ProjectId, r.ExecutionId, r.Status, r.FinishedAt, r.Error, p.Name })
                .ToListAsync(ct);
            // Un fallo no tapa el ultimo resultado bueno de la misma skill.
            var runs = finished.OrderByDescending(r => r.FinishedAt).DistinctBy(r => (r.ProjectId, r.Status)).Take(ResultRuns);

            var sb = new System.Text.StringBuilder();
            foreach (var run in runs)
            {
                sb.AppendLine($"## {run.Name} - {run.Status} ({run.FinishedAt:yyyy-MM-dd HH:mm} UTC)");
                if (!string.IsNullOrWhiteSpace(run.Error)) sb.AppendLine($"Error: {Short(run.Error!, 500)}");

                // Start y StaticText solo repiten el prompt y la configuracion.
                var steps = await db.StepExecutions
                    .Where(s => s.ExecutionId == run.ExecutionId && s.Status == "Completed" && s.OutputData != null
                        && s.ProjectModule.AiModule.ModuleType != "Start" && s.ProjectModule.AiModule.ModuleType != "StaticText")
                    .OrderByDescending(s => s.CreatedAt)
                    .Select(s => new { Name = s.ProjectModule.StepName ?? s.ProjectModule.AiModule.Name, s.OutputData })
                    .ToListAsync(ct);

                // Si no cabe todo, mandan los ultimos pasos: son los que llevan el resultado.
                var budget = ResultRunChars;
                var seen = new HashSet<string>();
                var parts = new List<string>();
                foreach (var step in steps)
                {
                    var text = OutputText(step.OutputData!);
                    if (text.Length == 0 || !seen.Add(text)) continue;
                    if (budget <= 0) break;
                    var max = Math.Min(budget, ResultStepChars);
                    if (text.Length > max) text = text[..max] + "\n[CORTADO: faltan datos a partir de aqui]";
                    budget -= text.Length;
                    parts.Add($"[{step.Name}]\n{text}");
                }
                parts.Reverse();
                sb.AppendLine(parts.Count == 0 ? "(sin salida de texto)" : string.Join("\n", parts)).AppendLine();
            }
            return sb.ToString();
        }

        private static string OutputText(string outputData)
        {
            try
            {
                var output = JsonSerializer.Deserialize<StepOutput>(outputData);
                if (!string.IsNullOrWhiteSpace(output?.Content)) return output.Content.Trim();
                var items = string.Join("\n", output?.Items?.Select(i => i.Content) ?? []);
                return (string.IsNullOrWhiteSpace(items) ? output?.Summary ?? "" : items).Trim();
            }
            catch (JsonException) { return outputData.Trim(); }
        }

        /// <summary>Actualiza los usos que quedaron en pausa (interaccion humana) con el
        /// estado real de su ejecucion.</summary>
        public static async Task SyncRunningRunsAsync(UserDbContext db, Guid agentId, CancellationToken ct = default)
        {
            var running = await db.AgentSkillRuns
                .Where(r => r.AgentId == agentId && r.Status == AgentRunStatus.Running && r.ExecutionId != null)
                .ToListAsync(ct);
            if (running.Count == 0) return;
            var execIds = running.Select(r => r.ExecutionId!.Value).ToList();
            var execs = await db.ProjectExecutions.Where(e => execIds.Contains(e.Id))
                .Select(e => new { e.Id, e.Status, e.CompletedAt }).ToListAsync(ct);
            foreach (var run in running)
            {
                var e = execs.FirstOrDefault(x => x.Id == run.ExecutionId);
                var mapped = e is null ? AgentRunStatus.Failed : MapExecutionStatus(e.Status);
                if (mapped == AgentRunStatus.Running) continue;
                run.Status = mapped;
                run.FinishedAt = e?.CompletedAt ?? DateTime.UtcNow;
            }
            await db.SaveChangesAsync(ct);
        }

        public static string MapExecutionStatus(string executionStatus) => executionStatus switch
        {
            "Completed" => AgentRunStatus.Completed,
            "Failed" or "Cancelled" => AgentRunStatus.Failed,
            _ => AgentRunStatus.Running, // en curso o en pausa esperando a una persona
        };

        // ─────────────────────────── ejecucion de skills ───────────────────────────

        /// <summary>Lanza los usos en segundo plano, uno detras de otro: el registro de
        /// cancelacion es por pipeline y dos ejecuciones simultaneas del mismo se pisarian.</summary>
        private void StartRunsInBackground(string tenantDbName, Guid agentId, IReadOnlyList<Guid> runIds)
        {
            if (runIds.Count == 0) return;
            _ = Task.Run(async () =>
            {
                foreach (var runId in runIds)
                {
                    try { await ExecuteRunAsync(tenantDbName, runId); }
                    catch (Exception ex) { _log.LogError(ex, "[Agent] Fallo ejecutando el uso {RunId} del agente {AgentId}", runId, agentId); }
                }
            });
        }

        private async Task ExecuteRunAsync(string tenantDbName, Guid runId)
        {
            using var scope = _scopes.CreateScope();
            var sp = scope.ServiceProvider;
            await using var db = sp.GetRequiredService<ITenantDbContextFactory>().Create(tenantDbName);
            var executor = sp.GetRequiredService<IPipelineExecutor>();
            var telegram = sp.GetRequiredService<TelegramService>();

            var run = await db.AgentSkillRuns.FirstAsync(r => r.Id == runId);
            var agent = await db.Agents.Include(a => a.MessagingConnection).FirstAsync(a => a.Id == run.AgentId);
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == run.ProjectId && p.DeletedAt == null);
            if (project is null)
            {
                run.Status = AgentRunStatus.Failed;
                run.Error = "El pipeline no existe o esta en la papelera.";
                run.FinishedAt = DateTime.UtcNow;
                run.ReportPending = true;
                await db.SaveChangesAsync();
                await ReportResultsAsync(tenantDbName, agent.Id);
                return;
            }

            var variables = string.IsNullOrWhiteSpace(run.VariablesJson)
                ? null
                : JsonSerializer.Deserialize<Dictionary<string, string>>(run.VariablesJson!);

            var ct = _cancellation.Register(project.Id);
            try
            {
                var execution = await executor.ExecuteAsync(project.Id, run.Prompt, db, tenantDbName, ct, true, variables);
                run.ExecutionId = execution.Id;
                run.Status = MapExecutionStatus(execution.Status);
                if (run.Status != AgentRunStatus.Running) run.FinishedAt = DateTime.UtcNow;
            }
            catch (OperationCanceledException)
            {
                run.Status = AgentRunStatus.Failed;
                run.Error = "Cancelado.";
                run.FinishedAt = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                run.Status = AgentRunStatus.Failed;
                run.Error = ex.Message;
                run.FinishedAt = DateTime.UtcNow;
            }
            finally
            {
                _cancellation.Remove(project.Id);
            }

            run.ReportPending = true;
            if (run.Status != AgentRunStatus.Running)
            {
                await db.SaveChangesAsync();
                await ReportResultsAsync(tenantDbName, agent.Id);
                return;
            }

            // En pausa: cuando termine, AgentSchedulerBackgroundService contara el resultado.
            var message = $"{project.Name} esta en pausa esperando una respuesta humana. Cuando termine te cuento el resultado.";
            if (ProjectLink(project.Id) is { } link) message += $"\n\n{link}";
            AddMessage(db, agent.Id, "system", message);
            await db.SaveChangesAsync();
            await SendAsync(telegram, agent, message);
        }

        private string? ProjectLink(Guid projectId)
        {
            var baseUrl = _config["BaseUrl"];
            return string.IsNullOrWhiteSpace(baseUrl) ? null : $"{baseUrl.TrimEnd('/')}/projects/{projectId}";
        }

        // ─────────────────────────── helpers ───────────────────────────

        private static void AddMessage(UserDbContext db, Guid agentId, string role, string content) =>
            db.AgentMessages.Add(new AgentMessage
            {
                Id = Guid.NewGuid(),
                AgentId = agentId,
                Role = role,
                Content = content,
                CreatedAt = DateTime.UtcNow,
            });

        public static TelegramConfig? TelegramConfigFor(Agent agent) =>
            agent.MessagingConnection is { } c && !string.IsNullOrWhiteSpace(c.BotToken) && !string.IsNullOrWhiteSpace(c.ChatId)
                ? new TelegramConfig { BotToken = c.BotToken, ChatId = c.ChatId }
                : null;

        private async Task SendAsync(TelegramService telegram, Agent agent, string text)
        {
            var cfg = TelegramConfigFor(agent);
            if (cfg is null) return;
            try { await telegram.SendTextMessageAsync(cfg, text); }
            catch (Exception ex) { _log.LogWarning(ex, "[Agent] No se pudo enviar a Telegram ({Agent})", agent.Name); }
        }

        private async Task SendWithButtonsAsync(TelegramService telegram, Agent agent, string text, List<(string, string)> buttons)
        {
            var cfg = TelegramConfigFor(agent);
            if (cfg is null) return;
            try { await telegram.SendTextMessageWithOptionsAsync(cfg, text, buttons); }
            catch (Exception ex) { _log.LogWarning(ex, "[Agent] No se pudo enviar la propuesta a Telegram ({Agent})", agent.Name); }
        }

        public static string Short(string text, int max) => text.Length <= max ? text : text[..max] + "...";

        /// <summary>Lee un callback de confirmacion de cambio ("ag:cy:{id}" / "ag:cn:{id}").</summary>
        public static bool TryParseChangeCallback(string? data, out Guid changeId, out bool approved)
        {
            changeId = Guid.Empty;
            approved = false;
            if (string.IsNullOrWhiteSpace(data)) return false;
            if (data.StartsWith(CallbackChangeApprove, StringComparison.Ordinal)) approved = true;
            else if (!data.StartsWith(CallbackChangeReject, StringComparison.Ordinal)) return false;
            return Guid.TryParse(data[CallbackChangeApprove.Length..], out changeId);
        }

        /// <summary>Lee un callback de aprobacion ("ag:ok:{id}" / "ag:no:{id}").</summary>
        public static bool TryParseCallback(string? data, out Guid runId, out bool approved)
        {
            runId = Guid.Empty;
            approved = false;
            if (string.IsNullOrWhiteSpace(data)) return false;
            if (data.StartsWith(CallbackApprove, StringComparison.Ordinal)) approved = true;
            else if (!data.StartsWith(CallbackReject, StringComparison.Ordinal)) return false;
            return Guid.TryParse(data[CallbackApprove.Length..], out runId);
        }
    }
}
