using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SARE.Domain.Payments;

namespace SARE.Infrastructure.Persistence.Configurations.Payments;

public sealed class PaymentWebhookEventConfiguration : IEntityTypeConfiguration<PaymentWebhookEvent>
{
    public void Configure(EntityTypeBuilder<PaymentWebhookEvent> builder)
    {
        builder.ToTable("payment_webhook_events");

        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.ProviderKey).HasMaxLength(64).IsRequired();
        builder.Property(x => x.ExternalEventId).HasMaxLength(128).IsRequired();
        builder.Property(x => x.EventType).HasMaxLength(64).IsRequired();
        builder.Property(x => x.ProcessingOutcome).HasMaxLength(64).IsRequired();
        builder.Property(x => x.PayloadJson).IsRequired();

        builder.HasOne<PaymentTransaction>()
            .WithMany()
            .HasForeignKey(x => x.PaymentTransactionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => new { x.ProviderKey, x.ExternalEventId })
            .IsUnique()
            .HasDatabaseName("ux_payment_webhook_events_provider_event");
    }
}
