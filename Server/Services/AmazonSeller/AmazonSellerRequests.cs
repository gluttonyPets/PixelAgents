using System.Globalization;

namespace Server.Services.AmazonSeller;

/// <summary>
/// Construccion de las llamadas a la SP-API de cada operacion. Son funciones puras
/// (sin red) para poder probar rutas, parametros y cuerpos.
/// </summary>
public static class AmazonSellerRequests
{
    private static readonly HttpMethod Patch = new("PATCH");

    public static string Iso(DateTimeOffset d) =>
        d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static List<KeyValuePair<string, string>> Q(params (string Key, string? Value)[] items) =>
        items.Where(i => !string.IsNullOrEmpty(i.Value))
            .Select(i => new KeyValuePair<string, string>(i.Key, i.Value!))
            .ToList();

    private static string? Join(IEnumerable<string> values)
    {
        var list = values.ToList();
        return list.Count == 0 ? null : string.Join(",", list);
    }

    /// <summary>Orders v2026-01-01 searchOrders. FULFILLMENT trae el estado y PROCEEDS el total.</summary>
    public static AmazonApiRequest SearchOrders(AmazonSellerOptions o, int pageSize, string? paginationToken) =>
        new(HttpMethod.Get, "/orders/2026-01-01/orders", Q(
            ("createdAfter", Iso(o.From)),
            ("createdBefore", o.To is { } to ? Iso(to) : null),
            ("marketplaceIds", o.Marketplace.Id),
            ("fulfillmentStatuses", Join(o.FulfillmentStatuses)),
            ("fulfilledBy", Join(o.FulfilledBy)),
            ("maxResultsPerPage", Math.Clamp(pageSize, 1, 100).ToString(CultureInfo.InvariantCulture)),
            ("includedData", "FULFILLMENT,PROCEEDS"),
            ("paginationToken", paginationToken)));

    /// <summary>FBA Inventory v1 getInventorySummaries (hasta 50 SKUs por llamada).</summary>
    public static AmazonApiRequest InventorySummaries(AmazonSellerOptions o, IReadOnlyList<string> skus, string? nextToken) =>
        new(HttpMethod.Get, "/fba/inventory/v1/summaries", Q(
            ("details", "true"),
            ("granularityType", "Marketplace"),
            ("granularityId", o.Marketplace.Id),
            ("marketplaceIds", o.Marketplace.Id),
            ("sellerSkus", Join(skus)),
            ("nextToken", nextToken)));

    /// <summary>Catalog Items v2022-04-01 searchCatalogItems (20 resultados o identificadores por pagina).</summary>
    public static AmazonApiRequest SearchCatalog(
        AmazonSellerOptions o, IReadOnlyList<string> identifiers, string? sellerId, string? pageToken)
    {
        var byKeywords = o.IdentifierType == "KEYWORDS";
        return new(HttpMethod.Get, "/catalog/2022-04-01/items", Q(
            ("marketplaceIds", o.Marketplace.Id),
            ("includedData", "summaries,salesRanks,images"),
            ("keywords", byKeywords ? o.Keywords : null),
            ("identifiers", byKeywords ? null : Join(identifiers)),
            ("identifiersType", byKeywords ? null : o.IdentifierType),
            ("sellerId", !byKeywords && o.IdentifierType == "SKU" ? sellerId : null),
            ("pageSize", byKeywords ? Math.Min(20, o.MaxResults).ToString(CultureInfo.InvariantCulture) : null),
            ("pageToken", pageToken)));
    }

