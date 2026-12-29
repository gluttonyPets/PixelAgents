using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Instagram;

namespace Server.Services.Ai.Handlers;

/// <summary>
/// Rendimiento de lo publicado en los ultimos 30 dias, leido de Buffer en el momento de
/// ejecutar (ver docs/ESTADISTICAS_BUFFER.md). Las cuentas son siempre las asignadas en los
/// ajustes del pipeline. Es una fuente de datos: no necesita entradas y emite el informe por
/// "output_text".
/// </summary>
public class SocialStatsModuleHandler : IModuleHandler
{
    public const string Type = "SocialStats";
    public const string OutputPort = "output_text";

    /// <summary>El plan gratuito de Buffer no deja consultar mas de 31 dias.</summary>
    private const int Days = 30;

    /// <summary>Un post se puede programar bastante despues de ejecutar el pipeline que lo creo.</summary>
    private const int MaxDaysScheduledAhead = 60;

    private readonly BufferMetricsService _metrics;
    private readonly ITenantDbContextFactory _factory;

    public string ModuleType => Type;

    public SocialStatsModuleHandler(BufferMetricsService metrics, ITenantDbContextFactory factory)
    {
        _metrics = metrics;
        _factory = factory;
    }

    public async Task<ModuleResult> ExecuteAsync(ModuleExecutionContext ctx)
    {
        var ct = ctx.CancellationToken;
        await using var db = _factory.Create(ctx.TenantDbName);

        var connections = await ResolveConnectionsAsync(db, ctx);
        if (connections.Count == 0)
            return ModuleResult.Failed(
                "Este pipeline no tiene ninguna red social asignada. Asignala en Ajustes del pipeline > Redes sociales.");

        var topics = await LoadTopicsAsync(db, ct);
        var reports = new List<string>();
        var errors = new List<string>();
        var unread = new List<string>();
        var postCount = 0;
        foreach (var connection in connections)
        {
            var title = $"{connection.Platform} · {connection.ChannelName ?? connection.Name}";
            BufferChannelStats stats;
            try
            {
                stats = await _metrics.GetChannelStatsAsync(connection.ApiKey, connection.ChannelId, Days, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                // Una cuenta que falla no impide usar los datos de las demas.
                var error = $"No se pudieron leer las estadisticas de {connection.Platform} con la cuenta \"{connection.Name}\": {Explain(ex.Message)}";
                await ctx.LogWarningAsync(error);
                errors.Add(error);
                unread.Add(connection.Name);
                continue;
            }

            await ctx.LogInfoAsync($"Estadisticas de {title}: {stats.Posts.Count} publicaciones en {Days} dias.");
            postCount += stats.Posts.Count;
            reports.Add(SocialStatsReport.Format(title, stats, topics));
        }

        if (reports.Count == 0)
            return ModuleResult.Failed(string.Join(" ", errors));

        return ModuleResult.Completed(new StepOutput
        {
            Type = "text",
            Title = "Estadisticas de redes sociales",
            Content = string.Join("\n\n", reports),
            Summary = $"{postCount} publicaciones de los ultimos {Days} dias"
                + (unread.Count == 0 ? "" : $" (sin datos de: {string.Join(", ", unread)})"),
        });
    }

    /// <summary>
    /// Una clave que publica puede no tener el permiso de estadisticas, que Buffer no anade a
    /// las ya creadas: se explica como arreglarlo en vez de mostrar solo su error.
    /// </summary>
    private static string Explain(string error) =>
        error.Contains("insights:read", StringComparison.OrdinalIgnoreCase)
            ? "su clave de Buffer no tiene el permiso insights:read. Crea en Buffer una clave que lo incluya y ponla en Configuracion > Redes sociales."
            : error;

    /// <summary>
    /// Cuentas asignadas al pipeline. El nodo no tiene selector propio a proposito: si lo tuviera,
    /// mandaria sobre los ajustes y cambiar alli la cuenta no tendria efecto.
    /// </summary>
    private static async Task<List<SocialConnection>> ResolveConnectionsAsync(UserDbContext db, ModuleExecutionContext ctx)
    {
        List<Guid?> ids =
        [
            ctx.Project.InstagramConnectionId, ctx.Project.TikTokConnectionId,
            ctx.Project.PinterestConnectionId, ctx.Project.ThreadsConnectionId,
        ];

        return await db.SocialConnections.AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .OrderBy(c => c.Platform)
            .ToListAsync(ctx.CancellationToken);
    }

    /// <summary>
    /// Tema de cada post publicado desde PixelAgents, por id de post de Buffer: el modulo
    /// Publicar guarda ese id en su salida. Vale para cualquier pipeline del tenant, asi un
    /// pipeline motor puede leer los resultados del que alimenta.
    /// </summary>
    private static async Task<Dictionary<string, string>> LoadTopicsAsync(UserDbContext db, CancellationToken ct)
    {
        var from = DateTime.UtcNow.AddDays(-Days - MaxDaysScheduledAhead);
        var published = await db.StepExecutions.AsNoTracking()
            .Where(s => s.Status == "Completed" && s.CreatedAt >= from && s.OutputData != null
                && s.ProjectModule.AiModule.ModuleType == "Publish")
            .Select(s => new
            {
                s.OutputData,
                s.Execution.UserInput,
                Topic = db.PlannedPrompts.Where(p => p.ExecutionId == s.ExecutionId).Select(p => p.Topic).FirstOrDefault(),
            })
            .ToListAsync(ct);

        var topics = new Dictionary<string, string>();
        foreach (var step in published)
        {
            var topic = PromptPlannerService.TopicLabel(step.Topic, step.UserInput);
            if (topic.Length > 0 && ReadBufferPostId(step.OutputData!) is { Length: > 0 } postId)
                topics[postId] = topic;
        }
        return topics;
    }

    private static string? ReadBufferPostId(string outputData)
    {
        try
        {
            var output = JsonSerializer.Deserialize<StepOutput>(outputData, AiJson.Compact);
            return output?.Metadata.TryGetValue("bufferPostId", out var id) == true ? id?.ToString() : null;
        }
        catch (JsonException) { return null; }
    }
}
