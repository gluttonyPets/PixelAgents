using Server.Models;
using Server.Services.Shopify;

namespace Server.Services.ShopifyStore;

/// <summary>Articulo a crear (accion articulo.crear).</summary>
public sealed record ShopifyNewArticle(
    string BlogId, string Title, string BodyHtml, string? Author, bool IsPublished, IReadOnlyList<string>? Tags,
    string? Summary, string? Handle, string? SeoTitle, string? MetaDescription, string? ImageUrl);

/// <summary>
/// Lo que las acciones del blog necesitan de Shopify. Lo implementa
/// <see cref="ShopifyBlogGateway"/> con el <see cref="ShopifyService"/> del nodo
/// Shopify Blog (la misma logica de articulos); los tests lo sustituyen.
/// </summary>
public interface IShopifyBlogApi
{
    Task<List<ShopifyBlogDto>> ListBlogsAsync(CancellationToken ct);
    Task<ShopifyArticleResult> CreateArticleAsync(ShopifyNewArticle article, CancellationToken ct);
    Task<ShopifyArticleSnapshot> FindArticleAsync(ShopifyArticleTarget target, string? blogId, CancellationToken ct);
    Task<ShopifyArticleResult> UpdateArticleAsync(ShopifyArticleSnapshot current, ShopifyArticleChanges changes, CancellationToken ct);
}

public sealed class ShopifyBlogGateway(ShopifyService shopify, ShopifyConnection connection) : IShopifyBlogApi
{
    public Task<List<ShopifyBlogDto>> ListBlogsAsync(CancellationToken ct) =>
        shopify.ListBlogsAsync(connection.ShopDomain, connection.ClientId, connection.ClientSecret, ct);

    public Task<ShopifyArticleResult> CreateArticleAsync(ShopifyNewArticle a, CancellationToken ct) =>
        shopify.CreateArticleAsync(connection.ShopDomain, connection.ClientId, connection.ClientSecret, a.BlogId,
            a.Title, a.BodyHtml, a.Author, a.IsPublished, a.Tags, a.Summary, a.Handle, a.SeoTitle, a.MetaDescription,
            a.ImageUrl, imageAltText: a.ImageUrl is null ? null : a.Title, ct: ct);

    public Task<ShopifyArticleSnapshot> FindArticleAsync(ShopifyArticleTarget target, string? blogId, CancellationToken ct) =>
        shopify.FindArticleAsync(connection.ShopDomain, connection.ClientId, connection.ClientSecret, target, blogId, ct);

    public Task<ShopifyArticleResult> UpdateArticleAsync(ShopifyArticleSnapshot current, ShopifyArticleChanges changes, CancellationToken ct) =>
        shopify.UpdateArticleAsync(connection.ShopDomain, connection.ClientId, connection.ClientSecret, current, changes, ct);
}
