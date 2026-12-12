using Domain.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;

namespace Application.Capabilities.PublicDiscovery;

// Explicit public projections; never serialize a domain entity or administrative DTO.
public interface IPublicRow { int Id { get; } }
public sealed record PublicPage<T>(string? Error, IReadOnlyList<T> Items, int? NextAfterId);
public sealed record PublicDetail<T>(string? Error, T? Item) where T : class;
public sealed record ProductSummary(int Id, string Name, string Slug, int CategoryId, int? BrandId) : IPublicRow;
public sealed record ProductDetail(int Id, string Name, string Slug, int CategoryId, int? BrandId, string? Description);
public sealed record BrandSummary(int Id, string Name, string Slug) : IPublicRow;
public sealed record CategorySummary(int Id, string PersianName, string EnglishName, string Slug, int? ParentCategoryId) : IPublicRow;
public sealed record SpecificationSummary(int Id, string Key, string Value) : IPublicRow;
public sealed record ArticleSummary(int Id, string Slug, string Title, string? Excerpt) : IPublicRow;
public sealed record ArticlePart(int Id, string Slug, string Title, string Locale, string Content, int? NextOffset);
public sealed record FaqSummary(int Id, string Question, string Answer, int DisplayOrder) : IPublicRow;
public sealed record ShippingSummary(int Id, string Title, string? Description, decimal StoredPrice, int EstimatedDeliveryTime) : IPublicRow;

public sealed record SearchPublicProducts(string Query, int AfterId, int Limit) : IRequest<PublicPage<ProductSummary>>;
public sealed record GetPublicProduct(int ProductId) : IRequest<PublicDetail<ProductDetail>>;
public sealed record GetPublicSpecifications(int ProductId, int AfterId, int Limit) : IRequest<PublicPage<SpecificationSummary>>;
public sealed record ListPublicBrands(int AfterId, int Limit) : IRequest<PublicPage<BrandSummary>>;
public sealed record ListPublicCategories(int AfterId, int Limit) : IRequest<PublicPage<CategorySummary>>;
public sealed record SearchPublicArticles(string Query, string Locale, int AfterId, int Limit) : IRequest<PublicPage<ArticleSummary>>;
public sealed record GetPublicArticle(int ArticleId, string Locale, int Offset) : IRequest<PublicDetail<ArticlePart>>;
public sealed record ListPublicFaq(int AfterId, int Limit) : IRequest<PublicPage<FaqSummary>>;
public sealed record ListPublicShipping(int AfterId, int Limit) : IRequest<PublicPage<ShippingSummary>>;

public static class PublicDiscoveryRules
{
    public const int ArticleChunkSize = 8000;
    public static IQueryable<Product> VisibleProducts(IProductRepository products) => products.Query(p => p.IsActive && !p.IsDeleted
        && p.Category.IsActive && !p.Category.IsDeleted
        && (p.Category.ParentCategoryId == null || (p.Category.ParentCategory != null && p.Category.ParentCategory.IsActive && !p.Category.ParentCategory.IsDeleted))
        && (p.BrandId == null || (p.Brand != null && p.Brand.IsActive && !p.Brand.IsDeleted))).AsNoTracking();
    public static bool Page(int afterId, int limit) => afterId >= 0 && limit is >= 1 and <= 20;
    public static bool Search(string? query) => query is not null && query.Length <= 100
        && query.Trim().Length >= 2 && !query.Any(char.IsControl);
    public static bool Locale(string? locale) => locale is "fa" or "en";
    public static PublicPage<T> Invalid<T>(string error = "invalid_request") => new(error, [], null);
    public static PublicDetail<T> Missing<T>(string error = "not_found") where T : class => new(error, null);
    public static async Task<PublicPage<T>> ReadPage<T>(IQueryable<T> query, int limit, CancellationToken ct) where T : IPublicRow
    {
        var items = await query.Take(limit + 1).ToListAsync(ct);
        var more = items.Count > limit;
        if (more) items.RemoveAt(limit);
        return new(null, items, more ? items[^1].Id : null);
    }
}

