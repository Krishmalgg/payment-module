using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentModule.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStoredCardDefaultAndDeletion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                table: "StoredCards",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDefault",
                table: "StoredCards",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplacedByCardId",
                table: "StoredCards",
                type: "uuid",
                nullable: true);

            // Cards saved before this migration have no default. Give each user with ACTIVE cards
            // one: their newest card, the same rule used when a default card is deleted.
            migrationBuilder.Sql(@"
UPDATE ""StoredCards"" AS s
SET ""IsDefault"" = TRUE
FROM (
    SELECT DISTINCT ON (""UserId"") ""Id""
    FROM ""StoredCards""
    WHERE ""Status"" = 'ACTIVE'
    ORDER BY ""UserId"", ""CreatedAt"" DESC
) AS newest
WHERE s.""Id"" = newest.""Id"";");

            migrationBuilder.CreateIndex(
                name: "IX_StoredCards_OrderId",
                table: "StoredCards",
                column: "OrderId");

            migrationBuilder.CreateIndex(
                name: "IX_StoredCards_ReplacedByCardId",
                table: "StoredCards",
                column: "ReplacedByCardId");

            migrationBuilder.CreateIndex(
                name: "IX_StoredCards_UserId_SingleDefault",
                table: "StoredCards",
                column: "UserId",
                unique: true,
                filter: "\"IsDefault\" AND \"Status\" = 'ACTIVE'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StoredCards_OrderId",
                table: "StoredCards");

            migrationBuilder.DropIndex(
                name: "IX_StoredCards_ReplacedByCardId",
                table: "StoredCards");

            migrationBuilder.DropIndex(
                name: "IX_StoredCards_UserId_SingleDefault",
                table: "StoredCards");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "StoredCards");

            migrationBuilder.DropColumn(
                name: "IsDefault",
                table: "StoredCards");

            migrationBuilder.DropColumn(
                name: "ReplacedByCardId",
                table: "StoredCards");
        }
    }
}
