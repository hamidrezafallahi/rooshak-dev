using Application.Common.Interfaces;
using Application.Interfaces;
using Domain.Entities;
using Domain.Interfaces;
using Hangfire;
using Hangfire.PostgreSql;
using Infrastructure.Repository;
using Infrastructure.Services;
using Infrastructure.Services.payment;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OnlineShop.Application.Interfaces;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;
using OnlineShop.Infrastructure.Jobs;
using OnlineShop.Infrastructure.Persistence;
using OnlineShop.Infrastructure.Persistence.Repositories;
using OnlineShop.Infrastructure.Repositories;
using OnlineShop.Infrastructure.Security;
using OnlineShop.Infrastructure.Services;
using Services.Services.Uploader;

namespace OnlineShop.Infrastructure
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
        {
            AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
            services.AddDbContext<AppDbContext>(options =>
            {
                options.UseNpgsql(configuration.GetConnectionString("DefaultConnection"));
                // EntityConfig HasData uses JsonSerializer.Serialize; output can differ across OS/runtime
                // vs the Windows-generated snapshot and falsely trip PendingModelChangesWarning.
                options.ConfigureWarnings(w =>
                    w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));
            });
            // Hangfire is skipped when database is unavailable; can be added back when PostgreSQL is configured
            services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
            services.AddScoped<IJwtService, JwtService>();
            services.AddScoped<IBlogRepository, BlogRepository>();
            services.AddScoped<ArticleIntegrationStore>();
            services.AddScoped<global::Application.Capabilities.Content.IArticleIntegrationStore>(sp => sp.GetRequiredService<ArticleIntegrationStore>());
            services.AddScoped<global::Application.Capabilities.Content.IManagedArticleGuard>(sp => sp.GetRequiredService<ArticleIntegrationStore>());
            services.AddScoped<IBrandRepository, BrandRepository>();
            services.AddScoped<ICartItemRepository, CartItemRepository>();
            services.AddScoped<ICartRepository, CartRepository>();
            services.AddScoped<global::Application.Capabilities.Customer.ICustomerCartTransaction, CustomerCartTransaction>();
            services.AddScoped<global::Application.Capabilities.Customer.CustomerCartHandler>();
            services.AddScoped<global::Application.Capabilities.Customer.CustomerCheckoutHandler>();
            services.AddScoped<global::Application.Capabilities.Customer.CustomerOrderCreation>();
            services.AddScoped<global::Application.Capabilities.Customer.CustomerCheckoutApproval>();
            services.AddScoped<global::Application.Capabilities.Customer.ManagedCheckoutPayment>();
            services.AddScoped<ICheckoutOperationRepository, CheckoutOperationRepository>();
            services.AddScoped<CheckoutReservationExpiry>();
            services.AddHostedService<CheckoutReservationExpiryWorker>();
            services.AddScoped<ICategoryRepository, CategoryRepository>();
            services.AddScoped<IDiscountRepository, DiscountRepository>();
            services.AddScoped<IOrderItemRepository, OrderItemRepository>();
            services.AddScoped<IOrderRepository, OrderRepository>();
            services.AddScoped<IProductImageRepository, ProductImageRepository>();
            services.AddScoped<IProductModel3DRepository, ProductModel3DRepository>();
            services.AddScoped<IProductScanSourceRepository, ProductScanSourceRepository>();
            services.AddScoped<IProductRepository, ProductRepository>();
            services.AddScoped<IUserAddressRepository, UserAddressRepository>();
            services.AddScoped<IUserRepository, UserRepository>();
            services.AddScoped<IRoleRepository, RoleRepository>();
            services.AddScoped<IProductOfferDiscountRepository, ProductOfferDiscountRepository>();
            services.AddScoped<IProductOfferRepository, ProductOfferRepository>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<IBulkOperationSession, EfBulkOperationSession>();
            services.AddSingleton<IExcelWorkbookService, OnlineShop.Infrastructure.Services.Excel.ClosedXmlWorkbookService>();
            services.AddScoped<IProductOfferTagRepository, ProductOfferTagRepository>();
            services.AddScoped<ITagRepository, TagRepository>();
            services.AddScoped<IPaymentRepository, PaymentRepository>();
            services.AddScoped<IEntityConfigRepository, EntityConfigRepository>();
            services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
            services.AddScoped<ISlideRepository, SlideRepository>();
            services.AddScoped<ISpecialOfferRepository, SpecialOfferRepository>();
            services.AddScoped<IDiscountCodeRepository, DiscountCodeRepository>();
            services.AddScoped<IShippingMethodRepository, ShippingMethodRepository>();
            services.AddScoped<IPaymentMethodRepository, PaymentMethodRepository>();
            services.AddScoped<ICommentRepository, CommentRepository>();
            services.AddScoped<IRateRepository, RateRepository>();
            services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
            services.AddScoped<ISecurityService, SecurityService>();
            services.AddScoped<IOrderJobService, OrderJobService>();
            services.AddScoped<HangfireOrderJob>();
            services.AddScoped<IBackgroundJobService, HangfireBackgroundJobService>();
            services.AddScoped<IUploaderService, UploaderService>();
            services.AddScoped<IModelFileStorage, ModelFileStorage>();
            // Singleton: backup/restore/schedule share one lock and the scheduler runs outside any request scope.
            services.AddSingleton<IBackupService, PostgresBackupService>();
            services.AddHostedService<AutoBackupHostedService>();
            services.AddScoped<ISampleSeedService, SampleSeedService>();
            // No operational dynamic provider is installed until R-PAY-03.
            services.AddScoped<PaymentProviderResolver>();
            services.AddHttpClient<ZarinpalPaymentGateway>();
            services.AddScoped<ManagedPaymentOrchestrator>();
            services.AddHttpClient<ManagedZarinpalGateway>()
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            services.AddScoped<IProductSpecificationRepository, ProductSpecificationRepository>();
            services.AddScoped<IBlogTagRepository, BlogTagRepository>();
            services.AddScoped<IUserTagRepository, UserTagRepository>();
            services.AddScoped<ISeoSettingRepository, SeoSettingRepository>();
            services.AddScoped<IFaqRepository, FaqRepository>();
            services.AddScoped<IThemeSettingRepository, ThemeSettingRepository>();
            services.AddScoped<IAnnouncementBarRepository, AnnouncementBarRepository>();
            services.AddScoped<IHomeSlideRepository, HomeSlideRepository>();
            services.AddScoped<IAboutSectionRepository, AboutSectionRepository>();
            services.AddScoped<ICustomFontRepository, CustomFontRepository>();
            services.AddScoped<IContactRequestRepository, ContactRequestRepository>();
            services.AddScoped<IBlogContentQualityService, BlogContentQualityService>();
            services.AddHttpClient("SeoOpsProbe", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("OnlineShop-SeoOps/1.0");
            });
            services.AddScoped<ISeoOpsService, SeoOpsService>();
            services.AddHttpContextAccessor();
            services.AddScoped<IDataInitializer, EntityConfigApiUrlNormalizer>();
            services.AddScoped<IDataInitializer, AdminUserInitializer>();
            services.AddScoped<IDataInitializer, ContentEditorUserInitializer>();
            return services;
        }
    }
}
