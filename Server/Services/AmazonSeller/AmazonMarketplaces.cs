namespace Server.Services.AmazonSeller;

/// <summary>
/// Marketplace de Amazon: su id de la SP-API, la region (endpoint) que lo sirve,
/// la moneda y el idioma por defecto de los atributos de un listing.
/// </summary>
public sealed record AmazonMarketplace(
    string Code, string Id, string Name, string Region, string Currency, string LanguageTag);

/// <summary>
/// Catalogo de marketplaces y endpoints de la Selling Partner API. La region no
/// se pide al usuario: sale del marketplace elegido, que es lo que de verdad
/// conoce (un vendedor de Amazon.es esta en Europa).
/// </summary>
public static class AmazonMarketplaces
{
    public const string NorthAmerica = "na";
    public const string Europe = "eu";
    public const string FarEast = "fe";

    public static readonly AmazonMarketplace[] All =
    [
        // Europa (incluye Oriente Medio e India)
        new("ES", "A1RKKUPIHCS9HS", "Amazon.es", Europe, "EUR", "es_ES"),
        new("DE", "A1PA6795UKMFR9", "Amazon.de", Europe, "EUR", "de_DE"),
        new("FR", "A13V1IB3VIYZZH", "Amazon.fr", Europe, "EUR", "fr_FR"),
        new("IT", "APJ6JRA9NG5V4", "Amazon.it", Europe, "EUR", "it_IT"),
        new("UK", "A1F83G8C2ARO7P", "Amazon.co.uk", Europe, "GBP", "en_GB"),
        new("NL", "A1805IZSGTT6HS", "Amazon.nl", Europe, "EUR", "nl_NL"),
        new("BE", "AMEN7PMS3EDWL", "Amazon.com.be", Europe, "EUR", "fr_BE"),
        new("IE", "A28R8C7NBKEWEB", "Amazon.ie", Europe, "EUR", "en_IE"),
        new("SE", "A2NODRKZP88ZB9", "Amazon.se", Europe, "SEK", "sv_SE"),
        new("PL", "A1C3SOZRARQ6R3", "Amazon.pl", Europe, "PLN", "pl_PL"),
        new("TR", "A33AVAJ2PDY3EV", "Amazon.com.tr", Europe, "TRY", "tr_TR"),
        new("AE", "A2VIGQ35RCS4UG", "Amazon.ae", Europe, "AED", "en_AE"),
        new("SA", "A17E79C6D8DWNP", "Amazon.sa", Europe, "SAR", "ar_SA"),
        new("EG", "ARBP9OOSHTCHU", "Amazon.eg", Europe, "EGP", "ar_EG"),
        new("ZA", "AE08WJ6YKNBMC", "Amazon.co.za", Europe, "ZAR", "en_ZA"),
        new("IN", "A21TJRUUN4KGV", "Amazon.in", Europe, "INR", "en_IN"),
        // Norteamerica y Sudamerica
        new("US", "ATVPDKIKX0DER", "Amazon.com", NorthAmerica, "USD", "en_US"),
        new("CA", "A2EUQ1WTGCTBG2", "Amazon.ca", NorthAmerica, "CAD", "en_CA"),
        new("MX", "A1AM78C64UM0Y8", "Amazon.com.mx", NorthAmerica, "MXN", "es_MX"),
        new("BR", "A2Q3Y263D00KWC", "Amazon.com.br", NorthAmerica, "BRL", "pt_BR"),
        // Lejano Oriente
        new("JP", "A1VC38T7YXB528", "Amazon.co.jp", FarEast, "JPY", "ja_JP"),
        new("AU", "A39IBJ37TRP1C6", "Amazon.com.au", FarEast, "AUD", "en_AU"),
        new("SG", "A19VAU5U5O7RUS", "Amazon.sg", FarEast, "SGD", "en_SG"),
    ];

    /// <summary>Busca por codigo de pais ("ES", "GB" se acepta como "UK") o por id de marketplace.</summary>
    public static AmazonMarketplace? Find(string? codeOrId)
    {
        if (string.IsNullOrWhiteSpace(codeOrId)) return null;
        var value = codeOrId.Trim();
        if (value.Equals("GB", StringComparison.OrdinalIgnoreCase)) value = "UK";

        return All.FirstOrDefault(m =>
            m.Code.Equals(value, StringComparison.OrdinalIgnoreCase)
            || m.Id.Equals(value, StringComparison.Ordinal));
    }

    public static bool IsValidRegion(string? region) => region is NorthAmerica or Europe or FarEast;

    /// <summary>Endpoint de la SP-API para la region; el sandbox devuelve respuestas fijas de ejemplo.</summary>
    public static string Endpoint(string region, bool sandbox) =>
        $"https://{(sandbox ? "sandbox." : "")}sellingpartnerapi-{region}.amazon.com";
}
