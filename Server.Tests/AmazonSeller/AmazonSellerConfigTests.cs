using Server.Services.AmazonSeller;
using Xunit;

namespace Server.Tests.AmazonSeller;

public class AmazonSellerConfigTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static Func<string, string> Config(params (string Key, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Key, v => v.Value);
        return key => map.GetValueOrDefault(key, "");
    }

    private static AmazonSellerOptions Ok(string op, Func<string, string> config, string? input = null)
    {
        var (options, error) = AmazonSellerConfig.FromConfig(op, config, input, Now);
        Assert.Null(error);
        return options!;
    }

    private static string Fails(string op, Func<string, string> config, string? input = null)
    {
        var (options, error) = AmazonSellerConfig.FromConfig(op, config, input, Now);
        Assert.Null(options);
        return error!;
    }

    [Fact]
    public void OperacionDesconocida_Falla()
    {
        Assert.Contains("desconocida", Fails("amazon-nada", Config()));
    }

    [Fact]
    public void Pedidos_PorDefecto_EspanaUltimos7DiasTabla()
    {
        var o = Ok(AmazonSellerOperations.Orders, Config());

        Assert.Equal("A1RKKUPIHCS9HS", o.Marketplace.Id);
        Assert.Equal(AmazonMarketplaces.Europe, o.Marketplace.Region);
        Assert.Equal(Now.AddDays(-7), o.From);
        Assert.Null(o.To);
        Assert.Equal("table", o.OutputFormat);
        Assert.Equal(100, o.MaxResults);
        Assert.False(o.Sandbox);
    }

    [Fact]
    public void Marketplace_AceptaCodigoIdYGb()
    {
        Assert.Equal("ATVPDKIKX0DER", Ok(AmazonSellerOperations.Orders, Config(("marketplace", "us"))).Marketplace.Id);
        Assert.Equal("UK", Ok(AmazonSellerOperations.Orders, Config(("marketplace", "GB"))).Marketplace.Code);
        Assert.Equal("DE", Ok(AmazonSellerOperations.Orders, Config(("marketplace", "A1PA6795UKMFR9"))).Marketplace.Code);
        Assert.Equal(AmazonMarketplaces.FarEast, Ok(AmazonSellerOperations.Orders, Config(("marketplace", "JP"))).Marketplace.Region);
        Assert.Contains("Marketplace", Fails(AmazonSellerOperations.Orders, Config(("marketplace", "XX"))));
    }

    [Fact]
    public void Pedidos_EstadosYCanal_SeValidan()
    {
        var o = Ok(AmazonSellerOperations.Orders, Config(("orderStatuses", "shipped, unshipped"), ("fulfilledBy", "AMAZON")));
        Assert.Equal(["SHIPPED", "UNSHIPPED"], o.FulfillmentStatuses);
        Assert.Equal(["AMAZON"], o.FulfilledBy);

        Assert.Contains("Estado", Fails(AmazonSellerOperations.Orders, Config(("orderStatuses", "ENTREGADO"))));
    }

    [Fact]
    public void Fechas_FinFuturoSeRecortaYFinanzasNoPasaDe180Dias()
    {
        var o = Ok(AmazonSellerOperations.Orders, Config(("startDate", "2026-12-01"), ("endDate", "2026-12-31")));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), o.From);
        // Amazon exige que "hasta" sea al menos 2 minutos anterior a la llamada.
        Assert.True(o.To <= Now.AddMinutes(-2));

        Assert.Contains("180", Fails(AmazonSellerOperations.Finances, Config(("days", "200"))));
        Assert.Contains("yyyy-MM-dd", Fails(AmazonSellerOperations.Orders, Config(("startDate", "01/12/2026"))));
    }

    [Fact]
    public void Catalogo_SinPalabrasClaveUsaLaPrimeraLineaDeLaEntrada()
    {
        var o = Ok(AmazonSellerOperations.Catalog, Config(), "botella termica\notra linea");

        Assert.Equal("KEYWORDS", o.IdentifierType);
        Assert.Equal("botella termica", o.Keywords);
        Assert.Contains("palabras clave", Fails(AmazonSellerOperations.Catalog, Config()));
    }

    [Fact]
    public void Ofertas_ExtraeAsinsDelTextoYDeLaConfiguracionSinRepetir()
    {
        var o = Ok(AmazonSellerOperations.Offers, Config(("identifiers", "B0AAAAAAAA")),
            "| B0BBBBBBBB | algo | b0aaaaaaaa | 123-1234567-1234567");

        Assert.Equal(["B0AAAAAAAA", "B0BBBBBBBB"], o.Identifiers);
        Assert.Contains("ASIN", Fails(AmazonSellerOperations.Offers, Config(), "sin asins aqui"));
    }

    [Fact]
    public void Tarifas_ExigenPrecio_YAceptanComaDecimal()
    {
        Assert.Contains("precio", Fails(AmazonSellerOperations.Fees, Config(("identifiers", "B0AAAAAAAA"))));

        var o = Ok(AmazonSellerOperations.Fees, Config(("identifiers", "B0AAAAAAAA"), ("price", "19,99")));
        Assert.Equal(19.99m, o.Price);
        Assert.True(o.FulfilledByAmazon);
    }

    [Fact]
    public void Resenas_ExtraeIdsDePedidoDeLaEntrada()
    {
        var input = "| 405-1111111-2222222 | 2026-11-20 | SHIPPED |\n| 405-3333333-4444444 | ... |";
        var o = Ok(AmazonSellerOperations.ReviewRequest, Config(), input);

        Assert.Equal(["405-1111111-2222222", "405-3333333-4444444"], o.Identifiers);
        Assert.False(o.ApplyChanges);
        Assert.Contains("pedido", Fails(AmazonSellerOperations.ReviewRequest, Config(), "nada"));
    }

    [Fact]
    public void Inventario_SkusDeLaEntradaUnoPorLinea()
    {
        var o = Ok(AmazonSellerOperations.Inventory, Config(("identifiers", "SKU-1")), "SKU-2\nSKU-1\nSKU-3");
        Assert.Equal(["SKU-1", "SKU-2", "SKU-3"], o.Identifiers);
    }

    [Fact]
    public void Informe_ExigeTipoValido()
    {
        Assert.Contains("informe", Fails(AmazonSellerOperations.Reports, Config()));
        Assert.Contains("no valido", Fails(AmazonSellerOperations.Reports, Config(("reportType", "GET; DROP"))));

        var o = Ok(AmazonSellerOperations.Reports, Config(
            ("reportType", "get_sales_and_traffic_report"), ("reportOptions", "dateGranularity=DAY\nasinGranularity=CHILD")));
        Assert.Equal("GET_SALES_AND_TRAFFIC_REPORT", o.ReportType);
        Assert.Equal("CHILD", o.ReportOptions["asinGranularity"]);
    }

    [Fact]
    public void ActualizarListing_JsonDeEntradaEnBloqueMandaSobreLaConfiguracion()
    {
        var input = """
            Aqui tienes el copy:
            ```json
            [{"sku":"SKU-1","title":"Titulo nuevo","bullets":["Uno","Dos"]},
             {"sku":"SKU-2","price":"24.90"}]
            ```
            """;
        var o = Ok(AmazonSellerOperations.ListingUpdate, Config(("description", "Desc por defecto")), input);

        Assert.Equal(2, o.ListingChanges.Count);
        Assert.Equal("Titulo nuevo", o.ListingChanges[0].Title);
        Assert.Equal(["Uno", "Dos"], o.ListingChanges[0].Bullets);
        Assert.Equal("Desc por defecto", o.ListingChanges[0].Description);
        Assert.Equal(24.90m, o.ListingChanges[1].Price);
        Assert.False(o.ApplyChanges);
    }

    [Fact]
    public void ActualizarListing_SinSkuOSinCambios_Falla()
    {
        Assert.Contains("SKU", Fails(AmazonSellerOperations.ListingUpdate, Config(("price", "10"))));
        Assert.Contains("ningun cambio", Fails(AmazonSellerOperations.ListingUpdate, Config(("sku", "SKU-1"))));
        Assert.Contains("10 bullets", Fails(AmazonSellerOperations.ListingUpdate,
            Config(("sku", "SKU-1"), ("bullets", string.Join("\n", Enumerable.Range(1, 11).Select(i => $"b{i}"))))));
    }

    [Fact]
    public void Credenciales_AceptanSnakeCaseYAvisanDeLoQueFalta()
    {
        var c = AmazonSellerCredentials.Parse("""{"client_id":"id","client_secret":"sec","refresh_token":"Atzr|x"}""");
        Assert.Equal("id", c.ClientId);
        Assert.Null(c.SellerId);
        Assert.Throws<AmazonSellerException>(() => c.RequireSellerId());

        var ex = Assert.Throws<AmazonSellerException>(() => AmazonSellerCredentials.Parse("""{"clientId":"id"}"""));
        Assert.Contains("clientSecret", ex.Message);
        Assert.Contains("refreshToken", ex.Message);
        Assert.Throws<AmazonSellerException>(() => AmazonSellerCredentials.Parse("no es json"));
    }
}
