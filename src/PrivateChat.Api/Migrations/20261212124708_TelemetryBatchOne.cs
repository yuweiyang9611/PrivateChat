using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace PrivateChat.Api.Migrations
{
    /// <inheritdoc />
    public partial class TelemetryBatchOne : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "end_absent_ms",
                table: "remote_sessions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "end_missing",
                table: "remote_sessions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "diagnostics",
                table: "call_sessions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "call_participant_archive",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    call_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    replaces_id = table.Column<Guid>(type: "uuid", nullable: true),
                    joined_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    left_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    telemetry = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_call_participant_archive", x => x.id);
                    table.ForeignKey(
                        name: "fk_call_participant_archive_call_sessions_call_id",
                        column: x => x.call_id,
                        principalTable: "call_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "client_events",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    build = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    browser = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    platform = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    code = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    count = table.Column<int>(type: "integer", nullable: false),
                    first_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_client_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_client_events_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_call_participant_archive_call_id_joined_at",
                table: "call_participant_archive",
                columns: new[] { "call_id", "joined_at" });

            migrationBuilder.CreateIndex(
                name: "ix_client_events_last_at",
                table: "client_events",
                column: "last_at");

            migrationBuilder.CreateIndex(
                name: "ix_client_events_user_id_day_build_browser_code",
                table: "client_events",
                columns: new[] { "user_id", "day", "build", "browser", "code" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "call_participant_archive");

            migrationBuilder.DropTable(
                name: "client_events");

            migrationBuilder.DropColumn(
                name: "end_absent_ms",
                table: "remote_sessions");

            migrationBuilder.DropColumn(
                name: "end_missing",
                table: "remote_sessions");

            migrationBuilder.DropColumn(
                name: "diagnostics",
                table: "call_sessions");
        }
    }
}
