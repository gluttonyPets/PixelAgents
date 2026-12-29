using System.Globalization;
using System.Text;
using Server.Services.Instagram;

namespace Server.Services.Ai;

/// <summary>
/// Informe en markdown de lo publicado en un canal, pensado para que lo lea un modulo de
/// Texto: totales y una fila por post, del mas visto al menos visto. Sin red ni base de datos.
/// </summary>
public static class SocialStatsReport
{
    private const int MaxTextLength = 160;

    /// <summary>Metricas de Buffer con columna propia, en el orden en que se muestran.</summary>
    private static readonly (string Type, string Label)[] Columns =
    [
        ("views", "Visualizaciones"),
        ("impressions", "Impresiones"),
        ("reach", "Alcance"),
        ("averageTimeWatched", "Tiempo medio visto (s)"),
        ("totalTimeWatched", "Tiempo total visto (min)"),
        ("engagementRate", "Interaccion %"),
        ("reactions", "Me gusta"),
        ("comments", "Comentarios"),
        ("shares", "Compartidos"),
        ("reposts", "Reposts"),
        ("saves", "Guardados"),
        ("clicks", "Clics"),
        ("follows", "Seguidores nuevos"),
    ];

    /// <param name="topics">Tema con que se produjo cada post, por id de post de Buffer.</param>
    public static string Format(string title, BufferChannelStats stats, IReadOnlyDictionary<string, string> topics)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## {title}");
        sb.AppendLine($"Publicado del {stats.From:yyyy-MM-dd} al {stats.To:yyyy-MM-dd}.");

        if (stats.Posts.Count == 0)
            return sb.AppendLine("No hay publicaciones en este periodo.").ToString().TrimEnd();

        // El tiempo medio no va en los totales: Buffer no documenta como lo agrega.
        var totals = Columns
            .Where(c => c.Type != "averageTimeWatched" && stats.Totals.Any(m => m.Type == c.Type))
            .Select(c => $"{c.Label}: {Number(Value(stats.Totals, c.Type))}");
        sb.AppendLine($"Publicaciones: {stats.Posts.Count}{(stats.Truncated ? " (las mas recientes; hay mas)" : "")}. {string.Join(" · ", totals)}");
        sb.AppendLine();

        var columns = Columns.Where(c => stats.Posts.Any(p => p.Metrics.Any(m => m.Type == c.Type))).ToList();
        var hasRetention = stats.Posts.Any(p => WatchedPercent(p) is not null);

        var header = new List<string> { "Fecha", "Tema", "Texto" };
        header.AddRange(columns.Select(c => c.Label));
        if (hasRetention) header.AddRange(["Duracion (s)", "% medio visto"]);
        Row(header);
        Row(header.Select(_ => "---"));

        foreach (var post in stats.Posts.OrderByDescending(Popularity))
        {
            var cells = new List<string>
            {
                post.SentAt?.ToString("yyyy-MM-dd") ?? "-",
                topics.TryGetValue(post.Id, out var topic) ? Clean(topic) : "-",
                Clean(post.Text),
            };
            cells.AddRange(columns.Select(c => Cell(post, c.Type)));
            if (hasRetention)
                cells.AddRange([Number(post.VideoSeconds), WatchedPercent(post) is { } pct ? Number(pct) + "%" : "-"]);
            Row(cells);
        }

        sb.AppendLine();
        sb.Append("Un 0 puede ser un dato que la red no envia, y lo publicado en las ultimas 24 h puede no tener datos todavia.");
        if (hasRetention)
            sb.Append(" El % medio visto es el tiempo medio entre la duracion: pasa de 100 si el video se ve en bucle.");
        return sb.ToString();

        void Row(IEnumerable<string> values) => sb.AppendLine($"| {string.Join(" | ", values)} |");
    }

    /// <summary>Tiempo medio visto entre duracion, o null si falta alguno de los dos.</summary>
    public static double? WatchedPercent(BufferPostStats post) =>
        Value(post.Metrics, "averageTimeWatched") is > 0 and var watched && post.VideoSeconds is > 0 and var length
            ? watched / length * 100
            : null;

    /// <summary>No todas las redes dan visualizaciones: se ordena por lo mas parecido que haya.</summary>
    private static double Popularity(BufferPostStats post) =>
        Value(post.Metrics, "views") ?? Value(post.Metrics, "impressions") ?? Value(post.Metrics, "reach") ?? 0;

    private static string Cell(BufferPostStats post, string type)
    {
        var value = Value(post.Metrics, type);
        // Nadie ve un video 0 segundos: ahi el cero siempre es "sin dato".
        return value is 0 && type.EndsWith("TimeWatched", StringComparison.Ordinal) ? "-" : Number(value);
    }

    private static double? Value(List<BufferMetric> metrics, string type) =>
        metrics.FirstOrDefault(m => m.Type == type)?.Value;

    private static string Number(double? value) =>
        value?.ToString("0.#", CultureInfo.InvariantCulture) ?? "-";

    /// <summary>Texto en una sola linea y sin romper la tabla.</summary>
    private static string Clean(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("|", "/");
        return line.Length == 0 ? "-" : line.Length <= MaxTextLength ? line : line[..MaxTextLength].TrimEnd() + "...";
    }
}