    /// <summary>Product Pricing v0 getItemOffersBatch: hasta 20 ASINs en una llamada.</summary>
    public static AmazonApiRequest ItemOffersBatch(AmazonSellerOptions o, IReadOnlyList<string> asins) =>
        new(HttpMethod.Post, "/batches/products/pricing/v0/itemOffers", Body: new Dictionary<string, object>
        {
            ["requests"] = asins.Select(a => new Dictionary<string, object>
            {
                ["uri"] = $"/products/pricing/v0/items/{Uri.EscapeDataString(a)}/offers",
                ["method"] = "GET",
                ["MarketplaceId"] = o.Marketplace.Id,
                ["ItemCondition"] = o.ItemCondition,
                ["CustomerType"] = "Consumer",
            }).ToList(),
        });

    /// <summary>Listings Items v2021-08-01 searchListingsItems (20 por pagina).</summary>
    public static AmazonApiRequest SearchListings(
        AmazonSellerOptions o, string sellerId, IReadOnlyList<string> skus, string? pageToken) =>
        new(HttpMethod.Get, $"/listings/2021-08-01/items/{Uri.EscapeDataString(sellerId)}", Q(
            ("marketplaceIds", o.Marketplace.Id),
            ("includedData", "summaries,offers,fulfillmentAvailability,issues"),
            ("identifiers", Join(skus)),
            ("identifiersType", skus.Count > 0 ? "SKU" : null),
            ("pageSize", "20"),
            ("pageToken", pageToken)));

    /// <summary>Product Fees v0 getMyFeesEstimates: hasta 20 estimaciones por llamada.</summary>
    public static AmazonApiRequest FeesEstimates(AmazonSellerOptions o, IReadOnlyList<string> asins) =>
        new(HttpMethod.Post, "/products/fees/v0/feesEstimate", Body: asins.Select(a => new Dictionary<string, object>
        {
            ["IdType"] = "ASIN",
            ["IdValue"] = a,
            ["FeesEstimateRequest"] = new Dictionary<string, object>
            {
                ["MarketplaceId"] = o.Marketplace.Id,
                ["IsAmazonFulfilled"] = o.FulfilledByAmazon,
                ["Identifier"] = a,
                ["PriceToEstimateFees"] = new Dictionary<string, object>
                {
                    ["ListingPrice"] = new Dictionary<string, object>
                    {
                        ["CurrencyCode"] = o.Marketplace.Currency,
                        ["Amount"] = o.Price ?? 0m,
                    },
                },
            },
        }).ToList());

    /// <summary>Finances v2024-06-19 listTransactions.</summary>
    public static AmazonApiRequest ListTransactions(AmazonSellerOptions o, string? nextToken) =>
        new(HttpMethod.Get, "/finances/2024-06-19/transactions", Q(
            ("postedAfter", Iso(o.From)),
            ("postedBefore", o.To is { } to ? Iso(to) : null),
            ("marketplaceId", o.Marketplace.Id),
            ("nextToken", nextToken)));

    /// <summary>Reports v2021-06-30 createReport.</summary>
    public static AmazonApiRequest CreateReport(AmazonSellerOptions o)
    {
        var body = new Dictionary<string, object>
        {
            ["reportType"] = o.ReportType,
            ["marketplaceIds"] = new[] { o.Marketplace.Id },
            ["dataStartTime"] = Iso(o.From),
        };
        if (o.To is { } to) body["dataEndTime"] = Iso(to);
        if (o.ReportOptions.Count > 0) body["reportOptions"] = o.ReportOptions;
        return new(HttpMethod.Post, "/reports/2021-06-30/reports", Body: body);
    }

    public static AmazonApiRequest GetReport(string reportId) =>
        new(HttpMethod.Get, $"/reports/2021-06-30/reports/{Uri.EscapeDataString(reportId)}");

    public static AmazonApiRequest GetReportDocument(string documentId) =>
        new(HttpMethod.Get, $"/reports/2021-06-30/documents/{Uri.EscapeDataString(documentId)}");

    /// <summary>Listings Items getListingsItem, solo para saber el productType del SKU.</summary>
    public static AmazonApiRequest GetListing(AmazonSellerOptions o, string sellerId, string sku) =>
        new(HttpMethod.Get, $"/listings/2021-08-01/items/{Uri.EscapeDataString(sellerId)}/{Uri.EscapeDataString(sku)}", Q(
            ("marketplaceIds", o.Marketplace.Id),
            ("includedData", "summaries")));

