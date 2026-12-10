using System.Text.Json;

namespace Client.Models;

/// <summary>
/// Configuracion del modulo "Amazon Seller" (Selling Partner API). Se guarda como
/// JSON en <c>AiModule.Configuration</c>; las claves coinciden con las que lee
/// <c>AmazonSellerConfig.FromConfig</c> en el servidor. La operacion no va aqui:
/// es el "modelo" del modulo (<c>ModelName</c>). Los valores van como texto para
/// poder dejarlos vacios y para que admitan variables <c>{{clave}}</c>.
/// </summary>
public class AmazonSellerConfig
{
    public const string ModuleType = "AmazonSeller";
    public const string Provider = "AmazonSeller";

    // Operaciones (= modelos del modulo)
    public const string Orders = "amazon-orders";
    public const string Inventory = "amazon-inventory";
    public const string Catalog = "amazon-catalog";
    public const string Offers = "amazon-offers";
    public const string Listings = "amazon-listings";
    public const string Fees = "amazon-fees";
    public const string Finances = "amazon-finances";
    public const string Reports = "amazon-reports";
    public const string ListingUpdate = "amazon-listing-update";
    public const string ReviewRequest = "amazon-review-request";

    public static bool IsWrite(string? operation) => operation is ListingUpdate or ReviewRequest;

    // Comunes
    public string Marketplace { get; set; } = "ES";
    public bool Sandbox { get; set; }
    public string OutputFormat { get; set; } = "table";
    public string MaxResults { get; set; } = "";

    // Periodo
    public string Days { get; set; } = "";
    public string StartDate { get; set; } = "";
    public string EndDate { get; set; } = "";

    // Pedidos
    public List<string> OrderStatuses { get; set; } = [];
    public string FulfilledBy { get; set; } = "";

    // Catalogo, ofertas, tarifas, listings, inventario, resenas
    public string IdentifierType { get; set; } = "KEYWORDS";
    public string Keywords { get; set; } = "";
    public string Identifiers { get; set; } = "";
    public string ItemCondition { get; set; } = "New";
    public string Price { get; set; } = "";
    public bool FulfilledByAmazon { get; set; } = true;

    // Informes
    public string ReportType { get; set; } = "GET_SALES_AND_TRAFFIC_REPORT";
    public string ReportOptions { get; set; } = "";
    public string ReportTimeout { get; set; } = "";

    // Actualizar listing
    public string Sku { get; set; } = "";
    public string ProductType { get; set; } = "";
    public string Quantity { get; set; } = "";
    public string Title { get; set; } = "";
    public string Bullets { get; set; } = "";
    public string Description { get; set; } = "";
    public string SearchTerms { get; set; } = "";

    /// <summary>Operaciones de escritura: sin esto solo se valida contra Amazon.</summary>
    public bool ApplyChanges { get; set; }

    public static readonly (string Value, string Label)[] MarketplaceOptions =
    [
        ("ES", "Amazon.es (Espana)"), ("DE", "Amazon.de (Alemania)"), ("FR", "Amazon.fr (Francia)"),
        ("IT", "Amazon.it (Italia)"), ("UK", "Amazon.co.uk (Reino Unido)"), ("NL", "Amazon.nl (Paises Bajos)"),
        ("BE", "Amazon.com.be (Belgica)"), ("IE", "Amazon.ie (Irlanda)"), ("SE", "Amazon.se (Suecia)"),
        ("PL", "Amazon.pl (Polonia)"), ("TR", "Amazon.com.tr (Turquia)"), ("AE", "Amazon.ae (Emiratos)"),
        ("SA", "Amazon.sa (Arabia Saudi)"), ("EG", "Amazon.eg (Egipto)"), ("ZA", "Amazon.co.za (Sudafrica)"),
        ("IN", "Amazon.in (India)"), ("US", "Amazon.com (EE. UU.)"), ("CA", "Amazon.ca (Canada)"),
        ("MX", "Amazon.com.mx (Mexico)"), ("BR", "Amazon.com.br (Brasil)"), ("JP", "Amazon.co.jp (Japon)"),
        ("AU", "Amazon.com.au (Australia)"), ("SG", "Amazon.sg (Singapur)"),
    ];

