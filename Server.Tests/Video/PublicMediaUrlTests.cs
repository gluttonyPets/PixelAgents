using Microsoft.Extensions.Configuration;
using Server.Services;
using Xunit;

namespace Server.Tests.Video;

/// <summary>
/// Buffer solo descarga de los puertos 80/443: las URLs de ficheros publicos salen
/// de PublicMediaBaseUrl (puerto 80) y no de BaseUrl (panel, puerto 8080).
/// </summary>
public class PublicMediaUrlTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    [Fact]
    public void PublicMediaBaseUrl_TienePrioridadSobreBaseUrl()
    {
        var cfg = Config(
            ("PublicMediaBaseUrl", "http://203.0.113.10/"),
            ("BaseUrl", "http://203.0.113.10:8080"));

        Assert.Equal("http://203.0.113.10", PublicMediaUrl.BaseUrl(cfg));
    }

    [Fact]
    public void SinPublicMediaBaseUrl_UsaBaseUrlYDespuesAllowedOrigin()
    {
        Assert.Equal("http://203.0.113.10:8080",
            PublicMediaUrl.BaseUrl(Config(("BaseUrl", "http://203.0.113.10:8080"), ("AllowedOrigin", "http://otro"))));
        Assert.Equal("http://otro",
            PublicMediaUrl.BaseUrl(Config(("PublicMediaBaseUrl", " "), ("AllowedOrigin", "http://otro/"))));
        Assert.Equal("", PublicMediaUrl.BaseUrl(Config()));
    }

    [Theory]
    [InlineData("http://203.0.113.10:8080", true)]
    [InlineData("https://dominio.com:8443", true)]
    [InlineData("http://203.0.113.10", false)]
    [InlineData("http://203.0.113.10:80", false)]
    [InlineData("https://dominio.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void UsesNonStandardPort_DetectaPuertosQueBufferRechaza(string? url, bool expected)
    {
        Assert.Equal(expected, PublicMediaUrl.UsesNonStandardPort(url));
    }
}
