using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Server.Models;

namespace Server.Services.Shopify
{
    /// <summary>
    /// Cliente minimo de la Admin GraphQL API de Shopify. Obtiene el access token
    /// mediante el flujo "client credentials" (Dev Dashboard, 2026+): intercambia
    /// Client ID + Client Secret por un token de 24 h en cada operacion, y luego
    /// llama a la API. Solo cubre lo que el modulo de blog necesita: listar blogs,
    /// crear un articulo y modificar uno existente.
    /// </summary>
    public class ShopifyService
    {
        private readonly HttpClient _http;

        // Version estable de la Admin API. articleCreate y la query blogs estan
        // disponibles desde 2024-04; mantenemos una version reciente y estable.
        private const string ApiVersion = "2025-07";
        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

        // Intentos totales al crear un articulo cuando el handle ya existe en la tienda:
        // el primero con el handle pedido y el resto con sufijo (-2, -3, -4, fecha).
        private const int MaxHandleAttempts = 5;

        public ShopifyService(HttpClient http)
        {
            _http = http;
        }

        /// <summary>Normaliza el dominio: quita protocolo y barras finales.</summary>
        public static string NormalizeDomain(string shopDomain)
        {
            var d = (shopDomain ?? "").Trim();
            d = d.Replace("https://", "").Replace("http://", "");
            return d.TrimEnd('/');
        }

        // Shopify aplica proteccion anti-bot y bloquea (403 "Verifying your connection")
        // las peticiones sin User-Agent. Estas cabeceras la evitan.
        private static void AddDefaultHeaders(HttpRequestMessage request)
        {
            request.Headers.UserAgent.ParseAdd("PixelAgents/1.0 (+https://gluttony.es)");
            request.Headers.Accept.ParseAdd("application/json");
        }

        private static bool LooksLikeHtml(string s)
        {
            var t = s.TrimStart();
            return t.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Intercambia Client ID + Client Secret por un access token (valido 24 h).
        /// POST https://{shop}/admin/oauth/access_token con grant_type=client_credentials.
        /// </summary>
        private async Task<string> GetAccessTokenAsync(
            string shopDomain, string clientId, string clientSecret, CancellationToken ct)
        {
            using var timeoutCts = new CancellationTokenSource(Timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var url = $"https://{NormalizeDomain(shopDomain)}/admin/oauth/access_token";
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = (clientId ?? "").Trim(),
                    ["client_secret"] = (clientSecret ?? "").Trim(),
                })
            };
            AddDefaultHeaders(request);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, linkedCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Shopify no respondio al pedir el token.");
            }

