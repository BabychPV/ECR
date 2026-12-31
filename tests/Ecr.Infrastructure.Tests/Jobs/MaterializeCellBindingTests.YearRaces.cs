using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// pi-binding-year: a cell kept in January is written from March. The version of March's row says nothing about a person who has the cell open
/// in January.
/// </summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <summary>
    /// The job has read that nobody holds the cell; a person types over it; the job writes. The number of the person stays, the same number too:
    /// it is his now, and the next number of PI must not replace it. The other document of the batch is not held up.
    /// </summary>
    /// <remarks>
    /// The order is set by the store: the person's transaction runs to its end inside the first call of the writer that comes after its plan.
    /// Mutation: take the look at the marks out of <c>OwnerCellsAtCommit</c> - the job writes 754 over 5 and the mark stays. The same number is
    /// green without it: the job changes nothing then. With March open (3) the person touches the row of March too, so the writer takes the
    /// document out by its version; the other one must still be written in the batch, not one by one.
    /// </remarks>
    [Theory]
    [InlineData(5, 1)]
    [InlineData(754, 1)]
    [InlineData(5, 3)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_number_typed_over_while_the_job_writes_stays(int typed, int openMonth)
    {
        var stand = await RowOfMarchAsync(documents: 2);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var binding = await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 90 * 24, _ => 1m);
        var meanwhile = new Meanwhile();
        var batches = new Meanwhile();
        await using var provider = await YearProviderAsync(s =>
        {
            Interrupt<ICellStore>(s, nameof(ICellStore.LimitLockWaitAsync), meanwhile);
            Interrupt<ICellPatcher>(s, nameof(ICellPatcher.ApplyIntegrationBatchAsync), batches);
        });
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        await stand.PointsAsync(Local2026.AddDays(65).AddMinutes(30), 10, _ => 1m);
        meanwhile.Next = () => TypeOverAsync(stand, stand.Chain.TableInstanceId, column, binding.Id, typed, openMonth);
        batches.Calls = 0;
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal(1, meanwhile.Ran);
        Assert.Equal(1, batches.Calls);
        Assert.Equal([(202601, column, (decimal?)typed)], await NumbersAsync(stand));
        Assert.Equal("UserEdit", await stand.LastOriginAsync(column));
        Assert.Equal(754m, (await stand.SourceValuesAsync(stand.Chain.TableInstanceId))[binding.Id].Value);
        Assert.Equal(754m, (await OtherDocumentAsync(stand, column)).Value);

        await stand.PointsAsync(Local2026.AddDays(66).AddMinutes(30), 10, _ => 1m);
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, (decimal?)typed)], await NumbersAsync(stand));
        Assert.Equal(764m, (await OtherDocumentAsync(stand, column)).Value);
    }

    /// <summary>Several documents of one batch are typed over at once: they are left out together, not one transaction each.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task Documents_typed_over_at_once_cost_one_transaction_more()
    {
        var stand = await RowOfMarchAsync(documents: 4);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var binding = await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 90 * 24, _ => 1m);
        var transactions = new Meanwhile();
        await using var provider = await YearProviderAsync(s => Interrupt<ICellStore>(s, nameof(ICellStore.LimitLockWaitAsync), transactions));
        await RunMonthAsync(provider, stand, 3);

        await stand.PointsAsync(Local2026.AddDays(65).AddMinutes(30), 10, _ => 1m);
        transactions.Next = async () =>
        {
            foreach (var instance in stand.Instances.Where((_, i) => i != 1))
            {
                await TypeOverAsync(stand, instance, column, binding.Id, 5m);
            }
        };
        transactions.Calls = 0;
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal(1, transactions.Ran);
        Assert.Equal(754m, (await OtherDocumentAsync(stand, column)).Value);
        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
        Assert.Equal(2, transactions.Calls);
    }

    /// <summary>
    /// The job of February has read its points when those of March come and the job of March runs to its end. The later month wins, whether
    /// that happens before February stores its number of the year or between that and the write into the cell.
    /// </summary>
    /// <remarks>
    /// Mutation: take <c>OfYear</c> out of the condition of the MERGE - 'store' is red; give the writer no <c>YearWindow</c> - 'cell' is red.
    /// </remarks>
    [Theory]
    [InlineData("store")]
    [InlineData("cell")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_number_of_the_year_of_an_older_month_does_not_come_back(string before)
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var binding = await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026.AddMonths(1), 28 * 24, _ => 2m);
        var meanwhile = new Meanwhile();
        await using var provider = await YearProviderAsync(
            s => Interrupt<ICellPatcher>(s, nameof(ICellPatcher.ApplyIntegrationBatchAsync), before == "cell" ? meanwhile : new Meanwhile()));
        meanwhile.Next = async () =>
        {
            await stand.PointsAsync(Local2026.AddMonths(2), 31 * 24, _ => 3m);
            await RunMonthAsync(provider, stand, 3);
        };

        var flag = new System.Runtime.CompilerServices.StrongBox<bool>(before == "store");
        Measuring.Value = flag;
        using (new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is { Value: true } && command.CommandText.Contains("MERGE ext.CellSourceValue", StringComparison.Ordinal))
            {
                meanwhile.Run();
            }

            return true;
        }))
        {
            await RunMonthAsync(provider, stand, 2);
        }

        Measuring.Value = null;
        Assert.Equal(1, meanwhile.Ran);
        Assert.Equal(2232m, (await stand.SourceValuesAsync(stand.Chain.TableInstanceId))[binding.Id].Value);
        Assert.Equal([(202601, column, 2232m)], await NumbersAsync(stand));

        await RunMonthAsync(provider, stand, 2);
        Assert.Equal([(202601, column, 2232m)], await NumbersAsync(stand));
    }

    /// <summary>
    /// D-462: a closed month is not written into, and a number of the whole year is kept in the first one. The value of PI is stored all the
    /// same, the journal says why the cell stays, and the month opened again lets the number in.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_number_of_the_whole_year_waits_for_a_closed_January()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var binding = await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 1);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        await stand.SetStateAsync(202601, PeriodState.Closed);
        await stand.PointsAsync(Local2026.AddMonths(2), 31 * 24, _ => 3m);
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));
        Assert.Equal(2232m, (await stand.SourceValuesAsync(stand.Chain.TableInstanceId))[binding.Id].Value);
        var entity = stand.EntityId;
        var said = await stand.Db.CollectionCoverages.AsNoTracking()
            .Where(c => c.SourceEntityId == entity && c.Status == CollectionCoverage.SkippedPeriodClosed).Select(c => c.Details).ToListAsync();
        Assert.Contains(said, d => d!.Contains("202601", StringComparison.Ordinal));

        var project = stand.Chain.ProjectId;
        await stand.Db.Periods.Where(p => p.ProjectId == project && p.PeriodKeyValue == 202601)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 2232m)], await NumbersAsync(stand));
    }

    /// <summary>The source takes the points of March back; the row is missing in March, but January still holds its number.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pi-binding-year")]
    public async Task A_number_taken_back_leaves_January_though_March_has_no_such_row()
    {
        var stand = await RowOfMarchAsync();
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        await stand.BindColumnAsync(column, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        var march = Local2026.AddMonths(2);
        await stand.PointsAsync(march, 31 * 24, _ => 1m);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        await stand.Db.TableRows.Where(r => r.PeriodKeyValue == 202603
                && stand.Db.TableInstances.Any(i => i.PeriodKeyValue == 202603 && i.Id == r.TableInstanceId && i.DocumentId == stand.Chain.DocumentId))
            .ExecuteDeleteAsync();
        _ = await new CollectionStore(stand.Db, new TestClock(AfterAll)).DeleteMissingRawPointsAsync(
            stand.EntityId, stand.Field, march, march.AddDays(31), [], CancellationToken.None);
        await RunMonthAsync(provider, stand, 3);

        Assert.All(await NumbersAsync(stand), n => Assert.Null(n.Value));
    }

    /// <summary>
    /// The same race for a field mapping, not a binding: the table keeps the column in January, the job of March has read the journal, and a
    /// person types over the cell in January before the job writes. The number of the person stays, and the next job sees it in the journal.
    /// </summary>
    /// <remarks>
    /// Known red, no repair yet: the write carries the version of the row of March, and nothing looks at January again. The number of the
    /// person is replaced, and the last entry of the journal is that of the integration, so the later jobs do not keep it either.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_number_typed_over_a_mapped_field_while_the_job_of_another_month_writes_stays()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var field = await stand.LegacyMapAsync(column);
        var march = Local2026.AddMonths(2);
        await stand.PointsAsync(march, 31 * 24, _ => 1m, field);
        var meanwhile = new Meanwhile();
        await using var provider = await YearProviderAsync(s => Interrupt<ICellStore>(s, nameof(ICellStore.LimitLockWaitAsync), meanwhile));
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        await stand.PointsAsync(march.AddDays(6).AddMinutes(30), 10, _ => 1m, field);
        meanwhile.Next = () => TypeOverAsync(stand, stand.Chain.TableInstanceId, column, bindingId: null, 5m);
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal(1, meanwhile.Ran);
        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
        Assert.Equal("UserEdit", await stand.LastOriginAsync(column));
    }

    /// <summary>
    /// The person comes later still: the write of March has read January and is about to put its number there. The job plans again: an emptied cell is filled and
    /// the journal says that it was empty; a number that was typed stays.
    /// </summary>
    /// <param name="typed">What the person types; <c>null</c> - the person empties the cell.</param>
    /// <remarks>Mutation: no expected values for a source in <c>PatchCellsHandler.RouteForeignOwnersAsync</c> - the journal says 744 where the cell was empty.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b25-other-month-noop")]
    public async Task What_a_person_does_after_the_write_of_another_month_has_read_the_cell_is_seen(int? typed)
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var field = await stand.LegacyMapAsync(column);
        var march = Local2026.AddMonths(2);
        await stand.PointsAsync(march, 31 * 24, _ => 1m, field);
        var meanwhile = new Meanwhile();
        await using var provider = await YearProviderAsync(s => Interrupt<ICellStore>(s, nameof(ICellStore.ApplyBatchAsync), meanwhile));
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        await stand.PointsAsync(march.AddDays(6).AddMinutes(30), 10, _ => 1m, field);
        meanwhile.Next = () => typed is { } number
            ? TypeOverAsync(stand, stand.Chain.TableInstanceId, column, bindingId: null, number)
            : EmptyAsync(stand, column, string.Empty);
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal(1, meanwhile.Ran);
        Assert.Equal([(202601, column, typed ?? 754m)], await NumbersAsync(stand));
        var journal = await stand.Db.Database.SqlQuery<string>(
            $"SELECT CONCAT(Origin, N' ', OldValue) AS Value FROM aud.CellChange WHERE DocumentId = {stand.Chain.DocumentId} AND ColumnDefId = {column} ORDER BY Id")
            .ToListAsync();
        Assert.Equal(typed is null ? "Integration" : "UserEdit 744", journal[^1].TrimEnd());
    }

    /// <summary>
    /// The same race when more than an hour goes by between the plan of the job and its commit (a queue of locks, a large batch): the person typed after the
    /// plan, but an hour and a half before the commit.
    /// </summary>
    /// <remarks>
    /// Mutation: in <c>OwnerCellsAtCommit</c> look back for the difference of the clocks only, without the time since the plan - red, 754 replaces 5.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B23-46")]
    public async Task A_number_typed_over_a_mapped_field_long_before_the_commit_of_the_job_stays()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3);
        await using var cleanup = stand;
        var column = stand.Chain.ColumnDefIds[1];
        var field = await stand.LegacyMapAsync(column);
        var march = Local2026.AddMonths(2);
        await stand.PointsAsync(march, 31 * 24, _ => 1m, field);
        var meanwhile = new Meanwhile();
        var time = new LaterTime();
        await using var provider = await YearProviderAsync(s =>
        {
            s.AddSingleton<TimeProvider>(time);
            Interrupt<ICellStore>(s, nameof(ICellStore.LimitLockWaitAsync), meanwhile);
        });
        await RunMonthAsync(provider, stand, 3);
        Assert.Equal([(202601, column, 744m)], await NumbersAsync(stand));

        await stand.PointsAsync(march.AddDays(6).AddMinutes(30), 10, _ => 1m, field);
        meanwhile.Next = async () =>
        {
            await TypeOverAsync(stand, stand.Chain.TableInstanceId, column, bindingId: null, 5m, minutesAgo: 90);
            time.Later += TimeSpan.FromHours(2);
        };
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal(1, meanwhile.Ran);
        Assert.Equal([(202601, column, 5m)], await NumbersAsync(stand));
    }

    /// <summary>The time of the machine, and more of it when the test says so.</summary>
    private sealed class LaterTime : TimeProvider
    {
        public TimeSpan Later { get; set; }

        public override long GetTimestamp() => base.GetTimestamp() + (long)(Later.TotalSeconds * TimestampFrequency);
    }

    /// <summary>
    /// What the page of January leaves behind: the number, the journal, a new version of January's row, and the mark where the cell is bound.
    /// </summary>
    private static async Task TypeOverAsync(
        Stand stand, long instance, int column, int? bindingId, decimal typed, int openMonth = 1, int minutesAgo = 0)
    {
        await using var db = new TestDocumentBuilder(stand.Db.Database.GetConnectionString()!).CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var period = stand.Chain.PeriodKey.Value;
        var document = await db.TableInstances.Where(i => i.PeriodKeyValue == period && i.Id == instance).Select(i => i.DocumentId).SingleAsync();
        var row = await db.TableRows.Where(r => r.PeriodKeyValue == period && r.TableInstanceId == instance).Select(r => r.Id).SingleAsync();
        var opened = 202600 + openMonth;
        if (bindingId is { } binding)
        {
            db.CellFormulaOverrides.Add(CellFormulaOverride.ReplacingPi(
                new CellAddress(stand.Chain.PeriodKey, row, column), instance, binding,
                "manual instead of PI (test)", await CellSourceBindingTestKit.AnyUserIdAsync(db), AfterAll));
            await db.SaveChangesAsync();
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {period} AND Id = {row};
            UPDATE r SET ModifiedAt = SYSUTCDATETIME()
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE {openMonth} <> 1 AND r.PeriodKey = {opened} AND i.DocumentId = {document};
            UPDATE doc.CellValue SET ValueNumeric = {typed} WHERE PeriodKey = {period} AND TableRowId = {row} AND ColumnDefId = {column};
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            SELECT DATEADD(MINUTE, -{minutesAgo}, SYSUTCDATETIME()), {period}, {document}, Id, RowKey, {column}, N'744', {typed.ToString(System.Globalization.CultureInfo.InvariantCulture)}, 1, N'UserEdit', 0
              FROM doc.TableRow WHERE PeriodKey = {period} AND Id = {row};
            """);
        await transaction.CommitAsync();
    }

    private static async Task<(int Period, decimal? Value)> OtherDocumentAsync(Stand stand, int column)
    {
        var instance = stand.Instances[1];
        var found = await (
                from r in stand.Db.TableRows.AsNoTracking()
                where r.PeriodKeyValue == 202601 && r.TableInstanceId == instance
                join c in stand.Db.CellValues.AsNoTracking() on new { r.PeriodKeyValue, r.Id } equals new { c.PeriodKeyValue, Id = c.TableRowId }
                where c.ColumnDefId == column
                select new { c.PeriodKeyValue, c.ValueNumeric })
            .SingleAsync();
        return (found.PeriodKeyValue, found.ValueNumeric);
    }

    /// <summary>What happens once inside a call of the product.</summary>
    private sealed class Meanwhile
    {
        public Func<Task>? Next { get; set; }

        public int Ran { get; private set; }

        /// <summary>How often the watched method was called.</summary>
        public int Calls { get; set; }

        public void Run()
        {
            Calls++;
            if (Next is { } next)
            {
                Next = null;
                Task.Run(next).GetAwaiter().GetResult();
                Ran++;
            }
        }
    }

    /// <summary>Before the first call of <paramref name="method"/> of the registered <typeparamref name="T"/> something else happens.</summary>
    private static void Interrupt<T>(IServiceCollection services, string method, Meanwhile meanwhile)
        where T : class
    {
        var registered = services.Last(d => d.ServiceType == typeof(T));
        services.AddScoped(sp =>
        {
            var inner = registered.ImplementationFactory?.Invoke(sp)
                        ?? ActivatorUtilities.CreateInstance(sp, registered.ImplementationType!);
            var proxy = DispatchProxy.Create<T, Interrupted>();
            ((Interrupted)(object)proxy).Set(inner, method, meanwhile);
            return proxy;
        });
    }

    /// <summary>Must not be sealed or private: the proxy of the runtime derives from it.</summary>
    public class Interrupted : DispatchProxy
    {
        private object _inner = null!;
        private string _method = null!;
        private Action _meanwhile = null!;

        internal void Set(object inner, string method, object meanwhile)
            => (_inner, _method, _meanwhile) = (inner, method, ((Meanwhile)meanwhile).Run);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == _method)
            {
                _meanwhile();
            }

            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is { } cause)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(cause);
                throw;
            }
        }
    }
}
