using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Server.Services;
using Xunit;

namespace Server.Tests.Video;

/// <summary>
/// Los endpoints publicos de ficheros los descargan Buffer/TikTok para publicar
/// videos. Sin soporte de Range, Buffer rechazaba el post con
/// "Invalid post: Video could not be read from its URL". Se comprueba que la
/// respuesta anuncia y respeta los rangos, se sirve inline y funciona con HEAD.
/// </summary>
public class PublicFileResultTests : IDisposable
{
    private readonly string _path;
    private readonly byte[] _content;

    public PublicFileResultTests()
    {
        _path = Path.Combine(Path.GetTempPath(), $"public-file-{Guid.NewGuid():N}.mp4");
        _content = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(_path, _content);
    }

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    private static DefaultHttpContext NewContext(string method)
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var ctx = new DefaultHttpContext { RequestServices = services };
        ctx.Request.Method = method;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static byte[] Body(HttpContext ctx) => ((MemoryStream)ctx.Response.Body).ToArray();

    [Fact]
    public async Task Get_SinRange_DevuelveFicheroCompletoInlineYAnunciaRangos()
    {
        var ctx = NewContext("GET");

        await PublicFileResult.Create(ctx, _path, "video/mp4").ExecuteAsync(ctx);

        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Equal("video/mp4", ctx.Response.ContentType);
        Assert.Equal("inline", ctx.Response.Headers.ContentDisposition.ToString());
        Assert.Equal("bytes", ctx.Response.Headers.AcceptRanges.ToString());
        Assert.Equal(_content.Length, ctx.Response.ContentLength);
        Assert.Equal(_content, Body(ctx));
    }

    [Fact]
    public async Task Get_ConRange_Devuelve206ConElTrozoPedido()
    {
        var ctx = NewContext("GET");
        ctx.Request.Headers.Range = "bytes=100-199";

        await PublicFileResult.Create(ctx, _path, "video/mp4").ExecuteAsync(ctx);

        Assert.Equal(206, ctx.Response.StatusCode);
        Assert.Equal($"bytes 100-199/{_content.Length}", ctx.Response.Headers.ContentRange.ToString());
        Assert.Equal(100, ctx.Response.ContentLength);
        Assert.Equal(_content[100..200], Body(ctx));
    }

    [Fact]
    public async Task Head_DevuelveCabecerasSinCuerpo()
    {
        var ctx = NewContext("HEAD");

        await PublicFileResult.Create(ctx, _path, "video/mp4").ExecuteAsync(ctx);

        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.Equal(_content.Length, ctx.Response.ContentLength);
        Assert.Equal("bytes", ctx.Response.Headers.AcceptRanges.ToString());
        Assert.Empty(Body(ctx));
    }
}
