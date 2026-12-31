using System.Linq;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Two indexes for questions that read a whole table or month. From an entry of a registry (a permit) to the later permits of documents: both indexes of
    /// <c>doc.PermitSegment</c> begin with the document, so neither could be widened for it. And the values of a time window by their table, the replaced
    /// ones too: the index of <c>ext.RowWindowValue</c> that begins with the table holds the current ones only and has to stay unique.
    /// </summary>
    /// <remarks>
    /// No data is changed. <c>ONLINE</c> only where the edition has it (<c>EngineEdition</c> 3, 5, 8); an index that is already there stays. The index of the
    /// partitioned <c>ext.RowWindowValue</c> takes the partitions of its table by itself. The way back removes both and loses nothing: the answers are the
    /// same without them, only slower.
    /// </remarks>
    public partial class PS01ReadIndexes : Migration
    {
        /// <summary>Name, table and definition of each index.</summary>
        private static readonly (string Name, string Table, string Definition)[] Indexes =
        [
            ("IX_PermitSegment_Entry", "doc.PermitSegment", "(RegistryEntryId) INCLUDE (DocumentId, HeaderFieldDefId, ColumnDefId)"),
            ("IX_RowWindowValue_Instance", "ext.RowWindowValue", "(PeriodKey, TableInstanceId)"),
        ];

        /// <summary>The statement that builds the indexes that are missing.</summary>
        /// <param name="engineEdition">T-SQL of type <c>int</c>; a literal in the test of an edition without <c>ONLINE</c>.</param>
        /// <returns>T-SQL; run again it changes nothing.</returns>
        public static string CreateSql(string engineEdition)
            => $"""
                DECLARE @ps01Online nvarchar(40) = CASE WHEN {engineEdition} IN (3, 5, 8) THEN N' WITH (ONLINE = ON);' ELSE N';' END;
                DECLARE @ps01Create nvarchar(max);

                """
                + string.Join("\n", Indexes.Select(i => $"""
                IF INDEXPROPERTY(OBJECT_ID(N'{i.Table}'), N'{i.Name}', 'IndexID') IS NULL
                BEGIN
                    SET @ps01Create = N'CREATE NONCLUSTERED INDEX {i.Name} ON {i.Table} {i.Definition}' + @ps01Online;
                    EXEC sys.sp_executesql @ps01Create;
                END;
                """));

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql(CreateSql(D450DocumentOwnerIndex.EngineEditionExpression));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql(string.Join("\n", Indexes.Select(i => $"DROP INDEX IF EXISTS {i.Name} ON {i.Table};")));
    }
}
