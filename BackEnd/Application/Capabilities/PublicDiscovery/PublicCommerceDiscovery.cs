using Domain.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;

namespace Application.Capabilities.PublicDiscovery;

public sealed record PublicOffer(int Id, int ProductId, string ProductName, string ProductSlug, int SupplierId,
    string SupplierName, string SupplierSlug, string? VariantName, string? VariantValue,
    decimal BasePrice, decimal FinalPrice, string PriceUnit, int Inventory, bool InStock, DateTime ObservedAtUtc) : IPublicRow;
public sealed record ComparedProduct(int Id, string Name, string Slug, string? Description,
    int CategoryId, int? BrandId, bool InStock) : IPublicRow;
public sealed record PageMetadata(string Path, string Locale, bool HasOverride, string? Title, string? Description,
    string? Keywords, string? CanonicalPath, bool? RobotsIndex, bool? RobotsFollow);
public sealed record GetPublicAvailability(int ProductId, int AfterId, int Limit) : IRequest<PublicPage<PublicOffer>>;
public sealed record ListPublicOffers(int AfterId, int Limit) : IRequest<PublicPage<PublicOffer>>;
public sealed record ComparePublicProducts(int[] ProductIds) : IRequest<PublicPage<ComparedProduct>>;
public sealed record GetPublicMetadata(string Path, string Locale) : IRequest<PublicDetail<PageMetadata>>;

