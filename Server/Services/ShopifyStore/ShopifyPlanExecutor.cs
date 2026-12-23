using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Server.Models;
using Server.Services.Ai.Handlers;
using Server.Services.Shopify;

namespace Server.Services.ShopifyStore;

/// <summary>Como acabo un paso del plan.</summary>
public static class ShopifyStepStatus
{
    public const string Done = "hecho";
    public const string DryRun = "prueba";
    public const string Error = "error";
    public const string Skipped = "sin ejecutar";
}

/// <summary>Resultado de un paso: su tabla (o JSON), avisos y error.</summary>
public sealed class ShopifyStepReport
{
    public required ShopifyPlanStep Step { get; init; }
    public string Status { get; set; } = ShopifyStepStatus.Skipped;
    public string Title { get; set; } = "";
    public ResultTable? Table { get; set; }
    public string? RawContent { get; set; }
    public string? Error { get; set; }
    public List<string> Warnings { get; } = [];
}

/// <summary>Resultado de todo el plan.</summary>
public sealed class ShopifyPlanReport
{
    public required string ShopName { get; init; }
    public required bool ApplyChanges { get; init; }
    public List<ShopifyStepReport> Steps { get; } = [];

    public int Count(string status) => Steps.Count(s => s.Status == status);
    public ShopifyStepReport? FirstError => Steps.FirstOrDefault(s => s.Status == ShopifyStepStatus.Error);

    public string Title =>
        $"Shopify {ShopName} · {Steps.Count} accion(es){(ApplyChanges ? "" : " (modo prueba)")}";

