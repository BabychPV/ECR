using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// F82: the least and the greatest number a unit can carry, a unit for a row of a template, and whether a version refuses the submission
    /// of a number outside them. Versions that are not published yet refuse; a published one keeps 0, its documents are submitted as before.
    /// </summary>
    /// <remarks>
    /// The units an installation has already get the limits the seed gives to a new one. A new database has no units at this step, the seed
    /// inserts them with their limits and never changes them after that: what an administrator sets or takes away stays. The way back keeps the
    /// limits, the units of rows and the marks of versions in the database; the next update takes them back (<see cref="UnitLimitsMigrationSql"/>).
    /// </remarks>
    public partial class UL01UnitLimits : Migration
    {
        private const string Fill = """
            EXEC sys.sp_executesql N'
            UPDATE uom.Unit SET MinValue = 0, MaxValue = 100
             WHERE Code IN (N''pct_vol'', N''pct_wt'') AND MinValue IS NULL AND MaxValue IS NULL;
            UPDATE uom.Unit SET MinValue = 0
             WHERE Code IN (N''kg_per_m3'', N''mg_per_m3'', N''kg_per_Sm3'', N''mg_per_Sm3'', N''mg_per_Nm3'', N''mg_per_l'')
               AND MinValue IS NULL AND MaxValue IS NULL;
            UPDATE cfg.TemplateVersion SET EnforcesUnitLimits = 1 WHERE Status = 0;';
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "MaxValue",
                schema: "uom",
                table: "Unit",
                type: "decimal(34,16)",
                precision: 34,
                scale: 16,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "MinValue",
                schema: "uom",
                table: "Unit",
                type: "decimal(34,16)",
                precision: 34,
                scale: 16,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "EnforcesUnitLimits",
                schema: "cfg",
                table: "TemplateVersion",
                type: "bit",
                nullable: false,
                defaultValue: false)
                .Annotation("Relational:DefaultConstraintName", "DF_TV_EnforcesUnitLimits");

            migrationBuilder.AddColumn<int>(
                name: "UnitId",
                schema: "cfg",
                table: "RowDef",
                type: "int",
                nullable: true);

            migrationBuilder.Sql(Fill);
            migrationBuilder.Sql(UnitLimitsMigrationSql.TakeBack);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Unit_Limits",
                schema: "uom",
                table: "Unit",
                sql: "MinValue < MaxValue");

            migrationBuilder.CreateIndex(
                name: "IX_RowDef_UnitId",
                schema: "cfg",
                table: "RowDef",
                column: "UnitId");

            migrationBuilder.AddForeignKey(
                name: "FK_RowDef_Unit",
                schema: "cfg",
                table: "RowDef",
                column: "UnitId",
                principalSchema: "uom",
                principalTable: "Unit",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(UnitLimitsMigrationSql.Keep);

            migrationBuilder.DropForeignKey(
                name: "FK_RowDef_Unit",
                schema: "cfg",
                table: "RowDef");

            migrationBuilder.DropIndex(
                name: "IX_RowDef_UnitId",
                schema: "cfg",
                table: "RowDef");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Unit_Limits",
                schema: "uom",
                table: "Unit");

            migrationBuilder.DropColumn(
                name: "UnitId",
                schema: "cfg",
                table: "RowDef");

            migrationBuilder.DropColumn(
                name: "EnforcesUnitLimits",
                schema: "cfg",
                table: "TemplateVersion");

            migrationBuilder.DropColumn(
                name: "MaxValue",
                schema: "uom",
                table: "Unit");

            migrationBuilder.DropColumn(
                name: "MinValue",
                schema: "uom",
                table: "Unit");
        }
    }
}
