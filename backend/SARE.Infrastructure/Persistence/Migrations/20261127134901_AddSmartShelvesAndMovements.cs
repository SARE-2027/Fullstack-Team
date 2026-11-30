using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SARE.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSmartShelvesAndMovements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "shelf_events");

            migrationBuilder.CreateTable(
                name: "shelves",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    token_hash = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    label = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    variant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    current_weight_g = table.Column<int>(type: "integer", nullable: false),
                    estimated_quantity = table.Column<int>(type: "integer", nullable: false),
                    low_stock_threshold = table.Column<int>(type: "integer", nullable: false),
                    battery_pct = table.Column<short>(type: "smallint", nullable: true),
                    sw_version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    last_seen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_movement_sequence = table.Column<int>(type: "integer", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_shelves", x => x.id);
                    table.CheckConstraint("ck_shelves_battery_pct", "battery_pct IS NULL OR battery_pct BETWEEN 0 AND 100");
                    table.CheckConstraint("ck_shelves_status", "status IN ('active', 'disabled', 'restocking')");
                    table.CheckConstraint("ck_shelves_weights", "current_weight_g >= 0 AND estimated_quantity >= 0 AND low_stock_threshold >= 0 AND last_movement_sequence >= 0");
                    table.ForeignKey(
                        name: "fk_shelves_product_variants_variant_id",
                        column: x => x.variant_id,
                        principalTable: "product_variants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "shelf_movements",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<int>(type: "integer", nullable: false),
                    shelf_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    variant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    weight_before_g = table.Column<int>(type: "integer", nullable: false),
                    weight_after_g = table.Column<int>(type: "integer", nullable: false),
                    weight_delta_g = table.Column<int>(type: "integer", nullable: false),
                    estimated_quantity_delta = table.Column<int>(type: "integer", nullable: false),
                    remaining_quantity = table.Column<int>(type: "integer", nullable: false),
                    movement_type = table.Column<string>(type: "text", nullable: false),
                    resolution_status = table.Column<string>(type: "text", nullable: false),
                    reason_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    is_matched = table.Column<bool>(type: "boolean", nullable: false),
                    matched_session_id = table.Column<Guid>(type: "uuid", nullable: true),
                    matched_cart_movement_id = table.Column<Guid>(type: "uuid", nullable: true),
                    cancelled_by_shelf_movement_id = table.Column<Guid>(type: "uuid", nullable: true),
                    payload_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    resolved_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    occurred_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_shelf_movements", x => x.id);
                    table.CheckConstraint("ck_shelf_movements_matched_session", "NOT is_matched OR matched_session_id IS NOT NULL");
                    table.CheckConstraint("ck_shelf_movements_resolution_status", "resolution_status IN ('pending', 'matched_to_cart', 'returned_to_shelf', 'requires_attention', 'resolved')");
                    table.CheckConstraint("ck_shelf_movements_sequence", "sequence > 0");
                    table.CheckConstraint("ck_shelf_movements_type", "movement_type IN ('pickup', 'return', 'restock', 'anomaly', 'foreign_object')");
                    table.CheckConstraint("ck_shelf_movements_weights", "weight_before_g >= 0 AND weight_after_g >= 0 AND remaining_quantity >= 0");
                    table.ForeignKey(
                        name: "fk_shelf_movements_cart_movements_matched_cart_movement_id",
                        column: x => x.matched_cart_movement_id,
                        principalTable: "cart_movements",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_shelf_movements_product_variants_variant_id",
                        column: x => x.variant_id,
                        principalTable: "product_variants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_shelf_movements_sessions_matched_session_id",
                        column: x => x.matched_session_id,
                        principalTable: "sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_shelf_movements_shelf_movements_cancelled_by_shelf_movement",
                        column: x => x.cancelled_by_shelf_movement_id,
                        principalTable: "shelf_movements",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_shelf_movements_shelves_shelf_id",
                        column: x => x.shelf_id,
                        principalTable: "shelves",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_cancelled_by_shelf_movement_id",
                table: "shelf_movements",
                column: "cancelled_by_shelf_movement_id");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_event_id",
                table: "shelf_movements",
                column: "event_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_matched_cart_movement_id",
                table: "shelf_movements",
                column: "matched_cart_movement_id");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_matched_session_id",
                table: "shelf_movements",
                column: "matched_session_id");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_shelf_id_resolution_status_created_at",
                table: "shelf_movements",
                columns: new[] { "shelf_id", "resolution_status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_shelf_id_sequence",
                table: "shelf_movements",
                columns: new[] { "shelf_id", "sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_shelf_movements_variant_id_resolution_status_created_at",
                table: "shelf_movements",
                columns: new[] { "variant_id", "resolution_status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_shelves_variant_id",
                table: "shelves",
                column: "variant_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "shelf_movements");

            migrationBuilder.DropTable(
                name: "shelves");

            migrationBuilder.CreateTable(
                name: "shelf_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    is_matched = table.Column<bool>(type: "boolean", nullable: false),
                    matched_session_id = table.Column<Guid>(type: "uuid", nullable: true),
                    shelf_id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    variant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    weight_delta_g = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_shelf_events", x => x.id);
                    table.CheckConstraint("ck_shelf_events_matched_session", "NOT is_matched OR matched_session_id IS NOT NULL");
                    table.ForeignKey(
                        name: "fk_shelf_events_product_variants_variant_id",
                        column: x => x.variant_id,
                        principalTable: "product_variants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_shelf_events_sessions_matched_session_id",
                        column: x => x.matched_session_id,
                        principalTable: "sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_shelf_events_created_at",
                table: "shelf_events",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_events_matched_session_id",
                table: "shelf_events",
                column: "matched_session_id");

            migrationBuilder.CreateIndex(
                name: "ix_shelf_events_variant_id",
                table: "shelf_events",
                column: "variant_id");
        }
    }
}
