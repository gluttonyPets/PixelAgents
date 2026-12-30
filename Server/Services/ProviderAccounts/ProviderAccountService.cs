using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;

namespace Server.Services.ProviderAccounts
{
    /// <summary>Guarda el estado de las cuentas y lo mantiene al dia (docs/SALDO_PROVEEDORES.md).</summary>
    public class ProviderAccountService
    {
        public const string ApiKeySource = "ApiKey";
        public const string SocialSource = "Social";

        /// <summary>Cada cuanto se vuelve a preguntar por una cuenta sana.</summary>
        public static readonly TimeSpan HealthyInterval = TimeSpan.FromHours(3);

        /// <summary>Con un aviso abierto se mira antes, para quitarlo pronto tras recargar saldo.</summary>
        public static readonly TimeSpan AlertInterval = TimeSpan.FromMinutes(30);

        private const int SpendDays = 30;

        private readonly ITenantDbContextFactory _factory;
        private readonly ProviderAccountChecker _checker;
        private readonly ILogger<ProviderAccountService> _log;

        public ProviderAccountService(
            ITenantDbContextFactory factory, ProviderAccountChecker checker, ILogger<ProviderAccountService> log)
        {
            _factory = factory;
            _checker = checker;
            _log = log;
        }

        private sealed record Source(Guid Id, string Type, string Name, string Provider, string Key);

        /// <summary>Todas las credenciales comprobables, con su ultimo estado y el gasto estimado.</summary>
        public static async Task<List<ProviderAccountResponse>> ListAsync(UserDbContext db, CancellationToken ct = default)
        {
            var sources = await LoadSourcesAsync(db, ct);
            var statuses = await db.ProviderAccountStatuses.AsNoTracking().ToDictionaryAsync(s => s.SourceId, ct);

            var since = DateTime.UtcNow.AddDays(-SpendDays);
            var spend = await db.AiUsageRecords
                .Where(r => r.CreatedAt >= since && r.ApiKeyId != null)
                .GroupBy(r => r.ApiKeyId!.Value)
                .Select(g => new { g.Key, Total = g.Sum(r => r.Cost) })
                .ToDictionaryAsync(x => x.Key, x => x.Total, ct);

            // Solo hace falta saber quien usa cada cuenta si hay alguna con problemas.
            var scheduled = statuses.Values.Any(s => ProviderAccountState.IsAlert(s.State))
                ? await ScheduledAccounts.LoadAsync(db, ct) : [];

            return sources.Select(s =>
            {
                var status = statuses.GetValueOrDefault(s.Id);
                var uses = ProviderAccountState.IsAlert(status?.State) ? scheduled.GetValueOrDefault(s.Id) ?? [] : [];
                return new ProviderAccountResponse(s.Id, s.Type, s.Name, s.Provider,
                    status?.State, ProviderAccountState.Blocks(status?.State) && uses.Count > 0, status?.Message,
                    status?.Remaining, status?.Limit, status?.Unit, status?.Plan, status?.RenewsAt, status?.CheckedAt,
                    s.Type == ApiKeySource ? spend.GetValueOrDefault(s.Id) : null, uses);
            }).ToList();
        }

        /// <summary>Comprueba las cuentas del tenant: todas, o solo las que ya toca.</summary>
        public async Task CheckAsync(string tenant, bool onlyDue, CancellationToken ct = default)
        {
            await using var db = _factory.Create(tenant);
            var sources = await LoadSourcesAsync(db, ct);
            var statuses = await db.ProviderAccountStatuses.ToDictionaryAsync(s => s.SourceId, ct);
            var now = DateTime.UtcNow;

            // Estados de credenciales que ya no existen.
            db.ProviderAccountStatuses.RemoveRange(statuses.Values.Where(s => sources.All(x => x.Id != s.SourceId)));

            if (onlyDue)
                sources = sources.Where(s => IsDue(statuses.GetValueOrDefault(s.Id), now)).ToList();

            // Varias conexiones pueden compartir token: se pregunta una vez por clave.
            var results = await Task.WhenAll(sources.GroupBy(s => (s.Provider, s.Key)).Select(async group =>
                (Sources: group.ToList(), Check: await _checker.CheckAsync(group.Key.Provider, group.Key.Key, ct))));

            foreach (var (items, check) in results)
                foreach (var source in items)
                    Apply(db, statuses.GetValueOrDefault(source.Id), source.Id, check);

            await SaveAsync(db, ct);
        }

