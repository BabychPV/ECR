// tests/Ecr.Infrastructure.Tests/Persistence/OtherPeoplesDataCostTests.cs
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>What one person asks for does not cost more because others have written, submitted, signed in or calculated more.</summary>
/// <remarks>
/// Each test asks the same question beside a little and beside a lot of other people's data, in pages. What it adds is rolled back: journal
/// entries can't be deleted (the longest journal is emptied as a whole, see its test). The second call is the price, the first one makes the plan.
/// </remarks>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed partial class OtherPeoplesDataCostTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    /// <summary>A deeper index and a page more here and there, not a longer reading.</summary>
    private const int Deeper = 30;

    /// <summary>
    /// From the document of a test to the one that others write to. ⛔ Not the next number: that is the document of the next test, and the pages this test has
    /// emptied by its rollback would stand in the very keys that one seeks: 456 pages for eight entries.
    /// </summary>
    private const long Others = 1_000_000_000;

    private static readonly DateTime At = new(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The mark "the numbers are those of the run before", asked in the transaction that switches the runs.</summary>
    /// <remarks>
    /// The longest journal of the class, 100,000 entries. In one transaction the log kept all of it and grew to 216 MB, so this test writes in portions and
    /// keeps them; the database is that of the class alone, and the journal is emptied after it.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Finding", "F256")]
    public async Task A_calculation_that_changes_nothing_does_not_cost_the_journal(bool freshStatistics)
    {
        await using var w = await WorldAsync();
        await w.Transaction.CommitAsync();
        await w.ReadableAsync();
        var period = w.Doc.PeriodKey.Value;
        await w.Db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, ChangedByUserId, Origin)
            VALUES ({At.AddDays(-40)}, {period}, {w.Doc.DocumentId}, 1, N'R', 1, 1, N'UserEdit');
            """);
        await w.Db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, CellChangeWatermark)
            VALUES ({w.Doc.ProjectId}, {period}, {w.Doc.DocumentId}, N'Current', {At.AddMinutes(-1)}, {At}, 9000000000000000000),
                   ({w.Doc.ProjectId}, {period}, {w.Doc.DocumentId}, N'Running', {At.AddDays(30)}, NULL, NULL);
            """);
        var run = await w.Db.CalculationRuns.Where(r => r.ProjectId == w.Doc.ProjectId).MaxAsync(r => r.Id);

        try
        {
            await CompareAsync(
                w, "aud.CellChange", 100, 49_900, freshStatistics,
                async n =>
                {
                    await InPortionsAsync(w.Doc.DocumentId, n, At.AddDays(-30));
                    await InPortionsAsync(w.Doc.DocumentId + Others, n, At.AddMinutes(1));
                },
                async () => Assert.Equal(
                    1, await RecalculationJob.MarkNumbersUnchangedAsync(w.Db, run, w.Doc.DocumentId, period, CancellationToken.None)));
        }
        finally
        {
            await w.Db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE aud.CellChange;");
        }

        async Task InPortionsAsync(long document, int count, DateTime from)
        {
            const int Portion = 10_000;
            for (var written = 0; written < count; written += Portion)
            {
                await JournalAsync(w.Db, document, period, Math.Min(Portion, count - written), from.AddSeconds(written * 30), 30, written);
                await w.Db.Database.ExecuteSqlRawAsync("CHECKPOINT;");
            }
        }
    }

    /// <summary>Whether a month changed after its run: the rows are asked by the document as well as the cells.</summary>
    [Fact]
    [Trait("Finding", "F256")]
    public async Task The_changes_of_a_month_do_not_cost_the_rows_others_added()
    {
        await using var w = await WorldAsync();
        var period = w.Doc.PeriodKey.Value;
        await CompareAsync(
            w, "aud.RowChange", 100, 49_900, true,
            n => w.Db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
                SELECT DATEADD(second, n.N * 30, {At.AddMinutes(1)}), {w.Doc.DocumentId + Others}, {period}, 1, 1, n.N, N'R', 1, 1, N'UserEdit'
                  FROM (SELECT TOP ({n}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                """),
            async () => Assert.Empty(await ChangedColumnsOfMonth.ReadAsync(
                w.Db, w.Doc.DocumentId, period, new(long.MaxValue, long.MaxValue, At, At, At), CancellationToken.None)));
    }

    /// <summary>The mark of a submitted sheet: three own entries, asked under the lock of the sheet.</summary>
    [Fact]
    [Trait("Finding", "I07")]
    public async Task The_mark_of_a_submitted_sheet_does_not_cost_the_journal_of_others()
    {
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        var period = w.Doc.PeriodKey.Value;
        await JournalAsync(w.Db, w.Doc.DocumentId, period, 3, At.AddMinutes(1), 30);
        await JournalAsync(w.Db, w.Doc.DocumentId, period + 1, 5, At.AddMinutes(1), 30); // of a month that is not asked for
        await JournalAsync(w.Db, w.Doc.DocumentId, period, 5, At.AddDays(-3), 30); // before the submission
        SqlParameter[] Parameters() =>
        [
            new("@documentId", w.Doc.DocumentId), new("@copy", SqlDbType.BigInt) { Value = DBNull.Value }, Moment("@since", At),
            new("@columns", Json(w.Doc.ColumnDefIds.Select(c => new { p = period, c }))), new("@sheet", w.Doc.SheetDefId), new("@period", period),
            new("@known", SqlDbType.BigInt) { Value = 0L }, new("@action", SqlDbType.TinyInt) { Value = (byte)ApprovalAction.SourceRefreshed },
            new("@periods", Json(new[] { period, period })),
        ];

        // The journal alone: with all it reads, table variables and plans included, the same mark was 570 pages and 610 a moment later.
        await CompareAsync(
            w, "aud.CellChange", 100, 49_900, true,
            n => JournalAsync(w.Db, w.Doc.DocumentId + Others, period, n, At.AddMinutes(1), 30),
            async () => Assert.Equal(3, await FirstAsync(w.Db, AuditReader.SubmittedMarkSql, column: 0, Parameters())),
            count: () => PagesOfTableAsync(w.Db, "CellChange", AuditReader.SubmittedMarkSql, Parameters()),
            most: Deeper);
    }

    /// <summary>The same for the frames of changed cells, with and without a rule at a binding: a rule asks for the whole year.</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"A":"1"}""")]
    [Trait("Finding", "I07")]
    public async Task The_mark_of_the_changed_cells_does_not_cost_the_journal_of_others(string rule)
    {
        await using var w = await WorldAsync();
        await w.ReadableAsync();
        var period = w.Doc.PeriodKey.Value;
        var methodology = (await ReaderMonthMarksTests.AddMethodologyAsync(w.Db)).MethodologyId;
        w.Db.CalculationBindings.Add(new CalculationBinding(w.Doc.TableDefId, w.Doc.ColumnDefIds[^1], methodology, "OUT", rule));
        await w.Db.SaveChangesAsync();
        await JournalAsync(w.Db, w.Doc.DocumentId, period, 3, At.AddMinutes(1), 30);
        await JournalAsync(w.Db, w.Doc.DocumentId, period + 1, 5, At.AddMinutes(1), 30);
        await JournalAsync(w.Db, w.Doc.DocumentId, period, 5, At.AddDays(-3), 30);
        SqlParameter[] Parameters() =>
        [
            new("@documentId", w.Doc.DocumentId), new("@copy", SqlDbType.BigInt) { Value = DBNull.Value }, Moment("@since", At),
            new("@months", Json(new[] { new { p = period, s = At.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture), c = w.Doc.ColumnDefIds } })),
        ];
        await CompareAsync(
            w, "aud.CellChange", 100, 49_900, true,
            n => JournalAsync(w.Db, w.Doc.DocumentId + Others, period, n, At.AddMinutes(1), 30),
            async () =>
            {
                Assert.Equal(3, await FirstAsync(w.Db, AuditReader.ChangedMarkSql, column: 1, Parameters()));
                Assert.Equal(rule == "{}" ? 0 : 8, await FirstAsync(w.Db, AuditReader.ChangedMarkSql, column: 2, Parameters(), result: 1));
            },
            count: () => PagesOfTableAsync(w.Db, "CellChange", AuditReader.ChangedMarkSql, Parameters()), // As above: the journal alone.
            most: rule == "{}" ? Deeper : 100); // One seek for the month; with a rule twelve more, five pages each.
    }

    /// <summary>"My tasks": ten sheets wait, the approved ones are of the past.</summary>
    [Fact]
    [Trait("Finding", "I01")]
    public async Task The_sheets_that_wait_for_me_do_not_cost_the_approved_ones()
    {
        await using var w = await WorldAsync();
        await StatesAsync(w, 10, (byte)DocumentStatus.Submitted, 1);
        await CompareAsync(
            w, "wf.ApprovalState", 100, 9_900, true,
            n => StatesAsync(w, n, (byte)DocumentStatus.Approved, 12),
            async () => Assert.Equal(10, (await new ApprovalQueueStore(w.Db).ListSubmittedAsync(
                [w.Doc.ProjectId], requireIncludedSheet: false, after: null, take: 50, [], CancellationToken.None)).Count));
    }

    /// <summary>The number of a new document: the keys the project gave away stand in the journal of security among all sign-ins.</summary>
    [Fact]
    [Trait("Finding", "I02")]
    public async Task The_next_document_number_does_not_cost_the_sign_ins()
    {
        await using var w = await WorldAsync();
        var project = w.Doc.ProjectId;
        var deleted = JsonSerializer.Serialize(new { projectId = project, businessKey = $"P{project}-V1-0041" });
        var renamed = JsonSerializer.Serialize(new { projectId = project, oldKey = $"P{project}-V1-0043", newKey = "X" });
        await w.Db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.SecurityEvent (ChangedAt, EventType, DetailsJson, ChangedByUserId)
            VALUES ({At.AddYears(-1)}, {DeleteDocumentHandler.DeletedEventType}, {deleted}, 1), ({At}, {ChangeDocumentKeyHandler.EventType}, {renamed}, 1);
            """);
        await CompareAsync(
            w, "aud.SecurityEvent", 1_000, 99_000, true,
            n => w.Db.Database.ExecuteSqlAsync($$"""
                INSERT INTO aud.SecurityEvent (ChangedAt, EventType, DetailsJson, ChangedByUserId)
                SELECT DATEADD(second, n.N * 60, {{At.AddMonths(-3)}}), N'LoginSucceeded', N'{"userName":"somebody","address":"10.0.0.1"}', 1
                  FROM (SELECT TOP ({{n}}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                """),
            async () => Assert.EndsWith(
                "44", await new DocumentStore(w.Db).NextBusinessKeyAsync(project, 1, CancellationToken.None), StringComparison.Ordinal));
    }

    /// <summary>A saved binding asks whether a calculation of its tables went on meanwhile, not what has ever been calculated.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Finding", "I27")]
    public async Task Whether_a_run_overlaps_does_not_cost_the_runs_of_others(bool alsoRunning)
    {
        await using var w = await WorldAsync();
        await w.Db.Database.ExecuteSqlRawAsync("ALTER TABLE calc.CalculationRun NOCHECK CONSTRAINT ALL;");
        var store = new BindingMonthStore(w.Db);
        await CompareAsync(
            w, "calc.CalculationRun", 10, 4_990, true,
            async n =>
            {
                var had = await w.Db.CalculationRuns.CountAsync();
                await w.Db.Database.ExecuteSqlAsync($"""
                    INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                    SELECT {1_000_000 + had} + n.N, 202601, NULL, s.Status, {At}, {At.AddMinutes(1)}
                      FROM (SELECT TOP ({n}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                     CROSS JOIN (VALUES (N'Current'), (N'Superseded')) AS s (Status);
                    """);
            },
            async () => Assert.False(await store.RunOverlapsAsync([w.Doc.TableDefId], At.AddMinutes(-1), alsoRunning, CancellationToken.None)));
    }

    /// <summary>Before a binding is changed: the approved sheets of its table, among those of all templates.</summary>
    [Fact]
    [Trait("Finding", "I27")]
    public async Task The_approved_sheets_of_a_table_do_not_cost_those_of_other_templates()
    {
        await using var w = await WorldAsync();
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        var question = new Ecr.Application.Ports.BindingNumbersQuestion(w.Doc.TableDefId, w.Doc.ColumnDefIds[0], 1, "OUT", SwitchesOn: false);
        await CompareAsync(
            w, "wf.ApprovalState", 100, 9_900, true,
            n => StatesAsync(w with { Doc = other }, n, (byte)DocumentStatus.Approved, 12),
            async () => Assert.Empty(await new BindingMonthStore(w.Db).ListApprovedWithNumbersAsync(question, CancellationToken.None)));
    }

    /// <summary>The indexes of the questions above, also where the archive takes a whole part of the table over: there both tables have to be alike.</summary>
    [Theory]
    [InlineData("cfg.ColumnDef", "IX_ColumnDef_CascadeFromColumnId", "CascadeFromColumnId", "")]
    [InlineData("cfg.ColumnDef", "IX_ColumnDef_TableLookup", "TableDefId,DataType,IsDeleted,Ordinal", "")]
    [InlineData("doc.Document", "IX_Document_Template", "TemplateId,ProjectId", "")]
    [InlineData("doc.DocumentSheet", "IX_DocumentSheet_Document", "DocumentId", "")]
    [InlineData("ext.RowWindowValue", "IX_RowWindowValue_Map", "RowWindowMapId", "")]
    [InlineData("ext.RowWindowValue", "IX_RowWindowValue_Instance", "PeriodKey,TableInstanceId", "")]
    [InlineData("doc.PermitSegment", "IX_PermitSegment_Entry", "RegistryEntryId", "")]
    [InlineData("wf.ApprovalState", "IX_ApprovalState_NotApproved", "DocumentId,PeriodKey,SheetDefId", "([Status] IN ((0), (1), (3)))")]
    [InlineData("wf.ApprovalState", "IX_ApprovalState_WithoutBindings", "SheetDefId,DocumentId,PeriodKey", "([Status]=(2) AND [ApprovedBindingSetId] IS NULL)")]
    [InlineData("calc.CalculationRun", "IX_CalculationRun_CurrentMonth", "PeriodKey,ProjectId,DocumentId,CalcSubjectId", "([Status]='Current')")]
    [InlineData("calc.CalculationRun", "IX_CalculationRun_Month", "ProjectId,PeriodKey,DocumentId", "")]
    [InlineData("aud.SecurityEvent", "IX_SecurityEvent_Document", "EventType,ChangedAt", "([EventType] IN (N'DocumentDeleted', N'DocumentKeyChanged', N'DocumentVersionMigrated'))")]
    [InlineData("arc.AuditSecurityEvent", "IX_SecurityEvent_Document", "EventType,ChangedAt", "([EventType] IN (N'DocumentDeleted', N'DocumentKeyChanged', N'DocumentVersionMigrated'))")]
    [Trait("Finding", "H08")]
    public async Task The_index_of_the_question_is_there(string table, string name, string keys, string filter)
    {
        await using var db = sql.CreateContext();
        var found = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT((SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY k.key_ordinal)
                             FROM sys.index_columns AS k JOIN sys.columns AS c ON c.object_id = k.object_id AND c.column_id = k.column_id
                            WHERE k.object_id = i.object_id AND k.index_id = i.index_id AND k.key_ordinal > 0), '|', i.filter_definition, '|',
                          CASE WHEN i.data_space_id = (SELECT t.data_space_id FROM sys.indexes AS t WHERE t.object_id = i.object_id AND t.index_id < 2) THEN 'aligned' END) AS Value
              FROM sys.indexes AS i WHERE i.object_id = OBJECT_ID({table}) AND i.name = {name}
            """).ToListAsync();
        Assert.Equal([$"{keys}|{filter}|aligned"], found);
    }

    /// <summary>The list of documents asks for the runs of its month alone.</summary>
    [Fact]
    [Trait("Finding", "I05")]
    public async Task The_runs_of_a_month_do_not_cost_those_of_other_months()
    {
        const int Month = 209901;
        await using var w = await WorldAsync();
        await w.Db.Database.ExecuteSqlRawAsync("ALTER TABLE calc.CalculationRun NOCHECK CONSTRAINT ALL;");
        await w.Db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES ({w.Doc.ProjectId}, {Month}, NULL, N'Current', {At}, {At}), ({w.Doc.ProjectId}, {Month}, {w.Doc.DocumentId}, N'Current', {At}, {At});
            """);
        await CompareAsync(
            w, "calc.CalculationRun", 100, 4_900, true,
            async n =>
            {
                var had = await w.Db.CalculationRuns.CountAsync();
                await w.Db.Database.ExecuteSqlAsync($"""
                    INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                    SELECT 1000000, 209001 + n.N % 12, {had} + n.N, N'Current', {At}, {At.AddMinutes(1)}
                      FROM (SELECT TOP ({n}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                    """);
            },
            async () => Assert.Equal(2, (await StaleResultsMapCache.RunPartAsync(w.Db, Month, CancellationToken.None)).RunCount));
    }

    /// <summary>A mapping of time windows is deleted or changed: the numbers of the other mappings are not read.</summary>
    [Fact]
    [Trait("Finding", "H09")]
    public async Task The_values_of_a_window_mapping_do_not_cost_those_of_the_others()
    {
        await using var w = await WorldAsync();
        await w.Db.Database.ExecuteSqlRawAsync("ALTER TABLE ext.RowWindowValue NOCHECK CONSTRAINT ALL;");
        await WindowValuesAsync(w.Db, 3, map: 1_000_001, 202601);
        await CompareAsync(
            w, "ext.RowWindowValue", 100, 19_900, true,
            n => WindowValuesAsync(w.Db, n, map: 1_000_002, 202601),
            async () => Assert.Equal(3, await new RowWindowMapStore(w.Db).CountValuesAsync(1_000_001, CancellationToken.None)));
    }

    /// <summary>The hourly look for emptied cells reads the open months, not every window value ever collected.</summary>
    [Fact]
    [Trait("Finding", "H09")]
    public async Task The_hourly_look_for_emptied_cells_does_not_cost_the_closed_months()
    {
        await using var w = await WorldAsync();
        await w.Db.Database.ExecuteSqlRawAsync("ALTER TABLE ext.RowWindowValue NOCHECK CONSTRAINT ALL;");
        await w.Db.Periods.Where(p => p.PeriodKeyValue < 202001).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Closed));

        await w.Db.Periods.Where(p => p.ProjectId == w.Doc.ProjectId && p.PeriodKeyValue == w.Doc.PeriodKey.Value)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open)); // An open month, or the values are not asked for at all.

        // The old months share a partition with the closed one: each open month is one seek there, a level deeper when the partition has grown.
        var open = await w.Db.Periods.Where(p => p.State == PeriodState.Open || p.State == PeriodState.Grace).Select(p => p.PeriodKeyValue).Distinct().CountAsync();
        await CompareAsync(
            w, "ext.RowWindowValue", 100, 19_900, true,
            n => WindowValuesAsync(w.Db, n, map: 1_000_002, 201901),
            async () => Assert.Empty(await EmptiedWindowCells.TablesAsync(w.Db, false, 100, DateTime.UtcNow, null, CancellationToken.None)),
            seeks: open,
            count: () => PagesOfTableAsync(
                w.Db, "RowWindowValue", EmptiedWindowCells.TablesSql,
                [
                    .. EmptiedWindowCells.Shared(false).Cast<SqlParameter>(), new("@take", SqlDbType.Int) { Value = 100 },
                    new("@now", SqlDbType.DateTime2) { Value = DateTime.UtcNow }, new("@closed", SqlDbType.NVarChar, -1) { Value = "[]" },
                ]));
    }

    /// <summary>The hourly run leaves the record of every former reading of a window behind. The look for emptied cells does not read these.</summary>
    /// <remarks>Mutation: seek PK_RowWindowValue instead of the index of the current records.</remarks>
    [Fact]
    [Trait("Finding", "F401")]
    public async Task The_hourly_look_for_emptied_cells_does_not_cost_the_former_readings()
    {
        await using var w = await WindowsAsync();
        await WindowValuesAsync(w.Db, 100, map: 1_000_001, w.Doc.PeriodKey.Value);
        await CompareAsync(
            w, "ext.RowWindowValue", 100, 19_900, true,
            n => WindowValuesAsync(w.Db, n, map: 1_000_002, w.Doc.PeriodKey.Value, current: false),
            () => EmptiedWindowCells.TablesAsync(w.Db, false, 100, DateTime.UtcNow, null, CancellationToken.None),
            count: () => PagesOfTableAsync(
                w.Db, "RowWindowValue", EmptiedWindowCells.TablesSql,
                [
                    .. EmptiedWindowCells.Shared(false).Cast<SqlParameter>(), new("@take", SqlDbType.Int) { Value = 100 },
                    new("@now", SqlDbType.DateTime2) { Value = DateTime.UtcNow }, new("@closed", SqlDbType.NVarChar, -1) { Value = "[]" },
                ]));
    }

    /// <summary>The hourly look for late data reads the open months, not every window value ever collected.</summary>
    /// <remarks>Mutation: read all months and leave the closed ones out afterwards.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Finding", "F401")]
    public async Task The_hourly_look_for_late_data_does_not_cost_the_closed_months(bool freshStatistics)
    {
        await using var w = await WindowsAsync();
        var open = await w.Db.Periods.Where(p => p.State == PeriodState.Open || p.State == PeriodState.Grace).Select(p => p.PeriodKeyValue).Distinct().CountAsync();
        Assert.True(open > 0, "Without an open month the look reads nothing, and its price says nothing.");
        await CompareAsync(
            w, "ext.RowWindowValue", 100, 19_900, freshStatistics,
            n => WindowValuesAsync(w.Db, n, map: 1_000_002, 201901),
            () => Task.CompletedTask,
            seeks: open,
            count: () => PagesOfTableAsync(w.Db, "RowWindowValue", RowWindowRefetchJob.LateSql, [.. RowWindowRefetchJob.LateParameters(At).Cast<SqlParameter>()]));
    }

    /// <summary>A month is opened again: the records of its own tables are asked for, not the former readings nor the records of other tables.</summary>
    /// <remarks>Mutation: seek PK_RowWindowValue instead of the index of the current records.</remarks>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Card", "F417")]
    public async Task The_windows_of_an_opened_month_do_not_cost_the_records_of_others(bool freshStatistics, bool current)
    {
        await using var w = await WindowsAsync();
        var period = w.Doc.PeriodKey.Value;
        await w.Db.Database.ExecuteSqlAsync($"""
            ALTER TABLE ext.RowWindowMap NOCHECK CONSTRAINT ALL;
            INSERT INTO ext.RowWindowMap (TableDefId, TargetColumnDefId, StartColumnDefId, EndColumnDefId, Summary, IsStep, TargetUnitId, MinPercentGood, RefetchWithinDays, IsActive)
            VALUES ({w.Doc.TableDefId}, {w.Doc.ColumnDefIds[0]}, 1, 2, 0, 0, 1, 0, 2, 1);
            INSERT INTO ext.RowWindowValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, RowWindowMapId, SourceEntityId, SourceField, FromUtc, ToUtc,
                                            Summary, ComputedBy, TargetUnitId, PointCount, Status, RetrievedAt, IsCurrent)
            SELECT {period}, {w.Doc.TableInstanceId}, k.RowKey, {w.Doc.ColumnDefIds[0]}, CAST(SCOPE_IDENTITY() AS int), 1, N'tag', {At}, {At}, 0, 0, 1, 1,
                   N'Fetched', {At}, 1
              FROM (VALUES (N'R1'), (N'R2')) AS k (RowKey);
            """);
        await CompareAsync(
            w, "ext.RowWindowValue", 100, 19_900, freshStatistics,
            n => WindowValuesAsync(w.Db, n, map: 1_000_002, period, current),
            () => Task.CompletedTask,
            count: () => PagesOfTableAsync(
                w.Db, "RowWindowValue", MaterializationScheduler.OpenedSql,
                [.. MaterializationScheduler.OpenedParameters(w.Doc.ProjectId, [period], [(w.Doc.TableDefId, int.MaxValue)], documentId: null, At).Cast<SqlParameter>()]));
    }

    /// <summary>The month of the document is open, the oldest ones are closed.</summary>
    private async Task<World> WindowsAsync()
    {
        var w = await WorldAsync();
        await w.Db.Database.ExecuteSqlRawAsync("ALTER TABLE ext.RowWindowValue NOCHECK CONSTRAINT ALL;");
        await w.Db.Periods.Where(p => p.PeriodKeyValue < 202001).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Closed));
        await w.Db.Periods.Where(p => p.ProjectId == w.Doc.ProjectId && p.PeriodKeyValue == w.Doc.PeriodKey.Value)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        return w;
    }

    /// <summary>
    /// The pages of one table alone, for a text with temporary tables or table variables. What the server reads for these is not the same each time: the look
    /// for emptied cells was 1,500 pages, a hundred more or less.
    /// </summary>
    private static async Task<long> PagesOfTableAsync(EcrDbContext db, string table, string text, SqlParameter[] parameters)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        var messages = new List<string>();
        void Keep(object sender, SqlInfoMessageEventArgs args) => messages.Add(args.Message);
        connection.InfoMessage += Keep;
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{text}\nSET STATISTICS IO OFF;";
            command.Parameters.AddRange(parameters);
            await command.ExecuteNonQueryAsync(); // The messages do not reach an asynchronous reader.
        }
        finally
        {
            connection.InfoMessage -= Keep;
        }

        var reads = messages.SelectMany(m => Reads().Matches(m)).Where(m => m.Groups[1].Value == table).ToList();
        Assert.NotEmpty(reads);
        return reads.Sum(m => long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>The plan the server took: rows, runs and what each step does. For the message of a red test.</summary>
    private static async Task<string> PlanAsync(EcrDbContext db, string text, SqlParameter[] parameters)
    {
        await using var command = ((SqlConnection)db.Database.GetDbConnection()).CreateCommand();
        command.Transaction = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = $"SET STATISTICS PROFILE ON;\n{text}\nSET STATISTICS PROFILE OFF;";
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync();
        var steps = new List<string>();
        do
        {
            if (reader.FieldCount < 3 || reader.GetName(2) != "StmtText")
            {
                continue;
            }

            while (await reader.ReadAsync())
            {
                steps.Add($"{reader.GetValue(0)}/{reader.GetValue(1)} {reader.GetString(2)}");
            }
        }
        while (await reader.NextResultAsync());
        return string.Join('\n', steps.Skip(1)); // The first one is the text of the question.
    }

    [GeneratedRegex(@"Table '(\w+)[^']*'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Reads();

    private static Task<int> WindowValuesAsync(EcrDbContext db, int count, int map, int period, bool current = true)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO ext.RowWindowValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, RowWindowMapId, SourceEntityId, SourceField, FromUtc, ToUtc,
                                            Summary, ComputedBy, TargetUnitId, PointCount, Status, RetrievedAt, IsCurrent)
            SELECT {period}, 9000000000 + {map}, NEWID(), 1, {map}, 1, N'tag', {At}, {At}, 0, 0, 1, 1, N'Fetched', {At}, {current}
              FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
            """);

    /// <summary>States of new documents of the project, so many months of each.</summary>
    private static Task<int> StatesAsync(World w, int count, byte status, int months)
        => w.Db.Database.ExecuteSqlAsync($"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new
            SELECT d.ProjectId, LEFT(CONVERT(nvarchar(36), NEWID()), 30), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (({count} + {months} - 1) / {months}) 1 AS One FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
             WHERE d.Id = {w.Doc.DocumentId};
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, SubmittedAt, SubmittedByUserId)
            SELECT TOP ({count}) n.Id, {w.Doc.SheetDefId}, 202500 + m.M, {status}, {At}, 1
              FROM @new AS n
             CROSS JOIN (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS m (M)
             WHERE m.M <= {months};
            UPDATE STATISTICS doc.Document;
            """);

    private static Task<int> JournalAsync(EcrDbContext db, long document, int period, int count, DateTime from, int stepSeconds, int firstRow = 0)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT DATEADD(second, n.N * {stepSeconds}, {from}), {period}, {document}, {firstRow} + n.N, N'R1', 1, N'1', N'2', 1, N'UserEdit'
              FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
            """);

    private async Task CompareAsync(World w, string table, int few, int more, bool freshStatistics, Func<int, Task> add, Func<Task> ask, int seeks = 0, Func<Task<long>>? count = null, Func<Task<string>>? plan = null, int? most = null)
    {
        var refresh = $"UPDATE STATISTICS {table};";
        await add(few);
        await w.Db.Database.ExecuteSqlRawAsync(refresh);
        var small = await CountAsync();
        await add(more);
        if (freshStatistics)
        {
            await w.Db.Database.ExecuteSqlRawAsync(refresh);
        }

        var large = await CountAsync();
        output.WriteLine($"{table}, {few} -> {few + more}: {small} -> {large} pages");
        var dearer = large > small + Deeper + seeks || large > most; // A price that is high from the start does not grow.
        Assert.False(dearer, $"{table}, {few} -> {few + more}: {small} -> {large} pages\n{(dearer && plan is not null ? await plan() : string.Empty)}");

        async Task<long> CountAsync()
        {
            if (count is null)
            {
                return await PagesAsync(w.Db, ask);
            }

            await ask();
            return await count();
        }
    }

    private static async Task<long> PagesAsync(EcrDbContext db, Func<Task> ask)
    {
        return (await PagesOf.SmallestAsync(db, async () =>
        {
            await ask();
            return true;
        })).Pages;
    }

    private static async Task<long> FirstAsync(EcrDbContext db, string text, int column, SqlParameter[] parameters, int result)
    {
        await using var command = (SqlCommand)db.Database.GetDbConnection().CreateCommand();
        command.Transaction = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = text;
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync();
        for (var i = 0; i < result; i++)
        {
            await reader.NextResultAsync();
        }

        Assert.True(await reader.ReadAsync());
        return reader.GetInt64(column);
    }

    private static Task<long> FirstAsync(EcrDbContext db, string text, int column, params SqlParameter[] parameters)
        => FirstAsync(db, text, column, parameters, result: 0);

    private static SqlParameter Moment(string name, DateTime at) => new(name, SqlDbType.DateTime2) { Scale = 3, Value = at };

    private static string Json<T>(T value) => JsonSerializer.Serialize(value);

    private async Task<World> WorldAsync(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        var db = sql.CreateContext(interceptors);
        db.Database.SetCommandTimeout(300);
        return new World(doc, db, await db.Database.BeginTransactionAsync());
    }

    /// <summary>A document and a transaction that is rolled back.</summary>
    private sealed record World(TestDocument Doc, EcrDbContext Db, IDbContextTransaction Transaction) : IAsyncDisposable
    {
        /// <summary>The connection is open: commands beside the context use its transaction.</summary>
        public Task ReadableAsync() => Db.Database.OpenConnectionAsync();

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Db.DisposeAsync();
        }
    }
}
