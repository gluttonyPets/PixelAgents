using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Server.Services.ShopifyStore;

/// <summary>
/// Operacion de la Admin API que hace un modulo "Shopify". Es el "modelo" del
/// modulo (<c>AiModule.ModelName</c>): en el asistente se elige como un modelo de
/// IA, con una tarjeta por operacion.
/// </summary>
/// <param name="IsWrite">Cambia algo en la tienda (productos, descuentos, mutaciones).</param>
/// <param name="Scopes">Permisos de la app de Shopify que necesita la operacion.</param>
/// <param name="InputHint">Que aprovecha de la entrada, si se conecta un modulo delante.</param>
public sealed record ShopifyStoreOperation(
    string Id, string Label, bool IsWrite, string Scopes, string Description, string InputHint);

public static class ShopifyStoreOperations
{
    public const string Products = "shopify-products";
    public const string Orders = "shopify-orders";
    public const string Customers = "shopify-customers";
    public const string Inventory = "shopify-inventory";
    public const string Collections = "shopify-collections";
    public const string Sales = "shopify-sales";
    public const string ProductCreate = "shopify-product-create";
    public const string ProductUpdate = "shopify-product-update";
    public const string DiscountCreate = "shopify-discount-create";
    public const string GraphQl = "shopify-graphql";

    public static readonly ShopifyStoreOperation[] All =
    [
        new(Products, "Productos", false, "read_products",
            "Productos de la tienda: estado, tipo, proveedor, precio, stock total, variantes, etiquetas y URL.",
            "Texto a buscar (primera linea) si no hay busqueda configurada."),
        new(Orders, "Pedidos", false, "read_orders (read_all_orders para mas de 60 dias)",
            "Pedidos del periodo: cliente, estado de pago y de envio, unidades, total y productos.",
            "No usa la entrada."),
        new(Customers, "Clientes", false, "read_customers",
            "Clientes: email, numero de pedidos, gasto total, pais, etiquetas y fecha de alta.",
            "Texto a buscar (primera linea) si no hay busqueda configurada."),
        new(Inventory, "Inventario", false, "read_products, read_inventory",
            "Stock por variante y SKU, con aviso de las agotadas y de las que bajan del umbral.",
            "SKUs (uno por linea) para limitar la consulta."),
        new(Collections, "Colecciones", false, "read_products",
            "Colecciones de la tienda con su numero de productos.",
            "No usa la entrada."),
        new(Sales, "Resumen de ventas", false, "read_orders (read_all_orders para mas de 60 dias)",
            "Ventas del periodo: ingresos, pedidos, ticket medio, descuentos y reembolsos, por producto o por dia.",
            "No usa la entrada."),
        new(ProductCreate, "Crear producto", true, "write_products",
            "Crea uno o varios productos (titulo, descripcion, precio, SKU, etiquetas, SEO). Por defecto como borrador y en modo prueba.",
            "JSON con los campos del producto (p. ej. el que genera un modulo de Texto)."),
        new(ProductUpdate, "Actualizar producto", true, "write_products",
            "Cambia titulo, descripcion, etiquetas, estado, SEO o precio de productos existentes. En modo prueba muestra el antes y el despues.",
            "JSON con handle, id o sku y los campos a cambiar."),
        new(DiscountCreate, "Crear descuento", true, "write_discounts",
            "Crea un codigo de descuento (porcentaje o importe fijo) con fechas, limite de usos y pedido minimo. Por defecto en modo prueba.",
            "Codigo del descuento (primera linea) si no hay uno configurado."),
        new(GraphQl, "Consulta GraphQL", false, "los que pida la consulta",
            "Cualquier consulta de la Admin API de Shopify escrita a mano. Las mutaciones solo se ejecutan con 'Aplicar cambios'.",
            "La consulta, si no hay una configurada."),
    ];

