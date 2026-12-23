using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class R4_ApprovedMonthContent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ApprovedBindingSetId",
                schema: "wf",
                table: "ApprovalState",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ApprovedRowMark",
                schema: "wf",
                table: "ApprovalState",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ApprovedBindingSet",
                schema: "cfg",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    SheetDefId = table.Column<int>(type: "int", nullable: false),
                    ContentHash = table.Column<byte[]>(type: "binary(32)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApprovedBindingSet", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ApprovedBindingSetItem",
                schema: "cfg",
                columns: table => new
                {
                    SetId = table.Column<int>(type: "int", nullable: false),
                    BindingId = table.Column<int>(type: "int", nullable: false),
                    TableDefId = table.Column<int>(type: "int", nullable: false),
                    ColumnDefId = table.Column<int>(type: "int", nullable: false),
                    MethodologyId = table.Column<int>(type: "int", nullable: false),
                    OutputCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MatchJson = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApprovedBindingSetItem", x => new { x.SetId, x.BindingId });
                    table.ForeignKey(
                        name: "FK_ApprovedBindingSetItem_Set",
                        column: x => x.SetId,
                        principalSchema: "cfg",
                        principalTable: "ApprovedBindingSet",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ApprovedBindingSetItem_Table",
                schema: "cfg",
                table: "ApprovedBindingSetItem",
                columns: new[] { "TableDefId", "SetId" })
                .Annotation("SqlServer:Include", new[] { "ColumnDefId", "MethodologyId", "OutputCode", "MatchJson" });

            migrationBuilder.CreateIndex(
                name: "UQ_ApprovedBindingSet",
                schema: "cfg",
                table: "ApprovedBindingSet",
                columns: new[] { "SheetDefId", "ContentHash" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_ApprState_BindingSet",
                schema: "wf",
                table: "ApprovalState",
                column: "ApprovedBindingSetId",
                principalSchema: "cfg",
                principalTable: "ApprovedBindingSet",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.CreateIndex(
                name: "IX_CalculationBinding_Table",
                schema: "cfg",
                table: "CalculationBinding",
                column: "TableDefId")
                .Annotation("SqlServer:Include", new[] { "IsActive", "ColumnDefId", "MethodologyId", "OutputCode", "MatchJson" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ApprState_Content",
                schema: "wf",
                table: "ApprovalState",
                sql: "Status = 2 OR (ApprovedBindingSetId IS NULL AND ApprovedRowMark IS NULL)");

            migrationBuilder.CreateTable(
                name: "ApprovedHiddenRow",
                schema: "wf",
                columns: table => new
                {
                    ApprovalStateId = table.Column<long>(type: "bigint", nullable: false),
                    TableRowId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApprovedHiddenRow", x => new { x.ApprovalStateId, x.TableRowId });
                    table.ForeignKey(
                        name: "FK_ApprHiddenRow_State",
                        column: x => x.ApprovalStateId,
                        principalSchema: "wf",
                        principalTable: "ApprovalState",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.Sql(ApprovedContentMigrationSql.TakeCopiesBack);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ApprovedContentMigrationSql.KeepCopies);

            migrationBuilder.DropTable(
                name: "ApprovedHiddenRow",
                schema: "wf");

            migrationBuilder.DropIndex(
                name: "IX_CalculationBinding_Table",
                schema: "cfg",
                table: "CalculationBinding");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ApprState_Content",
                schema: "wf",
                table: "ApprovalState");

            migrationBuilder.DropForeignKey(
                name: "FK_ApprState_BindingSet",
                schema: "wf",
                table: "ApprovalState");

            migrationBuilder.DropTable(
                name: "ApprovedBindingSetItem",
                schema: "cfg");

            migrationBuilder.DropTable(
                name: "ApprovedBindingSet",
                schema: "cfg");

            migrationBuilder.DropColumn(
                name: "ApprovedBindingSetId",
                schema: "wf",
                table: "ApprovalState");

            migrationBuilder.DropColumn(
                name: "ApprovedRowMark",
                schema: "wf",
                table: "ApprovalState");
        }
    }
}
