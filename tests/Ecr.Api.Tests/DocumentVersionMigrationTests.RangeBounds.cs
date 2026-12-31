using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A range is bounded by its cells, not by its rows: none may take the lock of a whole table.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>The rows of the test one after another: how many values each has, and how many styles without a value.</summary>
    private static readonly (int Values, int Styles)[] BoundRows = [(3, 0), (1, 0), (1, 0), (2, 0), (0, 0), (1, 0), (0, 2), (1, 0), (3, 0)];

    /// <remarks>
    /// MUTATION: a row counts as one, or its styles do not count, or a row that is too big joins the range before it, or a full range is cut
    /// after the row and not before it - other groups, red.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_range_holds_no_more_cells_than_its_limit_and_a_bigger_row_is_alone()
    {
        const int limit = 2;
        var (s, targetRows) = await ArrangeRangeVolumeAsync(1).ConfigureAwait(true);
        var before = await LastRowAsync(s).ConfigureAwait(true);
        foreach (var (values, styles) in BoundRows)
        {
            await using var connection = await OpenAsync().ConfigureAwait(true);
            await RunAsync(connection, BoundRowSql(s, values, styles)).ConfigureAwait(true);
        }

        var ids = await RowIdsAfterAsync(s, before).ConfigureAwait(true);
        Assert.Equal(BoundRows.Length, ids.Count);
        var plan = OnlyLabelsPlan(s, targetRows, 5);
        await BeginAsync(s, plan).ConfigureAwait(true);
        var bounds = new List<long>();
        await using (var db = Context())
        {
            await new DocumentVersionMigrationStore(db) { RangeCells = limit, RangeObserver = AfterRange }
                .MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(true);
        }

        var groups = ids.Select((id, i) => (Range: bounds.FindIndex(b => b >= id), Row: i)).GroupBy(x => x.Range).Select(g => string.Join('+', g.Select(x => x.Row)));
        Assert.Equal("0 | 1+2 | 3 | 4+5 | 6 | 7 | 8", string.Join(" | ", groups));

        void AfterRange(MigrationRangeStat stat)
        {
            if (stat.Kind == "cells")
            {
                bounds.Add(ReadBigint($"SELECT TRY_CAST(JSON_VALUE(ExternalSettingsJson, '$.wmCellsHi') AS bigint) FROM doc.Project WHERE Id = {s.Doc.ProjectId}"));
            }
        }
    }

    /// <summary>No range of the size of the product takes the lock of a whole table, whether it moves all cells or removes those of a column.</summary>
    /// <remarks>MUTATION: <c>DefaultRangeCells</c> of 15,000 (5,000 rows, as it was) - tables are locked, red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task No_range_takes_the_lock_of_a_whole_table(bool removesColumn)
    {
        const int rows = 6_000;
        var (s, targetRows) = await ArrangeRangeVolumeAsync(rows).ConfigureAwait(true);
        await using (var connection = await OpenAsync().ConfigureAwait(true))
        {
            await RunAsync(connection, ForeignIndexSql(s)).ConfigureAwait(true); // values of the index, here of the project itself
        }

        var plan = OnlyLabelsPlan(s, targetRows, (rows * 3L) + 2);
        if (removesColumn)
        {
            plan = plan with { Columns = [.. plan.Columns.Take(2)] };
        }

        await BeginAsync(s, plan).ConfigureAwait(true);
        var stats = new List<MigrationRangeStat>();
        var before = await TableLocksAsync().ConfigureAwait(true);
        await using (var db = Context())
        {
            await new DocumentVersionMigrationStore(db) { RangeObserver = stats.Add }
                .MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(true);
        }

        Assert.Equal(before, await TableLocksAsync().ConfigureAwait(true));
        Assert.True(stats.Where(x => x.Kind == "cells").Sum(x => x.Rows) >= rows * 4L, "The ranges moved too little.");
        Assert.True(stats.Where(x => x.Kind == "index").Sum(x => x.Rows) >= 3_000, "The ranges of the index moved too little.");
        await FreeRowsAsync(s).ConfigureAwait(true);
    }

    /// <summary>A move that began with bounds of another size goes on from its watermark: nothing is moved twice, nothing is left out.</summary>
    /// <remarks>MUTATION: a range that crosses the watermark is left out - cells stay on the old columns, red.</remarks>
    [Theory]
    [InlineData(700, 60)]
    [InlineData(60, 700)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task A_move_goes_on_from_a_watermark_of_ranges_of_another_size(int first, int second)
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(600).ConfigureAwait(true);
        var before = await AggregatesAsync(s).ConfigureAwait(true);
        var plan = OnlyLabelsPlan(s, targetRows, (600 * 3L) + 2);
        await BeginAsync(s, plan).ConfigureAwait(true);
        using var stop = new CancellationTokenSource();
        var done = new List<MigrationRangeStat>();
        await using (var db = Context())
        {
            var store = new DocumentVersionMigrationStore(db) { RangeCells = first, RangeObserver = StopAfterSecond };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => store.MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, stop.Token)).ConfigureAwait(true);
        }

        var moved = await ScalarAsync(
            "SELECT COUNT(*) FROM doc.CellValue cv JOIN doc.TableRow r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId "
            + "WHERE cv.PeriodKey = @pk AND r.TableInstanceId = @ti AND cv.TableDefId = @td", s, target: true).ConfigureAwait(true);
        Assert.InRange(moved, 1, 1_600);

        var rest = new List<MigrationRangeStat>();
        await BeginAsync(s, plan).ConfigureAwait(true);
        await using (var db = Context())
        {
            await new DocumentVersionMigrationStore(db) { RangeCells = second, RangeObserver = rest.Add }
                .MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(true);
        }

        // Every cell, style and row once: three cells and the row for each, a style for each second one, and the rows of the arrangement.
        Assert.InRange(done.Concat(rest).Where(x => x.Kind == "cells").Sum(x => x.Rows), 600 * 4L, (600 * 4L) + 310);
        await CompleteMoveAsync(s, plan).ConfigureAwait(true);
        Assert.Equal(before, await AggregatesAsync(s).ConfigureAwait(true));
        Assert.Equal(s.TargetVersionId, await ProjectVersionAsync(s).ConfigureAwait(true));

        void StopAfterSecond(MigrationRangeStat stat)
        {
            done.Add(stat);
            if (stat is { Kind: "cells", Index: 1 })
            {
                stop.Cancel();
            }
        }
    }

    /// <summary>The lease lasts for a move of many small ranges: each finished one extends it to its whole length.</summary>
    /// <remarks>MUTATION: a range that does not extend the lease - the one before left it a minute, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task Each_of_many_small_ranges_extends_the_lease_to_its_whole_length()
    {
        var (s, targetRows) = await ArrangeRangeVolumeAsync(200).ConfigureAwait(true);
        var plan = OnlyLabelsPlan(s, targetRows, (200 * 3L) + 2);
        await BeginAsync(s, plan).ConfigureAwait(true);
        var left = new List<long>();
        await using (var db = Context())
        {
            await new DocumentVersionMigrationStore(db) { RangeCells = 6, RangeObserver = AfterRange }
                .MoveDataAsync(s.Doc.ProjectId, s.TargetVersionId, plan, null, CancellationToken.None).ConfigureAwait(true);
        }

        Assert.True(left.Count >= 100, $"Only {left.Count} ranges.");
        Assert.All(left, x => Assert.InRange(x, (DocumentVersionMigrationStore.LeaseMinutes - 1) * 60, DocumentVersionMigrationStore.LeaseMinutes * 60));
        await CompleteMoveAsync(s, plan).ConfigureAwait(true);

        void AfterRange(MigrationRangeStat stat)
        {
            left.Add(ReadBigint($"""
                SELECT CAST(DATEDIFF(SECOND, SYSUTCDATETIME(), CAST(JSON_VALUE(ExternalSettingsJson, '$.leaseUntil') AS datetime2)) AS bigint)
                FROM   doc.Project WHERE Id = {s.Doc.ProjectId}
                """));

            // As if a minute were left of it when the next range starts.
            ExecuteSql($"""
                UPDATE doc.Project
                SET    ExternalSettingsJson = JSON_MODIFY(ExternalSettingsJson, '$.leaseUntil', CONVERT(varchar(30), DATEADD(MINUTE, 1, SYSUTCDATETIME()), 126))
                WHERE  Id = {s.Doc.ProjectId}
                """);
        }
    }

    private static string BoundRowSql(Scenario s, int values, int styles)
        => string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @id bigint = NEXT VALUE FOR doc.TableRowSeq;
            DECLARE @columns TABLE (N int NOT NULL PRIMARY KEY, Id int NOT NULL);
            INSERT @columns VALUES (1, {s.Doc.ColumnDefIds[0]}), (2, {s.Doc.ColumnDefIds[1]}), (3, {s.Doc.ColumnDefIds[2]});
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            VALUES ({s.Doc.PeriodKey.Value}, @id, {s.Doc.TableInstanceId}, CONCAT(N'B', @id), {s.Doc.RowDefIds[0]}, 1000, 0, 0, SYSUTCDATETIME());
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT {s.Doc.PeriodKey.Value}, @id, c.Id, {s.Doc.TableDefId}, 1.5, 0, 0 FROM @columns c WHERE c.N > 3 - {values};
            INSERT doc.CellStyle (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, IsBold, UpdatedByUserId, UpdatedAt)
            SELECT {s.Doc.PeriodKey.Value}, @id, c.Id, '#ABCDEF', 0, {s.UserId}, SYSUTCDATETIME() FROM @columns c WHERE c.N > 3 - {styles};
            """);

    private async Task<List<long>> RowIdsAfterAsync(Scenario s, long after)
    {
        await using var db = Context();
        return await db.Database.SqlQuery<long>(
            $"SELECT Id AS Value FROM doc.TableRow WHERE PeriodKey = {s.Doc.PeriodKey.Value} AND TableInstanceId = {s.Doc.TableInstanceId} AND Id > {after}")
            .OrderBy(x => x).ToListAsync().ConfigureAwait(false);
    }

    private long ReadBigint(FormattableString text)
    {
        using var connection = new SqlConnection(sql.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = FormattableString.Invariant(text);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>How many times a statement has taken a table of the ranges as a whole since the server started.</summary>
    private async Task<string> TableLocksAsync()
    {
        await using var connection = await OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT STRING_AGG(CONCAT(t.name, N'=', t.n), N' ') WITHIN GROUP (ORDER BY t.name)
            FROM (
                SELECT o.name, ISNULL(SUM(x.index_lock_promotion_count), 0) AS n
                FROM   sys.objects o
                OUTER APPLY sys.dm_db_index_operational_stats(DB_ID(), o.object_id, NULL, NULL) x
                WHERE  o.object_id IN (OBJECT_ID(N'doc.CellValue'), OBJECT_ID(N'doc.CellStyle'), OBJECT_ID(N'doc.CellFormulaOverride'),
                                       OBJECT_ID(N'doc.TableRow'), OBJECT_ID(N'doc.DocumentIndexValue'), OBJECT_ID(N'aud.RowChange'))
                GROUP BY o.name) t
            """;
        return (string)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }
}
