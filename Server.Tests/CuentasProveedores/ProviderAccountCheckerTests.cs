using System.Net;
using Server.Models;
using Server.Services.ProviderAccounts;
using Xunit;

namespace Server.Tests.CuentasProveedores;

public class ProviderAccountCheckerTests
{
    [Theory]
    // Sin saldo
    [InlineData("OpenAI", 429, """{"error":{"code":"insufficient_quota","message":"You exceeded your current quota"}}""", "depleted")]
    [InlineData("Anthropic", 400, """{"error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API."}}""", "depleted")]
    [InlineData("Google", 429, """{"error":{"status":"RESOURCE_EXHAUSTED","message":"Your prepayment credits are depleted."}}""", "depleted")]
    [InlineData("Anthropic", 402, "{}", "depleted")]
    // Clave caducada (respuestas reales de cada API a una clave falsa)
    [InlineData("OpenAI", 401, """{"error":{"code":"invalid_api_key"}}""", "expired")]
    [InlineData("Google", 400, """{"error":{"message":"API key not valid. Please pass a valid API key."}}""", "expired")]
    [InlineData("xAI", 400, """{"code":"invalid-argument","error":"Incorrect API key provided."}""", "expired")]
    [InlineData("ElevenLabs", 400, """{"detail":{"type":"authentication_error","code":"invalid_api_key"}}""", "expired")]
    [InlineData("LeonardoAI", 401, """{"error":"Authentication hook unauthorized this request","code":"access-denied"}""", "expired")]
    [InlineData("Buffer", 200, """{"errors":[{"message":"Access token is not valid"}]}""", "expired")]
    // Nada de esto es culpa de la cuenta
    [InlineData("Google", 429, """{"error":{"message":"You exceeded your current quota, please check your plan. Please retry in 20s."}}""", "unknown")]
    [InlineData("ElevenLabs", 401, """{"detail":{"type":"authentication_error","status":"missing_permissions"}}""", "unknown")]
    [InlineData("OpenAI", 401, """{"error":{"message":"Missing scopes: model.request"}}""", "unknown")]
    [InlineData("OpenAI", 503, "", "unknown")]
    [InlineData("OpenAI", 200, "{}", "ok")]
    public async Task ClasificaLaRespuesta(string provider, int status, string body, string expected)
    {
        var check = await new ProviderAccountChecker(new FakeHttp((HttpStatusCode)status, body)).CheckAsync(provider, "k");
        Assert.Equal(expected, check.State);
    }

    [Fact]
    public async Task SinRed_NoEsUnaAlerta_YNoFiltraLaClave()
    {
        // Una clave con un salto de linea en medio no vale como cabecera y su error la incluye.
        var check = await new ProviderAccountChecker(new FakeHttp(HttpStatusCode.OK, "{}")).CheckAsync("Anthropic", "sk-\nsecreta");
        Assert.Equal(ProviderAccountState.Unknown, check.State);
        Assert.DoesNotContain("secreta", check.Message);
    }

    [Fact]
    public async Task Xai_ConElEquipoBloqueado_Avisa()
    {
        var check = await new ProviderAccountChecker(new FakeHttp(HttpStatusCode.OK, """{"team_blocked":true}""")).CheckAsync("xAI", "k");
        Assert.Equal(ProviderAccountState.Expired, check.State);
    }

    [Theory]
    [InlineData(100, "active", "0", "ok", 900)]
    [InlineData(950, "active", "0", "low", 50)]
    [InlineData(1000, "active", "0", "depleted", 0)]
    [InlineData(1200, "active", "\"unlimited\"", "ok", 0)]
    [InlineData(100, "past_due", "0", "expired", 900)]
    [InlineData(100, "free_disabled", "0", "expired", 900)]
    public void ElevenLabs(int used, string status, string extension, string expected, long remaining)
    {
        var check = ProviderAccountChecker.ParseElevenLabs(
            $$"""{"tier":"creator","character_count":{{used}},"character_limit":1000,"max_credit_limit_extension":{{extension}},"status":"{{status}}","next_character_count_reset_unix":1800000000}""");

        Assert.Equal(expected, check.State);
        Assert.Equal(remaining, check.Remaining);
        Assert.Equal(new DateTime(2027, 1, 15, 8, 0, 0, DateTimeKind.Utc), check.RenewsAt);
    }

    [Theory]
    [InlineData("""{"user_details":[{"apiSubscriptionTokens":300,"apiPaidTokens":50,"subscriptionTokens":9}]}""", "ok", 350L)]
    [InlineData("""{"user_details":[{"apiSubscriptionTokens":0,"apiPaidTokens":null,"subscriptionTokens":9}]}""", "depleted", 0L)]
    [InlineData("""{"user_details":[{}]}""", "ok", null)]
    public void Leonardo(string json, string expected, long? remaining)
    {
        var check = ProviderAccountChecker.ParseLeonardo(json);
        Assert.Equal(expected, check.State);
        Assert.Equal(remaining, check.Remaining);
    }
}

internal sealed class FakeHttp(HttpStatusCode status, string body) : HttpMessageHandler, IHttpClientFactory
{
    public HttpStatusCode Status { get; set; } = status;
    public string Body { get; set; } = body;
    public int Calls;

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
    }
}
