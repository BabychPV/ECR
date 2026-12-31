using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// F399: a source of a report dataset may start from a permit, a table of a permit, a registry or the gas composition (shapes 4 to 7); what it starts from
    /// stands in <c>BaseJson</c>. No row is changed.
    /// </summary>
    /// <remarks>
    /// The older program cannot express such a source, so the way back refuses while there is one and names the datasets. Without them it drops the column
    /// and restores the check.
    /// </remarks>
    public partial class RDS04DatasetBases : Migration
    {
        private const string BaseCheck =
            "([Shape] BETWEEN 4 AND 7 AND [BaseJson] IS NOT NULL AND ISJSON([BaseJson]) = 1"
            + " AND [TemplateCode] = N'' AND [SheetCode] = N'' AND [TableCode] = N'')"
            + " OR ([Shape] NOT BETWEEN 4 AND 7 AND [BaseJson] IS NULL)";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(name: "CK_ReportDatasetSource_Shape", schema: "cfg", table: "ReportDatasetSource");
            migrationBuilder.AddColumn<string>(name: "BaseJson", schema: "cfg", table: "ReportDatasetSource", type: "nvarchar(max)", nullable: true);
            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetSource_Base", schema: "cfg", table: "ReportDatasetSource", sql: BaseCheck);
            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetSource_Shape", schema: "cfg", table: "ReportDatasetSource", sql: "[Shape] IN (0, 1, 2, 3, 4, 5, 6, 7)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // THROW cuts a message at 2048 characters: the first twenty names fit, the number of all goes before them.
            migrationBuilder.Sql("""
                DECLARE @rds04Count int = (SELECT COUNT(DISTINCT r.DatasetId) FROM cfg.ReportDatasetSource AS s
                                             JOIN cfg.ReportDatasetRevision AS r ON r.Id = s.RevisionId WHERE s.Shape BETWEEN 4 AND 7);
                IF @rds04Count > 0
                BEGIN
                    DECLARE @rds04Names nvarchar(max) = STUFF((
                        SELECT TOP (20) N', ' + d.Code FROM cfg.ReportDataset AS d
                         WHERE EXISTS (SELECT 1 FROM cfg.ReportDatasetRevision AS r JOIN cfg.ReportDatasetSource AS s ON s.RevisionId = r.Id
                                        WHERE r.DatasetId = d.Id AND s.Shape BETWEEN 4 AND 7)
                         ORDER BY d.Code FOR XML PATH('')), 1, 2, N'');
                    DECLARE @rds04Message nvarchar(2048) = LEFT(CONCAT(
                        N'RDS04DatasetBases Down: ', @rds04Count, N' report dataset(s) start from a permit, a registry or the gas composition, which the ',
                        N'older version cannot keep. Export them, then remove these sources or datasets and run again: ', @rds04Names), 2048);
                    THROW 50436, @rds04Message, 1;
                END;
                """);
            migrationBuilder.DropCheckConstraint(name: "CK_ReportDatasetSource_Base", schema: "cfg", table: "ReportDatasetSource");
            migrationBuilder.DropCheckConstraint(name: "CK_ReportDatasetSource_Shape", schema: "cfg", table: "ReportDatasetSource");
            migrationBuilder.Sql(ColumnStatisticsSql.Drop("cfg.ReportDatasetSource", "BaseJson"));
            migrationBuilder.DropColumn(name: "BaseJson", schema: "cfg", table: "ReportDatasetSource");
            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetSource_Shape", schema: "cfg", table: "ReportDatasetSource", sql: "[Shape] IN (0, 1, 2, 3)");
        }
    }
}
