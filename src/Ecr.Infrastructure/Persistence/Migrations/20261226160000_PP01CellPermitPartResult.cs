using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// F200: whose result a part divides. Filled only for the parts of a number a methodology gives; NULL in the parts of a typed number and of a formula.
    /// </summary>
    /// <remarks>
    /// Nullable columns without a default: only the description of the table changes, no row is written. The index holds the parts of results alone, so it is
    /// made empty, but making it reads the whole table under a lock (not ONLINE: Standard has no online index build). On a partitioned table it takes the scheme
    /// of the table. <c>arc.CellPermitPart</c> gets the same three columns in <c>12-archive-tables.sql</c>, before the archive procedure is made. The older
    /// build has no place for the parts of results: the way back keeps them in <c>doc.KeptResultPart</c>, the next update gives them back.
    /// </remarks>
    public partial class PP01CellPermitPartResult : Migration
    {
        private static readonly string[] IndexKey = ["DocumentId", "RowKey", "PeriodKey"];

        private static readonly string[] IndexIncluded =
        [
            "TableDefId", "SheetCopyId", "ColumnDefId", "PartNo", "RegistryEntryId", "DayFrom", "DayTo", "ValueNumeric", "MethodologyId", "OutputCode", "SubstanceEntryId",
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MethodologyId",
                schema: "doc",
                table: "CellPermitPart",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OutputCode",
                schema: "doc",
                table: "CellPermitPart",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SubstanceEntryId",
                schema: "doc",
                table: "CellPermitPart",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CellPermitPart_Result",
                schema: "doc",
                table: "CellPermitPart",
                columns: IndexKey,
                filter: "[MethodologyId] IS NOT NULL")
                .Annotation("SqlServer:Include", IndexIncluded);

            migrationBuilder.Sql(CellPermitPartResultMigrationSql.TakeBack);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CellPermitPartResultMigrationSql.Keep);

            migrationBuilder.DropIndex(name: "IX_CellPermitPart_Result", schema: "doc", table: "CellPermitPart");

            migrationBuilder.Sql(ColumnStatisticsSql.Drop("doc.CellPermitPart", "MethodologyId", "OutputCode", "SubstanceEntryId"));
            migrationBuilder.DropColumn(name: "MethodologyId", schema: "doc", table: "CellPermitPart");
            migrationBuilder.DropColumn(name: "OutputCode", schema: "doc", table: "CellPermitPart");
            migrationBuilder.DropColumn(name: "SubstanceEntryId", schema: "doc", table: "CellPermitPart");
        }
    }
}
