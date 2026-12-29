using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseRag.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class WidenActiveHashIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_DocumentVersions_KnowledgeBaseId_Sha256",
            table: "DocumentVersions");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentVersions_KnowledgeBaseId_Sha256",
            table: "DocumentVersions",
            columns: new[] { "KnowledgeBaseId", "Sha256" },
            unique: true,
            filter: "[Status] IN (2, 3, 4) AND [Sha256] IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_DocumentVersions_KnowledgeBaseId_Sha256",
            table: "DocumentVersions");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentVersions_KnowledgeBaseId_Sha256",
            table: "DocumentVersions",
            columns: new[] { "KnowledgeBaseId", "Sha256" },
            unique: true,
            filter: "[Status] = 2 AND [Sha256] IS NOT NULL");
    }
}
