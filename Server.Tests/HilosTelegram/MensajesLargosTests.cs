using System.Net;
using System.Text.Json;
using Server.Services.Telegram;
using Xunit;

namespace Server.Tests.HilosTelegram;

/// <summary>Los textos que no caben en un mensaje de Telegram se envian en varios.</summary>
public class MensajesLargosTests
{
    /// <summary>Se comporta como Telegram: rechaza lo que pasa del limite y numera los mensajes.</summary>
    private sealed class TelegramFalso : HttpMessageHandler
    {
        public List<JsonElement> Enviados { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            var length = body.GetProperty("text").GetString()!.Length;
            if (length is 0 or > 4096)
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("message is too long") };
            Enviados.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"ok\":true,\"result\":{{\"message_id\":{Enviados.Count}}}}}"),
            };
        }
    }

    private static readonly TelegramConfig Config = new() { BotToken = "T", ChatId = "1" };

    [Fact]
    public async Task TextoLargoConBotones_LlegaEnteroYLosBotonesVanEnElUltimo()
    {
        var http = new TelegramFalso();
        var parrafos = Enumerable.Range(1, 30).Select(i => $"Mejora {i}: " + new string('x', 300)).ToList();
        var anteriores = new List<long>();

        var id = await new TelegramService(new HttpClient(http)).SendTextMessageWithOptionsAsync(
            Config, string.Join("\n\n", parrafos), [("Continuar", "continue")], anteriores);

        Assert.Equal(3, http.Enviados.Count);
        Assert.Equal(3, id);
        Assert.Equal([1, 2], anteriores);
        Assert.Equal([false, false, true], http.Enviados.Select(m => m.TryGetProperty("reply_markup", out _)));
        Assert.Equal(parrafos, http.Enviados.SelectMany(m => m.GetProperty("text").GetString()!.Split("\n\n")));
    }

    [Fact]
    public void TextoQueCabe_NoSeToca() =>
        Assert.Equal([new string('a', 4096)], TelegramService.SplitText(new string('a', 4096)));

    [Fact]
    public void SinSeparadores_CortaSinPartirEmojis()
    {
        var texto = "a" + string.Concat(Enumerable.Repeat("\U0001F408", 5000));
        var partes = TelegramService.SplitText(texto);

        Assert.All(partes, p => Assert.InRange(p.Length, 1, 4096));
        Assert.All(partes, p => Assert.False(char.IsHighSurrogate(p[^1])));
        Assert.Equal(texto, string.Concat(partes));
    }
}
