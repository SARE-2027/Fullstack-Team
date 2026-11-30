using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;
using SARE.Domain.Payments;
using SARE.Domain.Users;

namespace SARE.Infrastructure.Persistence;

public sealed class DbInitializer(
    RoleManager<Role> roleManager,
    UserManager<User> userManager,
    AppDbContext dbContext,
    IConfiguration configuration,
    ILogger<DbInitializer> logger)
{
    public async Task SeedAsync()
    {
        // 1. Seed Roles
        foreach (var roleName in UserRoles.All)
        {
            if (!await roleManager.RoleExistsAsync(roleName))
            {
                var roleResult = await roleManager.CreateAsync(new Role(roleName));
                if (roleResult.Succeeded)
                {
                    logger.LogInformation("Seeded role: {Role}", roleName);
                }
            }
        }

        // 2. Seed Default Admin
        var adminEmail = configuration["DefaultAdmin:Email"] ?? "admin@sare.com";
        var adminPassword = configuration["DefaultAdmin:Password"] ?? "Admin@123456";
        var adminName = configuration["DefaultAdmin:Name"] ?? "System Admin";

        var adminUser = await userManager.FindByEmailAsync(adminEmail);
        if (adminUser == null)
        {
            var admin = new User
            {
                Id = Guid.NewGuid(),
                Name = adminName,
                Email = adminEmail.ToLowerInvariant(),
                UserName = adminEmail.ToLowerInvariant(),
                EmailConfirmed = true,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };

            var createResult = await userManager.CreateAsync(admin, adminPassword);
            if (createResult.Succeeded)
            {
                await userManager.AddToRoleAsync(admin, UserRoles.Admin);
                logger.LogInformation("Seeded default admin user: {Email}", adminEmail);
            }
            else
            {
                var errors = string.Join(", ", createResult.Errors.Select(e => e.Description));
                logger.LogWarning("Failed to seed default admin: {Errors}", errors);
            }
        }

        // 3. Seed Demo Retail Catalog & Carts
        if (!await dbContext.Categories.AnyAsync())
        {
            var cannedCategory = new Category { Id = Guid.NewGuid(), NameAr = "معلبات", NameEn = "Canned Goods" };
            var beverageCategory = new Category { Id = Guid.NewGuid(), NameAr = "مشروبات", NameEn = "Beverages" };
            var snacksCategory = new Category { Id = Guid.NewGuid(), NameAr = "سناكس", NameEn = "Snacks" };

            dbContext.Categories.AddRange(cannedCategory, beverageCategory, snacksCategory);

            var tunaProduct = new Product { Id = Guid.NewGuid(), CategoryId = cannedCategory.Id, NameAr = "تونا صن شاين 180جم", NameEn = "Sunshine Tuna Chunk 180g", IsActive = true, UpdatedAt = DateTime.UtcNow };
            var tunaVariant = new ProductVariant { Id = Guid.NewGuid(), ProductId = tunaProduct.Id, Barcode = "6223000123456", PriceMinor = 6500, WeightG = 180, IsActive = true, UpdatedAt = DateTime.UtcNow };

            var juiceProduct = new Product { Id = Guid.NewGuid(), CategoryId = beverageCategory.Id, NameAr = "عصير جهينة بيور برتقال 1لتر", NameEn = "Juhayna Pure Orange Juice 1L", IsActive = true, UpdatedAt = DateTime.UtcNow };
            var juiceVariant = new ProductVariant { Id = Guid.NewGuid(), ProductId = juiceProduct.Id, Barcode = "6223000654321", PriceMinor = 4500, WeightG = 1050, IsActive = true, UpdatedAt = DateTime.UtcNow };

            var biscuitProduct = new Product { Id = Guid.NewGuid(), CategoryId = snacksCategory.Id, NameAr = "بسكويت بسكريم كاكاو 80جم", NameEn = "Biskrem Cocoa Filled Biscuits 80g", IsActive = true, UpdatedAt = DateTime.UtcNow };
            var biscuitVariant = new ProductVariant { Id = Guid.NewGuid(), ProductId = biscuitProduct.Id, Barcode = "6223000789012", PriceMinor = 1500, WeightG = 80, IsActive = true, UpdatedAt = DateTime.UtcNow };

            dbContext.Products.AddRange(tunaProduct, juiceProduct, biscuitProduct);
            dbContext.ProductVariants.AddRange(tunaVariant, juiceVariant, biscuitVariant);

            if (!await dbContext.Carts.AnyAsync())
            {
                dbContext.Carts.Add(new SARE.Domain.Cart.Cart
                {
                    Id = "CART_01",
                    Status = CartStatus.Active,
                    BatteryPct = 100,
                    LastSeenAt = DateTime.UtcNow
                });
            }

            await dbContext.SaveChangesAsync();
            logger.LogInformation("Seeded demo catalog products and CART_01");
        }

        // 4. Seed Default Payment Methods (adds missing codes only; preserves admin customizations)
        await SeedDefaultPaymentMethodsAsync(dbContext, logger);
    }

    public static async Task SeedDefaultPaymentMethodsAsync(AppDbContext dbContext, ILogger? logger = null, CancellationToken ct = default)
    {
        var existingCodes = await dbContext.PaymentMethods.AsNoTracking()
            .Select(m => m.Code)
            .ToHashSetAsync(StringComparer.OrdinalIgnoreCase, ct);

        var now = DateTime.UtcNow;
        var defaults = DefaultPaymentMethods(now).Where(m => !existingCodes.Contains(m.Code)).ToList();
        if (defaults.Count == 0) return;

        dbContext.PaymentMethods.AddRange(defaults);
        await dbContext.SaveChangesAsync(ct);
        logger?.LogInformation("Seeded {Count} default payment methods.", defaults.Count);
    }

    public static IReadOnlyList<PaymentMethod> DefaultPaymentMethods(DateTime utcNow) =>
    [
        new PaymentMethod
        {
            Code = "wallet",
            ProviderKey = "wallet",
            NameAr = "محفظة التطبيق",
            NameEn = "In-App Wallet",
            DescriptionAr = "دفع فوري بضغطة واحدة من رصيد محفظتك",
            DescriptionEn = "Instant one-tap payment from your SARE wallet balance",
            IconKey = "wallet",
            IsEnabled = true,
            SortOrder = 10,
            RequiresAuthenticatedUser = true,
            SupportsKiosk = true,
            SupportsMobile = true,
            SupportsWalletTopUp = false,
            ExpiresInSeconds = 300,
            UpdatedAtUtc = utcNow
        },
        new PaymentMethod
        {
            Code = "instapay",
            ProviderKey = "instapay",
            NameAr = "إنستا باي (InstaPay)",
            NameEn = "InstaPay",
            DescriptionAr = "تحويل فوري عبر InstaPay مع تحقق تلقائي أو عبر الكاشير",
            DescriptionEn = "Instant bank transfer via InstaPay with automatic or cashier verification",
            IconKey = "instapay",
            IsEnabled = true,
            SortOrder = 20,
            RequiresAuthenticatedUser = false,
            SupportsKiosk = true,
            SupportsMobile = true,
            SupportsWalletTopUp = true,
            ExpiresInSeconds = 900,
            SettingsJson = "{\"ipa\":\"sare.market@instapay\",\"merchantName\":\"SARE Market\"}",
            UpdatedAtUtc = utcNow
        },
        new PaymentMethod
        {
            Code = "vodafone_cash",
            ProviderKey = "vodafone_cash",
            NameAr = "فودافون كاش",
            NameEn = "Vodafone Cash",
            DescriptionAr = "تحويل سريع عبر فودافون كاش برمز QR أو كود USSD",
            DescriptionEn = "Fast transfer via Vodafone Cash using QR or USSD shortcut",
            IconKey = "vodafone_cash",
            IsEnabled = true,
            SortOrder = 30,
            RequiresAuthenticatedUser = false,
            SupportsKiosk = true,
            SupportsMobile = true,
            SupportsWalletTopUp = true,
            ExpiresInSeconds = 900,
            SettingsJson = "{\"merchantPhone\":\"01000000000\",\"merchantName\":\"SARE Market\"}",
            UpdatedAtUtc = utcNow
        },
        new PaymentMethod
        {
            Code = "cash",
            ProviderKey = "cashier",
            NameAr = "كاش عند الكاشير",
            NameEn = "Cash at Cashier",
            DescriptionAr = "اعرض الكود على الكاشير وادفع نقدًا بدون إعادة مسح المنتجات",
            DescriptionEn = "Show the express code at the cashier to pay in cash without rescanning",
            IconKey = "cash",
            IsEnabled = true,
            SortOrder = 40,
            RequiresAuthenticatedUser = false,
            SupportsKiosk = true,
            SupportsMobile = true,
            SupportsWalletTopUp = true,
            ExpiresInSeconds = 900,
            SettingsJson = "{\"channel\":\"cash\"}",
            UpdatedAtUtc = utcNow
        },
        new PaymentMethod
        {
            Code = "pos",
            ProviderKey = "cashier",
            NameAr = "بطاقة بنكية عند الكاشير (POS)",
            NameEn = "Card at Cashier (POS)",
            DescriptionAr = "اعرض الكود على الكاشير وادفع بالفيزا أو الميزة على ماكينة الـ POS",
            DescriptionEn = "Show the express code at the cashier to pay by card on the POS terminal",
            IconKey = "pos",
            IsEnabled = true,
            SortOrder = 50,
            RequiresAuthenticatedUser = false,
            SupportsKiosk = true,
            SupportsMobile = true,
            SupportsWalletTopUp = true,
            ExpiresInSeconds = 900,
            SettingsJson = "{\"channel\":\"pos\"}",
            UpdatedAtUtc = utcNow
        },
        new PaymentMethod
        {
            Code = "mock_instant",
            ProviderKey = "mock",
            NameAr = "دفع تجريبي فوري (Demo)",
            NameEn = "Instant Demo Pay",
            DescriptionAr = "دفع فوري للتجربة والعرض بدون تحويل حقيقي",
            DescriptionEn = "Instant simulated payment for testing and demos",
            IconKey = "demo_instant",
            IsEnabled = true,
            SortOrder = 90,
            RequiresAuthenticatedUser = false,
            SupportsKiosk = true,
            SupportsMobile = true,
            SupportsWalletTopUp = true,
            ExpiresInSeconds = 300,
            SettingsJson = "{\"mode\":\"instant\"}",
            UpdatedAtUtc = utcNow
        },
        new PaymentMethod
        {
            Code = "mock_qr",
            ProviderKey = "mock",
            NameAr = "دفع تجريبي QR (Demo)",
            NameEn = "Simulated QR Demo Pay",
            DescriptionAr = "محاكاة دفع بـ QR وانتظار التأكيد للتجربة",
            DescriptionEn = "Simulated asynchronous QR payment for testing and demos",
            IconKey = "demo_qr",
            IsEnabled = true,
            SortOrder = 95,
            RequiresAuthenticatedUser = false,
            SupportsKiosk = true,
            SupportsMobile = true,
            SupportsWalletTopUp = true,
            ExpiresInSeconds = 600,
            SettingsJson = "{\"mode\":\"async\"}",
            UpdatedAtUtc = utcNow
        }
    ];
}
