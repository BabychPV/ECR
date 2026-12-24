using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// perf-journal-boundary: the boundary of the inputs (<c>CalculationRun.InputsCellChangeWatermark</c>) costs a shared lock on the whole
/// cell journal: it waits for every open writer, and every new writer of any document waits behind it. One claim takes it once.
/// </summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    private TimeSpan? _boundaryMaxAge;

    private const string BoundaryStatement = "FROM aud.CellChange WITH (TABLOCK, HOLDLOCK)";

    /// <summary>All months in one claim: the journal is locked once, and every month stores that boundary.</summary>
    [Fact]
    public async Task One_claim_locks_the_journal_once_however_many_months_it_computes()
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;
        var before = await MaxRunIdAsync();
        var locks = 0;

        List<List<int>> claims;
        using (new SqlClientCommandCounter(new CommandTally(), command => CountLock(command.CommandText, ref locks)))
        {
            claims = await ClaimsOfPressAsync(builder, document, screen: 202601, full: true);
        }

        Assert.Equal(Months, Assert.Single(claims));
        Assert.Equal(1, locks);
        Assert.NotNull(Assert.Single((await BoundariesAsync(document.DocumentId, before)).Distinct()));
    }

    /// <summary>
    /// An import of another document is open: the claim asks for the journal once and gives up, it does not ask again for every month
    /// (behind each request every person's edit waits up to two seconds). The boundary is unknown, which keeps every mark.
    /// </summary>
    [Fact]
    public async Task An_open_import_is_waited_for_once_a_claim()
    {
        var (builder, document) = await ArrangeAsync();
        var other = await new TestDocumentBuilder(Sql.ConnectionString).BuildAsync(periodKey: 202601);
        _stepBudget = 600_000;
        var before = await MaxRunIdAsync();
        var locks = 0;

        await using (var import = Sql.CreateContext())
        await using (await import.Database.BeginTransactionAsync())
        {
            await import.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin)
                VALUES ({Press}, 202601, {other.DocumentId}, {other.RowIds[0]}, N'R1', {other.ColumnDefIds[1]}, N'1', N'2', 1, N'UserEdit')
                """);
            using (new SqlClientCommandCounter(new CommandTally(), command => CountLock(command.CommandText, ref locks)))
            {
                await ClaimsOfPressAsync(builder, document, screen: 202601, full: true);
            }
        }

        Assert.Equal(1, locks);
        Assert.All(await BoundariesAsync(document.DocumentId, before), Assert.Null);
    }

    /// <summary>A boundary past its age is taken anew: an old one would show months as out of date that are not.</summary>
    [Fact]
    public async Task A_boundary_past_its_age_is_taken_anew()
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;
        _boundaryMaxAge = TimeSpan.Zero;
        var locks = 0;

        using (new SqlClientCommandCounter(new CommandTally(), command => CountLock(command.CommandText, ref locks)))
        {
            Assert.Equal(Months, Assert.Single(await ClaimsOfPressAsync(builder, document, screen: 202601, full: true)));
        }

        Assert.Equal(Months.Length, locks);
    }

    /// <summary>One month a claim (no budget): every claim takes its own boundary, since others may have written in between.</summary>
    [Fact]
    public async Task Every_claim_takes_its_own_boundary()
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 0;
        var locks = 0;

        using (new SqlClientCommandCounter(new CommandTally(), command => CountLock(command.CommandText, ref locks)))
        {
            Assert.Equal(Months.Length, (await ClaimsOfPressAsync(builder, document, screen: 202601, full: true)).Count);
        }

        Assert.Equal(Months.Length, locks);
    }

    /// <summary>
    /// An edit written while the claim computes, and nothing recalculates after it (as with the automatic recalculation off): no month of
    /// the claim says it has seen it, neither those computed before it nor those after it, whose numbers do hold it. That is the safe
    /// side: a mark may stay for nothing, it never goes without reason. The next press sees the edit.
    /// </summary>
    [Fact]
    public async Task An_edit_during_the_claim_is_not_claimed_as_seen_and_the_next_press_sees_it()
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;
        var before = await MaxRunIdAsync();
        var edit = 0L;
        _runnerFactory = at => new EditingRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            async period =>
            {
                if (period == 202602 && edit == 0)
                {
                    await CellChangeAsync(document, 202605, MonthColumn(document, 5), "UserEdit", Press);
                    await using var db = Sql.CreateContext();
                    edit = await db.Database.SqlQuery<long>($"SELECT MAX(Id) AS [Value] FROM aud.CellChange WHERE DocumentId = {document.DocumentId}").SingleAsync();
                }
            });

        await ClaimsOfPressAsync(builder, document, screen: 202601, full: true);
        Assert.True(edit > 0);
        Assert.All(await BoundariesAsync(document.DocumentId, before), boundary => Assert.True(boundary < edit));

        before = await MaxRunIdAsync();
        await ClaimsOfPressAsync(builder, document, screen: 202601, full: true);
        Assert.All(await BoundariesAsync(document.DocumentId, before), boundary => Assert.True(boundary >= edit));
    }

    private static bool CountLock(string text, ref int locks)
    {
        if (text.Contains(BoundaryStatement, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref locks);
        }

        return true;
    }

    private async Task<List<long?>> BoundariesAsync(long documentId, long afterRun)
    {
        await using var db = Sql.CreateContext();
        var found = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == documentId && r.Id > afterRun && r.PeriodKey != null)
            .Select(r => r.InputsCellChangeWatermark)
            .ToListAsync();
        Assert.Equal(Months.Length, found.Count);
        return found;
    }

    /// <summary>Writes something before a month is computed.</summary>
    private sealed class EditingRunner(ICalculationRunner inner, Func<int, Task> before) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
            IJobProgress progress, CancellationToken ct)
        {
            await before(periodKey.Value);
            return await inner.RunAsync(calculationRunId, documentId, periodKey, bindings, progress, ct);
        }
    }
}
