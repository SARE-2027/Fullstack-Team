using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SARE.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentSystem : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_sessions_close_reason",
                table: "sessions");

            migrationBuilder.CreateTable(
                name: "payment_methods",
                columns: table => new
                {
                    code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    provider_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name_ar = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    name_en = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    description_ar = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    description_en = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    icon_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    requires_authenticated_user = table.Column<bool>(type: "boolean", nullable: false),
                    supports_kiosk = table.Column<bool>(type: "boolean", nullable: false),
                    supports_mobile = table.Column<bool>(type: "boolean", nullable: false),
                    supports_wallet_top_up = table.Column<bool>(type: "boolean", nullable: false),
                    min_amount_minor = table.Column<int>(type: "integer", nullable: true),
                    max_amount_minor = table.Column<int>(type: "integer", nullable: true),
                    expires_in_seconds = table.Column<int>(type: "integer", nullable: false),
                    settings_json = table.Column<string>(type: "text", nullable: true),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payment_methods", x => x.code);
                    table.CheckConstraint("ck_payment_methods_bounds", "min_amount_minor IS NULL OR max_amount_minor IS NULL OR min_amount_minor <= max_amount_minor");
                    table.CheckConstraint("ck_payment_methods_expires", "expires_in_seconds BETWEEN 30 AND 86400");
                    table.CheckConstraint("ck_payment_methods_max_amount", "max_amount_minor IS NULL OR max_amount_minor > 0");
                    table.CheckConstraint("ck_payment_methods_min_amount", "min_amount_minor IS NULL OR min_amount_minor >= 0");
                });

            migrationBuilder.CreateTable(
                name: "user_wallets",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    balance_minor = table.Column<long>(type: "bigint", nullable: false),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_wallets", x => x.user_id);
                    table.CheckConstraint("ck_user_wallets_balance", "balance_minor >= 0");
                    table.ForeignKey(
                        name: "fk_user_wallets_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "payment_transactions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    purpose = table.Column<string>(type: "text", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: true),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    payment_method_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    provider_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    amount_minor = table.Column<int>(type: "integer", nullable: false),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    reference_code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    provider_transaction_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    action_type = table.Column<string>(type: "text", nullable: false),
                    action_payload = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    metadata_json = table.Column<string>(type: "text", nullable: true),
                    customer_submitted_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    sender_identifier = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    sender_reference = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    receipt_number = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    session_version_snapshot = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    confirmed_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    verification_source = table.Column<string>(type: "text", nullable: false),
                    failure_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    failure_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    review_notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    reviewed_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    reviewed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    expires_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payment_transactions", x => x.id);
                    table.CheckConstraint("ck_payment_transactions_action_type", "action_type IN ('none','qr_url','cashier_code','transfer_instructions')");
                    table.CheckConstraint("ck_payment_transactions_amount", "amount_minor > 0");
                    table.CheckConstraint("ck_payment_transactions_purpose", "purpose IN ('session_checkout','wallet_top_up')");
                    table.CheckConstraint("ck_payment_transactions_status", "status IN ('pending','succeeded','failed','cancelled','expired','needs_review','refunded')");
                    table.CheckConstraint("ck_payment_transactions_verification", "verification_source IN ('none','instant','cashier_manual','transfer_auto_match','webhook','mock_simulation')");
                    table.ForeignKey(
                        name: "fk_payment_transactions_payment_methods_payment_method_code",
                        column: x => x.payment_method_code,
                        principalTable: "payment_methods",
                        principalColumn: "code",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_payment_transactions_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_payment_transactions_users_confirmed_by_user_id",
                        column: x => x.confirmed_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_payment_transactions_users_reviewed_by_user_id",
                        column: x => x.reviewed_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_payment_transactions_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "payment_webhook_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    external_event_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    payment_transaction_id = table.Column<Guid>(type: "uuid", nullable: true),
                    event_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    signature_valid = table.Column<bool>(type: "boolean", nullable: false),
                    processing_outcome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    payload_json = table.Column<string>(type: "text", nullable: false),
                    received_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    processed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payment_webhook_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_payment_webhook_events_payment_transactions_payment_transac",
                        column: x => x.payment_transaction_id,
                        principalTable: "payment_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "wallet_ledger_entries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    entry_type = table.Column<string>(type: "text", nullable: false),
                    amount_delta_minor = table.Column<long>(type: "bigint", nullable: false),
                    balance_before_minor = table.Column<long>(type: "bigint", nullable: false),
                    balance_after_minor = table.Column<long>(type: "bigint", nullable: false),
                    payment_transaction_id = table.Column<Guid>(type: "uuid", nullable: true),
                    session_id = table.Column<Guid>(type: "uuid", nullable: true),
                    performed_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    idempotency_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    notes = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_wallet_ledger_entries", x => x.id);
                    table.CheckConstraint("ck_wallet_ledger_balances", "balance_before_minor >= 0 AND balance_after_minor >= 0");
                    table.CheckConstraint("ck_wallet_ledger_entry_type", "entry_type IN ('top_up_cash','top_up_transfer','session_payment','refund','adjustment')");
                    table.ForeignKey(
                        name: "fk_wallet_ledger_entries_payment_transactions_payment_transact",
                        column: x => x.payment_transaction_id,
                        principalTable: "payment_transactions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_wallet_ledger_entries_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_wallet_ledger_entries_users_performed_by_user_id",
                        column: x => x.performed_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_wallet_ledger_entries_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_sessions_close_reason",
                table: "sessions",
                sql: "close_reason IS NULL OR close_reason IN ('paid', 'staff_closed', 'abandoned')");

            migrationBuilder.CreateIndex(
                name: "ix_payment_methods_is_enabled_sort_order",
                table: "payment_methods",
                columns: new[] { "is_enabled", "sort_order" });

            migrationBuilder.CreateIndex(
                name: "ix_payment_transactions_confirmed_by_user_id",
                table: "payment_transactions",
                column: "confirmed_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_payment_transactions_payment_method_code",
                table: "payment_transactions",
                column: "payment_method_code");

            migrationBuilder.CreateIndex(
                name: "ix_payment_transactions_provider_key_status_amount_minor",
                table: "payment_transactions",
                columns: new[] { "provider_key", "status", "amount_minor" });

            migrationBuilder.CreateIndex(
                name: "ix_payment_transactions_reviewed_by_user_id",
                table: "payment_transactions",
                column: "reviewed_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_payment_transactions_status_created_at_utc",
                table: "payment_transactions",
                columns: new[] { "status", "created_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_payment_transactions_user_id",
                table: "payment_transactions",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ux_payment_transactions_idempotency_key",
                table: "payment_transactions",
                column: "idempotency_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_payment_transactions_reference_code",
                table: "payment_transactions",
                column: "reference_code",
                unique: true,
                filter: "reference_code IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_payment_transactions_succeeded_session",
                table: "payment_transactions",
                column: "session_id",
                unique: true,
                filter: "session_id IS NOT NULL AND status = 'succeeded'");

            migrationBuilder.CreateIndex(
                name: "ix_payment_webhook_events_payment_transaction_id",
                table: "payment_webhook_events",
                column: "payment_transaction_id");

            migrationBuilder.CreateIndex(
                name: "ux_payment_webhook_events_provider_event",
                table: "payment_webhook_events",
                columns: new[] { "provider_key", "external_event_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_wallet_ledger_entries_payment_transaction_id",
                table: "wallet_ledger_entries",
                column: "payment_transaction_id");

            migrationBuilder.CreateIndex(
                name: "ix_wallet_ledger_entries_performed_by_user_id",
                table: "wallet_ledger_entries",
                column: "performed_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_wallet_ledger_entries_session_id",
                table: "wallet_ledger_entries",
                column: "session_id");

            migrationBuilder.CreateIndex(
                name: "ix_wallet_ledger_entries_user_id_created_at_utc",
                table: "wallet_ledger_entries",
                columns: new[] { "user_id", "created_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ux_wallet_ledger_entries_idempotency_key",
                table: "wallet_ledger_entries",
                column: "idempotency_key",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "payment_webhook_events");

            migrationBuilder.DropTable(
                name: "user_wallets");

            migrationBuilder.DropTable(
                name: "wallet_ledger_entries");

            migrationBuilder.DropTable(
                name: "payment_transactions");

            migrationBuilder.DropTable(
                name: "payment_methods");

            migrationBuilder.DropCheckConstraint(
                name: "ck_sessions_close_reason",
                table: "sessions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_sessions_close_reason",
                table: "sessions",
                sql: "close_reason IS NULL OR close_reason IN ('staff_closed', 'abandoned')");
        }
    }
}
