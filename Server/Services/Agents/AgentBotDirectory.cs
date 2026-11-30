using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Server.Data;

namespace Server.Services.Agents
{
    /// <summary>Bot de Telegram que pertenece a un agente.</summary>
    public sealed record AgentBot(string TenantDbName, Guid AgentId, string BotToken, string ChatId);

    /// <summary>
    /// Sabe que bots de Telegram son de un agente, para enrutar sus mensajes al agente en
    /// vez de al flujo de interacciones de los pipelines. Recorre los tenants y cachea el
    /// resultado unos segundos.
    /// </summary>
    public class AgentBotDirectory
    {
        private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<AgentBotDirectory> _log;
        private readonly SemaphoreSlim _refresh = new(1, 1);
        private Dictionary<string, AgentBot> _byToken = new();
        private DateTime _loadedAt = DateTime.MinValue;

        public AgentBotDirectory(IServiceScopeFactory scopes, ILogger<AgentBotDirectory> log)
        {
            _scopes = scopes;
            _log = log;
        }

        /// <summary>Identificador del bot que viaja en la URL del webhook: no expone el token.</summary>
        public static string TokenId(string botToken) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(botToken)))[..16].ToLowerInvariant();

        public void Invalidate() => _loadedAt = DateTime.MinValue;

        public async Task<AgentBot?> FindByTokenAsync(string? botToken)
        {
            if (string.IsNullOrWhiteSpace(botToken)) return null;
            var map = await GetAsync();
            return map.GetValueOrDefault(botToken);
        }

        public async Task<AgentBot?> FindByTokenIdAsync(string? tokenId)
        {
            if (string.IsNullOrWhiteSpace(tokenId)) return null;
            var map = await GetAsync();
            return map.Values.FirstOrDefault(b => TokenId(b.BotToken) == tokenId);
        }

        private async Task<Dictionary<string, AgentBot>> GetAsync()
        {
            if (DateTime.UtcNow - _loadedAt < Ttl) return _byToken;
            await _refresh.WaitAsync();
            try
            {
                if (DateTime.UtcNow - _loadedAt < Ttl) return _byToken;
                var map = new Dictionary<string, AgentBot>();
                using var scope = _scopes.CreateScope();
                var coreDb = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
                var factory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
                var tenants = await coreDb.Accounts.Select(a => a.DbName).Where(d => d != null && d != "").Distinct().ToListAsync();
                foreach (var tenant in tenants)
                {
                    try
                    {
                        await using var db = factory.Create(tenant!);
                        var bots = await db.Agents
                            .Where(a => a.IsEnabled && a.MessagingConnection != null)
                            .Select(a => new { a.Id, a.MessagingConnection!.BotToken, a.MessagingConnection.ChatId })
                            .ToListAsync();
                        foreach (var b in bots)
                            if (!string.IsNullOrWhiteSpace(b.BotToken))
                                map.TryAdd(b.BotToken, new AgentBot(tenant!, b.Id, b.BotToken, b.ChatId));
                    }
                    catch { /* tenant sin tabla de agentes todavia */ }
                }
                _byToken = map;
                _loadedAt = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "[AgentBots] No se pudo cargar el directorio de bots de agentes");
            }
            finally
            {
                _refresh.Release();
            }
            return _byToken;
        }
    }
}
