using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SH01RecalcOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RecalcOutbox",
                schema: "itg",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Kind = table.Column<string>(type: "varchar(40)", unicode: false, maxLength: 40, nullable: false),
                    DedupKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    PayloadJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    AvailableAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ClaimedUntil = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    Attempts = table.Column<int>(type: "int", nullable: false),
                    LastError = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    DispatchedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecalcOutbox", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RecalcOutbox_Dispatched",
                schema: "itg",
                table: "RecalcOutbox",
                column: "DispatchedAt",
                filter: "[DispatchedAt] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RecalcOutbox_Pending",
                schema: "itg",
                table: "RecalcOutbox",
                columns: new[] { "AvailableAt", "Id" },
                filter: "[DispatchedAt] IS NULL")
                .Annotation("SqlServer:Include", new[] { "ClaimedUntil", "DispatchedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_RecalcOutbox_Dedup",
                schema: "itg",
                table: "RecalcOutbox",
                columns: new[] { "Kind", "DedupKey" },
                unique: true,
                filter: "[DispatchedAt] IS NULL AND [ClaimedUntil] IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RecalcOutbox",
                schema: "itg");
        }
    }
}
