using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Server.Services.AmazonSeller;

/// <summary>
/// Operacion de la SP-API que hace un modulo "Amazon Seller". Es el "modelo" del
/// modulo (<c>AiModule.ModelName</c>): en el asistente se elige como se elige un
/// modelo de IA, con una tarjeta por operacion.
/// </summary>
/// <param name="IsWrite">Cambia algo en la cuenta del vendedor (listings, mensajes a compradores).</param>
/// <param name="InputHint">Que aprovecha de la entrada, si se conecta un modulo delante.</param>
public sealed record AmazonSellerOperation(
    string Id, string Label, string Api, bool IsWrite, string Description, string InputHint);

public static class AmazonSellerOperations
{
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

    public static readonly AmazonSellerOperation[] All =
    [
        new(Orders, "Pedidos", "Orders API v2026-01-01", false,
            "Pedidos de los ultimos dias con estado, canal (FBA/FBM), total y lineas (ASIN, SKU, unidades, precio).",
            "No usa la entrada."),
        new(Inventory, "Inventario FBA", "FBA Inventory API v1", false,
            "Stock en los almacenes de Amazon por SKU: disponible, entrante, reservado y no vendible.",
            "SKUs (uno por linea) para limitar la consulta."),
        new(Catalog, "Catalogo", "Catalog Items API v2022-04-01", false,
            "Busca productos en el catalogo de Amazon por palabras clave o por ASIN/EAN/UPC/SKU: titulo, marca, categoria, ranking de ventas e imagen.",
            "Palabras clave o identificadores."),
        new(Offers, "Ofertas y Buy Box", "Product Pricing API v0", false,
            "Competencia de cada ASIN: numero de ofertas, precio mas bajo, precio de la Buy Box y quien la tiene.",
            "ASINs (se extraen del texto)."),
        new(Listings, "Mis listings", "Listings Items API v2021-08-01", false,
            "Tus publicaciones: SKU, ASIN, estado (comprable/visible), precio, stock FBM y problemas que Amazon detecta.",
            "SKUs (uno por linea) para limitar la consulta."),
        new(Fees, "Estimacion de tarifas", "Product Fees API v0", false,
            "Comision de venta y tarifa FBA estimadas para un ASIN a un precio dado: cuanto te queda por unidad.",
            "ASINs (se extraen del texto)."),
        new(Finances, "Finanzas", "Finances API v2024-06-19", false,
            "Transacciones financieras (ventas, reembolsos, tarifas, ajustes) con totales por tipo.",
            "No usa la entrada."),
        new(Reports, "Informes", "Reports API v2021-06-30", false,
            "Solicita un informe (ventas y trafico, inventario, listings, devoluciones, tarifas...), espera a que Amazon lo genere y lo descarga.",
            "No usa la entrada."),
        new(ListingUpdate, "Actualizar listing", "Listings Items API v2021-08-01 (PATCH)", true,
            "Cambia precio, stock FBM, titulo, bullets, descripcion o terminos de busqueda de un SKU. Por defecto solo valida (no publica).",
            "JSON con sku y campos a cambiar (p. ej. el copy que genera un modulo de Texto)."),
        new(ReviewRequest, "Solicitar resena", "Solicitations API v1", true,
            "Envia la solicitud oficial de resena y valoracion de vendedor de los pedidos indicados. Por defecto solo comprueba si se puede.",
            "IDs de pedido (se extraen del texto, p. ej. de un modulo Pedidos)."),
    ];

