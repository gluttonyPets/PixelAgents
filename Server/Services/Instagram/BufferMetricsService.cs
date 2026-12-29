using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Server.Services.Instagram
{
    /// <summary>
    /// Lee las estadisticas de los posts publicados en un canal de Buffer.
    ///
    /// Usa las consultas de metricas de la API GraphQL de Buffer, que solo
    /// funcionan con la API key personal de la cuenta (no con OAuth):
    ///   - aggregatedPostMetrics: totales de una ventana (maximo 365 dias).
    ///   - posts(... status: [sent]) con metrics: detalle por post.
    /// Buffer refresca las metricas una vez al dia y deja de hacerlo a los 30 dias
    /// de publicar (20 en X, 90 en YouTube). Ver docs/ESTADISTICAS_BUFFER.md.
    /// </summary>
    public class BufferMetricsService
    {
        private const string ApiUrl = "https://api.buffer.com";

        /// <summary>Ventana maxima que acepta aggregatedPostMetrics.</summary>
        public const int MaxDays = 365;

        /// <summary>Tope de posts que se leen por consulta, para no gastar cuota.</summary>
        public const int MaxPosts = 200;

        private const int PageSize = 50;

        private readonly HttpClient _http;

        public BufferMetricsService(HttpClient http)
        {
            _http = http;
        }

        public async Task<BufferChannelStats> GetChannelStatsAsync(
            string apiKey, string channelId, int days, CancellationToken ct = default)
        {
            days = Math.Clamp(days, 1, MaxDays);
            var to = DateTime.UtcNow;
            var from = to.AddDays(-days);
            var key = BufferService.NormalizeApiKey(apiKey);

            var orgJson = await QueryAsync(key, "query { account { organizations { id } } }", ct);
            var organizationId = BufferMetricsParser.ParseFirstOrganizationId(orgJson)
                ?? throw new InvalidOperationException("No se encontro ninguna organizacion en la cuenta de Buffer.");

            var aggJson = await QueryAsync(key, BuildAggregateQuery(organizationId, channelId, from, to), ct);
            var (totals, updatedAt) = BufferMetricsParser.ParseAggregate(aggJson);

            // Los posts llegan del mas reciente al mas antiguo: se pagina hasta salir
            // de la ventana o llegar al tope.
            var posts = new List<BufferPostStats>();
            string? cursor = null;
            while (posts.Count < MaxPosts)
            {
                var pageJson = await QueryAsync(key, BuildPostsQuery(organizationId, channelId, cursor), ct);
                var page = BufferMetricsParser.ParsePostsPage(pageJson);

                var inWindow = page.Posts.Where(p => p.SentAt is null || p.SentAt >= from).ToList();
                posts.AddRange(inWindow.Take(MaxPosts - posts.Count));

                var leftWindow = inWindow.Count < page.Posts.Count;
                if (leftWindow || !page.HasNextPage || string.IsNullOrEmpty(page.EndCursor)) break;
                cursor = page.EndCursor;
            }

            return new BufferChannelStats(from, to, totals, posts, updatedAt, posts.Count >= MaxPosts);
        }

        public static string BuildAggregateQuery(string organizationId, string channelId, DateTime from, DateTime to) =>
            "query { aggregatedPostMetrics(input: { " +
            $"organizationId: {Str(organizationId)}, " +
            $"startDateTime: {Str(Iso(from))}, " +
            $"endDateTime: {Str(Iso(to))}, " +
            $"channelIds: [{Str(channelId)}] " +
            "}) { metrics { type value unit } metricsUpdatedAt } }";

        public static string BuildPostsQuery(string organizationId, string channelId, string? after) =>
            $"query {{ posts(first: {PageSize}" +
            (after is null ? "" : $", after: {Str(after)}") +
            ", input: { " +
            $"organizationId: {Str(organizationId)}, " +
            $"filter: {{ status: [sent], channelIds: [{Str(channelId)}] }}, " +
            "sort: [{ field: dueAt, direction: desc }] " +
            "}) { pageInfo { endCursor hasNextPage } " +
            "edges { node { id text sentAt dueAt metricsUpdatedAt metrics { type name value unit } " +
            "assets { ... on VideoAsset { video { durationMs } } } } } } }";

        private static string Iso(DateTime d) =>
            d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        /// <summary>Literal de cadena GraphQL: el escapado JSON es compatible.</summary>
        private static string Str(string value) => JsonSerializer.Serialize(value, LiteralOptions);

        private static readonly JsonSerializerOptions LiteralOptions =
            new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private async Task<string> QueryAsync(string apiKey, string query, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
            request.Headers.Add("Authorization", $"Bearer {apiKey}");
            request.Content = new StringContent(
                JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                var detail = response.StatusCode switch
                {
                    System.Net.HttpStatusCode.Unauthorized =>
                        "token de Buffer no valido o expirado. Las estadisticas necesitan la API key personal de la cuenta.",
                    System.Net.HttpStatusCode.TooManyRequests =>
                        "limite de peticiones de Buffer alcanzado; vuelve a intentarlo mas tarde.",
                    _ => json,
                };
                throw new HttpRequestException($"Buffer API error {(int)response.StatusCode}: {detail}");
            }

            BufferMetricsParser.ThrowOnErrors(json);
            return json;
        }
    }

    /// <summary>Parseo de las respuestas de Buffer, separado para poder testearlo.</summary>
    public static class BufferMetricsParser
    {
        public static void ThrowOnErrors(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("errors", out var errors)
                || errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() == 0)
                return;

            // Un fallo en un campo suelto (p. ej. un video sin procesar) no tira la respuesta entera.
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Object))
                return;

            var messages = errors.EnumerateArray()
                .Select(e => e.TryGetProperty("message", out var m) ? m.GetString() : null)
                .Where(m => !string.IsNullOrWhiteSpace(m));
            throw new HttpRequestException($"Buffer GraphQL error: {string.Join("; ", messages)}");
        }

        public static string? ParseFirstOrganizationId(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (!TryPath(doc.RootElement, out var orgs, "data", "account", "organizations")
                || orgs.ValueKind != JsonValueKind.Array || orgs.GetArrayLength() == 0)
                return null;
            return orgs[0].TryGetProperty("id", out var id) ? id.GetString() : null;
        }

        public static (List<BufferMetric> Metrics, DateTime? UpdatedAt) ParseAggregate(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (!TryPath(doc.RootElement, out var agg, "data", "aggregatedPostMetrics")
                || agg.ValueKind != JsonValueKind.Object)
                return ([], null);
            return (ParseMetrics(agg), ParseDate(agg, "metricsUpdatedAt"));
        }

        public static BufferPostsPage ParsePostsPage(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var posts = new List<BufferPostStats>();
            if (!TryPath(doc.RootElement, out var root, "data", "posts") || root.ValueKind != JsonValueKind.Object)
                return new BufferPostsPage(posts, false, null);

            if (root.TryGetProperty("edges", out var edges) && edges.ValueKind == JsonValueKind.Array)
            {
                foreach (var edge in edges.EnumerateArray())
                {
                    if (!edge.TryGetProperty("node", out var node) || node.ValueKind != JsonValueKind.Object) continue;
                    posts.Add(new BufferPostStats(
                        GetString(node, "id") ?? "",
                        GetString(node, "text") ?? "",
                        ParseDate(node, "sentAt") ?? ParseDate(node, "dueAt"),
                        ParseMetrics(node),
                        ParseDate(node, "metricsUpdatedAt"),
                        ParseVideoSeconds(node)));
                }
            }

            var hasNext = false;
            string? endCursor = null;
            if (root.TryGetProperty("pageInfo", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                hasNext = info.TryGetProperty("hasNextPage", out var h) && h.ValueKind == JsonValueKind.True;
                endCursor = GetString(info, "endCursor");
            }
            return new BufferPostsPage(posts, hasNext, endCursor);
        }

        /// <summary>
        /// Duracion del primer video del post. El campo se llama durationMs pero su documentacion
        /// dice "in seconds": por debajo de 1000 no puede ser un video en milisegundos.
        /// </summary>
        private static double? ParseVideoSeconds(JsonElement node)
        {
            if (!node.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
            foreach (var asset in assets.EnumerateArray())
            {
                if (TryPath(asset, out var d, "video", "durationMs") && d.ValueKind == JsonValueKind.Number
                    && d.GetDouble() is > 0 and var duration)
                    return duration >= 1000 ? duration / 1000 : duration;
            }
            return null;
        }

        private static List<BufferMetric> ParseMetrics(JsonElement owner)
        {
            var list = new List<BufferMetric>();
            if (!owner.TryGetProperty("metrics", out var metrics) || metrics.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var m in metrics.EnumerateArray())
            {
                var type = GetString(m, "type");
                if (string.IsNullOrWhiteSpace(type)) continue;
                var value = m.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
                list.Add(new BufferMetric(type, GetString(m, "name"), value, GetString(m, "unit") ?? "count"));
            }
            return list;
        }

        private static DateTime? ParseDate(JsonElement owner, string prop)
        {
            var s = GetString(owner, prop);
            return DateTime.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        }

        private static string? GetString(JsonElement owner, string prop) =>
            owner.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        private static bool TryPath(JsonElement root, out JsonElement result, params string[] path)
        {
            result = root;
            foreach (var segment in path)
            {
                if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty(segment, out result))
                    return false;
            }
            return true;
        }
    }

    public record BufferMetric(string Type, string? Name, double Value, string Unit);

    public record BufferPostStats(string Id, string Text, DateTime? SentAt,
        List<BufferMetric> Metrics, DateTime? MetricsUpdatedAt, double? VideoSeconds = null);

    public record BufferPostsPage(List<BufferPostStats> Posts, bool HasNextPage, string? EndCursor);

    public record BufferChannelStats(DateTime From, DateTime To, List<BufferMetric> Totals,
        List<BufferPostStats> Posts, DateTime? MetricsUpdatedAt, bool Truncated);
}
