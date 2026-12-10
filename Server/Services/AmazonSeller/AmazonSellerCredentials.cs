using System.Text.Json;

namespace Server.Services.AmazonSeller;

/// <summary>Error de la SP-API con un mensaje apto para mostrar al usuario.</summary>
public class AmazonSellerException(string message, int? statusCode = null) : Exception(message)
{
    public int? StatusCode { get; } = statusCode;
}

/// <summary>
/// Credencial de una app de la Selling Partner API autorizada por el vendedor:
/// Client ID y Client Secret de Login with Amazon (LWA) mas el refresh token que
/// da la autorizacion. Desde octubre de 2023 la SP-API ya no exige firmar con
/// AWS (SigV4): basta el access token de LWA.
/// Se guarda como JSON en la API key del proveedor "AmazonSeller":
/// <code>{"clientId":"amzn1.application-oa2-client...","clientSecret":"...","refreshToken":"Atzr|...","sellerId":"A1B2C3..."}</code>
/// <c>sellerId</c> (merchant token, en Seller Central: Configuracion &gt; Informacion
/// de la cuenta &gt; Tu token de vendedor) solo hace falta para Listings y SKUs.
/// </summary>
public sealed record AmazonSellerCredentials(string ClientId, string ClientSecret, string RefreshToken, string? SellerId)
{
    public static AmazonSellerCredentials Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new AmazonSellerException("La API key de Amazon Seller esta vacia: pega el JSON con clientId, clientSecret y refreshToken.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException)
        {
            throw new AmazonSellerException(
                "La API key de Amazon Seller no es un JSON valido. Formato: " +
                "{\"clientId\":\"...\",\"clientSecret\":\"...\",\"refreshToken\":\"Atzr|...\",\"sellerId\":\"...\"}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new AmazonSellerException("La API key de Amazon Seller debe ser un objeto JSON.");

            // Acepta camelCase y snake_case (los nombres que usan los SDK oficiales).
            string? Read(params string[] names)
            {
                foreach (var name in names)
                {
                    foreach (var p in root.EnumerateObject())
                    {
                        if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                        {
                            var v = p.Value.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(v)) return v;
                        }
                    }
                }
                return null;
            }

            var clientId = Read("clientId", "client_id", "lwaClientId");
            var clientSecret = Read("clientSecret", "client_secret", "lwaClientSecret");
            var refreshToken = Read("refreshToken", "refresh_token");
            var sellerId = Read("sellerId", "seller_id", "merchantId", "merchantToken");

            var missing = new List<string>();
            if (clientId is null) missing.Add("clientId");
            if (clientSecret is null) missing.Add("clientSecret");
            if (refreshToken is null) missing.Add("refreshToken");
            if (missing.Count > 0)
                throw new AmazonSellerException($"Faltan campos en la API key de Amazon Seller: {string.Join(", ", missing)}.");

            return new AmazonSellerCredentials(clientId!, clientSecret!, refreshToken!, sellerId);
        }
    }

    /// <summary>Seller ID obligatorio para las operaciones de Listings.</summary>
    public string RequireSellerId() =>
        SellerId ?? throw new AmazonSellerException(
            "Esta operacion necesita el 'sellerId' (token de vendedor) en la API key de Amazon Seller. " +
            "Lo tienes en Seller Central > Configuracion > Informacion de la cuenta > Tu token de vendedor.");
}
