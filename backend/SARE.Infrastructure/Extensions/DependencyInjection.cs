using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SARE.Application.Common;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Infrastructure.Payments;
using SARE.Infrastructure.Persistence;
using SARE.Infrastructure.Persistence.Repositories;
using SARE.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using SARE.Domain.Users;
using SARE.Infrastructure.Authentication;

namespace SARE.Infrastructure.Extensions;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Database");

        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(connectionString));

        services.AddIdentityCore<User>(options =>
        {
            options.Password.RequireDigit = false;
            options.Password.RequireLowercase = false;
            options.Password.RequireNonAlphanumeric = false;
            options.Password.RequireUppercase = false;
            options.Password.RequiredLength = 6;
            options.User.RequireUniqueEmail = true;
            options.Lockout.AllowedForNewUsers = true;
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        })
        .AddRoles<Role>()
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.SectionName));

        services.AddScoped<IJwtTokenGenerator, JwtTokenGenerator>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<ICartRepository, CartRepository>();
        services.AddScoped<ISessionRepository, SessionRepository>();
        services.AddScoped<ICartMovementRepository, CartMovementRepository>();
        services.AddScoped<IShelfRepository, ShelfRepository>();
        services.AddOptions<SARE.Application.Common.CartMovementOptions>()
            .Bind(configuration.GetSection("CartMovement"))
            .Validate(x => x.MinimumVisionConfidence is > 0 and <= 1
                && x.DefaultWeightTolerancePercent is >= 0 and <= 100
                && decimal.Round(x.DefaultWeightTolerancePercent, 2) == x.DefaultWeightTolerancePercent,
                "Invalid movement thresholds.").ValidateOnStart();
        services.AddOptions<SARE.Application.Common.ShelfOptions>()
            .Bind(configuration.GetSection(SARE.Application.Common.ShelfOptions.SectionName))
            .Validate(x => x.CorrelationWindowSeconds > 0
                && x.OfflineThresholdSeconds > 0 && x.DefaultTelemetryIntervalSeconds > 0
                && x.AlertTelemetryIntervalSeconds > 0
                && x.LowBatteryThresholdPct is >= 0 and <= 100
                && x.AlertBatteryThresholdPct is >= 0 and <= 100
                && x.AlertBatteryThresholdPct >= x.LowBatteryThresholdPct
                && x.OverdueAutoExpireSeconds >= 0
                && x.MaintenanceIntervalSeconds > 0
                && x.TelemetryRateLimitPerMinute >= 0, "Invalid shelf settings.").ValidateOnStart();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IPaymentRepository, PaymentRepository>();
        services.AddScoped<IWalletRepository, WalletRepository>();
        services.AddSingleton<ITransferNotificationParser, TransferNotificationParser>();
        services.AddOptions<PaymentOptions>()
            .Bind(configuration.GetSection(PaymentOptions.SectionName))
            .PostConfigure(opts =>
            {
                if (string.IsNullOrWhiteSpace(opts.ClaimSigningSecret))
                    opts.ClaimSigningSecret = configuration["Jwt:SecretKey"] ?? string.Empty;
                if (string.IsNullOrWhiteSpace(opts.DefaultCurrency))
                    opts.DefaultCurrency = "EGP";
                opts.DefaultCurrency = opts.DefaultCurrency.Trim().ToUpperInvariant();
            })
            .Validate(opts => opts.DefaultCurrency.Length == 3
                && opts.DefaultExpirationSeconds is >= 30 and <= 86400
                && opts.ClaimCodeExpirationSeconds is >= 30 and <= 3600,
                "Invalid payment configuration.")
            .ValidateOnStart();

        // Register built-in pluggable payment handlers. Adding a new provider is a single line here.
        services.AddPaymentMethod<CashierPaymentHandler>();
        services.AddPaymentMethod<WalletPaymentHandler>();
        services.AddPaymentMethod<VodafoneCashPaymentHandler>();
        services.AddPaymentMethod<InstaPayPaymentHandler>();
        services.AddPaymentMethod<MockPaymentHandler>();

        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<DbInitializer>();

        services.AddSingleton(TimeProvider.System);
        services.AddScoped<ICategoryRepository, CategoryRepository>();
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IProductOptionRepository, ProductOptionRepository>();
        services.AddScoped<IProductVariantRepository, ProductVariantRepository>();
        services.AddScoped<ICatalogDashboardRepository, CatalogDashboardRepository>();
        services.AddSingleton<IProductImageStore>(provider =>
        {
            var configuredPath = configuration["ProductImages:StoragePath"];
            var storagePath = string.IsNullOrWhiteSpace(configuredPath)
                ? Path.Combine(AppContext.BaseDirectory, "App_Data", "product-images")
                : configuredPath.Trim();
            return new LocalProductImageStore(
                storagePath,
                provider.GetRequiredService<ILogger<LocalProductImageStore>>());
        });

        return services;
    }
}
