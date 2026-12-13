using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

public partial class ManagedCheckoutPayment : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>("PaymentAttemptId", "CheckoutOperations", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<int>("PaymentId", "CheckoutOperations", type: "integer", nullable: true);
        migrationBuilder.AddColumn<long>("GatewayAmount", "CheckoutOperations", type: "bigint", nullable: true);
        migrationBuilder.AddColumn<string>("GatewayCurrency", "CheckoutOperations", type: "character varying(3)", maxLength: 3, nullable: true);
        migrationBuilder.AddColumn<string>("GatewayMerchantHash", "CheckoutOperations", type: "character varying(64)", maxLength: 64, nullable: true);
        migrationBuilder.AddColumn<string>("GatewayAuthority", "CheckoutOperations", type: "character varying(64)", maxLength: 64, nullable: true);
        migrationBuilder.AddColumn<string>("GatewayReference", "CheckoutOperations", type: "character varying(64)", maxLength: 64, nullable: true);
        migrationBuilder.AddColumn<string>("PaymentState", "CheckoutOperations", type: "character varying(24)", maxLength: 24, nullable: true);
        migrationBuilder.AddColumn<long>("PaymentStartedUnix", "CheckoutOperations", type: "bigint", nullable: true);
        migrationBuilder.AddColumn<long>("PaymentSettledUnix", "CheckoutOperations", type: "bigint", nullable: true);
        migrationBuilder.CreateIndex("IX_CheckoutOperations_PaymentAttemptId", "CheckoutOperations", "PaymentAttemptId", unique: true);
        migrationBuilder.CreateIndex("IX_CheckoutOperations_PaymentId", "CheckoutOperations", "PaymentId", unique: true);
        migrationBuilder.CreateIndex("IX_CheckoutOperations_GatewayMerchantHash_GatewayAuthority", "CheckoutOperations", new[] { "GatewayMerchantHash", "GatewayAuthority" }, unique: true);
        migrationBuilder.CreateIndex("IX_CheckoutOperations_GatewayMerchantHash_GatewayReference", "CheckoutOperations", new[] { "GatewayMerchantHash", "GatewayReference" }, unique: true);
        migrationBuilder.AddForeignKey("FK_CheckoutOperations_Payments_PaymentId", "CheckoutOperations", "PaymentId",
            "Payments", principalColumn: "Id", onDelete: ReferentialAction.Restrict);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey("FK_CheckoutOperations_Payments_PaymentId", "CheckoutOperations");
        migrationBuilder.DropIndex("IX_CheckoutOperations_PaymentAttemptId", "CheckoutOperations");
        migrationBuilder.DropIndex("IX_CheckoutOperations_PaymentId", "CheckoutOperations");
        migrationBuilder.DropIndex("IX_CheckoutOperations_GatewayMerchantHash_GatewayAuthority", "CheckoutOperations");
        migrationBuilder.DropIndex("IX_CheckoutOperations_GatewayMerchantHash_GatewayReference", "CheckoutOperations");
        migrationBuilder.DropColumn("PaymentAttemptId", "CheckoutOperations");
        migrationBuilder.DropColumn("PaymentId", "CheckoutOperations");
        migrationBuilder.DropColumn("GatewayAmount", "CheckoutOperations");
        migrationBuilder.DropColumn("GatewayCurrency", "CheckoutOperations");
        migrationBuilder.DropColumn("GatewayMerchantHash", "CheckoutOperations");
        migrationBuilder.DropColumn("GatewayAuthority", "CheckoutOperations");
        migrationBuilder.DropColumn("GatewayReference", "CheckoutOperations");
        migrationBuilder.DropColumn("PaymentState", "CheckoutOperations");
        migrationBuilder.DropColumn("PaymentStartedUnix", "CheckoutOperations");
        migrationBuilder.DropColumn("PaymentSettledUnix", "CheckoutOperations");
    }
}
