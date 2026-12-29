using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Data;
using Server.Models;
using Server.Services.Ai;
using Server.Services.Scheduler;
using Server.Services.Telegram;
using Xunit;

namespace Server.Tests.Programacion;

/// <summary>
/// Cola vacia y peticion de planificacion sin responder: cada corrida que se salta tiene que
/// volver a avisar, sin abrir una segunda peticion.
/// </summary>
public class PlanningReminderTests
{
    private sealed class FakeTelegram : HttpMessageHandler
    {
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$$"""{"ok":true,"result":{"message_id":{{{100 + ++Sent}}}}}"""),
            });
    }

    [Fact]
    public async Task PeticionPendiente_SeRepiteElAvisoEnLaMismaCorrelacion()
    {
        var name = Guid.NewGuid().ToString();
        var http = new FakeTelegram();
        await using var sp = new ServiceCollection()
            .AddDbContext<CoreDbContext>(o => o.UseInMemoryDatabase(name + "_core"))
            .AddSingleton(new TelegramService(new HttpClient(http)))
            .BuildServiceProvider();
        await using var db = new UserDbContext(
            new DbContextOptionsBuilder<UserDbContext>().UseInMemoryDatabase(name).Options);

        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = "Mascotas", CreatedAt = now, UpdatedAt = now,
            TelegramConnection = new MessagingConnection
            {
                Id = Guid.NewGuid(), Name = "Bot", Provider = "telegram", BotToken = "t", ChatId = "1", CreatedAt = now, UpdatedAt = now,
            },
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        var schedule = new ProjectSchedule { Id = Guid.NewGuid(), ProjectId = project.Id, CronExpression = "0 18 * * 1,3,6" };

        var scheduler = new SchedulerBackgroundService(
            sp, NullLogger<SchedulerBackgroundService>.Instance, new ExecutionCancellationService());

        for (var run = 0; run < 3; run++)
            Assert.True(await scheduler.TryRequestPlanningAsync(db, schedule, "tenant", default));

        Assert.Equal(3, http.Sent);
        var correlation = Assert.Single(await sp.GetRequiredService<CoreDbContext>().TelegramCorrelations.ToListAsync());
        Assert.False(correlation.IsResolved);
        Assert.Equal(103, correlation.BotMessageId);
        // Citar cualquiera de los avisos anteriores sigue valiendo.
        Assert.Contains(TelegramCorrelation.PartKey(101), correlation.PreviousPartIds);
        Assert.Contains(TelegramCorrelation.PartKey(102), correlation.PreviousPartIds);
    }
}
