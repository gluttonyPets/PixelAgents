using Microsoft.EntityFrameworkCore;
using Npgsql;
using Server.Data;
using Server.Models;
using Server.Services.Ai;

namespace Server.Services.Scheduler
{
    /// <summary>
    /// Vigila las colas de los pipelines con motor de tematicas y pide mas en cuanto una se
    /// queda vacia, la haya gastado la programacion, el usuario o Telegram. Va aparte del
    /// scheduler porque el motor puede tardar minutos y no debe retrasar las ejecuciones.
    /// </summary>
    public class ThemeEngineBackgroundService : BackgroundService
    {
        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

        private readonly IServiceProvider _sp;
        private readonly ILogger<ThemeEngineBackgroundService> _log;

        public ThemeEngineBackgroundService(IServiceProvider sp, ILogger<ThemeEngineBackgroundService> log)
        {
            _sp = sp;
            _log = log;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _log.LogError(ex, "Theme engine tick failed");
                }

                await Task.Delay(CheckInterval, stoppingToken);
            }
        }

        private async Task TickAsync(CancellationToken ct)
        {
            using var scope = _sp.CreateScope();
            var tenants = await scope.ServiceProvider.GetRequiredService<CoreDbContext>()
                .Accounts.Select(a => a.DbName).ToListAsync(ct);
            var factory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();

            foreach (var tenant in tenants)
            {
                try
                {
                    await using var db = factory.Create(tenant);
                    foreach (var engine in await LoadDueAsync(db, DateTime.UtcNow, ct))
                    {
                        if (!await TryClaimAsync(db, engine, ct)) continue;

                        using var runScope = _sp.CreateScope();
                        await runScope.ServiceProvider.GetRequiredService<ThemeEngineService>()
                            .RequestAsync(engine.ProjectId, tenant, onlyIfEmpty: true, ct);
                    }
                }
                catch (PostgresException ex) when (ex.SqlState == "42P01")
                {
                    // La tabla aun no existe para este tenant.
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log.LogError(ex, "Theme engine error for tenant {Tenant}", tenant);
                }
            }
        }

        /// <summary>Motores automaticos cuya cola esta vacia y a los que ya toca volver a pedir.</summary>
        public static Task<List<ThemeEngine>> LoadDueAsync(UserDbContext db, DateTime now, CancellationToken ct = default) =>
            db.ThemeEngines.AsNoTracking()
                .Where(e => e.AutoRefill
                    && (e.NextAttemptAt == null || e.NextAttemptAt <= now)
                    && db.Projects.Any(p => p.Id == e.ProjectId && p.DeletedAt == null)
                    && !db.PlannedPrompts.Any(p => p.ProjectId == e.ProjectId && p.Status == PlannedPromptStatus.Pending))
                .ToListAsync(ct);

        /// <summary>
        /// Reserva la peticion con un UPDATE condicional: con dos instancias (despliegue solapado)
        /// solo una la gana. Si el proceso muere a medias, se reintenta al cumplirse el plazo.
        /// </summary>
        private static async Task<bool> TryClaimAsync(UserDbContext db, ThemeEngine engine, CancellationToken ct)
        {
            var previous = engine.NextAttemptAt;
            var next = DateTime.UtcNow + ThemeEngineService.RetryDelay;
            return await db.ThemeEngines
                .Where(e => e.ProjectId == engine.ProjectId && e.NextAttemptAt == previous)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.NextAttemptAt, next), ct) == 1;
        }
    }
}
