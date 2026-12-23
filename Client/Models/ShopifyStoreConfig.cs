using System.Text.Json;

namespace Client.Models;

/// <summary>
/// Configuracion del modulo "Shopify" (Admin API de la tienda). Se guarda como JSON
/// en <c>AiModule.Configuration</c>; las claves coinciden con las que lee
/// <c>ShopifyStoreConfig.FromConfig</c> en el servidor. La operacion no va aqui:
/// es el "modelo" del modulo (<c>ModelName</c>). La credencial tampoco es una API
/// key: es una conexion de Shopify (<see cref="ConnectionId"/>, o la del proyecto).
/// Los valores van como texto para poder dejarlos vacios y para que admitan
/// variables <c>{{clave}}</c>.
/// </summary>
public class ShopifyStoreConfig
{
    public const string ModuleType = "Shopify";
    public const string Provider = "Shopify";

    // Operaciones (= modelos del modulo)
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

    public static bool IsWrite(string? operation) => operation is ProductCreate or ProductUpdate or DiscountCreate;

    /// <summary>Permisos (scopes) de la app de Shopify que necesita cada operacion.</summary>
    public static string[] RequiredScopes(string? operation) => operation switch
    {
        Products or Collections => ["read_products"],
        Inventory => ["read_products", "read_inventory"],
        Orders or Sales => ["read_orders"],
        Customers => ["read_customers"],
        ProductCreate or ProductUpdate => ["write_products"],
        DiscountCreate => ["write_discounts"],
        _ => [],
    };

    /// <summary>Conexion de Shopify elegida; vacio = la asignada al proyecto.</summary>
    public string ConnectionId { get; set; } = "";

    // Comunes
    public string OutputFormat { get; set; } = "table";
    public string MaxResults { get; set; } = "";
    public string Query { get; set; } = "";

    // Periodo (pedidos, ventas)
    public string Days { get; set; } = "";
    public string StartDate { get; set; } = "";
    public string EndDate { get; set; } = "";

    // Productos (filtro) y crear/actualizar (valor)
    public string Status { get; set; } = "";

    // Pedidos
    public string FinancialStatus { get; set; } = "";
    public string FulfillmentStatus { get; set; } = "";

    // Inventario
    public string Skus { get; set; } = "";
    public string LowStockThreshold { get; set; } = "";

    // Ventas
    public string GroupBy { get; set; } = "product";

    // Crear / actualizar producto
    public string ProductId { get; set; } = "";
    public string Handle { get; set; } = "";
    public string Sku { get; set; } = "";
    public string Title { get; set; } = "";
    public string DescriptionHtml { get; set; } = "";
    public string Vendor { get; set; } = "";
    public string ProductType { get; set; } = "";
    public string Tags { get; set; } = "";
    public string SeoTitle { get; set; } = "";
    public string SeoDescription { get; set; } = "";
    public string Price { get; set; } = "";
    public string CompareAtPrice { get; set; } = "";

    // Descuento
    public string Code { get; set; } = "";
    public string DiscountTitle { get; set; } = "";
    public string ValueType { get; set; } = "percentage";
    public string Value { get; set; } = "";
    public string UsageLimit { get; set; } = "";
    public bool OncePerCustomer { get; set; }
    public string MinimumSubtotal { get; set; } = "";

    // Consulta GraphQL
    public string GraphQlQuery { get; set; } = "";
    public string Variables { get; set; } = "";

    /// <summary>Operaciones de escritura y mutaciones: sin esto no se cambia nada en la tienda.</summary>
    public bool ApplyChanges { get; set; }

    public static readonly (string Value, string Label)[] OutputFormatOptions =
    [
        ("table", "Tabla legible (para un modulo de texto)"),
        ("json", "JSON"),
        ("csv", "CSV"),
    ];

    public static readonly (string Value, string Label)[] ProductStatusFilterOptions =
    [
        ("", "Todos"), ("ACTIVE", "Activos"), ("DRAFT", "Borrador"), ("ARCHIVED", "Archivados"), ("UNLISTED", "No listados"),
    ];

    public static readonly (string Value, string Label)[] ProductStatusOptions =
    [
        ("", "Sin cambios / por defecto"), ("DRAFT", "Borrador"), ("ACTIVE", "Activo"), ("ARCHIVED", "Archivado"), ("UNLISTED", "No listado"),
    ];

    public static readonly (string Value, string Label)[] FinancialStatusOptions =
    [
        ("", "Todos"), ("paid", "Pagado"), ("pending", "Pendiente"), ("authorized", "Autorizado"),
        ("partially_paid", "Pagado en parte"), ("partially_refunded", "Reembolsado en parte"),
        ("refunded", "Reembolsado"), ("voided", "Anulado"), ("expired", "Caducado"),
    ];