    public static AmazonSellerOperation? Find(string? id) =>
        All.FirstOrDefault(o => o.Id.Equals(id?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Informes que se pueden pedir bajo demanda y su descripcion.</summary>
    public static readonly (string Type, string Label)[] ReportTypes =
    [
        ("GET_SALES_AND_TRAFFIC_REPORT", "Ventas y trafico por ASIN (Business Reports, JSON)"),
        ("GET_FLAT_FILE_ALL_ORDERS_DATA_BY_ORDER_DATE_GENERAL", "Todos los pedidos por fecha de pedido"),
        ("GET_MERCHANT_LISTINGS_ALL_DATA", "Todos los listings"),
        ("GET_FBA_MYI_UNSUPPRESSED_INVENTORY_DATA", "Inventario FBA gestionado"),
        ("GET_LEDGER_SUMMARY_VIEW_DATA", "Resumen del libro de inventario FBA"),
        ("GET_FBA_FULFILLMENT_CUSTOMER_RETURNS_DATA", "Devoluciones FBA"),
        ("GET_FLAT_FILE_RETURNS_DATA_BY_RETURN_DATE", "Devoluciones FBM por fecha"),
        ("GET_FBA_ESTIMATED_FBA_FEES_TXT_DATA", "Tarifas FBA estimadas por SKU"),
        ("GET_FBA_STORAGE_FEE_CHARGES_DATA", "Tarifas de almacenamiento FBA"),
        ("GET_SELLER_FEEDBACK_DATA", "Valoraciones de vendedor"),
    ];
}

/// <summary>Parametros de un modulo Amazon Seller ya validados.</summary>
public sealed class AmazonSellerOptions
{
    public AmazonSellerOperation Operation { get; init; } = default!;
    public AmazonMarketplace Marketplace { get; init; } = default!;
    public bool Sandbox { get; init; }
    public string OutputFormat { get; init; } = "table";
    public int MaxResults { get; init; } = 100;

    // Ventana temporal (pedidos, finanzas, informes)
    public DateTimeOffset From { get; init; }
    public DateTimeOffset? To { get; init; }

    // Pedidos
    public List<string> FulfillmentStatuses { get; init; } = [];
    public List<string> FulfilledBy { get; init; } = [];

    // Catalogo / ofertas / tarifas / listings / inventario / resenas
    public string Keywords { get; init; } = "";
    public string IdentifierType { get; init; } = "ASIN";
    public List<string> Identifiers { get; init; } = [];
    public string ItemCondition { get; init; } = "New";
    public decimal? Price { get; init; }
    public bool FulfilledByAmazon { get; init; } = true;

    // Informes
    public string ReportType { get; init; } = "";
    public Dictionary<string, string> ReportOptions { get; init; } = [];
    public int ReportTimeoutMinutes { get; init; } = 10;

    // Escritura
    public bool ApplyChanges { get; init; }
    public List<AmazonListingChange> ListingChanges { get; init; } = [];
}

/// <summary>Cambios a aplicar en un SKU (modulo "Actualizar listing").</summary>
public sealed class AmazonListingChange
{
    public string Sku { get; set; } = "";
    public string? ProductType { get; set; }
    public decimal? Price { get; set; }
    public int? Quantity { get; set; }
    public string? Title { get; set; }
    public List<string> Bullets { get; set; } = [];
    public string? Description { get; set; }
    public string? SearchTerms { get; set; }

    public bool HasChanges =>
        Price is not null || Quantity is not null || !string.IsNullOrWhiteSpace(Title) || Bullets.Count > 0
        || !string.IsNullOrWhiteSpace(Description) || !string.IsNullOrWhiteSpace(SearchTerms);
}

public static partial class AmazonSellerConfig
{
    public static readonly string[] ValidOutputFormats = ["table", "json", "csv"];
    public static readonly string[] ValidFulfillmentStatuses =
        ["PENDING_AVAILABILITY", "PENDING", "UNSHIPPED", "PARTIALLY_SHIPPED", "SHIPPED", "CANCELLED", "UNFULFILLABLE"];
    public static readonly string[] ValidFulfilledBy = ["AMAZON", "MERCHANT"];
    public static readonly string[] ValidIdentifierTypes = ["KEYWORDS", "ASIN", "EAN", "UPC", "GTIN", "ISBN", "JAN", "SKU"];
    public static readonly string[] ValidConditions = ["New", "Used", "Collectible", "Refurbished", "Club"];

    /// <summary>Tope de resultados por ejecucion: protege los limites de llamadas de Amazon.</summary>
    public const int MaxResultsLimit = 1000;

    /// <summary>
    /// Lee la configuracion del nodo. <paramref name="inputText"/> es lo que llega
    /// por el puerto de entrada (puede estar vacio): segun la operacion aporta
    /// identificadores, palabras clave o los cambios de un listing.
    /// </summary>
    public static (AmazonSellerOptions? Options, string? Error) FromConfig(
        string? operationId, Func<string, string> config, string? inputText, DateTimeOffset now)
    {
        var operation = AmazonSellerOperations.Find(operationId);
        if (operation is null)
            return (null, $"Operacion de Amazon desconocida: '{operationId}'. Elige una de: " +
                          string.Join(", ", AmazonSellerOperations.All.Select(o => o.Id)) + ".");

        var marketplaceRaw = config("marketplace");
        var marketplace = AmazonMarketplaces.Find(string.IsNullOrWhiteSpace(marketplaceRaw) ? "ES" : marketplaceRaw);
        if (marketplace is null)
            return (null, $"Marketplace de Amazon no valido: '{marketplaceRaw}'. Usa el codigo de pais (ES, DE, FR, IT, UK, US...) o el id.");

        var outputFormat = Lower(config("outputFormat"), "table");
        if (!ValidOutputFormats.Contains(outputFormat))
            return (null, $"Formato de salida no valido: '{outputFormat}' (table, json o csv).");

        var maxResults = ParseInt(config("maxResults"), DefaultMax(operation.Id));
        if (maxResults < 1 || maxResults > MaxResultsLimit)
            return (null, $"'maxResults' debe estar entre 1 y {MaxResultsLimit}.");

        var (from, to, dateError) = ResolveWindow(operation.Id, config, now);
        if (dateError is not null) return (null, dateError);

        var input = inputText?.Trim() ?? "";

        var options = new AmazonSellerOptions
        {
            Operation = operation,
            Marketplace = marketplace,
            Sandbox = ParseBool(config("sandbox")),
            OutputFormat = outputFormat,
            MaxResults = maxResults,
            From = from,
            To = to,
            FulfillmentStatuses = ParseEnumList(config("orderStatuses"), ValidFulfillmentStatuses, out var badStatus),
            FulfilledBy = ParseEnumList(config("fulfilledBy"), ValidFulfilledBy, out var badChannel),
            ItemCondition = Pick(config("itemCondition"), ValidConditions, "New"),
            Price = ParseDecimal(config("price")),
            FulfilledByAmazon = config("fulfilledByAmazon") is var fba && (string.IsNullOrWhiteSpace(fba) || ParseBool(fba)),
            ReportType = config("reportType").Trim().ToUpperInvariant(),
            ReportOptions = ParseKeyValues(config("reportOptions")),
            ReportTimeoutMinutes = Math.Clamp(ParseInt(config("reportTimeout"), 10), 1, 30),
            ApplyChanges = ParseBool(config("applyChanges")),
            IdentifierType = Upper(config("identifierType"), operation.Id == AmazonSellerOperations.Catalog ? "KEYWORDS" : "ASIN"),
            Keywords = config("keywords").Trim(),
        };

        if (badStatus is not null) return (null, $"Estado de pedido no valido: '{badStatus}'.");
        if (badChannel is not null) return (null, $"Canal no valido: '{badChannel}' (AMAZON o MERCHANT).");

        return operation.Id switch
        {
            AmazonSellerOperations.Catalog => CompleteCatalog(options, config, input),
            AmazonSellerOperations.Offers or AmazonSellerOperations.Fees => CompleteAsins(options, config, input),
            AmazonSellerOperations.Listings or AmazonSellerOperations.Inventory => CompleteSkus(options, config, input),
            AmazonSellerOperations.ReviewRequest => CompleteOrders(options, config, input),
            AmazonSellerOperations.Reports => CompleteReport(options),
            AmazonSellerOperations.ListingUpdate => CompleteListingUpdate(options, config, input),
            _ => (options, null),
        };
    }

    private static int DefaultMax(string op) => op switch
    {
        AmazonSellerOperations.Catalog or AmazonSellerOperations.Offers or AmazonSellerOperations.Fees => 20,
        AmazonSellerOperations.Reports => 200,
        _ => 100,
    };

    /// <summary>
    /// Ventana temporal. "days" cuenta hacia atras desde ahora; "startDate"/"endDate"
    /// (yyyy-MM-dd) la fijan. Finanzas no admite mas de 180 dias por llamada.
    /// </summary>
    private static (DateTimeOffset From, DateTimeOffset? To, string? Error) ResolveWindow(
        string op, Func<string, string> config, DateTimeOffset now)
    {
        var defaultDays = op switch
        {
            AmazonSellerOperations.Orders => 7,
            _ => 30,
        };

        var startRaw = config("startDate").Trim();
        var endRaw = config("endDate").Trim();
        DateTimeOffset from;
        DateTimeOffset? to = null;

        if (!string.IsNullOrEmpty(startRaw))
        {
            if (!DateOnly.TryParseExact(startRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var s))
                return (default, null, $"'startDate' debe ser yyyy-MM-dd (recibido '{startRaw}').");
            from = new DateTimeOffset(s.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            if (!string.IsNullOrEmpty(endRaw))
            {
                if (!DateOnly.TryParseExact(endRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e))
                    return (default, null, $"'endDate' debe ser yyyy-MM-dd (recibido '{endRaw}').");
                to = new DateTimeOffset(e.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
                if (to < from) return (default, null, "'endDate' es anterior a 'startDate'.");
            }
        }
        else
        {
            var days = ParseInt(config("days"), defaultDays);
            if (days < 1 || days > 730) return (default, null, "'days' debe estar entre 1 y 730.");
            from = now.AddDays(-days);
        }

        // Amazon exige que las fechas "hasta" sean al menos 2 minutos anteriores a la llamada.
        var latest = now.AddMinutes(-3);
        if (to is { } t && t > latest) to = latest;
        if (from > latest) return (default, null, "La fecha de inicio es futura.");

        if (op == AmazonSellerOperations.Finances && ((to ?? now) - from).TotalDays > 180)
            return (default, null, "Finanzas admite como mucho 180 dias por consulta: reduce 'days' o las fechas.");

        return (from, to, null);
    }

    private static (AmazonSellerOptions?, string?) CompleteCatalog(AmazonSellerOptions o, Func<string, string> config, string input)
    {
        if (!ValidIdentifierTypes.Contains(o.IdentifierType))
            return (null, $"Tipo de identificador no valido: '{o.IdentifierType}'.");

        if (o.IdentifierType == "KEYWORDS")
        {
            var keywords = !string.IsNullOrWhiteSpace(o.Keywords) ? o.Keywords : FirstLine(input);
            if (string.IsNullOrWhiteSpace(keywords))
                return (null, "Indica las palabras clave a buscar en el catalogo (o conecta un modulo que las envie).");
            return (Clone(o, keywords: Truncate(keywords, 200)), null);
        }

        var ids = MergeIdentifiers(config("identifiers"), o.IdentifierType == "ASIN" ? ExtractAsins(input) : ExtractList(input));
        if (ids.Count == 0) return (null, $"Indica al menos un identificador {o.IdentifierType}.");
        return (Clone(o, identifiers: ids), null);
    }

    private static (AmazonSellerOptions?, string?) CompleteAsins(AmazonSellerOptions o, Func<string, string> config, string input)
    {
        var configured = ExtractAsins(config("identifiers"));
        var ids = MergeIdentifiers("", configured.Concat(ExtractAsins(input)));
        if (ids.Count == 0)
            return (null, "Indica al menos un ASIN (en la configuracion o desde el modulo conectado).");
        if (o.Operation.Id == AmazonSellerOperations.Fees && o.Price is null or <= 0)
            return (null, "Indica el precio de venta con el que estimar las tarifas.");
        return (Clone(o, identifiers: ids.Take(o.MaxResults).ToList()), null);
    }

    private static (AmazonSellerOptions?, string?) CompleteSkus(AmazonSellerOptions o, Func<string, string> config, string input) =>
        (Clone(o, identifiers: MergeIdentifiers(config("identifiers"), ExtractList(input))), null);

    private static (AmazonSellerOptions?, string?) CompleteOrders(AmazonSellerOptions o, Func<string, string> config, string input)
    {
        var ids = MergeIdentifiers("", ExtractOrderIds(config("identifiers")).Concat(ExtractOrderIds(input)));
        if (ids.Count == 0)
            return (null, "No hay IDs de pedido (formato 123-1234567-1234567) en la configuracion ni en la entrada.");
        return (Clone(o, identifiers: ids.Take(o.MaxResults).ToList()), null);
    }

    private static (AmazonSellerOptions?, string?) CompleteReport(AmazonSellerOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.ReportType))
            return (null, "Elige el tipo de informe.");
        if (!Regex.IsMatch(o.ReportType, "^[A-Z0-9_]+$"))
            return (null, $"Tipo de informe no valido: '{o.ReportType}'.");
        return (o, null);
    }

    private static (AmazonSellerOptions?, string?) CompleteListingUpdate(AmazonSellerOptions o, Func<string, string> config, string input)
    {
        var fromConfig = new AmazonListingChange
        {
            Sku = config("sku").Trim(),
            ProductType = NullIfEmpty(config("productType")),
            Price = ParseDecimal(config("price")),
            Quantity = ParseNullableInt(config("quantity")),
            Title = NullIfEmpty(config("title")),
            Bullets = SplitLines(config("bullets")),
            Description = NullIfEmpty(config("description")),
            SearchTerms = NullIfEmpty(config("searchTerms")),
        };

        List<AmazonListingChange> changes;
        try
        {
            changes = ParseListingChanges(input, fromConfig);
        }
        catch (JsonException ex)
        {
            return (null, $"La entrada no es un JSON de cambios valido: {ex.Message}");
        }

        if (changes.Count == 0) changes = [fromConfig];

        foreach (var c in changes)
        {
            if (string.IsNullOrWhiteSpace(c.Sku))
                return (null, "Falta el SKU a actualizar (en la configuracion o como \"sku\" en el JSON de entrada).");
            if (!c.HasChanges)
                return (null, $"No hay ningun cambio para el SKU '{c.Sku}': indica precio, stock, titulo, bullets, descripcion o terminos de busqueda.");
            if (c.Price is <= 0) return (null, $"Precio no valido para '{c.Sku}'.");
            if (c.Quantity is < 0) return (null, $"Stock no valido para '{c.Sku}'.");
            if (c.Bullets.Count > 10) return (null, $"Amazon admite como mucho 10 bullets ('{c.Sku}' tiene {c.Bullets.Count}).");
        }

        if (changes.Count > o.MaxResults)
            return (null, $"La entrada trae {changes.Count} SKUs y el limite es {o.MaxResults}.");

        return (Clone(o, changes: changes), null);
    }

    /// <summary>
    /// La entrada puede ser un objeto JSON o una lista de ellos (tambien dentro de un
    /// bloque ```json```, como lo suelen devolver los modulos de Texto). Cada campo
    /// que falte se toma de la configuracion del nodo.
    /// </summary>
    internal static List<AmazonListingChange> ParseListingChanges(string input, AmazonListingChange defaults)
    {
        var json = ExtractJson(input);
        if (json is null) return [];

        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray().ToList()
            : [doc.RootElement];

        var result = new List<AmazonListingChange>();
        foreach (var item in items.Where(i => i.ValueKind == JsonValueKind.Object))
        {
            string? Str(params string[] names)
            {
                foreach (var n in names)
                    foreach (var p in item.EnumerateObject())
                        if (p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
                            return p.Value.ValueKind switch
                            {
                                JsonValueKind.String => NullIfEmpty(p.Value.GetString()),
                                JsonValueKind.Number => p.Value.GetRawText(),
                                _ => null,
                            };
                return null;
            }

            List<string>? Bullets()
            {
                foreach (var p in item.EnumerateObject())
                {
                    if (!p.Name.Equals("bullets", StringComparison.OrdinalIgnoreCase)
                        && !p.Name.Equals("bullet_points", StringComparison.OrdinalIgnoreCase)
                        && !p.Name.Equals("bulletPoints", StringComparison.OrdinalIgnoreCase)) continue;
                    if (p.Value.ValueKind == JsonValueKind.Array)
                        return p.Value.EnumerateArray()
                            .Where(b => b.ValueKind == JsonValueKind.String)
                            .Select(b => b.GetString()!.Trim())
                            .Where(b => b.Length > 0).ToList();
                    if (p.Value.ValueKind == JsonValueKind.String)
                        return SplitLines(p.Value.GetString());
                }
                return null;
            }

            result.Add(new AmazonListingChange
            {
                Sku = Str("sku", "sellerSku") ?? defaults.Sku,
                ProductType = Str("productType") ?? defaults.ProductType,
                Price = ParseDecimal(Str("price")) ?? defaults.Price,
                Quantity = ParseNullableInt(Str("quantity", "stock")) ?? defaults.Quantity,
                Title = Str("title", "itemName", "item_name") ?? defaults.Title,
                Bullets = Bullets() ?? defaults.Bullets,
                Description = Str("description", "productDescription") ?? defaults.Description,
                SearchTerms = Str("searchTerms", "keywords", "genericKeyword") ?? defaults.SearchTerms,
            });
        }
        return result;
    }

    // ─── Extraccion de identificadores ───

    [GeneratedRegex(@"\b(B0[A-Z0-9]{8}|\d{9}[\dX])\b")]
    private static partial Regex AsinRegex();

    [GeneratedRegex(@"\b\d{3}-\d{7}-\d{7}\b")]
    private static partial Regex OrderIdRegex();

    public static List<string> ExtractAsins(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] :
        AsinRegex().Matches(text.ToUpperInvariant()).Select(m => m.Value).Distinct().ToList();

    public static List<string> ExtractOrderIds(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] :
        OrderIdRegex().Matches(text).Select(m => m.Value).Distinct().ToList();

    /// <summary>
    /// Lista libre (SKUs, EAN...): un JSON con strings u objetos con "sku", o valores
    /// separados por lineas, comas o punto y coma.
    /// </summary>
    public static List<string> ExtractList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var json = ExtractJson(text);
        if (json is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement];
                var values = items.Select(i => i.ValueKind switch
                    {
                        JsonValueKind.String => i.GetString(),
                        JsonValueKind.Object when i.TryGetProperty("sku", out var s) => s.GetString(),
                        _ => null,
                    })
                    .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).Distinct().ToList();
                if (values.Count > 0) return values;
            }
            catch (JsonException) { }
        }

