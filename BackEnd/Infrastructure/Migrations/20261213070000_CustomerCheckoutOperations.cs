using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

public partial class CustomerCheckoutOperations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CheckoutOperations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                IdempotencyKey = table.Column<Guid>(type: "uuid", nullable: false),
                CustomerId = table.Column<int>(type: "integer", nullable: false),
                ClientId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                GrantId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                Resource = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                RequestHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                QuoteRevision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                CartRevision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                AddressId = table.Column<int>(type: "integer", nullable: false),
                ShippingMethodId = table.Column<int>(type: "integer", nullable: false),
                PaymentMethodId = table.Column<int>(type: "integer", nullable: false),
                CouponId = table.Column<int>(type: "integer", nullable: true),
                QuoteJson = table.Column<string>(type: "text", nullable: false),
                State = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                CreatedUnix = table.Column<long>(type: "bigint", nullable: false),
                ApprovalExpiresUnix = table.Column<long>(type: "bigint", nullable: false),
                DecidedUnix = table.Column<long>(type: "bigint", nullable: true),
                OrderId = table.Column<int>(type: "integer", nullable: true),
                ReservationExpiresUnix = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CheckoutOperations", x => x.Id);
                table.ForeignKey("FK_CheckoutOperations_Orders_OrderId", x => x.OrderId, "Orders", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex("IX_CheckoutOperations_CustomerId_ClientId_IdempotencyKey", "CheckoutOperations",
            new[] { "CustomerId", "ClientId", "IdempotencyKey" }, unique: true);
        migrationBuilder.CreateIndex("IX_CheckoutOperations_OrderId", "CheckoutOperations", "OrderId", unique: true);
        migrationBuilder.CreateIndex("IX_CheckoutOperations_State_ReservationExpiresUnix", "CheckoutOperations", new[] { "State", "ReservationExpiresUnix" });
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("CheckoutOperations");
}
