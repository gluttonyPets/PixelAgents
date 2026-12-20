using System.Text.Json;
using Server.Services.Ai;
using Xunit;

namespace Server.Tests.Video;

/// <summary>
/// Cuerpo de POST /v2/generations para video y lectura del coste real.
///
/// La v2 valida cada modelo contra su propio esquema: un campo que el modelo no
/// tiene (la duracion en Motion, el audio en Hailuo 2.3) es un 400. Por eso el
/// cuerpo se construye con lo que dice <see cref="VideoModelOptions"/> y estos
/// tests miran tanto lo que va como lo que NO va.
/// </summary>
public class PeticionVideoLeonardoTests
{
    private static JsonElement Body(string modelId, string apiModel, Dictionary<string, object>? config = null)
    {
        var spec = VideoModelOptions.Find(modelId)!;
        var options = VideoModelOptions.Resolve(spec, config ?? new Dictionary<string, object>(), (1280, 720));
        var body = LeonardoProvider.BuildVideoRequest(apiModel, spec, options, "zoom lento", "img-123");
        return JsonDocument.Parse(JsonSerializer.Serialize(body)).RootElement;
    }

    [Fact]
    public void LaPeticionLlevaModeloPrivadoYFotogramaInicialSubido()
    {
        var body = Body("leonardo-kling-3", "kling-3.0");

        Assert.Equal("kling-3.0", body.GetProperty("model").GetString());
        Assert.False(body.GetProperty("public").GetBoolean());

        var p = body.GetProperty("parameters");
        Assert.Equal("zoom lento", p.GetProperty("prompt").GetString());
        Assert.Equal(1, p.GetProperty("quantity").GetInt32());

        var frame = p.GetProperty("guidances").GetProperty("start_frame")[0].GetProperty("image");
        Assert.Equal("img-123", frame.GetProperty("id").GetString());
        Assert.Equal("UPLOADED", frame.GetProperty("type").GetString());
    }

    [Fact]
    public void Motion_NoLlevaDuracionNiAudio_PeroSiInterpolacionYMejoraDePrompt()
    {
        var p = Body("leonardo-motion-2", "motion_2.0", new() { ["resolution"] = "RESOLUTION_720" })
            .GetProperty("parameters");

        Assert.False(p.TryGetProperty("duration", out _));
        Assert.False(p.TryGetProperty("motion_has_audio", out _));
        Assert.True(p.GetProperty("frame_interpolation").GetBoolean());
        Assert.Equal("OFF", p.GetProperty("prompt_enhance").GetString());
        Assert.Equal(1280, p.GetProperty("width").GetInt32());
        Assert.Equal(720, p.GetProperty("height").GetInt32());
    }

    [Fact]
    public void Veo_LlevaDuracionYAudioApagado_SinLosCamposDeMotion()
    {
        var p = Body("leonardo-veo-3.1", "veo-3.1-generate-001", new() { ["duration"] = 6L })
            .GetProperty("parameters");

        Assert.Equal(6, p.GetProperty("duration").GetInt32());
        Assert.False(p.GetProperty("motion_has_audio").GetBoolean());
        Assert.False(p.TryGetProperty("frame_interpolation", out _));
        Assert.False(p.TryGetProperty("prompt_enhance", out _));
        Assert.False(p.TryGetProperty("quality", out _));
    }

    [Fact]
    public void Hailuo03_LlevaSiempreAudioYCalidad()
    {
        var p = Body("leonardo-hailuo-03", "hailuo-03", new() { ["audio"] = false })
            .GetProperty("parameters");

        Assert.True(p.GetProperty("motion_has_audio").GetBoolean());
        Assert.Equal("TURBO", p.GetProperty("quality").GetString());
    }

    [Fact]
    public void GeminiOmniFlash_MandaLaImagenComoReferencia_PorqueNoTieneFotogramaInicial()
    {
        var guidances = Body("leonardo-gemini-omni-flash", "gemini-omni-flash")
            .GetProperty("parameters").GetProperty("guidances");

        Assert.False(guidances.TryGetProperty("start_frame", out _));
        var reference = guidances.GetProperty("image_reference")[0].GetProperty("image");
        Assert.Equal("img-123", reference.GetProperty("id").GetString());
        Assert.Equal("UPLOADED", reference.GetProperty("type").GetString());
    }

