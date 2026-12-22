using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentModule.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStoredCardProvider : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Provider",
                table: "StoredCards",
                type: "character varying(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "");

            // Every card saved before this migration was issued by PayHere, the only real
            // gateway so far. Without this they would have an empty provider and could not be charged.
            migrationBuilder.Sql(@"UPDATE ""StoredCards"" SET ""Provider"" = 'payhere' WHERE ""Provider"" = '';");

            migrationBuilder.CreateIndex(
                name: "IX_StoredCards_UserId_Provider",
                table: "StoredCards",
                columns: new[] { "UserId", "Provider" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_StoredCards_UserId_Provider",
                table: "StoredCards");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "StoredCards");
        }
    }
}