    /// <summary>
    /// Listings Items patchListingsItem. Sin <see cref="AmazonSellerOptions.ApplyChanges"/>
    /// va con <c>mode=VALIDATION_PREVIEW</c>: Amazon valida y devuelve los problemas sin publicar nada.
    /// </summary>
    public static AmazonApiRequest PatchListing(AmazonSellerOptions o, string sellerId, AmazonListingChange change, string productType) =>
        new(Patch, $"/listings/2021-08-01/items/{Uri.EscapeDataString(sellerId)}/{Uri.EscapeDataString(change.Sku)}", Q(
            ("marketplaceIds", o.Marketplace.Id),
            ("includedData", "issues"),
            ("mode", o.ApplyChanges ? null : "VALIDATION_PREVIEW")),
            new Dictionary<string, object>
            {
                ["productType"] = productType,
                ["patches"] = BuildPatches(o.Marketplace, change),
            });

    /// <summary>Parches JSON del listing con los nombres de atributo de Amazon.</summary>
    public static List<Dictionary<string, object>> BuildPatches(AmazonMarketplace m, AmazonListingChange c)
    {
        var patches = new List<Dictionary<string, object>>();

        void Replace(string attribute, object value) => patches.Add(new()
        {
            ["op"] = "replace",
            ["path"] = $"/attributes/{attribute}",
            ["value"] = value,
        });

        Dictionary<string, object> Localized(string text) => new()
        {
            ["value"] = text,
            ["language_tag"] = m.LanguageTag,
            ["marketplace_id"] = m.Id,
        };

        if (c.Price is { } price)
            Replace("purchasable_offer", new[]
            {
                new Dictionary<string, object>
                {
                    ["marketplace_id"] = m.Id,
                    ["currency"] = m.Currency,
                    ["our_price"] = new[] { new Dictionary<string, object>
                    {
                        ["schedule"] = new[] { new Dictionary<string, object> { ["value_with_tax"] = price } },
                    } },
                },
            });

        if (c.Quantity is { } quantity)
            Replace("fulfillment_availability", new[]
            {
                new Dictionary<string, object> { ["fulfillment_channel_code"] = "DEFAULT", ["quantity"] = quantity },
            });

        if (!string.IsNullOrWhiteSpace(c.Title))
            Replace("item_name", new[] { Localized(c.Title.Trim()) });

        if (c.Bullets.Count > 0)
            Replace("bullet_point", c.Bullets.Select(Localized).ToArray());

        if (!string.IsNullOrWhiteSpace(c.Description))
            Replace("product_description", new[] { Localized(c.Description.Trim()) });

        if (!string.IsNullOrWhiteSpace(c.SearchTerms))
            Replace("generic_keyword", new[] { Localized(c.SearchTerms.Trim()) });

        return patches;
    }

    /// <summary>Solicitations v1 getSolicitationActionsForOrder: que solicitudes admite el pedido.</summary>
    public static AmazonApiRequest SolicitationActions(AmazonSellerOptions o, string orderId) =>
        new(HttpMethod.Get, $"/solicitations/v1/orders/{Uri.EscapeDataString(orderId)}", Q(("marketplaceIds", o.Marketplace.Id)));

    /// <summary>Solicitations v1 createProductReviewAndSellerFeedbackSolicitation (una por pedido).</summary>
    public static AmazonApiRequest CreateReviewSolicitation(AmazonSellerOptions o, string orderId) =>
        new(HttpMethod.Post,
            $"/solicitations/v1/orders/{Uri.EscapeDataString(orderId)}/solicitations/productReviewAndSellerFeedback",
            Q(("marketplaceIds", o.Marketplace.Id)));
}
