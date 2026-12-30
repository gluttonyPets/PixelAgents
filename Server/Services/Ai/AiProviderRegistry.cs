using Server.Services.Usage;

namespace Server.Services.Ai
{
    public class AiProviderRegistry : IAiProviderRegistry
    {
        private readonly Dictionary<string, IAiProvider> _providers;

        /// <param name="recorder">Apunta el uso de cada llamada. Sin el (tests) no se registra.</param>
        public AiProviderRegistry(IEnumerable<IAiProvider> providers, AiUsageRecorder? recorder = null)
        {
            _providers = providers.ToDictionary(
                p => p.ProviderType,
                p => recorder is null ? p : new UsageRecordingProvider(p, recorder),
                StringComparer.OrdinalIgnoreCase);
        }

        public IAiProvider? GetProvider(string providerType)
        {
            _providers.TryGetValue(providerType, out var provider);
            return provider;
        }

        public IEnumerable<string> AvailableProviders => _providers.Keys;
    }
}