public sealed class PublicDiscoveryHandler(
    IProductRepository products, IBrandRepository brands, ICategoryRepository categories,
    IBlogRepository articles, IFaqRepository faqs, IShippingMethodRepository shipping) :
    IRequestHandler<SearchPublicProducts, PublicPage<ProductSummary>>,
    IRequestHandler<GetPublicProduct, PublicDetail<ProductDetail>>,
    IRequestHandler<GetPublicSpecifications, PublicPage<SpecificationSummary>>,
    IRequestHandler<ListPublicBrands, PublicPage<BrandSummary>>,
    IRequestHandler<ListPublicCategories, PublicPage<CategorySummary>>,
    IRequestHandler<SearchPublicArticles, PublicPage<ArticleSummary>>,
    IRequestHandler<GetPublicArticle, PublicDetail<ArticlePart>>,
    IRequestHandler<ListPublicFaq, PublicPage<FaqSummary>>,
    IRequestHandler<ListPublicShipping, PublicPage<ShippingSummary>>
{
    // Conservative public visibility: active product, active category, active optional brand.
    private IQueryable<Product> VisibleProducts() => PublicDiscoveryRules.VisibleProducts(products);

    public Task<PublicPage<ProductSummary>> Handle(SearchPublicProducts r, CancellationToken ct)
    {
        if (!PublicDiscoveryRules.Page(r.AfterId, r.Limit) || !PublicDiscoveryRules.Search(r.Query))
            return Task.FromResult(PublicDiscoveryRules.Invalid<ProductSummary>());
        var q = r.Query.Trim().ToLowerInvariant();
        return PublicDiscoveryRules.ReadPage(VisibleProducts().Where(p => p.Id > r.AfterId &&
            (p.Name.ToLower().Contains(q) || p.Slug.ToLower().Contains(q)))
            .OrderBy(p => p.Id).Select(p => new ProductSummary(p.Id, p.Name, p.Slug, p.CategoryId, p.BrandId)), r.Limit, ct);
    }

    public async Task<PublicDetail<ProductDetail>> Handle(GetPublicProduct r, CancellationToken ct)
    {
        if (r.ProductId <= 0) return PublicDiscoveryRules.Missing<ProductDetail>("invalid_request");
        var item = await VisibleProducts().Where(p => p.Id == r.ProductId)
            .Select(p => new ProductDetail(p.Id, p.Name, p.Slug, p.CategoryId, p.BrandId,
                p.Description != null && p.Description.Length > 4000 ? p.Description.Substring(0, 4000) : p.Description))
            .SingleOrDefaultAsync(ct);
        return item is null ? PublicDiscoveryRules.Missing<ProductDetail>() : new(null, item);
    }

    public async Task<PublicPage<SpecificationSummary>> Handle(GetPublicSpecifications r, CancellationToken ct)
    {
        if (r.ProductId <= 0 || !PublicDiscoveryRules.Page(r.AfterId, r.Limit))
            return PublicDiscoveryRules.Invalid<SpecificationSummary>();
        if (!await VisibleProducts().AnyAsync(p => p.Id == r.ProductId, ct))
            return PublicDiscoveryRules.Invalid<SpecificationSummary>("not_found");
        return await PublicDiscoveryRules.ReadPage(VisibleProducts().Where(p => p.Id == r.ProductId)
            .SelectMany(p => p.Specifications).Where(s => s.IsActive && !s.IsDeleted && s.Id > r.AfterId)
            .OrderBy(s => s.Id).Select(s => new SpecificationSummary(s.Id, s.Key,
                s.Value.Length > 2000 ? s.Value.Substring(0, 2000) : s.Value)), r.Limit, ct);
    }

    public Task<PublicPage<BrandSummary>> Handle(ListPublicBrands r, CancellationToken ct)
    {
        if (!PublicDiscoveryRules.Page(r.AfterId, r.Limit)) return Task.FromResult(PublicDiscoveryRules.Invalid<BrandSummary>());
        return PublicDiscoveryRules.ReadPage(brands.Query(b => b.IsActive && !b.IsDeleted && b.Id > r.AfterId).AsNoTracking()
            .OrderBy(b => b.Id).Select(b => new BrandSummary(b.Id, b.Name, b.Slug)), r.Limit, ct);
    }

    public Task<PublicPage<CategorySummary>> Handle(ListPublicCategories r, CancellationToken ct)
    {
        if (!PublicDiscoveryRules.Page(r.AfterId, r.Limit)) return Task.FromResult(PublicDiscoveryRules.Invalid<CategorySummary>());
        return PublicDiscoveryRules.ReadPage(categories.Query(c => c.IsActive && !c.IsDeleted && c.Id > r.AfterId
            && (c.ParentCategoryId == null || (c.ParentCategory != null && c.ParentCategory.IsActive && !c.ParentCategory.IsDeleted)))
            .AsNoTracking().OrderBy(c => c.Id)
            .Select(c => new CategorySummary(c.Id, c.PersianName, c.EnglishName, c.Slug, c.ParentCategoryId)), r.Limit, ct);
    }

    public Task<PublicPage<ArticleSummary>> Handle(SearchPublicArticles r, CancellationToken ct)
    {
        if (!PublicDiscoveryRules.Page(r.AfterId, r.Limit) || !PublicDiscoveryRules.Search(r.Query) || !PublicDiscoveryRules.Locale(r.Locale))
            return Task.FromResult(PublicDiscoveryRules.Invalid<ArticleSummary>());
        var q = r.Query.Trim().ToLowerInvariant();
        var fa = r.Locale == "fa";
        return PublicDiscoveryRules.ReadPage(articles.Query(b => b.IsActive && !b.IsDeleted && b.Id > r.AfterId
            && (b.Slug.ToLower().Contains(q) || (fa ? b.TitleFa : b.TitleEn).ToLower().Contains(q)))
            .AsNoTracking().OrderBy(b => b.Id).Select(b => new ArticleSummary(b.Id, b.Slug,
                fa ? b.TitleFa : b.TitleEn,
                fa ? (b.ExcerptFa != null && b.ExcerptFa.Length > 1000 ? b.ExcerptFa.Substring(0, 1000) : b.ExcerptFa)
                   : (b.ExcerptEn != null && b.ExcerptEn.Length > 1000 ? b.ExcerptEn.Substring(0, 1000) : b.ExcerptEn))), r.Limit, ct);
    }

    public async Task<PublicDetail<ArticlePart>> Handle(GetPublicArticle r, CancellationToken ct)
    {
        if (r.ArticleId <= 0 || !PublicDiscoveryRules.Locale(r.Locale) || r.Offset < 0)
            return PublicDiscoveryRules.Missing<ArticlePart>("invalid_request");
        var fa = r.Locale == "fa";
        var item = await articles.Query(b => b.IsActive && !b.IsDeleted && b.Id == r.ArticleId).AsNoTracking()
            .Select(b => new { b.Id, b.Slug, Title = fa ? b.TitleFa : b.TitleEn,
                Intro = fa ? b.IntroFa : b.IntroEn, Body = fa ? b.ContentFa : b.ContentEn,
                Conclusion = fa ? b.ConclusionFa : b.ConclusionEn }).SingleOrDefaultAsync(ct);
        if (item is null) return PublicDiscoveryRules.Missing<ArticlePart>();
        var text = string.Join("\n\n", item.Intro, item.Body, item.Conclusion);
        if (r.Offset > text.Length) return PublicDiscoveryRules.Missing<ArticlePart>("invalid_request");
        var count = Math.Min(PublicDiscoveryRules.ArticleChunkSize, text.Length - r.Offset);
        // Keep UTF-16 surrogate pairs intact at the boundary.
        if (count > 0 && r.Offset + count < text.Length && char.IsHighSurrogate(text[r.Offset + count - 1])) count--;
        if (r.Offset < text.Length && char.IsLowSurrogate(text[r.Offset])) return PublicDiscoveryRules.Missing<ArticlePart>("invalid_request");
        return new(null, new(item.Id, item.Slug, item.Title, r.Locale, text.Substring(r.Offset, count),
            r.Offset + count < text.Length ? r.Offset + count : null));
    }

    public Task<PublicPage<FaqSummary>> Handle(ListPublicFaq r, CancellationToken ct)
    {
        if (!PublicDiscoveryRules.Page(r.AfterId, r.Limit)) return Task.FromResult(PublicDiscoveryRules.Invalid<FaqSummary>());
        return PublicDiscoveryRules.ReadPage(faqs.Query(f => f.IsActive && !f.IsDeleted && f.Id > r.AfterId).AsNoTracking()
            .OrderBy(f => f.Id).Select(f => new FaqSummary(f.Id,
                f.Question.Length > 1000 ? f.Question.Substring(0, 1000) : f.Question,
                f.Answer.Length > 4000 ? f.Answer.Substring(0, 4000) : f.Answer, f.DisplayOrder)), r.Limit, ct);
    }

    public Task<PublicPage<ShippingSummary>> Handle(ListPublicShipping r, CancellationToken ct)
    {
        if (!PublicDiscoveryRules.Page(r.AfterId, r.Limit)) return Task.FromResult(PublicDiscoveryRules.Invalid<ShippingSummary>());
        return PublicDiscoveryRules.ReadPage(shipping.Query(s => s.IsActive && !s.IsDeleted && s.Id > r.AfterId).AsNoTracking()
            .OrderBy(s => s.Id).Select(s => new ShippingSummary(s.Id, s.Title,
                s.Description != null && s.Description.Length > 1000 ? s.Description.Substring(0, 1000) : s.Description,
                s.Price, s.EstimatedDeliveryTime)), r.Limit, ct);
    }
}
