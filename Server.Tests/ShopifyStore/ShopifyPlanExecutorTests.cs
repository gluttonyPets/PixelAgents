using System.Text.Json;
using Server.Models;
using Server.Services.Shopify;
using Server.Services.ShopifyStore;
using Xunit;

namespace Server.Tests.ShopifyStore;

/// <summary>
/// Ejecucion de un plan con una tienda y un blog falsos: orden de los pasos,
/// modo prueba, parar o seguir ante un error, acciones del blog e informe.
/// </summary>
public class ShopifyPlanExecutorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] AllIds = ShopifyActions.All.Select(a => a.Id).ToArray();

    private sealed class FakeStore(Func<string, string> respond) : IShopifyAdminApi
    {
        public List<string> Queries { get; } = [];

        public Task<JsonElement> ExecuteAsync(string query, object? variables, CancellationToken ct)
        {
            Queries.Add(query);
            var json = query.Contains("shop { name currencyCode")
                ? """{"shop":{"name":"Mi Tienda","currencyCode":"EUR"}}"""
                : respond(query);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(doc.RootElement.Clone());
        }

        public bool Mutated => Queries.Any(q => q.TrimStart().StartsWith("mutation"));
    }

    private sealed class FakeBlog(params ShopifyBlogDto[] blogs) : IShopifyBlogApi
    {
        public List<ShopifyNewArticle> Created { get; } = [];
        public List<ShopifyArticleChanges> Updated { get; } = [];

        public Task<List<ShopifyBlogDto>> ListBlogsAsync(CancellationToken ct) => Task.FromResult(blogs.ToList());

        public Task<ShopifyArticleResult> CreateArticleAsync(ShopifyNewArticle article, CancellationToken ct)
        {
            Created.Add(article);
            return Task.FromResult(new ShopifyArticleResult(true, "gid://shopify/Article/1", "hola", null,
                AdminUrl: "https://admin.shopify.com/store/mitienda/articles/1", PublicUrl: "https://mitienda.com/blogs/noticias/hola"));
        }

        public Task<ShopifyArticleSnapshot> FindArticleAsync(ShopifyArticleTarget target, string? blogId, CancellationToken ct) =>
            Task.FromResult(new ShopifyArticleSnapshot("gid://shopify/Article/1", target.Handle ?? "x", "Titulo viejo", "<p>x</p>",
                null, [], true, blogId, target.BlogHandle, null, null));

        public Task<ShopifyArticleResult> UpdateArticleAsync(ShopifyArticleSnapshot current, ShopifyArticleChanges changes, CancellationToken ct)
        {
            Updated.Add(changes);
            return Task.FromResult(new ShopifyArticleResult(true, current.Id, current.Handle, null));
        }
    }

    private static readonly ShopifyBlogDto Noticias = new("gid://shopify/Blog/1", "Noticias", "noticias");
    private static readonly ShopifyBlogDto Guias = new("gid://shopify/Blog/2", "Guias", "guias");

    private const string Collections =
        """{"collections":{"nodes":[{"id":"gid://shopify/Collection/1","title":"Verano","handle":"verano","updatedAt":"2026-12-01T00:00:00Z","sortOrder":"MANUAL","productsCount":{"count":4}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}""";

    private static List<ShopifyPlanStep> Plan(string json, bool apply)
    {
        var (steps, errors) = ShopifyPlan.Parse(json, AllIds, apply, Now);
        Assert.Empty(errors);
        return steps!;
    }

    private static Task<ShopifyPlanReport> Run(string json, FakeStore store, FakeBlog blog, bool apply = false, bool stop = true) =>
        new ShopifyPlanExecutor(store, blog, "mitienda.myshopify.com", apply, stop).RunAsync(Plan(json, apply), CancellationToken.None);

    [Fact]
    public async Task EjecutaEnOrdenYEnModoPruebaNoCambiaNada()
    {
        var store = new FakeStore(q => q.Contains("collections(") ? Collections : throw new InvalidOperationException(q));
        var blog = new FakeBlog(Noticias);

        var report = await Run("""
            {"acciones": [
              {"accion": "colecciones.listar"},
              {"accion": "producto.crear", "parametros": {"titulo": "Taza", "precio": 12}},
              {"accion": "articulo.crear", "parametros": {"titulo": "Hola", "cuerpo": "Texto"}}
            ]}
            """, store, blog);

        Assert.Equal([ShopifyStepStatus.Done, ShopifyStepStatus.DryRun, ShopifyStepStatus.DryRun], report.Steps.Select(s => s.Status));
        Assert.False(store.Mutated);
        Assert.Empty(blog.Created);
        Assert.Equal("Shopify Mi Tienda · 3 accion(es) (modo prueba)", report.Title);
        Assert.Equal("Hechas: 1 · En prueba: 2 · Con error: 0 · Sin ejecutar: 0", report.Summary);
        Assert.Contains("blog noticias", report.Steps[2].Table!.Rows[0]["Cambios"]);

        var text = report.Format("table");
        Assert.Contains("## Paso 1 · colecciones.listar · hecho", text);
        Assert.Contains("| Verano | verano | 4 |", text);
        Assert.Contains("## Paso 3 · articulo.crear · prueba", text);
    }

    [Fact]
    public async Task UnErrorParaLosPasosSiguientes()
    {
        var store = new FakeStore(q => q.Contains("productByIdentifier")
            ? """{"productByIdentifier":null}"""
            : Collections);
        var report = await Run("""
            {"acciones": [
              {"accion": "producto.actualizar", "parametros": {"handle": "no-existe", "precio": 5}},
              {"accion": "colecciones.listar"}
            ]}
            """, store, new FakeBlog(Noticias));

        Assert.Equal([ShopifyStepStatus.Error, ShopifyStepStatus.Skipped], report.Steps.Select(s => s.Status));
        Assert.Contains("no-existe", report.FirstError!.Error);
        Assert.DoesNotContain(store.Queries, q => q.Contains("collections("));
    }

    [Fact]
    public async Task ConSeguir_LosDemasPasosSeEjecutan()
    {
        var store = new FakeStore(_ => Collections);
        var report = await Run("""
            {"acciones": [
              {"accion": "articulo.crear", "parametros": {"titulo": "Hola", "cuerpo": "Texto"}},
              {"accion": "colecciones.listar"}
            ]}
            """, store, new FakeBlog(Noticias, Guias), stop: false);

        Assert.Equal([ShopifyStepStatus.Error, ShopifyStepStatus.Done], report.Steps.Select(s => s.Status));
        Assert.Contains("Indica 'blog': la tienda tiene 2 blogs (noticias, guias)", report.Steps[0].Error);
    }

    [Fact]
    public async Task CrearArticulo_Aplicando_ResuelveElBlogYPasaElCuerpoAHtml()
    {
        var blog = new FakeBlog(Noticias, Guias);
        var report = await Run("""
            {"acciones": [{"accion": "articulo.crear", "parametros": {
              "blog": "Guias", "titulo": "Como elegir", "cuerpo": "Primero.\n\nSegundo.", "slug": "Cómo Elegir!",
              "etiquetas": ["guias", "tazas"], "publicado": true, "seo_descripcion": "Meta"}}]}
            """, new FakeStore(_ => "{}"), blog, apply: true);

        var a = Assert.Single(blog.Created);
        Assert.Equal("gid://shopify/Blog/2", a.BlogId);
        Assert.Equal("<p>Primero.</p><p>Segundo.</p>", a.BodyHtml);
        Assert.Equal("como-elegir", a.Handle);
        Assert.Equal(["guias", "tazas"], a.Tags);
        Assert.True(a.IsPublished);
        Assert.Equal("Meta", a.MetaDescription);

        var row = Assert.Single(report.Steps[0].Table!.Rows);
        Assert.Equal("creado", row["Resultado"]);
        Assert.Equal("https://mitienda.com/blogs/noticias/hola", row["URL"]);
        Assert.Equal(ShopifyStepStatus.Done, report.Steps[0].Status);
    }

    [Fact]
    public async Task ModificarArticulo_UsaElBlogDeLaUrlYSoloLosCamposDados()
    {
        var blog = new FakeBlog(Noticias);
        await Run("""
            {"acciones": [{"accion": "articulo.modificar", "parametros": {
              "url": "https://mitienda.com/blogs/noticias/hola", "seo_titulo": "Nuevo SEO"}}]}
            """, new FakeStore(_ => "{}"), blog, apply: true);

        var changes = Assert.Single(blog.Updated);
        Assert.Equal("Nuevo SEO", changes.SeoTitle);
        Assert.Null(changes.Title);
        Assert.Null(changes.BodyHtml);
        Assert.Equal(["titulo SEO"], changes.ChangedFields());
    }

    [Fact]
    public async Task InformeJson_TieneUnElementoPorPaso()
    {
        var report = await Run("""
            {"acciones": [{"accion": "colecciones.listar"}, {"accion": "blogs.listar"}]}
            """, new FakeStore(_ => Collections), new FakeBlog(Noticias));

        using var doc = JsonDocument.Parse(report.Format("json"));
        var steps = doc.RootElement.GetProperty("pasos");
        Assert.Equal(2, steps.GetArrayLength());
        Assert.Equal("blogs.listar", steps[1].GetProperty("accion").GetString());
        Assert.Equal("noticias", steps[1].GetProperty("resultado").GetProperty("rows")[0].GetProperty("Handle").GetString());
    }
}
