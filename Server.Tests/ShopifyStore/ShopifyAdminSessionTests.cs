using System.Net;
using System.Text;
using Server.Services.Shopify;
using Server.Services.ShopifyStore;
using Xunit;

namespace Server.Tests.ShopifyStore;

/// <summary>
/// Sesion contra la Admin API con un HTTP falso: un solo token por sesion, version
/// de la API, reintentos cuando Shopify limita y mensajes de error legibles.
/// </summary>
public class ShopifyAdminSessionTests
{
    private sealed class FakeHttp(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];
        private int _graphQlCalls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request, body));
            if (request.RequestUri!.AbsolutePath.EndsWith("/oauth/access_token"))
                return Json("""{"access_token":"shpat_tok","scope":"read_products"}""");
            return respond(request, ++_graphQlCalls);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static async Task<(ShopifyAdminSession Session, FakeHttp Http)> Open(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var http = new FakeHttp(respond);
        var service = new ShopifyService(new HttpClient(http));
        var session = await service.OpenSessionAsync("https://mitienda.myshopify.com/", "id", "secret");
        session.DelayAsync = (_, _) => Task.CompletedTask;
        return (session, http);
    }

    [Fact]
    public async Task PideElTokenUnaVezYUsaLaVersionVigente()
    {
        var (session, http) = await Open((_, _) => Json("""{"data":{"shop":{"name":"Mi Tienda"}}}"""));

        var first = await session.ExecuteAsync("{ shop { name } }", null, default);
        await session.ExecuteAsync("{ shop { name } }", new { first = 1 }, default);

        Assert.Equal("Mi Tienda", first.GetProperty("shop").GetProperty("name").GetString());
        Assert.Equal("mitienda.myshopify.com", session.ShopDomain);
        Assert.Single(http.Requests, r => r.Request.RequestUri!.AbsolutePath.EndsWith("/oauth/access_token"));
        var calls = http.Requests.Where(r => r.Request.RequestUri!.AbsolutePath.EndsWith("graphql.json")).ToList();
        Assert.Equal(2, calls.Count);
        Assert.All(calls, c =>
        {
            Assert.Equal("/admin/api/2026-10/graphql.json", c.Request.RequestUri!.AbsolutePath);
            Assert.Equal("shpat_tok", c.Request.Headers.GetValues("X-Shopify-Access-Token").Single());
        });
        Assert.DoesNotContain("variables", calls[0].Body);
        Assert.Contains("\"variables\":{\"first\":1}", calls[1].Body);
    }

    [Fact]
    public async Task ReintentaCuandoShopifyLimita()
    {
        var (session, http) = await Open((_, n) => n switch
        {
            1 => Json("""{"errors":[{"message":"Throttled","extensions":{"code":"THROTTLED"}}]}"""),
            2 => Json("{}", HttpStatusCode.TooManyRequests),
            3 => Json("oops", HttpStatusCode.BadGateway),
            _ => Json("""{"data":{"ok":true}}"""),
        });

        var data = await session.ExecuteAsync("{ ok }", null, default);

        Assert.True(data.GetProperty("ok").GetBoolean());
        Assert.Equal(4, http.Requests.Count(r => r.Request.RequestUri!.AbsolutePath.EndsWith("graphql.json")));
    }

    [Fact]
    public async Task SiempreLimitado_FallaTrasCincoIntentos()
    {
        var (session, _) = await Open((_, _) => Json("{}", HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<ShopifyStoreException>(() => session.ExecuteAsync("{ ok }", null, default));
        Assert.Contains("5 intentos", ex.Message);
    }

    [Fact]
    public async Task PermisoDenegado_DiceQueFaltaUnScope()
    {
        var (session, _) = await Open((_, _) => Json(
            """{"errors":[{"message":"Access denied for orders field.","extensions":{"code":"ACCESS_DENIED"}}]}"""));
        var ex = await Assert.ThrowsAsync<ShopifyStoreException>(() => session.ExecuteAsync("{ orders { nodes { id } } }", null, default));
        Assert.Contains("Access denied for orders field", ex.Message);
        Assert.Contains("scope", ex.Message);
    }

    [Fact]
    public async Task TokenRechazado_ExplicaQueRevisar()
    {
        var (session, _) = await Open((_, _) => Json("""{"errors":"[API] Invalid API key or access token"}""", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<ShopifyStoreException>(() => session.ExecuteAsync("{ ok }", null, default));
        Assert.Contains("401", ex.Message);
        Assert.Contains("Client Secret", ex.Message);
    }
}
