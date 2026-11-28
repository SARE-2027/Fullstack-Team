using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SARE.Domain.Cart;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Persistence.Configurations.Cart;

public sealed class ShelfMovementConfiguration : IEntityTypeConfiguration<ShelfMovement>
{
    public void Configure(EntityTypeBuilder<ShelfMovement> builder)
    {
        builder.ToTable(table =>
        {
            table.HasCheckConstraint("ck_shelf_movements_type",
                "movement_type IN ('pickup', 'return', 'restock', 'anomaly', 'foreign_object')");
            table.HasCheckConstraint("ck_shelf_movements_resolution_status",
                "resolution_status IN ('pending', 'matched_to_cart', 'returned_to_shelf', 'requires_attention', 'resolved')");
            table.HasCheckConstraint("ck_shelf_movements_weights",
                "weight_before_g >= 0 AND weight_after_g >= 0 AND remaining_quantity >= 0");
            table.HasCheckConstraint("ck_shelf_movements_sequence", "sequence > 0");
            table.HasCheckConstraint("ck_shelf_movements_matched_session",
                "NOT is_matched OR matched_session_id IS NOT NULL");
        });

        builder.Property(movement => movement.Id).ValueGeneratedNever();
        builder.Property(movement => movement.ShelfId).HasMaxLength(32);
        builder.Property(movement => movement.ReasonCode).HasMaxLength(64);
        builder.Property(movement => movement.PayloadHash).HasMaxLength(64);
        builder.Property(movement => movement.CreatedAt).HasDefaultValueSql("now()");
        builder.Property(movement => movement.MovementType).HasConversion(new SnakeCaseEnumConverter<ShelfMovementType>());
        builder.Property(movement => movement.ResolutionStatus).HasConversion(new SnakeCaseEnumConverter<ShelfMovementStatus>());

        builder.HasOne<Shelf>().WithMany().HasForeignKey(movement => movement.ShelfId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ProductVariant>().WithMany().HasForeignKey(movement => movement.VariantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Session>().WithMany().HasForeignKey(movement => movement.MatchedSessionId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<CartMovement>().WithMany().HasForeignKey(movement => movement.MatchedCartMovementId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ShelfMovement>().WithMany().HasForeignKey(movement => movement.CancelledByShelfMovementId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(movement => movement.EventId).IsUnique();
        builder.HasIndex(movement => new { movement.ShelfId, movement.Sequence }).IsUnique();
        builder.HasIndex(movement => new { movement.ShelfId, movement.CreatedAt });
        builder.HasIndex(movement => new { movement.ShelfId, movement.ResolutionStatus, movement.MovementType, movement.CreatedAt })
            .HasDatabaseName("ix_shelf_movements_open_by_shelf")
            .HasFilter("resolution_status IN ('pending', 'requires_attention')");
        builder.HasIndex(movement => new { movement.VariantId, movement.CreatedAt })
            .HasDatabaseName("ix_shelf_movements_open_pickups_by_variant")
            .HasFilter("movement_type = 'pickup' AND resolution_status = 'pending' AND remaining_quantity > 0");
        builder.HasIndex(movement => movement.MatchedSessionId);
        builder.Property<uint>("Version").IsRowVersion();
    }
}
