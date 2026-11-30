using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SARE.Domain.Payments;

namespace SARE.Infrastructure.Persistence.Configurations.Payments;

public sealed class PaymentMethodConfiguration : IEntityTypeConfiguration<PaymentMethod>
{
    public void Configure(EntityTypeBuilder<PaymentMethod> builder)
    {
        builder.ToTable("payment_methods", table =>
        {
            table.HasCheckConstraint("ck_payment_methods_expires", "expires_in_seconds BETWEEN 30 AND 86400");
            table.HasCheckConstraint("ck_payment_methods_min_amount", "min_amount_minor IS NULL OR min_amount_minor >= 0");
            table.HasCheckConstraint("ck_payment_methods_max_amount", "max_amount_minor IS NULL OR max_amount_minor > 0");
            table.HasCheckConstraint("ck_payment_methods_bounds", "min_amount_minor IS NULL OR max_amount_minor IS NULL OR min_amount_minor <= max_amount_minor");
        });

        builder.HasKey(x => x.Code);
        builder.Property(x => x.Code).HasMaxLength(64).ValueGeneratedNever();
        builder.Property(x => x.ProviderKey).HasMaxLength(64).IsRequired();
        builder.Property(x => x.NameAr).HasMaxLength(100).IsRequired();
        builder.Property(x => x.NameEn).HasMaxLength(100).IsRequired();
        builder.Property(x => x.DescriptionAr).HasMaxLength(300);
        builder.Property(x => x.DescriptionEn).HasMaxLength(300);
        builder.Property(x => x.IconKey).HasMaxLength(64);
        builder.Property(x => x.UpdatedAtUtc).IsConcurrencyToken();

        builder.HasIndex(x => new { x.IsEnabled, x.SortOrder });
    }
}
