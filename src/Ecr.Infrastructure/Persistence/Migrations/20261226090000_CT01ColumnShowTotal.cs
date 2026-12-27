using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// F193: whether the page shows the total under a column. NULL or 1 - shown, as before the setting; 0 - switched off.
    /// </summary>
    /// <remarks>
    /// The way back loses which columns were switched off: the older build shows the total of every number column again. Nothing else is lost,
    /// no number depends on the setting. The list is printed before the column goes, so the choice can be made again after the next update.
    /// </remarks>
    public partial class CT01ColumnShowTotal : Migration
    {
        private const string PrintSwitchedOff = """
            EXEC sys.sp_executesql N'
            DECLARE @ct01Line nvarchar(2000) = (SELECT CONCAT(N''CT01: columns with a switched off total, lost by this step: '', COUNT(*))
                                                  FROM cfg.ColumnDef WHERE ShowTotal = 0);
            PRINT @ct01Line;
            DECLARE ct01Off CURSOR LOCAL FAST_FORWARD FOR
                SELECT CONCAT(N''CT01: template '', t.Code, N'', version '', v.Version, N'' (id '', v.Id, N''), sheet '', s.Code,
                              N'', table '', d.Code, N'', column '', c.Code, N'' (id '', c.Id, N'')'')
                  FROM cfg.ColumnDef AS c
                  LEFT JOIN cfg.TableDef AS d ON d.Id = c.TableDefId
                  LEFT JOIN cfg.SheetDef AS s ON s.Id = d.SheetDefId
                  LEFT JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                  LEFT JOIN cfg.Template AS t ON t.Id = v.TemplateId
                 WHERE c.ShowTotal = 0
                 ORDER BY c.Id;
            OPEN ct01Off;
            FETCH NEXT FROM ct01Off INTO @ct01Line;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                PRINT @ct01Line;
                FETCH NEXT FROM ct01Off INTO @ct01Line;
            END
            CLOSE ct01Off;
            DEALLOCATE ct01Off;';
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ShowTotal",
                schema: "cfg",
                table: "ColumnDef",
                type: "bit",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PrintSwitchedOff);

            migrationBuilder.DropColumn(
                name: "ShowTotal",
                schema: "cfg",
                table: "ColumnDef");
        }
    }
}
