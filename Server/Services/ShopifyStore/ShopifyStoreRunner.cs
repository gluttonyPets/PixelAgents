using System.Text.Encodings.Web;
using System.Text.Json;
using static Server.Services.ShopifyStore.ShopifyStoreParsers;

namespace Server.Services.ShopifyStore;

/// <summary>Nombre y moneda de la tienda.</summary>
public sealed record ShopifyShopInfo(string Name, string Currency);

/// <summary>Resultado de una operacion: la tabla (o el JSON de una consulta libre) y los avisos.</summary>
public sealed class ShopifyStoreRunResult
{
    public required ResultTable Table { get; init; }
    public required string Title { get; init; }
    public List<string> Warnings { get; } = [];
    /// <summary>Contenido a emitir en lugar de la tabla (consulta GraphQL libre).</summary>
    public string? RawContent { get; set; }
}

/// <summary>
/// Ejecuta una operacion del modulo Shopify contra la Admin API: pagina hasta
/// <see cref="ShopifyStoreOptions.MaxResults"/> y vuelca las respuestas con
/// <see cref="ShopifyStoreParsers"/>. Las operaciones de escritura solo cambian la
/// tienda con <see cref="ShopifyStoreOptions.ApplyChanges"/>; si no, describen lo que harian.
/// </summary>
public class ShopifyStoreRunner
{
    private readonly IShopifyAdminApi _api;
    private readonly ShopifyStoreOptions _o;
    private readonly string _shopDomain;
    private readonly Func<string, Task> _log;

    private string _shopName = "";
    private string _currency = "";

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <param name="shop">Nombre y moneda de la tienda si ya se conocen; si no, se piden al empezar.</param>
    public ShopifyStoreRunner(IShopifyAdminApi api, ShopifyStoreOptions options, string shopDomain,
        Func<string, Task>? log = null, ShopifyShopInfo? shop = null)
    {
        _api = api;
        _o = options;
        _shopDomain = shopDomain;
        _log = log ?? (_ => Task.CompletedTask);
        if (shop is not null) (_shopName, _currency) = (shop.Name, shop.Currency);
    }

    /// <summary>Nombre y moneda de la tienda (comprueba de paso la credencial).</summary>
    public static async Task<ShopifyShopInfo> GetShopAsync(IShopifyAdminApi api, CancellationToken ct)
    {
        var shop = (await api.ExecuteAsync(ShopifyStoreQueries.Shop, null, ct)).GetProperty("shop");
        return new ShopifyShopInfo(Str(shop, "name"), Str(shop, "currencyCode"));
    }

    public async Task<ShopifyStoreRunResult> RunAsync(CancellationToken ct)
    {
        if (_shopName == "" && _currency == "")
            (_shopName, _currency) = await GetShopAsync(_api, ct);

        return _o.Operation.Id switch
        {
            ShopifyStoreOperations.Products => await ProductsAsync(ct),
            ShopifyStoreOperations.Orders => await OrdersAsync(ct),
            ShopifyStoreOperations.Customers => await CustomersAsync(ct),
            ShopifyStoreOperations.Inventory => await InventoryAsync(ct),
            ShopifyStoreOperations.Collections => await CollectionsAsync(ct),
            ShopifyStoreOperations.Sales => await SalesAsync(ct),
            ShopifyStoreOperations.ProductCreate => await ProductCreateAsync(ct),
            ShopifyStoreOperations.ProductUpdate => await ProductUpdateAsync(ct),
            ShopifyStoreOperations.DiscountCreate => await DiscountCreateAsync(ct),
            ShopifyStoreOperations.GraphQl => await GraphQlAsync(ct),
            _ => throw new ShopifyStoreException($"Operacion no soportada: {_o.Operation.Id}"),
        };
    }

    private string Title(string what) => $"Shopify {(_shopName == "" ? _shopDomain : _shopName)} · {what}";

