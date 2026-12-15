using System.Text;
using System.Text.Json;

namespace Server.Services.Instagram
{
    public class BufferConfig
    {
        public string ApiKey { get; set; } = default!;
        public string ChannelId { get; set; } = default!;
    }

    public class BufferService
    {
        private readonly HttpClient _http;
        private const string ApiUrl = "https://api.buffer.com";

        public BufferService(HttpClient http)
        {
            _http = http;
        }

        private static async Task EnsureGraphQLSuccessAsync(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("errors", out var errors) &&
                errors.GetArrayLength() > 0)
            {
                var messages = new List<string>();
                foreach (var err in errors.EnumerateArray())
                {
                    if (err.TryGetProperty("message", out var msg))
                        messages.Add(msg.GetString() ?? "Unknown error");
                }
                throw new HttpRequestException(
                    $"Buffer GraphQL error: {string.Join("; ", messages)}");
            }
        }

        /// <summary>
        /// Creates and schedules a post on Buffer using inline GraphQL (no variables).
        /// Buffer's schema uses enums without quotes for schedulingType and mode.
        /// </summary>
        public async Task<BufferPublishResult> PublishAsync(
            BufferConfig config,
            string text,
            List<ClassifiedMedia>? media = null,
            string publishType = "post",
            string platform = "instagram",
            TikTokPublishOptions? tikTokOptions = null,
            CancellationToken cancellationToken = default)
        {
            // Escape text for GraphQL string literal
            var escapedText = text
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r");

            var dueAt = DateTime.UtcNow.AddMinutes(2).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

            // Build assets block if media provided.
            // Buffer's schema: assets is [AssetInput!] (flat list). Each AssetInput
            // wraps exactly one of `image`, `video`, `document`, `link`, and the URL
            // lives one level below, e.g. { image: { url: "..." } }.
            // Sending `{ url: ... }` directly returns:
            //   Field "url" is not defined by type "AssetInput".
            var assetsBlock = "";
            if (media is not null && media.Count > 0)
            {
                // TikTok only accepts one video per post; keep the first video and drop the rest
                // so we don't send an invalid payload. Images can be sent as a carousel.
                var ordered = new List<ClassifiedMedia>();
                var videoAdded = false;
                foreach (var m in media)
                {
                    if (m.Kind == MediaKind.Video)
                    {
                        if (videoAdded) continue;
                        videoAdded = true;
                    }
                    ordered.Add(m);
                }

                var entries = ordered.Select(m =>
                {
                    var escapedUrl = m.Url.Replace("\\", "\\\\").Replace("\"", "\\\"");
                    var wrapper = m.Kind == MediaKind.Video ? "video" : "image";
                    
                    // Log exactly what URL is being sent to Buffer
                    Console.WriteLine($"[Buffer] Adding {wrapper} to assets: {m.Url}");
                    
                    return $"{{ {wrapper}: {{ url: \"{escapedUrl}\" }} }}";
                });
                assetsBlock = $", assets: [{string.Join(", ", entries)}]";
                
                // Log the complete assets block
                Console.WriteLine($"[Buffer] Complete assets block: {assetsBlock}");
            }

            // Build platform-specific metadata block
            string metadataBlock;
            if (platform == "tiktok")
            {
                metadataBlock = "metadata: { tiktok: {} }";
            }
            else if (platform == "pinterest")
            {
                metadataBlock = "metadata: { pinterest: {} }";
            }
            else if (platform == "threads")
            {
                metadataBlock = "metadata: { threads: {} }";
            }
            else
            {
                // Instagram metadata
                var validTypes = new HashSet<string> { "post", "reel", "story" };
                var igType = validTypes.Contains(publishType) ? publishType : "post";
                metadataBlock = $"metadata: {{ instagram: {{ type: {igType}, shouldShareToFeed: true }} }}";
            }

            var mutation = $@"
                mutation {{
                    createPost(input: {{
                        text: ""{escapedText}"",
                        channelId: ""{config.ChannelId}"",
                        {metadataBlock},
                        schedulingType: automatic,
                        mode: customScheduled,
                        dueAt: ""{dueAt}""
                        {assetsBlock}
                    }}) {{
                        ... on PostActionSuccess {{
                            post {{
                                id
                                text
                                dueAt
                                assets {{
                                    id
                                    mimeType
                                }}
                            }}
                        }}
                        ... on MutationError {{
                            message
                        }}
                    }}
                }}";

            var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
            request.Headers.Add("Authorization", $"Bearer {NormalizeApiKey(config.ApiKey)}");

            var body = new Dictionary<string, object> { ["query"] = mutation };
            var requestBody = JsonSerializer.Serialize(body);
            request.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");

            // Log the complete request being sent to Buffer
            Console.WriteLine("═══════════════════════════════════════════════════════════");
            Console.WriteLine("[Buffer] SENDING REQUEST TO BUFFER API:");
            Console.WriteLine("═══════════════════════════════════════════════════════════");
            Console.WriteLine(requestBody);
            Console.WriteLine("═══════════════════════════════════════════════════════════");

            var baseResult = new BufferPublishResult
            {
                RequestBody = requestBody,
                ResponseBody = "",
                StatusCode = 0
            };

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));

            HttpResponseMessage response;
            string json;
            try
            {
                response = await _http.SendAsync(request, timeoutCts.Token);
                json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                baseResult.Error = "Timeout publicando en Buffer: la API no respondio en 45 segundos. " +
                    "No se puede confirmar si Buffer llego a crear el post; revisa Buffer antes de reintentar para evitar duplicados.";
                return baseResult;
            }

            baseResult.ResponseBody = json;
            baseResult.StatusCode = (int)response.StatusCode;

            // Log Buffer API response
            Console.WriteLine("═══════════════════════════════════════════════════════════");
            Console.WriteLine($"[Buffer] RESPONSE FROM BUFFER API (Status: {response.StatusCode}):");
            Console.WriteLine("═══════════════════════════════════════════════════════════");
            Console.WriteLine(json);
            Console.WriteLine("═══════════════════════════════════════════════════════════");

            if (!response.IsSuccessStatusCode)
            {
                baseResult.Error = $"Buffer API error {(int)response.StatusCode}: {json}";
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    baseResult.Error = "Buffer API error 401: token de Buffer no valido o expirado. " +
                        "Genera una API key nueva en Buffer y guardala sin el prefijo 'Bearer '.";
                return baseResult;
            }

            // Check for GraphQL-level errors
            try { await EnsureGraphQLSuccessAsync(json); }
            catch (HttpRequestException ex)
            {
                baseResult.Error = ex.Message;
                return baseResult;
            }

            using var doc = JsonDocument.Parse(json);
            var result = doc.RootElement.GetProperty("data").GetProperty("createPost");

            // Check for mutation-level error (MutationError)
            if (result.TryGetProperty("message", out var errMsg))
            {
                baseResult.Error = $"Buffer error: {errMsg.GetString()}";
                return baseResult;
            }

            if (result.TryGetProperty("post", out var post) &&
                post.TryGetProperty("id", out var idProp))
            {
                baseResult.PostId = idProp.GetString() ?? "published";
                if (post.TryGetProperty("dueAt", out var dueAtProp))
                    baseResult.DueAt = dueAtProp.GetString();
            }
            else
                baseResult.PostId = "published";

            return baseResult;
        }

        /// <summary>
        /// Lists connected channels (profiles) from Buffer account.
        /// </summary>
        public async Task<List<BufferChannel>> GetChannelsAsync(string apiKey)
        {
            var normalizedKey = NormalizeApiKey(apiKey);

            // Step 1: get organization id
            var orgQuery = @"{""query"": ""query GetOrganizations { account { organizations { id name } } }""}";
            var orgRequest = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
            orgRequest.Headers.Add("Authorization", $"Bearer {normalizedKey}");
            orgRequest.Content = new StringContent(orgQuery, Encoding.UTF8, "application/json");

            var orgResponse = await _http.SendAsync(orgRequest);
            if (!orgResponse.IsSuccessStatusCode)
            {
                var errorBody = await orgResponse.Content.ReadAsStringAsync();
                throw new HttpRequestException($"Buffer API error {(int)orgResponse.StatusCode}: {errorBody}");
            }

            var orgJson = await orgResponse.Content.ReadAsStringAsync();
            await EnsureGraphQLSuccessAsync(orgJson);

            string? organizationId = null;
            using (var orgDoc = JsonDocument.Parse(orgJson))
            {
                var orgs = orgDoc.RootElement
                    .GetProperty("data")
                    .GetProperty("account")
                    .GetProperty("organizations");
                if (orgs.GetArrayLength() > 0)
                    organizationId = orgs[0].GetProperty("id").GetString();
            }

            if (string.IsNullOrEmpty(organizationId))
                throw new InvalidOperationException("No se encontró ninguna organización en la cuenta de Buffer.");

            // Step 2: get channels for that organization
            var channelQuery = $@"{{""query"": ""query GetChannels {{ channels(input: {{ organizationId: \""{organizationId}\"" }}) {{ id name service }} }}"" }}";
            var chanRequest = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
            chanRequest.Headers.Add("Authorization", $"Bearer {normalizedKey}");
            chanRequest.Content = new StringContent(channelQuery, Encoding.UTF8, "application/json");

            var response = await _http.SendAsync(chanRequest);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync();
                throw new HttpRequestException($"Buffer API error {(int)response.StatusCode}: {errorBody}");
            }

            var json = await response.Content.ReadAsStringAsync();
            await EnsureGraphQLSuccessAsync(json);

            using var doc = JsonDocument.Parse(json);
            var channels = new List<BufferChannel>();

            if (doc.RootElement.GetProperty("data").TryGetProperty("channels", out var arr))
            {
                foreach (var ch in arr.EnumerateArray())
                {
                    channels.Add(new BufferChannel
                    {
                        Id = ch.GetProperty("id").GetString() ?? "",
                        Name = ch.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        Service = ch.TryGetProperty("service", out var s) ? s.GetString() ?? "" : "",
                    });
                }
            }

            return channels;
        }

        internal static string NormalizeApiKey(string apiKey)
        {
            var value = apiKey.Trim().Trim('"', '\'');

            const string authorizationPrefix = "authorization:";
            if (value.StartsWith(authorizationPrefix, StringComparison.OrdinalIgnoreCase))
                value = value[authorizationPrefix.Length..].Trim();

            const string bearerPrefix = "bearer ";
            if (value.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
                value = value[bearerPrefix.Length..].Trim();

            return value;
        }

    }

    public class BufferChannel
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Service { get; set; } = "";
    }

    public enum MediaKind { Image, Video }

    public class ClassifiedMedia
    {
        public string Url { get; set; } = "";
        public MediaKind Kind { get; set; }
    }

    public class TikTokPublishOptions
    {
        public string PrivacyLevel { get; set; } = "PUBLIC_TO_EVERYONE";
        public bool AllowComments { get; set; } = true;
        public bool AllowDuet { get; set; } = true;
        public bool AllowStitch { get; set; } = true;
        public bool BrandedContent { get; set; }
        public bool BrandPartnership { get; set; }
    }

    public class BufferPublishResult
    {
        public string PostId { get; set; } = "";
        public string? DueAt { get; set; }
        public string RequestBody { get; set; } = "";
        public string ResponseBody { get; set; } = "";
        public int StatusCode { get; set; }
        public string? Error { get; set; }
        public bool IsSuccess => Error is null;
    }
}
