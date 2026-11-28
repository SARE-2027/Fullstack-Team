using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SARE.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HardenSmartShelves : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_shelf_movements_shelf_id_resolution_status_created_at",
                table: "shelf_movements");

            migrationBuilder.DropIndex(
                name: "ix_shelf_movements_variant_id_resolution_status_created_at",
                table: "shelf_movements");

            migrationBuilder.AddColumn<bool>(
                name: "low_battery_alert_active",
                table: "shelves",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "low_stock_alert_active",
                table: "shelves",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                table: "shelf_movements",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            migrationBuilder.CreateTable(
                name: "shelf_movement_matches",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    shelf_movement_id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    cart_movement_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<int>(type: "integer", nullable: false),
                    matched_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_shelf_movement_matches", x => x.id);
                    table.CheckConstraint("ck_shelf_movement_matches_quantity", "quantity > 0");
                    table.ForeignKey(
                        name: "fk_shelf_movement_matches_cart_movements_cart_movement_id",
                        column: x => x.cart_movement_id,
                        principalTable: "cart_movements",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_shelf_movement_matches_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_shelf_movement_matches_shelf_movements_shelf_movement_id",
                        column: x => x.shelf_movement_id,
                        principalTable: "shelf_movements",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_open_by_shelf",
                table: "shelf_movements",
                columns: new[] { "shelf_id", "resolution_status", "movement_type", "created_at" },
                filter: "resolution_status IN ('pending', 'requires_attention')");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_open_pickups_by_variant",
                table: "shelf_movements",
                columns: new[] { "variant_id", "created_at" },
                filter: "movement_type = 'pickup' AND resolution_status = 'pending' AND remaining_quantity > 0");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_shelf_id_created_at",
                table: "shelf_movements",
                columns: new[] { "shelf_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movement_matches_cart_movement_id",
                table: "shelf_movement_matches",
                column: "cart_movement_id");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movement_matches_session_id",
                table: "shelf_movement_matches",
                column: "session_id");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movement_matches_shelf_movement_id",
                table: "shelf_movement_matches",
                column: "shelf_movement_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "shelf_movement_matches");

            migrationBuilder.DropIndex(
                name: "ix_shelf_movements_open_by_shelf",
                table: "shelf_movements");

            migrationBuilder.DropIndex(
                name: "ix_shelf_movements_open_pickups_by_variant",
                table: "shelf_movements");

            migrationBuilder.DropIndex(
                name: "ix_shelf_movements_shelf_id_created_at",
                table: "shelf_movements");

            migrationBuilder.DropColumn(
                name: "low_battery_alert_active",
                table: "shelves");

            migrationBuilder.DropColumn(
                name: "low_stock_alert_active",
                table: "shelves");

            migrationBuilder.DropColumn(
                name: "xmin",
                table: "shelf_movements");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_shelf_id_resolution_status_created_at",
                table: "shelf_movements",
                columns: new[] { "shelf_id", "resolution_status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_variant_id_resolution_status_created_at",
                table: "shelf_movements",
                columns: new[] { "variant_id", "resolution_status", "created_at" });
        }
    }
}
