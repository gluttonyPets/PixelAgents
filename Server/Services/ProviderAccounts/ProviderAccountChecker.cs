using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Server.Models;
using Server.Services.Instagram;

namespace Server.Services.ProviderAccounts
{
    public sealed record AccountCheck(string State, string? Message = null)
    {
        public long? Remaining { get; init; }
        public long? Limit { get; init; }
        public string? Unit { get; init; }
        public string? Plan { get; init; }
        public DateTime? RenewsAt { get; init; }
    }

    /// <summary>
    /// Pregunta a cada proveedor por el estado de la cuenta. ElevenLabs y Leonardo dan
    /// el saldo. OpenAI, Anthropic, Gemini y xAI no lo exponen con una API key normal y
    /// solo rechazan las llamadas que cuestan dinero, asi que se les hace la mas barata
    /// posible (un token). Los mensajes son propios: el cuerpo de error del proveedor
    /// puede llevar un trozo de la clave.
    /// </summary>
    public class ProviderAccountChecker
    {
        public const string Buffer = "Buffer";

        /// <summary>Por debajo de esta parte del limite se avisa de que queda poco.</summary>
        public const double LowRatio = 0.10;

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
        private static readonly HashSet<string> Supported =
            ["OpenAI", "Anthropic", "Google", "xAI", "ElevenLabs", "LeonardoAI", Buffer];

        private readonly IHttpClientFactory _http;

        public ProviderAccountChecker(IHttpClientFactory http) => _http = http;

        public static bool Supports(string provider) => Supported.Contains(provider);

        public async Task<AccountCheck> CheckAsync(string provider, string apiKey, CancellationToken ct = default)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            var key = apiKey.Trim();
            try
            {
                return provider switch
                {
                    "OpenAI" => await ProbeAsync(provider, Post("https://api.openai.com/v1/embeddings",
                        new { model = "text-embedding-3-small", input = "hi" }, Bearer(key)), timeout.Token),
                    "Anthropic" => await ProbeAsync(provider, Post("https://api.anthropic.com/v1/messages",
                        new { model = "claude-haiku-4-5-20251001", max_tokens = 1, messages = new[] { new { role = "user", content = "hi" } } },
                        ("x-api-key", key), ("anthropic-version", "2023-06-01")), timeout.Token),
                    "Google" => await ProbeAsync(provider, Post(
                        "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent",
                        new
                        {
                            contents = new[] { new { parts = new[] { new { text = "hi" } } } },
                            generationConfig = new { maxOutputTokens = 1, thinkingConfig = new { thinkingBudget = 0 } },
                        },
                        ("x-goog-api-key", key)), timeout.Token),
                    "xAI" => await CheckXaiAsync(key, timeout.Token),
                    "ElevenLabs" => await CheckElevenLabsAsync(key, timeout.Token),
                    "LeonardoAI" => await CheckLeonardoAsync(key, timeout.Token),
                    Buffer => await ProbeAsync(provider, Post("https://api.buffer.com",
                        new { query = "query { account { id } }" }, Bearer(BufferService.NormalizeApiKey(key))), timeout.Token),
                    _ => new AccountCheck(ProviderAccountState.Unknown, "Este proveedor no se puede comprobar"),
                };
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return new AccountCheck(ProviderAccountState.Unknown, $"No se pudo consultar {provider}");
            }
        }

        /// <summary>Texto del aviso para un estado de alerta.</summary>
        public static string AlertMessage(string provider, string state) => state switch
        {
            ProviderAccountState.Depleted => $"Sin saldo en {provider}, o limite de gasto alcanzado",
            ProviderAccountState.Expired when provider == Buffer => "El token de Buffer no es valido o ha caducado",
            _ => $"La clave de {provider} no es valida, ha caducado o su cuenta esta deshabilitada",
        };

        private async Task<AccountCheck> ProbeAsync(string provider, HttpRequestMessage request, CancellationToken ct)
        {
            var (status, body) = await SendAsync(request, ct);
            return Failure(provider, status, body) ?? new AccountCheck(ProviderAccountState.Ok);
        }

        private async Task<AccountCheck> CheckXaiAsync(string key, CancellationToken ct)
        {
            var (status, body) = await SendAsync(Get("https://api.x.ai/v1/api-key", Bearer(key)), ct);
            if (Failure("xAI", status, body) is { } failure) return failure;

            using var doc = JsonDocument.Parse(body);
            if (new[] { "team_blocked", "api_key_blocked", "api_key_disabled" }
                .Any(p => doc.RootElement.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True))
                return new AccountCheck(ProviderAccountState.Expired, "La clave o el equipo de xAI estan bloqueados");

            // La clave esta activa: solo falta saber si hay saldo para una llamada de pago.
            return await ProbeAsync("xAI", Post("https://api.x.ai/v1/chat/completions",
                new { model = "grok-4-1-fast-non-reasoning", max_tokens = 1, messages = new[] { new { role = "user", content = "hi" } } },
                Bearer(key)), ct);
        }

