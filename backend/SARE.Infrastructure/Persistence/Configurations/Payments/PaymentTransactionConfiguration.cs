using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SARE.Domain.Cart;
using SARE.Domain.Enums;
using SARE.Domain.Payments;
using SARE.Domain.Users;

namespace SARE.Infrastructure.Persistence.Configurations.Payments;

public sealed class PaymentTransactionConfiguration : IEntityTypeConfiguration<PaymentTransaction>
{
    public void Configure(EntityTypeBuilder<PaymentTransaction> builder)
    {
        builder.ToTable("payment_transactions", table =>
        {
            table.HasCheckConstraint("ck_payment_transactions_purpose", "purpose IN ('session_checkout','wallet_top_up')");
            table.HasCheckConstraint("ck_payment_transactions_status", "status IN ('pending','succeeded','failed','cancelled','expired','needs_review','refunded')");
            table.HasCheckConstraint("ck_payment_transactions_action_type", "action_type IN ('none','qr_url','cashier_code','transfer_instructions')");
            table.HasCheckConstraint("ck_payment_transactions_verification", "verification_source IN ('none','instant','cashier_manual','transfer_auto_match','webhook','mock_simulation')");
            table.HasCheckConstraint("ck_payment_transactions_amount", "amount_minor > 0");
        });

        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Purpose).HasConversion(new SnakeCaseEnumConverter<PaymentPurpose>());
        builder.Property(x => x.Status).HasConversion(new SnakeCaseEnumConverter<PaymentStatus>());
        builder.Property(x => x.ActionType).HasConversion(new SnakeCaseEnumConverter<PaymentActionType>());
        builder.Property(x => x.VerificationSource).HasConversion(new SnakeCaseEnumConverter<PaymentVerificationSource>());

        builder.Property(x => x.PaymentMethodCode).HasMaxLength(64).IsRequired();
        builder.Property(x => x.ProviderKey).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Currency).HasMaxLength(3).IsRequired();
        builder.Property(x => x.IdempotencyKey).HasMaxLength(128).IsRequired();
        builder.Property(x => x.ReferenceCode).HasMaxLength(32);
        builder.Property(x => x.ProviderTransactionId).HasMaxLength(128);
        builder.Property(x => x.ActionPayload).HasMaxLength(2048);
        builder.Property(x => x.SenderIdentifier).HasMaxLength(100);
        builder.Property(x => x.SenderReference).HasMaxLength(100);
        builder.Property(x => x.ReceiptNumber).HasMaxLength(64);
        builder.Property(x => x.SessionVersionSnapshot).HasMaxLength(64);
        builder.Property(x => x.FailureCode).HasMaxLength(64);
        builder.Property(x => x.FailureReason).HasMaxLength(500);
        builder.Property(x => x.ReviewNotes).HasMaxLength(500);

        builder.HasOne<PaymentMethod>()
            .WithMany()
            .HasForeignKey(x => x.PaymentMethodCode)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Session>()
            .WithMany()
            .HasForeignKey(x => x.SessionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.ConfirmedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.ReviewedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => x.IdempotencyKey)
            .IsUnique()
            .HasDatabaseName("ux_payment_transactions_idempotency_key");

        builder.HasIndex(x => x.ReferenceCode)
            .IsUnique()
            .HasDatabaseName("ux_payment_transactions_reference_code")
            .HasFilter("reference_code IS NOT NULL");

        builder.HasIndex(x => x.SessionId)
            .IsUnique()
            .HasDatabaseName("ux_payment_transactions_pending_session")
            .HasFilter("session_id IS NOT NULL AND status = 'pending'");

        builder.HasIndex(x => x.SessionId)
            .IsUnique()
            .HasDatabaseName("ux_payment_transactions_succeeded_session")
            .HasFilter("session_id IS NOT NULL AND status = 'succeeded'");

        builder.HasIndex(x => new { x.ProviderKey, x.Status, x.AmountMinor });
        builder.HasIndex(x => new { x.Status, x.CreatedAtUtc });
        builder.HasIndex(x => x.SessionId);

        builder.Property<uint>("Version").IsRowVersion();
    }
}
