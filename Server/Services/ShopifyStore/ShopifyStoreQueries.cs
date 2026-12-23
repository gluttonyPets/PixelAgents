using System.Globalization;

namespace Server.Services.ShopifyStore;

/// <summary>
/// Operaciones GraphQL del modulo Shopify y las busquedas (<c>query:</c>) que las
/// filtran. Los tamanos de pagina mantienen cada llamada por debajo del coste
/// maximo de 1000 puntos de la Admin API (las conexiones anidadas multiplican).
/// </summary>
public static class ShopifyStoreQueries
{
    public const int ProductsPage = 100;
    public const int OrdersPage = 30;
    public const int SalesByProductPage = 20;
    public const int SalesByDayPage = 100;
    public const int CustomersPage = 100;
    public const int VariantsPage = 100;
    public const int CollectionsPage = 100;
    /// <summary>Lineas por pedido que se leen; si hay mas se avisa.</summary>
    public const int LineItemsPerOrder = 10;
    /// <summary>SKUs por busqueda (sku:A OR sku:B ...) para no pasar el largo maximo de la query.</summary>
    public const int SkusPerSearch = 25;

    public const string Shop = """
        query { shop { name currencyCode myshopifyDomain primaryDomain { url } } }
        """;

    public const string Products = """
        query($first: Int!, $after: String, $query: String) {
          products(first: $first, after: $after, query: $query, sortKey: UPDATED_AT, reverse: true) {
            nodes {
              id title handle status vendor productType tags totalInventory tracksInventory updatedAt onlineStoreUrl
              variantsCount { count }
              priceRangeV2 { minVariantPrice { amount currencyCode } maxVariantPrice { amount currencyCode } }
            }
            pageInfo { hasNextPage endCursor }
          }
        }
        """;

    public const string Orders = """
        query($first: Int!, $after: String, $query: String) {
          orders(first: $first, after: $after, query: $query, sortKey: CREATED_AT, reverse: true) {
            nodes {
              id name createdAt cancelledAt displayFinancialStatus displayFulfillmentStatus email sourceName
              subtotalLineItemsQuantity
              totalPriceSet { shopMoney { amount currencyCode } }
              customer { displayName }
              lineItems(first: 10) { nodes { title sku quantity } pageInfo { hasNextPage } }
            }
            pageInfo { hasNextPage endCursor }
          }
        }
        """;

    public const string SalesByProduct = """
        query($first: Int!, $after: String, $query: String) {
          orders(first: $first, after: $after, query: $query, sortKey: CREATED_AT) {
            nodes {
              createdAt cancelledAt subtotalLineItemsQuantity
              totalPriceSet { shopMoney { amount currencyCode } }
              totalDiscountsSet { shopMoney { amount } }
              totalRefundedSet { shopMoney { amount } }
              lineItems(first: 10) { nodes { title sku quantity discountedTotalSet { shopMoney { amount } } } pageInfo { hasNextPage } }
            }
            pageInfo { hasNextPage endCursor }
          }
        }
        """;

    public const string SalesByDay = """
        query($first: Int!, $after: String, $query: String) {
          orders(first: $first, after: $after, query: $query, sortKey: CREATED_AT) {
            nodes {
              createdAt cancelledAt subtotalLineItemsQuantity
              totalPriceSet { shopMoney { amount currencyCode } }
              totalDiscountsSet { shopMoney { amount } }
              totalRefundedSet { shopMoney { amount } }
            }
            pageInfo { hasNextPage endCursor }
          }
        }
        """;

    public const string Customers = """
        query($first: Int!, $after: String, $query: String) {
          customers(first: $first, after: $after, query: $query, sortKey: UPDATED_AT, reverse: true) {
            nodes {
              id displayName numberOfOrders createdAt tags state
              defaultEmailAddress { emailAddress marketingState }
              amountSpent { amount currencyCode }
              defaultAddress { city countryCodeV2 }
              lastOrder { name createdAt }
            }
            pageInfo { hasNextPage endCursor }
          }
        }
        """;

