using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The row ids of all projects alternate, so between the bounds of a range lie rows of the others. A range neither waits for them nor reads
/// their cells.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// Another project holds a row, its cells, its style, its formula mark and a value of the index, all between the bounds: the ranges end
    /// all the same.
    /// </summary>
    /// <remarks>MUTATION: any statement of a range over its bounds again - the range waits for the other project, red by the time limit.</remarks>
    [Theory]
    [InlineData(SmallRange, false)]
    [InlineData(DocumentVersionMigrationStore.DefaultRangeCells, false)]
    [InlineData(DocumentVersionMigrationStore.DefaultRangeCells, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_does_not_wait_for_what_another_project_holds(int rangeCells, bool monthColumn)
    {
        var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var (b, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        await using var other = await OpenAsync().ConfigureAwait(true);
        await RunAsync(other, AlternatingRowsSql(a, b, 2_000)).ConfigureAwait(true);
        await RunAsync(other, IndexAroundSql(a, b)).ConfigureAwait(true);
        var before = await AggregatesAsync(a).ConfigureAwait(true);
        var plan = OnlyLabelsPlan(a, rowsA, (TurnRows * 3L) + 2);
        if (monthColumn)
        {
            // The third column goes to a column of the month, so the statements for those have work as well.
            var third = plan.Columns[2];
            plan = plan with
            {
                Columns = [.. plan.Columns.Take(2)],
                MonthColumns = [new VersionMigrationMonthColumn(third.SourceColumnDefId, a.Doc.PeriodKey.Value % 100, third.TargetColumnDefId, third.TargetTableDefId)],
            };
        }

        await BeginAsync(a, plan).ConfigureAwait(true);

        await RunAsync(other, string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @p int = {b.Doc.PeriodKey.Value};
            DECLARE @held TABLE (Id bigint NOT NULL PRIMARY KEY);
            INSERT @held SELECT Id FROM doc.TableRow WHERE PeriodKey = @p AND TableInstanceId = {b.Doc.TableInstanceId} AND Id % 50 < 2;
            IF @@ROWCOUNT < 20 THROW 50000, N'Too few rows are held.', 1;
            INSERT doc.CellStyle (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, IsBold, UpdatedByUserId, UpdatedAt)
            SELECT @p, h.Id, {b.Doc.ColumnDefIds[2]}, '#ABCDEF', 0, {b.UserId}, SYSUTCDATETIME() FROM @held h;
            INSERT doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetAt, SetByUserId, SourceKind)
            SELECT @p, h.Id, {b.Doc.ColumnDefIds[2]}, {b.Doc.TableInstanceId}, N'held', SYSUTCDATETIME(), {b.UserId}, 0 FROM @held h;
            BEGIN TRANSACTION;
            UPDATE r SET r.ModifiedAt = r.ModifiedAt FROM @held h JOIN doc.TableRow r ON r.PeriodKey = @p AND r.Id = h.Id;
            UPDATE c SET c.IsEmpty = c.IsEmpty FROM @held h JOIN doc.CellValue c ON c.PeriodKey = @p AND c.TableRowId = h.Id;
            UPDATE s SET s.IsBold = s.IsBold FROM @held h JOIN doc.CellStyle s ON s.PeriodKey = @p AND s.TableRowId = h.Id;
            UPDATE o SET o.SetAt = o.SetAt FROM @held h JOIN doc.CellFormulaOverride o ON o.PeriodKey = @p AND o.TableRowId = h.Id;
            UPDATE doc.DocumentIndexValue SET ValueString = ValueString WHERE DocumentId = {b.Doc.DocumentId};
            """)).ConfigureAwait(true);
        var stats = new List<MigrationRangeStat>();
        await using (var db = Context())
        {
            await new DocumentVersionMigrationStore(db) { RangeCells = rangeCells, RangeObserver = stats.Add }
                .MoveDataAsync(a.Doc.ProjectId, a.TargetVersionId, plan, null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);
        }

        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        Assert.Contains(stats, x => x is { Kind: "cells", Rows: > 0 });
        Assert.Contains(stats, x => x is { Kind: "index", Rows: > 0 });
        await CompleteMoveAsync(a, plan).ConfigureAwait(true);
        Assert.Equal(a.TargetVersionId, await ProjectVersionAsync(a).ConfigureAwait(true));
        Assert.Equal(before, await AggregatesAsync(a).ConfigureAwait(true));
        await FreeRowsAsync(a, b).ConfigureAwait(true);
    }

    /// <summary>
    /// A person changes filled cells of another project without a pause while the project moves, the row and then its cells: neither side loses a
    /// deadlock. Filling EMPTY cells is another matter, see <see cref="Empty_cells_filled_next_to_moved_rows_are_all_there"/>.
    /// </summary>
    /// <remarks>MUTATION: the statements over the bounds of the range again - victims, red.</remarks>
    [Theory]
    [InlineData(SmallRange)]
    [InlineData(DocumentVersionMigrationStore.DefaultRangeCells)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task An_edit_of_filled_cells_in_another_project_meets_no_range_in_a_deadlock(int rangeCells)
    {
        var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var (b, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var (c, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        await using var person = await OpenAsync().ConfigureAwait(true);
        await RunAsync(person, AlternatingRowsSql(a, b, 10_000)).ConfigureAwait(true);
        await RunAsync(person, "UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue;").ConfigureAwait(true);
        var row = await LastRowAsync(c).ConfigureAwait(true); // it lies between the first rows of the migrated project and the others
        var edit = string.Create(CultureInfo.InvariantCulture, $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            UPDATE doc.TableRow SET ModifiedAt = ModifiedAt WHERE PeriodKey = {c.Doc.PeriodKey.Value} AND Id = {row};
            UPDATE doc.CellValue SET IsEmpty = IsEmpty WHERE PeriodKey = {c.Doc.PeriodKey.Value} AND TableRowId = {row};
            COMMIT;
            """);
        using var watch = new SqlDeadlockWatch("DECLARE @removedRows");
        var move = Task.Run(() => MoveInStepsAsync(a, rowsA, rangeCells));
        var edits = 0;
        while (!move.IsCompleted)
        {
            await RunAsync(person, edit).ConfigureAwait(true);
            edits++;
            await Task.Delay(5).ConfigureAwait(true);
        }

        await move.ConfigureAwait(true);
        Assert.Empty(watch.Victims);
        Assert.True(edits >= 20, $"Only {edits} edits.");
        Assert.True(watch.Seen >= 1, "The watch saw no range.");
        Assert.Equal(a.TargetVersionId, await ProjectVersionAsync(a).ConfigureAwait(true));
        await FreeRowsAsync(a, b).ConfigureAwait(true);
    }

    /// <summary>Ten rows of another project lie before each own one: a range reads only the cells of its own rows, whether it moves rows or removes them.</summary>
    /// <remarks>
    /// Rows by the actual plan, not pages: a scan of the bounds may cost fewer pages than the seeks.
    /// MUTATION: the statements over the bounds of the range again - the foreign cells are read, red.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_reads_no_cells_of_another_project(bool removes)
    {
        const int range = 2_000;
        var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var (b, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        await using var connection = await OpenAsync().ConfigureAwait(true);
        await RunAsync(connection, MixedRowsSql(a, b, range * 3)).ConfigureAwait(true);
        await RunAsync(connection, "UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue;").ConfigureAwait(true);
        var plan = OnlyLabelsPlan(a, rowsA, (TurnRows * 3L) + 2);
        if (removes)
        {
            plan = plan with { Rows = new Dictionary<int, int> { [a.Doc.RowDefIds[0]] = rowsA[0] } };
        }

        await BeginAsync(a, plan).ConfigureAwait(true);
        using var plans = new RangePlans(sql.ConnectionString, "DECLARE @removedRows", skip: 1); // the second range: own rows of two cells each
        await using var db = Context();
        await new DocumentVersionMigrationStore(db) { RangeCells = range * 2 }
            .MoveDataAsync(a.Doc.ProjectId, a.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(true);

        Assert.DoesNotContain(plans.Steps, x => x.Statement.StartsWith("INSERT @instances", StringComparison.Ordinal)); // the tables of the whole move
        Assert.Contains(plans.Steps, x => x is { Table: "CellValue", Rows: range * 2 });
        Assert.All(plans.Steps.Where(x => x.Table is "CellValue" or "CellStyle" or "CellFormulaOverride"), x => Assert.True(x.Rows <= range * 2, x.ToString()));
        var changes = plans.Steps.Where(x => x.Table == "TableRow" && x.Statement.StartsWith("UPDATE", StringComparison.Ordinal)).ToList();
        Assert.Contains(changes, x => x.Rows == range);
        Assert.All(changes, x => Assert.True(x.Rows <= range, x.ToString()));
        await FreeRowsAsync(a, b).ConfigureAwait(true);
    }

    /// <summary>The values of the search index of other documents between the own ones are not read either.</summary>
    /// <remarks>
    /// Holds the plan: on these numbers the statements over the bounds were sought by document too, so that change alone stays green here (it is red
    /// in <see cref="A_range_does_not_wait_for_what_another_project_holds"/>).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_of_the_index_reads_no_values_of_another_project()
    {
        var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var (b, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        await using (var connection = await OpenAsync().ConfigureAwait(true))
        {
            await RunAsync(connection, ForeignIndexSql(b)).ConfigureAwait(true);
            await RunAsync(connection, IndexAroundSql(a, b)).ConfigureAwait(true); // one own value after them
            await RunAsync(connection, "UPDATE STATISTICS doc.DocumentIndexValue;").ConfigureAwait(true);
        }

        using var plans = new RangePlans(sql.ConnectionString, "SET    x.ColumnDefId = m.n", skip: 0);
        var stats = new List<MigrationRangeStat>();
        await MoveRangesAsync(a, rowsA, stats).ConfigureAwait(true);

        Assert.Equal(2, Assert.Single(stats, x => x.Kind == "index").Rows);
        Assert.DoesNotContain(plans.Steps, x => x.Table is "TableInstance" or "Period");
        Assert.Contains(plans.Steps, x => x is { Table: "DocumentIndexValue", Rows: 2 });
        Assert.All(plans.Steps.Where(x => x.Table == "DocumentIndexValue"), x => Assert.True(x.Rows <= 10, x.ToString()));
    }

    /// <summary>
    /// Runs one range on a connection of its own just before the migration does, keeps its actual plans and rolls it back: the plans are those
    /// of the real work, not of a range that has nothing left to do.
    /// </summary>
    private sealed class RangePlans : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _connectionString;
        private readonly string _watched;
        private readonly List<IDisposable> _subscriptions = [];
        private int _skip;

        public RangePlans(string connectionString, string watched, int skip)
        {
            (_connectionString, _watched, _skip) = (connectionString, watched, skip);
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public List<PlanStep> Steps { get; } = [];

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key != "Microsoft.Data.SqlClient.WriteCommandBefore"
                || value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is not SqlCommand command
                || !command.CommandText.Contains(_watched, StringComparison.Ordinal)
                || command.CommandText.StartsWith("SET STATISTICS", StringComparison.Ordinal)
                || _skip-- != 0)
            {
                return;
            }

            var recorder = new PlanRecorder();
            recorder.Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            Task.Run(async () =>
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync().ConfigureAwait(false);
                Steps.AddRange(await PlanStep.ReplayAsync(connection, transaction, recorder).ConfigureAwait(false));
                await transaction.RollbackAsync().ConfigureAwait(false);
            }).Wait(TimeSpan.FromMinutes(2));
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose() => _subscriptions.ForEach(s => s.Dispose());
    }

    /// <summary>
    /// Deletes the rows of the documents with all they hold: the tests here write tens of thousands, and the files of the shared
    /// database have a limit (<see cref="SharedDataCleanup"/>).
    /// </summary>
    private async Task FreeRowsAsync(params Scenario[] scenarios)
    {
        await using var connection = await OpenAsync().ConfigureAwait(false);
        foreach (var s in scenarios)
        {
            await RunAsync(connection, string.Create(CultureInfo.InvariantCulture, $"""
                DECLARE @some TABLE (Id bigint NOT NULL PRIMARY KEY);
                WHILE 1 = 1
                BEGIN
                    DELETE @some;
                    INSERT @some (Id) SELECT TOP (5000) Id FROM doc.TableRow WHERE PeriodKey = {s.Doc.PeriodKey.Value} AND TableInstanceId = {s.Doc.TableInstanceId};
                    IF @@ROWCOUNT = 0 BREAK;
                    DELETE x FROM @some i JOIN doc.CellStyle x ON x.PeriodKey = {s.Doc.PeriodKey.Value} AND x.TableRowId = i.Id OPTION (RECOMPILE);
                    DELETE x FROM @some i JOIN doc.CellFormulaOverride x ON x.PeriodKey = {s.Doc.PeriodKey.Value} AND x.TableRowId = i.Id OPTION (RECOMPILE);
                    DELETE x FROM @some i JOIN doc.CellValue x ON x.PeriodKey = {s.Doc.PeriodKey.Value} AND x.TableRowId = i.Id OPTION (RECOMPILE);
                    DELETE x FROM @some i JOIN doc.TableRow x ON x.PeriodKey = {s.Doc.PeriodKey.Value} AND x.Id = i.Id OPTION (RECOMPILE);
                    CHECKPOINT;
                END;
                """)).ConfigureAwait(false);
        }
    }

    /// <summary>Own rows of two row definitions in turn and ten times as many of the other project, two cells in each row.</summary>
    private static string MixedRowsSql(Scenario a, Scenario b, int own)
        => string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY, Own bit NOT NULL);
            DECLARE @n TABLE (I int NOT NULL PRIMARY KEY, Own bit NOT NULL);
            INSERT @n (I, Own)
            SELECT i, IIF(i % 11 = 0, 1, 0)
            FROM   (SELECT TOP ({own * 11}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_columns x CROSS JOIN sys.all_columns y) z;
            DECLARE @first bigint, @value sql_variant;
            EXEC sys.sp_sequence_get_range @sequence_name = N'doc.TableRowSeq', @range_size = {own * 11}, @range_first_value = @value OUTPUT;
            SET @first = CAST(@value AS bigint);
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            OUTPUT inserted.Id, IIF(inserted.TableInstanceId = {a.Doc.TableInstanceId}, 1, 0) INTO @new (Id, Own)
            SELECT {a.Doc.PeriodKey.Value}, @first + n.I - 1, IIF(n.Own = 1, {a.Doc.TableInstanceId}, {b.Doc.TableInstanceId}), CONCAT(N'M', n.I),
                   CASE WHEN n.Own = 0 THEN {b.Doc.RowDefIds[0]} WHEN n.I % 2 = 0 THEN {a.Doc.RowDefIds[0]} ELSE {a.Doc.RowDefIds[1]} END,
                   1000 + n.I, 0, 0, SYSUTCDATETIME()
            FROM   @n n;
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT {a.Doc.PeriodKey.Value}, r.Id, c.ColumnDefId, c.TableDefId, 1.5, 0, 0
            FROM   @new r
            JOIN   (VALUES (1, {a.Doc.ColumnDefIds[1]}, {a.Doc.TableDefId}), (1, {a.Doc.ColumnDefIds[2]}, {a.Doc.TableDefId}),
                           (0, {b.Doc.ColumnDefIds[1]}, {b.Doc.TableDefId}), (0, {b.Doc.ColumnDefIds[2]}, {b.Doc.TableDefId})) AS c(Own, ColumnDefId, TableDefId) ON c.Own = r.Own;
            """);

    /// <summary>The own values of the index anew, with those of the other document between them.</summary>
    private static string IndexAroundSql(Scenario a, Scenario b)
        => string.Create(CultureInfo.InvariantCulture, $"""
            DELETE doc.DocumentIndexValue WHERE DocumentId = {a.Doc.DocumentId} AND ColumnDefId = {a.Doc.ColumnDefIds[1]};
            IF NOT EXISTS (SELECT 1 FROM doc.DocumentIndexValue WHERE DocumentId = {b.Doc.DocumentId} AND ColumnDefId = {b.Doc.ColumnDefIds[2]})
                INSERT doc.DocumentIndexValue (DocumentId, ColumnDefId, ValueString) VALUES ({b.Doc.DocumentId}, {b.Doc.ColumnDefIds[2]}, N'between');
            INSERT doc.DocumentIndexValue (DocumentId, ColumnDefId, ValueString) VALUES ({a.Doc.DocumentId}, {a.Doc.ColumnDefIds[1]}, N'after');
            """);

    /// <summary>Three thousand values of the index in a thousand documents of the other project.</summary>
    private static string ForeignIndexSql(Scenario b)
        => string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY);
            INSERT doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new (Id)
            SELECT d.ProjectId, CONCAT(d.BusinessKey, N'-', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
            FROM   doc.Document d
            CROSS JOIN (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_columns x CROSS JOIN sys.all_columns y) n
            WHERE  d.Id = {b.Doc.DocumentId};
            INSERT doc.DocumentIndexValue (DocumentId, ColumnDefId, ValueString)
            SELECT n.Id, c.Id, N'x'
            FROM   @new n CROSS JOIN cfg.ColumnDef c
            WHERE  c.Id IN ({b.Doc.ColumnDefIds[0]}, {b.Doc.ColumnDefIds[1]}, {b.Doc.ColumnDefIds[2]});
            """);
}