    [Fact]
    public void Wan26_LlevaPromptNegativoYSemilla_PeroNoAudio()
    {
        var p = Body("leonardo-wan-2.6", "wan-2.6", new()
        {
            ["negativePrompt"] = "texto",
            ["seed"] = 7L,
            ["audio"] = true,
        }).GetProperty("parameters");

        Assert.Equal("texto", p.GetProperty("negative_prompt").GetString());
        Assert.Equal(7, p.GetProperty("seed").GetInt64());
        Assert.False(p.TryGetProperty("motion_has_audio", out _));
    }

    [Fact]
    public void Hailuo23Fast_NoLlevaAudio()
    {
        var p = Body("leonardo-hailuo-2.3-fast", "hailuo-2_3-fast", new() { ["audio"] = true })
            .GetProperty("parameters");

        Assert.False(p.TryGetProperty("motion_has_audio", out _));
    }

    // ── Coste real ──

    private static decimal? Cost(string json) =>
        LeonardoProvider.ReadSubmitCost(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Flux31Video_LlevaCalidadYSuTamanoDe720p_QueNoEs1280x720()
    {
        // Su 720p es 1280x704: 720 no esta entre los altos que admite.
        var p = Body("leonardo-flux-3.1-video", "bfl/flux-3.1-video", new() { ["duration"] = 12L })
            .GetProperty("parameters");

        Assert.Equal(1280, p.GetProperty("width").GetInt32());
        Assert.Equal(704, p.GetProperty("height").GetInt32());
        Assert.Equal(12, p.GetProperty("duration").GetInt32());
        Assert.Equal("STANDARD", p.GetProperty("quality").GetString());
        Assert.False(p.GetProperty("motion_has_audio").GetBoolean());
        Assert.False(p.TryGetProperty("seed", out _));
        Assert.False(p.TryGetProperty("negative_prompt", out _));
    }

    [Fact]
    public void Kling4_AdmiteHasta30sY21x9()
    {
        var p = Body("leonardo-kling-4", "kling-4.0",
                new() { ["duration"] = 30L, ["resolution"] = "1080p", ["aspectRatio"] = "21:9", ["audio"] = true })
            .GetProperty("parameters");

        Assert.Equal(30, p.GetProperty("duration").GetInt32());
        Assert.Equal(2520, p.GetProperty("width").GetInt32());
        Assert.Equal(1080, p.GetProperty("height").GetInt32());
        Assert.True(p.GetProperty("motion_has_audio").GetBoolean());
        Assert.False(p.TryGetProperty("quality", out _));
    }

    [Fact]
    public void HappyWan_LlevaCalidadYDuracionesLargas()
    {
        var p = Body("leonardo-happy-wan", "alibaba/happy-wan",
                new() { ["duration"] = 45L, ["resolution"] = "1080p", ["videoQuality"] = "ACCELERATED" })
            .GetProperty("parameters");

        Assert.Equal(45, p.GetProperty("duration").GetInt32());
        Assert.Equal(1920, p.GetProperty("width").GetInt32());
        Assert.Equal(1080, p.GetProperty("height").GetInt32());
        Assert.Equal("ACCELERATED", p.GetProperty("quality").GetString());
    }

    [Fact]
    public void Seedance25Flash_NoPasaDe720p()
    {
        var p = Body("leonardo-seedance-2.5-flash", "bytedance/seedance-2.5-flash", new() { ["resolution"] = "1080p" })
            .GetProperty("parameters");

        Assert.Equal(1280, p.GetProperty("width").GetInt32());
        Assert.Equal(720, p.GetProperty("height").GetInt32());
        Assert.Equal(8, p.GetProperty("duration").GetInt32());
    }

    [Fact]
    public void LosCreditosDeLaV2SeConviertenADolares()
    {
        Assert.Equal(25 * PricingCatalog.LeonardoCreditUsd,
            Cost("""{"generationId":"g1","apiCreditCost":25}"""));
    }

    [Fact]
    public void ElCosteEnDolaresDelPagoPorUsoSeApuntaTalCual()
    {
        Assert.Equal(0.0147m, Cost("""
            {"motionVideoGenerationJob":{"generationId":"g1","apiCreditCost":null,
             "cost":{"amount":"0.0147","unit":"DOLLARS"}}}
            """));
    }

    [Fact]
    public void ElCosteEnCreditosConUnidadTambienSeConvierte()
    {
        Assert.Equal(40 * PricingCatalog.LeonardoCreditUsd,
            Cost("""{"generationId":"g1","cost":{"amount":"40","unit":"CREDITS"}}"""));
    }

    [Fact]
    public void SinCosteEnLaRespuesta_NoSeInventaUno()
    {
        // El provider cae entonces en la tarifa estimada del catalogo.
        Assert.Null(Cost("""{"generationId":"g1","apiCreditCost":null}"""));
    }
}