    public string Summary =>
        $"Hechas: {Count(ShopifyStepStatus.Done)} · En prueba: {Count(ShopifyStepStatus.DryRun)} · " +
        $"Con error: {Count(ShopifyStepStatus.Error)} · Sin ejecutar: {Count(ShopifyStepStatus.Skipped)}";

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>"table": un apartado por paso con su tabla; "json": un objeto con todos los pasos.</summary>
    public string Format(string format)
    {
        if (format == "json")
        {
            var payload = new Dictionary<string, object?>
            {
                ["title"] = Title,
                ["summary"] = Summary,
                ["pasos"] = Steps.Select(s => new Dictionary<string, object?>
                {
                    ["paso"] = s.Step.Number,
                    ["accion"] = s.Step.Action.Id,
                    ["estado"] = s.Status,
                    ["error"] = s.Error,
                    ["avisos"] = s.Warnings,
                    ["resultado"] = s.RawContent is { } raw ? JsonDocument.Parse(raw).RootElement.Clone()
                        : s.Table?.ToPayload(s.Title),
                }).ToList(),
            };
            return JsonSerializer.Serialize(payload, Indented);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# {Title}").AppendLine(Summary);
        foreach (var s in Steps)
        {
            sb.AppendLine().AppendLine($"## Paso {s.Step.Number} · {s.Step.Action.Id} · {s.Status}");
            if (s.Error is not null) sb.AppendLine($"Error: {s.Error}");
            foreach (var w in s.Warnings) sb.AppendLine($"Aviso: {w}");
            if (s.RawContent is not null) sb.AppendLine("```json").AppendLine(s.RawContent).AppendLine("```");
            else if (s.Table is not null) sb.AppendLine(s.Table.Format("table", s.Title));
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Ejecuta en orden los pasos ya validados de un plan. Las acciones de tienda van
/// por <see cref="ShopifyStoreRunner"/>; las del blog, por <see cref="IShopifyBlogApi"/>.
/// Si un paso falla y <c>stopOnError</c>, los siguientes quedan sin ejecutar.
/// </summary>
public sealed class ShopifyPlanExecutor(
    IShopifyAdminApi store, IShopifyBlogApi blog, string shopDomain, bool applyChanges, bool stopOnError,
    Func<string, Task>? log = null)
{
    private readonly Func<string, Task> _log = log ?? (_ => Task.CompletedTask);
    private List<ShopifyBlogDto>? _blogs;

    public async Task<ShopifyPlanReport> RunAsync(IReadOnlyList<ShopifyPlanStep> steps, CancellationToken ct)
    {
        var shop = await ShopifyStoreRunner.GetShopAsync(store, ct);
        var report = new ShopifyPlanReport { ShopName = shop.Name == "" ? shopDomain : shop.Name, ApplyChanges = applyChanges };

        var stopped = false;
        foreach (var step in steps)
        {
            var r = new ShopifyStepReport { Step = step, Title = step.Action.Label };
            report.Steps.Add(r);
            if (stopped) continue;

            await _log($"Shopify: {step.Describe()} · {step.Action.Label}");
            try
            {
                if (step.StoreOptions is { } options) await RunStoreAsync(r, options, shop, ct);
                else await RunBlogAsync(r, ct);
            }
            catch (Exception ex) when (ex is ShopifyStoreException or HttpRequestException or TimeoutException)
            {
                r.Status = ShopifyStepStatus.Error;
                r.Error = ex.Message;
            }

            if (r.Status == ShopifyStepStatus.Error)
            {
                await _log($"Shopify: {step.Describe()} fallo: {r.Error}");
                if (stopOnError) stopped = true;
            }
        }
        return report;
    }

    private async Task RunStoreAsync(ShopifyStepReport r, ShopifyStoreOptions options, ShopifyShopInfo shop, CancellationToken ct)
    {
        var result = await new ShopifyStoreRunner(store, options, shopDomain, _log, shop).RunAsync(ct);
        r.Title = result.Title;
        r.Table = result.Table;
        r.RawContent = result.RawContent;
        r.Warnings.AddRange(result.Warnings);

        var failedRows = result.Table.Rows.Where(row => row.GetValueOrDefault("Resultado") is "ERROR" or "no encontrado").ToList();
        if (failedRows.Count > 0)
        {
            r.Status = ShopifyStepStatus.Error;
            r.Error = string.Join("; ", failedRows.Select(row =>
                $"{row.GetValueOrDefault("Producto") ?? row.GetValueOrDefault("Codigo")}: {row.GetValueOrDefault("Detalle")}"));
        }
        else r.Status = options.Operation.IsWrite && !applyChanges ? ShopifyStepStatus.DryRun : ShopifyStepStatus.Done;
    }

    // ─── Blog ───

    private async Task RunBlogAsync(ShopifyStepReport r, CancellationToken ct)
    {
        switch (r.Step.Action.Id)
        {
            case ShopifyActions.BlogsList:
                var blogs = await BlogsAsync(ct);
                r.Table = new ResultTable("Blog", "Handle", "Id");
                foreach (var b in blogs) r.Table.Add(("Blog", b.Title), ("Handle", b.Handle), ("Id", b.Id));
                r.Table.Summary.Add($"Blogs: {blogs.Count}");
                r.Status = ShopifyStepStatus.Done;
                break;
            case ShopifyActions.ArticleCreate:
                await CreateArticleAsync(r, ct);
                break;
            case ShopifyActions.ArticleUpdate:
                await UpdateArticleAsync(r, ct);
                break;
            default:
                throw new ShopifyStoreException($"Accion no soportada: {r.Step.Action.Id}");
        }
    }

    private async Task<List<ShopifyBlogDto>> BlogsAsync(CancellationToken ct) => _blogs ??= await blog.ListBlogsAsync(ct);

    /// <summary>Blog por handle, titulo o id; sin indicarlo, el unico que haya.</summary>
    private async Task<ShopifyBlogDto> ResolveBlogAsync(string? wanted, CancellationToken ct)
    {
        var blogs = await BlogsAsync(ct);
        if (wanted is null)
        {
            if (blogs.Count == 1) return blogs[0];
            throw new ShopifyStoreException(blogs.Count == 0
                ? "La tienda no tiene ningun blog."
                : $"Indica 'blog': la tienda tiene {blogs.Count} blogs ({string.Join(", ", blogs.Select(b => b.Handle ?? b.Title))}).");
        }
        return blogs.FirstOrDefault(b =>
                   string.Equals(b.Handle, wanted, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(b.Title, wanted, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(b.Id, wanted, StringComparison.OrdinalIgnoreCase))
               ?? throw new ShopifyStoreException(
                   $"No hay ningun blog '{wanted}'. Blogs de la tienda: {string.Join(", ", blogs.Select(b => b.Handle ?? b.Title))}.");
    }

    private static ResultTable ArticleTable() => new("Articulo", "Resultado", "Cambios", "Detalle", "Admin", "URL");

    private async Task CreateArticleAsync(ShopifyStepReport r, CancellationToken ct)
    {
        var s = r.Step;
        var target = await ResolveBlogAsync(s.Text("blog"), ct);
        var title = s.Text("titulo")!;
        var published = s.Flag("publicado");
        var slug = s.Text("slug") is { } raw ? ShopifyHandle.Slugify(raw) : null;
        var changes = new List<string> { $"blog {target.Handle ?? target.Title}", published ? "publicado" : "borrador" };
        if (slug is not null) changes.Add($"slug {slug}");
        if (s.Text("etiquetas") is not null) changes.Add($"etiquetas {s.Text("etiquetas")}");
        if (s.Text("imagen_url") is not null) changes.Add("imagen destacada");

        r.Table = ArticleTable();
        r.Title = applyChanges ? "Crear articulo de blog" : "Crear articulo de blog (modo prueba)";
        if (!applyChanges)
        {
            r.Table.Add(("Articulo", title), ("Resultado", "prueba"), ("Cambios", string.Join(" · ", changes)),
                ("Detalle", "No se ha creado: activa 'Aplicar cambios'."));
            r.Status = ShopifyStepStatus.DryRun;
            return;
        }

        var result = await blog.CreateArticleAsync(new ShopifyNewArticle(
            target.Id, title, ShopifyBlogModuleHandler.ToHtml(s.Text("cuerpo")!), s.Text("autor"), published,
            s.List("etiquetas"), s.Text("extracto"), slug, s.Text("seo_titulo"), s.Text("seo_descripcion"), s.Text("imagen_url")), ct);
        AddArticleResult(r, title, changes, result, "creado");
    }

    private async Task UpdateArticleAsync(ShopifyStepReport r, CancellationToken ct)
    {
        var s = r.Step;
        var target = ShopifyArticleTarget.Parse(s.Text("url"))!;
        string? blogId = null;
        if ((s.Text("blog") ?? target.BlogHandle) is { } blogName)
            blogId = (await ResolveBlogAsync(blogName, ct)).Id;

        var current = await blog.FindArticleAsync(target, blogId, ct);
        var body = s.Text("cuerpo");
        var update = new ShopifyArticleChanges
        {
            Title = s.Text("titulo"),
            BodyHtml = body is null ? null : ShopifyBlogModuleHandler.ToHtml(body),
            Summary = s.Text("extracto"),
            AuthorName = s.Text("autor"),
            Tags = s.List("etiquetas"),
            SeoTitle = s.Text("seo_titulo"),
            MetaDescription = s.Text("seo_descripcion"),
            ImageUrl = s.Text("imagen_url"),
            ImageAltText = s.Text("imagen_url") is null ? null : s.Text("titulo") ?? current.Title,
        };
        var changes = update.ChangedFields();

        r.Table = ArticleTable();
        r.Title = applyChanges ? "Modificar articulo de blog" : "Modificar articulo de blog (modo prueba)";
        if (!applyChanges)
        {
            r.Table.Add(("Articulo", current.Title), ("Resultado", "prueba"), ("Cambios", string.Join(", ", changes)),
                ("Detalle", "No se ha cambiado: activa 'Aplicar cambios'."));
            r.Status = ShopifyStepStatus.DryRun;
            return;
        }

        var result = await blog.UpdateArticleAsync(current, update, ct);
        AddArticleResult(r, update.Title ?? current.Title, changes, result, "modificado");
    }

    private void AddArticleResult(ShopifyStepReport r, string title, List<string> changes, ShopifyArticleResult result, string ok)
    {
        r.Table!.Add(("Articulo", title), ("Resultado", result.Success ? ok : "ERROR"), ("Cambios", string.Join(" · ", changes)),
            ("Detalle", result.Success ? result.Warning ?? "" : result.Error ?? "Shopify no confirmo el cambio."),
            ("Admin", result.AdminUrl ?? ""), ("URL", result.PublicUrl ?? ""));
        if (result.Warning is { Length: > 0 } w) r.Warnings.Add(w);
        r.Status = result.Success ? ShopifyStepStatus.Done : ShopifyStepStatus.Error;
        if (!result.Success) r.Error = result.Error ?? "Shopify no confirmo el cambio.";
    }
}