public sealed class PublicCommerceDiscoveryHandler(IProductRepository products, IProductOfferRepository offers,
    IBrandRepository brands, ICategoryRepository categories, IBlogRepository articles, ISeoSettingRepository seo) :
    IRequestHandler<GetPublicAvailability, PublicPage<PublicOffer>>,
    IRequestHandler<ListPublicOffers, PublicPage<PublicOffer>>,
    IRequestHandler<ComparePublicProducts, PublicPage<ComparedProduct>>,
    IRequestHandler<GetPublicMetadata, PublicDetail<PageMetadata>>
{
    private IQueryable<Product> VisibleProducts() => PublicDiscoveryRules.VisibleProducts(products);
    private IQueryable<ProductOffers> VisibleOffers() => offers.Query(o => o.IsActive && !o.IsDeleted
        && o.BasePrice >= 0 && o.Inventory >= 0 && o.Supplier.IsActive && !o.Supplier.IsDeleted)
        .AsNoTracking().Where(o => VisibleProducts().Select(p => p.Id).Contains(o.ProductId));

    public async Task<PublicPage<PublicOffer>> Handle(GetPublicAvailability r, CancellationToken ct)
    {
        if (r.ProductId <= 0 || !PublicDiscoveryRules.Page(r.AfterId, r.Limit))
            return PublicDiscoveryRules.Invalid<PublicOffer>();
        if (!await VisibleProducts().AnyAsync(p => p.Id == r.ProductId, ct))
            return PublicDiscoveryRules.Invalid<PublicOffer>("not_found");
        return await ReadOffers(VisibleOffers().Where(o => o.ProductId == r.ProductId), r.AfterId, r.Limit, ct);
    }

    public Task<PublicPage<PublicOffer>> Handle(ListPublicOffers r, CancellationToken ct)
        => !PublicDiscoveryRules.Page(r.AfterId, r.Limit)
            ? Task.FromResult(PublicDiscoveryRules.Invalid<PublicOffer>())
            : ReadOffers(VisibleOffers().Where(o => o.Inventory > 0), r.AfterId, r.Limit, ct);

    private static async Task<PublicPage<PublicOffer>> ReadOffers(IQueryable<ProductOffers> query, int afterId, int limit, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        // Bound the aggregate before materialization; no whole catalog or per-offer SQL loop.
        var rows = await query.Where(o => o.Id > afterId).OrderBy(o => o.Id).Take(limit + 1)
            .Include(o => o.Product).Include(o => o.Supplier)
            .Include(o => o.Discounts).ThenInclude(d => d.Discount).ToListAsync(ct);
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(limit);
        var items = rows.Select(o => new PublicOffer(o.Id, o.ProductId, o.Product.Name, o.Product.Slug,
            o.SupplierId, o.Supplier.FullName, o.Supplier.Slug, o.VariantName, o.VariantValue,
            o.BasePrice, o.GetFinalPrice(now), "toman", o.Inventory, o.CanSell(1), now)).ToList();
        return new(null, items, more ? items[^1].Id : null);
    }

    public async Task<PublicPage<ComparedProduct>> Handle(ComparePublicProducts r, CancellationToken ct)
    {
        if (r.ProductIds is not { Length: >= 2 and <= 5 } || r.ProductIds.Any(id => id <= 0)
            || r.ProductIds.Distinct().Count() != r.ProductIds.Length)
            return PublicDiscoveryRules.Invalid<ComparedProduct>();
        var ids = r.ProductIds;
        var availableIds = VisibleOffers().Where(o => o.Inventory > 0).Select(o => o.ProductId);
        var items = await VisibleProducts().Where(p => ids.Contains(p.Id)).OrderBy(p => p.Id)
            .Select(p => new ComparedProduct(p.Id, p.Name, p.Slug, p.Description, p.CategoryId, p.BrandId,
                availableIds.Contains(p.Id))).ToListAsync(ct);
        if (items.Count != ids.Length) return PublicDiscoveryRules.Invalid<ComparedProduct>("not_found");
        return new(null, items, null);
    }

    // Only actual locale-free public routes, no arbitrary URL fetching or admin route probes.
    private static readonly string[] StaticPaths = ["", "products", "brands", "categories", "blog", "faq", "about", "suppliers"];
    public static bool SafePath(string? path)
    {
        if (path is null || path.Length > 250) return false;
        if (path == "") return true;
        var segments = path.Split('/');
        return segments.Length <= 2 && segments.All(s => s.Length > 0 && s is not "." and not ".."
            && s.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
    }

    private async Task<bool> IsVisiblePath(string path, CancellationToken ct)
    {
        if (StaticPaths.Contains(path)) return true;
        var segments = path.Split('/');
        if (segments.Length != 2) return false;
        var slug = segments[1];
        return segments[0] switch
        {
            "products" => await VisibleProducts().AnyAsync(p => p.Slug == slug, ct),
            "brands" => await brands.Query(b => b.IsActive && !b.IsDeleted && b.Slug == slug).AnyAsync(ct),
            "categories" => await categories.Query(c => c.IsActive && !c.IsDeleted && c.Slug == slug
                && (c.ParentCategoryId == null || (c.ParentCategory != null && c.ParentCategory.IsActive && !c.ParentCategory.IsDeleted))).AnyAsync(ct),
            "blog" => await articles.Query(b => b.IsActive && !b.IsDeleted && b.Slug == slug).AnyAsync(ct),
            "suppliers" => await VisibleOffers().AnyAsync(o => o.Supplier.Slug == slug, ct),
            _ => false
        };
    }

    public async Task<PublicDetail<PageMetadata>> Handle(GetPublicMetadata r, CancellationToken ct)
    {
        if (!SafePath(r.Path) || !PublicDiscoveryRules.Locale(r.Locale))
            return PublicDiscoveryRules.Missing<PageMetadata>("invalid_request");
        if (!await IsVisiblePath(r.Path, ct)) return PublicDiscoveryRules.Missing<PageMetadata>();
        // Reuse storefront resolver's exact/prefix precedence, not an administrative DTO.
        ct.ThrowIfCancellationRequested();
        var setting = await seo.ResolveAsync(r.Path);
        ct.ThrowIfCancellationRequested();
        var fa = r.Locale == "fa";
        string? canonical = null;
        if (setting?.CanonicalPath is string candidate && SafePath(candidate) && await IsVisiblePath(candidate, ct))
            canonical = candidate;
        // English frontend is explicitly noindex; otherwise these are configured overrides only.
        return new(null, new(r.Path, r.Locale, setting != null, fa ? setting?.TitleFa : setting?.TitleEn,
            fa ? setting?.DescriptionFa : setting?.DescriptionEn, fa ? setting?.KeywordsFa : setting?.KeywordsEn,
            canonical, fa ? setting?.RobotsIndex : false, setting?.RobotsFollow));
    }
}
