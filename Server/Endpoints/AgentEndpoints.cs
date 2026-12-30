using Cronos;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services;
using Server.Services.Agents;
using Server.Services.Scheduler;
using Server.Services.Telegram;

namespace Server.Endpoints
{
    /// <summary>Endpoints de los agentes, de las descripciones de skills y de Configuracion &gt; Agentes.</summary>
    public static class AgentEndpoints
    {
        private const int ActivityMessages = 100;
        private const int ActivityRuns = 50;

        public static void Map(WebApplication app)
        {
            var g = app.MapGroup("/api").RequireAuthorization();

            // ── Agentes ──
            g.MapGet("/agents", async (HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                var agents = await db.Agents.OrderBy(a => a.Name).Select(a => new
                {
                    a.Id, a.Name, a.Role, a.IsEnabled, a.WakeEnabled, a.WakeCron, a.TimeZone, a.NextWakeAt, a.LastWakeAt,
                    SkillCount = a.Skills.Count(s => s.Project.DeletedAt == null),
                    HasTelegram = a.MessagingConnectionId != null, a.RequireApproval, a.UpdatedAt,
                }).ToListAsync();
                var pending = await db.AgentSkillRuns.Where(r => r.Status == AgentRunStatus.PendingApproval)
                    .GroupBy(r => r.AgentId).Select(x => new { x.Key, Count = x.Count() }).ToListAsync();
                var pendingChanges = await db.AgentChanges.Where(c => c.Status == AgentChangeStatus.Pending)
                    .GroupBy(c => c.AgentId).Select(x => new { x.Key, Count = x.Count() }).ToListAsync();
                return Results.Ok(agents.Select(a => new AgentSummaryResponse(a.Id, a.Name, a.Role, a.IsEnabled, a.WakeEnabled,
                    a.WakeCron, a.TimeZone, a.NextWakeAt, a.LastWakeAt, a.SkillCount, a.HasTelegram, a.RequireApproval,
                    (pending.FirstOrDefault(p => p.Key == a.Id)?.Count ?? 0)
                    + (pendingChanges.FirstOrDefault(p => p.Key == a.Id)?.Count ?? 0), a.UpdatedAt)).ToList());
            });

            g.MapGet("/agents/{id:guid}", async (Guid id, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                var detail = await DetailAsync(db, id);
                return detail is null ? Results.NotFound() : Results.Ok(detail);
            });

            g.MapPost("/agents", async (SaveAgentRequest req, HttpContext ctx, UserManager<ApplicationUser> um,
                ITenantDbContextFactory f, TelegramService telegram, AgentBotDirectory bots, IConfiguration cfg) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                var now = DateTime.UtcNow;
                var agent = new Agent { Id = Guid.NewGuid(), CreatedAt = now };
                var error = await ApplyAsync(db, agent, req, now);
                if (error is not null) return Results.BadRequest(new { error });
                db.Agents.Add(agent);
                await db.SaveChangesAsync();
                await AfterBotChangeAsync(db, agent, telegram, bots, cfg);
                return Results.Ok(await DetailAsync(db, agent.Id));
            });

