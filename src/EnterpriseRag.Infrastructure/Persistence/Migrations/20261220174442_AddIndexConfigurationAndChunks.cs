using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseRag.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddIndexConfigurationAndChunks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "IndexConfigurations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                EmbeddingModel = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                Dimensions = table.Column<int>(type: "int", nullable: false),
                CollectionName = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                ChunkSize = table.Column<int>(type: "int", nullable: false),
                ChunkOverlap = table.Column<int>(type: "int", nullable: false),
                Status = table.Column<int>(type: "int", nullable: false),
                ActivatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                CreatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                UpdatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IndexConfigurations", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "DocumentChunks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                KnowledgeBaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                DocumentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                VersionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                IndexConfigurationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ChunkIndex = table.Column<int>(type: "int", nullable: false),
                TokenCount = table.Column<int>(type: "int", nullable: false),
                PageStart = table.Column<int>(type: "int", nullable: true),
                PageEnd = table.Column<int>(type: "int", nullable: true),
                Heading = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                TextSha256 = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DocumentChunks", x => x.Id);
                table.ForeignKey(
                    name: "FK_DocumentChunks_DocumentVersions_VersionId",
                    column: x => x.VersionId,
                    principalTable: "DocumentVersions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_DocumentChunks_IndexConfigurations_IndexConfigurationId",
                    column: x => x.IndexConfigurationId,
                    principalTable: "IndexConfigurations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentChunks_DocumentId",
            table: "DocumentChunks",
            column: "DocumentId");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentChunks_IndexConfigurationId",
            table: "DocumentChunks",
            column: "IndexConfigurationId");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentChunks_KnowledgeBaseId_IndexConfigurationId",
            table: "DocumentChunks",
            columns: new[] { "KnowledgeBaseId", "IndexConfigurationId" });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentChunks_VersionId_IndexConfigurationId_ChunkIndex",
            table: "DocumentChunks",
            columns: new[] { "VersionId", "IndexConfigurationId", "ChunkIndex" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_IndexConfigurations_CollectionName",
            table: "IndexConfigurations",
            column: "CollectionName",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "UX_IndexConfigurations_SingleActive",
            table: "IndexConfigurations",
            column: "Status",
            unique: true,
            filter: "[Status] = 1");

        migrationBuilder.CreateIndex(
            name: "UX_IndexConfigurations_SingleBuilding",
            table: "IndexConfigurations",
            column: "Status",
            unique: true,
            filter: "[Status] = 0");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DocumentChunks");

        migrationBuilder.DropTable(
            name: "IndexConfigurations");
    }
}