        /// <summary>
        /// Avisa en el momento si una ejecucion ha fallado por la cuenta, sin esperar a la
        /// siguiente comprobacion. Nunca lanza: el fallo del pipeline ya esta registrado.
        /// </summary>
        public async Task ReportFailureAsync(string tenant, Guid? sourceId, string provider, string? error)
        {
            if (sourceId is not { } id || !ProviderAccountChecker.Supports(provider)
                || ProviderErrorClassifier.Classify(error) is not { } state) return;
            try
            {
                await using var db = _factory.Create(tenant);
                var current = await db.ProviderAccountStatuses.FindAsync(id);
                Apply(db, current, id, new AccountCheck(state, ProviderAccountChecker.AlertMessage(provider, state))
                {
                    // El error no trae saldo: se conserva el ultimo conocido.
                    Remaining = current?.Remaining, Limit = current?.Limit, Unit = current?.Unit,
                    Plan = current?.Plan, RenewsAt = current?.RenewsAt,
                });
                await SaveAsync(db, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "No se pudo guardar el aviso de cuenta de {Provider}", provider);
            }
        }

        /// <summary>Al cambiar la clave, lo que se sabia de la anterior deja de valer.</summary>
        public static async Task ForgetAsync(UserDbContext db, Guid sourceId)
        {
            if (await db.ProviderAccountStatuses.FindAsync(sourceId) is { } status)
                db.ProviderAccountStatuses.Remove(status);
        }

        public static bool IsDue(ProviderAccountStatus? status, DateTime now) =>
            status is null
            || now - status.CheckedAt >= (ProviderAccountState.IsAlert(status.State) ? AlertInterval : HealthyInterval);

        private static void Apply(UserDbContext db, ProviderAccountStatus? current, Guid sourceId, AccountCheck check)
        {
            var status = current;
            if (status is null)
            {
                status = new ProviderAccountStatus { SourceId = sourceId };
                db.ProviderAccountStatuses.Add(status);
            }
            status.CheckedAt = DateTime.UtcNow;

            // Un corte de red no arregla la cuenta: el aviso sigue hasta una respuesta clara.
            if (check.State == ProviderAccountState.Unknown && ProviderAccountState.IsAlert(status.State)) return;

            status.State = check.State;
            status.Message = check.Message;
            status.Remaining = check.Remaining;
            status.Limit = check.Limit;
            status.Unit = check.Unit;
            status.Plan = check.Plan;
            status.RenewsAt = check.RenewsAt;
        }

        private async Task SaveAsync(UserDbContext db, CancellationToken ct)
        {
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex)
            {
                // Otra comprobacion ha escrito las mismas filas a la vez; la suya vale igual.
                _log.LogInformation(ex, "Estado de cuentas ya actualizado por otra comprobacion");
            }
        }

        private static async Task<List<Source>> LoadSourcesAsync(UserDbContext db, CancellationToken ct)
        {
            var keys = await db.ApiKeys.AsNoTracking().OrderBy(k => k.Name)
                .Select(k => new Source(k.Id, ApiKeySource, k.Name, k.ProviderType, k.EncryptedKey)).ToListAsync(ct);
            var social = await db.SocialConnections.AsNoTracking().OrderBy(c => c.Name)
                .Select(c => new Source(c.Id, SocialSource, c.Name, ProviderAccountChecker.Buffer, c.ApiKey)).ToListAsync(ct);
            return keys.Where(k => ProviderAccountChecker.Supports(k.Provider)).Concat(social).ToList();
        }
    }
}