    /// <summary>Region de la SP-API de cada marketplace (para listar los de la cuenta).</summary>
    public static string RegionOf(string marketplace) => marketplace switch
    {
        "US" or "CA" or "MX" or "BR" => "na",
        "JP" or "AU" or "SG" => "fe",
        _ => "eu",
    };

    public static readonly (string Value, string Label)[] OrderStatusOptions =
    [
        ("PENDING", "Pendiente de pago"),
        ("UNSHIPPED", "Sin enviar"),
        ("PARTIALLY_SHIPPED", "Enviado en parte"),
        ("SHIPPED", "Enviado"),
        ("CANCELLED", "Cancelado"),
        ("UNFULFILLABLE", "No se puede enviar"),
        ("PENDING_AVAILABILITY", "Preventa"),
    ];

    public static readonly (string Value, string Label)[] FulfilledByOptions =
    [
        ("", "Todos"),
        ("AMAZON", "Logistica de Amazon (FBA)"),
        ("MERCHANT", "Envio propio (FBM)"),
    ];

    public static readonly (string Value, string Label)[] IdentifierTypeOptions =
    [
        ("KEYWORDS", "Palabras clave"),
        ("ASIN", "ASIN"),
        ("EAN", "EAN"),
        ("UPC", "UPC"),
        ("GTIN", "GTIN"),
        ("ISBN", "ISBN"),
        ("SKU", "SKU (tuyos)"),
    ];

    public static readonly (string Value, string Label)[] ConditionOptions =
    [
        ("New", "Nuevo"), ("Used", "Usado"), ("Refurbished", "Reacondicionado"), ("Collectible", "Coleccionable"),
    ];

    public static readonly (string Value, string Label)[] ReportTypeOptions =
    [
        ("GET_SALES_AND_TRAFFIC_REPORT", "Ventas y trafico por ASIN (Business Reports)"),
        ("GET_FLAT_FILE_ALL_ORDERS_DATA_BY_ORDER_DATE_GENERAL", "Todos los pedidos por fecha"),
        ("GET_MERCHANT_LISTINGS_ALL_DATA", "Todos los listings"),
        ("GET_FBA_MYI_UNSUPPRESSED_INVENTORY_DATA", "Inventario FBA gestionado"),
        ("GET_LEDGER_SUMMARY_VIEW_DATA", "Resumen del libro de inventario FBA"),
        ("GET_FBA_FULFILLMENT_CUSTOMER_RETURNS_DATA", "Devoluciones FBA"),
        ("GET_FLAT_FILE_RETURNS_DATA_BY_RETURN_DATE", "Devoluciones FBM"),
        ("GET_FBA_ESTIMATED_FBA_FEES_TXT_DATA", "Tarifas FBA estimadas por SKU"),
        ("GET_FBA_STORAGE_FEE_CHARGES_DATA", "Tarifas de almacenamiento FBA"),
        ("GET_SELLER_FEEDBACK_DATA", "Valoraciones de vendedor"),
    ];

    public static readonly (string Value, string Label)[] OutputFormatOptions =
    [
        ("table", "Tabla legible (para un modulo de texto)"),
        ("json", "JSON"),
        ("csv", "CSV"),
    ];

    public void ToggleStatus(string status, bool selected)
    {
        if (selected && !OrderStatuses.Contains(status)) OrderStatuses.Add(status);
        else if (!selected) OrderStatuses.Remove(status);
    }

    /// <summary>Se escriben solo los valores con contenido; el servidor pone los de por defecto.</summary>
    public string ToJson()
    {
        var map = new Dictionary<string, string>
        {
            ["marketplace"] = Marketplace,
            ["outputFormat"] = OutputFormat,
        };

        void Set(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) map[key] = value.Trim();
        }