        private async Task<AccountCheck> CheckElevenLabsAsync(string key, CancellationToken ct)
        {
            var (status, body) = await SendAsync(
                Get("https://api.elevenlabs.io/v1/user/subscription", ("xi-api-key", key)), ct);
            return Failure("ElevenLabs", status, body) ?? ParseElevenLabs(body);
        }

        private async Task<AccountCheck> CheckLeonardoAsync(string key, CancellationToken ct)
        {
            var (status, body) = await SendAsync(Get("https://cloud.leonardo.ai/api/rest/v1/me", Bearer(key)), ct);
            return Failure("LeonardoAI", status, body) ?? ParseLeonardo(body);
        }

        public static AccountCheck ParseElevenLabs(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var limit = Long(root, "character_limit") ?? 0;
            var remaining = Math.Max(0, limit - (Long(root, "character_count") ?? 0));
            var status = Text(root, "status") ?? "active";

            // Con pago por uso activado el plan se puede agotar sin que deje de funcionar.
            var overage = root.TryGetProperty("max_credit_limit_extension", out var ext)
                && (ext.ValueKind == JsonValueKind.String || (ext.ValueKind == JsonValueKind.Number && ext.GetInt64() > 0));

            var (state, message) = (ProviderAccountState.Ok, (string?)null);
            if (status is not ("active" or "trialing" or "free"))
                (state, message) = (ProviderAccountState.Expired, status is "past_due" or "incomplete"
                    ? "La suscripcion de ElevenLabs tiene un pago pendiente"
                    : "La suscripcion de ElevenLabs no esta activa");
            else if (!overage && remaining <= 0)
                (state, message) = (ProviderAccountState.Depleted, "Sin creditos en ElevenLabs hasta la renovacion");
            else if (!overage && remaining < limit * LowRatio)
                (state, message) = (ProviderAccountState.Low, "Quedan pocos creditos en ElevenLabs");

            return new AccountCheck(state, message)
            {
                Remaining = remaining,
                Limit = limit,
                Unit = "creditos",
                Plan = Text(root, "tier"),
                RenewsAt = Long(root, "next_character_count_reset_unix") is { } unix
                    ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime : null,
            };
        }

        public static AccountCheck ParseLeonardo(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("user_details", out var details)
                || details.ValueKind != JsonValueKind.Array || details.GetArrayLength() == 0)
                return new AccountCheck(ProviderAccountState.Ok);

            // Los "subscriptionTokens" son los del plan web y no sirven para la API.
            var user = details[0];
            var plan = Long(user, "apiSubscriptionTokens");
            var paid = Long(user, "apiPaidTokens");
            if (plan is null && paid is null) return new AccountCheck(ProviderAccountState.Ok);

            var remaining = (plan ?? 0) + (paid ?? 0);
            var depleted = remaining <= 0;
            return new AccountCheck(
                depleted ? ProviderAccountState.Depleted : ProviderAccountState.Ok,
                depleted ? "Sin tokens de API en Leonardo AI" : null)
            {
                Remaining = remaining,
                Unit = "tokens",
                RenewsAt = DateTimeOffset.TryParse(Text(user, "apiPlanTokenRenewalDate"),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var renews) ? renews.UtcDateTime : null,
            };
        }

        /// <summary>null si la respuesta es correcta.</summary>
        private static AccountCheck? Failure(string provider, HttpStatusCode status, string body)
        {
            var state = ProviderErrorClassifier.Classify(body);
            // GraphQL (Buffer) puede devolver el error de autenticacion con un 200.
            if ((int)status < 300 && (provider != Buffer || state is null)) return null;

            if (state is null && !ProviderErrorClassifier.IsMissingPermission(body))
                state = status switch
                {
                    HttpStatusCode.Unauthorized => ProviderAccountState.Expired,
                    HttpStatusCode.PaymentRequired => ProviderAccountState.Depleted,
                    _ => null,
                };
            if (state is not null) return new AccountCheck(state, AlertMessage(provider, state));

            return new AccountCheck(ProviderAccountState.Unknown,
                ProviderErrorClassifier.IsMissingPermission(body)
                    ? provider == "ElevenLabs"
                        ? "La clave no tiene permiso para leer el saldo: activa 'User: Read' en ElevenLabs"
                        : $"La clave no tiene permisos para comprobar la cuenta de {provider}"
                    : status == HttpStatusCode.TooManyRequests
                        ? $"{provider} esta limitando las peticiones; se reintentara"
                        : $"{provider} respondio HTTP {(int)status}");
        }

        private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using (request)
            {
                using var response = await _http.CreateClient().SendAsync(request, ct);
                return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            }
        }

        private static (string, string) Bearer(string key) => ("Authorization", $"Bearer {key}");

        private static HttpRequestMessage Get(string url, params (string Name, string Value)[] headers) =>
            WithHeaders(new HttpRequestMessage(HttpMethod.Get, url), headers);

        private static HttpRequestMessage Post(string url, object body, params (string Name, string Value)[] headers) =>
            WithHeaders(new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) }, headers);

        private static HttpRequestMessage WithHeaders(HttpRequestMessage request, (string Name, string Value)[] headers)
        {
            foreach (var (name, value) in headers) request.Headers.Add(name, value);
            return request;
        }

        private static long? Long(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : null;

        private static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
