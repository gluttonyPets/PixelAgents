using System.Text.Json;
using Server.Services.ShopifyStore;
using Xunit;

namespace Server.Tests.ShopifyStore;

/// <summary>
/// Recorre las operaciones con una Admin API falsa: paginacion y tope de
/// resultados, resumenes, avisos y el modo prueba de las operaciones de escritura.
/// </summary>
public class ShopifyStoreRunnerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private const string Domain = "mitienda.myshopify.com";

    /// <summary>Responde segun lo que contenga la consulta y guarda cada llamada.</summary>
    private sealed class FakeApi(Func<string, JsonElement?, string> respond) : IShopifyAdminApi
    {
        public List<(string Query, JsonElement? Variables)> Calls { get; } = [];

        public Task<JsonElement> ExecuteAsync(string query, object? variables, CancellationToken ct)
        {
            JsonElement? vars = variables is null ? null : JsonSerializer.SerializeToElement(variables);
            Calls.Add((query, vars));
            var json = query.Contains("shop { name currencyCode")
                ? """{"shop":{"name":"Mi Tienda","currencyCode":"EUR","myshopifyDomain":"mitienda.myshopify.com"}}"""
                : respond(query, vars);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(doc.RootElement.Clone());
        }

        public IEnumerable<(string Query, JsonElement? Variables)> Mutations => Calls.Where(c => c.Query.TrimStart().StartsWith("mutation"));
    }

    private static ShopifyStoreOptions Options(string op, string? input = null, params (string Key, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Key, v => v.Value);
        var (o, error) = ShopifyStoreConfig.FromConfig(op, k => map.GetValueOrDefault(k, ""), input, Now);
        Assert.Null(error);
        return o!;
    }

    private static Task<ShopifyStoreRunResult> Run(ShopifyStoreOptions o, FakeApi api) =>
        new ShopifyStoreRunner(api, o, Domain).RunAsync(CancellationToken.None);

    /// <summary>Plantilla JSON con marcadores @nombre (evita escapar llaves).</summary>
    private static string T(string template, params (string Key, object? Value)[] values)
    {
        foreach (var (key, value) in values.OrderByDescending(v => v.Key.Length))
            template = template.Replace("@" + key, value switch { null => "null", bool b => b ? "true" : "false", _ => value.ToString() });
        return template;
    }

    private static string Connection(string field, IEnumerable<string> nodes, string? nextCursor) =>
        T("""{"@field":{"nodes":[@nodes],"pageInfo":{"hasNextPage":@more,"endCursor":"@cursor"}}}""",
            ("field", field), ("nodes", string.Join(",", nodes)), ("more", nextCursor is not null), ("cursor", nextCursor ?? ""));

    private static string Product(int i, string status = "ACTIVE", int stock = 5) => T("""
        {"id":"gid://shopify/Product/@i","title":"P@i","handle":"p@i","status":"@status","vendor":"Acme",
         "productType":"Taza","tags":["a","b"],"totalInventory":@stock,"tracksInventory":true,"updatedAt":"2026-12-01T10:00:00Z",
         "onlineStoreUrl":null,"variantsCount":{"count":2},
         "priceRangeV2":{"minVariantPrice":{"amount":"10.0","currencyCode":"EUR"},"maxVariantPrice":{"amount":"12.5","currencyCode":"EUR"}}}
        """, ("i", i), ("status", status), ("stock", stock));

    [Fact]
    public async Task Productos_PaginaConElCursorYParaEnElMaximo()
    {
        var o = Options(ShopifyStoreOperations.Products, null, ("maxResults", "3"), ("status", "ACTIVE"));
        var api = new FakeApi((q, v) => v!.Value.GetProperty("after").ValueKind == JsonValueKind.Null
            ? Connection("products", [Product(1), Product(2, "DRAFT", 0)], "c1")
            : Connection("products", [Product(3), Product(4)], "c2"));

        var result = await Run(o, api);

        Assert.Equal(3, result.Table.Rows.Count);
        var pages = api.Calls.Where(c => c.Query.Contains("products(")).ToList();
        Assert.Equal(2, pages.Count);
        Assert.Equal(3, pages[0].Variables!.Value.GetProperty("first").GetInt32());
        Assert.Equal("status:ACTIVE", pages[0].Variables!.Value.GetProperty("query").GetString());
        Assert.Equal("c1", pages[1].Variables!.Value.GetProperty("after").GetString());
        Assert.Equal(1, pages[1].Variables!.Value.GetProperty("first").GetInt32());

        Assert.Equal("Shopify Mi Tienda · Productos", result.Title);
        Assert.Equal("10.00-12.50 EUR", result.Table.Rows[0]["Precio"]);
        Assert.Equal("a, b", result.Table.Rows[0]["Etiquetas"]);
        Assert.Contains("Sin stock: 1", result.Table.Summary[0]);
        Assert.Contains(result.Warnings, w => w.Contains("Hay mas resultados"));
    }

    [Fact]
    public async Task Pedidos_ResumenSinCanceladosYAvisaDeLineasCortadas()
    {
        static string Order(string name, string total, bool cancelled, bool moreLines) => T("""
            {"id":"gid://shopify/Order/1","name":"@name","createdAt":"2026-12-20T09:30:00Z","cancelledAt":@cancelled,
             "displayFinancialStatus":"PAID","displayFulfillmentStatus":"UNFULFILLED","email":"ana@ejemplo.es","sourceName":"web",
             "subtotalLineItemsQuantity":2,"totalPriceSet":{"shopMoney":{"amount":"@total","currencyCode":"EUR"}},
             "customer":{"displayName":"Ana"},
             "lineItems":{"nodes":[{"title":"Taza","sku":"T-1","quantity":2}],"pageInfo":{"hasNextPage":@more}}}
            """, ("name", name), ("total", total), ("cancelled", cancelled ? "\"2026-12-21T00:00:00Z\"" : null), ("more", moreLines));
        var o = Options(ShopifyStoreOperations.Orders);
        var api = new FakeApi((_, _) => Connection("orders",
            [Order("#1001", "30.00", false, true), Order("#1002", "10.00", false, false), Order("#1003", "99.00", true, false)], null));

        var result = await Run(o, api);

        Assert.Equal(3, result.Table.Rows.Count);
        Assert.Equal("CANCELADO", result.Table.Rows[2]["Pago"]);
        Assert.Equal("2 x Taza (T-1); ...", result.Table.Rows[0]["Productos"]);
        Assert.Contains("Facturado: 40.00 EUR", result.Table.Summary[0]);
        Assert.Contains("Ticket medio: 20.00 EUR", result.Table.Summary[0]);
        Assert.Contains("Cancelados: 1", result.Table.Summary[0]);
        Assert.Contains(result.Warnings, w => w.Contains("mas de 10 lineas"));
    }

    private static string SaleOrder(string day, string total, string? cancelled = null, string discount = "0", string refund = "0") => T("""
        {"createdAt":"@dayT10:00:00Z","cancelledAt":@cancelled,"subtotalLineItemsQuantity":3,
         "totalPriceSet":{"shopMoney":{"amount":"@total","currencyCode":"EUR"}},
         "totalDiscountsSet":{"shopMoney":{"amount":"@discount"}},"totalRefundedSet":{"shopMoney":{"amount":"@refund"}},
         "lineItems":{"nodes":[
            {"title":"Taza","sku":"T-1","quantity":2,"discountedTotalSet":{"shopMoney":{"amount":"20.00"}}},
            {"title":"Plato","sku":"","quantity":1,"discountedTotalSet":{"shopMoney":{"amount":"5.00"}}}],
          "pageInfo":{"hasNextPage":false}}}
        """, ("day", day), ("total", total), ("cancelled", cancelled is null ? null : $"\"{cancelled}\""), ("discount", discount), ("refund", refund));

    [Fact]
    public async Task Ventas_PorProducto_SumaLineasYExcluyeCancelados()
    {
        var o = Options(ShopifyStoreOperations.Sales);
        var api = new FakeApi((_, _) => Connection("orders",
            [SaleOrder("2026-12-01", "30.00", discount: "2.00"), SaleOrder("2026-12-02", "28.00", refund: "5.00"),
             SaleOrder("2026-12-02", "50.00", cancelled: "2026-12-03T00:00:00Z")], null));

        var result = await Run(o, api);

        Assert.Contains(api.Calls, c => c.Query.Contains("discountedTotalSet"));
        Assert.Equal(2, result.Table.Rows.Count);
        Assert.Equal("Taza", result.Table.Rows[0]["Producto"]);
        Assert.Equal("4", result.Table.Rows[0]["Unidades"]);
        Assert.Equal("40.00", result.Table.Rows[0]["Ingresos"]);
        Assert.Equal("80.00", result.Table.Rows[0]["% ingresos"]);
        Assert.Contains("Pedidos: 2 (cancelados aparte: 1)", result.Table.Summary[0]);
        Assert.Contains("Ventas brutas (con envio e impuestos): 58.00 EUR", result.Table.Summary[1]);
        Assert.Contains("Ticket medio: 29.00 EUR", result.Table.Summary[1]);
        Assert.Contains("Reembolsos: 5.00 EUR", result.Table.Summary[2]);
        Assert.Contains("Ventas menos reembolsos: 53.00 EUR", result.Table.Summary[2]);
    }

    [Fact]
    public async Task Ventas_PorDia_UnaFilaPorDiaSinPedirLineas()
    {
        var o = Options(ShopifyStoreOperations.Sales, null, ("groupBy", "day"));
        var api = new FakeApi((_, _) => Connection("orders",
            [SaleOrder("2026-12-01", "30.00"), SaleOrder("2026-12-02", "28.00"), SaleOrder("2026-12-02", "12.00")], null));

        var result = await Run(o, api);

        Assert.DoesNotContain(api.Calls, c => c.Query.Contains("lineItems"));
        Assert.Equal(["2026-12-01", "2026-12-02"], result.Table.Rows.Select(r => r["Dia"]));
        Assert.Equal("2", result.Table.Rows[1]["Pedidos"]);
        Assert.Equal("40.00", result.Table.Rows[1]["Ventas"]);
    }

    [Fact]
    public async Task Inventario_MarcaAgotadosStockBajoYSkusQueNoEstan()
    {
        static string Variant(string sku, int qty, bool tracked = true) => T("""
            {"id":"gid://shopify/ProductVariant/1","title":"Default Title","sku":"@sku","inventoryQuantity":@qty,"price":"9.90",
             "availableForSale":true,"inventoryItem":{"tracked":@tracked},
             "product":{"title":"Taza","handle":"taza","status":"ACTIVE"}}
            """, ("sku", sku), ("qty", qty), ("tracked", tracked));
        var o = Options(ShopifyStoreOperations.Inventory, "A\nB\nC\nZ", ("lowStockThreshold", "3"));
        var api = new FakeApi((_, _) => Connection("productVariants",
            [Variant("A", 0), Variant("B", 2), Variant("C", 40), Variant("D", 0, tracked: false)], null));

        var result = await Run(o, api);

        Assert.Equal(["AGOTADO", "STOCK BAJO", "", "sin seguimiento"], result.Table.Rows.Select(r => r["Aviso"]));
        Assert.Equal("", result.Table.Rows[0]["Variante"]);
        Assert.Contains("Agotadas: 1", result.Table.Summary[0]);
        Assert.Contains("Unidades en stock: 42", result.Table.Summary[0]);
        Assert.Contains(result.Warnings, w => w.Contains("SKUs que no estan en la tienda: Z"));
    }

    [Fact]
    public async Task CrearProducto_EnModoPrueba_NoLlamaANingunaMutacion()
    {
        var o = Options(ShopifyStoreOperations.ProductCreate, null, ("title", "Taza"), ("price", "12"));
        var api = new FakeApi((_, _) => throw new InvalidOperationException("no deberia llamar"));

        var result = await Run(o, api);

        Assert.Empty(api.Mutations);
        var row = Assert.Single(result.Table.Rows);
        Assert.Equal("prueba", row["Resultado"]);
        Assert.Contains("precio 12.00", row["Cambios"]);
        Assert.Contains("(modo prueba)", result.Title);
    }

    [Fact]
    public async Task CrearProducto_Aplicando_CreaYPonePrecioYSkuEnLaVariante()
    {
        var o = Options(ShopifyStoreOperations.ProductCreate, null,
            ("title", "Taza"), ("price", "12"), ("sku", "T-1"), ("applyChanges", "true"));
        var api = new FakeApi((q, _) => q.Contains("productCreate(")
            ? """{"productCreate":{"product":{"id":"gid://shopify/Product/77","handle":"taza","title":"Taza","status":"DRAFT","variants":{"nodes":[{"id":"gid://shopify/ProductVariant/88"}]}},"userErrors":[]}}"""
            : """{"productVariantsBulkUpdate":{"productVariants":[],"userErrors":[]}}""");

        var result = await Run(o, api);

        var mutations = api.Mutations.ToList();
        Assert.Equal(2, mutations.Count);
        var product = mutations[0].Variables!.Value.GetProperty("product");
        Assert.Equal("Taza", product.GetProperty("title").GetString());
        Assert.Equal("DRAFT", product.GetProperty("status").GetString());
        var variant = mutations[1].Variables!.Value.GetProperty("variants")[0];
        Assert.Equal("gid://shopify/ProductVariant/88", variant.GetProperty("id").GetString());
        Assert.Equal("12.00", variant.GetProperty("price").GetString());
        Assert.Equal("T-1", variant.GetProperty("inventoryItem").GetProperty("sku").GetString());

        var row = Assert.Single(result.Table.Rows);
        Assert.Equal("creado", row["Resultado"]);
        Assert.Equal("https://admin.shopify.com/store/mitienda/products/77", row["Admin"]);
    }

    [Fact]
    public async Task CrearProducto_ErroresDeShopify_SalenEnLaFila()
    {
        var o = Options(ShopifyStoreOperations.ProductCreate, null, ("title", "Taza"), ("applyChanges", "true"));
        var api = new FakeApi((_, _) => """{"productCreate":{"product":null,"userErrors":[{"field":["handle"],"message":"ya existe"}]}}""");

        var result = await Run(o, api);

        var row = Assert.Single(result.Table.Rows);
        Assert.Equal("ERROR", row["Resultado"]);
        Assert.Equal("handle: ya existe", row["Detalle"]);
        Assert.Contains(result.Warnings, w => w.Contains("errores"));
    }

    private const string ExistingProduct = """
        {"productByIdentifier":{"id":"gid://shopify/Product/5","title":"Taza vieja","handle":"taza","status":"DRAFT",
         "vendor":"Acme","productType":"","tags":["a"],"descriptionHtml":"<p>x</p>","seo":{"title":null,"description":null},
         "variants":{"nodes":[
           {"id":"gid://shopify/ProductVariant/1","title":"Roja","sku":"T-R","price":"10.00","compareAtPrice":null},
           {"id":"gid://shopify/ProductVariant/2","title":"Azul","sku":"T-A","price":"10.00","compareAtPrice":null}]}}}
        """;

    [Fact]
    public async Task ActualizarProducto_EnModoPrueba_MuestraElAntesYElDespues()
    {
        var o = Options(ShopifyStoreOperations.ProductUpdate, null,
            ("handle", "taza"), ("title", "Taza nueva"), ("status", "ACTIVE"), ("price", "11"));
        var api = new FakeApi((_, _) => ExistingProduct);

        var result = await Run(o, api);

        Assert.Empty(api.Mutations);
        var lookup = api.Calls.Single(c => c.Query.Contains("productByIdentifier"));
        Assert.Equal("taza", lookup.Variables!.Value.GetProperty("identifier").GetProperty("handle").GetString());
        var row = Assert.Single(result.Table.Rows);
        Assert.Equal("prueba", row["Resultado"]);
        Assert.Contains("titulo: 'Taza vieja' → 'Taza nueva'", row["Cambios"]);
        Assert.Contains("estado: 'DRAFT' → 'ACTIVE'", row["Cambios"]);
        Assert.Contains("precio T-R: 10.00 → 11.00", row["Cambios"]);
        Assert.Contains("precio T-A: 10.00 → 11.00", row["Cambios"]);
    }

    [Fact]
    public async Task ActualizarProducto_Aplicando_SoloCambiaLaVarianteDelSku()
    {
        var o = Options(ShopifyStoreOperations.ProductUpdate, """{"handle":"taza","sku":"T-A","price":"12","tags":["a","nuevo"]}""",
            ("applyChanges", "true"));
        var api = new FakeApi((q, _) =>
            q.Contains("productByIdentifier") ? ExistingProduct
            : q.Contains("productUpdate(") ? """{"productUpdate":{"product":{"id":"gid://shopify/Product/5"},"userErrors":[]}}"""
            : """{"productVariantsBulkUpdate":{"productVariants":[],"userErrors":[]}}""");

        var result = await Run(o, api);

        var mutations = api.Mutations.ToList();
        Assert.Equal(2, mutations.Count);
        var product = mutations[0].Variables!.Value.GetProperty("product");
        Assert.Equal("gid://shopify/Product/5", product.GetProperty("id").GetString());
        Assert.False(product.TryGetProperty("handle", out _));
        Assert.Equal(2, product.GetProperty("tags").GetArrayLength());
        var variants = mutations[1].Variables!.Value.GetProperty("variants");
        Assert.Equal(1, variants.GetArrayLength());
        Assert.Equal("gid://shopify/ProductVariant/2", variants[0].GetProperty("id").GetString());
        Assert.False(variants[0].TryGetProperty("inventoryItem", out _));
        Assert.Equal("actualizado", Assert.Single(result.Table.Rows)["Resultado"]);
    }

    [Fact]
    public async Task ActualizarProducto_SinDiferencias_NoMandaNada()
    {
        var o = Options(ShopifyStoreOperations.ProductUpdate, null, ("handle", "taza"), ("title", "Taza vieja"), ("applyChanges", "true"));
        var api = new FakeApi((_, _) => ExistingProduct);

        var result = await Run(o, api);

        Assert.Empty(api.Mutations);
        Assert.Equal("sin cambios", Assert.Single(result.Table.Rows)["Resultado"]);
    }

    [Fact]
    public async Task ActualizarProducto_NoEncontrado()
    {
        var o = Options(ShopifyStoreOperations.ProductUpdate, null, ("sku", "NO-EXISTE"), ("price", "5"));
        var api = new FakeApi((_, _) => """{"productVariants":{"nodes":[]}}""");

        var result = await Run(o, api);

        Assert.Equal("sku:'NO-EXISTE'", api.Calls.Last().Variables!.Value.GetProperty("query").GetString());
        Assert.Equal("no encontrado", Assert.Single(result.Table.Rows)["Resultado"]);
    }

    [Fact]
    public async Task Descuento_Aplicando_MandaPorcentajeComoFraccionYParaTodos()
    {
        var o = Options(ShopifyStoreOperations.DiscountCreate, null,
            ("code", "NAVIDAD20"), ("value", "20"), ("minimumSubtotal", "50"), ("applyChanges", "true"));
        var api = new FakeApi((_, _) => """{"discountCodeBasicCreate":{"codeDiscountNode":{"id":"gid://shopify/DiscountCodeNode/9"},"userErrors":[]}}""");

        var result = await Run(o, api);

        var input = Assert.Single(api.Mutations).Variables!.Value.GetProperty("discount");
        Assert.Equal("NAVIDAD20", input.GetProperty("code").GetString());
        Assert.Equal(0.2, input.GetProperty("customerGets").GetProperty("value").GetProperty("percentage").GetDouble(), 6);
        Assert.True(input.GetProperty("customerGets").GetProperty("items").GetProperty("all").GetBoolean());
        Assert.Equal("ALL", input.GetProperty("context").GetProperty("all").GetString());
        Assert.Equal("50.00", input.GetProperty("minimumRequirement").GetProperty("subtotal").GetProperty("greaterThanOrEqualToSubtotal").GetString());
        var row = Assert.Single(result.Table.Rows);
        Assert.Equal("creado", row["Resultado"]);
        Assert.Contains("20 %", row["Descuento"]);
        Assert.Equal("https://admin.shopify.com/store/mitienda/discounts/9", row["Admin"]);
    }

    [Fact]
    public async Task Descuento_EnModoPrueba_NoSeCrea()
    {
        var o = Options(ShopifyStoreOperations.DiscountCreate, null, ("code", "X10"), ("value", "10"), ("valueType", "amount"));
        var api = new FakeApi((_, _) => throw new InvalidOperationException("no deberia llamar"));

        var result = await Run(o, api);

        Assert.Empty(api.Mutations);
        var row = Assert.Single(result.Table.Rows);
        Assert.Equal("prueba", row["Resultado"]);
        Assert.Contains("10.00 EUR", row["Descuento"]);
    }

    [Fact]
    public async Task GraphQl_DevuelveElJsonYBloqueaMutacionesSinPermiso()
    {
        var query = Options(ShopifyStoreOperations.GraphQl, null, ("graphql", "{ products(first: 1) { nodes { title } } }"));
        var api = new FakeApi((_, _) => """{"products":{"nodes":[{"title":"Taza ñ"}]}}""");
        var result = await Run(query, api);
        Assert.Contains("\"title\": \"Taza ñ\"", result.RawContent);

        var mutation = Options(ShopifyStoreOperations.GraphQl, null, ("graphql", "mutation { x }"));
        var ex = await Assert.ThrowsAsync<ShopifyStoreException>(() => Run(mutation, new FakeApi((_, _) => "{}")));
        Assert.Contains("Aplicar cambios", ex.Message);
    }
}
