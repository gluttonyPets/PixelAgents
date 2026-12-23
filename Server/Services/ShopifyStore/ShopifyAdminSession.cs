using System.Text.Json;
using Server.Services.Shopify;

namespace Server.Services.ShopifyStore;

/// <summary>Error de una operacion del modulo Shopify, con un mensaje pensado para el usuario.</summary>
public class ShopifyStoreException(string message) : Exception(message);

/// <summary>
/// Lo que el runner necesita de la Admin GraphQL API: ejecutar una operacion y
/// recibir su <c>data</c>. Los tests lo sustituyen por respuestas grabadas.
/// </summary>
public interface IShopifyAdminApi
{
    /// <summary>Ejecuta la operacion y devuelve el objeto <c>data</c> (clonado, sin documento que liberar).</summary>
    Task<JsonElement> ExecuteAsync(string query, object? variables, CancellationToken ct);
}

/// <summary>
/// Sesion contra la Admin GraphQL API de una tienda con un token ya obtenido.
/// Reintenta cuando Shopify limita (429 o error THROTTLED) y ante errores 5xx;
/// traduce los errores de permisos a un mensaje con el scope que falta.
/// </summary>
public sealed class ShopifyAdminSession : IShopifyAdminApi
{
    /// <summary>Version estable de la Admin API que usa el modulo (vigente hasta octubre de 2027).</summary>
    public const string ApiVersion = "2026-10";
    private const int MaxAttempts = 5;

    private readonly ShopifyService _service;
    private readonly string _token;

    public string ShopDomain { get; }

    /// <summary>Espera entre reintentos; los tests la anulan.</summary>
    public Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    internal ShopifyAdminSession(ShopifyService service, string shopDomain, string token)
    {
        _service = service;
        ShopDomain = shopDomain;
        _token = token;
    }

    public async Task<JsonElement> ExecuteAsync(string query, object? variables, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(variables is null ? new { query } : (object)new { query, variables });
        for (var attempt = 1; ; attempt++)
        {
            var (status, json, retryAfter) = await _service.SendGraphQlAsync(ShopDomain, _token, ApiVersion, body, ct);
            var retryable = status == 429 || status >= 500;
            if (!retryable && status is >= 200 and < 300)
            {
                var (data, error, throttled) = ReadResponse(json);
                if (!throttled)
                {
                    if (error is not null) throw new ShopifyStoreException(error);
                    return data;
                }
                retryable = true;
            }

            if (!retryable)
                throw new ShopifyStoreException(DescribeHttpError(status, json));
            if (attempt >= MaxAttempts)
                throw new ShopifyStoreException(
                    $"Shopify sigue limitando las llamadas ({status}) tras {MaxAttempts} intentos. Prueba con menos resultados o mas tarde.");

            await DelayAsync(retryAfter ?? TimeSpan.FromSeconds(Math.Min(20, Math.Pow(2, attempt))), ct);
        }
    }

    /// <summary>
    /// Lee una respuesta 200: devuelve <c>data</c>, o el error legible, o que Shopify
    /// ha limitado la llamada (THROTTLED, se reintenta).
    /// </summary>
    public static (JsonElement Data, string? Error, bool Throttled) ReadResponse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return (default, "Shopify devolvio una respuesta que no es JSON.", false); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                var codes = errors.EnumerateArray()
                    .Select(e => e.TryGetProperty("extensions", out var x) && x.TryGetProperty("code", out var c) ? c.GetString() : null)
                    .ToList();
                if (codes.Contains("THROTTLED"))
                    return (default, null, true);

                var messages = string.Join("; ", errors.EnumerateArray()
                    .Select(e => e.TryGetProperty("message", out var m) ? m.GetString() : null)
                    .Where(m => !string.IsNullOrWhiteSpace(m)));
                if (codes.Contains("ACCESS_DENIED") || messages.Contains("access denied", StringComparison.OrdinalIgnoreCase))
                    messages += " · Falta un permiso (scope) en la app de Shopify: revisa la lista del modulo y reinstala la app tras anadirlo.";
                return (default, $"Shopify: {messages}", false);
            }

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return (default, "Shopify no devolvio datos.", false);
            return (data.Clone(), null, false);
        }
    }

    private static string DescribeHttpError(int status, string body)
    {
        var hint = status switch
        {
            401 => "El token no es valido: revisa el Client ID y el Client Secret de la conexion.",
            402 => "La tienda esta congelada o sin plan de pago.",
            403 => "La app no tiene permiso para esta operacion: anade el scope que falta y reinstalala.",
            404 => "No se encuentra la tienda: usa el dominio .myshopify.com.",
            423 => "La tienda esta bloqueada.",
            _ => null,
        };
        var snippet = body.Length > 300 ? body[..300] : body;
        return $"Shopify respondio {status}. {hint} {snippet}".Trim();
    }
}
