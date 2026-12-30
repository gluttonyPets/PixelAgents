using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Ai;
using Server.Services.Usage;

namespace Server.Services.Agents
{
    /// <summary>Claves de <see cref="TenantSetting"/> de la seccion Configuracion &gt; Agentes.</summary>
    public static class AgentSettingKeys
    {
        public const string DescriptionProvider = "agents.description.provider";
        public const string DescriptionModel = "agents.description.model";
        public const string DefaultAgentProvider = "agents.default.provider";
        public const string DefaultAgentModel = "agents.default.model";
    }

    /// <summary>
    /// Llamadas de texto de los agentes y de las descripciones de skills. Resuelve el
    /// modelo (explicito, ajuste del tenant o el barato por defecto de
    /// <see cref="AnalystDefaults"/>) y su API key.
    /// </summary>
    public static class AgentAi
    {
        /// <summary>Las reglas integradas (ASCII, sin marcas...) son para contenido
        /// publicable: aqui estorban (una descripcion exacta tiene que poder decir
        /// "publica en Instagram").</summary>
        private static readonly IReadOnlySet<string> NoBuiltInRules = new HashSet<string>
        {
            BuiltInRules.BehaviorKey, BuiltInRules.FormatKey, BuiltInRules.BrandsKey,
        };

        public static async Task<string?> GetSettingAsync(UserDbContext db, string key, CancellationToken ct = default) =>
            await db.TenantSettings.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);

        public static async Task SetSettingAsync(UserDbContext db, string key, string? value, CancellationToken ct = default)
        {
            var row = await db.TenantSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
            if (row is null)
                db.TenantSettings.Add(new TenantSetting { Key = key, Value = value, UpdatedAt = DateTime.UtcNow });
            else
            {
                row.Value = value;
                row.UpdatedAt = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// Modelo a usar: el explicito si viene completo; si no, el del ajuste indicado;
        /// si tampoco, el barato por defecto segun las API keys del tenant.
        /// </summary>
        public static async Task<(string Provider, string Model)?> ResolveModelAsync(
            UserDbContext db, string? provider, string? model,
            string settingProviderKey, string settingModelKey, CancellationToken ct = default)
        {
            if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(model))
                return (provider!, model!);

            var sp = await GetSettingAsync(db, settingProviderKey, ct);
            var sm = await GetSettingAsync(db, settingModelKey, ct);
            if (!string.IsNullOrWhiteSpace(sp) && !string.IsNullOrWhiteSpace(sm))
                return (sp!, sm!);

            var providersWithKeys = await db.ApiKeys
                .Where(k => k.EncryptedKey != null && k.EncryptedKey != "")
                .Select(k => k.ProviderType)
                .Distinct()
                .ToListAsync(ct);
            return AnalystDefaults.Resolve(providersWithKeys);
        }

        /// <summary>Llama al modelo de texto. Devuelve (texto, error); uno de los dos es null.</summary>
        public static async Task<(string? Text, string? Error)> CompleteAsync(
            UserDbContext db, IAiProviderRegistry registry,
            string providerType, string modelName,
            string systemPrompt, string input, int maxTokens, CancellationToken ct = default)
        {
            var apiKey = await db.ApiKeys
                .Where(k => k.ProviderType == providerType)
                .OrderBy(k => k.CreatedAt)
                .Select(k => k.EncryptedKey)
                .FirstOrDefaultAsync(ct);
            var provider = registry.GetProvider(providerType);
            if (string.IsNullOrEmpty(apiKey) || provider is null)
                return (null, $"No hay API key de {providerType} configurada.");

            var ctx = new AiExecutionContext
            {
                ModuleType = "Text",
                ModelName = modelName,
                ApiKey = apiKey!,
                Input = input,
                SuppressedRuleKeys = NoBuiltInRules,
                Configuration = new()
                {
                    ["systemPrompt"] = systemPrompt,
                    ["maxTokens"] = maxTokens,
                },
                CancellationToken = ct,
            };

            using var usage = AiUsageScope.Begin(db, AiUsageSource.Agent);
            try
            {
                var result = await provider.ExecuteAsync(ctx);
                if (!result.Success || string.IsNullOrWhiteSpace(result.TextOutput))
                    return (null, result.Error ?? "El modelo no devolvio respuesta.");
                return (result.TextOutput!.Trim(), null);
            }
            catch (Exception ex)
            {
                return (null, ex.Message);
            }
        }

        /// <summary>Recorta un JSON de una respuesta que puede venir con ``` o texto alrededor.</summary>
        public static string? ExtractJsonObject(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var cleaned = raw.Trim();
            if (cleaned.StartsWith("```"))
            {
                var nl = cleaned.IndexOf('\n');
                if (nl >= 0) cleaned = cleaned[(nl + 1)..];
                var fence = cleaned.LastIndexOf("```", StringComparison.Ordinal);
                if (fence >= 0) cleaned = cleaned[..fence];
            }
            var start = cleaned.IndexOf('{');
            var end = cleaned.LastIndexOf('}');
            if (start < 0 || end <= start) return null;
            return cleaned.Substring(start, end - start + 1);
        }
    }
}
