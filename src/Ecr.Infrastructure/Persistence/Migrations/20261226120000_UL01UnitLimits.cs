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
    /// inserts them with their limits and never changes them after that: what an administrator sets or takes away stays. The way back loses
    /// the limits, the units of rows and the marks; no number depends on them. What a person has set is printed before the columns go.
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

        private const string PrintLost = """
            EXEC sys.sp_executesql N'
            DECLARE @ul01Line nvarchar(2000) = (SELECT CONCAT(N''UL01: units with limits, lost by this step: '', COUNT(*))
                                                  FROM uom.Unit WHERE MinValue IS NOT NULL OR MaxValue IS NOT NULL);
            PRINT @ul01Line;
            SET @ul01Line = (SELECT CONCAT(N''UL01: template rows with a unit, lost by this step: '', COUNT(*)) FROM cfg.RowDef WHERE UnitId IS NOT NULL);
            PRINT @ul01Line;
            DECLARE ul01Lost CURSOR LOCAL FAST_FORWARD FOR
                SELECT CONCAT(N''UL01: unit '', u.Code, N'' (id '', u.Id, N''), from '', ISNULL(CONVERT(nvarchar(40), u.MinValue), N''-''),
                              N'' to '', ISNULL(CONVERT(nvarchar(40), u.MaxValue), N''-''))
                  FROM uom.Unit AS u
                 WHERE u.MinValue IS NOT NULL OR u.MaxValue IS NOT NULL
                UNION ALL
                SELECT CONCAT(N''UL01: template '', t.Code, N'', version '', v.Version, N'' (id '', v.Id, N''), table '', d.Code,
                              N'', row '', r.RowKey, N'' (id '', r.Id, N''), unit '', u.Code)
                  FROM cfg.RowDef AS r
                  JOIN uom.Unit AS u ON u.Id = r.UnitId
                  LEFT JOIN cfg.TableDef AS d ON d.Id = r.TableDefId
                  LEFT JOIN cfg.SheetDef AS s ON s.Id = d.SheetDefId
                  LEFT JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                  LEFT JOIN cfg.Template AS t ON t.Id = v.TemplateId;
            OPEN ul01Lost;
            FETCH NEXT FROM ul01Lost INTO @ul01Line;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                PRINT @ul01Line;
                FETCH NEXT FROM ul01Lost INTO @ul01Line;
            END
            CLOSE ul01Lost;
            DEALLOCATE ul01Lost;';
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
            migrationBuilder.Sql(PrintLost);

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
