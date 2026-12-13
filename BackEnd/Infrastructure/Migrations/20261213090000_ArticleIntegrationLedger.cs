using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Infrastructure.Migrations;

public partial class ArticleIntegrationLedger : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ArticleIntegrationLinks",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false).Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                BlogId = table.Column<int>(type: "integer", nullable: false),
                ClientId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Resource = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                ExternalId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                IntentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SnapshotHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                RequestHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                DraftKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Revision = table.Column<int>(type: "integer", nullable: false),
                ImportedBlogVersion = table.Column<long>(type: "bigint", nullable: false),
                PublishKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                PublishedUrl = table.Column<string>(type: "character varying(800)", maxLength: 800, nullable: true),
                ExternalApprovalId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                ExternalApproverId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                ApprovalKeyId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                ApprovalSignatureHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                ExternalPolicyRevision = table.Column<int>(type: "integer", nullable: true),
                ApprovalExpiresUnix = table.Column<long>(type: "bigint", nullable: true),
                PublishedUnix = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ArticleIntegrationLinks", x => x.Id);
                table.ForeignKey("FK_ArticleIntegrationLinks_Blogs_BlogId", x => x.BlogId, "Blogs", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex("IX_ArticleIntegrationLinks_BlogId", "ArticleIntegrationLinks", "BlogId", unique: true);
        migrationBuilder.CreateIndex("IX_ArticleIntegrationLinks_ClientId_DraftKey", "ArticleIntegrationLinks", new[] { "ClientId", "DraftKey" }, unique: true);
        migrationBuilder.CreateIndex("IX_ArticleIntegrationLinks_ClientId_PublishKey", "ArticleIntegrationLinks", new[] { "ClientId", "PublishKey" }, unique: true);
        migrationBuilder.CreateIndex("IX_ArticleIntegrationLinks_ClientId_ExternalId_Revision", "ArticleIntegrationLinks", new[] { "ClientId", "ExternalId", "Revision" }, unique: true);
        migrationBuilder.CreateIndex("IX_ArticleIntegrationLinks_ClientId_ExternalApprovalId", "ArticleIntegrationLinks", new[] { "ClientId", "ExternalApprovalId" }, unique: true);
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("ArticleIntegrationLinks");
    }
}
