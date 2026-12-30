using Microsoft.EntityFrameworkCore;
using Server.Data;

namespace Server.Services.ProviderAccounts
{
    /// <summary>Comprueba en segundo plano las cuentas de los proveedores a las que ya toca.</summary>
    public class ProviderAccountBackgroundService : BackgroundService
    {
        private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(10);

        private readonly IServiceProvider _sp;
        private readonly ProviderAccountService _accounts;
        private readonly ILogger<ProviderAccountBackgroundService> _log;

        public ProviderAccountBackgroundService(
            IServiceProvider sp, ProviderAccountService accounts, ILogger<ProviderAccountBackgroundService> log)
        {
            _sp = sp;
            _accounts = accounts;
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
                    _log.LogError(ex, "Provider account tick failed");
                }

                await Task.Delay(TickInterval, stoppingToken);
            }
        }

        private async Task TickAsync(CancellationToken ct)
        {
            using var scope = _sp.CreateScope();
            var tenants = await scope.ServiceProvider.GetRequiredService<CoreDbContext>()
                .Accounts.Select(a => a.DbName).ToListAsync(ct);

            foreach (var tenant in tenants)
            {
                try
                {
                    await _accounts.CheckAsync(tenant, onlyDue: true, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log.LogError(ex, "Provider account check failed for tenant {Tenant}", tenant);
                }
            }
        }
    }
}
