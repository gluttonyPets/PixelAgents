using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Data;
using Server.Models;
using Server.Services.Agents;
using Server.Services.Ai;
using Server.Services.Telegram;
using Xunit;

namespace Server.Tests.Agentes;

/// <summary>
/// Que updates de Telegram atiende el agente y cuales deja al flujo de interacciones de
/// los pipelines (que puede compartir el mismo bot).
/// </summary>
public class AgentTelegramRouterTests
{
    private const string AllowedChat = "555";

    private sealed class OkHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") });
        }
    }

    private static (AgentTelegramRouter Router, CoreDbContext Core, OkHandler Http) Build(string name)
    {
        var core = new CoreDbContext(new DbContextOptionsBuilder<CoreDbContext>().UseInMemoryDatabase(name).Options);
        var http = new OkHandler();
        var telegram = new TelegramService(new HttpClient(http));
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var runtime = new AgentRuntime(scopes, new ExecutionCancellationService(), new ConfigurationBuilder().Build(),
            NullLogger<AgentRuntime>.Instance);
        var directory = new AgentBotDirectory(scopes, NullLogger<AgentBotDirectory>.Instance);
        var router = new AgentTelegramRouter(directory, runtime, core, telegram, NullLogger<AgentTelegramRouter>.Instance);
        return (router, core, http);
    }

    private static readonly AgentBot Bot = new("tenant", Guid.NewGuid(), "TOKEN", AllowedChat);

    private static JsonElement Message(string chatId, string text, long? replyTo = null)
    {
        var reply = replyTo is null ? "" : $", \"reply_to_message\": {{ \"message_id\": {replyTo} }}";
        return JsonDocument.Parse($$"""
            { "update_id": 1, "message": { "message_id": 9, "chat": { "id": {{chatId}} }, "text": "{{text}}"{{reply}} } }
            """).RootElement;
    }

    private static JsonElement Callback(string data) => JsonDocument.Parse($$"""
        { "update_id": 2, "callback_query": { "id": "cb", "data": "{{data}}", "message": { "message_id": 9, "chat": { "id": {{AllowedChat}} } } } }
        """).RootElement;

    [Fact]
    public async Task BotQueNoEsDeUnAgente_NoSeToca()
    {
        var (router, _, _) = Build(nameof(BotQueNoEsDeUnAgente_NoSeToca));
        Assert.False(await router.TryHandleAsync(Message(AllowedChat, "hola"), bot: null));
    }

    [Fact]
    public async Task BotonDeUnPipeline_SigueAlFlujoDeInteracciones()
    {
        var (router, _, _) = Build(nameof(BotonDeUnPipeline_SigueAlFlujoDeInteracciones));
        Assert.False(await router.TryHandleAsync(Callback("continue|abc"), Bot));
    }

    [Fact]
    public async Task RespuestaCitadaAUnaInteraccion_SigueAlFlujoDeInteracciones()
    {
        var (router, core, _) = Build(nameof(RespuestaCitadaAUnaInteraccion_SigueAlFlujoDeInteracciones));
        core.TelegramCorrelations.Add(new TelegramCorrelation
        {
            Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), ProjectModuleId = Guid.NewGuid(), TenantDbName = "tenant",
            ChatId = AllowedChat, BotMessageId = 42, CreatedAt = DateTime.UtcNow, State = "waiting",
        });
        await core.SaveChangesAsync();

        Assert.False(await router.TryHandleAsync(Message(AllowedChat, "ok", replyTo: 42), Bot));
    }

    [Fact]
    public async Task CitarUnaParteAnteriorDeLaInteraccion_SigueAlFlujoDeInteracciones()
    {
        var (router, core, _) = Build(nameof(CitarUnaParteAnteriorDeLaInteraccion_SigueAlFlujoDeInteracciones));
        var correlation = new TelegramCorrelation
        {
            Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), ProjectModuleId = Guid.NewGuid(), TenantDbName = "tenant",
            ChatId = AllowedChat, BotMessageId = 42, CreatedAt = DateTime.UtcNow, State = "waiting",
        };
        correlation.SetPreviousParts([40, 41]);
        core.TelegramCorrelations.Add(correlation);
        await core.SaveChangesAsync();

        Assert.False(await router.TryHandleAsync(Message(AllowedChat, "ok", replyTo: 40), Bot));
    }

    [Fact]
    public async Task ChatNoAutorizado_SeIgnoraSinResponder()
    {
        var (router, _, http) = Build(nameof(ChatNoAutorizado_SeIgnoraSinResponder));
        Assert.True(await router.TryHandleAsync(Message("999", "borra todo"), Bot));
        Assert.Equal(0, http.Calls);
    }

    [Fact]
    public async Task Start_Saluda()
    {
        var (router, _, http) = Build(nameof(Start_Saluda));
        Assert.True(await router.TryHandleAsync(Message(AllowedChat, "/start"), Bot));
        Assert.Equal(1, http.Calls);
    }
}
