using Microsoft.EntityFrameworkCore;
using Npgsql;
using Server.Data;
using Server.Services.Scheduler;

namespace Server.Services.Agents
{
    /// <summary>
    /// Despierta a los agentes segun su cron (<see cref="Server.Models.Agent.WakeCron"/>) y les
    /// hace contar el resultado de las skills que terminan despues de una pausa.
    /// Igual que el scheduler de pipelines: reclama el despertar avanzando NextWakeAt con
    /// un UPDATE condicional, para que dos instancias no despierten al mismo agente dos veces.
    /// </summary>
    public class AgentSchedulerBackgroundService : BackgroundService
    {
        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
        private readonly IServiceProvider _sp;
        private readonly AgentRuntime _runtime;
        private readonly ILogger<AgentSchedulerBackgroundService> _log;

        public AgentSchedulerBackgroundService(IServiceProvider sp, AgentRuntime runtime,
            ILogger<AgentSchedulerBackgroundService> log)
        {
            _sp = sp;
            _runtime = runtime;
            _log = log;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await TickAsync(stoppingToken); }
                catch (Exception ex) { _log.LogError(ex, "[AgentScheduler] Tick fallido"); }
                await Task.Delay(CheckInterval, stoppingToken);
            }
        }

        private async Task TickAsync(CancellationToken ct)
        {
            using var scope = _sp.CreateScope();
            var coreDb = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var factory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
            var tenants = await coreDb.Accounts.Select(a => a.DbName).Where(d => d != null && d != "").ToListAsync(ct);

            foreach (var dbName in tenants)
            {
                try { await ProcessTenantAsync(factory, dbName!, ct); }
                catch (PostgresException ex) when (ex.SqlState == "42P01") { /* tenant sin tablas de agentes aun */ }
                catch (Exception ex) { _log.LogError(ex, "[AgentScheduler] Error en tenant {Tenant}", dbName); }
            }
        }

        private async Task ProcessTenantAsync(ITenantDbContextFactory factory, string dbName, CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            await using var db = factory.Create(dbName);
            var due = await db.Agents
                .Where(a => a.IsEnabled && a.WakeEnabled && a.WakeCron != null && a.NextWakeAt != null && a.NextWakeAt <= now)
                .Select(a => new { a.Id, a.Name, a.WakeCron, a.TimeZone, a.NextWakeAt })
                .ToListAsync(ct);

            foreach (var agentId in await AgentRuntime.AgentsWithResultsAsync(db, ct))
                _ = Task.Run(async () =>
                {
                    try { await _runtime.ReportResultsAsync(dbName, agentId); }
                    catch (Exception ex) { _log.LogError(ex, "[AgentScheduler] Fallo al contar resultados del agente {AgentId}", agentId); }
                });

            foreach (var a in due)
            {
                // Tras una caida larga no se recuperan todos los despertares perdidos: uno y al dia.
                var next = SchedulerBackgroundService.ComputeNextRun(a.WakeCron!, a.TimeZone, now);
                var claimed = await db.Agents
                    .Where(x => x.Id == a.Id && x.NextWakeAt == a.NextWakeAt)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextWakeAt, next), ct);
                if (claimed == 0) continue;

                _log.LogInformation("[AgentScheduler] Despertando a {Agent} ({Tenant})", a.Name, dbName);
                _ = Task.Run(async () =>
                {
                    try { await _runtime.WakeAsync(dbName, a.Id); }
                    catch (Exception ex) { _log.LogError(ex, "[AgentScheduler] Fallo al despertar a {Agent}", a.Name); }
                });
            }
        }
    }
}
