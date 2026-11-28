using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SARE.Domain.Cart;

namespace SARE.Infrastructure.Persistence.Configurations.Cart;

public sealed class ShelfMovementMatchConfiguration : IEntityTypeConfiguration<ShelfMovementMatch>
{
    public void Configure(EntityTypeBuilder<ShelfMovementMatch> builder)
    {
        builder.ToTable(table =>
        {
            table.HasCheckConstraint("ck_shelf_movement_matches_quantity", "quantity > 0");
        });

        builder.Property(match => match.Id).ValueGeneratedNever();

        builder.HasOne<ShelfMovement>()
            .WithMany(movement => movement.Matches)
            .HasForeignKey(match => match.ShelfMovementId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Session>()
            .WithMany()
            .HasForeignKey(match => match.SessionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<CartMovement>()
            .WithMany()
            .HasForeignKey(match => match.CartMovementId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(match => match.ShelfMovementId);
        builder.HasIndex(match => match.SessionId);
        builder.HasIndex(match => match.CartMovementId);
    }
}
