using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;

namespace Server.Services.Usage
{
    /// <summary>Informe de la pagina Uso: suma los registros por proveedor, modelo, dia y pipeline.</summary>
    public static class UsageReportService
    {
        public const int MaxDays = 365;

        private sealed record Row(string Provider, string Model, string Kind, string Source, Guid? KeyId, Guid? ProjectId,
            DateOnly Day, UsageTotals Totals);

        /// <param name="offsetMinutes">Desfase del navegador con UTC: los dias son los del usuario.</param>
        /// <param name="provider">Filtra todo menos la lista de proveedores. Null = todos.</param>
        public static async Task<UsageReport> BuildAsync(
            UserDbContext db, int days, int offsetMinutes, string? provider, DateTime utcNow, CancellationToken ct = default)
        {
            days = Math.Clamp(days, 1, MaxDays);
            offsetMinutes = Math.Clamp(offsetMinutes, -14 * 60, 14 * 60);
            var today = utcNow.AddMinutes(offsetMinutes).Date;
            var firstDay = today.AddDays(1 - days);
            var from = DateTime.SpecifyKind(firstDay.AddMinutes(-offsetMinutes), DateTimeKind.Utc);

            var all = await LoadAsync(db, from, utcNow.AddMinutes(1), offsetMinutes, ct);
            var rows = Filter(all, provider);
            // Mismo tramo justo antes, para comparar: hoy esta a medias, asi que el anterior
            // se corta a la misma hora.
            var previous = Filter(
                await LoadAsync(db, from.AddDays(-days), utcNow.AddDays(-days), offsetMinutes, ct), provider);

            var projectIds = rows.Where(r => r.ProjectId != null).Select(r => r.ProjectId!.Value).Distinct().ToList();
            var projectNames = await db.Projects.AsNoTracking().Where(p => projectIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.Name, ct);
            var keyNames = await db.ApiKeys.AsNoTracking().ToDictionaryAsync(k => k.Id, k => k.Name, ct);
            var since = await db.AiUsageRecords.OrderBy(r => r.CreatedAt).Select(r => (DateTime?)r.CreatedAt).FirstOrDefaultAsync(ct);

            return new UsageReport(
                DateOnly.FromDateTime(firstDay), DateOnly.FromDateTime(today), since,
                Sum(rows), Sum(previous),
                all.GroupBy(r => r.Provider)
                    .Select(g => new UsageProvider(g.Key, Sum(g),
                        g.Select(r => r.Model).Distinct().Count(),
                        g.GroupBy(r => r.KeyId)
                            .Select(k => new UsageKey(k.Key, k.Key is { } id ? keyNames.GetValueOrDefault(id) : null, Sum(k)))
                            .OrderByDescending(k => k.Totals.Cost).ToList()))
                    .OrderByDescending(p => p.Totals.Cost).ThenByDescending(p => p.Totals.Calls).ToList(),
                rows.GroupBy(r => (r.Provider, r.Model, r.Kind))
                    .Select(g => new UsageModel(g.Key.Provider, g.Key.Model,
                        Ai.ModelCatalog.Find(g.Key.Model)?.DisplayName, g.Key.Kind, Sum(g)))
                    .OrderByDescending(m => m.Totals.Cost).ThenByDescending(m => m.Totals.Calls).ToList(),
                rows.GroupBy(r => r.Day)
                    .Select(g => new UsageDay(g.Key, Sum(g),
                        g.GroupBy(r => r.Provider).ToDictionary(p => p.Key, p => p.Sum(r => r.Totals.Cost))))
                    .OrderBy(d => d.Day).ToList(),
                rows.Where(r => r.Source == AiUsageSource.Pipeline)
                    .GroupBy(r => r.ProjectId)
                    .Select(g => new UsagePipeline(g.Key, g.Key is { } id ? projectNames.GetValueOrDefault(id) : null, Sum(g)))
                    .OrderByDescending(p => p.Totals.Cost).ThenByDescending(p => p.Totals.Calls).ToList(),
                rows.GroupBy(r => r.Source).Select(g => new UsageOrigin(g.Key, Sum(g)))
                    .OrderByDescending(s => s.Totals.Cost).ThenByDescending(s => s.Totals.Calls).ToList());
        }

        private static List<Row> Filter(List<Row> rows, string? provider) =>
            string.IsNullOrWhiteSpace(provider) ? rows
                : rows.Where(r => r.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)).ToList();

        private static async Task<List<Row>> LoadAsync(
            UserDbContext db, DateTime from, DateTime to, int offsetMinutes, CancellationToken ct)
        {
            var rows = await db.AiUsageRecords.AsNoTracking()
                .Where(r => r.CreatedAt >= from && r.CreatedAt < to)
                .GroupBy(r => new
                {
                    r.Provider, r.ModelName, r.Kind, r.Source, r.ApiKeyId, r.ProjectId,
                    Day = r.CreatedAt.AddMinutes(offsetMinutes).Date,
                })
                .Select(g => new
                {
                    g.Key,
                    Calls = g.Count(),
                    Failed = g.Count(r => !r.Success),
                    Input = g.Sum(r => r.InputTokens),
                    Output = g.Sum(r => r.OutputTokens),
                    Cached = g.Sum(r => r.CachedInputTokens),
                    Images = g.Sum(r => r.Images),
                    Characters = g.Sum(r => r.Characters),
                    Video = g.Sum(r => r.VideoSeconds),
                    Searches = g.Sum(r => r.WebSearches),
                    Cost = g.Sum(r => r.Cost),
                })
                .ToListAsync(ct);

            return rows.Select(r => new Row(r.Key.Provider, r.Key.ModelName, r.Key.Kind, r.Key.Source,
                r.Key.ApiKeyId, r.Key.ProjectId, DateOnly.FromDateTime(r.Key.Day),
                new UsageTotals(r.Calls, r.Failed, r.Input, r.Output, r.Cached, r.Images, r.Characters,
                    r.Video, r.Searches, r.Cost))).ToList();
        }

        private static UsageTotals Sum(IEnumerable<Row> rows) => rows.Aggregate(
            new UsageTotals(0, 0, 0, 0, 0, 0, 0, 0m, 0, 0m),
            (t, r) => new UsageTotals(
                t.Calls + r.Totals.Calls, t.Failed + r.Totals.Failed,
                t.InputTokens + r.Totals.InputTokens, t.OutputTokens + r.Totals.OutputTokens,
                t.CachedInputTokens + r.Totals.CachedInputTokens, t.Images + r.Totals.Images,
                t.Characters + r.Totals.Characters, t.VideoSeconds + r.Totals.VideoSeconds,
                t.WebSearches + r.Totals.WebSearches, t.Cost + r.Totals.Cost));
    }
}
