using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SARE.Domain.Cart;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Persistence.Configurations.Cart;

public sealed class ShelfConfiguration : IEntityTypeConfiguration<Shelf>
{
    public void Configure(EntityTypeBuilder<Shelf> builder)
    {
        builder.ToTable(table =>
        {
            table.HasCheckConstraint("ck_shelves_status", "status IN ('active', 'disabled', 'restocking')");
            table.HasCheckConstraint("ck_shelves_battery_pct", "battery_pct IS NULL OR battery_pct BETWEEN 0 AND 100");
            table.HasCheckConstraint("ck_shelves_weights",
                "current_weight_g >= 0 AND estimated_quantity >= 0 AND low_stock_threshold >= 0 AND last_movement_sequence >= 0");
        });

        builder.Property(shelf => shelf.Id).HasMaxLength(32);
        builder.Property(shelf => shelf.TokenHash).HasMaxLength(256);
        builder.Property(shelf => shelf.Label).HasMaxLength(64);
        builder.Property(shelf => shelf.SwVersion).HasMaxLength(32);
        builder.Property(shelf => shelf.Status).HasConversion(new SnakeCaseEnumConverter<ShelfStatus>());

        builder.HasOne<ProductVariant>()
            .WithMany()
            .HasForeignKey(shelf => shelf.VariantId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(shelf => shelf.VariantId);
        builder.Property<uint>("Version").IsRowVersion();
    }
}
