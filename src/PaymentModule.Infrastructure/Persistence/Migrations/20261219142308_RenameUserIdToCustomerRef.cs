using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentModule.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// UserId (uuid) becomes CustomerRef (text, up to 128 characters) on transactions and StoredCards.
    ///
    /// Written by hand: EF scaffolds this as drop-column + add-column, which would delete every
    /// customer link. Here the columns are RENAMED and their type changed in place, so each
    /// existing uuid is kept as its text form ("8f3c...-..."), which is exactly what the main
    /// server already sends as customerRef (Guid.ToString(), lower case).
    /// </summary>
    public partial class RenameUserIdToCustomerRef : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_transactions_user_id",
                table: "transactions");

            migrationBuilder.DropIndex(
                name: "IX_StoredCards_UserId_Provider",
                table: "StoredCards");

            migrationBuilder.DropIndex(
                name: "IX_StoredCards_UserId_SingleDefault",
                table: "StoredCards");

            migrationBuilder.RenameColumn(
                name: "user_id",
                table: "transactions",
                newName: "customer_ref");

            migrationBuilder.RenameColumn(
                name: "UserId",
                table: "StoredCards",
                newName: "CustomerRef");

            // uuid -> text keeps the value: uuid::text is the lower-case, hyphenated form.
            migrationBuilder.Sql(
                @"ALTER TABLE transactions ALTER COLUMN customer_ref TYPE character varying(128) USING customer_ref::text;");

            migrationBuilder.Sql(
                @"ALTER TABLE ""StoredCards"" ALTER COLUMN ""CustomerRef"" TYPE character varying(128) USING ""CustomerRef""::text;");

            migrationBuilder.CreateIndex(
                name: "idx_transactions_customer_ref",
                table: "transactions",
                column: "customer_ref");

            migrationBuilder.CreateIndex(
                name: "IX_StoredCards_CustomerRef_Provider",
                table: "StoredCards",
                columns: new[] { "CustomerRef", "Provider" });

            migrationBuilder.CreateIndex(
                name: "IX_StoredCards_CustomerRef_SingleDefault",
                table: "StoredCards",
                column: "CustomerRef",
                unique: true,
                filter: "\"IsDefault\" AND \"Status\" = 'ACTIVE'");
        }

        /// <summary>
        /// Back to uuid. Fails (and changes nothing) if any customerRef is not a GUID by then,
        /// which is deliberate: those rows cannot be represented in the old schema.
        /// </summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_transactions_customer_ref",
                table: "transactions");

            migrationBuilder.DropIndex(
                name: "IX_StoredCards_CustomerRef_Provider",
                table: "StoredCards");

            migrationBuilder.DropIndex(
                name: "IX_StoredCards_CustomerRef_SingleDefault",
                table: "StoredCards");

            migrationBuilder.Sql(
                @"ALTER TABLE transactions ALTER COLUMN customer_ref TYPE uuid USING customer_ref::uuid;");

            migrationBuilder.Sql(
                @"ALTER TABLE ""StoredCards"" ALTER COLUMN ""CustomerRef"" TYPE uuid USING ""CustomerRef""::uuid;");

            migrationBuilder.RenameColumn(
                name: "customer_ref",
                table: "transactions",
                newName: "user_id");

            migrationBuilder.RenameColumn(
                name: "CustomerRef",
                table: "StoredCards",
                newName: "UserId");

            migrationBuilder.CreateIndex(
                name: "idx_transactions_user_id",
                table: "transactions",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_StoredCards_UserId_Provider",
                table: "StoredCards",
                columns: new[] { "UserId", "Provider" });

            migrationBuilder.CreateIndex(
                name: "IX_StoredCards_UserId_SingleDefault",
                table: "StoredCards",
                column: "UserId",
                unique: true,
                filter: "\"IsDefault\" AND \"Status\" = 'ACTIVE'");
        }
    }
}
