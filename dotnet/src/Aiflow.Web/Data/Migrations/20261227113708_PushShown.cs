using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiflow.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class PushShown : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // the older messages that took a notification away: the service worker does not know them any more
            migrationBuilder.Sql("DELETE FROM \"PushMessages\" WHERE \"Payload\" LIKE '{\"v\":1,\"close\":%';");

            migrationBuilder.AddColumn<bool>(
                name: "Quiet",
                table: "PushMessages",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Tag",
                table: "PushMessages",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "PushShown",
                columns: table => new
                {
                    DeviceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Tag = table.Column<string>(type: "TEXT", nullable: false),
                    NodeId = table.Column<string>(type: "TEXT", maxLength: 43, nullable: true),
                    Project = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Task = table.Column<string>(type: "TEXT", nullable: true),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Body = table.Column<string>(type: "TEXT", nullable: false),
                    Url = table.Column<string>(type: "TEXT", nullable: false),
                    Shown = table.Column<bool>(type: "INTEGER", nullable: false),
                    Waited = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PushShown", x => new { x.DeviceId, x.Tag });
                    table.ForeignKey(
                        name: "FK_PushShown_PushDevices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "PushDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PushShown_NodeId",
                table: "PushShown",
                column: "NodeId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PushShown");

            migrationBuilder.DropColumn(
                name: "Quiet",
                table: "PushMessages");

            migrationBuilder.DropColumn(
                name: "Tag",
                table: "PushMessages");
        }
    }
}
