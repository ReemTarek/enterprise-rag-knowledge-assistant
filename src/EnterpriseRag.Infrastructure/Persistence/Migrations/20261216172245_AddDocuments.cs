using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseRag.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddDocuments : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Documents",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                KnowledgeBaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Title = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                CurrentVersionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                NextVersionNumber = table.Column<int>(type: "int", nullable: false),
                RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                CreatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                UpdatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                IsDeleted = table.Column<bool>(type: "bit", nullable: false),
                DeletedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Documents", x => x.Id);
                table.ForeignKey(
                    name: "FK_Documents_KnowledgeBases_KnowledgeBaseId",
                    column: x => x.KnowledgeBaseId,
                    principalTable: "KnowledgeBases",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "DocumentVersions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                DocumentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                KnowledgeBaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                VersionNumber = table.Column<int>(type: "int", nullable: false),
                OriginalFileName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                FileType = table.Column<int>(type: "int", nullable: false),
                ContentType = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                StorageKey = table.Column<string>(type: "nvarchar(512)", maxLength: 512, nullable: false),
                Sha256 = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: true),
                SizeBytes = table.Column<long>(type: "bigint", nullable: true),
                Status = table.Column<int>(type: "int", nullable: false),
                ErrorCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                CreatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                UpdatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DocumentVersions", x => x.Id);
                table.ForeignKey(
                    name: "FK_DocumentVersions_Documents_DocumentId",
                    column: x => x.DocumentId,
                    principalTable: "Documents",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Documents_KnowledgeBaseId_IsDeleted_UpdatedAt",
            table: "Documents",
            columns: new[] { "KnowledgeBaseId", "IsDeleted", "UpdatedAt" },
            descending: new[] { false, false, true });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentVersions_DocumentId_VersionNumber",
            table: "DocumentVersions",
            columns: new[] { "DocumentId", "VersionNumber" },
            unique: true);

        // Duplicate-content backstop: one Uploaded (Status 2) version per (KB, SHA-256). Phase 4 must extend the filter to
        // every status that keeps the content active (e.g. [Status] IN (2, 3, 4)) in a new migration.
        migrationBuilder.CreateIndex(
            name: "IX_DocumentVersions_KnowledgeBaseId_Sha256",
            table: "DocumentVersions",
            columns: new[] { "KnowledgeBaseId", "Sha256" },
            unique: true,
            filter: "[Status] = 2 AND [Sha256] IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DocumentVersions");

        migrationBuilder.DropTable(
            name: "Documents");
    }
}
