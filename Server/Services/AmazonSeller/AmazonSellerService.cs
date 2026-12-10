using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Server.Services.AmazonSeller;

/// <summary>Marketplace en el que participa la cuenta (Sellers API).</summary>
public record AmazonMarketplaceParticipationDto(
    string MarketplaceId, string Name, string CountryCode, string Currency, bool IsParticipating);

/// <summary>Llamada a la SP-API: ruta relativa al endpoint de la region y parametros.</summary>
public sealed record AmazonApiRequest(
    HttpMethod Method, string Path, IReadOnlyList<KeyValuePair<string, string>>? Query = null, object? Body = null)
{
    public string PathAndQuery => Query is { Count: > 0 }
        ? Path + "?" + string.Join("&", Query.Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value)}"))
        : Path;
}

/// <summary>Respuesta cruda de la SP-API (cuerpo + estado), para operaciones que tratan los 4xx por su cuenta.</summary>
public sealed record AmazonApiResponse(int StatusCode, string Body)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}

/// <summary>
/// Cliente minimo de la Selling Partner API: obtiene el access token de LWA a
/// partir del refresh token (cacheado ~1 h), llama al endpoint de la region con
/// la cabecera <c>x-amz-access-token</c> y reintenta los 429/5xx con espera
/// exponencial, que es lo que Amazon pide ante el throttling.
/// No depende del SDK oficial: cada operacion es una llamada REST con JSON.
/// </summary>
public class AmazonSellerService
{
    public const string TokenUrl = "https://api.amazon.com/auth/o2/token";
    private const string UserAgent = "PixelAgents/1.0 (Language=CSharp)";
    private const int MaxRetries = 4;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    // Access tokens por refresh token. Duran 1 h; se renuevan con 5 min de margen.
    private static readonly ConcurrentDictionary<string, (string Token, DateTime ExpiresAt)> TokenCache = new();

    private readonly HttpClient _http;

    /// <summary>Espera entre reintentos; los tests la sustituyen para no dormir.</summary>
    public Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    public AmazonSellerService(HttpClient http) => _http = http;

    /// <summary>Marketplaces de la cuenta: sirve para comprobar la credencial y elegir marketplace.</summary>
    public async Task<List<AmazonMarketplaceParticipationDto>> ListMarketplacesAsync(
        string credentialsJson, string region, bool sandbox, CancellationToken ct = default)
    {
        var creds = AmazonSellerCredentials.Parse(credentialsJson);
        var json = await SendAsync(creds, region, sandbox,
            new AmazonApiRequest(HttpMethod.Get, "/sellers/v1/marketplaceParticipations"), ct);
        return AmazonSellerParsers.ParseMarketplaceParticipations(json);
    }

    /// <summary>Llama a la SP-API y devuelve el cuerpo; lanza <see cref="AmazonSellerException"/> si no es 2xx.</summary>
    public async Task<string> SendAsync(
        AmazonSellerCredentials creds, string region, bool sandbox, AmazonApiRequest request, CancellationToken ct)
    {
        var response = await SendRawAsync(creds, region, sandbox, request, ct);
        if (response.IsSuccess) return response.Body;
        throw new AmazonSellerException(DescribeError(response.StatusCode, response.Body, request.Path), response.StatusCode);
    }

