using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SARE.Application.Common.Security;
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
    ILogger<DbInitializer> logger,
    TimeProvider? timeProvider = null)
{
    private DateTime UtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task SeedAsync()
    {
        var now = UtcNow();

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
                CreatedAt = now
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

        var devCartToken = configuration["DefaultCart:HardwareToken"];
        var seedDemoData = configuration.GetValue<bool>("Database:SeedDemoData")
            || !string.IsNullOrWhiteSpace(devCartToken);

        // 3. Seed Demo Retail Catalog (7 SKUs aligned with sare_kiosk LocalSmartCartEngine)
        if (seedDemoData)
        {
            await SeedDemoCatalogAsync(now);
        }

        // 4. Seed Demo Carts (CART_01 & CART-01) ONLY when DefaultCart:HardwareToken is configured
        if (!string.IsNullOrWhiteSpace(devCartToken))
        {
            await SeedDemoCartsAsync(devCartToken.Trim(), now);
        }

        // 5. Seed Demo NFC Loyalty Customers with Customer role and initial wallet balance
        if (seedDemoData)
        {
            await SeedDemoNfcCustomersAsync(now);
        }

        // 6. Seed Default Payment Methods (adds missing codes only; preserves admin customizations)
        await SeedDefaultPaymentMethodsAsync(dbContext, logger);
    }

    private async Task SeedDemoCatalogAsync(DateTime now)
    {
        var existingBarcodes = await dbContext.ProductVariants.AsNoTracking()
            .Select(v => v.Barcode)
            .ToHashSetAsync(StringComparer.Ordinal);

        var existingCategories = await dbContext.Categories
            .ToDictionaryAsync(c => c.NameEn, StringComparer.OrdinalIgnoreCase);

        Category EnsureCategory(string nameAr, string nameEn)
        {
            if (existingCategories.TryGetValue(nameEn, out var existing))
                return existing;

            var created = new Category { Id = Guid.NewGuid(), NameAr = nameAr, NameEn = nameEn };
            dbContext.Categories.Add(created);
            existingCategories[nameEn] = created;
            return created;
        }

        var demoItems = new (string CategoryAr, string CategoryEn, string NameAr, string NameEn, string Barcode, int PriceMinor, int WeightG)[]
        {
            ("معلبات", "Canned Goods", "تونا صن شاين قطع 180جم", "Sunshine Tuna Chunk 180g", "6223000123456", 6500, 180),
            ("مشروبات", "Beverages", "عصير جهينة بيور برتقال 1لتر", "Juhayna Pure Orange Juice 1L", "6223000654321", 4500, 1050),
            ("سناكس", "Snacks", "بسكويت بسكريم كاكاو 80جم", "Biskrem Cocoa Filled Biscuits 80g", "6223000789012", 1500, 80),
            ("ألبان", "Dairy", "حليب المراعي كامل الدسم 1لتر", "Almarai Full Cream Milk 1L", "6223000111222", 4200, 1030),
            ("قهوة ومشروبات", "Coffee & Tea", "بن أبو عوف تركي محوج 200جم", "Abu Auf Turkish Coffee 200g", "6223000333444", 12500, 200),
            ("سناكس", "Snacks", "شيبسي تايجر جبنة متبلة 65جم", "Tiger Spiced Cheese Chips 65g", "6223000555666", 1500, 65),
            ("خضار وفاكهة", "Fresh Produce", "موز بلدي طازج (500 جم)", "Fresh Organic Bananas (500g)", "6223000999000", 3500, 500)
        };

        var addedCount = 0;
        foreach (var item in demoItems)
        {
            if (existingBarcodes.Contains(item.Barcode)) continue;

            var category = EnsureCategory(item.CategoryAr, item.CategoryEn);
            var product = new Product
            {
                Id = Guid.NewGuid(),
                CategoryId = category.Id,
                NameAr = item.NameAr,
                NameEn = item.NameEn,
                IsActive = true,
                UpdatedAt = now
            };
            var variant = new ProductVariant
            {
                Id = Guid.NewGuid(),
                ProductId = product.Id,
                Barcode = item.Barcode,
                PriceMinor = item.PriceMinor,
                WeightG = item.WeightG,
                IsActive = true,
                UpdatedAt = now
            };
            dbContext.Products.Add(product);
            dbContext.ProductVariants.Add(variant);
            existingBarcodes.Add(item.Barcode);
            addedCount++;
        }

        if (addedCount > 0)
        {
            await dbContext.SaveChangesAsync();
            logger.LogInformation("Seeded {Count} demo catalog products.", addedCount);
        }
    }

    private async Task SeedDemoCartsAsync(string rawHardwareToken, DateTime now)
    {
        var tokenHash = TokenHasher.HashToken(rawHardwareToken);
        var changed = false;

        foreach (var cartId in new[] { "CART_01", "CART-01" })
        {
            var cart = await dbContext.Carts.FirstOrDefaultAsync(c => c.Id == cartId);
            if (cart is null)
            {
                dbContext.Carts.Add(new SARE.Domain.Cart.Cart
                {
                    Id = cartId,
                    TokenHash = tokenHash,
                    Status = CartStatus.Active,
                    BatteryPct = 100,
                    LastSeenAt = now
                });
                changed = true;
            }
            else if (string.IsNullOrWhiteSpace(cart.TokenHash))
            {
                cart.TokenHash = tokenHash;
                changed = true;
            }
        }

        if (changed)
        {
            await dbContext.SaveChangesAsync();
            logger.LogInformation("Seeded demo carts CART_01 and CART-01 with configured hardware token.");
        }
    }

    private async Task SeedDemoNfcCustomersAsync(DateTime now)
    {
        const int initialBalanceMinor = 50_000;
        var currency = (configuration["Payments:DefaultCurrency"] ?? "EGP").Trim().ToUpperInvariant();
        var defaultPassword = configuration["DefaultDemoCustomer:Password"] ?? "Customer@123456";

        var demoCustomers = new (string Name, string Email, string NfcUid)[]
        {
            ("Ahmed Mohamed", "ahmed.nfc@sare.com", "04:A2:19:7C"),
            ("Sara Ali", "sara.nfc@sare.com", "04:B8:44:2E"),
            ("Omar Khaled", "omar.nfc@sare.com", "NFC-TEST")
        };

        foreach (var demo in demoCustomers)
        {
            var user = await dbContext.Users.FirstOrDefaultAsync(u => u.NfcUid == demo.NfcUid)
                ?? await userManager.FindByEmailAsync(demo.Email);

            if (user is null)
            {
                user = new User
                {
                    Id = Guid.NewGuid(),
                    Name = demo.Name,
                    Email = demo.Email,
                    UserName = demo.Email,
                    NfcUid = demo.NfcUid,
                    EmailConfirmed = true,
                    IsActive = true,
                    CreatedAt = now
                };

                var createResult = await userManager.CreateAsync(user, defaultPassword);
                if (!createResult.Succeeded)
                {
                    var errors = string.Join(", ", createResult.Errors.Select(e => e.Description));
                    logger.LogWarning("Failed to seed demo NFC customer {NfcUid}: {Errors}", demo.NfcUid, errors);
                    continue;
                }
            }
            else if (string.IsNullOrWhiteSpace(user.NfcUid))
            {
                user.NfcUid = demo.NfcUid;
                await userManager.UpdateAsync(user);
            }

            if (!await userManager.IsInRoleAsync(user, UserRoles.Customer))
            {
                await userManager.AddToRoleAsync(user, UserRoles.Customer);
            }

            var walletExists = await dbContext.UserWallets.AnyAsync(w => w.UserId == user.Id);
            if (!walletExists)
            {
                dbContext.UserWallets.Add(new UserWallet
                {
                    UserId = user.Id,
                    BalanceMinor = initialBalanceMinor,
                    Currency = currency,
                    UpdatedAtUtc = now
                });
                dbContext.WalletLedgerEntries.Add(new WalletLedgerEntry
                {
                    Id = Guid.NewGuid(),
                    UserId = user.Id,
                    EntryType = WalletLedgerEntryType.TopUpCash,
                    AmountDeltaMinor = initialBalanceMinor,
                    BalanceBeforeMinor = 0,
                    BalanceAfterMinor = initialBalanceMinor,
                    IdempotencyKey = $"seed-wallet:{demo.NfcUid}",
                    Notes = "Initial demo wallet balance",
                    CreatedAtUtc = now
                });
                await dbContext.SaveChangesAsync();
            }
        }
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
