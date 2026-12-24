using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WV01WaitingCellValue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WaitingCellValue",
                schema: "ext",
                columns: table => new
                {
                    PeriodKey = table.Column<int>(type: "int", nullable: false),
                    TableInstanceId = table.Column<long>(type: "bigint", nullable: false),
                    RowKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ColumnDefId = table.Column<int>(type: "int", nullable: false),
                    Origin = table.Column<byte>(type: "tinyint", nullable: false),
                    DocumentId = table.Column<long>(type: "bigint", nullable: false),
                    TableDefId = table.Column<int>(type: "int", nullable: false),
                    Value = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Reason = table.Column<byte>(type: "tinyint", nullable: false),
                    BlockersJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    SourceEntityId = table.Column<int>(type: "int", nullable: true),
                    MapId = table.Column<int>(type: "int", nullable: true),
                    Since = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    LeftAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    LeftByUserId = table.Column<int>(type: "int", nullable: true),
                    LeftApproved = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    BlockersHash = table.Column<byte[]>(type: "binary(32)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WaitingCellValue", x => new { x.PeriodKey, x.TableInstanceId, x.RowKey, x.ColumnDefId, x.Origin });
                    table.CheckConstraint("CK_WCV_Blockers", "ISJSON(BlockersJson) = 1");
                    table.CheckConstraint("CK_WCV_Hash", "BlockersHash = CAST(HASHBYTES('SHA2_256', BlockersJson) AS binary(32))");
                    table.CheckConstraint("CK_WCV_Kinds", "Origin BETWEEN 1 AND 4 AND Reason BETWEEN 1 AND 5");
                    table.CheckConstraint("CK_WCV_Left", "(LeftAt IS NULL AND LeftByUserId IS NULL) OR (LeftAt IS NOT NULL AND LeftByUserId IS NOT NULL)");
                });

            migrationBuilder.CreateTable(
                name: "WaitingBlockerMonth",
                schema: "ext",
                columns: table => new
                {
                    BlockersHash = table.Column<byte[]>(type: "binary(32)", nullable: false),
                    SheetDefId = table.Column<int>(type: "int", nullable: false),
                    CopyKey = table.Column<long>(type: "bigint", nullable: false),
                    PeriodKey = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WaitingBlockerMonth", x => new { x.BlockersHash, x.SheetDefId, x.CopyKey, x.PeriodKey });
                });

            migrationBuilder.CreateIndex(
                name: "IX_WaitingCellValue_Document",
                schema: "ext",
                table: "WaitingCellValue",
                columns: new[] { "DocumentId", "TableDefId", "PeriodKey" });

            migrationBuilder.CreateIndex(
                name: "IX_WaitingCellValue_Source",
                schema: "ext",
                table: "WaitingCellValue",
                columns: new[] { "SourceEntityId", "MapId" });

            migrationBuilder.CreateIndex(
                name: "IX_WaitingCellValue_Undecided",
                schema: "ext",
                table: "WaitingCellValue",
                columns: new[] { "DocumentId", "BlockersHash" },
                filter: "[LeftAt] IS NULL")
                .Annotation("SqlServer:Include", new[] { "TableDefId", "LastSeenAt", "LeftAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ApprovalState_Document",
                schema: "wf",
                table: "ApprovalState",
                columns: new[] { "DocumentId", "PeriodKey" })
                .Annotation("SqlServer:Include", new[] { "SheetDefId", "SheetCopyId", "Status", "ReopenedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ApprovalState_Document",
                schema: "wf",
                table: "ApprovalState");

            migrationBuilder.DropTable(
                name: "WaitingBlockerMonth",
                schema: "ext");

            migrationBuilder.DropTable(
                name: "WaitingCellValue",
                schema: "ext");
        }
    }
}