    /// <summary>Como <see cref="SendAsync"/> pero devuelve tambien los 4xx (ya reintentados los 429).</summary>
    public async Task<AmazonApiResponse> SendRawAsync(
        AmazonSellerCredentials creds, string region, bool sandbox, AmazonApiRequest request, CancellationToken ct)
    {
        if (!AmazonMarketplaces.IsValidRegion(region))
            throw new AmazonSellerException($"Region de Amazon no valida: '{region}' (na, eu o fe).");

        var url = AmazonMarketplaces.Endpoint(region, sandbox) + request.PathAndQuery;

        for (var attempt = 0; ; attempt++)
        {
            using var timeoutCts = new CancellationTokenSource(Timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var token = await GetAccessTokenAsync(creds, linked.Token);

            using var message = new HttpRequestMessage(request.Method, url);
            message.Headers.Add("x-amz-access-token", token);
            message.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            if (request.Body is not null)
                message.Content = new StringContent(JsonSerializer.Serialize(request.Body), Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(message, linked.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AmazonSellerException("La API de Amazon no respondio a tiempo.");
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(linked.Token);
                var status = (int)response.StatusCode;

                if (IsRetryable(response.StatusCode) && attempt < MaxRetries)
                {
                    await DelayAsync(RetryDelay(attempt, response.Headers.RetryAfter?.Delta), ct);
                    continue;
                }

                // Un 403 "Unauthorized" con el token cacheado puede ser un token revocado:
                // se olvida para que el siguiente intento pida uno nuevo.
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    TokenCache.TryRemove(creds.RefreshToken, out _);

                return new AmazonApiResponse(status, body);
            }
        }
    }

    /// <summary>Descarga un documento de informe (URL prefirmada de S3, sin cabecera de auth) y lo descomprime si viene en GZIP.</summary>
    public async Task<byte[]> DownloadDocumentAsync(string url, string? compressionAlgorithm, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
            throw new AmazonSellerException($"No se pudo descargar el documento del informe ({(int)response.StatusCode}).");

        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (!string.Equals(compressionAlgorithm, "GZIP", StringComparison.OrdinalIgnoreCase))
            return bytes;

        using var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var output = new MemoryStream();
        await input.CopyToAsync(output, ct);
        return output.ToArray();
    }

    internal static bool IsRetryable(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    /// <summary>1 s, 2 s, 4 s, 8 s... (o lo que diga Retry-After), con tope de 30 s.</summary>
    internal static TimeSpan RetryDelay(int attempt, TimeSpan? retryAfter)
    {
        var delay = retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
        return delay > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delay;
    }

    private async Task<string> GetAccessTokenAsync(AmazonSellerCredentials creds, CancellationToken ct)
    {
        if (TokenCache.TryGetValue(creds.RefreshToken, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
            return cached.Token;

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = creds.RefreshToken,
            ["client_id"] = creds.ClientId,
            ["client_secret"] = creds.ClientSecret,
        });

        using var response = await _http.PostAsync(TokenUrl, content, ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new AmazonSellerException(
                $"Login with Amazon rechazo la credencial: {ReadLwaError(json)}. " +
                "Revisa clientId, clientSecret y que el refreshToken no se haya revocado ni caducado (la autorizacion de una app en borrador dura 365 dias).");

        using var doc = JsonDocument.Parse(json);
        var token = doc.RootElement.TryGetProperty("access_token", out var t) ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(token))
            throw new AmazonSellerException("Login with Amazon no devolvio un access token.");

        var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out var s) ? s : 3600;
        TokenCache[creds.RefreshToken] = (token!, DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 300)));
        return token!;
    }

    /// <summary>Mensaje legible para un error de la SP-API, con pistas para los casos habituales.</summary>
    public static string DescribeError(int status, string body, string path)
    {
        var apiMessage = ReadSpApiError(body);
        return status switch
        {
            403 => $"Amazon denego el acceso a {path} (403): {apiMessage}. " +
                   "Comprueba que la app tiene el rol necesario para esta API en el Solution Provider Portal " +
                   "y que el vendedor la ha vuelto a autorizar despues de anadirlo.",
            404 => $"Amazon no encontro el recurso {path} (404): {apiMessage}.",
            429 => $"Amazon sigue limitando las llamadas a {path} (429) tras varios reintentos. Prueba mas tarde o reduce el volumen.",
            400 => $"Amazon rechazo la peticion a {path} (400): {apiMessage}.",
            _ => $"Amazon respondio {status} en {path}: {apiMessage}.",
        };
    }

    /// <summary>La SP-API devuelve <c>{"errors":[{"code","message","details"}]}</c>.</summary>
    public static string ReadSpApiError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Array)
            {
                var parts = errors.EnumerateArray()
                    .Select(e =>
                    {
                        var code = e.TryGetProperty("code", out var c) ? c.GetString() : null;
                        var msg = e.TryGetProperty("message", out var m) ? m.GetString() : null;
                        var details = e.TryGetProperty("details", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                        var text = string.IsNullOrWhiteSpace(code) ? msg : $"{code}: {msg}";
                        return string.IsNullOrWhiteSpace(details) ? text : $"{text} ({details})";
                    })
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
                if (parts.Count > 0) return string.Join("; ", parts);
            }
        }
        catch (JsonException) { }

        return string.IsNullOrWhiteSpace(body) ? "sin detalle" : body.Length > 300 ? body[..300] : body;
    }

    // LWA devuelve {"error":"invalid_grant","error_description":"..."}.
    private static string ReadLwaError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var err = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
            var desc = doc.RootElement.TryGetProperty("error_description", out var d) ? d.GetString() : null;
            if (err is not null) return desc is null ? err : $"{err}: {desc}";
        }
        catch (JsonException) { }
        return body.Length > 300 ? body[..300] : body;
    }
}
