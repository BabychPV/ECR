using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// A number of the database (<c>rowversion</c>) on every entry of a registry and every value of it: the version a save is compared with (F405). The start
    /// of the period does not move with every change: one millisecond, a clock set back, a transaction that began earlier and was committed later.
    /// </summary>
    /// <remarks>
    /// The history tables get the column too and keep the number a row had; a row of the history from before has none. System versioning stays on.
    /// <para>
    /// ⚠ Price: the column is written into every current row at once, so both tables are locked (<c>Sch-M</c>) while it runs, and <c>UQ_RegistryValue</c> is
    /// built again with the column, so that the version is read by the same seek. The history is not rewritten.
    /// </para>
    /// <para>
    /// The column is not in the model: snapshots of calculations read whole entities and must stay covered by the index. The way back takes the column away and
    /// loses nothing else: the versions given out by then are refused as "changed", as the ones from before are after the way there.
    /// </para>
    /// </remarks>
    public partial class RG01RegistryRowVersion : Migration
    {
        private const string Covered =
            "ValueNumeric, ValueString, ValueDate, ValueBool, ValueRefEntryId, ValueUnitId, ChangedByUserId, PeriodStart, PeriodEnd";

        /// <summary>The columns; run again it changes nothing.</summary>
        public const string AddColumnsSql = """
            IF COL_LENGTH(N'dic.RegistryEntry', N'RowVer') IS NULL
                ALTER TABLE dic.RegistryEntry ADD RowVer rowversion NULL;
            IF COL_LENGTH(N'dic.RegistryValue', N'RowVer') IS NULL
                ALTER TABLE dic.RegistryValue ADD RowVer rowversion NULL;
            """;

        /// <summary>The way back; the index has to be without the column by then.</summary>
        public const string DropColumnsSql = """
            IF COL_LENGTH(N'dic.RegistryEntry', N'RowVer') IS NOT NULL
                ALTER TABLE dic.RegistryEntry DROP COLUMN RowVer;
            IF COL_LENGTH(N'dic.RegistryValue', N'RowVer') IS NOT NULL
                ALTER TABLE dic.RegistryValue DROP COLUMN RowVer;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AddColumnsSql);
            migrationBuilder.Sql(IndexSql(D450DocumentOwnerIndex.EngineEditionExpression, withVersion: true));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(IndexSql(D450DocumentOwnerIndex.EngineEditionExpression, withVersion: false));

            // The column goes from the histories too, and the statistics of a history stop it as well.
            foreach (var table in new[] { "dic.RegistryEntry", "dic.RegistryEntryHistory", "dic.RegistryValue", "dic.RegistryValueHistory" })
            {
                migrationBuilder.Sql(ColumnStatisticsSql.Drop(table, "RowVer"));
            }

            migrationBuilder.Sql(DropColumnsSql);
        }

        /// <summary><c>UQ_RegistryValue</c> with or without the version; an index that has the wanted form already is not built again.</summary>
        /// <param name="engineEdition">T-SQL of type <c>int</c>; a literal in the test of an edition without <c>ONLINE</c>.</param>
        /// <param name="withVersion">Whether the index carries the version.</param>
        /// <returns>T-SQL.</returns>
        public static string IndexSql(string engineEdition, bool withVersion)
            => $"""
                DECLARE @rg01Has bit = CASE WHEN EXISTS (
                    SELECT 1
                      FROM sys.indexes AS i
                      JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                      JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                     WHERE i.object_id = OBJECT_ID(N'dic.RegistryValue') AND i.name = N'UQ_RegistryValue'
                       AND ic.is_included_column = 1 AND c.name = N'RowVer') THEN 1 ELSE 0 END;
                DECLARE @rg01 nvarchar(max) =
                      N'CREATE UNIQUE NONCLUSTERED INDEX UQ_RegistryValue ON dic.RegistryValue (RegistryEntryId, RegistryFieldDefId) '
                    + N'INCLUDE ({Covered}{(withVersion ? ", RowVer" : string.Empty)}) '
                    + CASE WHEN {engineEdition} IN (3, 5, 8) THEN N'WITH (DROP_EXISTING = ON, ONLINE = ON);' ELSE N'WITH (DROP_EXISTING = ON);' END;

                IF INDEXPROPERTY(OBJECT_ID(N'dic.RegistryValue'), N'UQ_RegistryValue', 'IndexID') IS NOT NULL
                   AND @rg01Has = {(withVersion ? 0 : 1)}
                    EXEC sys.sp_executesql @rg01;
                """;
    }
}