            g.MapPut("/agents/{id:guid}", async (Guid id, SaveAgentRequest req, HttpContext ctx, UserManager<ApplicationUser> um,
                ITenantDbContextFactory f, TelegramService telegram, AgentBotDirectory bots, IConfiguration cfg) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id);
                if (agent is null) return Results.NotFound();
                var botChanged = agent.MessagingConnectionId != req.MessagingConnectionId || agent.IsEnabled != req.IsEnabled;
                var error = await ApplyAsync(db, agent, req, DateTime.UtcNow);
                if (error is not null) return Results.BadRequest(new { error });
                await db.SaveChangesAsync();
                if (botChanged) await AfterBotChangeAsync(db, agent, telegram, bots, cfg);
                return Results.Ok(await DetailAsync(db, agent.Id));
            });

            g.MapDelete("/agents/{id:guid}", async (Guid id, HttpContext ctx, UserManager<ApplicationUser> um,
                ITenantDbContextFactory f, AgentBotDirectory bots) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id);
                if (agent is null) return Results.NotFound();
                // Mensajes y usos no tienen FK (son historico): se borran a mano.
                await db.AgentMessages.Where(m => m.AgentId == id).ExecuteDeleteAsync();
                await db.AgentSkillRuns.Where(r => r.AgentId == id).ExecuteDeleteAsync();
                await db.AgentChanges.Where(c => c.AgentId == id).ExecuteDeleteAsync();
                db.Agents.Remove(agent);
                await db.SaveChangesAsync();
                bots.Invalidate();
                return Results.NoContent();
            });

            // ── Skills del agente ──
            g.MapPost("/agents/{id:guid}/skills", async (Guid id, AddAgentSkillRequest req, HttpContext ctx,
                UserManager<ApplicationUser> um, ITenantDbContextFactory f, SkillDescriptionService descriptions) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                if (!await db.Agents.AnyAsync(a => a.Id == id)) return Results.NotFound();
                if (!await db.Projects.AnyAsync(p => p.Id == req.ProjectId && p.DeletedAt == null))
                    return Results.BadRequest(new { error = "Pipeline no encontrado." });
                if (req.MaxRunsPerDay is < 0)
                    return Results.BadRequest(new { error = "El maximo diario no puede ser negativo." });
                if (await db.AgentSkills.AnyAsync(s => s.AgentId == id && s.ProjectId == req.ProjectId))
                    return Results.BadRequest(new { error = "Ese pipeline ya es una skill del agente." });

                db.AgentSkills.Add(new AgentSkill
                {
                    Id = Guid.NewGuid(), AgentId = id, ProjectId = req.ProjectId,
                    MaxRunsPerDay = req.MaxRunsPerDay, CreatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
                // La descripcion se genera ya, sin hacer esperar a la pantalla.
                descriptions.GenerateInBackground(tenant, [req.ProjectId]);
                return Results.Ok(await DetailAsync(db, id));
            });

            g.MapPut("/agents/{id:guid}/skills/{skillId:guid}", async (Guid id, Guid skillId, UpdateAgentSkillRequest req,
                HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                var skill = await db.AgentSkills.FirstOrDefaultAsync(s => s.Id == skillId && s.AgentId == id);
                if (skill is null) return Results.NotFound();
                if (req.MaxRunsPerDay is < 0)
                    return Results.BadRequest(new { error = "El maximo diario no puede ser negativo." });
                skill.MaxRunsPerDay = req.MaxRunsPerDay;
                await db.SaveChangesAsync();
                return Results.Ok(await DetailAsync(db, id));
            });

            g.MapDelete("/agents/{id:guid}/skills/{skillId:guid}", async (Guid id, Guid skillId, HttpContext ctx,
                UserManager<ApplicationUser> um, ITenantDbContextFactory f) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                var skill = await db.AgentSkills.FirstOrDefaultAsync(s => s.Id == skillId && s.AgentId == id);
                if (skill is null) return Results.NotFound();
                db.AgentSkills.Remove(skill);
                await db.SaveChangesAsync();
                return Results.Ok(await DetailAsync(db, id));
            });

            // ── Actividad, chat y despertar manual ──
            // La pagina pide solo lo reciente; ?all=true (descargar log) lo devuelve entero.
            g.MapGet("/agents/{id:guid}/activity", async (Guid id, bool? all, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                if (!await db.Agents.AnyAsync(a => a.Id == id)) return Results.NotFound();
                await AgentRuntime.SyncRunningRunsAsync(db, id);

                var messages = await db.AgentMessages.Where(m => m.AgentId == id)
                    .OrderByDescending(m => m.CreatedAt).Take(all == true ? int.MaxValue : ActivityMessages)
                    .Select(m => new AgentMessageResponse(m.Id, m.Role, m.Content, m.CreatedAt)).ToListAsync();
                messages.Reverse();
                var runs = await db.AgentSkillRuns.Where(r => r.AgentId == id)
                    .OrderByDescending(r => r.CreatedAt).Take(all == true ? int.MaxValue : ActivityRuns)
                    .GroupJoin(db.Projects, r => r.ProjectId, p => p.Id, (r, ps) => new { r, ps })
                    .SelectMany(x => x.ps.DefaultIfEmpty(), (x, p) => new AgentRunResponse(x.r.Id, x.r.ProjectId,
                        p != null ? p.Name : "(pipeline borrado)", x.r.Status, x.r.Prompt, x.r.Reason, x.r.Error,
                        x.r.ExecutionId, x.r.CreatedAt, x.r.FinishedAt))
                    .ToListAsync();
                var changes = await db.AgentChanges.Where(c => c.AgentId == id)
                    .OrderByDescending(c => c.CreatedAt).Take(all == true ? int.MaxValue : ActivityRuns)
                    .GroupJoin(db.Projects, c => c.ProjectId, p => p.Id, (c, ps) => new { c, ps })
                    .SelectMany(x => x.ps.DefaultIfEmpty(), (x, p) => new AgentChangeResponse(x.c.Id, x.c.ProjectId,
                        p != null ? p.Name : "(pipeline borrado)", x.c.Type, x.c.Summary, x.c.Reason, x.c.Status,
                        x.c.Error, x.c.CreatedAt, x.c.ResolvedAt))
                    .ToListAsync();
                return Results.Ok(new AgentActivityResponse(messages, runs.OrderByDescending(r => r.CreatedAt).ToList(),
                    changes.OrderByDescending(c => c.CreatedAt).ToList()));
            });

            g.MapPost("/agents/{id:guid}/chat", async (Guid id, AgentChatRequest req, HttpContext ctx,
                UserManager<ApplicationUser> um, ITenantDbContextFactory f, AgentRuntime runtime) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(req.Message)) return Results.BadRequest(new { error = "Mensaje vacio." });
                await using (var db = f.Create(tenant))
                    if (!await db.Agents.AnyAsync(a => a.Id == id)) return Results.NotFound();
                var reply = await runtime.HandleUserMessageAsync(tenant, id, req.Message.Trim(), ctx.RequestAborted);
                return Results.Ok(new AgentChatResponse(reply));
            });

            g.MapPost("/agents/{id:guid}/wake", async (Guid id, HttpContext ctx, UserManager<ApplicationUser> um,
                ITenantDbContextFactory f, AgentRuntime runtime) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using (var db = f.Create(tenant))
                    if (!await db.Agents.AnyAsync(a => a.Id == id)) return Results.NotFound();
                var reply = await runtime.WakeAsync(tenant, id, ctx.RequestAborted);
                return Results.Ok(new AgentChatResponse(reply));
            });

            g.MapPost("/agents/{id:guid}/runs/{runId:guid}/approval", async (Guid id, Guid runId, AgentApprovalRequest req,
                HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f, AgentRuntime runtime) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using (var db = f.Create(tenant))
                    if (!await db.AgentSkillRuns.AnyAsync(r => r.Id == runId && r.AgentId == id)) return Results.NotFound();
                var result = await runtime.ResolveApprovalAsync(tenant, runId, req.Approved);
                return Results.Ok(new AgentChatResponse(result));
            });

            g.MapPost("/agents/{id:guid}/changes/{changeId:guid}/approval", async (Guid id, Guid changeId, AgentApprovalRequest req,
                HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f, AgentRuntime runtime) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using (var db = f.Create(tenant))
                    if (!await db.AgentChanges.AnyAsync(c => c.Id == changeId && c.AgentId == id)) return Results.NotFound();
                var result = await runtime.ResolveChangeAsync(tenant, changeId, req.Approved);
                return Results.Ok(new AgentChatResponse(result));
            });

            // ── Descripcion de un pipeline como skill ──
            g.MapGet("/projects/{projectId:guid}/skill-description", async (Guid projectId, HttpContext ctx,
                UserManager<ApplicationUser> um, ITenantDbContextFactory f) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                return await DescriptionAsync(db, projectId) is { } d ? Results.Ok(d) : Results.NotFound();
            });

            g.MapPost("/projects/{projectId:guid}/skill-description/generate", async (Guid projectId, HttpContext ctx,
                UserManager<ApplicationUser> um, ITenantDbContextFactory f, SkillDescriptionService descriptions) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                var error = await descriptions.GenerateAsync(db, projectId, force: true, ctx.RequestAborted);
                if (error is not null) return Results.BadRequest(new { error });
                return Results.Ok(await DescriptionAsync(db, projectId));
            });

            g.MapPut("/projects/{projectId:guid}/skill-description", async (Guid projectId, UpdateSkillDescriptionRequest req,
                HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                var loaded = await SkillDescriptionService.LoadBlueprintAsync(db, projectId);
                if (loaded is null) return Results.NotFound();
                var (project, blueprint) = loaded.Value;
                // Editada a mano: queda al dia respecto al pipeline actual. Si el pipeline
                // cambia, se regenerara automaticamente.
                project.SkillDescription = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim();
                project.SkillDescriptionHash = project.SkillDescription is null ? null : SkillDescriptionService.Hash(blueprint);
                project.SkillDescriptionUpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
                return Results.Ok(await DescriptionAsync(db, projectId));
            });

            // ── Configuracion > Agentes ──
            g.MapGet("/settings/agents", async (HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                return Results.Ok(await SettingsAsync(db));
            });

            g.MapPut("/settings/agents", async (SaveAgentSettingsRequest req, HttpContext ctx, UserManager<ApplicationUser> um,
                ITenantDbContextFactory f) =>
            {
                var tenant = await TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                if (IsHalf(req.DescriptionProvider, req.DescriptionModel) || IsHalf(req.DefaultProvider, req.DefaultModel))
                    return Results.BadRequest(new { error = "Indica proveedor y modelo, o deja ambos vacios para usar el modelo barato por defecto." });
                await using var db = f.Create(tenant);
                await AgentAi.SetSettingAsync(db, AgentSettingKeys.DescriptionProvider, Clean(req.DescriptionProvider));
                await AgentAi.SetSettingAsync(db, AgentSettingKeys.DescriptionModel, Clean(req.DescriptionModel));
                await AgentAi.SetSettingAsync(db, AgentSettingKeys.DefaultAgentProvider, Clean(req.DefaultProvider));
                await AgentAi.SetSettingAsync(db, AgentSettingKeys.DefaultAgentModel, Clean(req.DefaultModel));
                await db.SaveChangesAsync();
                return Results.Ok(await SettingsAsync(db));
            });
        }

        // ─────────────────────────── helpers ───────────────────────────

        internal static async Task<string?> TenantAsync(HttpContext ctx, UserManager<ApplicationUser> um)
        {
            var user = await um.GetUserAsync(ctx.User);
            if (user is null) return null;
            var claims = await um.GetClaimsAsync(user);
            return claims.FirstOrDefault(c => c.Type == "db_name")?.Value;
        }

        private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        private static bool IsHalf(string? a, string? b) => string.IsNullOrWhiteSpace(a) != string.IsNullOrWhiteSpace(b);

        /// <summary>Valida y copia la peticion al agente. Devuelve el error o null.</summary>
        private static async Task<string?> ApplyAsync(UserDbContext db, Agent agent, SaveAgentRequest req, DateTime now)
        {
            if (string.IsNullOrWhiteSpace(req.Name)) return "El nombre es obligatorio.";
            if (IsHalf(req.ModelProvider, req.ModelName)) return "Indica proveedor y modelo, o deja ambos vacios para usar el modelo por defecto.";

            var tz = string.IsNullOrWhiteSpace(req.TimeZone) ? "Europe/Madrid" : req.TimeZone.Trim();
            try { TimeZoneInfo.FindSystemTimeZoneById(tz); }
            catch { return $"Zona horaria desconocida: {tz}."; }

            var cron = Clean(req.WakeCron);
            if (cron is not null)
            {
                try { CronExpression.Parse(cron); }
                catch { return "La expresion cron no es valida (usa 5 campos, p. ej. \"0 9 * * *\")."; }
            }
            if (req.WakeEnabled && cron is null) return "Para que el agente se despierte solo, indica una frecuencia.";

            if (req.MessagingConnectionId is { } connId)
            {
                var conn = await db.MessagingConnections.FirstOrDefaultAsync(c => c.Id == connId);
                if (conn is null || conn.Provider != "telegram") return "Conexion de Telegram invalida.";
                // Un bot por agente: si dos agentes compartieran bot, no se sabria a quien va cada mensaje.
                if (await db.Agents.AnyAsync(a => a.Id != agent.Id && a.MessagingConnectionId == connId))
                    return "Ese bot ya lo usa otro agente. Crea un bot distinto en Telegram (BotFather) para cada agente.";
            }

            agent.Name = req.Name.Trim();
            agent.Role = Clean(req.Role);
            agent.Tasks = Clean(req.Tasks);
            agent.Responsibilities = Clean(req.Responsibilities);
            agent.ExtraInstructions = Clean(req.ExtraInstructions);
            agent.ModelProvider = Clean(req.ModelProvider);
            agent.ModelName = Clean(req.ModelName);
            agent.RequireApproval = req.RequireApproval;
            agent.MessagingConnectionId = req.MessagingConnectionId;
            agent.IsEnabled = req.IsEnabled;

            var scheduleChanged = agent.WakeCron != cron || agent.TimeZone != tz || agent.WakeEnabled != req.WakeEnabled;
            agent.WakeCron = cron;
            agent.TimeZone = tz;
            agent.WakeEnabled = req.WakeEnabled;
            if (scheduleChanged || agent.NextWakeAt is null)
                agent.NextWakeAt = req.WakeEnabled && cron is not null ? SchedulerBackgroundService.ComputeNextRun(cron, tz, now) : null;

            agent.UpdatedAt = now;
            return null;
        }

        private static async Task AfterBotChangeAsync(UserDbContext db, Agent agent, TelegramService telegram,
            AgentBotDirectory bots, IConfiguration cfg)
        {
            bots.Invalidate();
            if (agent.MessagingConnectionId is not { } connId) return;
            var token = await db.MessagingConnections.Where(c => c.Id == connId).Select(c => c.BotToken).FirstOrDefaultAsync();
            // El webhook se registra con ?bot= para que sus updates lleguen al agente.
            if (!string.IsNullOrWhiteSpace(token))
                await telegram.EnsureWebhookAsync(token!, cfg["Telegram:WebhookBaseUrl"] ?? cfg["BaseUrl"]);
        }

        private static async Task<AgentDetailResponse?> DetailAsync(UserDbContext db, Guid id)
        {
            var a = await db.Agents.FirstOrDefaultAsync(x => x.Id == id);
            if (a is null) return null;

            var skills = await db.AgentSkills.Where(s => s.AgentId == id && s.Project.DeletedAt == null)
                .Select(s => new { s.Id, s.ProjectId, s.Project.Name, s.MaxRunsPerDay, s.Project.SkillDescription, s.Project.SkillDescriptionUpdatedAt })
                .ToListAsync();
            var dayStart = AgentBrain.LocalDayStartUtc(DateTime.UtcNow, a.TimeZone);
            var used = await db.AgentSkillRuns
                .Where(r => r.AgentId == id && r.CreatedAt >= dayStart && AgentRunStatus.CountsTowardsQuota.Contains(r.Status))
                .GroupBy(r => r.ProjectId).Select(x => new { x.Key, Count = x.Count() }).ToListAsync();

            var list = new List<AgentSkillResponse>();
            foreach (var s in skills.OrderBy(s => s.Name))
                list.Add(new AgentSkillResponse(s.Id, s.ProjectId, s.Name, s.MaxRunsPerDay,
                    used.FirstOrDefault(u => u.Key == s.ProjectId)?.Count ?? 0,
                    s.SkillDescription, s.SkillDescriptionUpdatedAt,
                    await SkillDescriptionService.IsStaleAsync(db, s.ProjectId)));

            return new AgentDetailResponse(a.Id, a.Name, a.Role, a.Tasks, a.Responsibilities, a.ExtraInstructions,
                a.ModelProvider, a.ModelName, a.RequireApproval, a.MessagingConnectionId, a.WakeEnabled, a.WakeCron,
                a.TimeZone, a.NextWakeAt, a.LastWakeAt, a.IsEnabled, list);
        }

        private static async Task<SkillDescriptionResponse?> DescriptionAsync(UserDbContext db, Guid projectId)
        {
            var p = await db.Projects.Where(x => x.Id == projectId && x.DeletedAt == null)
                .Select(x => new { x.SkillDescription, x.SkillDescriptionUpdatedAt }).FirstOrDefaultAsync();
            if (p is null) return null;
            return new SkillDescriptionResponse(projectId, p.SkillDescription, p.SkillDescriptionUpdatedAt,
                await SkillDescriptionService.IsStaleAsync(db, projectId));
        }

        private static async Task<AgentSettingsResponse> SettingsAsync(UserDbContext db)
        {
            var dp = await AgentAi.GetSettingAsync(db, AgentSettingKeys.DescriptionProvider);
            var dm = await AgentAi.GetSettingAsync(db, AgentSettingKeys.DescriptionModel);
            var ap = await AgentAi.GetSettingAsync(db, AgentSettingKeys.DefaultAgentProvider);
            var am = await AgentAi.GetSettingAsync(db, AgentSettingKeys.DefaultAgentModel);
            var effDesc = await AgentAi.ResolveModelAsync(db, null, null, AgentSettingKeys.DescriptionProvider, AgentSettingKeys.DescriptionModel);
            var effAgent = await AgentAi.ResolveModelAsync(db, null, null, AgentSettingKeys.DefaultAgentProvider, AgentSettingKeys.DefaultAgentModel);
            return new AgentSettingsResponse(dp, dm, ap, am,
                effDesc is null ? null : $"{effDesc.Value.Provider} / {effDesc.Value.Model}",
                effAgent is null ? null : $"{effAgent.Value.Provider} / {effAgent.Value.Model}");
        }
    }
}
