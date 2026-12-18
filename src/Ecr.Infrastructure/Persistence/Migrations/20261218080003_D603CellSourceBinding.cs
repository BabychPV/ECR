using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class D603CellSourceBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CellFormulaOverride_Instance",
                schema: "doc",
                table: "CellFormulaOverride");

            migrationBuilder.AddColumn<int>(
                name: "BindingId",
                schema: "doc",
                table: "CellFormulaOverride",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "SourceKind",
                schema: "doc",
                table: "CellFormulaOverride",
                type: "tinyint",
                nullable: false,
                defaultValue: (byte)0)
                .Annotation("Relational:DefaultConstraintName", "DF_CellFormulaOverride_Source");

            migrationBuilder.CreateTable(
                name: "CellSourceBinding",
                schema: "ext",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    EntityFieldMapId = table.Column<int>(type: "int", nullable: false),
                    TableDefId = table.Column<int>(type: "int", nullable: false),
                    ColumnDefId = table.Column<int>(type: "int", nullable: false),
                    RowKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Aggregation = table.Column<byte>(type: "tinyint", nullable: false),
                    IsStep = table.Column<bool>(type: "bit", nullable: false),
                    WindowKind = table.Column<byte>(type: "tinyint", nullable: false),
                    StartMonthOffset = table.Column<short>(type: "smallint", nullable: false),
                    StartDay = table.Column<byte>(type: "tinyint", nullable: false),
                    StartHour = table.Column<byte>(type: "tinyint", nullable: false),
                    EndMonthOffset = table.Column<short>(type: "smallint", nullable: false),
                    EndDay = table.Column<byte>(type: "tinyint", nullable: false),
                    EndHour = table.Column<byte>(type: "tinyint", nullable: false),
                    AllowManualOverride = table.Column<bool>(type: "bit", nullable: false, defaultValue: true)
                        .Annotation("Relational:DefaultConstraintName", "DF_CSB_AllowManual"),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValue: true)
                        .Annotation("Relational:DefaultConstraintName", "DF_CSB_Active"),
                    CreatedByUserId = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CellSourceBinding", x => x.Id);
                    table.CheckConstraint("CK_CSB_Kinds", "Aggregation BETWEEN 0 AND 7 AND WindowKind BETWEEN 0 AND 1");
                    table.CheckConstraint("CK_CSB_RowKey", "LEN(RowKey) > 0");
                    table.CheckConstraint("CK_CSB_Window", "StartMonthOffset BETWEEN -12 AND 12 AND EndMonthOffset BETWEEN -12 AND 12 AND StartDay BETWEEN 0 AND 31 AND EndDay BETWEEN 0 AND 31 AND StartHour BETWEEN 0 AND 23 AND EndHour BETWEEN 0 AND 23");
                    table.ForeignKey(
                        name: "FK_CSB_Column",
                        columns: x => new { x.TableDefId, x.ColumnDefId },
                        principalSchema: "cfg",
                        principalTable: "ColumnDef",
                        principalColumns: new[] { "TableDefId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CSB_CreatedBy",
                        column: x => x.CreatedByUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CSB_Map",
                        column: x => x.EntityFieldMapId,
                        principalSchema: "ext",
                        principalTable: "EntityFieldMap",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CSB_Table",
                        column: x => x.TableDefId,
                        principalSchema: "cfg",
                        principalTable: "TableDef",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CellSourceValue",
                schema: "ext",
                columns: table => new
                {
                    BindingId = table.Column<int>(type: "int", nullable: false),
                    TableInstanceId = table.Column<long>(type: "bigint", nullable: false),
                    PeriodKey = table.Column<int>(type: "int", nullable: false),
                    Value = table.Column<decimal>(type: "decimal(34,16)", precision: 34, scale: 16, nullable: true),
                    PercentGood = table.Column<decimal>(type: "decimal(5,2)", precision: 5, scale: 2, nullable: true),
                    PointCount = table.Column<int>(type: "int", nullable: false),
                    WindowStartUtc = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    WindowEndUtc = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    FoldedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CellSourceValue", x => new { x.TableInstanceId, x.PeriodKey, x.BindingId });
                    table.CheckConstraint("CK_CSV_Numbers", "PointCount >= 0 AND (PercentGood IS NULL OR PercentGood BETWEEN 0 AND 100)");
                    table.CheckConstraint("CK_CSV_Window", "WindowEndUtc > WindowStartUtc");
                    table.ForeignKey(
                        name: "FK_CSV_Binding",
                        column: x => x.BindingId,
                        principalSchema: "ext",
                        principalTable: "CellSourceBinding",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CellFormulaOverride_Binding",
                schema: "doc",
                table: "CellFormulaOverride",
                column: "BindingId",
                filter: "[BindingId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CellFormulaOverride_Instance",
                schema: "doc",
                table: "CellFormulaOverride",
                columns: new[] { "PeriodKey", "TableInstanceId" })
                .Annotation("SqlServer:Include", new[] { "SourceKind", "BindingId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_CellFormulaOverride_Source",
                schema: "doc",
                table: "CellFormulaOverride",
                sql: "(SourceKind = 0 AND BindingId IS NULL) OR (SourceKind = 1 AND BindingId IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_CellSourceBinding_Map",
                schema: "ext",
                table: "CellSourceBinding",
                column: "EntityFieldMapId");

            migrationBuilder.CreateIndex(
                name: "IX_CellSourceBinding_Table",
                schema: "ext",
                table: "CellSourceBinding",
                column: "TableDefId",
                filter: "[IsActive] = 1")
                .Annotation("SqlServer:Include", new[] { "ColumnDefId", "RowKey", "EntityFieldMapId", "Aggregation", "IsStep", "WindowKind", "StartMonthOffset", "StartDay", "StartHour", "EndMonthOffset", "EndDay", "EndHour", "AllowManualOverride" });

            migrationBuilder.CreateIndex(
                name: "UQ_CellSourceBinding_Cell",
                schema: "ext",
                table: "CellSourceBinding",
                columns: new[] { "ColumnDefId", "RowKey" },
                unique: true,
                filter: "[IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_CellSourceValue_Binding",
                schema: "ext",
                table: "CellSourceValue",
                column: "BindingId");

            migrationBuilder.AddForeignKey(
                name: "FK_CellFormulaOverride_Binding",
                schema: "doc",
                table: "CellFormulaOverride",
                column: "BindingId",
                principalSchema: "ext",
                principalTable: "CellSourceBinding",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CellFormulaOverride_Binding",
                schema: "doc",
                table: "CellFormulaOverride");

            migrationBuilder.DropTable(
                name: "CellSourceValue",
                schema: "ext");

            migrationBuilder.DropTable(
                name: "CellSourceBinding",
                schema: "ext");

            migrationBuilder.DropIndex(
                name: "IX_CellFormulaOverride_Binding",
                schema: "doc",
                table: "CellFormulaOverride");

            migrationBuilder.DropIndex(
                name: "IX_CellFormulaOverride_Instance",
                schema: "doc",
                table: "CellFormulaOverride");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CellFormulaOverride_Source",
                schema: "doc",
                table: "CellFormulaOverride");

            migrationBuilder.DropColumn(
                name: "BindingId",
                schema: "doc",
                table: "CellFormulaOverride");

            migrationBuilder.DropColumn(
                name: "SourceKind",
                schema: "doc",
                table: "CellFormulaOverride")
                .Annotation("Relational:DefaultConstraintName", "DF_CellFormulaOverride_Source");

            migrationBuilder.CreateIndex(
                name: "IX_CellFormulaOverride_Instance",
                schema: "doc",
                table: "CellFormulaOverride",
                columns: new[] { "PeriodKey", "TableInstanceId" });
        }
    }
}
