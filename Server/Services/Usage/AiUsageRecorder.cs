using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Server.Models;
using Server.Services.Ai;

namespace Server.Services.Usage
{
    /// <summary>Guarda cada llamada a un proveedor de IA (docs/USO_Y_COSTES.md).</summary>
    public class AiUsageRecorder
    {
        private readonly ITenantDbContextFactory _factory;
        private readonly ILogger<AiUsageRecorder> _log;

        public AiUsageRecorder(ITenantDbContextFactory factory, ILogger<AiUsageRecorder> log)
        {
            _factory = factory;
            _log = log;
        }

        /// <summary>
        /// Apunta la llamada en el <see cref="AiUsageScope"/> abierto. Nunca lanza: perder un
        /// apunte es mejor que perder un resultado que ya se ha pagado.
        /// </summary>
        public async Task RecordAsync(string provider, string model, string kind, string? apiKey, AiResult result)
        {
            if (AiUsageScope.Current is not { } scope) return;
            try
            {
                await using var db = _factory.Create(scope.Tenant);
                var keyId = await db.ApiKeys
                    .Where(k => k.ProviderType == provider && k.EncryptedKey == apiKey)
                    .OrderBy(k => k.CreatedAt).Select(k => (Guid?)k.Id).FirstOrDefaultAsync();
                db.AiUsageRecords.Add(Build(scope, provider, model, kind, keyId, result));
                await db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "No se pudo registrar el uso de {Provider}/{Model}", provider, model);
            }
        }

        private static AiUsageRecord Build(
            AiUsageScope scope, string provider, string model, string kind, Guid? keyId, AiResult result) => new()
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            Provider = provider,
            ModelName = model,
            Kind = kind,
            Source = scope.Source,
            ApiKeyId = keyId,
            ProjectId = scope.ProjectId,
            ExecutionId = scope.ExecutionId,
            Success = result.Success,
            InputTokens = (long)Number(result, "inputTokens"),
            OutputTokens = (long)Number(result, "outputTokens"),
            CachedInputTokens = (long)Number(result, "cachedInputTokens"),
            Images = result.Success && kind == "Image" ? 1 + (result.AdditionalFiles?.Count ?? 0) : 0,
            Characters = (long)Number(result, "characters"),
            VideoSeconds = Number(result, "durationSeconds"),
            WebSearches = (int)(Number(result, "webSearchRequests") + Number(result, "webSearchQueries")),
            Cost = result.EstimatedCost,
        };

        private static decimal Number(AiResult result, string key) =>
            result.Metadata.TryGetValue(key, out var raw)
            && decimal.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var value) ? value : 0m;
    }

    /// <summary>
    /// Proveedor que apunta el uso de cada llamada. Lo pone el registro alrededor de todos, asi
    /// un modulo o asistente nuevo queda contado sin tener que acordarse.
    /// </summary>
    public class UsageRecordingProvider : IAiProvider
    {
        private readonly IAiProvider _inner;
        private readonly AiUsageRecorder _recorder;

        public UsageRecordingProvider(IAiProvider inner, AiUsageRecorder recorder)
        {
            _inner = inner;
            _recorder = recorder;
        }

        public string ProviderType => _inner.ProviderType;
        public IEnumerable<string> SupportedModuleTypes => _inner.SupportedModuleTypes;

        public async Task<AiResult> ExecuteAsync(AiExecutionContext context)
        {
            AiResult result;
            try
            {
                result = await _inner.ExecuteAsync(context);
            }
            catch (Exception ex) when (!context.CancellationToken.IsCancellationRequested)
            {
                await RecordAsync(context, AiResult.Fail(ex.Message));
                throw;
            }
            await RecordAsync(context, result);
            return result;
        }

        private Task RecordAsync(AiExecutionContext context, AiResult result) =>
            _recorder.RecordAsync(ProviderType, context.ModelName, context.ModuleType, context.ApiKey, result);
    }
}
