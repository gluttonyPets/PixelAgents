using Server.Services.ShopifyStore;
using Xunit;

namespace Server.Tests.ShopifyStore;

public class ShopifyStoreConfigTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private static Func<string, string> Config(params (string Key, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Key, v => v.Value);
        return key => map.GetValueOrDefault(key, "");
    }

    private static ShopifyStoreOptions Ok(string op, Func<string, string> config, string? input = null)
    {
        var (options, error) = ShopifyStoreConfig.FromConfig(op, config, input, Now);
        Assert.Null(error);
        return options!;
    }

    private static string Fails(string op, Func<string, string> config, string? input = null)
    {
        var (options, error) = ShopifyStoreConfig.FromConfig(op, config, input, Now);
        Assert.Null(options);
        return error!;
    }

    [Fact]
    public void OperacionDesconocida_Falla()
    {
        Assert.Contains("desconocida", Fails("shopify-nada", Config()));
    }

    [Fact]
    public void TodasLasOperacionesTienenIdUnico()
    {
        var ids = ShopifyStoreOperations.All.Select(o => o.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(ids, id => Assert.StartsWith("shopify-", id));
    }

    [Fact]
    public void Productos_SinBusqueda_UsaLaPrimeraLineaDeLaEntradaYElEstado()
    {
        var o = Ok(ShopifyStoreOperations.Products, Config(("status", "active")), "botella termica\notra linea");
        Assert.Equal("botella termica", o.Query);
        Assert.Equal("ACTIVE", o.ProductStatus);
        Assert.Equal("botella termica status:ACTIVE", ShopifyStoreQueries.ProductsSearch(o));
        Assert.Equal("table", o.OutputFormat);
        Assert.Equal(100, o.MaxResults);
    }

    [Fact]
    public void Productos_EstadoNoValido_Falla()
    {
        Assert.Contains("Estado de producto", Fails(ShopifyStoreOperations.Products, Config(("status", "BORRADO"))));
    }

    [Fact]
    public void Pedidos_PorDefecto_Ultimos7DiasConFiltros()
    {
        var o = Ok(ShopifyStoreOperations.Orders, Config(("financialStatus", "PAID"), ("fulfillmentStatus", "unfulfilled")));
        Assert.Equal(Now.AddDays(-7), o.From);
        Assert.Null(o.To);
        Assert.Equal("created_at:>='2026-12-16T12:00:00Z' financial_status:paid fulfillment_status:unfulfilled",
            ShopifyStoreQueries.OrdersSearch(o));
    }

    [Fact]
    public void Pedidos_FechasFijas_YFiltroLibre()
    {
        var o = Ok(ShopifyStoreOperations.Orders,
            Config(("startDate", "2026-11-01"), ("endDate", "2026-11-30"), ("query", "tag:mayorista")));
        Assert.Equal("created_at:>='2026-11-01T00:00:00Z' created_at:<='2026-11-30T23:59:59Z' tag:mayorista",
            ShopifyStoreQueries.OrdersSearch(o));
    }

    [Theory]
    [InlineData("startDate", "01/11/2026", "yyyy-MM-dd")]
    [InlineData("days", "0", "entre 1 y 3650")]
    [InlineData("financialStatus", "cobrado", "Estado de pago")]
    [InlineData("fulfillmentStatus", "enviando", "Estado de envio")]
    [InlineData("maxResults", "5000", "maxResults")]
    [InlineData("outputFormat", "xml", "Formato")]
    public void Pedidos_ValoresNoValidos_Fallan(string key, string value, string expected)
    {
        Assert.Contains(expected, Fails(ShopifyStoreOperations.Orders, Config((key, value))));
    }

    [Fact]
    public void Pedidos_FinAnteriorAlInicio_Falla()
    {
        Assert.Contains("anterior", Fails(ShopifyStoreOperations.Orders, Config(("startDate", "2026-11-10"), ("endDate", "2026-11-01"))));
    }

    [Fact]
    public void Ventas_ExcluyeLosPedidosDePrueba_YPorDefecto30Dias()
    {
        var o = Ok(ShopifyStoreOperations.Sales, Config(("groupBy", "day")));
        Assert.Equal("day", o.GroupBy);
        Assert.Equal(1000, o.MaxResults);
        Assert.Equal("created_at:>='2026-11-23T12:00:00Z' test:false", ShopifyStoreQueries.SalesSearch(o));
        Assert.Contains("Agrupacion", Fails(ShopifyStoreOperations.Sales, Config(("groupBy", "semana"))));
    }

    [Fact]
    public void Inventario_JuntaLosSkusDeLaConfigYDeLaEntrada()
    {
        var o = Ok(ShopifyStoreOperations.Inventory, Config(("skus", "A-1\nB-2"), ("lowStockThreshold", "3")),
            """[{"sku":"B-2"},{"sku":"C'3"}]""");
        Assert.Equal(["A-1", "B-2", "C'3"], o.Skus);
        Assert.Equal(3, o.LowStockThreshold);
        var search = Assert.Single(ShopifyStoreQueries.VariantSearches(o));
        Assert.Equal(@"(sku:'A-1' OR sku:'B-2' OR sku:'C\'3')", search);
    }

    [Fact]
    public void Inventario_MuchosSkus_SeReparteEnVariasBusquedas()
    {
        var skus = string.Join("\n", Enumerable.Range(1, 60).Select(i => $"SKU-{i}"));
        var o = Ok(ShopifyStoreOperations.Inventory, Config(("skus", skus)));
        Assert.Equal(3, ShopifyStoreQueries.VariantSearches(o).Count);
    }

    [Fact]
    public void CrearProducto_DesdeLaConfig_PorDefectoBorrador()
    {
        var o = Ok(ShopifyStoreOperations.ProductCreate,
            Config(("title", "Botella"), ("price", "19,90"), ("tags", "verano, novedad, verano"), ("sku", "BOT-1")));
        var c = Assert.Single(o.ProductChanges);
        Assert.Equal("Botella", c.Title);
        Assert.Equal("DRAFT", c.Status);
        Assert.Equal(19.90m, c.Price);
        Assert.Equal(["verano", "novedad"], c.Tags);
        Assert.False(o.ApplyChanges);
    }

    [Fact]
    public void CrearProducto_SinTitulo_Falla()
    {
        Assert.Contains("titulo", Fails(ShopifyStoreOperations.ProductCreate, Config(("price", "10"))));
    }

    [Fact]
    public void CrearProducto_JsonDeUnModuloDeTexto_MandaSobreLaConfig()
    {
        const string input = """
            Aqui tienes los productos:
            ```json
            {"products": [
              {"title": "Taza", "description": "Ceramica.\n\nApta para <microondas>.", "price": 12.5,
               "tags": ["cocina"], "seo": {"title": "Taza de ceramica", "description": "La mejor taza"}},
              {"titulo": "Plato", "precio": "8,00", "status": "active"}
            ]}
            ```
            """;
        var o = Ok(ShopifyStoreOperations.ProductCreate, Config(("vendor", "Acme"), ("applyChanges", "true")), input);

        Assert.True(o.ApplyChanges);
        Assert.Equal(2, o.ProductChanges.Count);
        var taza = o.ProductChanges[0];
        Assert.Equal("<p>Ceramica.</p><p>Apta para &lt;microondas&gt;.</p>", taza.DescriptionHtml);
        Assert.Equal(12.5m, taza.Price);
        Assert.Equal("Acme", taza.Vendor);
        Assert.Equal("Taza de ceramica", taza.SeoTitle);
        Assert.Equal("La mejor taza", taza.SeoDescription);
        Assert.Equal("DRAFT", taza.Status);
        var plato = o.ProductChanges[1];
        Assert.Equal("Plato", plato.Title);
        Assert.Equal(8m, plato.Price);
        Assert.Equal("ACTIVE", plato.Status);
    }

    [Fact]
    public void CrearProducto_JsonRoto_Falla()
    {
        Assert.Contains("JSON", Fails(ShopifyStoreOperations.ProductCreate, Config(("title", "X")), "{\"title\": "));
    }

    [Fact]
    public void CrearProducto_MasDeCincuenta_Falla()
    {
        var input = "[" + string.Join(",", Enumerable.Range(1, 51).Select(i => $"{{\"title\":\"P{i}\"}}")) + "]";
        Assert.Contains("limite", Fails(ShopifyStoreOperations.ProductCreate, Config(("maxResults", "100")), input));
    }

    [Fact]
    public void ActualizarProducto_SinIdentificador_Falla()
    {
        Assert.Contains("handle", Fails(ShopifyStoreOperations.ProductUpdate, Config(("title", "Nuevo"))));
    }

    [Fact]
    public void ActualizarProducto_SinCambios_Falla()
    {
        Assert.Contains("ningun cambio", Fails(ShopifyStoreOperations.ProductUpdate, Config(("handle", "taza"))));
    }

    [Fact]
    public void ActualizarProducto_PorSku_ConPrecio()
    {
        var o = Ok(ShopifyStoreOperations.ProductUpdate, Config(), """{"sku": "TAZA-1", "price": "9.95"}""");
        var c = Assert.Single(o.ProductChanges);
        Assert.Equal("TAZA-1", c.Sku);
        Assert.Equal(9.95m, c.Price);
        Assert.Null(c.Status);
        Assert.False(c.HasProductFields);
        Assert.True(c.HasVariantFields);
    }

    [Fact]
    public void Descuento_CodigoDeLaEntradaYPorcentaje()
    {
        var o = Ok(ShopifyStoreOperations.DiscountCreate,
            Config(("value", "20"), ("endDate", "2026-12-31"), ("usageLimit", "100"), ("oncePerCustomer", "true")),
            "NAVIDAD20\nresto");
        var d = o.Discount!;
        Assert.Equal("NAVIDAD20", d.Code);
        Assert.Equal("NAVIDAD20", d.Title);
        Assert.Equal("percentage", d.ValueType);
        Assert.Equal(20m, d.Value);
        Assert.Equal(Now, d.StartsAt);
        Assert.Equal(new DateOnly(2026, 12, 31), DateOnly.FromDateTime(d.EndsAt!.Value.UtcDateTime));
        Assert.Equal(100, d.UsageLimit);
        Assert.True(d.OncePerCustomer);
    }

    [Theory]
    [InlineData("", "20", "percentage", "codigo")]
    [InlineData("CON ESPACIO", "20", "percentage", "no valido")]
    [InlineData("OK", "", "percentage", "valor")]
    [InlineData("OK", "150", "percentage", "100")]
    [InlineData("OK", "10", "regalo", "Tipo")]
    public void Descuento_ValoresNoValidos_Fallan(string code, string value, string type, string expected)
    {
        Assert.Contains(expected, Fails(ShopifyStoreOperations.DiscountCreate,
            Config(("code", code), ("value", value), ("valueType", type))));
    }

    [Fact]
    public void GraphQl_DetectaMutacionesYLeeLaEntrada()
    {
        var o = Ok(ShopifyStoreOperations.GraphQl, Config(),
            "```graphql\n# cambia el titulo\nmutation { productUpdate(product: {id: \"gid://shopify/Product/1\", title: \"X\"}) { userErrors { message } } }\n```");
        Assert.True(o.GraphQlIsMutation);
        Assert.StartsWith("# cambia", o.GraphQlQuery);
        Assert.Equal("json", o.OutputFormat);

        var q = Ok(ShopifyStoreOperations.GraphQl, Config(("graphql", "{ shop { name } }"), ("variables", "{\"first\": 5}")));
        Assert.False(q.GraphQlIsMutation);
        Assert.Equal("{\"first\": 5}", q.GraphQlVariables);
    }

    [Fact]
    public void GraphQl_SinConsultaOVariablesRotas_Falla()
    {
        Assert.Contains("consulta", Fails(ShopifyStoreOperations.GraphQl, Config()));
        Assert.Contains("variables", Fails(ShopifyStoreOperations.GraphQl, Config(("graphql", "{ shop { name } }"), ("variables", "[1]"))));
    }
}
