using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EnterpriseRag.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class ChatMessageNonCompleteHasNoText : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Text on a Cancelled or Failed row can only be legacy data that must not exist; blank it so the constraint can be added.
        migrationBuilder.Sql("UPDATE ChatMessages SET Content = N'' WHERE Status <> 'Complete' AND Content <> N''");

        migrationBuilder.AddCheckConstraint(
            name: "CK_ChatMessages_NonComplete_HasNoText",
            table: "ChatMessages",
            sql: "[Status] = 'Complete' OR [Content] = N''");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_ChatMessages_NonComplete_HasNoText",
            table: "ChatMessages");
    }
}