    public static readonly (string Value, string Label)[] FulfillmentStatusOptions =
    [
        ("", "Todos"), ("unfulfilled", "Sin preparar"), ("partial", "Preparado en parte"), ("fulfilled", "Preparado"),
        ("shipped", "Enviado"), ("unshipped", "Sin enviar"), ("on_hold", "En espera"), ("scheduled", "Programado"),
    ];

    public static readonly (string Value, string Label)[] GroupByOptions =
    [
        ("product", "Por producto (los que mas facturan)"), ("day", "Por dia"),
    ];

    public static readonly (string Value, string Label)[] ValueTypeOptions =
    [
        ("percentage", "Porcentaje (%)"), ("amount", "Importe fijo"),
    ];

    /// <summary>Se escriben solo los valores con contenido; el servidor pone los de por defecto.</summary>
    public string ToJson()
    {
        var map = new Dictionary<string, string> { ["outputFormat"] = OutputFormat };

        void Set(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) map[key] = value.Trim();
        }

        if (ApplyChanges) map["applyChanges"] = "true";
        if (OncePerCustomer) map["oncePerCustomer"] = "true";
        Set("connectionId", ConnectionId);
        Set("maxResults", MaxResults);
        Set("query", Query);
        Set("days", Days);
        Set("startDate", StartDate);
        Set("endDate", EndDate);
        Set("status", Status);
        Set("financialStatus", FinancialStatus);
        Set("fulfillmentStatus", FulfillmentStatus);
        Set("skus", Skus);
        Set("lowStockThreshold", LowStockThreshold);
        Set("groupBy", GroupBy);
        Set("productId", ProductId);
        Set("handle", Handle);
        Set("sku", Sku);
        Set("title", Title);
        Set("descriptionHtml", DescriptionHtml);
        Set("vendor", Vendor);
        Set("productType", ProductType);
        Set("tags", Tags);
        Set("seoTitle", SeoTitle);
        Set("seoDescription", SeoDescription);
        Set("price", Price);
        Set("compareAtPrice", CompareAtPrice);
        Set("code", Code);
        Set("discountTitle", DiscountTitle);
        Set("valueType", ValueType);
        Set("value", Value);
        Set("usageLimit", UsageLimit);
        Set("minimumSubtotal", MinimumSubtotal);
        Set("graphql", GraphQlQuery);
        Set("variables", Variables);

        return JsonSerializer.Serialize(map);
    }

    public static ShopifyStoreConfig FromJson(string? json)
    {
        var cfg = new ShopifyStoreConfig();
        if (string.IsNullOrWhiteSpace(json)) return cfg;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return cfg;

            string Read(string key, string fallback = "") =>
                root.TryGetProperty(key, out var v)
                    ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()) ?? fallback
                    : fallback;
            bool ReadBool(string key) => Read(key).Trim().ToLowerInvariant() == "true";

            cfg.ConnectionId = Read("connectionId");
            cfg.OutputFormat = Read("outputFormat", cfg.OutputFormat);
            cfg.MaxResults = Read("maxResults");
            cfg.Query = Read("query");
            cfg.Days = Read("days");
            cfg.StartDate = Read("startDate");
            cfg.EndDate = Read("endDate");
            cfg.Status = Read("status");
            cfg.FinancialStatus = Read("financialStatus");
            cfg.FulfillmentStatus = Read("fulfillmentStatus");
            cfg.Skus = Read("skus");
            cfg.LowStockThreshold = Read("lowStockThreshold");
            cfg.GroupBy = Read("groupBy", cfg.GroupBy);
            cfg.ProductId = Read("productId");
            cfg.Handle = Read("handle");
            cfg.Sku = Read("sku");
            cfg.Title = Read("title");
            cfg.DescriptionHtml = Read("descriptionHtml");
            cfg.Vendor = Read("vendor");
            cfg.ProductType = Read("productType");
            cfg.Tags = Read("tags");
            cfg.SeoTitle = Read("seoTitle");
            cfg.SeoDescription = Read("seoDescription");
            cfg.Price = Read("price");
            cfg.CompareAtPrice = Read("compareAtPrice");
            cfg.Code = Read("code");
            cfg.DiscountTitle = Read("discountTitle");
            cfg.ValueType = Read("valueType", cfg.ValueType);
            cfg.Value = Read("value");
            cfg.UsageLimit = Read("usageLimit");
            cfg.OncePerCustomer = ReadBool("oncePerCustomer");
            cfg.MinimumSubtotal = Read("minimumSubtotal");
            cfg.GraphQlQuery = Read("graphql");
            cfg.Variables = Read("variables");
            cfg.ApplyChanges = ReadBool("applyChanges");
        }
        catch (JsonException) { }

        return cfg;
    }

    /// <summary>Error de validacion al crear el modulo, o null.</summary>
    public string? Validate(string? operation) => operation switch
    {
        DiscountCreate when string.IsNullOrWhiteSpace(Value) => "Indica el valor del descuento.",
        _ => null,
    };
}
