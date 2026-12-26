using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiflow.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class NodeProtocolV2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Nobody approves a request any more, and an approved node has no server key: it has to connect again.
            migrationBuilder.Sql("DELETE FROM Nodes WHERE Status = 'pending'");
            migrationBuilder.Sql("UPDATE Nodes SET Status = 'outdated' WHERE Status = 'approved'");

            migrationBuilder.DropTable(
                name: "Tokens");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Tokens",
                columns: table => new
                {
                    Hash = table.Column<string>(type: "TEXT", nullable: false),
                    NodeId = table.Column<string>(type: "TEXT", maxLength: 43, nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Tokens", x => x.Hash);
                    table.ForeignKey(
                        name: "FK_Tokens_Nodes_NodeId",
                        column: x => x.NodeId,
                        principalTable: "Nodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Tokens_NodeId",
                table: "Tokens",
                column: "NodeId");
        }
    }
}