    /// <summary>
    /// Recorre una conexion paginada. <paramref name="count"/> dice cuantos se llevan;
    /// devuelve true si quedaban resultados al llegar al maximo.
    /// </summary>
    private async Task<bool> PageAsync(string query, string field, int pageSize, string? search,
        Action<JsonElement> onNode, Func<int> count, CancellationToken ct)
    {
        string? after = null;
        while (true)
        {
            var first = Math.Clamp(_o.MaxResults - count(), 1, pageSize);
            var data = await _api.ExecuteAsync(query, ShopifyStoreQueries.Page(first, after, search), ct);
            if (!data.TryGetProperty(field, out var connection) || connection.ValueKind != JsonValueKind.Object)
                throw new ShopifyStoreException($"Shopify no devolvio '{field}'.");

            foreach (var node in Nodes(connection))
            {
                if (count() >= _o.MaxResults) return true;
                onNode(node);
            }

            if (!HasNextPage(connection)) return false;
            if (count() >= _o.MaxResults) return true;
            after = Str(connection, "pageInfo", "endCursor");
            if (after == "") return false;
        }
    }

    private void WarnMore(ShopifyStoreRunResult result, bool more)
    {
        if (more)
            result.Warnings.Add($"Hay mas resultados: se ha parado en {_o.MaxResults}. Sube 'maxResults' o acota la busqueda.");
    }

    // ─── Lectura ───

    private async Task<ShopifyStoreRunResult> ProductsAsync(CancellationToken ct)
    {
        var result = new ShopifyStoreRunResult { Table = ProductsTable(), Title = Title("Productos") };
        var more = await PageAsync(ShopifyStoreQueries.Products, "products", ShopifyStoreQueries.ProductsPage,
            ShopifyStoreQueries.ProductsSearch(_o), p => AddProduct(p, result.Table), () => result.Table.Rows.Count, ct);
        SummarizeProducts(result.Table);
        WarnMore(result, more);
        return result;
    }

    private async Task<ShopifyStoreRunResult> OrdersAsync(CancellationToken ct)
    {
        var result = new ShopifyStoreRunResult { Table = OrdersTable(), Title = Title("Pedidos") };
        var truncated = 0;
        var more = await PageAsync(ShopifyStoreQueries.Orders, "orders", ShopifyStoreQueries.OrdersPage,
            ShopifyStoreQueries.OrdersSearch(_o), o => { if (AddOrder(o, result.Table)) truncated++; },
            () => result.Table.Rows.Count, ct);
        SummarizeOrders(result.Table);
        WarnMore(result, more);
        if (truncated > 0)
            result.Warnings.Add($"{truncated} pedido(s) tienen mas de {ShopifyStoreQueries.LineItemsPerOrder} lineas: en 'Productos' solo salen las primeras.");
        return result;
    }

    private async Task<ShopifyStoreRunResult> CustomersAsync(CancellationToken ct)
    {
        var result = new ShopifyStoreRunResult { Table = CustomersTable(), Title = Title("Clientes") };
        var more = await PageAsync(ShopifyStoreQueries.Customers, "customers", ShopifyStoreQueries.CustomersPage,
            string.IsNullOrWhiteSpace(_o.Query) ? null : _o.Query, c => AddCustomer(c, result.Table), () => result.Table.Rows.Count, ct);
        SummarizeCustomers(result.Table);
        WarnMore(result, more);
        return result;
    }

