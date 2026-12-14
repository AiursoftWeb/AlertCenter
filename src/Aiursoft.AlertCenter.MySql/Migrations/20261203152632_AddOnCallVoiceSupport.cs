using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.AlertCenter.MySql.Migrations
{
    /// <inheritdoc />
    public partial class AddOnCallVoiceSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Voice",
                table: "SeverityRules",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "VoiceNotificationsEnabled",
                table: "OnCallGroups",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.UpdateData(
                table: "SeverityRules",
                keyColumn: "Level",
                keyValue: "sev0",
                column: "Voice",
                value: true);

            migrationBuilder.UpdateData(
                table: "SeverityRules",
                keyColumn: "Level",
                keyValue: "sev1",
                column: "Voice",
                value: true);

            migrationBuilder.UpdateData(
                table: "SeverityRules",
                keyColumn: "Level",
                keyValue: "sev2",
                column: "Voice",
                value: false);

            migrationBuilder.UpdateData(
                table: "SeverityRules",
                keyColumn: "Level",
                keyValue: "sev3",
                column: "Voice",
                value: false);

            migrationBuilder.UpdateData(
                table: "SeverityRules",
                keyColumn: "Level",
                keyValue: "sev4",
                column: "Voice",
                value: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Voice",
                table: "SeverityRules");

            migrationBuilder.DropColumn(
                name: "VoiceNotificationsEnabled",
                table: "OnCallGroups");
        }
    }
}
