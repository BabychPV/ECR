using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Six indexes for questions whose price grew with the data of others: the columns filled from a column (H08), those of a table looked up in a
    /// registry (F171: the permit of a result), the values of a window
    /// mapping (H09), the sheets that are not approved (I01), the approved ones without bindings (I27) and the current runs of a month (I05). The indexes of the
    /// documents by template and of the runs that go on get the project (and the month and document) as well.
    /// </summary>
    /// <remarks>
    /// No data is changed. <c>ONLINE</c> only where the edition has it (<c>EngineEdition</c> 3, 5, 8); an index that is already there stays, one of the two
    /// that somebody has removed is made. The
    /// index of the partitioned <c>ext.RowWindowValue</c> takes the partitions of its table by itself. The seventh one, on
    /// <c>aud.SecurityEvent</c>, is in <c>11-audit-tables.sql</c>, where the table is. The way back removes the six, gives the two their
    /// former definition and loses nothing. ⛔ The views of results of <c>05-rpt-views.sql</c> name <c>IX_ColumnDef_TableLookup</c>: between the way back
    /// and the script of the former version they do not answer.
    /// </remarks>
    public partial class SP01ReadIndexes : Migration
    {
        /// <summary>Name, table and definition of each index.</summary>
        private static readonly (string Name, string Table, string Definition)[] Indexes =
        [
            ("IX_ColumnDef_CascadeFromColumnId", "cfg.ColumnDef", "(CascadeFromColumnId)"),
            ("IX_ColumnDef_TableLookup", "cfg.ColumnDef",
                "(TableDefId, DataType, IsDeleted, Ordinal) INCLUDE (Code, LookupRegistryDefId, IsMonthColumn, MonthNumber)"),
            ("IX_RowWindowValue_Map", "ext.RowWindowValue", "(RowWindowMapId)"),
            ("IX_ApprovalState_NotApproved", "wf.ApprovalState",
                "(DocumentId, PeriodKey, SheetDefId) INCLUDE ([Status], SheetCopyId, SubmittedAt, SubmittedByUserId, CurrentStepId, ReopenedAt) WHERE [Status] IN (0, 1, 3)"),
            ("IX_ApprovalState_WithoutBindings", "wf.ApprovalState",
                "(SheetDefId, DocumentId, PeriodKey) INCLUDE (SheetCopyId, ApprovedBindingSetId) WHERE [Status] = 2 AND [ApprovedBindingSetId] IS NULL"),
            ("IX_CalculationRun_CurrentMonth", "calc.CalculationRun", "(PeriodKey, ProjectId, DocumentId, CalcSubjectId) INCLUDE (FinishedAt) WHERE [Status] = ''Current''"),
        ];

        /// <summary>Indexes that were there and get more columns, the project among them, with their former definition for the way back.</summary>
        private static readonly (string Name, string Table, string Definition, string Former)[] Widened =
        [
            ("IX_Document_Template", "doc.Document", "(TemplateId, ProjectId)", "(TemplateId)"),
            ("IX_CalculationRun_Running", "calc.CalculationRun",
                "(StartedAt) INCLUDE (ProjectId, PeriodKey, DocumentId) WHERE [Status] = ''Running''", "(StartedAt) WHERE [Status] = 'Running'"),
        ];

        /// <summary>The statement that builds the indexes that are missing.</summary>
        /// <param name="engineEdition">T-SQL of type <c>int</c>; a literal in the test of an edition without <c>ONLINE</c>.</param>
        /// <returns>T-SQL; run again it changes nothing.</returns>
        public static string CreateSql(string engineEdition)
            => $"""
                DECLARE @sp01Online nvarchar(40) = CASE WHEN {engineEdition} IN (3, 5, 8) THEN N' WITH (ONLINE = ON);' ELSE N';' END;
                DECLARE @sp01Create nvarchar(max);

                """
                + string.Join("\n", System.Linq.Enumerable.Select(Widened, i => $"""
                IF NOT EXISTS (SELECT 1 FROM sys.index_columns AS k
                                WHERE k.object_id = OBJECT_ID(N'{i.Table}') AND k.index_id = INDEXPROPERTY(OBJECT_ID(N'{i.Table}'), N'{i.Name}', 'IndexID')
                                  AND COL_NAME(k.object_id, k.column_id) = N'ProjectId')
                BEGIN
                    SET @sp01Create = N'CREATE NONCLUSTERED INDEX {i.Name} ON {i.Table} {i.Definition} WITH (DROP_EXISTING = '
                                      + CASE WHEN INDEXPROPERTY(OBJECT_ID(N'{i.Table}'), N'{i.Name}', 'IndexID') IS NULL THEN N'OFF' ELSE N'ON' END
                                      + CASE WHEN {engineEdition} IN (3, 5, 8) THEN N', ONLINE = ON);' ELSE N');' END;
                    EXEC sys.sp_executesql @sp01Create;
                END;

                """))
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
            foreach (var (name, table, _, former) in Widened)
            {
                migrationBuilder.Sql($"""
                    IF INDEXPROPERTY(OBJECT_ID(N'{table}'), N'{name}', 'IndexID') IS NULL
                        CREATE NONCLUSTERED INDEX {name} ON {table} {former};
                    ELSE
                        CREATE NONCLUSTERED INDEX {name} ON {table} {former} WITH (DROP_EXISTING = ON);
                    """);
            }

            foreach (var (name, table, _) in Indexes)
            {
                migrationBuilder.Sql($"DROP INDEX IF EXISTS {name} ON {table};");
            }
        }
    }
}
