using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using SARE.Application.Services;
using SARE.Application.Services.Payments;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;

namespace SARE.Application.Extensions;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<CategoryService>();
        services.AddScoped<ProductService>();
        services.AddScoped<ProductOptionService>();
        services.AddScoped<ProductVariantService>();
        services.AddScoped<ProductImageService>();
        services.AddScoped<CatalogDashboardService>();
        services.AddScoped<ISessionService, SessionService>();
        services.AddSingleton<IHardwarePresenceTracker, HardwarePresenceTracker>();
        services.AddScoped<ICartService, CartService>();
        services.AddScoped<ICartMovementService, CartMovementService>();
        services.AddScoped<CartMovementProcessor>();
        services.AddScoped<IPaymentMethodRegistry, PaymentMethodRegistry>();
        services.AddScoped<IPaymentService, PaymentService>();
        services.AddScoped<IWalletService, WalletService>();
        services.AddScoped<IPaymentMethodAdminService, PaymentMethodAdminService>();
        services.AddScoped<ISessionClaimService, SessionClaimService>();
        services.AddSingleton<ShelfWeightAnalyzer>();
        services.AddSingleton<IShelfCorrelationQueue, ShelfCorrelationChannel>();
        services.AddScoped<IShelfService, ShelfService>();
        services.AddScoped<IShelfCorrelationService, ShelfCorrelationService>();
        services.AddValidatorsFromAssemblyContaining<CategoryService>();
        return services;
    }
}