        return text.Split(['\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(v => v.Length is > 0 and <= 40 && !v.Contains(' '))
            .Distinct()
            .ToList();
    }

    private static List<string> MergeIdentifiers(string configured, IEnumerable<string> fromInput) =>
        ExtractList(configured).Concat(fromInput).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>JSON de la entrada, quitando un posible bloque ```json ... ```.</summary>
    internal static string? ExtractJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        var fence = Regex.Match(t, @"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase);
        if (fence.Success) t = fence.Groups[1].Value.Trim();
        return t.StartsWith('{') || t.StartsWith('[') ? t : null;
    }

    // ─── Utilidades ───

    private static AmazonSellerOptions Clone(
        AmazonSellerOptions o, string? keywords = null, List<string>? identifiers = null, List<AmazonListingChange>? changes = null) => new()
    {
        Operation = o.Operation,
        Marketplace = o.Marketplace,
        Sandbox = o.Sandbox,
        OutputFormat = o.OutputFormat,
        MaxResults = o.MaxResults,
        From = o.From,
        To = o.To,
        FulfillmentStatuses = o.FulfillmentStatuses,
        FulfilledBy = o.FulfilledBy,
        Keywords = keywords ?? o.Keywords,
        IdentifierType = o.IdentifierType,
        Identifiers = identifiers ?? o.Identifiers,
        ItemCondition = o.ItemCondition,
        Price = o.Price,
        FulfilledByAmazon = o.FulfilledByAmazon,
        ReportType = o.ReportType,
        ReportOptions = o.ReportOptions,
        ReportTimeoutMinutes = o.ReportTimeoutMinutes,
        ApplyChanges = o.ApplyChanges,
        ListingChanges = changes ?? o.ListingChanges,
    };

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static List<string> SplitLines(string? s) =>
        string.IsNullOrWhiteSpace(s) ? [] :
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.TrimStart('-', '*', '•', ' ')).Where(l => l.Length > 0).ToList();

