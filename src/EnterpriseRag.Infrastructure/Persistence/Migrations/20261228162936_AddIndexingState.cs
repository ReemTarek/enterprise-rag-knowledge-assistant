using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseRag.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddIndexingState : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ChunkCount",
            table: "DocumentVersions",
            type: "int",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "IndexConfigurationId",
            table: "DocumentVersions",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "NextAttemptAt",
            table: "DocumentVersions",
            type: "datetime2",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ProcessingAttempts",
            table: "DocumentVersions",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTime>(
            name: "ProcessingStartedAt",
            table: "DocumentVersions",
            type: "datetime2",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "WarningCode",
            table: "DocumentVersions",
            type: "nvarchar(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "IndexedVersionId",
            table: "Documents",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_DocumentVersions_Status_CreatedAt_PendingWork",
            table: "DocumentVersions",
            columns: new[] { "Status", "CreatedAt" },
            filter: "[Status] IN (2, 3, 5)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_DocumentVersions_Status_CreatedAt_PendingWork",
            table: "DocumentVersions");

        migrationBuilder.DropColumn(
            name: "ChunkCount",
            table: "DocumentVersions");

        migrationBuilder.DropColumn(
            name: "IndexConfigurationId",
            table: "DocumentVersions");

        migrationBuilder.DropColumn(
            name: "NextAttemptAt",
            table: "DocumentVersions");

        migrationBuilder.DropColumn(
            name: "ProcessingAttempts",
            table: "DocumentVersions");

        migrationBuilder.DropColumn(
            name: "ProcessingStartedAt",
            table: "DocumentVersions");

        migrationBuilder.DropColumn(
            name: "WarningCode",
            table: "DocumentVersions");

        migrationBuilder.DropColumn(
            name: "IndexedVersionId",
            table: "Documents");
    }
}
