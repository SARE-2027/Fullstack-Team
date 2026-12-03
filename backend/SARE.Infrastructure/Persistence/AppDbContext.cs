using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using SARE.Domain.Catalog;
using SARE.Domain.Cart;
using SARE.Domain.Payments;
using SARE.Domain.Users;
using CartEntity = SARE.Domain.Cart.Cart;

namespace SARE.Infrastructure.Persistence;

public class AppDbContext(DbContextOptions<AppDbContext> options, TimeProvider? timeProvider = null)
    : IdentityDbContext<User, Role, Guid>(options)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductOption> ProductOptions => Set<ProductOption>();
    public DbSet<ProductOptionValue> ProductOptionValues => Set<ProductOptionValue>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<VariantOptionValue> VariantOptionValues => Set<VariantOptionValue>();
    public DbSet<CartEntity> Carts => Set<CartEntity>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<SessionItem> SessionItems => Set<SessionItem>();
    public DbSet<CartMovementItem> CartMovementItems => Set<CartMovementItem>();
    public DbSet<CartMovement> CartMovements => Set<CartMovement>();
    public DbSet<CartEventReceipt> CartEventReceipts => Set<CartEventReceipt>();
    public DbSet<CartBasketAudit> CartBasketAudits => Set<CartBasketAudit>();
    public DbSet<CartBasketAuditItem> CartBasketAuditItems => Set<CartBasketAuditItem>();
    public DbSet<Shelf> Shelves => Set<Shelf>();
    public DbSet<ShelfMovement> ShelfMovements => Set<ShelfMovement>();
    public DbSet<ShelfMovementMatch> ShelfMovementMatches => Set<ShelfMovementMatch>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<PaymentMethod> PaymentMethods => Set<PaymentMethod>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<UserWallet> UserWallets => Set<UserWallet>();
    public DbSet<WalletLedgerEntry> WalletLedgerEntries => Set<WalletLedgerEntry>();
    public DbSet<PaymentWebhookEvent> PaymentWebhookEvents => Set<PaymentWebhookEvent>();

    public override int SaveChanges() => SaveChanges(acceptAllChangesOnSuccess: true);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampTimestamps();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        SaveChangesAsync(acceptAllChangesOnSuccess: true, cancellationToken);

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        StampTimestamps();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private static DateTime TruncateToMicroseconds(DateTime value) => value.AddTicks(-(value.Ticks % 10));

    private void StampTimestamps()
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var nowUs = TruncateToMicroseconds(now);

        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
            {
                continue;
            }

            switch (entry.Entity)
            {
                case Product product:
                {
                    if (entry.State == EntityState.Added)
                    {
                        product.UpdatedAt = nowUs;
                    }
                    else
                    {
                        var previous = TruncateToMicroseconds(
                            entry.OriginalValues.GetValue<DateTime>(nameof(Product.UpdatedAt)));
                        product.UpdatedAt = nowUs > previous ? nowUs : previous.AddTicks(10);
                    }
                    break;
                }
                case ProductVariant variant:
                {
                    if (entry.State == EntityState.Added)
                    {
                        variant.UpdatedAt = nowUs;
                    }
                    else
                    {
                        var previous = TruncateToMicroseconds(
                            entry.OriginalValues.GetValue<DateTime>(nameof(ProductVariant.UpdatedAt)));
                        variant.UpdatedAt = nowUs > previous ? nowUs : previous.AddTicks(10);
                    }
                    break;
                }
                case User user when entry.State == EntityState.Added && user.CreatedAt == default:
                    user.CreatedAt = now;
                    break;
                case RefreshToken refreshToken when entry.State == EntityState.Added && refreshToken.CreatedAtUtc == default:
                    refreshToken.CreatedAtUtc = now;
                    break;
                case Session session:
                    if (entry.State == EntityState.Added)
                    {
                        session.StartedAt = session.StartedAt == default ? nowUs : TruncateToMicroseconds(session.StartedAt);
                        session.LastActivityAt = nowUs;
                    }
                    else
                    {
                        var previous = TruncateToMicroseconds(
                            entry.OriginalValues.GetValue<DateTime>(nameof(Session.LastActivityAt)));
                        session.LastActivityAt = nowUs > previous ? nowUs : previous.AddTicks(10);
                    }
                    if (session.ClosedAt.HasValue)
                    {
                        var closedUs = TruncateToMicroseconds(session.ClosedAt.Value);
                        session.ClosedAt = closedUs < session.StartedAt ? session.StartedAt : closedUs;
                    }
                    break;
                case SessionItem item:
                    if (entry.State == EntityState.Added && item.AddedAt == default)
                        item.AddedAt = now;
                    if (item.RemovedAt.HasValue && item.RemovedAt.Value < item.AddedAt)
                        item.RemovedAt = item.AddedAt;
                    break;
                case CartBasketAudit audit:
                    if (audit.CompletedAtUtc.HasValue && audit.CompletedAtUtc.Value < audit.StartedAtUtc)
                        audit.CompletedAtUtc = audit.StartedAtUtc;
                    break;
                case CartMovementItem observation when entry.State == EntityState.Added && observation.CreatedAt == default:
                    observation.CreatedAt = now;
                    break;
                case ShelfMovement shelfMovement when entry.State == EntityState.Added && shelfMovement.CreatedAt == default:
                    shelfMovement.CreatedAt = now;
                    break;
                case PaymentMethod method:
                    method.UpdatedAtUtc = now;
                    break;
                case PaymentTransaction payment:
                    if (entry.State == EntityState.Added && payment.CreatedAtUtc == default)
                        payment.CreatedAtUtc = now;
                    payment.UpdatedAtUtc = now;
                    break;
                case UserWallet wallet:
                    wallet.UpdatedAtUtc = now;
                    break;
                case WalletLedgerEntry ledger when entry.State == EntityState.Added && ledger.CreatedAtUtc == default:
                    ledger.CreatedAtUtc = now;
                    break;
                case PaymentWebhookEvent webhook when entry.State == EntityState.Added && webhook.ReceivedAtUtc == default:
                    webhook.ReceivedAtUtc = now;
                    break;
            }
        }
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseSnakeCaseNamingConvention();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<User>().ToTable("users");
        modelBuilder.Entity<Role>().ToTable("roles");
        modelBuilder.Entity<IdentityUserRole<Guid>>().ToTable("user_roles");
        modelBuilder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        modelBuilder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        modelBuilder.Entity<IdentityRoleClaim<Guid>>().ToTable("user_role_claims");
        modelBuilder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");
        modelBuilder.Entity<RefreshToken>().ToTable("refresh_tokens");

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
