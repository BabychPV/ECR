using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ project-window (план 12.12, етап 7, M4; §10.2): дія «не подається» — <c>doc.SheetPeriodWaiver</c> (документ, рядок
    /// складу або весь документ, період або весь рік, причина, хто, коли; скасовувана).
    /// </summary>
    /// <remarks>
    /// ⛔ Жодної зміни поведінки: таблиця порожня, наявні дані (зокрема <c>arc.*</c>) не чіпаються. Down прибирає лише
    /// створене тут (зняття з очікування при відкоті зникають разом із таблицею).
    /// </remarks>
    public partial class PW04SheetPeriodWaiver : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SheetPeriodWaiver",
                schema: "doc",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    DocumentId = table.Column<long>(type: "bigint", nullable: false),
                    DocumentSheetId = table.Column<long>(type: "bigint", nullable: true),
                    PeriodKey = table.Column<int>(type: "int", nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    CreatedByUserId = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    RevokedByUserId = table.Column<int>(type: "int", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SheetPeriodWaiver", x => x.Id);
                    table.CheckConstraint("CK_SheetPeriodWaiver_Period", "PeriodKey IS NULL OR (PeriodKey / 100 BETWEEN 1900 AND 9999 AND PeriodKey % 100 BETWEEN 1 AND 99)");
                    table.CheckConstraint("CK_SheetPeriodWaiver_Reason", "LEN(Reason) > 0");
                    table.CheckConstraint("CK_SheetPeriodWaiver_Revoke", "(RevokedAt IS NULL AND RevokedByUserId IS NULL) OR (RevokedAt IS NOT NULL AND RevokedByUserId IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_SheetPeriodWaiver_CreatedBy",
                        column: x => x.CreatedByUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SheetPeriodWaiver_Document",
                        column: x => x.DocumentId,
                        principalSchema: "doc",
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UQ_SheetPeriodWaiver_Active",
                schema: "doc",
                table: "SheetPeriodWaiver",
                columns: new[] { "DocumentId", "DocumentSheetId", "PeriodKey" },
                unique: true,
                filter: "[RevokedAt] IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SheetPeriodWaiver",
                schema: "doc");
        }
    }
}