    public const string Variants = """
        query($first: Int!, $after: String, $query: String) {
          productVariants(first: $first, after: $after, query: $query, sortKey: INVENTORY_QUANTITY) {
            nodes {
              id title sku inventoryQuantity price availableForSale
              inventoryItem { tracked }
              product { title handle status }
            }
            pageInfo { hasNextPage endCursor }
          }
        }
        """;

    public const string Collections = """
        query($first: Int!, $after: String, $query: String) {
          collections(first: $first, after: $after, query: $query, sortKey: TITLE) {
            nodes { id title handle updatedAt sortOrder productsCount { count } }
            pageInfo { hasNextPage endCursor }
          }
        }
        """;

    private const string ProductFields = """
        fragment ProductFields on Product {
          id title handle status vendor productType tags descriptionHtml
          seo { title description }
          variants(first: 50) { nodes { id title sku price compareAtPrice } }
        }
        """;

    public const string ProductByIdentifier = """
        query($identifier: ProductIdentifierInput!) {
          productByIdentifier(identifier: $identifier) { ...ProductFields }
        }
        """ + "\n" + ProductFields;

    public const string ProductBySku = """
        query($query: String!) {
          productVariants(first: 1, query: $query) { nodes { product { ...ProductFields } } }
        }
        """ + "\n" + ProductFields;

    public const string ProductCreate = """
        mutation($product: ProductCreateInput!) {
          productCreate(product: $product) {
            product { id handle title status onlineStorePreviewUrl variants(first: 1) { nodes { id } } }
            userErrors { field message }
          }
        }
        """;

    public const string ProductUpdate = """
        mutation($product: ProductUpdateInput!) {
          productUpdate(product: $product) {
            product { id handle title status }
            userErrors { field message }
          }
        }
        """;

    public const string VariantsBulkUpdate = """
        mutation($productId: ID!, $variants: [ProductVariantsBulkInput!]!) {
          productVariantsBulkUpdate(productId: $productId, variants: $variants) {
            productVariants { id price compareAtPrice sku }
            userErrors { field message }
          }
        }
        """;

    public const string DiscountCodeBasicCreate = """
        mutation($discount: DiscountCodeBasicInput!) {
          discountCodeBasicCreate(basicCodeDiscount: $discount) {
            codeDiscountNode { id }
            userErrors { field code message }
          }
        }
        """;

    // ─── Busquedas ───

    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string? Join(params string?[] parts)
    {
        var joined = string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
        return joined == "" ? null : joined;
    }

    public static string? ProductsSearch(ShopifyStoreOptions o) =>
        Join(o.Query, o.ProductStatus == "" ? null : $"status:{o.ProductStatus}");

    /// <summary>Pedidos del periodo con los filtros de estado y la busqueda libre.</summary>
    public static string? OrdersSearch(ShopifyStoreOptions o) =>
        Join(
            $"created_at:>='{Iso(o.From)}'",
            o.To is { } to ? $"created_at:<='{Iso(to)}'" : null,
            o.FinancialStatus == "" ? null : $"financial_status:{o.FinancialStatus}",
            o.FulfillmentStatus == "" ? null : $"fulfillment_status:{o.FulfillmentStatus}",
            o.Query);

    /// <summary>Ventas: los pedidos del periodo menos los de prueba.</summary>
    public static string? SalesSearch(ShopifyStoreOptions o) =>
        Join($"created_at:>='{Iso(o.From)}'", o.To is { } to ? $"created_at:<='{Iso(to)}'" : null, "test:false", o.Query);

