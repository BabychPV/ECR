using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LC01ApprovedLateColumn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ApprovedLateColumn",
                schema: "wf",
                columns: table => new
                {
                    ApprovalStateId = table.Column<long>(type: "bigint", nullable: false),
                    ColumnDefId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApprovedLateColumn", x => new { x.ApprovalStateId, x.ColumnDefId });
                    table.ForeignKey(
                        name: "FK_ApprLateColumn_State",
                        column: x => x.ApprovalStateId,
                        principalSchema: "wf",
                        principalTable: "ApprovalState",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ApprovedLateColumn",
                schema: "wf");
        }
    }
}
