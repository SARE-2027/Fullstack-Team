using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SARE.Domain.Cart;
using SARE.Domain.Enums;
using SARE.Domain.Users;
using CartEntity = SARE.Domain.Cart.Cart;

namespace SARE.Infrastructure.Persistence.Configurations.Cart;

public sealed class SessionConfiguration : IEntityTypeConfiguration<Session>
{
    public void Configure(EntityTypeBuilder<Session> builder)
    {
        builder.ToTable(table =>
        {
            table.HasCheckConstraint("ck_sessions_status", "status IN ('open', 'closed', 'abandoned')");
            table.HasCheckConstraint("ck_sessions_close_reason", "close_reason IS NULL OR close_reason IN ('paid', 'staff_closed', 'abandoned')");
            table.HasCheckConstraint("ck_sessions_total_minor", "total_minor >= 0");
            table.HasCheckConstraint("ck_sessions_closed_at", "closed_at IS NULL OR closed_at >= started_at");
            table.HasCheckConstraint("ck_sessions_movement_sequence", "last_movement_sequence >= 0");
            table.HasCheckConstraint("ck_sessions_basket_weight", "basket_weight_g IS NULL OR basket_weight_g >= 0");
            table.HasCheckConstraint("ck_sessions_pending_weight", "pending_weight_g >= 0 AND pending_weight_uncertainty_g BETWEEN 0 AND 1000000");
            table.HasCheckConstraint("ck_sessions_basket_state", "basket_state IN ('verified','pending','needs_staff','auditing')");
        });

        builder.Property(session => session.CartId).HasMaxLength(32);
        builder.Property(session => session.StaffRequestReason).HasMaxLength(200);
        builder.Property(session => session.StartedAt).HasDefaultValueSql("now()");
        builder.Property(session => session.LastActivityAt).HasDefaultValueSql("now()");
        builder.Property(session => session.PendingWeightG).HasDefaultValue(0);
        builder.Property(session => session.BasketState).HasConversion(new SnakeCaseEnumConverter<BasketState>())
            .HasDefaultValue(BasketState.Verified);

        builder.Property(session => session.Status)
            .HasConversion(new SnakeCaseEnumConverter<SessionStatus>());
        builder.Property(session => session.CloseReason)
            .HasConversion(new SnakeCaseEnumConverter<CloseReason>());

        builder.HasOne<CartEntity>()
            .WithMany()
            .HasForeignKey(session => session.CartId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(session => session.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(session => session.ClosedBy)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(session => session.CartId);
        // Closed sessions remain in history; only an open session occupies the cart.
        builder.HasIndex(session => session.CartId, "ux_sessions_open_cart")
            .IsUnique()
            .HasDatabaseName("ux_sessions_open_cart")
            .HasFilter("status = 'open'");
        builder.HasIndex(session => session.UserId);
        builder.HasIndex(session => session.Status);

        builder.Property<uint>("Version").IsRowVersion();
    }
}
