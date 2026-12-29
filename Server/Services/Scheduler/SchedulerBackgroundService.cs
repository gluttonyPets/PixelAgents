using Cronos;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Server.Data;
using Server.Models;
using Server.Services.Ai;
using Server.Services.Telegram;

namespace Server.Services.Scheduler
{
    public class SchedulerBackgroundService : BackgroundService
    {
        private readonly IServiceProvider _sp;
        private readonly ILogger<SchedulerBackgroundService> _log;
        private readonly ExecutionCancellationService _cancellation;
        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

        public SchedulerBackgroundService(
            IServiceProvider sp,
            ILogger<SchedulerBackgroundService> log,
            ExecutionCancellationService cancellation)
        {
            _sp = sp;
            _log = log;
            _cancellation = cancellation;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _log.LogInformation("SchedulerBackgroundService started");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Scheduler tick failed");
                }

                await Task.Delay(CheckInterval, stoppingToken);
            }
        }

        private async Task TickAsync(CancellationToken ct)
        {
            var now = DateTime.UtcNow;

            // Get all tenant DB names from CoreDb
            using var scope = _sp.CreateScope();
            var coreDb = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var tenants = await coreDb.Accounts.Select(a => a.DbName).ToListAsync(ct);

            var factory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();

            foreach (var dbName in tenants)
            {
                try
                {
                    await ProcessTenantAsync(factory, dbName, now, ct);
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Scheduler error for tenant {Tenant}", dbName);
                }
            }
        }

        private async Task ProcessTenantAsync(
            ITenantDbContextFactory factory, string dbName, DateTime now, CancellationToken ct)
        {
            await using var db = factory.Create(dbName);

            List<ProjectSchedule> dueSchedules;
            try
            {
                // Un pipeline en la papelera no se ejecuta: su programacion queda en
                // pausa hasta que se restaure (al restaurarlo se recalcula NextRunAt).
                dueSchedules = await db.ProjectSchedules
                    .Where(s => s.IsEnabled && s.NextRunAt != null && s.NextRunAt <= now
                        && s.Project.DeletedAt == null)
                    .ToListAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "42P01")
            {
                // Table doesn't exist yet for this tenant — skip
                return;
            }

            if (dueSchedules.Count == 0) return;

            _log.LogInformation("Tenant {Tenant}: {Count} schedule(s) due at {Now:O}",
                dbName, dueSchedules.Count, now);

            foreach (var schedule in dueSchedules)
            {
                // Claim the schedule by advancing NextRunAt before running the
                // pipeline. This prevents the same trigger from being picked up
                // again by:
                //   - The next tick if the pipeline runs long enough that the
                //     "now" captured at the start of this tick is stale.
                //   - A second scheduler instance (two containers or an
                //     overlapping rolling deploy) processing the same due row,
                //     which would otherwise publish/send the interaction twice.
                // It also guarantees that the next occurrence (e.g. 18:00 when
                // 15:00 just fired) is never skipped because we don't depend on
                // a single "now" value reaching the next slot.
                var previousNextRunAt = schedule.NextRunAt;
                // Advance from the previous slot so consecutive slots (e.g. 15:00
                // and 18:00) are never skipped when "now" already passed both. If
                // the previous slot is more than 1 hour stale (server downtime,
                // schedule re-enabled after being paused) skip ahead to "now" so
                // we don't backfill an unbounded number of past occurrences.
                var advanceFrom = previousNextRunAt is { } prev && now - prev <= TimeSpan.FromHours(1)
                    ? prev
                    : now;
                var nextRun = ComputeNextRun(schedule.CronExpression, schedule.TimeZone, advanceFrom);

                // Atomic claim: a single conditional UPDATE that only succeeds for the
                // worker still seeing the OLD NextRunAt. A concurrent worker finds the row
                // already advanced (0 rows affected) and skips it, so the schedule runs once.
                int claimed;
                try
                {
                    claimed = await db.ProjectSchedules
                        .Where(s => s.Id == schedule.Id && s.NextRunAt == previousNextRunAt)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(s => s.NextRunAt, nextRun)
                            .SetProperty(s => s.UpdatedAt, now), ct);
                }
                catch (Exception saveEx)
                {
                    _log.LogError(saveEx,
                        "Failed to claim NextRunAt for schedule {Id} (project {ProjectId}); skipping this run",
                        schedule.Id, schedule.ProjectId);
                    continue;
                }

                if (claimed == 0)
                {
                    _log.LogInformation(
                        "Schedule {Id} (project {ProjectId}) already claimed by another worker; skipping this run",
                        schedule.Id, schedule.ProjectId);
                    continue;
                }

                _log.LogInformation(
                    "Schedule {Id} (project {ProjectId}) claimed. cron='{Cron}' tz='{Tz}' prevNextRunAt={Prev:O} newNextRunAt={Next:O}",
                    schedule.Id, schedule.ProjectId,
                    schedule.CronExpression, schedule.TimeZone,
                    previousNextRunAt, nextRun);

                DateTime? runStartedAt = null;
                try
                {
                    // Decide UserInput: prompt queue takes priority when enabled
                    string? effectiveInput = schedule.UserInput;
                    PlannedPrompt? consumedPrompt = null;

                    if (schedule.UsePromptQueue)
                    {
                        consumedPrompt = await db.PlannedPrompts
                            .Where(p => p.ProjectId == schedule.ProjectId && p.Status == PlannedPromptStatus.Pending)
                            .OrderBy(p => p.OrderIndex)
                            .ThenBy(p => p.CreatedAt)
                            .FirstOrDefaultAsync(ct);

                        if (consumedPrompt is not null)
                        {
                            effectiveInput = consumedPrompt.Content;
                        }
                        else
                        {
                            _log.LogInformation(
                                "Schedule {Id}: prompt queue empty for project {ProjectId}, falling back to static UserInput",
                                schedule.Id, schedule.ProjectId);
                        }
                    }

                    // Tematicas automaticas: la cola esta vacia, el planificador genera las
                    // siguientes leyendo todo el historial y esta ejecucion usa la primera.
                    // Con motor asignado las aporta el motor, y solo el.
                    var engine = schedule.UsePromptQueue
                        ? await db.ThemeEngines.AsNoTracking().FirstOrDefaultAsync(e => e.ProjectId == schedule.ProjectId, ct)
                        : null;
                    string? engineError = null;
                    if (engine is { AutoRefill: true } && consumedPrompt is null)
                    {
                        using var engineScope = _sp.CreateScope();
                        var refill = await engineScope.ServiceProvider.GetRequiredService<ThemeEngineService>()
                            .RequestAsync(schedule.ProjectId, dbName, onlyIfEmpty: true, ct);
                        engineError = refill.Error;
                    }

                    if (schedule.UsePromptQueue && consumedPrompt is null
                        && (engine is not null
                            ? engine.AutoRefill && engineError is null
                            : schedule.AutoPlanTopics && await TryAutoPlanAsync(db, schedule, dbName, ct)))
                    {
                        consumedPrompt = await db.PlannedPrompts
                            .Where(p => p.ProjectId == schedule.ProjectId && p.Status == PlannedPromptStatus.Pending)
                            .OrderBy(p => p.OrderIndex)
                            .ThenBy(p => p.CreatedAt)
                            .FirstOrDefaultAsync(ct);
                        if (consumedPrompt is not null)
                            effectiveInput = consumedPrompt.Content;
                    }

                    // Planner enabled ("usar planificador") but there is no prompt to run:
                    // no pending planned prompt and no static UserInput fallback. Instead of
                    // running the pipeline with an empty initial prompt, ask the user (via
                    // Telegram) to create a new planning and skip this scheduled run.
                    if (schedule.UsePromptQueue && string.IsNullOrWhiteSpace(effectiveInput))
                    {
                        var requested = await TryRequestPlanningAsync(db, schedule, dbName, ct, engineError);
                        // Con motor nunca se ejecuta sin tema, aunque no haya Telegram por el que pedirlo.
                        if (requested || engine is not null)
                        {
                            _log.LogInformation(
                                "Schedule {Id}: no prompt available for project {ProjectId}; skipping run (requested a new planning via Telegram: {Requested})",
                                schedule.Id, schedule.ProjectId, requested);
                            await RecordSkipAsync(db, schedule,
                                engineError is null ? EmptyQueueReason : $"Cola vacia y el motor de tematicas fallo: {engineError}", ct);
                            continue;
                        }

                        _log.LogWarning(
                            "Schedule {Id}: no prompt available for project {ProjectId} and no Telegram connection to request a planning",
                            schedule.Id, schedule.ProjectId);
                    }

                    // Execute pipeline. Register the run in the cancellation service so the
                    // "Cancelar" button (POST /api/projects/{id}/cancel) can actually stop a
                    // scheduled execution — previously scheduled runs ran with the app's
                    // stoppingToken only and were impossible to cancel from the UI. The user
                    // token is linked with the shutdown token so either source stops the run.
                    using var execScope = _sp.CreateScope();
                    var executor = execScope.ServiceProvider.GetRequiredService<IPipelineExecutor>();
                    await using var execDb = factory.Create(dbName);

                    var userToken = _cancellation.Register(schedule.ProjectId);
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(userToken, ct);
                    try
                    {
                        // Las variables del prompt planificado ganan a las fijas de la
                        // programacion: el planificador las escribio para ESE prompt.
                        var effectiveVariables = Server.Services.Ai.ExecutionVariables.Merge(
                            Server.Services.Ai.ExecutionVariables.Parse(schedule.VariablesJson),
                            Server.Services.Ai.ExecutionVariables.Parse(consumedPrompt?.VariablesJson));

                        // LastRunAt solo cuenta ejecuciones lanzadas. Se escribe antes de
                        // esperar al pipeline, que puede tardar minutos; si falla sin crear
                        // la ejecucion, el catch general lo deshace.
                        var startedAt = DateTime.UtcNow;
                        await db.ProjectSchedules
                            .Where(s => s.Id == schedule.Id)
                            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastRunAt, startedAt), linkedCts.Token);
                        runStartedAt = startedAt;

                        await executor.ExecuteAsync(
                            schedule.ProjectId, effectiveInput, execDb, dbName, linkedCts.Token, schedule.UseHistory,
                            effectiveVariables);
                    }
                    finally
                    {
                        _cancellation.Remove(schedule.ProjectId);
                    }

                    if (consumedPrompt is not null)
                    {
                        consumedPrompt.Status = PlannedPromptStatus.Used;
                        consumedPrompt.UsedAt = DateTime.UtcNow;
                        consumedPrompt.UpdatedAt = DateTime.UtcNow;
                        await db.SaveChangesAsync(ct);

                        // Se ha gastado la ultima de la cola: se rellena ya, para que la
                        // siguiente ejecucion programada encuentre las tematicas listas.
                        // Con motor asignado lo hace ThemeEngineBackgroundService.
                        if (schedule.AutoPlanTopics && engine is null
                            && !await db.PlannedPrompts.AnyAsync(p =>
                                p.ProjectId == schedule.ProjectId && p.Status == PlannedPromptStatus.Pending, ct))
                        {
                            await TryAutoPlanAsync(db, schedule, dbName, ct);
                        }
                    }

                    _log.LogInformation("Schedule {Id} executed for project {ProjectId}{Queue}",
                        schedule.Id, schedule.ProjectId,
                        consumedPrompt is null ? "" : $" (consumed prompt {consumedPrompt.Id})");
                }
                catch (TransientProviderException ex)
                {
                    var retryAt = now.AddMinutes(30);
                    _log.LogWarning(ex,
                        "Schedule {Id} (project {ProjectId}): transient provider failure, rescheduling in 30 min at {RetryAt:O}",
                        schedule.Id, schedule.ProjectId, retryAt);
                    // Direct UPDATE (not the tracked entity, which is stale after the atomic claim).
                    try
                    {
                        await db.ProjectSchedules
                            .Where(s => s.Id == schedule.Id)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(s => s.NextRunAt, retryAt)
                                .SetProperty(s => s.UpdatedAt, now), ct);
                    }
                    catch (Exception saveEx)
                    {
                        _log.LogError(saveEx,
                            "Failed to persist retry NextRunAt for schedule {Id}", schedule.Id);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // User pressed "Cancelar" (the app itself is not shutting down). Mark the
                    // still-Running execution row as Cancelled so it doesn't linger as a phantom
                    // running job in the UI/history.
                    _log.LogInformation(
                        "Schedule {Id} (project {ProjectId}) cancelled by user",
                        schedule.Id, schedule.ProjectId);
                    try
                    {
                        await db.ProjectExecutions
                            .Where(e => e.ProjectId == schedule.ProjectId && e.Status == "Running")
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(e => e.Status, "Cancelled")
                                .SetProperty(e => e.CompletedAt, DateTime.UtcNow), CancellationToken.None);
                    }
                    catch (Exception cleanupEx)
                    {
                        _log.LogWarning(cleanupEx,
                            "Failed to mark cancelled execution for schedule {Id}", schedule.Id);
                    }
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Failed to execute schedule {Id} for project {ProjectId}",
                        schedule.Id, schedule.ProjectId);
                    // NextRunAt was already advanced above, so we don't get stuck.
                    try
                    {
                        // Si la ejecucion llego a crearse, el error ya se ve en el historial.
                        var created = runStartedAt is { } started
                            && await db.ProjectExecutions.AnyAsync(
                                e => e.ProjectId == schedule.ProjectId && e.CreatedAt >= started, CancellationToken.None);
                        if (!created)
                            await RecordSkipAsync(db, schedule, $"No se pudo iniciar: {ex.Message}", CancellationToken.None);
                    }
                    catch (Exception saveEx)
                    {
                        _log.LogError(saveEx, "Failed to record skipped run for schedule {Id}", schedule.Id);
                    }
                }
            }
        }

        private const string EmptyQueueReason =
            "No quedaban prompts en la cola del planificador. Anade prompts o responde a la peticion de Telegram.";

        /// <summary>
        /// Deja constancia de que tocaba ejecutar y no se creo ninguna ejecucion. LastRunAt vuelve
        /// a su valor anterior por si ya se habia adelantado.
        /// </summary>
        private static Task RecordSkipAsync(
            UserDbContext db, ProjectSchedule schedule, string reason, CancellationToken ct)
        {
            var skippedAt = DateTime.UtcNow;
            var previousLastRunAt = schedule.LastRunAt;
            return db.ProjectSchedules
                .Where(s => s.Id == schedule.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.LastRunAt, previousLastRunAt)
                    .SetProperty(s => s.LastSkippedAt, skippedAt)
                    .SetProperty(s => s.LastSkipReason, reason), ct);
        }

        /// <summary>
        /// Genera <see cref="PromptPlannerService.AutoCount"/> tematicas nuevas leyendo todas las
        /// ejecuciones pasadas y las anade al final de la cola. Devuelve true si se anadio alguna;
        /// un fallo (sin API Key, modelo caido...) solo se registra y no corta la ejecucion.
        /// </summary>
        private async Task<bool> TryAutoPlanAsync(
            UserDbContext db, ProjectSchedule schedule, string dbName, CancellationToken ct)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var planner = scope.ServiceProvider.GetRequiredService<IPromptPlannerService>();

                var result = await planner.GenerateAutoAsync(
                    db, schedule.ProjectId, PromptPlannerService.AutoModel, PromptPlannerService.AutoCount, ct);
                if (!result.Success || result.Prompts.Count == 0)
                {
                    _log.LogWarning(
                        "Schedule {Id}: auto-planning failed for project {ProjectId}: {Error}",
                        schedule.Id, schedule.ProjectId, result.Error ?? "sin resultados");
                    return false;
                }

                await PlannedPromptQueue.AppendAsync(db, schedule.ProjectId, result.Prompts, ct);

                _log.LogInformation("Schedule {Id}: auto-planned {Count} topic(s) for project {ProjectId}",
                    schedule.Id, result.Prompts.Count, schedule.ProjectId);

                await NotifyAutoPlanAsync(db, schedule.ProjectId, result.Prompts, scope, ct);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Schedule {Id}: auto-planning crashed for project {ProjectId}",
                    schedule.Id, schedule.ProjectId);
                return false;
            }
        }

        /// <summary>Avisa por Telegram (si el proyecto lo tiene) de las tematicas generadas.</summary>
        private async Task NotifyAutoPlanAsync(
            UserDbContext db, Guid projectId, List<PlannedPromptDraft> prompts,
            IServiceScope scope, CancellationToken ct)
        {
            try
            {
                var project = await db.Projects
                    .Include(p => p.TelegramConnection)
                    .FirstOrDefaultAsync(p => p.Id == projectId, ct);
                if (project?.TelegramConnection is null) return;

                var telegram = scope.ServiceProvider.GetRequiredService<TelegramService>();
                var config = new TelegramConfig
                {
                    BotToken = project.TelegramConnection.BotToken,
                    ChatId = project.TelegramConnection.ChatId,
                };
                var topics = string.Join("\n", prompts.Select((d, i) =>
                    $"{i + 1}. {PromptPlannerService.TopicLabel(d.Topic, d.Content)}"));
                await telegram.SendTextMessageAsync(config,
                    $"🗓️ Se acabó la cola de \"{project.Name}\": he generado {prompts.Count} temáticas nuevas " +
                    $"a partir de todas las ejecuciones anteriores:\n{topics}");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not notify auto-planned topics for project {ProjectId}", projectId);
            }
        }

        /// <summary>
        /// When a scheduled run driven by the planner ("usar planificador") has no prompt to
        /// execute, notify the project's Telegram chat and open an "awaiting_planning"
        /// correlation so the user can describe a new planning from the chat. Returns true when
        /// the request was sent (or one is already pending), meaning the run should be skipped.
        /// A pending request is sent again on every skipped run, so the pipeline never stops in silence.
        /// </summary>
        public async Task<bool> TryRequestPlanningAsync(
            UserDbContext db, ProjectSchedule schedule, string dbName, CancellationToken ct, string? engineError = null)
        {
            var project = await db.Projects
                .Include(p => p.TelegramConnection)
                .FirstOrDefaultAsync(p => p.Id == schedule.ProjectId, ct);

            if (project?.TelegramConnection is null)
                return false;

            var engineNote = engineError is null ? "" : $"\n\n⚙️ El motor de temáticas falló: {engineError}";

            var config = new TelegramConfig
            {
                BotToken = project.TelegramConnection.BotToken,
                ChatId = project.TelegramConnection.ChatId,
            };

            using var scope = _sp.CreateScope();
            var coreDb = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var telegram = scope.ServiceProvider.GetRequiredService<TelegramService>();

            // Avoid stacking multiple planning requests for the same project: if one is still
            // pending, treat it as handled so we don't run an empty pipeline in the meantime.
            var pending = await coreDb.TelegramCorrelations
                .Where(c => !c.IsResolved
                    && c.State == "awaiting_planning"
                    && c.ProjectId == schedule.ProjectId)
                .OrderBy(c => c.CreatedAt)
                .FirstOrDefaultAsync(ct);
            if (pending is not null)
            {
                await RemindPlanningAsync(coreDb, telegram, config, pending, project.Name, engineNote, ct);
                return true;
            }

            var correlation = new TelegramCorrelation
            {
                Id = Guid.NewGuid(),
                ExecutionId = Guid.Empty,
                ProjectModuleId = Guid.Empty,
                ProjectId = schedule.ProjectId,
                TenantDbName = dbName,
                ChatId = config.ChatId,
                CreatedAt = DateTime.UtcNow,
                IsResolved = false,
                State = "awaiting_planning",
                Token = TelegramCallback.NewToken(),
                Label = $"Planificacion · {project.Name}",
            };
            coreDb.TelegramCorrelations.Add(correlation);
            await coreDb.SaveChangesAsync(ct);

            var msg =
                $"📭 [#{correlation.Token}] No quedan temáticas planificadas para \"{project.Name}\".{engineNote}\n\n" +
                "Responde a este mensaje (citándolo) con la temática de las próximas ejecuciones " +
                "(p. ej. «Halloween») y buscaré los mejores temas para planificarlas. También puedes enviar varios prompts, uno por línea.";

            try
            {
                // El message_id permite correlacionar la respuesta citada con esta peticion.
                correlation.BotMessageId = await telegram.SendTextMessageAsync(config, msg);
                await coreDb.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex,
                    "Failed to send planning request for project {ProjectId}; discarding correlation",
                    schedule.ProjectId);
                correlation.IsResolved = true;
                await coreDb.SaveChangesAsync(ct);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Repite la peticion de planificacion que sigue sin respuesta. Es la misma correlacion:
        /// se puede citar tanto el recordatorio como cualquiera de los mensajes anteriores.
        /// </summary>
        private async Task RemindPlanningAsync(
            CoreDbContext coreDb, TelegramService telegram, TelegramConfig config,
            TelegramCorrelation pending, string projectName, string engineNote, CancellationToken ct)
        {
            try
            {
                var messageId = await telegram.SendTextMessageAsync(config,
                    $"📭 [#{pending.Token}] Hoy tocaba ejecutar \"{projectName}\" y se ha saltado: " +
                    $"siguen sin quedar temáticas planificadas.{engineNote}\n\n" +
                    "Responde a este mensaje (citándolo) con la temática de las próximas ejecuciones, " +
                    "o con varios prompts, uno por línea.");
                if (messageId is null) return;

                if (pending.ChatId != config.ChatId)
                {
                    // El proyecto cambio de chat: los mensajes del anterior ya no valen.
                    pending.ChatId = config.ChatId;
                    pending.PreviousPartIds = null;
                }
                else if (pending.BotMessageId is { } previousId)
                {
                    pending.AddPreviousPart(previousId);
                }
                pending.BotMessageId = messageId;
                await coreDb.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Failed to remind pending planning for project {ProjectId}", pending.ProjectId);
            }
        }

        public static DateTime? ComputeNextRun(string cronExpression, string timeZone, DateTime utcNow)
        {
            try
            {
                var cron = CronExpression.Parse(cronExpression);
                var tz = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
                return cron.GetNextOccurrence(utcNow, tz);
            }
            catch
            {
                return null;
            }
        }
    }
}
