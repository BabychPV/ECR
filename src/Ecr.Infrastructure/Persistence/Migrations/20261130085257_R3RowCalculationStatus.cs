using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class R3RowCalculationStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CalculationRowStatus",
                schema: "calc",
                columns: table => new
                {
                    CalculationRunId = table.Column<long>(type: "bigint", nullable: false),
                    TableInstanceId = table.Column<long>(type: "bigint", nullable: false),
                    RowKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    MethodologyId = table.Column<int>(type: "int", nullable: false),
                    DocumentId = table.Column<long>(type: "bigint", nullable: false),
                    PeriodKey = table.Column<int>(type: "int", nullable: false),
                    Reason = table.Column<byte>(type: "tinyint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalculationRowStatus", x => new { x.CalculationRunId, x.TableInstanceId, x.RowKey, x.MethodologyId });
                    table.ForeignKey(
                        name: "FK_CRowStatus_Run",
                        column: x => x.CalculationRunId,
                        principalSchema: "calc",
                        principalTable: "CalculationRun",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CalculationRowStatus",
                schema: "calc");
        }
    }
}
