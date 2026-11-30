using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SARE.Domain.Cart;
using SARE.Domain.Enums;
using SARE.Domain.Payments;
using SARE.Domain.Users;

namespace SARE.Infrastructure.Persistence.Configurations.Payments;

public sealed class UserWalletConfiguration : IEntityTypeConfiguration<UserWallet>
{
    public void Configure(EntityTypeBuilder<UserWallet> builder)
    {
        builder.ToTable("user_wallets", table =>
        {
            table.HasCheckConstraint("ck_user_wallets_balance", "balance_minor >= 0");
        });

        builder.HasKey(x => x.UserId);
        builder.Property(x => x.UserId).ValueGeneratedNever();
        builder.Property(x => x.Currency).HasMaxLength(3).IsRequired();

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property<uint>("Version").IsRowVersion();
    }
}

public sealed class WalletLedgerEntryConfiguration : IEntityTypeConfiguration<WalletLedgerEntry>
{
    public void Configure(EntityTypeBuilder<WalletLedgerEntry> builder)
    {
        builder.ToTable("wallet_ledger_entries", table =>
        {
            table.HasCheckConstraint("ck_wallet_ledger_entry_type", "entry_type IN ('top_up_cash','top_up_transfer','session_payment','refund','adjustment')");
            table.HasCheckConstraint("ck_wallet_ledger_balances", "balance_before_minor >= 0 AND balance_after_minor >= 0");
        });

        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.EntryType).HasConversion(new SnakeCaseEnumConverter<WalletLedgerEntryType>());
        builder.Property(x => x.IdempotencyKey).HasMaxLength(128).IsRequired();
        builder.Property(x => x.Notes).HasMaxLength(300);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<PaymentTransaction>()
            .WithMany()
            .HasForeignKey(x => x.PaymentTransactionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Session>()
            .WithMany()
            .HasForeignKey(x => x.SessionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.PerformedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => x.IdempotencyKey)
            .IsUnique()
            .HasDatabaseName("ux_wallet_ledger_entries_idempotency_key");

        builder.HasIndex(x => new { x.UserId, x.CreatedAtUtc });
    }
}
