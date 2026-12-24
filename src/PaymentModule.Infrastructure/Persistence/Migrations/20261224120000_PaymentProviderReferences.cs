using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using PaymentModule.Infrastructure.Persistence.DbContext;

namespace PaymentModule.Infrastructure.Persistence.Migrations;

[DbContext(typeof(SecureDbContext))]
[Migration("20261224120000_PaymentProviderReferences")]
public class PaymentProviderReferences : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.CreateTable("PayPalReceipts", table => new
        {
            Id = table.Column<string>(nullable: false),
            Kind = table.Column<string>(nullable: false),
            ResourceId = table.Column<string>(nullable: false),
            OrderId = table.Column<string>(nullable: true),
            NextAttempt = table.Column<DateTime>(nullable: true),
            Attempts = table.Column<int>(nullable: false)
        }, constraints: table => table.PrimaryKey("PK_PayPalReceipts", x => x.Id));
        migration.CreateIndex("IX_PayPalReceipts_NextAttempt", "PayPalReceipts", "NextAttempt");
        migration.AddColumn<string>("ProviderOrderId", "transactions", nullable: true);
        migration.AddColumn<string>("ApprovalUrl", "transactions", nullable: true);
        migration.AddColumn<string>("SetupReference", "StoredCards", nullable: true);
        migration.CreateIndex("IX_transactions_ProviderOrderId", "transactions", "ProviderOrderId");
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.DropTable("PayPalReceipts");
        migration.DropIndex("IX_transactions_ProviderOrderId", "transactions");
        migration.DropColumn("ProviderOrderId", "transactions");
        migration.DropColumn("ApprovalUrl", "transactions");
        migration.DropColumn("SetupReference", "StoredCards");
    }
}