    public static ShopifyStoreOperation? Find(string? id) =>
        All.FirstOrDefault(o => o.Id.Equals(id?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Parametros de un modulo Shopify ya validados.</summary>
public sealed class ShopifyStoreOptions
{
    public ShopifyStoreOperation Operation { get; init; } = default!;
    public string OutputFormat { get; init; } = "table";
    public int MaxResults { get; init; } = 100;

    /// <summary>Busqueda en la sintaxis de Shopify (p. ej. <c>tag:verano vendor:Acme</c>).</summary>
    public string Query { get; init; } = "";

    // Periodo (pedidos, ventas)
    public DateTimeOffset From { get; init; }
    public DateTimeOffset? To { get; init; }

    // Productos
    public string ProductStatus { get; init; } = "";

    // Pedidos
    public string FinancialStatus { get; init; } = "";
    public string FulfillmentStatus { get; init; } = "";

    // Inventario
    public List<string> Skus { get; init; } = [];
    public int LowStockThreshold { get; init; } = 5;

    // Ventas
    public string GroupBy { get; init; } = "product";

    // Escritura
    public bool ApplyChanges { get; init; }
    public List<ShopifyProductChange> ProductChanges { get; init; } = [];
    public ShopifyDiscountSpec? Discount { get; init; }

    // GraphQL
    public string GraphQlQuery { get; init; } = "";
    public string? GraphQlVariables { get; init; }
    public bool GraphQlIsMutation { get; init; }
}

/// <summary>Producto a crear o cambios a aplicar en uno existente. <c>null</c> = no se toca.</summary>
public sealed class ShopifyProductChange
{
    // Localizar el producto (actualizar): id GID o numerico, handle o SKU de una variante.
    public string? Id { get; set; }
    public string? Handle { get; set; }
    public string? Sku { get; set; }

    public string? Title { get; set; }
    public string? DescriptionHtml { get; set; }
    public string? Vendor { get; set; }
    public string? ProductType { get; set; }
    public List<string>? Tags { get; set; }
    public string? Status { get; set; }
    public string? SeoTitle { get; set; }
    public string? SeoDescription { get; set; }
    public decimal? Price { get; set; }
    public decimal? CompareAtPrice { get; set; }

    public bool HasProductFields =>
        Title is not null || DescriptionHtml is not null || Vendor is not null || ProductType is not null
        || Tags is not null || Status is not null || SeoTitle is not null || SeoDescription is not null;

    public bool HasVariantFields => Price is not null || CompareAtPrice is not null;

    /// <summary>Como se identifica en tablas y mensajes.</summary>
    public string Reference => Handle ?? Id ?? Sku ?? Title ?? "(sin identificar)";
}

/// <summary>Codigo de descuento a crear (discountCodeBasicCreate).</summary>
public sealed class ShopifyDiscountSpec
{
    public string Code { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>"percentage" (0-100) o "amount" (importe fijo en la moneda de la tienda).</summary>
    public string ValueType { get; init; } = "percentage";
    public decimal Value { get; init; }
    public DateTimeOffset StartsAt { get; init; }
    public DateTimeOffset? EndsAt { get; init; }
    public int? UsageLimit { get; init; }
    public bool OncePerCustomer { get; init; }
    public decimal? MinimumSubtotal { get; init; }
}

public static class ShopifyStoreConfig
{
    public static readonly string[] ValidOutputFormats = ["table", "json", "csv"];
    public static readonly string[] ValidProductStatuses = ["ACTIVE", "DRAFT", "ARCHIVED", "UNLISTED"];
    public static readonly string[] ValidFinancialStatuses =
        ["paid", "pending", "authorized", "partially_paid", "partially_refunded", "refunded", "voided", "expired"];
    public static readonly string[] ValidFulfillmentStatuses =
        ["unfulfilled", "unshipped", "partial", "shipped", "fulfilled", "scheduled", "on_hold"];

    /// <summary>Tope de resultados por ejecucion: protege el limite de coste de la API de Shopify.</summary>
    public const int MaxResultsLimit = 2500;
    /// <summary>Productos que se crean o actualizan como mucho en una ejecucion.</summary>
    public const int MaxWrites = 50;

    /// <summary>
    /// Lee la configuracion del nodo. <paramref name="inputText"/> es lo que llega
    /// por el puerto de entrada (puede estar vacio).
    /// </summary>
    public static (ShopifyStoreOptions? Options, string? Error) FromConfig(
        string? operationId, Func<string, string> config, string? inputText, DateTimeOffset now)
    {
        var operation = ShopifyStoreOperations.Find(operationId);
        if (operation is null)
            return (null, $"Operacion de Shopify desconocida: '{operationId}'. Elige una de: " +
                          string.Join(", ", ShopifyStoreOperations.All.Select(o => o.Id)) + ".");

        var outputFormat = Lower(config("outputFormat"), operation.Id == ShopifyStoreOperations.GraphQl ? "json" : "table");
        if (!ValidOutputFormats.Contains(outputFormat))
            return (null, $"Formato de salida no valido: '{outputFormat}' (table, json o csv).");

        var maxResults = ParseInt(config("maxResults"), DefaultMax(operation.Id));
        if (maxResults < 1 || maxResults > MaxResultsLimit)
            return (null, $"'maxResults' debe estar entre 1 y {MaxResultsLimit}.");

        var input = inputText?.Trim() ?? "";
        var query = config("query").Trim();

        DateTimeOffset from = default;
        DateTimeOffset? to = null;
        if (operation.Id is ShopifyStoreOperations.Orders or ShopifyStoreOperations.Sales)
        {
            var (f, t, dateError) = ResolveWindow(operation.Id, config, now);
            if (dateError is not null) return (null, dateError);
            (from, to) = (f, t);
        }

        var productStatus = config("status").Trim().ToUpperInvariant();
        if (productStatus != "" && !ValidProductStatuses.Contains(productStatus))
            return (null, $"Estado de producto no valido: '{productStatus}' (ACTIVE, DRAFT, ARCHIVED o UNLISTED).");

        var financial = config("financialStatus").Trim().ToLowerInvariant();
        if (financial != "" && !ValidFinancialStatuses.Contains(financial))
            return (null, $"Estado de pago no valido: '{financial}'.");
        var fulfillment = config("fulfillmentStatus").Trim().ToLowerInvariant();
        if (fulfillment != "" && !ValidFulfillmentStatuses.Contains(fulfillment))
            return (null, $"Estado de envio no valido: '{fulfillment}'.");

        var groupBy = Lower(config("groupBy"), "product");
        if (groupBy is not ("product" or "day"))
            return (null, $"Agrupacion no valida: '{groupBy}' (product o day).");

        var threshold = ParseInt(config("lowStockThreshold"), 5);
        if (threshold < 0) return (null, "'lowStockThreshold' no puede ser negativo.");

        // Busqueda libre: si no hay una configurada, la primera linea de la entrada.
        if (query == "" && operation.Id is ShopifyStoreOperations.Products or ShopifyStoreOperations.Customers)
            query = Truncate(FirstLine(input), 200);

        var options = new ShopifyStoreOptions
        {
            Operation = operation,
            OutputFormat = outputFormat,
            MaxResults = maxResults,
            Query = query,
            From = from,
            To = to,
            ProductStatus = productStatus,
            FinancialStatus = financial,
            FulfillmentStatus = fulfillment,
            LowStockThreshold = threshold,
            GroupBy = groupBy,
            ApplyChanges = ParseBool(config("applyChanges")),
            Skus = operation.Id == ShopifyStoreOperations.Inventory
                ? ExtractList(config("skus")).Concat(ExtractList(input)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : [],
        };

        return operation.Id switch
        {
            ShopifyStoreOperations.ProductCreate or ShopifyStoreOperations.ProductUpdate => CompleteProducts(options, config, input),
            ShopifyStoreOperations.DiscountCreate => CompleteDiscount(options, config, input, now),
            ShopifyStoreOperations.GraphQl => CompleteGraphQl(options, config, input),
            _ => (options, null),
        };
    }

    private static int DefaultMax(string op) => op switch
    {
        ShopifyStoreOperations.Sales => 1000,
        ShopifyStoreOperations.Inventory => 250,
        ShopifyStoreOperations.ProductCreate or ShopifyStoreOperations.ProductUpdate => 20,
        _ => 100,
    };

    /// <summary>
    /// Ventana temporal. "days" cuenta hacia atras desde ahora; "startDate"/"endDate"
    /// (yyyy-MM-dd) la fijan.
    /// </summary>
    private static (DateTimeOffset From, DateTimeOffset? To, string? Error) ResolveWindow(
        string op, Func<string, string> config, DateTimeOffset now)
    {
        var startRaw = config("startDate").Trim();
        var endRaw = config("endDate").Trim();
        if (startRaw == "")
        {
            var days = ParseInt(config("days"), op == ShopifyStoreOperations.Orders ? 7 : 30);
            if (days < 1 || days > 3650) return (default, null, "'days' debe estar entre 1 y 3650.");
            return (now.AddDays(-days), null, null);
        }

        if (!DateOnly.TryParseExact(startRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var s))
            return (default, null, $"'startDate' debe ser yyyy-MM-dd (recibido '{startRaw}').");
        var from = new DateTimeOffset(s.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        if (from > now) return (default, null, "La fecha de inicio es futura.");
        if (endRaw == "") return (from, null, null);

        if (!DateOnly.TryParseExact(endRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e))
            return (default, null, $"'endDate' debe ser yyyy-MM-dd (recibido '{endRaw}').");
        var to = new DateTimeOffset(e.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        if (to < from) return (default, null, "'endDate' es anterior a 'startDate'.");
        return (from, to, null);
    }

    private static (ShopifyStoreOptions?, string?) CompleteProducts(ShopifyStoreOptions o, Func<string, string> config, string input)
    {
        var isCreate = o.Operation.Id == ShopifyStoreOperations.ProductCreate;
        var defaults = new ShopifyProductChange
        {
            Id = NullIfEmpty(config("productId")),
            Handle = NullIfEmpty(config("handle")),
            Sku = NullIfEmpty(config("sku")),
            Title = NullIfEmpty(config("title")),
            DescriptionHtml = NullIfEmpty(config("descriptionHtml")),
            Vendor = NullIfEmpty(config("vendor")),
            ProductType = NullIfEmpty(config("productType")),
            Tags = ParseTags(config("tags")),
            Status = NullIfEmpty(config("status"))?.ToUpperInvariant(),
            SeoTitle = NullIfEmpty(config("seoTitle")),
            SeoDescription = NullIfEmpty(config("seoDescription")),
            Price = ParseDecimal(config("price")),
            CompareAtPrice = ParseDecimal(config("compareAtPrice")),
        };

        List<ShopifyProductChange> changes;
        try
        {
            changes = ParseProductChanges(input, defaults);
        }
        catch (JsonException ex)
        {
            return (null, $"La entrada no es un JSON de producto valido: {ex.Message}");
        }
        if (changes.Count == 0) changes = [defaults];

        foreach (var c in changes)
        {
            if (isCreate)
            {
                if (string.IsNullOrWhiteSpace(c.Title))
                    return (null, "Falta el titulo del producto (en la configuracion o como \"title\" en el JSON de entrada).");
                c.Status ??= "DRAFT";
            }
            else
            {
                if (c.Id is null && c.Handle is null && c.Sku is null)
                    return (null, "Indica que producto cambiar: 'handle', 'id' o 'sku' (en la configuracion o en el JSON de entrada).");
                if (!c.HasProductFields && !c.HasVariantFields)
                    return (null, $"No hay ningun cambio para '{c.Reference}': indica titulo, descripcion, etiquetas, estado, SEO o precio.");
            }
            if (c.Status is { } st && !ValidProductStatuses.Contains(st))
                return (null, $"Estado no valido para '{c.Reference}': '{st}' (ACTIVE, DRAFT, ARCHIVED o UNLISTED).");
            if (c.Price is <= 0) return (null, $"Precio no valido para '{c.Reference}'.");
            if (c.CompareAtPrice is < 0) return (null, $"Precio de comparacion no valido para '{c.Reference}'.");
        }

        var limit = Math.Min(o.MaxResults, MaxWrites);
        if (changes.Count > limit)
            return (null, $"La entrada trae {changes.Count} productos y el limite por ejecucion es {limit}.");

        return (With(o, changes: changes), null);
    }

    private static (ShopifyStoreOptions?, string?) CompleteDiscount(
        ShopifyStoreOptions o, Func<string, string> config, string input, DateTimeOffset now)
    {
        var code = NullIfEmpty(config("code")) ?? FirstLine(input);
        code = code.Trim();
        if (code == "") return (null, "Indica el codigo del descuento (o conecta un modulo que lo envie).");
        if (code.Length > 255 || code.Any(char.IsWhiteSpace))
            return (null, $"Codigo de descuento no valido: '{Truncate(code, 40)}' (sin espacios, hasta 255 caracteres).");

        var valueType = Lower(config("valueType"), "percentage");
        if (valueType is not ("percentage" or "amount"))
            return (null, $"Tipo de descuento no valido: '{valueType}' (percentage o amount).");
        var value = ParseDecimal(config("value"));
        if (value is null or <= 0) return (null, "Indica el valor del descuento (mayor que 0).");
        if (valueType == "percentage" && value > 100) return (null, "Un porcentaje no puede pasar de 100.");

        var startsAt = now;
        var startRaw = config("startDate").Trim();
        if (startRaw != "")
        {
            if (!DateOnly.TryParseExact(startRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var s))
                return (null, $"'startDate' debe ser yyyy-MM-dd (recibido '{startRaw}').");
            startsAt = new DateTimeOffset(s.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        }

        DateTimeOffset? endsAt = null;
        var endRaw = config("endDate").Trim();
        if (endRaw != "")
        {
            if (!DateOnly.TryParseExact(endRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e))
                return (null, $"'endDate' debe ser yyyy-MM-dd (recibido '{endRaw}').");
            endsAt = new DateTimeOffset(e.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
            if (endsAt < startsAt) return (null, "La fecha de fin es anterior a la de inicio.");
        }

        var usageLimit = ParseNullableInt(config("usageLimit"));
        if (usageLimit is < 1) return (null, "'usageLimit' debe ser al menos 1 (vacio = sin limite).");
        var minimum = ParseDecimal(config("minimumSubtotal"));
        if (minimum is < 0) return (null, "El pedido minimo no puede ser negativo.");

        var spec = new ShopifyDiscountSpec
        {
            Code = code,
            Title = NullIfEmpty(config("discountTitle")) ?? code,
            ValueType = valueType,
            Value = value.Value,
            StartsAt = startsAt,
            EndsAt = endsAt,
            UsageLimit = usageLimit,
            OncePerCustomer = ParseBool(config("oncePerCustomer")),
            MinimumSubtotal = minimum is > 0 ? minimum : null,
        };
        return (With(o, discount: spec), null);
    }

    private static (ShopifyStoreOptions?, string?) CompleteGraphQl(ShopifyStoreOptions o, Func<string, string> config, string input)
    {
        var query = NullIfEmpty(config("graphql")) ?? ExtractGraphQl(input);
        if (string.IsNullOrWhiteSpace(query))
            return (null, "Escribe la consulta GraphQL (o conecta un modulo que la envie).");

        var variables = NullIfEmpty(config("variables"));
        if (variables is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(variables);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return (null, "Las variables deben ser un objeto JSON, p. ej. {\"first\": 10}.");
            }
            catch (JsonException ex)
            {
                return (null, $"Las variables no son un JSON valido: {ex.Message}");
            }
        }

        return (With(o, graphQl: query, variables: variables, isMutation: IsMutation(query)), null);
    }

    /// <summary>¿La operacion GraphQL es una mutacion? Mira la primera palabra que no sea comentario.</summary>
    public static bool IsMutation(string query)
    {
        foreach (var raw in query.Split('\n'))
        {
            var line = raw.Trim();
            if (line == "" || line.StartsWith('#')) continue;
            return line.StartsWith("mutation", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>Consulta GraphQL de la entrada, quitando un posible bloque ```graphql ... ```.</summary>
    internal static string? ExtractGraphQl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var fence = Regex.Match(text, @"```(?:graphql|gql)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase);
        var t = (fence.Success ? fence.Groups[1].Value : text).Trim();
        // Se mira la primera linea que no es comentario (# ...).
        var head = t.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l != "" && !l.StartsWith('#')) ?? "";
        return head.StartsWith('{') || head.StartsWith("query", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("mutation", StringComparison.OrdinalIgnoreCase) ? t : null;
    }

    /// <summary>
    /// La entrada puede ser un objeto JSON o una lista (tambien dentro de un bloque
    /// ```json```). Cada campo que falte se toma de la configuracion del nodo.
    /// </summary>
    internal static List<ShopifyProductChange> ParseProductChanges(string input, ShopifyProductChange defaults)
    {
        var json = ExtractJson(input);
        if (json is null) return [];

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // Admite {"products": [...]} ademas de la lista directa.
        if (root.ValueKind == JsonValueKind.Object && TryGet(root, out var list, "products", "items") && list.ValueKind == JsonValueKind.Array)
            root = list;
        var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToList() : [root];

        var result = new List<ShopifyProductChange>();
        foreach (var item in items.Where(i => i.ValueKind == JsonValueKind.Object))
        {
            string? Str(params string[] names) =>
                TryGet(item, out var v, names) ? v.ValueKind switch
                {
                    JsonValueKind.String => NullIfEmpty(v.GetString()),
                    JsonValueKind.Number => v.GetRawText(),
                    _ => null,
                } : null;

            List<string>? Tags()
            {
                if (!TryGet(item, out var v, "tags", "etiquetas")) return null;
                return v.ValueKind switch
                {
                    JsonValueKind.Array => v.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String)
                        .Select(t => t.GetString()!.Trim()).Where(t => t.Length > 0).Distinct().ToList(),
                    JsonValueKind.String => ParseTags(v.GetString()),
                    _ => null,
                };
            }

            // La descripcion puede llegar en HTML o en texto plano.
            var description = Str("descriptionHtml", "bodyHtml", "body_html");
            if (description is null && Str("description", "body", "descripcion") is { } plain)
                description = PlainTextToHtml(plain);

            // SEO: plano (seoTitle) o anidado (seo.title).
            string? seoTitle = Str("seoTitle", "metaTitle");
            string? seoDescription = Str("seoDescription", "metaDescription");
            if (TryGet(item, out var seo, "seo") && seo.ValueKind == JsonValueKind.Object)
            {
                seoTitle ??= TryGet(seo, out var st, "title") && st.ValueKind == JsonValueKind.String ? NullIfEmpty(st.GetString()) : null;
                seoDescription ??= TryGet(seo, out var sd, "description") && sd.ValueKind == JsonValueKind.String ? NullIfEmpty(sd.GetString()) : null;
            }

            result.Add(new ShopifyProductChange
            {
                Id = Str("id", "productId") ?? defaults.Id,
                Handle = Str("handle", "slug") ?? defaults.Handle,
                Sku = Str("sku") ?? defaults.Sku,
                Title = Str("title", "titulo", "name") ?? defaults.Title,
                DescriptionHtml = description ?? defaults.DescriptionHtml,
                Vendor = Str("vendor", "brand", "marca") ?? defaults.Vendor,
                ProductType = Str("productType", "type", "tipo") ?? defaults.ProductType,
                Tags = Tags() ?? defaults.Tags,
                Status = Str("status", "estado")?.ToUpperInvariant() ?? defaults.Status,
                SeoTitle = seoTitle ?? defaults.SeoTitle,
                SeoDescription = seoDescription ?? defaults.SeoDescription,
                Price = ParseDecimal(Str("price", "precio")) ?? defaults.Price,
                CompareAtPrice = ParseDecimal(Str("compareAtPrice", "compare_at_price")) ?? defaults.CompareAtPrice,
            });
        }
        return result;
    }

    private static bool TryGet(JsonElement obj, out JsonElement value, params string[] names)
    {
        foreach (var n in names)
            foreach (var p in obj.EnumerateObject())
                if (p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
        value = default;
        return false;
    }

    /// <summary>Texto plano a HTML sencillo: un parrafo por bloque, saltos de linea como &lt;br&gt;.</summary>
    internal static string PlainTextToHtml(string text)
    {
        if (text.TrimStart().StartsWith('<')) return text.Trim();
        var paragraphs = Regex.Split(text.Trim(), @"\n\s*\n")
            .Select(p => System.Net.WebUtility.HtmlEncode(p.Trim()).Replace("\n", "<br>"))
            .Where(p => p.Length > 0);
        return string.Concat(paragraphs.Select(p => $"<p>{p}</p>"));
    }

    /// <summary>
    /// Lista libre (SKUs): un JSON con strings u objetos con "sku", o valores separados
    /// por lineas, comas o punto y coma.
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
                        JsonValueKind.Object when TryGet(i, out var s, "sku") && s.ValueKind == JsonValueKind.String => s.GetString(),
                        _ => null,
                    })
                    .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).Distinct().ToList();
                if (values.Count > 0) return values;
            }
            catch (JsonException) { }
        }

        return text.Split(['\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(v => v.Length is > 0 and <= 60 && !v.Contains(' '))
            .Distinct()
            .ToList();
    }

    /// <summary>JSON de la entrada, quitando un posible bloque ```json ... ```.</summary>
    internal static string? ExtractJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        var fence = Regex.Match(t, @"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase);
        if (fence.Success) t = fence.Groups[1].Value.Trim();
        return t.StartsWith('{') || t.StartsWith('[') ? t : null;
    }

    /// <summary>Escapa un valor para la sintaxis de busqueda de Shopify (entre comillas simples).</summary>
    public static string QuoteSearch(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    // ─── Utilidades ───

    private static ShopifyStoreOptions With(ShopifyStoreOptions o,
        List<ShopifyProductChange>? changes = null, ShopifyDiscountSpec? discount = null,
        string? graphQl = null, string? variables = null, bool? isMutation = null) => new()
    {
        Operation = o.Operation,
        OutputFormat = o.OutputFormat,
        MaxResults = o.MaxResults,
        Query = o.Query,
        From = o.From,
        To = o.To,
        ProductStatus = o.ProductStatus,
        FinancialStatus = o.FinancialStatus,
        FulfillmentStatus = o.FulfillmentStatus,
        Skus = o.Skus,
        LowStockThreshold = o.LowStockThreshold,
        GroupBy = o.GroupBy,
        ApplyChanges = o.ApplyChanges,
        ProductChanges = changes ?? o.ProductChanges,
        Discount = discount ?? o.Discount,
        GraphQlQuery = graphQl ?? o.GraphQlQuery,
        GraphQlVariables = variables ?? o.GraphQlVariables,
        GraphQlIsMutation = isMutation ?? o.GraphQlIsMutation,
    };

    private static List<string>? ParseTags(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null :
        raw.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string Lower(string? s, string fallback) => string.IsNullOrWhiteSpace(s) ? fallback : s.Trim().ToLowerInvariant();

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
}
