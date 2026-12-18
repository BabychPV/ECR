using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ integ-recalc-coalesce (рішення людини 17.12): <c>itg.DocumentRecalcMark</c> — довговічна позначка «документ × період
    /// треба перерахувати»: правка під час прогону не губиться з процесом (<c>DocumentRecalcMarkSweeper</c>).
    /// </summary>
    /// <remarks>
    /// Нова порожня таблиця — даних міграція не чіпає; відкат (<c>Down</c>) — <c>DROP TABLE</c>. Права служби — наявні
    /// <c>db_datareader</c>/<c>db_datawriter</c>, нових <c>GRANT</c> не треба.
    /// </remarks>
    public partial class RC01DocumentRecalcMark : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DocumentRecalcMark",
                schema: "itg",
                columns: table => new
                {
                    DocumentId = table.Column<long>(type: "bigint", nullable: false),
                    PeriodKey = table.Column<int>(type: "int", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    MarkedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentRecalcMark", x => new { x.DocumentId, x.PeriodKey });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DocumentRecalcMark",
                schema: "itg");
        }
    }
}