    private async Task<ShopifyStoreRunResult> InventoryAsync(CancellationToken ct)
    {
        var result = new ShopifyStoreRunResult { Table = InventoryTable(), Title = Title("Inventario") };
        var more = false;
        foreach (var search in ShopifyStoreQueries.VariantSearches(_o))
        {
            more |= await PageAsync(ShopifyStoreQueries.Variants, "productVariants", ShopifyStoreQueries.VariantsPage,
                search, v => AddVariant(v, result.Table, _o.LowStockThreshold), () => result.Table.Rows.Count, ct);
            if (result.Table.Rows.Count >= _o.MaxResults) break;
        }

        if (_o.Skus.Count > 0)
        {
            var found = result.Table.Rows.Select(r => r["SKU"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = _o.Skus.Where(s => !found.Contains(s)).ToList();
            if (missing.Count > 0)
                result.Warnings.Add($"SKUs que no estan en la tienda: {string.Join(", ", missing.Take(20))}{(missing.Count > 20 ? "..." : "")}.");
        }
        SummarizeInventory(result.Table, _o.LowStockThreshold);
        WarnMore(result, more);
        return result;
    }

    private async Task<ShopifyStoreRunResult> CollectionsAsync(CancellationToken ct)
    {
        var result = new ShopifyStoreRunResult { Table = CollectionsTable(), Title = Title("Colecciones") };
        var more = await PageAsync(ShopifyStoreQueries.Collections, "collections", ShopifyStoreQueries.CollectionsPage,
            string.IsNullOrWhiteSpace(_o.Query) ? null : _o.Query, c => AddCollection(c, result.Table), () => result.Table.Rows.Count, ct);
        result.Table.Summary.Add($"Colecciones: {result.Table.Rows.Count}");
        WarnMore(result, more);
        return result;
    }

    private async Task<ShopifyStoreRunResult> SalesAsync(CancellationToken ct)
    {
        var byProduct = _o.GroupBy == "product";
        var sales = new SalesAccumulator { Currency = _currency };
        var more = await PageAsync(
            byProduct ? ShopifyStoreQueries.SalesByProduct : ShopifyStoreQueries.SalesByDay, "orders",
            byProduct ? ShopifyStoreQueries.SalesByProductPage : ShopifyStoreQueries.SalesByDayPage,
            ShopifyStoreQueries.SalesSearch(_o), sales.Add, () => sales.Processed, ct);

        var period = $"{_o.From.UtcDateTime:yyyy-MM-dd} a {(_o.To ?? DateTimeOffset.UtcNow).UtcDateTime:yyyy-MM-dd}";
        var result = new ShopifyStoreRunResult
        {
            Table = byProduct ? sales.ByProduct(100) : sales.ByDay(),
            Title = Title($"Ventas {period} ({(byProduct ? "por producto" : "por dia")})"),
        };
        if (more)
            result.Warnings.Add($"El periodo tiene mas de {_o.MaxResults} pedidos: el resumen solo cuenta los primeros. Sube 'maxResults' o acorta el periodo.");
        if (sales.TruncatedLines)
            result.Warnings.Add($"Algunos pedidos tienen mas de {ShopifyStoreQueries.LineItemsPerOrder} lineas: el desglose por producto no las cuenta todas (los totales si).");
        return result;
    }

    // ─── Escritura ───

    private string Mode(string what) => _o.ApplyChanges ? what : $"{what} (modo prueba)";

    private async Task<ShopifyStoreRunResult> ProductCreateAsync(CancellationToken ct)
    {
        var result = new ShopifyStoreRunResult { Table = WriteTable(), Title = Title(Mode("Crear producto")) };
        foreach (var c in _o.ProductChanges)
        {
            if (!_o.ApplyChanges)
            {
                result.Table.Add(("Producto", c.Title), ("Resultado", "prueba"), ("Cambios", DescribeNew(c)),
                    ("Detalle", "No se ha creado: activa 'Aplicar cambios'."));
                continue;
            }

            var data = await _api.ExecuteAsync(ShopifyStoreQueries.ProductCreate,
                new { product = ShopifyStoreQueries.ProductInput(c) }, ct);
            var payload = data.GetProperty("productCreate");
            var errors = UserErrors(payload);
            if (errors != "" || !payload.TryGetProperty("product", out var product) || product.ValueKind != JsonValueKind.Object)
            {
                result.Table.Add(("Producto", c.Title), ("Resultado", "ERROR"), ("Cambios", DescribeNew(c)),
                    ("Detalle", errors == "" ? "Shopify no devolvio el producto." : errors));
                continue;
            }

            var productId = Str(product, "id");
            var detail = $"handle {Str(product, "handle")}";
            if (c.HasVariantFields || c.Sku is not null)
            {
                var variantId = Nodes(product.GetProperty("variants")).Select(v => Str(v, "id")).FirstOrDefault() ?? "";
                var variantErrors = variantId == ""
                    ? "no se encontro la variante para poner precio y SKU"
                    : await UpdateVariantsAsync(productId, [ShopifyStoreQueries.VariantInput(variantId, c, includeSku: true)], ct);
                if (variantErrors != "") detail += $" · Producto creado, pero precio/SKU fallaron: {variantErrors}";
            }

            result.Table.Add(("Producto", c.Title), ("Resultado", "creado"), ("Cambios", DescribeNew(c)),
                ("Detalle", detail), ("Admin", AdminUrl(_shopDomain, "products", productId)));
            await _log($"Shopify: creado '{c.Title}' ({productId}).");
        }

        var ok = result.Table.Rows.Count(r => r["Resultado"] is "creado" or "prueba");
        result.Table.Summary.Add(_o.ApplyChanges
            ? $"Creados: {ok}/{result.Table.Rows.Count}."
            : $"Productos listos para crear: {ok}. Nada se ha creado: activa 'Aplicar cambios' para enviarlos.");
        WarnErrors(result);
        return result;
    }

    private async Task<ShopifyStoreRunResult> ProductUpdateAsync(CancellationToken ct)
    {
        var result = new ShopifyStoreRunResult { Table = WriteTable(), Title = Title(Mode("Actualizar producto")) };
        foreach (var c in _o.ProductChanges)
        {
            var product = await FindProductAsync(c, ct);
            if (product is not { } p)
            {
                result.Table.Add(("Producto", c.Reference), ("Resultado", "no encontrado"),
                    ("Detalle", "No hay ningun producto con ese handle, id o SKU."));
                continue;
            }

            var productId = Str(p, "id");
            var name = Str(p, "title");
            var admin = AdminUrl(_shopDomain, "products", productId);
            var allVariants = Nodes(p.GetProperty("variants")).ToList();
            // El precio va a la variante del SKU indicado; sin SKU, a todas las del producto.
            var variants = c.Sku is not null
                ? allVariants.Where(v => Str(v, "sku").Equals(c.Sku, StringComparison.OrdinalIgnoreCase)).ToList()
                : allVariants;
            var diff = Diff(p, c, c.HasVariantFields ? variants : []);

            if (diff.Count == 0)
            {
                result.Table.Add(("Producto", name), ("Resultado", "sin cambios"), ("Detalle", "Ya tiene esos valores."), ("Admin", admin));
                continue;
            }
            var changes = string.Join(" · ", diff);
            if (!_o.ApplyChanges)
            {
                result.Table.Add(("Producto", name), ("Resultado", "prueba"), ("Cambios", changes),
                    ("Detalle", "No se ha cambiado: activa 'Aplicar cambios'."), ("Admin", admin));
                continue;
            }

            var errors = new List<string>();
            if (c.HasProductFields)
            {
                var data = await _api.ExecuteAsync(ShopifyStoreQueries.ProductUpdate,
                    new { product = ShopifyStoreQueries.ProductInput(c, productId) }, ct);
                if (UserErrors(data.GetProperty("productUpdate")) is { Length: > 0 } e) errors.Add(e);
            }
            if (c.HasVariantFields && variants.Count > 0)
            {
                var inputs = variants.Select(v => ShopifyStoreQueries.VariantInput(Str(v, "id"), c, includeSku: false)).ToList();
                if (await UpdateVariantsAsync(productId, inputs, ct) is { Length: > 0 } e) errors.Add(e);
            }

            result.Table.Add(("Producto", name), ("Resultado", errors.Count == 0 ? "actualizado" : "ERROR"), ("Cambios", changes),
                ("Detalle", string.Join("; ", errors)), ("Admin", admin));
            if (errors.Count == 0) await _log($"Shopify: actualizado '{name}'.");
        }

        var ok = result.Table.Rows.Count(r => r["Resultado"] is "actualizado" or "prueba" or "sin cambios");
        result.Table.Summary.Add(_o.ApplyChanges
            ? $"Actualizados: {result.Table.Rows.Count(r => r["Resultado"] == "actualizado")}/{result.Table.Rows.Count}."
            : $"Revisados: {ok}/{result.Table.Rows.Count}. Nada se ha cambiado: activa 'Aplicar cambios' para enviarlos.");
        WarnErrors(result);
        return result;
    }

    private void WarnErrors(ShopifyStoreRunResult result)
    {
        var bad = result.Table.Rows.Count(r => r["Resultado"] is "ERROR" or "no encontrado");
        if (bad > 0) result.Warnings.Add($"{bad} producto(s) con errores: revisa la columna Detalle.");
    }

    private async Task<string> UpdateVariantsAsync(string productId, List<Dictionary<string, object?>> variants, CancellationToken ct)
    {
        var data = await _api.ExecuteAsync(ShopifyStoreQueries.VariantsBulkUpdate, new { productId, variants }, ct);
        return UserErrors(data.GetProperty("productVariantsBulkUpdate"));
    }

    private async Task<JsonElement?> FindProductAsync(ShopifyProductChange c, CancellationToken ct)
    {
        if (c.Id is not null || c.Handle is not null)
        {
            object identifier = c.Id is not null
                ? new { id = ShopifyStoreQueries.ProductGid(c.Id) }
                : new { handle = c.Handle };
            var data = await _api.ExecuteAsync(ShopifyStoreQueries.ProductByIdentifier, new { identifier }, ct);
            return data.TryGetProperty("productByIdentifier", out var p) && p.ValueKind == JsonValueKind.Object ? p : null;
        }

        var bySku = await _api.ExecuteAsync(ShopifyStoreQueries.ProductBySku,
            new { query = "sku:" + ShopifyStoreConfig.QuoteSearch(c.Sku!) }, ct);
        var node = Nodes(bySku.GetProperty("productVariants")).FirstOrDefault();
        return node.ValueKind == JsonValueKind.Object && node.TryGetProperty("product", out var product) ? product : null;
    }

    private async Task<ShopifyStoreRunResult> DiscountCreateAsync(CancellationToken ct)
    {
        var d = _o.Discount!;
        var result = new ShopifyStoreRunResult
        {
            Table = new ResultTable("Codigo", "Resultado", "Descuento", "Detalle", "Admin"),
            Title = Title(Mode("Crear descuento")),
        };
        var description = DescribeDiscount(d, _currency);

        if (!_o.ApplyChanges)
        {
            result.Table.Add(("Codigo", d.Code), ("Resultado", "prueba"), ("Descuento", description),
                ("Detalle", "No se ha creado: activa 'Aplicar cambios'."));
            result.Table.Summary.Add("Nada se ha creado: activa 'Aplicar cambios' para crear el codigo.");
            return result;
        }

        var data = await _api.ExecuteAsync(ShopifyStoreQueries.DiscountCodeBasicCreate,
            new { discount = ShopifyStoreQueries.DiscountInput(d) }, ct);
        var payload = data.GetProperty("discountCodeBasicCreate");
        var errors = UserErrors(payload);
        var id = Str(payload, "codeDiscountNode", "id");
        result.Table.Add(("Codigo", d.Code), ("Resultado", errors == "" ? "creado" : "ERROR"), ("Descuento", description),
            ("Detalle", errors), ("Admin", id == "" ? "" : AdminUrl(_shopDomain, "discounts", id)));
        result.Table.Summary.Add(errors == "" ? $"Codigo {d.Code} creado." : $"No se pudo crear {d.Code}.");
        if (errors != "") result.Warnings.Add($"Shopify rechazo el descuento: {errors}");
        return result;
    }

    private async Task<ShopifyStoreRunResult> GraphQlAsync(CancellationToken ct)
    {
        if (_o.GraphQlIsMutation && !_o.ApplyChanges)
            throw new ShopifyStoreException(
                "La consulta es una mutacion y cambiaria la tienda. Activa 'Aplicar cambios' para ejecutarla.");

        object? variables = null;
        if (_o.GraphQlVariables is { } raw)
        {
            using var doc = JsonDocument.Parse(raw);
            variables = doc.RootElement.Clone();
        }

        var data = await _api.ExecuteAsync(_o.GraphQlQuery, variables, ct);
        return new ShopifyStoreRunResult
        {
            Table = new ResultTable("Datos"),
            Title = Title(_o.GraphQlIsMutation ? "Mutacion GraphQL" : "Consulta GraphQL"),
            RawContent = JsonSerializer.Serialize(data, Indented),
        };
    }
}