    private static string Lower(string? s, string fallback) => string.IsNullOrWhiteSpace(s) ? fallback : s.Trim().ToLowerInvariant();
    private static string Upper(string? s, string fallback) => string.IsNullOrWhiteSpace(s) ? fallback : s.Trim().ToUpperInvariant();

    private static string Pick(string? s, string[] valid, string fallback) =>
        valid.FirstOrDefault(v => v.Equals(s?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? fallback;

    internal static bool ParseBool(string? s) =>
        s?.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "si" or "on";

    private static int ParseInt(string? s, int fallback) =>
        int.TryParse(s?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static int? ParseNullableInt(string? s) =>
        int.TryParse(s?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>Acepta "19.99" y "19,99".</summary>
    internal static decimal? ParseDecimal(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var normalized = s.Trim().Replace(',', '.');
        return decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static List<string> ParseEnumList(string? raw, string[] valid, out string? invalid)
    {
        invalid = null;
        var result = new List<string>();
        foreach (var part in (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = valid.FirstOrDefault(v => v.Equals(part, StringComparison.OrdinalIgnoreCase));
            if (match is null) { invalid = part; return []; }
            if (!result.Contains(match)) result.Add(match);
        }
        return result;
    }

    /// <summary>"clave=valor" por linea (opciones de informe, p. ej. dateGranularity=DAY).</summary>
    private static Dictionary<string, string> ParseKeyValues(string? raw)
    {
        var map = new Dictionary<string, string>();
        foreach (var line in (raw ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            map[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        return map;
    }
}
