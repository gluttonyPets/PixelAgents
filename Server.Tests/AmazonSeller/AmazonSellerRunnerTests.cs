using System.IO.Compression;
using System.Net;
using System.Text;
using Server.Models;
using Server.Services.AmazonSeller;
using Server.Services.Ai;
using Xunit;

namespace Server.Tests.AmazonSeller;

/// <summary>
/// Recorre las operaciones con un HTTP falso: token de LWA, cabecera de acceso,
/// paginacion, sondeo de informes, reintentos ante 429 y el modo validacion.
/// </summary>
public class AmazonSellerRunnerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Token() => Json("""{"access_token":"Atza|tok","expires_in":3600}""");

    // El token se cachea por refresh token: uno distinto por test para que no se pisen.
    private static AmazonSellerCredentials Creds(string? sellerId = "SELLER") =>
        new("client", "secret", "Atzr|" + Guid.NewGuid(), sellerId);

    private static AmazonSellerOptions Options(string op, string? input = null, params (string Key, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Key, v => v.Value);
        var (o, error) = AmazonSellerConfig.FromConfig(op, k => map.GetValueOrDefault(k, ""), input, Now);
        Assert.Null(error);
        return o!;
    }

    private static (AmazonSellerRunner Runner, FakeHttp Http) Runner(
        AmazonSellerOptions o, Func<HttpRequestMessage, HttpResponseMessage> respond, AmazonSellerCredentials? creds = null)
    {
        var http = new FakeHttp(r => r.RequestUri!.Host == "api.amazon.com" ? Token() : respond(r));
        var service = new AmazonSellerService(new HttpClient(http)) { DelayAsync = (_, _) => Task.CompletedTask };
        var runner = new AmazonSellerRunner(service, creds ?? Creds(), o) { DelayAsync = (_, _) => Task.CompletedTask };
        return (runner, http);
    }

    [Fact]
    public async Task Pedidos_PaginaConElTokenYMandaElAccessToken()
    {
        var o = Options(AmazonSellerOperations.Orders);
        var (runner, http) = Runner(o, r => r.RequestUri!.Query.Contains("paginationToken=p2")
            ? Json("""{"orders":[{"orderId":"2","orderItems":[]}],"pagination":{}}""")
            : Json("""{"orders":[{"orderId":"1","orderItems":[]}],"pagination":{"nextToken":"p2"}}"""));

        var result = await runner.RunAsync(CancellationToken.None);

        Assert.Equal(["1", "2"], result.Table.Rows.Select(r => r["Pedido"]));
        var api = http.Requests.Where(r => r.RequestUri!.Host != "api.amazon.com").ToList();
        Assert.Equal(2, api.Count);
        Assert.All(api, r => Assert.Equal("sellingpartnerapi-eu.amazon.com", r.RequestUri!.Host));
        Assert.All(api, r => Assert.Equal("Atza|tok", r.Headers.GetValues("x-amz-access-token").Single()));
        // El token de LWA se pide una sola vez.
        Assert.Single(http.Requests, r => r.RequestUri!.Host == "api.amazon.com");
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Pedidos_AvisaSiQuedanMasDeLosPedidos()
    {
        var o = Options(AmazonSellerOperations.Orders, null, ("maxResults", "1"));
        var (runner, _) = Runner(o, _ => Json("""{"orders":[{"orderId":"1","orderItems":[]}],"pagination":{"nextToken":"mas"}}"""));

        var result = await runner.RunAsync(CancellationToken.None);

        Assert.Single(result.Table.Rows);
        Assert.Contains(result.Warnings, w => w.Contains("Hay mas resultados"));
    }

    [Fact]
    public async Task Reintenta429YLuegoFunciona()
    {
        var o = Options(AmazonSellerOperations.Finances);
        var calls = 0;
        var (runner, _) = Runner(o, _ => ++calls < 3
            ? Json("""{"errors":[{"code":"QuotaExceeded","message":"You exceeded your quota"}]}""", HttpStatusCode.TooManyRequests)
            : Json("""{"payload":{"transactions":[]}}"""));

        var result = await runner.RunAsync(CancellationToken.None);

        Assert.Equal(3, calls);
        Assert.Empty(result.Table.Rows);
    }

    [Fact]
    public async Task Error403_EsUnaExcepcionLegible()
    {
        var o = Options(AmazonSellerOperations.Inventory);
        var (runner, _) = Runner(o, _ => Json("""{"errors":[{"code":"Unauthorized","message":"Access denied"}]}""", HttpStatusCode.Forbidden));

        var ex = await Assert.ThrowsAsync<AmazonSellerException>(() => runner.RunAsync(CancellationToken.None));
        Assert.Contains("Unauthorized: Access denied", ex.Message);
        Assert.Equal(403, ex.StatusCode);
    }

    [Fact]
    public async Task Informe_SondeaDescargaGzipYAdjuntaElDocumento()
    {
        var o = Options(AmazonSellerOperations.Reports, null, ("reportType", "GET_MERCHANT_LISTINGS_ALL_DATA"));
        var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
            z.Write(Encoding.UTF8.GetBytes("seller-sku\tprice\nSKU-1\t19.99\n"));

        var polls = 0;
        var (runner, _) = Runner(o, r => r.RequestUri!.AbsolutePath switch
        {
            "/reports/2021-06-30/reports" => Json("""{"reportId":"R1"}""", HttpStatusCode.Accepted),
            "/reports/2021-06-30/reports/R1" => ++polls < 2
                ? Json("""{"processingStatus":"IN_PROGRESS"}""")
                : Json("""{"processingStatus":"DONE","reportDocumentId":"D1"}"""),
            "/reports/2021-06-30/documents/D1" => Json("""{"url":"https://s3.example.test/doc","compressionAlgorithm":"GZIP"}"""),
            "/doc" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gz.ToArray()) },
            var path => throw new InvalidOperationException(path),
        });

        var result = await runner.RunAsync(CancellationToken.None);

        Assert.Equal(2, polls);
        Assert.Equal("SKU-1", result.Table.Rows[0]["seller-sku"]);
        Assert.NotNull(result.Document);
        Assert.EndsWith(".tsv", result.Document!.Value.FileName);
    }

    [Fact]
    public async Task Informe_FatalFalla()
    {
        var o = Options(AmazonSellerOperations.Reports, null, ("reportType", "GET_MERCHANT_LISTINGS_ALL_DATA"));
        var (runner, _) = Runner(o, r => r.Method == HttpMethod.Post
            ? Json("""{"reportId":"R1"}""")
            : Json("""{"processingStatus":"FATAL"}"""));

        var ex = await Assert.ThrowsAsync<AmazonSellerException>(() => runner.RunAsync(CancellationToken.None));
        Assert.Contains("FATAL", ex.Message);
    }

    [Fact]
    public async Task ActualizarListing_BuscaElTipoDeProductoYValidaSinPublicar()
    {
        var o = Options(AmazonSellerOperations.ListingUpdate, null, ("sku", "SKU-1"), ("price", "21.5"));
        string? patchBody = null;
        string? patchQuery = null;
        var (runner, _) = Runner(o, r =>
        {
            if (r.Method == HttpMethod.Get)
                return Json("""{"sku":"SKU-1","summaries":[{"marketplaceId":"A1RKKUPIHCS9HS","productType":"BOTTLE"}]}""");
            patchBody = r.Content!.ReadAsStringAsync().Result;
            patchQuery = r.RequestUri!.Query;
            return Json("""{"sku":"SKU-1","status":"VALID","submissionId":"S1","issues":[]}""");
        });

        var result = await runner.RunAsync(CancellationToken.None);

        Assert.Contains("\"productType\":\"BOTTLE\"", patchBody);
        Assert.Contains("mode=VALIDATION_PREVIEW", patchQuery);
        Assert.Equal("VALID", result.Table.Rows[0]["Resultado"]);
        Assert.Contains("Nada se ha publicado", result.Table.Summary[0]);
    }

    [Fact]
    public async Task ActualizarListing_SinSellerIdFalla()
    {
        var o = Options(AmazonSellerOperations.ListingUpdate, null, ("sku", "SKU-1"), ("price", "21.5"));
        var (runner, _) = Runner(o, _ => Json("{}"), Creds(sellerId: null));

        var ex = await Assert.ThrowsAsync<AmazonSellerException>(() => runner.RunAsync(CancellationToken.None));
        Assert.Contains("sellerId", ex.Message);
    }

    [Fact]
    public async Task Resenas_EnModoPruebaNoEnviaNada()
    {
        var o = Options(AmazonSellerOperations.ReviewRequest, "405-1111111-2222222 405-3333333-4444444");
        var (runner, http) = Runner(o, r => r.RequestUri!.AbsolutePath.Contains("2222222")
            ? Json("""{"_links":{"actions":[{"name":"productReviewAndSellerFeedback"}]}}""")
            : Json("""{"_links":{"actions":[]}}"""));

        var result = await runner.RunAsync(CancellationToken.None);

        Assert.Equal("se puede solicitar", result.Table.Rows[0]["Resultado"]);
        Assert.Equal("no disponible", result.Table.Rows[1]["Resultado"]);
        Assert.DoesNotContain(http.Requests, r => r.Method == HttpMethod.Post && r.RequestUri!.Host != "api.amazon.com");
    }

    [Fact]
    public async Task Resenas_ConAplicarEnviaLaSolicitud()
    {
        var o = Options(AmazonSellerOperations.ReviewRequest, "405-1111111-2222222", ("applyChanges", "true"));
        var (runner, http) = Runner(o, r => r.Method == HttpMethod.Post
            ? Json("{}", HttpStatusCode.Created)
            : Json("""{"_links":{"actions":[{"name":"productReviewAndSellerFeedback"}]}}"""));

        var result = await runner.RunAsync(CancellationToken.None);

        Assert.Equal("enviada", result.Table.Rows[0]["Resultado"]);
        var post = Assert.Single(http.Requests, r => r.Method == HttpMethod.Post && r.RequestUri!.Host != "api.amazon.com");
        Assert.EndsWith("/solicitations/productReviewAndSellerFeedback", post.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task CredencialRechazada_ExplicaQueRevisar()
    {
        var o = Options(AmazonSellerOperations.Orders);
        var http = new FakeHttp(_ => Json("""{"error":"invalid_grant","error_description":"The request has an invalid grant parameter"}""", HttpStatusCode.BadRequest));
        var runner = new AmazonSellerRunner(new AmazonSellerService(new HttpClient(http)), Creds(), o);

        var ex = await Assert.ThrowsAsync<AmazonSellerException>(() => runner.RunAsync(CancellationToken.None));
        Assert.Contains("invalid_grant", ex.Message);
        Assert.Contains("refreshToken", ex.Message);
    }
}

/// <summary>
/// Como Search Console, el nodo es una fuente de datos: sin entrada conectada
/// arranca solo; con una entrada conectada espera a que llegue.
/// </summary>
public class AmazonSellerGraphTests
{
    private static ProjectModule Node(string moduleType) => new()
    {
        Id = Guid.NewGuid(),
        AiModule = new AiModule { Id = Guid.NewGuid(), Name = moduleType, ModuleType = moduleType },
    };

    [Fact]
    public void SinEntrada_ArrancaSolo()
    {
        var amazon = Node("AmazonSeller");
        var text = Node("Text");
        var graph = ExecutionGraph.Build([amazon, text],
        [
            new() { Id = Guid.NewGuid(), FromModuleId = amazon.Id, FromPort = "output_text", ToModuleId = text.Id, ToPort = "input_prompt" },
        ]);
        graph.MarkInitialReadyNodes();

        Assert.Contains(amazon.Id, graph.GetReadyNodes().Select(n => n.ModuleId));
    }

    [Fact]
    public void ConEntrada_EsperaAlModuloAnterior()
    {
        var start = Node("Start");
        var orders = Node("AmazonSeller");
        var reviews = Node("AmazonSeller");
        var graph = ExecutionGraph.Build([start, orders, reviews],
        [
            new() { Id = Guid.NewGuid(), FromModuleId = orders.Id, FromPort = "output_text", ToModuleId = reviews.Id, ToPort = "input_data" },
        ]);
        graph.MarkInitialReadyNodes();

        var ready = graph.GetReadyNodes().Select(n => n.ModuleId).ToHashSet();
        Assert.Contains(orders.Id, ready);
        Assert.DoesNotContain(reviews.Id, ready);
    }
}
