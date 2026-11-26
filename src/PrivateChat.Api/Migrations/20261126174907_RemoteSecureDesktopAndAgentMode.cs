using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrivateChat.Api.Migrations
{
    /// <inheritdoc />
    public partial class RemoteSecureDesktopAndAgentMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "allow_uac",
                table: "remote_sessions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "secure_desktop_level",
                table: "remote_sessions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "secure_summary",
                table: "remote_sessions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "agent_mode",
                table: "devices",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "agent_secure_ceiling",
                table: "devices",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "secure_desktop_level",
                table: "devices",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "allow_uac",
                table: "remote_sessions");

            migrationBuilder.DropColumn(
                name: "secure_desktop_level",
                table: "remote_sessions");

            migrationBuilder.DropColumn(
                name: "secure_summary",
                table: "remote_sessions");

            migrationBuilder.DropColumn(
                name: "agent_mode",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "agent_secure_ceiling",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "secure_desktop_level",
                table: "devices");
        }
    }
}
