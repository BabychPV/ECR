using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Four indexes for questions whose price grew with the data of others: the columns filled from a column (H08), the values of a window
    /// mapping (H09), the sheets by their state (I01) and the current runs of a month (I05). The index of the documents by template gets their project.
    /// </summary>
    /// <remarks>
    /// No data is changed. <c>ONLINE</c> only where the edition has it (<c>EngineEdition</c> 3, 5, 8); an index that is already there stays. The
    /// index of the partitioned <c>ext.RowWindowValue</c> takes the partitions of its table by itself. The fifth one, on
    /// <c>aud.SecurityEvent</c>, is in <c>11-audit-tables.sql</c>, where the table is. The way back removes the four, gives
    /// the index of the templates its former key and loses nothing.
    /// </remarks>
    public partial class SP01ReadIndexes : Migration
    {
        /// <summary>Name, table and definition of each index.</summary>
        private static readonly (string Name, string Table, string Definition)[] Indexes =
        [
            ("IX_ColumnDef_CascadeFromColumnId", "cfg.ColumnDef", "(CascadeFromColumnId)"),
            ("IX_RowWindowValue_Map", "ext.RowWindowValue", "(RowWindowMapId)"),
            ("IX_ApprovalState_Status", "wf.ApprovalState",
                "([Status], SheetDefId) INCLUDE (DocumentId, PeriodKey, SheetCopyId, SubmittedAt, SubmittedByUserId, CurrentStepId, ApprovedBindingSetId)"),
            ("IX_CalculationRun_CurrentMonth", "calc.CalculationRun", "(PeriodKey, ProjectId, DocumentId, CalcSubjectId) INCLUDE (FinishedAt) WHERE [Status] = ''Current''"),
        ];

        /// <summary>The statement that builds the indexes that are missing.</summary>
        /// <param name="engineEdition">T-SQL of type <c>int</c>; a literal in the test of an edition without <c>ONLINE</c>.</param>
        /// <returns>T-SQL; run again it changes nothing.</returns>
        public static string CreateSql(string engineEdition)
            => $"""
                DECLARE @sp01Online nvarchar(40) = CASE WHEN {engineEdition} IN (3, 5, 8) THEN N' WITH (ONLINE = ON);' ELSE N';' END;
                DECLARE @sp01Create nvarchar(max);
                IF NOT EXISTS (SELECT 1 FROM sys.index_columns AS k
                                WHERE k.object_id = OBJECT_ID(N'doc.Document') AND k.index_id = INDEXPROPERTY(OBJECT_ID(N'doc.Document'), N'IX_Document_Template', 'IndexID')
                                  AND k.key_ordinal = 2 AND COL_NAME(k.object_id, k.column_id) = N'ProjectId')
                BEGIN
                    SET @sp01Create = N'CREATE NONCLUSTERED INDEX IX_Document_Template ON doc.Document (TemplateId, ProjectId) WITH (DROP_EXISTING = ON'
                                      + CASE WHEN {engineEdition} IN (3, 5, 8) THEN N', ONLINE = ON);' ELSE N');' END;
                    EXEC sys.sp_executesql @sp01Create;
                END;

                """
                + string.Join("\n", System.Linq.Enumerable.Select(Indexes, i => $"""
                IF INDEXPROPERTY(OBJECT_ID(N'{i.Table}'), N'{i.Name}', 'IndexID') IS NULL
                BEGIN
                    SET @sp01Create = N'CREATE NONCLUSTERED INDEX {i.Name} ON {i.Table} {i.Definition}' + @sp01Online;
                    EXEC sys.sp_executesql @sp01Create;
                END;
                """));

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql(CreateSql(D450DocumentOwnerIndex.EngineEditionExpression));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("CREATE NONCLUSTERED INDEX IX_Document_Template ON doc.Document (TemplateId) WITH (DROP_EXISTING = ON);");
            foreach (var (name, table, _) in Indexes)
            {
                migrationBuilder.Sql($"DROP INDEX IF EXISTS {name} ON {table};");
            }
        }
    }
}