            var json = await response.Content.ReadAsStringAsync(linkedCts.Token);
            if (!response.IsSuccessStatusCode || LooksLikeHtml(json))
            {
                if (LooksLikeHtml(json))
                    throw new HttpRequestException(
                        "Shopify devolvio una pagina de verificacion anti-bot al pedir el token. " +
                        "Asegurate de usar el dominio .myshopify.com (no el dominio personalizado).");
                throw new HttpRequestException(
                    $"No se pudo obtener el token de Shopify ({(int)response.StatusCode}). " +
                    $"Revisa el dominio (.myshopify.com), el Client ID y el Client Secret. {Truncate(json)}");
            }

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("access_token", out var tokenEl) ||
                tokenEl.GetString() is not { Length: > 0 } token)
                throw new HttpRequestException("Shopify no devolvio un access token.");

            return token;
        }

        private async Task<JsonDocument> PostGraphQlAsync(
            string shopDomain, string token, object payload, CancellationToken ct,
            bool throwOnGraphQlErrors = true)
        {
            using var timeoutCts = new CancellationTokenSource(Timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var endpoint = $"https://{NormalizeDomain(shopDomain)}/admin/api/{ApiVersion}/graphql.json";
            var body = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Add("X-Shopify-Access-Token", token);
            AddDefaultHeaders(request);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, linkedCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Shopify no respondio dentro del tiempo limite.");
            }

            var json = await response.Content.ReadAsStringAsync(linkedCts.Token);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Shopify API error {(int)response.StatusCode}: {Truncate(json)}");

            var doc = JsonDocument.Parse(json);
            if (throwOnGraphQlErrors &&
                doc.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                var messages = string.Join("; ", errors.EnumerateArray()
                    .Select(e => e.TryGetProperty("message", out var m) ? m.GetString() : null)
                    .Where(m => !string.IsNullOrWhiteSpace(m)));
                doc.Dispose();
                throw new HttpRequestException($"Shopify GraphQL error: {messages}");
            }

            return doc;
        }

        /// <summary>
        /// Abre una sesion contra la Admin API para el modulo "Shopify": pide el token
        /// una sola vez y lo reutiliza en todas las llamadas de la ejecucion.
        /// </summary>
        public async Task<ShopifyStore.ShopifyAdminSession> OpenSessionAsync(
            string shopDomain, string clientId, string clientSecret, CancellationToken ct = default)
        {
            var token = await GetAccessTokenAsync(shopDomain, clientId, clientSecret, ct);
            return new ShopifyStore.ShopifyAdminSession(this, NormalizeDomain(shopDomain), token);
        }

        /// <summary>
        /// POST de un cuerpo GraphQL ya serializado a la version de API indicada. No
        /// interpreta la respuesta: devuelve el codigo HTTP, el cuerpo y el Retry-After
        /// para que la sesion decida si reintenta.
        /// </summary>
        internal async Task<(int StatusCode, string Body, TimeSpan? RetryAfter)> SendGraphQlAsync(
            string shopDomain, string token, string apiVersion, string body, CancellationToken ct)
        {
            using var timeoutCts = new CancellationTokenSource(Timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var endpoint = $"https://{NormalizeDomain(shopDomain)}/admin/api/{apiVersion}/graphql.json";
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Add("X-Shopify-Access-Token", token);
            AddDefaultHeaders(request);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            try
            {
                using var response = await _http.SendAsync(request, linkedCts.Token);
                var json = await response.Content.ReadAsStringAsync(linkedCts.Token);
                return ((int)response.StatusCode, json, response.Headers.RetryAfter?.Delta);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Shopify no respondio dentro del tiempo limite.");
            }
        }

        /// <summary>Lista los blogs de la tienda (id GID + titulo + handle).</summary>
        public async Task<List<ShopifyBlogDto>> ListBlogsAsync(
            string shopDomain, string clientId, string clientSecret, CancellationToken ct = default)
        {
            var token = await GetAccessTokenAsync(shopDomain, clientId, clientSecret, ct);
            // Pedimos tambien los scopes concedidos: si blogs sale denegado, el error
            // dira exactamente que permisos tiene el token (para diagnosticar).
            const string query = @"query {
  currentAppInstallation { accessScopes { handle } }
  blogs(first: 100) { nodes { id title handle } }
}";
            using var doc = await PostGraphQlAsync(shopDomain, token, new { query }, ct, throwOnGraphQlErrors: false);
            var root = doc.RootElement;

            var result = new List<ShopifyBlogDto>();
            if (root.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("blogs", out var blogs) &&
                blogs.ValueKind == JsonValueKind.Object &&
                blogs.TryGetProperty("nodes", out var nodes) &&
                nodes.ValueKind == JsonValueKind.Array)
            {
                foreach (var n in nodes.EnumerateArray())
                {
                    var id = n.GetProperty("id").GetString() ?? "";
                    var title = n.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    var handle = n.TryGetProperty("handle", out var h) ? h.GetString() : null;
                    if (!string.IsNullOrEmpty(id))
                        result.Add(new ShopifyBlogDto(id, title, handle));
                }
                return result;
            }

            // blogs no resolvio -> construir un error con el motivo + scopes concedidos.
            var errorMsg = "Access denied for blogs field.";
            if (root.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                errorMsg = string.Join("; ", errors.EnumerateArray()
                    .Select(e => e.TryGetProperty("message", out var m) ? m.GetString() : null)
                    .Where(m => !string.IsNullOrWhiteSpace(m)));
            }

            var grantedScopes = ExtractScopes(root);
            var scopesText = grantedScopes.Count > 0
                ? string.Join(", ", grantedScopes)
                : "(ninguno detectado)";

            throw new HttpRequestException(
                $"{errorMsg} | Permisos concedidos al token: {scopesText}. " +
                $"Para listar blogs hace falta 'read_content'. Si no aparece, anade ese scope a la app y REINSTALALA.");
        }

        private static List<string> ExtractScopes(JsonElement root)
        {
            var scopes = new List<string>();
            if (root.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("currentAppInstallation", out var install) &&
                install.ValueKind == JsonValueKind.Object &&
                install.TryGetProperty("accessScopes", out var accessScopes) &&
                accessScopes.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in accessScopes.EnumerateArray())
                    if (s.TryGetProperty("handle", out var h) && h.GetString() is { Length: > 0 } handle)
                        scopes.Add(handle);
            }
            return scopes;
        }

        /// <summary>
        /// Sube los bytes de una imagen a Shopify mediante "staged upload" y devuelve la
        /// resourceUrl resultante, valida como imagen destacada del articulo.
        ///
        /// Es el camino fiable: Shopify NO tiene que descargar nada de nuestro servidor,
        /// asi que funciona aunque el servidor no sea accesible desde internet o publique
        /// en http/IP/puerto no estandar (caso en el que Shopify responde
        /// "Image upload failed. Invalid URL provided.").
        /// </summary>
        private async Task<string> StageImageUploadAsync(
            string shopDomain, string token,
            byte[] data, string fileName, string mimeType, CancellationToken ct)
        {
            const string mutation = @"mutation StageUpload($input: [StagedUploadInput!]!) {
  stagedUploadsCreate(input: $input) {
    stagedTargets { url resourceUrl parameters { name value } }
    userErrors { field message }
  }
}";
            // fileSize solo es obligatorio para VIDEO y MODEL_3D. En imagenes se omite a
            // proposito: al enviarlo, el destino firma una politica con content-length-range
            // y cualquier desajuste responde SignatureDoesNotMatch.
            var input = new[]
            {
                new
                {
                    filename = fileName,
                    mimeType,
                    resource = "IMAGE",
                    httpMethod = "POST",
                }
            };

            string uploadUrl;
            string resourceUrl;
            var formParams = new List<(string Name, string Value)>();

            using (var doc = await PostGraphQlAsync(
                shopDomain, token, new { query = mutation, variables = new { input } }, ct))
            {
                var node = doc.RootElement.GetProperty("data").GetProperty("stagedUploadsCreate");

                if (node.TryGetProperty("userErrors", out var errs) &&
                    errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
                {
                    var messages = string.Join("; ", errs.EnumerateArray()
                        .Select(e => e.TryGetProperty("message", out var m) ? m.GetString() : null)
                        .Where(m => !string.IsNullOrWhiteSpace(m)));
                    throw new HttpRequestException($"stagedUploadsCreate: {messages}");
                }

                if (!node.TryGetProperty("stagedTargets", out var targets) ||
                    targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() == 0)
                    throw new HttpRequestException("Shopify no devolvio un destino de subida (stagedTargets vacio).");

                var target = targets[0];
                uploadUrl = target.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                resourceUrl = target.TryGetProperty("resourceUrl", out var r) ? r.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(uploadUrl) || string.IsNullOrWhiteSpace(resourceUrl))
                    throw new HttpRequestException("Shopify devolvio un destino de subida incompleto.");

                if (target.TryGetProperty("parameters", out var pars) && pars.ValueKind == JsonValueKind.Array)
                    foreach (var p in pars.EnumerateArray())
                        formParams.Add((
                            p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                            p.TryGetProperty("value", out var v) ? v.GetString() ?? "" : ""));
            }

            using var timeoutCts = new CancellationTokenSource(Timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            using var form = BuildStagedUploadContent(formParams, data, fileName, mimeType);

            // Peticion sin la cabecera de Shopify: el destino de subida es externo.
            HttpResponseMessage uploadResponse;
            try
            {
                uploadResponse = await _http.PostAsync(uploadUrl, form, linkedCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("La subida de la imagen a Shopify supero el tiempo limite.");
            }

            if (!uploadResponse.IsSuccessStatusCode)
            {
                var body = await uploadResponse.Content.ReadAsStringAsync(linkedCts.Token);
                throw new HttpRequestException(
                    $"Fallo la subida de la imagen ({(int)uploadResponse.StatusCode}): {Truncate(body)}");
            }

            return resourceUrl;
        }

        /// <summary>
        /// Construye el cuerpo multipart/form-data del staged upload tal y como lo espera
        /// el destino de Shopify (Google Cloud Storage).
        ///
        /// El objetivo es emitir exactamente el mismo cuerpo que `curl -F`, porque los
        /// valores por defecto de .NET se desvian en tres puntos que ese parser no tolera:
        ///
        /// 1. El boundary NO puede ir entrecomillado. <see cref="MultipartFormDataContent"/>
        ///    genera "multipart/form-data; boundary=\"abc\"" (comillas legales segun RFC 2046),
        ///    pero el parser del destino no las quita y responde
        ///    400 "Malformed multipart body". Por eso se fija un boundary propio y se
        ///    reescribe la cabecera sin comillas.
        /// 2. Los nombres de campo van entrecomillados en Content-Disposition. .NET los
        ///    emite como token pelado (name=key) cuando no necesitan comillas.
        /// 3. Los campos de texto no declaran Content-Type (StringContent pone
        ///    "text/plain; charset=utf-8").
        ///
        /// Y una exigencia propia de la politica firmada: los parametros van ANTES del
        /// campo "file"; si se altera el orden el destino responde SignatureDoesNotMatch.
        /// </summary>
        private static MultipartFormDataContent BuildStagedUploadContent(
            IEnumerable<(string Name, string Value)> formParams,
            byte[] data, string fileName, string mimeType)
        {
            var boundary = $"----PixelAgents{Guid.NewGuid():N}";
            var form = new MultipartFormDataContent(boundary);
            form.Headers.Remove("Content-Type");
            form.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");

            foreach (var (name, value) in formParams)
            {
                if (string.IsNullOrEmpty(name)) continue;
                var field = new StringContent(value ?? "");
                field.Headers.ContentType = null;
                SetContentDisposition(field, name, null);
                form.Add(field);
            }

            // Content-Disposition primero y Content-Type despues, en el mismo orden que `curl -F`.
            var fileContent = new ByteArrayContent(data);
            SetContentDisposition(fileContent, "file", fileName);
            if (MediaTypeHeaderValue.TryParse(mimeType, out var parsedType))
                fileContent.Headers.ContentType = parsedType;
            form.Add(fileContent);

            return form;
        }

        /// <summary>
        /// Escribe Content-Disposition con nombre (y nombre de fichero) entrecomillados,
        /// como hace `curl -F`. Se anade sin validar para que .NET no reescriba las
        /// comillas ni convierta el filename a la forma extendida (filename*=utf-8'').
        /// </summary>
        private static void SetContentDisposition(HttpContent content, string name, string? fileName)
        {
            var header = $"form-data; name=\"{SanitizeHeaderValue(name)}\"";
            if (fileName is not null)
                header += $"; filename=\"{SanitizeHeaderValue(fileName)}\"";
            content.Headers.ContentDisposition = null;
            content.Headers.TryAddWithoutValidation("Content-Disposition", header);
        }

        /// <summary>Evita romper la cabecera con comillas o saltos de linea del nombre de fichero.</summary>
        private static string SanitizeHeaderValue(string value) =>
            value.Replace("\"", "").Replace("\r", "").Replace("\n", "");

        /// <summary>Crea un articulo de blog. Devuelve el id/handle o un error legible.</summary>
        /// <param name="summary">Extracto del articulo (campo nativo "summary"). Opcional.</param>
        /// <param name="handle">Identificador URL / slug (campo nativo "handle"). Si va vacio, Shopify lo genera a partir del titulo.</param>
        /// <param name="seoTitle">Titulo de la pagina para SEO. Se guarda como metafield global.title_tag. Opcional.</param>
        /// <param name="metaDescription">Metadescripcion para SEO. Se guarda como metafield global.description_tag. Opcional.</param>
        /// <param name="imageUrl">URL publica de la imagen destacada. Solo se usa como respaldo si no se pasan <paramref name="imageBytes"/>; Shopify tiene que poder descargarla desde internet. Opcional.</param>
        /// <param name="imageAltText">Texto alternativo de la imagen destacada (accesibilidad/SEO). Opcional.</param>
        /// <param name="imageBytes">Bytes de la imagen destacada. Via preferente: se suben a Shopify con un "staged upload", sin depender de que nuestro servidor sea accesible desde internet. Opcional.</param>
        /// <param name="imageFileName">Nombre de archivo de la imagen destacada (para el staged upload). Opcional.</param>
        /// <param name="imageContentType">Content-Type de la imagen destacada (para el staged upload). Opcional.</param>
        public async Task<ShopifyArticleResult> CreateArticleAsync(
            string shopDomain, string clientId, string clientSecret, string blogId,
            string title, string bodyHtml, string? authorName, bool isPublished,
            IEnumerable<string>? tags,
            string? summary = null, string? handle = null,
            string? seoTitle = null, string? metaDescription = null,
            string? imageUrl = null, string? imageAltText = null,
            byte[]? imageBytes = null, string? imageFileName = null, string? imageContentType = null,
            CancellationToken ct = default)
        {
            var token = await GetAccessTokenAsync(shopDomain, clientId, clientSecret, ct);

            var (resolvedImageUrl, warning) = await ResolveFeaturedImageAsync(
                shopDomain, token, imageUrl, imageBytes, imageFileName, imageContentType, ct);
            // Handle del blog: lo devuelve la propia mutacion y hace falta para componer
            // la URL publica del articulo (/blogs/{blog}/{articulo}).
            string? blogHandle = null;

            const string mutation = @"mutation CreateArticle($article: ArticleCreateInput!) {
  articleCreate(article: $article) {
    article { id title handle blog { handle } }
    userErrors { field message }
  }
}";

            var article = new Dictionary<string, object?>
            {
                ["blogId"] = blogId,
                ["title"] = title,
                ["body"] = bodyHtml,
                ["isPublished"] = isPublished,
                // Shopify exige un autor no nulo en ArticleCreateInput.
                ["author"] = new { name = string.IsNullOrWhiteSpace(authorName) ? "Equipo" : authorName.Trim() },
            };
            var tagList = tags?.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
            if (tagList is { Count: > 0 })
                article["tags"] = tagList;

            // Extracto e identificador URL son campos nativos del ArticleCreateInput.
            if (!string.IsNullOrWhiteSpace(summary))
                article["summary"] = summary.Trim();
            if (!string.IsNullOrWhiteSpace(handle))
                article["handle"] = handle.Trim();

            // Imagen destacada: campo nativo "image" (ArticleImageInput { url, altText }).
            // resolvedImageUrl es la resourceUrl del staged upload (via preferente) o, en
            // su defecto, la URL publica que Shopify tendra que descargar.
            if (!string.IsNullOrWhiteSpace(resolvedImageUrl))
            {
                var image = new Dictionary<string, object?> { ["url"] = resolvedImageUrl };
                if (!string.IsNullOrWhiteSpace(imageAltText))
                    image["altText"] = imageAltText.Trim();
                article["image"] = image;
            }

            // El titulo de pagina y la metadescripcion SEO no son campos nativos del
            // articulo: Shopify los expone como metafields del namespace "global"
            // (title_tag / description_tag). Requiere el scope write_content.
            var metafields = new List<object>();
            if (!string.IsNullOrWhiteSpace(seoTitle))
                metafields.Add(new
                {
                    @namespace = "global",
                    key = "title_tag",
                    type = "single_line_text_field",
                    value = seoTitle.Trim(),
                });
            if (!string.IsNullOrWhiteSpace(metaDescription))
                metafields.Add(new
                {
                    @namespace = "global",
                    key = "description_tag",
                    type = "single_line_text_field",
                    value = metaDescription.Trim(),
                });
            if (metafields.Count > 0)
                article["metafields"] = metafields;

            var (result, imageError, handleTaken) = await TryCreateAsync(article);

            // El handle es unico por tienda: si el articulo (o su slug) ya existe, Shopify
            // responde "Handle has already been taken". En vez de perder el articulo,
            // reintentamos con sufijo (-2, -3, ...) igual que hace el propio admin.
            string? requestedHandle = null;
            if (handleTaken)
            {
                requestedHandle = ShopifyHandle.Slugify(
                    string.IsNullOrWhiteSpace(handle) ? title : handle);
                for (var attempt = 2; attempt <= MaxHandleAttempts && handleTaken; attempt++)
                {
                    article["handle"] = ShopifyHandle.Candidate(requestedHandle, attempt, DateTime.UtcNow);
                    (result, imageError, handleTaken) = await TryCreateAsync(article);
                }
            }

            // Si lo unico que Shopify rechaza es la imagen, no tiramos el articulo entero:
            // reintentamos sin imagen destacada y avisamos.
            if (imageError is not null && article.Remove("image"))
            {
                warning = warning is null
                    ? $"Shopify rechazo la imagen destacada ({imageError}); el articulo se publico SIN imagen."
                    : $"{warning}. Ademas Shopify rechazo la imagen ({imageError}); el articulo se publico SIN imagen.";
                (result, _, _) = await TryCreateAsync(article);
            }

            if (!result.Success)
            {
                // Se agotaron los reintentos: que el error diga que el choque es de slug.
                if (handleTaken)
                    result = result with
                    {
                        Error = $"{result.Error} (el identificador URL '{requestedHandle}' ya existe en la tienda; " +
                                "cambia el titulo o el campo 'Identificador URL' del nodo)",
                    };
                return result with { Warning = warning };
            }

            if (requestedHandle is not null && !string.Equals(result.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase))
            {
                var renamed = $"El identificador URL '{requestedHandle}' ya estaba en uso en la tienda; " +
                              $"el articulo se publico como '{result.Handle}'.";
                warning = warning is null ? renamed : $"{warning}. {renamed}";
            }

            // URLs para revisar el articulo. La del admin siempre vale; la publica solo
            // responde si el articulo esta publicado.
            var storeUrl = await TryGetOnlineStoreUrlAsync(shopDomain, token, ct);
            return result with
            {
                Warning = warning,
                AdminUrl = BuildAdminUrl(shopDomain, result.ArticleId),
                PublicUrl = BuildPublicUrl(storeUrl, blogHandle, result.Handle),
            };

            // Envia la mutacion y separa los casos que sabemos reintentar ("solo falla la
            // imagen" y "el handle ya existe") del resto de errores.
            async Task<(ShopifyArticleResult Result, string? ImageError, bool HandleTaken)> TryCreateAsync(
                Dictionary<string, object?> articleInput)
            {
                var payload = new { query = mutation, variables = new { article = articleInput } };
                using var doc = await PostGraphQlAsync(shopDomain, token, payload, ct);

                var createNode = doc.RootElement.GetProperty("data").GetProperty("articleCreate");

                if (createNode.TryGetProperty("userErrors", out var userErrors) &&
                    userErrors.ValueKind == JsonValueKind.Array && userErrors.GetArrayLength() > 0)
                {
                    var errorList = userErrors.EnumerateArray()
                        .Select(ReadUserError)
                        .Where(e => !string.IsNullOrWhiteSpace(e.Message))
                        .ToList();
                    var joined = string.Join("; ", errorList.Select(e => e.Message));

                    var onlyImageFailed = articleInput.ContainsKey("image")
                        && errorList.Count > 0
                        && errorList.All(e => e.Message!.Contains("image", StringComparison.OrdinalIgnoreCase));

                    var handleAlreadyTaken = errorList.Any(e => ShopifyHandle.IsTakenError(e.Field, e.Message));

                    return (new ShopifyArticleResult(false, null, null, joined),
                            onlyImageFailed ? joined : null,
                            handleAlreadyTaken);
                }

                if (createNode.TryGetProperty("article", out var articleNode) &&
                    articleNode.ValueKind == JsonValueKind.Object)
                {
                    var id = articleNode.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    var createdHandle = articleNode.TryGetProperty("handle", out var hEl) ? hEl.GetString() : null;
                    if (articleNode.TryGetProperty("blog", out var blogNode) &&
                        blogNode.ValueKind == JsonValueKind.Object &&
                        blogNode.TryGetProperty("handle", out var bhEl))
                        blogHandle = bhEl.GetString();
                    return (new ShopifyArticleResult(true, id, createdHandle, null), null, false);
                }

                return (new ShopifyArticleResult(false, null, null, "Shopify no devolvio el articulo creado."), null, false);
            }
        }

        /// <summary>
        /// Resolucion de la imagen destacada. Preferimos SIEMPRE subir los bytes a
        /// Shopify: es lo unico que no depende de que nuestro servidor sea alcanzable
        /// desde internet (con http/IP/puerto raro Shopify responde
        /// "Image upload failed. Invalid URL provided."). Si la subida falla se usa la
        /// URL publica, si la hay, y se devuelve el motivo como aviso.
        /// </summary>
        private async Task<(string? Url, string? Warning)> ResolveFeaturedImageAsync(
            string shopDomain, string token, string? imageUrl,
            byte[]? imageBytes, string? imageFileName, string? imageContentType, CancellationToken ct)
        {
            var resolved = string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl.Trim();
            if (imageBytes is not { Length: > 0 })
                return (resolved, null);

            try
            {
                var staged = await StageImageUploadAsync(
                    shopDomain, token, imageBytes,
                    string.IsNullOrWhiteSpace(imageFileName) ? "imagen.png" : imageFileName.Trim(),
                    string.IsNullOrWhiteSpace(imageContentType) ? "image/png" : imageContentType.Trim(),
                    ct);
                return (staged, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var warning = $"No se pudo subir la imagen destacada a Shopify: {ex.Message}";
                if (ex.Message.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
                    ex.Message.Contains("not approved", StringComparison.OrdinalIgnoreCase))
                    warning += ". Anade el scope 'write_files' a la app de Shopify y reinstalala.";
                return (resolved, warning);
            }
        }

        /// <summary>
        /// Busca un articulo existente y devuelve su contenido actual. Con GID se lee
        /// directamente; con handle se recorren los articulos del blog (el de la URL, el
        /// del nodo o, si no hay ninguno, todos) porque la Admin API no permite buscar
        /// articulos por handle.
        /// </summary>
        public async Task<ShopifyArticleSnapshot> FindArticleAsync(
            string shopDomain, string clientId, string clientSecret,
            ShopifyArticleTarget target, string? blogId, CancellationToken ct = default)
        {
            var token = await GetAccessTokenAsync(shopDomain, clientId, clientSecret, ct);

            var articleId = target.ArticleGid
                ?? await FindArticleIdByHandleAsync(shopDomain, token, target, blogId, ct);

            const string query = @"query GetArticle($id: ID!) {
  article(id: $id) {
    id handle title body summary tags isPublished
    blog { id handle }
    seoTitle: metafield(namespace: ""global"", key: ""title_tag"") { value }
    seoDescription: metafield(namespace: ""global"", key: ""description_tag"") { value }
  }
}";
            using var doc = await PostGraphQlAsync(shopDomain, token, new { query, variables = new { id = articleId } }, ct);
            if (!doc.RootElement.GetProperty("data").TryGetProperty("article", out var a) || a.ValueKind != JsonValueKind.Object)
                throw new HttpRequestException($"No existe ningun articulo con id {articleId} en la tienda.");

            string? Str(JsonElement el, string name) =>
                el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            string? MetaValue(string alias) =>
                a.TryGetProperty(alias, out var m) && m.ValueKind == JsonValueKind.Object ? Str(m, "value") : null;

            var blog = a.TryGetProperty("blog", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
            var tags = a.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array
                ? t.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
                : [];

            return new ShopifyArticleSnapshot(
                Str(a, "id") ?? articleId,
                Str(a, "handle") ?? "",
                Str(a, "title") ?? "",
                Str(a, "body") ?? "",
                Str(a, "summary"),
                tags,
                a.TryGetProperty("isPublished", out var p) && p.ValueKind == JsonValueKind.True,
                blog.ValueKind == JsonValueKind.Object ? Str(blog, "id") : null,
                blog.ValueKind == JsonValueKind.Object ? Str(blog, "handle") : null,
                MetaValue("seoTitle"),
                MetaValue("seoDescription"));
        }

        /// <summary>Maximo de paginas (de 250 articulos) que se recorren por blog.</summary>
        private const int MaxArticlePages = 40;

        private async Task<string> FindArticleIdByHandleAsync(
            string shopDomain, string token, ShopifyArticleTarget target, string? blogId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(target.Handle))
                throw new HttpRequestException("No se indico que articulo modificar (URL, handle o id).");

            // Blogs donde buscar: el del nodo si esta elegido y no contradice la URL; si
            // no, los de la tienda (filtrados por el handle de la URL si lo trae).
            List<(string Id, string Handle)> blogs;
            using (var doc = await PostGraphQlAsync(shopDomain, token,
                new { query = "query { blogs(first: 100) { nodes { id handle } } }" }, ct))
            {
                blogs = doc.RootElement.GetProperty("data").GetProperty("blogs").GetProperty("nodes")
                    .EnumerateArray()
                    .Select(n => (n.GetProperty("id").GetString() ?? "", n.GetProperty("handle").GetString() ?? ""))
                    .ToList();
            }

            var candidates = blogs;
            if (!string.IsNullOrWhiteSpace(target.BlogHandle))
                candidates = blogs.Where(bl => bl.Handle.Equals(target.BlogHandle, StringComparison.OrdinalIgnoreCase)).ToList();
            else if (!string.IsNullOrWhiteSpace(blogId))
                candidates = blogs.Where(bl => bl.Id == blogId).ToList();

            if (candidates.Count == 0)
                throw new HttpRequestException(
                    $"No hay ningun blog '{target.BlogHandle ?? blogId}' en la tienda. Blogs disponibles: " +
                    string.Join(", ", blogs.Select(bl => bl.Handle)));

            const string query = @"query BlogArticles($id: ID!, $after: String) {
  blog(id: $id) {
    articles(first: 250, after: $after) {
      pageInfo { hasNextPage endCursor }
      nodes { id handle }
    }
  }
}";
            foreach (var (id, _) in candidates)
            {
                string? after = null;
                for (var page = 0; page < MaxArticlePages; page++)
                {
                    using var doc = await PostGraphQlAsync(shopDomain, token, new { query, variables = new { id, after } }, ct);
                    var articles = doc.RootElement.GetProperty("data").GetProperty("blog").GetProperty("articles");
                    foreach (var n in articles.GetProperty("nodes").EnumerateArray())
                        if (string.Equals(n.GetProperty("handle").GetString(), target.Handle, StringComparison.OrdinalIgnoreCase))
                            return n.GetProperty("id").GetString()!;

                    var pageInfo = articles.GetProperty("pageInfo");
                    if (!pageInfo.GetProperty("hasNextPage").GetBoolean()) break;
                    after = pageInfo.GetProperty("endCursor").GetString();
                }
            }

            throw new HttpRequestException(
                $"No se encontro el articulo '{target.Handle}' en " +
                (candidates.Count == 1 ? $"el blog '{candidates[0].Handle}'" : "ningun blog de la tienda") +
                ". Revisa la URL o el handle.");
        }

        /// <summary>
        /// Modifica un articulo existente. Solo se envian los campos de
        /// <paramref name="changes"/> que traen valor: el resto (y el estado de
        /// publicacion y el handle) se quedan como estaban.
        /// </summary>
        public async Task<ShopifyArticleResult> UpdateArticleAsync(
            string shopDomain, string clientId, string clientSecret,
            ShopifyArticleSnapshot current, ShopifyArticleChanges changes, CancellationToken ct = default)
        {
            var token = await GetAccessTokenAsync(shopDomain, clientId, clientSecret, ct);

            var article = new Dictionary<string, object?>();
            if (!string.IsNullOrWhiteSpace(changes.Title)) article["title"] = changes.Title.Trim();
            if (!string.IsNullOrWhiteSpace(changes.BodyHtml)) article["body"] = changes.BodyHtml;
            if (!string.IsNullOrWhiteSpace(changes.Summary)) article["summary"] = changes.Summary.Trim();
            if (!string.IsNullOrWhiteSpace(changes.AuthorName)) article["author"] = new { name = changes.AuthorName.Trim() };
            var tagList = changes.Tags?.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
            if (tagList is { Count: > 0 }) article["tags"] = tagList;

            var (imageUrl, warning) = await ResolveFeaturedImageAsync(
                shopDomain, token, changes.ImageUrl, changes.ImageBytes, changes.ImageFileName, changes.ImageContentType, ct);
            if (!string.IsNullOrWhiteSpace(imageUrl))
            {
                var image = new Dictionary<string, object?> { ["url"] = imageUrl };
                if (!string.IsNullOrWhiteSpace(changes.ImageAltText)) image["altText"] = changes.ImageAltText.Trim();
                article["image"] = image;
            }

            const string mutation = @"mutation UpdateArticle($id: ID!, $article: ArticleUpdateInput!) {
  articleUpdate(id: $id, article: $article) {
    article { id handle blog { handle } }
    userErrors { field message }
  }
}";
            async Task<(string? Error, bool OnlyImage)> SendUpdateAsync()
            {
                using var doc = await PostGraphQlAsync(shopDomain, token,
                    new { query = mutation, variables = new { id = current.Id, article } }, ct);
                var node = doc.RootElement.GetProperty("data").GetProperty("articleUpdate");
                if (node.TryGetProperty("userErrors", out var errs) &&
                    errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
                {
                    var messages = errs.EnumerateArray().Select(ReadUserError)
                        .Where(e => !string.IsNullOrWhiteSpace(e.Message)).Select(e => e.Message!).ToList();
                    var onlyImage = article.ContainsKey("image") && messages.Count > 0 &&
                        messages.All(m => m.Contains("image", StringComparison.OrdinalIgnoreCase));
                    return (string.Join("; ", messages), onlyImage);
                }
                return (null, false);
            }

            if (article.Count > 0)
            {
                var (error, onlyImage) = await SendUpdateAsync();
                // Si lo unico que Shopify rechaza es la imagen, se aplica el resto.
                if (error is not null && onlyImage && article.Remove("image"))
                {
                    warning = Join(warning, $"Shopify rechazo la imagen destacada ({error}); se mantiene la anterior.");
                    (error, _) = article.Count > 0 ? await SendUpdateAsync() : (null, false);
                }
                if (error is not null)
                    return new ShopifyArticleResult(false, current.Id, current.Handle, error, warning);
            }

            // SEO: metafields global.title_tag / global.description_tag. metafieldsSet los
            // crea o los sobrescribe, exista o no el valor anterior.
            var metafields = new List<object>();
            if (!string.IsNullOrWhiteSpace(changes.SeoTitle))
                metafields.Add(new { ownerId = current.Id, @namespace = "global", key = "title_tag", type = "single_line_text_field", value = changes.SeoTitle.Trim() });
            if (!string.IsNullOrWhiteSpace(changes.MetaDescription))
                metafields.Add(new { ownerId = current.Id, @namespace = "global", key = "description_tag", type = "single_line_text_field", value = changes.MetaDescription.Trim() });
            if (metafields.Count > 0)
            {
                const string setMutation = @"mutation SetSeo($metafields: [MetafieldsSetInput!]!) {
  metafieldsSet(metafields: $metafields) { userErrors { field message } }
}";
                using var doc = await PostGraphQlAsync(shopDomain, token,
                    new { query = setMutation, variables = new { metafields } }, ct);
                var errs = doc.RootElement.GetProperty("data").GetProperty("metafieldsSet").GetProperty("userErrors");
                if (errs.GetArrayLength() > 0)
                {
                    var messages = string.Join("; ", errs.EnumerateArray().Select(ReadUserError).Select(e => e.Message));
                    // El resto de cambios ya se aplico: se informa, pero no se da por fallido.
                    warning = Join(warning, $"No se pudo actualizar el SEO (titulo/metadescripcion): {messages}");
                }
            }

            var storeUrl = await TryGetOnlineStoreUrlAsync(shopDomain, token, ct);
            return new ShopifyArticleResult(true, current.Id, current.Handle, null, warning,
                BuildAdminUrl(shopDomain, current.Id),
                BuildPublicUrl(storeUrl, current.BlogHandle, current.Handle));

            static string Join(string? a, string b) => a is null ? b : $"{a}. {b}";
        }

        /// <summary>
        /// Lee un userError de Shopify. El campo "field" es una lista de rutas
        /// (p. ej. ["article", "handle"]), asi que se aplana para poder buscar en el.
        /// </summary>
        private static (string? Field, string? Message) ReadUserError(JsonElement error)
        {
            string? field = null;
            if (error.TryGetProperty("field", out var f))
                field = f.ValueKind switch
                {
                    JsonValueKind.Array => string.Join(
                        ".", f.EnumerateArray()
                              .Where(x => x.ValueKind == JsonValueKind.String)
                              .Select(x => x.GetString())),
                    JsonValueKind.String => f.GetString(),
                    _ => null,
                };

            var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString()
                : null;

            return (field, message);
        }

        /// <summary>
        /// URL del dominio publico de la tienda (p. ej. "https://gluttony.es"). Es
        /// "best effort": si la consulta falla se cae al dominio myshopify, que tambien
        /// sirve la tienda. Nunca hace fallar la publicacion.
        /// </summary>
        private async Task<string> TryGetOnlineStoreUrlAsync(string shopDomain, string token, CancellationToken ct)
        {
            var fallback = $"https://{NormalizeDomain(shopDomain)}";
            try
            {
                const string query = "query { shop { url } }";
                using var doc = await PostGraphQlAsync(
                    shopDomain, token, new { query }, ct, throwOnGraphQlErrors: false);

                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.ValueKind == JsonValueKind.Object &&
                    data.TryGetProperty("shop", out var shop) &&
                    shop.ValueKind == JsonValueKind.Object &&
                    shop.TryGetProperty("url", out var urlEl) &&
                    urlEl.GetString() is { Length: > 0 } url)
                    return url.TrimEnd('/');
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* la URL es un extra: no puede tumbar una publicacion ya hecha */ }

            return fallback;
        }

        /// <summary>
        /// URL del articulo en el admin de Shopify. Vale tanto para borradores como para
        /// publicados: es la unica forma de revisar un borrador, porque Shopify NO expone
        /// por API la vista previa de un articulo sin publicar (el "preview_key" lo genera
        /// el propio admin al pulsar "Vista previa").
        /// </summary>
        private static string? BuildAdminUrl(string shopDomain, string? articleGid)
        {
            var numericId = ExtractNumericId(articleGid);
            if (numericId is null) return null;

            var domain = NormalizeDomain(shopDomain);
            const string suffix = ".myshopify.com";
            return domain.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                ? $"https://admin.shopify.com/store/{domain[..^suffix.Length]}/articles/{numericId}"
                : $"https://{domain}/admin/articles/{numericId}";
        }

        /// <summary>
        /// URL publica del articulo en la tienda. Solo responde si el articulo esta
        /// publicado; en un borrador es la URL que tendra al publicarse.
        /// </summary>
        private static string? BuildPublicUrl(string? storeUrl, string? blogHandle, string? articleHandle) =>
            string.IsNullOrWhiteSpace(storeUrl) ||
            string.IsNullOrWhiteSpace(blogHandle) ||
            string.IsNullOrWhiteSpace(articleHandle)
                ? null
                : $"{storeUrl.TrimEnd('/')}/blogs/{blogHandle}/{articleHandle}";

        /// <summary>Extrae el id numerico de un GID ("gid://shopify/Article/123" -> "123").</summary>
        private static string? ExtractNumericId(string? gid)
        {
            if (string.IsNullOrWhiteSpace(gid)) return null;
            var last = gid.Split('/')[^1];
            // Puede traer parametros de contexto: gid://shopify/Article/123?locale=es
            var clean = last.Split('?')[0];
            return clean.Length > 0 && clean.All(char.IsAsciiDigit) ? clean : null;
        }

        private static string Truncate(string s, int max = 300) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max];
    }

    /// <summary>
    /// <paramref name="Warning"/> reporta incidencias no fatales (p. ej. el articulo se publico sin imagen destacada).
    /// <paramref name="AdminUrl"/> abre el articulo en el admin de Shopify (unica forma de revisar un borrador).
    /// <paramref name="PublicUrl"/> es la URL en la tienda: activa si el articulo esta publicado, futura si es borrador.
    /// </summary>
    /// <summary>Contenido actual de un articulo, antes de modificarlo.</summary>
    public record ShopifyArticleSnapshot(
        string Id, string Handle, string Title, string BodyHtml, string? Summary,
        IReadOnlyList<string> Tags, bool IsPublished, string? BlogId, string? BlogHandle,
        string? SeoTitle, string? MetaDescription);

    /// <summary>Cambios a aplicar a un articulo existente. null = no tocar ese campo.</summary>
    public record ShopifyArticleChanges
    {
        public string? Title { get; init; }
        public string? BodyHtml { get; init; }
        public string? Summary { get; init; }
        public string? AuthorName { get; init; }
        public IReadOnlyList<string>? Tags { get; init; }
        public string? SeoTitle { get; init; }
        public string? MetaDescription { get; init; }
        public string? ImageUrl { get; init; }
        public string? ImageAltText { get; init; }
        public byte[]? ImageBytes { get; init; }
        public string? ImageFileName { get; init; }
        public string? ImageContentType { get; init; }

        /// <summary>Nombres legibles de los campos que se van a cambiar.</summary>
        public List<string> ChangedFields()
        {
            var fields = new List<string>();
            if (!string.IsNullOrWhiteSpace(Title)) fields.Add("titulo");
            if (!string.IsNullOrWhiteSpace(BodyHtml)) fields.Add("cuerpo");
            if (!string.IsNullOrWhiteSpace(Summary)) fields.Add("extracto");
            if (!string.IsNullOrWhiteSpace(AuthorName)) fields.Add("autor");
            if (Tags is { Count: > 0 }) fields.Add("tags");
            if (!string.IsNullOrWhiteSpace(SeoTitle)) fields.Add("titulo SEO");
            if (!string.IsNullOrWhiteSpace(MetaDescription)) fields.Add("metadescripcion");
            if (ImageBytes is { Length: > 0 } || !string.IsNullOrWhiteSpace(ImageUrl)) fields.Add("imagen destacada");
            return fields;
        }
    }

    public record ShopifyArticleResult(
        bool Success, string? ArticleId, string? Handle, string? Error, string? Warning = null,
        string? AdminUrl = null, string? PublicUrl = null);
}