        if (Sandbox) map["sandbox"] = "true";
        if (ApplyChanges) map["applyChanges"] = "true";
        if (!FulfilledByAmazon) map["fulfilledByAmazon"] = "false";
        Set("maxResults", MaxResults);
        Set("days", Days);
        Set("startDate", StartDate);
        Set("endDate", EndDate);
        Set("orderStatuses", string.Join(",", OrderStatuses));
        Set("fulfilledBy", FulfilledBy);
        Set("identifierType", IdentifierType);
        Set("keywords", Keywords);
        Set("identifiers", Identifiers);
        Set("itemCondition", ItemCondition);
        Set("price", Price);
        Set("reportType", ReportType);
        Set("reportOptions", ReportOptions);
        Set("reportTimeout", ReportTimeout);
        Set("sku", Sku);
        Set("productType", ProductType);
        Set("quantity", Quantity);
        Set("title", Title);
        Set("bullets", Bullets);
        Set("description", Description);
        Set("searchTerms", SearchTerms);

        return JsonSerializer.Serialize(map);
    }

    public static AmazonSellerConfig FromJson(string? json)
    {
        var cfg = new AmazonSellerConfig();
        if (string.IsNullOrWhiteSpace(json)) return cfg;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return cfg;

            string? Read(string key) =>
                root.TryGetProperty(key, out var v)
                    ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()
                    : null;
            bool ReadBool(string key, bool fallback) =>
                Read(key)?.Trim().ToLowerInvariant() switch { "true" => true, "false" => false, _ => fallback };

            cfg.Marketplace = Read("marketplace") ?? cfg.Marketplace;
            cfg.Sandbox = ReadBool("sandbox", false);
            cfg.ApplyChanges = ReadBool("applyChanges", false);
            cfg.FulfilledByAmazon = ReadBool("fulfilledByAmazon", true);
            cfg.OutputFormat = Read("outputFormat") ?? cfg.OutputFormat;
            cfg.MaxResults = Read("maxResults") ?? "";
            cfg.Days = Read("days") ?? "";
            cfg.StartDate = Read("startDate") ?? "";
            cfg.EndDate = Read("endDate") ?? "";
            if (Read("orderStatuses") is { } statuses)
                cfg.OrderStatuses = statuses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            cfg.FulfilledBy = Read("fulfilledBy") ?? "";
            cfg.IdentifierType = Read("identifierType") ?? cfg.IdentifierType;
            cfg.Keywords = Read("keywords") ?? "";
            cfg.Identifiers = Read("identifiers") ?? "";
            cfg.ItemCondition = Read("itemCondition") ?? cfg.ItemCondition;
            cfg.Price = Read("price") ?? "";
            cfg.ReportType = Read("reportType") ?? cfg.ReportType;
            cfg.ReportOptions = Read("reportOptions") ?? "";
            cfg.ReportTimeout = Read("reportTimeout") ?? "";
            cfg.Sku = Read("sku") ?? "";
            cfg.ProductType = Read("productType") ?? "";
            cfg.Quantity = Read("quantity") ?? "";
            cfg.Title = Read("title") ?? "";
            cfg.Bullets = Read("bullets") ?? "";
            cfg.Description = Read("description") ?? "";
            cfg.SearchTerms = Read("searchTerms") ?? "";
        }
        catch (JsonException) { }

        return cfg;
    }

    /// <summary>Error de validacion al crear el modulo, o null.</summary>
    public string? Validate(string? operation)
    {
        switch (operation)
        {
            case Fees when string.IsNullOrWhiteSpace(Price):
                return "Indica el precio de venta con el que estimar las tarifas.";
            case Reports when string.IsNullOrWhiteSpace(ReportType):
                return "Elige el tipo de informe.";
        }
        return null;
    }
}
