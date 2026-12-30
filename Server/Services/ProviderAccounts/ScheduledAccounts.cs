using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Ai;
using Server.Services.Ai.Handlers;

namespace Server.Services.ProviderAccounts
{
    /// <summary>
    /// Que credenciales va a necesitar la proxima ejecucion de cada pipeline programado. Solo
    /// esas avisan: una clave caducada que nadie va a usar no es un problema.
    /// </summary>
    public static class ScheduledAccounts
    {
        private sealed record Module(Guid ProjectId, Guid? SubProjectId, Guid? ApiKeyId, string ModuleType,
            string? ModuleConfig, string? NodeConfig);

        /// <summary>Por credencial, los pipelines programados que la usan, el mas proximo primero.</summary>
        public static async Task<Dictionary<Guid, List<ScheduledUse>>> LoadAsync(UserDbContext db, CancellationToken ct = default)
        {
            var schedules = await db.ProjectSchedules.AsNoTracking()
                .Where(s => s.IsEnabled && s.NextRunAt != null && s.Project.DeletedAt == null)
                .OrderBy(s => s.NextRunAt)
                .Select(s => new { s.ProjectId, s.Project.Name, s.NextRunAt, s.UsePromptQueue, s.AutoPlanTopics })
                .ToListAsync(ct);
            var result = new Dictionary<Guid, List<ScheduledUse>>();
            if (schedules.Count == 0) return result;

            var engines = await db.ThemeEngines.AsNoTracking().ToDictionaryAsync(e => e.ProjectId, ct);
            var projects = await db.Projects.AsNoTracking().Where(p => p.DeletedAt == null)
                .Select(p => new
                {
                    p.Id, p.InstagramConnectionId, p.TikTokConnectionId, p.PinterestConnectionId, p.ThreadsConnectionId,
                }).ToDictionaryAsync(p => p.Id, ct);
            var modules = (await db.ProjectModules.AsNoTracking().Where(m => m.IsActive)
                    .Select(m => new Module(m.ProjectId, m.SubProjectId, m.AiModule.ApiKeyId, m.AiModule.ModuleType,
                        m.AiModule.Configuration, m.Configuration)).ToListAsync(ct))
                .ToLookup(m => m.ProjectId);
            var keys = await db.ApiKeys.AsNoTracking().OrderBy(k => k.CreatedAt)
                .Select(k => new { k.Id, k.ProviderType }).ToListAsync(ct);

            // Sin clave propia, el planificador y el condicional usan la mas antigua del proveedor.
            Guid? DefaultKey(string? provider) => keys.FirstOrDefault(k => k.ProviderType == provider)?.Id;

            foreach (var schedule in schedules)
            {
                var needed = new HashSet<Guid>();
                void Need(Guid? id) { if (id is { } value) needed.Add(value); }

                var pending = new Queue<Guid>([schedule.ProjectId]);
                var visited = new HashSet<Guid>();

                // Las tematicas las pone el motor o, sin el, el planificador.
                if (schedule.UsePromptQueue)
                {
                    if (engines.TryGetValue(schedule.ProjectId, out var engine))
                    {
                        if (engine.AutoRefill) pending.Enqueue(engine.EngineProjectId);
                    }
                    else if (schedule.AutoPlanTopics)
                        Need(DefaultKey(ModelCatalog.Find(PromptPlannerService.AutoModel)?.Provider));
                }

                while (pending.TryDequeue(out var projectId))
                {
                    if (!visited.Add(projectId) || !projects.TryGetValue(projectId, out var project)) continue;
                    foreach (var module in modules[projectId])
                    {
                        var config = GraphPipelineExecutor.MergeConfiguration(module.ModuleConfig, module.NodeConfig);
                        if (GraphPipelineExecutor.IsSkipped(config)) continue;

                        Need(module.ApiKeyId);
                        if (module.SubProjectId is { } child) pending.Enqueue(child);

                        if (module.ModuleType == ConditionalBranching.ModuleType
                            && ConditionalModuleHandler.NeedsAi(Text(config, "condition"), Text(config, "conditionMode")))
                        {
                            var provider = Text(config, "conditionProvider").Trim();
                            Need(DefaultKey(provider.Length > 0 && Text(config, "conditionModel").Trim().Length > 0
                                ? provider
                                : AnalystDefaults.Resolve(keys.Select(k => k.ProviderType))?.Provider));
                        }

                        if (module.ModuleType is not ("Publish" or SocialStatsModuleHandler.Type)) continue;
                        var platform = module.ModuleType == "Publish"
                            ? GraphPipelineExecutor.PublishPlatform(Text(config, "provider")) : null;
                        if (platform is null or "instagram") Need(project.InstagramConnectionId);
                        if (platform is null or "tiktok") Need(project.TikTokConnectionId);
                        if (platform is null or "pinterest") Need(project.PinterestConnectionId);
                        if (platform is null or "threads") Need(project.ThreadsConnectionId);
                    }
                }

                foreach (var id in needed)
                {
                    if (!result.TryGetValue(id, out var uses)) result[id] = uses = [];
                    uses.Add(new ScheduledUse(schedule.ProjectId, schedule.Name, schedule.NextRunAt!.Value));
                }
            }
            return result;
        }

        private static string Text(Dictionary<string, object> config, string key) =>
            config.TryGetValue(key, out var value) ? value?.ToString() ?? "" : "";
    }
}
