using System.Globalization;
using System.Text.Json;

namespace Server.Services.ShopifyStore;

/// <summary>
/// Vuelca las respuestas de la Admin API en tablas (<see cref="ResultTable"/>):
/// una fila por nodo, columnas fijas por operacion y lineas de resumen.
/// </summary>
public static class ShopifyStoreParsers
{
    // ─── Lectura de JSON ───

    /// <summary>Valor de texto en una ruta (a.b.c); numeros y booleanos como texto; vacio si no hay.</summary>
    public static string Str(JsonElement el, params string[] path)
    {
        var cur = el;
        foreach (var p in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(p, out cur)) return "";
        }
        return cur.ValueKind switch
        {
            JsonValueKind.String => cur.GetString() ?? "",
            JsonValueKind.Number => cur.GetRawText(),
            JsonValueKind.True => "si",
            JsonValueKind.False => "no",
            _ => "",
        };
    }

    public static decimal Dec(JsonElement el, params string[] path) =>
        decimal.TryParse(Str(el, path), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0m;

    public static int Int(JsonElement el, params string[] path) =>
        int.TryParse(Str(el, path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    public static IEnumerable<JsonElement> Nodes(JsonElement connection) =>
        connection.ValueKind == JsonValueKind.Object && connection.TryGetProperty("nodes", out var n) && n.ValueKind == JsonValueKind.Array
            ? n.EnumerateArray()
            : [];

    public static List<string> Strings(JsonElement el, string property) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(property, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
            : [];

    public static bool HasNextPage(JsonElement connection) =>
        connection.ValueKind == JsonValueKind.Object && connection.TryGetProperty("pageInfo", out var pi)
        && pi.TryGetProperty("hasNextPage", out var h) && h.ValueKind == JsonValueKind.True;

    public static string Fmt(decimal v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>Fecha ISO de Shopify a "yyyy-MM-dd HH:mm" (UTC).</summary>
    public static string Date(string iso, bool withTime = true) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.UtcDateTime.ToString(withTime ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd", CultureInfo.InvariantCulture)
            : iso;

    /// <summary>"gid://shopify/Product/123" → "123".</summary>
    public static string NumericId(string gid)
    {
        var last = gid.Split('/')[^1].Split('?')[0];
        return last.All(char.IsAsciiDigit) ? last : "";
    }

    /// <summary>Enlace al admin: https://admin.shopify.com/store/{tienda}/{recurso}/{id}.</summary>
    public static string AdminUrl(string shopDomain, string resource, string gid)
    {
        var id = NumericId(gid);
        if (id == "") return "";
        var store = shopDomain.Replace(".myshopify.com", "", StringComparison.OrdinalIgnoreCase);
        return $"https://admin.shopify.com/store/{store}/{resource}/{id}";
    }

    // ─── Productos ───

    public static ResultTable ProductsTable() => new(
        "Producto", "Handle", "Estado", "Tipo", "Proveedor", "Precio", "Stock", "Variantes", "Etiquetas", "Actualizado", "URL");

    public static void AddProduct(JsonElement p, ResultTable t)
    {
        var min = Dec(p, "priceRangeV2", "minVariantPrice", "amount");
        var max = Dec(p, "priceRangeV2", "maxVariantPrice", "amount");
        var currency = Str(p, "priceRangeV2", "minVariantPrice", "currencyCode");
        var price = min == max ? Fmt(min) : $"{Fmt(min)}-{Fmt(max)}";
        t.Add(("Producto", Str(p, "title")), ("Handle", Str(p, "handle")), ("Estado", Str(p, "status")),
            ("Tipo", Str(p, "productType")), ("Proveedor", Str(p, "vendor")),
            ("Precio", $"{price} {currency}".Trim()),
            ("Stock", Str(p, "tracksInventory") == "no" ? "sin seguimiento" : Str(p, "totalInventory")),
            ("Variantes", Str(p, "variantsCount", "count")),
            ("Etiquetas", string.Join(", ", Strings(p, "tags"))),
            ("Actualizado", Date(Str(p, "updatedAt"))),
            ("URL", Str(p, "onlineStoreUrl")));
    }

    public static void SummarizeProducts(ResultTable t)
    {
        int Count(string status) => t.Rows.Count(r => r["Estado"] == status);
        var outOfStock = t.Rows.Count(r => int.TryParse(r["Stock"], out var s) && s <= 0);
        t.Summary.Add($"Productos: {t.Rows.Count} · Activos: {Count("ACTIVE")} · Borrador: {Count("DRAFT")} · " +
                      $"Archivados: {Count("ARCHIVED")} · Sin stock: {outOfStock}");
    }

    // ─── Pedidos ───

    public static ResultTable OrdersTable() => new(
        "Pedido", "Fecha", "Cliente", "Email", "Pago", "Envio", "Unidades", "Total", "Moneda", "Canal", "Productos");

    /// <summary>Anade el pedido; devuelve true si tiene mas lineas de las leidas.</summary>
    public static bool AddOrder(JsonElement o, ResultTable t)
    {
        var lines = o.TryGetProperty("lineItems", out var li) ? li : default;
        var products = string.Join("; ", Nodes(lines).Select(l =>
        {
            var sku = Str(l, "sku");
            return $"{Str(l, "quantity")} x {Str(l, "title")}" + (sku == "" ? "" : $" ({sku})");
        }));
        var truncated = HasNextPage(lines);
        if (truncated) products += "; ...";

        var cancelled = Str(o, "cancelledAt") != "";
        t.Add(("Pedido", Str(o, "name")), ("Fecha", Date(Str(o, "createdAt"))),
            ("Cliente", Str(o, "customer", "displayName")), ("Email", Str(o, "email")),
            ("Pago", cancelled ? "CANCELADO" : Str(o, "displayFinancialStatus")),
            ("Envio", Str(o, "displayFulfillmentStatus")),
            ("Unidades", Str(o, "subtotalLineItemsQuantity")),
            ("Total", Fmt(Dec(o, "totalPriceSet", "shopMoney", "amount"))),
            ("Moneda", Str(o, "totalPriceSet", "shopMoney", "currencyCode")),
            ("Canal", Str(o, "sourceName")), ("Productos", products));
        return truncated;
    }

    public static void SummarizeOrders(ResultTable t)
    {
        var valid = t.Rows.Where(r => r["Pago"] != "CANCELADO").ToList();
        var total = valid.Sum(r => decimal.Parse(r["Total"], CultureInfo.InvariantCulture));
        var currency = t.Rows.Select(r => r["Moneda"]).FirstOrDefault(c => c != "") ?? "";
        var avg = valid.Count == 0 ? 0 : total / valid.Count;
        var pending = valid.Count(r => r["Envio"] is "UNFULFILLED" or "PARTIALLY_FULFILLED");
        t.Summary.Add($"Pedidos: {t.Rows.Count} · Facturado: {Fmt(total)} {currency} · Ticket medio: {Fmt(avg)} {currency} · " +
                      $"Pendientes de envio: {pending} · Cancelados: {t.Rows.Count - valid.Count}");
    }

    // ─── Clientes ───

    public static ResultTable CustomersTable() => new(
        "Cliente", "Email", "Marketing", "Pedidos", "Gastado", "Moneda", "Ciudad", "Pais", "Etiquetas", "Alta", "Ultimo pedido");

    public static void AddCustomer(JsonElement c, ResultTable t)
    {
        var last = Str(c, "lastOrder", "name");
        if (last != "") last += " (" + Date(Str(c, "lastOrder", "createdAt"), withTime: false) + ")";
        t.Add(("Cliente", Str(c, "displayName")), ("Email", Str(c, "defaultEmailAddress", "emailAddress")),
            ("Marketing", Str(c, "defaultEmailAddress", "marketingState")),
            ("Pedidos", Str(c, "numberOfOrders")),
            ("Gastado", Fmt(Dec(c, "amountSpent", "amount"))), ("Moneda", Str(c, "amountSpent", "currencyCode")),
            ("Ciudad", Str(c, "defaultAddress", "city")), ("Pais", Str(c, "defaultAddress", "countryCodeV2")),
            ("Etiquetas", string.Join(", ", Strings(c, "tags"))),
            ("Alta", Date(Str(c, "createdAt"), withTime: false)), ("Ultimo pedido", last));
    }

    public static void SummarizeCustomers(ResultTable t)
    {
        var spent = t.Rows.Sum(r => decimal.Parse(r["Gastado"], CultureInfo.InvariantCulture));
        var currency = t.Rows.Select(r => r["Moneda"]).FirstOrDefault(c => c != "") ?? "";
        var buyers = t.Rows.Count(r => int.TryParse(r["Pedidos"], out var n) && n > 0);
        var subscribed = t.Rows.Count(r => r["Marketing"] == "SUBSCRIBED");
        t.Summary.Add($"Clientes: {t.Rows.Count} · Con pedidos: {buyers} · Suscritos a email: {subscribed} · Gasto total: {Fmt(spent)} {currency}");
    }

    // ─── Inventario ───

    public static ResultTable InventoryTable() => new(
        "Producto", "Variante", "SKU", "Stock", "Precio", "Aviso", "Estado producto", "Handle");

    public static void AddVariant(JsonElement v, ResultTable t, int threshold)
    {
        var tracked = Str(v, "inventoryItem", "tracked") != "no";
        var stock = Int(v, "inventoryQuantity");
        var warning = !tracked ? "sin seguimiento" : stock <= 0 ? "AGOTADO" : stock <= threshold ? "STOCK BAJO" : "";
        var variant = Str(v, "title");
        t.Add(("Producto", Str(v, "product", "title")), ("Variante", variant == "Default Title" ? "" : variant),
            ("SKU", Str(v, "sku")), ("Stock", tracked ? stock.ToString(CultureInfo.InvariantCulture) : ""),
            ("Precio", Fmt(Dec(v, "price"))), ("Aviso", warning),
            ("Estado producto", Str(v, "product", "status")), ("Handle", Str(v, "product", "handle")));
    }

    public static void SummarizeInventory(ResultTable t, int threshold)
    {
        var units = t.Rows.Sum(r => int.TryParse(r["Stock"], out var s) && s > 0 ? s : 0);
        t.Summary.Add($"Variantes: {t.Rows.Count} · Unidades en stock: {units} · Agotadas: {t.Rows.Count(r => r["Aviso"] == "AGOTADO")} · " +
                      $"Con {threshold} o menos: {t.Rows.Count(r => r["Aviso"] == "STOCK BAJO")}");
    }

    // ─── Colecciones ───

    public static ResultTable CollectionsTable() => new("Coleccion", "Handle", "Productos", "Orden", "Actualizada");

    public static void AddCollection(JsonElement c, ResultTable t) =>
        t.Add(("Coleccion", Str(c, "title")), ("Handle", Str(c, "handle")),
            ("Productos", Str(c, "productsCount", "count")), ("Orden", Str(c, "sortOrder")),
            ("Actualizada", Date(Str(c, "updatedAt"))));

    // ─── Ventas ───

    /// <summary>Acumulador del resumen de ventas: totales del periodo y desglose por producto o dia.</summary>
    public sealed class SalesAccumulator
    {
        public int Orders { get; private set; }
        public int Cancelled { get; private set; }
        public int Units { get; private set; }
        public decimal Gross { get; private set; }
        public decimal Discounts { get; private set; }
        public decimal Refunds { get; private set; }
        public string Currency { get; set; } = "";
        public bool TruncatedLines { get; private set; }

        private readonly Dictionary<string, (string Title, string Sku, int Units, decimal Revenue)> _products = [];
        private readonly SortedDictionary<string, (int Orders, int Units, decimal Gross, decimal Discounts, decimal Refunds)> _days = [];

        public int Processed => Orders + Cancelled;

        public void Add(JsonElement o)
        {
            if (Str(o, "cancelledAt") != "") { Cancelled++; return; }

            var gross = Dec(o, "totalPriceSet", "shopMoney", "amount");
            var discounts = Dec(o, "totalDiscountsSet", "shopMoney", "amount");
            var refunds = Dec(o, "totalRefundedSet", "shopMoney", "amount");
            var units = Int(o, "subtotalLineItemsQuantity");
            if (Currency == "") Currency = Str(o, "totalPriceSet", "shopMoney", "currencyCode");

            Orders++;
            Units += units;
            Gross += gross;
            Discounts += discounts;
            Refunds += refunds;

            var day = Date(Str(o, "createdAt"), withTime: false);
            var d = _days.GetValueOrDefault(day);
            _days[day] = (d.Orders + 1, d.Units + units, d.Gross + gross, d.Discounts + discounts, d.Refunds + refunds);

            if (!o.TryGetProperty("lineItems", out var lines)) return;
            if (HasNextPage(lines)) TruncatedLines = true;
            foreach (var l in Nodes(lines))
            {
                var sku = Str(l, "sku");
                var title = Str(l, "title");
                var key = sku != "" ? "sku:" + sku : "title:" + title;
                var p = _products.TryGetValue(key, out var existing) ? existing : (Title: title, Sku: sku, Units: 0, Revenue: 0m);
                _products[key] = (p.Title, p.Sku, p.Units + Int(l, "quantity"), p.Revenue + Dec(l, "discountedTotalSet", "shopMoney", "amount"));
            }
        }

        public ResultTable ByProduct(int maxRows)
        {
            var t = new ResultTable("Producto", "SKU", "Unidades", "Ingresos", "% ingresos");
            var total = _products.Values.Sum(p => p.Revenue);
            foreach (var p in _products.Values.OrderByDescending(p => p.Revenue).ThenByDescending(p => p.Units).Take(maxRows))
                t.Add(("Producto", p.Title), ("SKU", p.Sku), ("Unidades", p.Units.ToString(CultureInfo.InvariantCulture)),
                    ("Ingresos", Fmt(p.Revenue)), ("% ingresos", total == 0 ? "" : Fmt(p.Revenue * 100 / total)));
            AddSummary(t);
            return t;
        }

        public ResultTable ByDay()
        {
            var t = new ResultTable("Dia", "Pedidos", "Unidades", "Ventas", "Descuentos", "Reembolsos");
            foreach (var (day, d) in _days)
                t.Add(("Dia", day), ("Pedidos", d.Orders.ToString(CultureInfo.InvariantCulture)),
                    ("Unidades", d.Units.ToString(CultureInfo.InvariantCulture)), ("Ventas", Fmt(d.Gross)),
                    ("Descuentos", Fmt(d.Discounts)), ("Reembolsos", Fmt(d.Refunds)));
            AddSummary(t);
            return t;
        }

        private void AddSummary(ResultTable t)
        {
            var avg = Orders == 0 ? 0 : Gross / Orders;
            t.Summary.Add($"Pedidos: {Orders} (cancelados aparte: {Cancelled}) · Unidades: {Units}");
            t.Summary.Add($"Ventas brutas (con envio e impuestos): {Fmt(Gross)} {Currency} · Ticket medio: {Fmt(avg)} {Currency}");
            t.Summary.Add($"Descuentos: {Fmt(Discounts)} {Currency} · Reembolsos: {Fmt(Refunds)} {Currency} · " +
                          $"Ventas menos reembolsos: {Fmt(Gross - Refunds)} {Currency}");
        }
    }

    // ─── Escritura ───

    public static ResultTable WriteTable() => new("Producto", "Resultado", "Cambios", "Detalle", "Admin");

    /// <summary>Mensajes de userErrors de una mutacion; vacio si fue bien.</summary>
    public static string UserErrors(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("userErrors", out var errors)
            || errors.ValueKind != JsonValueKind.Array) return "";
        return string.Join("; ", errors.EnumerateArray().Select(e =>
        {
            var field = e.TryGetProperty("field", out var f) && f.ValueKind == JsonValueKind.Array
                ? string.Join(".", f.EnumerateArray().Select(x => x.ToString()))
                : "";
            var message = Str(e, "message");
            return field == "" ? message : $"{field}: {message}";
        }).Where(m => m != ""));
    }

    /// <summary>Lista de cambios "campo: antes → despues" entre el producto actual y lo pedido.</summary>
    public static List<string> Diff(JsonElement product, ShopifyProductChange c, IReadOnlyList<JsonElement> variants)
    {
        var diff = new List<string>();
        void Field(string label, string current, string? wanted, bool truncate = false)
        {
            if (wanted is null || wanted == current) return;
            diff.Add(truncate
                ? $"{label}: cambia ({current.Length} → {wanted.Length} caracteres)"
                : $"{label}: '{current}' → '{wanted}'");
        }

        Field("titulo", Str(product, "title"), c.Title);
        Field("descripcion", Str(product, "descriptionHtml"), c.DescriptionHtml, truncate: true);
        Field("proveedor", Str(product, "vendor"), c.Vendor);
        Field("tipo", Str(product, "productType"), c.ProductType);
        Field("estado", Str(product, "status"), c.Status);
        Field("SEO titulo", Str(product, "seo", "title"), c.SeoTitle);
        Field("SEO descripcion", Str(product, "seo", "description"), c.SeoDescription);
        if (c.Tags is not null)
        {
            var current = Strings(product, "tags");
            if (!current.OrderBy(x => x).SequenceEqual(c.Tags.OrderBy(x => x), StringComparer.OrdinalIgnoreCase))
                diff.Add($"etiquetas: '{string.Join(", ", current)}' → '{string.Join(", ", c.Tags)}'");
        }

        foreach (var v in variants)
        {
            var name = Str(v, "sku") is { Length: > 0 } sku ? sku : Str(v, "title");
            if (c.Price is { } p && Dec(v, "price") != p)
                diff.Add($"precio {name}: {Fmt(Dec(v, "price"))} → {Fmt(p)}");
            if (c.CompareAtPrice is { } cp && Dec(v, "compareAtPrice") != cp)
                diff.Add($"precio de comparacion {name}: {Fmt(Dec(v, "compareAtPrice"))} → {(cp == 0 ? "(sin)" : Fmt(cp))}");
        }
        return diff;
    }

    /// <summary>Descripcion breve de un producto a crear.</summary>
    public static string DescribeNew(ShopifyProductChange c)
    {
        var parts = new List<string> { $"estado {c.Status ?? "DRAFT"}" };
        if (c.Price is { } p) parts.Add($"precio {Fmt(p)}");
        if (c.CompareAtPrice is { } cp) parts.Add($"antes {Fmt(cp)}");
        if (c.Sku is not null) parts.Add($"SKU {c.Sku}");
        if (c.Vendor is not null) parts.Add($"proveedor {c.Vendor}");
        if (c.ProductType is not null) parts.Add($"tipo {c.ProductType}");
        if (c.Tags is { Count: > 0 }) parts.Add($"etiquetas {string.Join(", ", c.Tags)}");
        if (c.DescriptionHtml is not null) parts.Add($"descripcion de {c.DescriptionHtml.Length} caracteres");
        if (c.SeoTitle is not null || c.SeoDescription is not null) parts.Add("SEO");
        return string.Join(" · ", parts);
    }

    public static string DescribeDiscount(ShopifyDiscountSpec d, string currency)
    {
        var value = d.ValueType == "percentage" ? $"{Fmt(d.Value).Replace(".00", "")} %" : $"{Fmt(d.Value)} {currency}".Trim();
        var parts = new List<string> { $"{value} en todo el pedido", $"desde {d.StartsAt.UtcDateTime:yyyy-MM-dd}" };
        parts.Add(d.EndsAt is { } end ? $"hasta {end.UtcDateTime:yyyy-MM-dd}" : "sin fecha de fin");
        if (d.UsageLimit is { } limit) parts.Add($"{limit} usos como mucho");
        if (d.OncePerCustomer) parts.Add("una vez por cliente");
        if (d.MinimumSubtotal is { } min) parts.Add($"pedido minimo {Fmt(min)} {currency}".Trim());
        return string.Join(" · ", parts);
    }
}
