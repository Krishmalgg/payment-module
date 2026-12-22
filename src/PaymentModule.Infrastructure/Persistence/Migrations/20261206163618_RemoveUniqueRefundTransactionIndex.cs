using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentModule.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveUniqueRefundTransactionIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_refunds_transaction_id",
                table: "refunds");

            migrationBuilder.CreateIndex(
                name: "idx_refunds_transaction_id",
                table: "refunds",
                column: "transaction_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_refunds_transaction_id",
                table: "refunds");

            migrationBuilder.CreateIndex(
                name: "idx_refunds_transaction_id",
                table: "refunds",
                column: "transaction_id",
                unique: true);
        }
    }
}
