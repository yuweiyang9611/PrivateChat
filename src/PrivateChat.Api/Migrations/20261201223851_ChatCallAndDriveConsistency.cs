using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrivateChat.Api.Migrations
{
    /// <inheritdoc />
    public partial class ChatCallAndDriveConsistency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<List<Guid>>(
                name: "declined_user_ids",
                table: "call_sessions",
                type: "uuid[]",
                nullable: false,
                defaultValueSql: "'{}'");

            migrationBuilder.AddColumn<bool>(
                name: "room_cleared",
                table: "call_participants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "drive_file_registrations",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    node_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_hash = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_drive_file_registrations", x => new { x.user_id, x.request_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_messages_recalled_id",
                table: "messages",
                column: "id",
                filter: "deleted_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "drive_file_registrations");

            migrationBuilder.DropIndex(
                name: "ix_messages_recalled_id",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "declined_user_ids",
                table: "call_sessions");

            migrationBuilder.DropColumn(
                name: "room_cleared",
                table: "call_participants");
        }
    }
}
