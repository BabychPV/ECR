using System.Collections.Concurrent;
using System.Globalization;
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
    [InlineData(SmallRange)]
    [InlineData(DocumentVersionMigrationStore.DefaultRangeRows)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_does_not_wait_for_what_another_project_holds(int rangeRows)
    {
        var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        var (b, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
        await using var other = await OpenAsync().ConfigureAwait(true);
        await RunAsync(other, AlternatingRowsSql(a, b, 2_000)).ConfigureAwait(true);
        await RunAsync(other, IndexAroundSql(a, b)).ConfigureAwait(true);
        var before = await AggregatesAsync(a).ConfigureAwait(true);
        var plan = OnlyLabelsPlan(a, rowsA, (TurnRows * 3L) + 2);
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
            await new DocumentVersionMigrationStore(db) { RangeRows = rangeRows, RangeObserver = stats.Add }
                .MoveDataAsync(a.Doc.ProjectId, a.TargetVersionId, plan, null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);
        }

        await RunAsync(other, "ROLLBACK").ConfigureAwait(true);
        Assert.Contains(stats, x => x is { Kind: "cells", Rows: > 0 });
        Assert.Contains(stats, x => x is { Kind: "index", Rows: > 0 });
        await CompleteMoveAsync(a, plan).ConfigureAwait(true);
        Assert.Equal(a.TargetVersionId, await ProjectVersionAsync(a).ConfigureAwait(true));
        Assert.Equal(before, await AggregatesAsync(a).ConfigureAwait(true));
    }

    /// <summary>
    /// A person edits another project without a pause while the project moves, the row and then its cells: neither side ever loses a deadlock.
    /// </summary>
    /// <remarks>MUTATION: the statements over the bounds of the range again - victims, red.</remarks>
    [Theory]
    [InlineData(SmallRange)]
    [InlineData(DocumentVersionMigrationStore.DefaultRangeRows)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task An_edit_in_another_project_and_a_range_never_meet_in_a_deadlock(int rangeRows)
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
        var move = Task.Run(() => MoveInStepsAsync(a, rowsA, rangeRows));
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
    }

    /// <summary>
    /// The same number of rows of another project, once before the rows of this one and once between them: a range in the middle reads the
    /// same pages. One case moves its rows, one removes half of them.
    /// </summary>
    /// <remarks>MUTATION: the statements over the bounds of the range again - ten foreign rows are read for each own one, red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_reads_no_cells_of_another_project(bool removes)
    {
        var apart = await PagesOfMiddleRangesAsync(removes, between: false).ConfigureAwait(true);
        var between = await PagesOfMiddleRangesAsync(removes, between: true).ConfigureAwait(true);

        Assert.True(between.Changed >= 1_000 && between.Changed == apart.Changed, $"Changed {apart.Changed} and {between.Changed}.");
        Assert.True(between.Pages <= apart.Pages * 1.5, $"Pages {apart.Pages} apart, {between.Pages} between.");
    }

    /// <summary>The values of the search index of other documents between the own ones are not read either.</summary>
    /// <remarks>MUTATION: the list of the own ids by a scan of the bounds - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_of_the_index_reads_no_values_of_another_project()
    {
        var pages = new long[2];
        for (var i = 0; i < 2; i++)
        {
            var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
            var (b, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(true);
            await using (var connection = await OpenAsync().ConfigureAwait(true))
            {
                await RunAsync(connection, IndexAroundSql(a, b)).ConfigureAwait(true);
                if (i == 1)
                {
                    await RunAsync(connection, ForeignIndexSql(b)).ConfigureAwait(true);
                    await RunAsync(connection, IndexAroundSql(a, b)).ConfigureAwait(true); // one own value after them
                }

                await RunAsync(connection, "UPDATE STATISTICS doc.DocumentIndexValue;").ConfigureAwait(true);
            }

            var stats = new List<MigrationRangeStat>();
            await MoveRangesAsync(a, rowsA, stats).ConfigureAwait(true);
            var range = Assert.Single(stats, x => x.Kind == "index");
            Assert.Equal(2, range.Rows);
            pages[i] = range.LogicalReads;
        }

        Assert.True(pages[1] <= pages[0] + 300, $"Pages {pages[0]} alone, {pages[1]} with the others.");
    }

    private async Task<(long Pages, long Changed)> PagesOfMiddleRangesAsync(bool removes, bool between)
    {
        const int own = 2_000;
        var (a, rowsA) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(false);
        var (b, _) = await ArrangeRangeVolumeAsync(TurnRows).ConfigureAwait(false);
        await using var connection = await OpenAsync().ConfigureAwait(false);
        await RunAsync(connection, MixedRowsSql(a, b, own, between)).ConfigureAwait(false);
        await RunAsync(connection, "UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.CellValue;").ConfigureAwait(false);
        var plan = OnlyLabelsPlan(a, rowsA, (TurnRows * 3L) + 2);
        if (removes)
        {
            plan = plan with { Rows = new Dictionary<int, int> { [a.Doc.RowDefIds[0]] = rowsA[0] } };
        }

        var stats = new ConcurrentQueue<MigrationRangeStat>();
        await BeginAsync(a, plan).ConfigureAwait(false);
        await using var db = Context();
        await new DocumentVersionMigrationStore(db) { RangeRows = 500, RangeObserver = stats.Enqueue }
            .MoveDataAsync(a.Doc.ProjectId, a.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(false);
        var middle = stats.Where(x => x is { Kind: "cells", Index: 1 or 2 }).ToList();
        Assert.Equal(2, middle.Count);
        return (middle.Sum(x => x.LogicalReads), middle.Sum(x => x.Rows));
    }

    /// <summary>Own rows of two row definitions in turn and ten times as many of the other project, two cells in each row.</summary>
    private static string MixedRowsSql(Scenario a, Scenario b, int own, bool between)
        => string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY, Own bit NOT NULL);
            DECLARE @n TABLE (I int NOT NULL PRIMARY KEY, Own bit NOT NULL);
            INSERT @n (I, Own)
            SELECT i, IIF({(between ? "i % 11 = 0" : $"i > {own * 10}")}, 1, 0)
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

    /// <summary>Thirty thousand wide values of the index in ten thousand documents of the other project.</summary>
    private static string ForeignIndexSql(Scenario b)
        => string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY);
            INSERT doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new (Id)
            SELECT d.ProjectId, CONCAT(d.BusinessKey, N'-', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
            FROM   doc.Document d
            CROSS JOIN (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_columns x CROSS JOIN sys.all_columns y) n
            WHERE  d.Id = {b.Doc.DocumentId};
            INSERT doc.DocumentIndexValue (DocumentId, ColumnDefId, ValueString)
            SELECT n.Id, c.Id, REPLICATE(N'x', 300)
            FROM   @new n CROSS JOIN cfg.ColumnDef c
            WHERE  c.Id IN ({b.Doc.ColumnDefIds[0]}, {b.Doc.ColumnDefIds[1]}, {b.Doc.ColumnDefIds[2]});
            """);
}