    /// <summary>Una busqueda por grupo de SKUs, o una sola con la busqueda libre si no hay SKUs.</summary>
    public static List<string?> VariantSearches(ShopifyStoreOptions o)
    {
        if (o.Skus.Count == 0) return [Join(o.Query)];
        return o.Skus.Chunk(SkusPerSearch)
            .Select(chunk => Join("(" + string.Join(" OR ", chunk.Select(s => "sku:" + ShopifyStoreConfig.QuoteSearch(s))) + ")", o.Query))
            .ToList();
    }

    public static object Page(int first, string? after, string? query) => new { first, after, query };

    // ─── Entradas de las mutaciones ───

    /// <summary>Datos de producto (crear o actualizar) sin los de la variante.</summary>
    public static Dictionary<string, object?> ProductInput(ShopifyProductChange c, string? id = null)
    {
        var input = new Dictionary<string, object?>();
        if (id is not null) input["id"] = id;
        if (c.Title is not null) input["title"] = c.Title;
        if (c.DescriptionHtml is not null) input["descriptionHtml"] = c.DescriptionHtml;
        if (c.Vendor is not null) input["vendor"] = c.Vendor;
        if (c.ProductType is not null) input["productType"] = c.ProductType;
        if (c.Tags is not null) input["tags"] = c.Tags;
        if (c.Status is not null) input["status"] = c.Status;
        // Al crear, el handle elegido se respeta; al actualizar el handle solo localiza.
        if (id is null && c.Handle is not null) input["handle"] = c.Handle;
        if (c.SeoTitle is not null || c.SeoDescription is not null)
        {
            var seo = new Dictionary<string, object?>();
            if (c.SeoTitle is not null) seo["title"] = c.SeoTitle;
            if (c.SeoDescription is not null) seo["description"] = c.SeoDescription;
            input["seo"] = seo;
        }
        return input;
    }

    /// <summary>Precio, precio de comparacion y (al crear) SKU de una variante.</summary>
    public static Dictionary<string, object?> VariantInput(string variantId, ShopifyProductChange c, bool includeSku)
    {
        var input = new Dictionary<string, object?> { ["id"] = variantId };
        if (c.Price is { } p) input["price"] = Money(p);
        if (c.CompareAtPrice is { } cp) input["compareAtPrice"] = cp == 0 ? null : Money(cp);
        if (includeSku && c.Sku is not null) input["inventoryItem"] = new Dictionary<string, object?> { ["sku"] = c.Sku };
        return input;
    }

    public static Dictionary<string, object?> DiscountInput(ShopifyDiscountSpec d)
    {
        object value = d.ValueType == "percentage"
            ? new Dictionary<string, object?> { ["percentage"] = (double)(d.Value / 100m) }
            : new Dictionary<string, object?>
            {
                ["discountAmount"] = new Dictionary<string, object?> { ["amount"] = Money(d.Value), ["appliesOnEachItem"] = false },
            };

        var input = new Dictionary<string, object?>
        {
            ["title"] = d.Title,
            ["code"] = d.Code,
            ["startsAt"] = Iso(d.StartsAt),
            ["context"] = new Dictionary<string, object?> { ["all"] = "ALL" },
            ["customerGets"] = new Dictionary<string, object?>
            {
                ["value"] = value,
                ["items"] = new Dictionary<string, object?> { ["all"] = true },
            },
            ["appliesOncePerCustomer"] = d.OncePerCustomer,
        };
        if (d.EndsAt is { } end) input["endsAt"] = Iso(end);
        if (d.UsageLimit is { } limit) input["usageLimit"] = limit;
        if (d.MinimumSubtotal is { } min)
            input["minimumRequirement"] = new Dictionary<string, object?>
            {
                ["subtotal"] = new Dictionary<string, object?> { ["greaterThanOrEqualToSubtotal"] = Money(min) },
            };
        return input;
    }

    public static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>Acepta un id numerico o un GID y devuelve el GID de producto.</summary>
    public static string ProductGid(string id) =>
        id.StartsWith("gid://", StringComparison.OrdinalIgnoreCase) ? id : $"gid://shopify/Product/{id.Trim()}";
}
