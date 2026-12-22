using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentModule.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // This is the first migration in the current chain. Older installations
            // already had these tables when it was applied.
            migrationBuilder.Sql("""
                CREATE TABLE IF NOT EXISTS "OutboxMessages" (
                    "Id" uuid NOT NULL CONSTRAINT "PK_OutboxMessages" PRIMARY KEY,
                    "Error" text,
                    "OccurredAt" timestamp with time zone NOT NULL,
                    "Payload" text NOT NULL,
                    "ProcessedAt" timestamp with time zone,
                    "RetryCount" integer NOT NULL,
                    "Type" character varying(255) NOT NULL
                );

                CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_ProcessedAt_OccurredAt"
                    ON "OutboxMessages" ("ProcessedAt", "OccurredAt");

                CREATE TABLE IF NOT EXISTS "IdempotencyRecords" (
                    "Key" character varying(255) NOT NULL CONSTRAINT "PK_IdempotencyRecords" PRIMARY KEY,
                    "CreatedAt" timestamp with time zone NOT NULL,
                    "ExpiresAt" timestamp with time zone NOT NULL,
                    "RequestHash" character varying(64) NOT NULL,
                    "Response" text NOT NULL
                );

                CREATE INDEX IF NOT EXISTS "IX_IdempotencyRecords_ExpiresAt"
                    ON "IdempotencyRecords" ("ExpiresAt");

                CREATE TABLE IF NOT EXISTS transactions (
                    id uuid NOT NULL CONSTRAINT "PK_transactions" PRIMARY KEY,
                    amount decimal(10,2) NOT NULL,
                    completed_at timestamp with time zone,
                    created_at timestamp with time zone NOT NULL,
                    currency character varying(3) NOT NULL DEFAULT 'LKR',
                    email character varying(255),
                    full_name character varying(255) NOT NULL,
                    order_id character varying(50) NOT NULL,
                    provider character varying(20) NOT NULL,
                    provider_ref_id character varying(100),
                    status character varying(20) NOT NULL DEFAULT 'PENDING',
                    updated_at timestamp with time zone,
                    user_id uuid NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_transactions_order_id ON transactions (order_id);
                CREATE INDEX IF NOT EXISTS idx_transactions_user_id ON transactions (user_id);
                """);

            migrationBuilder.AddColumn<int>(
                name: "Status",
                table: "OutboxMessages",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Status",
                table: "OutboxMessages");
        }
    }
}
