// tests/Ecr.Infrastructure.Tests/Persistence/OtherPeoplesDataCostTests.Tables.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The list of the tables of a document: whether a month has an approved sheet is one question for the month, not one for a table.</summary>
public sealed partial class OtherPeoplesDataCostTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [Trait("Finding", "F13")]
    public async Task The_approvals_of_a_month_are_read_once_for_all_its_tables(int months)
    {
        var last = new LastReader();
        await using var w = await WorldAsync(last);
        await w.ReadableAsync();
        await ApprovalsAsync(w);
        var few = await PagesAsync(3);
        var many = await PagesAsync(147);
        output.WriteLine($"{months} month(s), wf.ApprovalState: {few} -> {many} pages");
        Assert.True(many <= few + Deeper, $"{months} month(s): {few} -> {many} pages");

        async Task<long> PagesAsync(int tables)
        {
            await TablesAsync(w, tables);
            var found = await ListAsync(w, months);
            Assert.All(found, t => Assert.Equal(t.PeriodKey == Month(w, 3), t.HasApprovedSheet));
            return await PagesOfTableAsync(w.Db, "ApprovalState", last.Text, [.. last.Parameters.Select(p => (SqlParameter)((ICloneable)p).Clone())]);
        }
    }

    /// <summary>
    /// A submitted sheet, an approved copy of a sheet and an approval of another document say nothing; an approved sheet does, for its own month only.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [Trait("Finding", "F13")]
    public async Task A_month_has_an_approved_sheet_exactly_when_an_original_of_the_document_is_approved(int months)
    {
        await using var w = await WorldAsync();
        await ApprovalsAsync(w);
        await TablesAsync(w, 2);
        var found = await ListAsync(w, months);
        Assert.Equal(months == 1 ? [Month(w, 3)] : [Month(w, 1), Month(w, 2), Month(w, 3)], found.Select(t => t.PeriodKey).Distinct().Order());
        Assert.All(found, t => Assert.Equal(t.PeriodKey == Month(w, 3), t.HasApprovedSheet));
        if (months == 1)
        {
            Assert.All(await OneMonthAsync(w, 1), t => Assert.False(t.HasApprovedSheet));
            Assert.All(await OneMonthAsync(w, 2), t => Assert.False(t.HasApprovedSheet));
        }
    }

    private static int Month(World w, int month) => (w.Doc.PeriodKey.Value / 100 * 100) + month;

    private RowStore Rows(World w) => new(w.Db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(At));

    private async Task<IReadOnlyList<TableInstanceRef>> OneMonthAsync(World w, int month)
    {
        var found = await Rows(w).GetTableInstancesAsync(w.Doc.DocumentId, new PeriodKey(Month(w, month)), CancellationToken.None);
        Assert.NotEmpty(found);
        return found;
    }

    private async Task<IReadOnlyList<TableInstanceRef>> ListAsync(World w, int months)
        => months == 1
            ? await OneMonthAsync(w, 3)
            : [.. (await Rows(w).GetTableInstancesOfPeriodsAsync(
                w.Doc.DocumentId, [.. Enumerable.Range(1, months).Select(m => Month(w, m))], CancellationToken.None)).Values.SelectMany(t => t)];

    /// <summary>Tables of three months of the document, as copies of a sheet.</summary>
    private static Task<int> TablesAsync(World w, int count)
        => w.Db.Database.ExecuteSqlAsync($"""
            ALTER TABLE doc.TableInstance NOCHECK CONSTRAINT ALL;
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT m.P, 8000000000000000000 + {count} * 1000 + n.N, {w.Doc.DocumentId}, {w.Doc.TableDefId}, {At}, {At}, {count} * 1000 + n.N
              FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns) AS n
             CROSS JOIN (VALUES ({Month(w, 1)}), ({Month(w, 2)}), ({Month(w, 3)})) AS m (P);
            UPDATE STATISTICS doc.TableInstance;
            """);

    /// <summary>First month: submitted, and approved in another document. Second: a copy is approved. Third: two sheets are approved.</summary>
    private static Task<int> ApprovalsAsync(World w)
        => w.Db.Database.ExecuteSqlAsync($"""
            ALTER TABLE wf.ApprovalState NOCHECK CONSTRAINT ALL;
            INSERT wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, SheetCopyId, Status, SubmittedAt, SubmittedByUserId)
            VALUES ({w.Doc.DocumentId}, {w.Doc.SheetDefId}, {Month(w, 1)}, NULL, 1, {At}, 1),
                   (9000000, {w.Doc.SheetDefId}, {Month(w, 1)}, NULL, 2, {At}, 1),
                   ({w.Doc.DocumentId}, {w.Doc.SheetDefId}, {Month(w, 2)}, 5, 2, {At}, 1),
                   ({w.Doc.DocumentId}, {w.Doc.SheetDefId}, {Month(w, 3)}, NULL, 2, {At}, 1),
                   ({w.Doc.DocumentId}, {w.Doc.SheetDefId} + 1000000, {Month(w, 3)}, NULL, 2, {At}, 1);
            UPDATE STATISTICS wf.ApprovalState;
            """);

    /// <summary>The last reading command, to ask it again for its pages.</summary>
    private sealed class LastReader : DbCommandInterceptor
    {
        public string Text { get; private set; } = string.Empty;

        public IReadOnlyList<DbParameter> Parameters { get; private set; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Text = command.CommandText;
            Parameters = [.. command.Parameters.Cast<DbParameter>()];
            return ValueTask.FromResult(result);
        }
    }
}
