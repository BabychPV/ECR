using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// field-mapping-owner-race: a cell with a field mapping is kept in January and written by the job of March. What a person did with it after
/// the job had read the journal stays, whatever way he did it.
/// </summary>
/// <remarks>
/// The points of March give 744, ten more give 754. The order is set by the store: the person's transaction runs to its end inside the first
/// call of the writer that comes after its plan. Known red until the repair where a test says so.
/// </remarks>
public sealed partial class MaterializeCellBindingTests
{
    private static DateTime March => Local2026.AddMonths(2);

    /// <summary>The clock of the server the person works on is behind: the newest entry of the journal is not the last by its time.</summary>
    /// <remarks>Known red: 754. The next job must see the entry of the person as the newest one too.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_number_typed_by_a_clock_that_is_behind_stays()
    {
        await using var w = await MappedAsync();
        await w.RunAsync();
        Assert.Equal([(202601, w.Column, 744m)], await NumbersAsync(w.Stand));

        await w.TenPointsMoreAsync(day: 6);
        w.Meanwhile.Next = () => EnterAsync(w.Stand, w.Column, 5m, minutesAgo: 5);
        await w.RunAsync();
        Assert.Equal(1, w.Meanwhile.Ran);
        Assert.Equal([(202601, w.Column, 5m)], await NumbersAsync(w.Stand));

        await w.TenPointsMoreAsync(day: 7);
        await w.RunAsync();
        Assert.Equal([(202601, w.Column, 5m)], await NumbersAsync(w.Stand));
    }

    /// <summary>One write brings a bound cell and a mapped one. Both are typed over, and both stay.</summary>
    /// <remarks>Known red: both 754, the mapped cell hides the bound one from the look at the marks.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_mapped_cell_does_not_hide_a_bound_one_of_the_same_write()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3, columns: 3);
        await using var cleanup = stand;
        var (bound, mapped) = (stand.Chain.ColumnDefIds[1], stand.Chain.ColumnDefIds[2]);
        var binding = await stand.BindColumnAsync(bound, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        var meanwhile = new Meanwhile();
        await using var provider = await YearProviderAsync(s => Interrupt<ICellStore>(s, nameof(ICellStore.LimitLockWaitAsync), meanwhile));
        var (march, row) = (await InstanceOfAsync(stand, 3), await KeyAsync(stand));

        async Task WriteAsync(decimal number)
        {
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            var outcome = Assert.Single(await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationBatchAsync(
                [new IntegrationInstanceWrite(
                    stand.Chain.DocumentId, march, new PeriodKey(202603),
                    [new IntegrationCellValue(row, bound, number, Governed: true), new IntegrationCellValue(row, mapped, number)])],
                CancellationToken.None));
            Assert.Null(outcome.Refusal);
        }

        await WriteAsync(744m);
        Assert.Equal([(bound, 744m), (mapped, 744m)], await ByColumnAsync(stand));

        meanwhile.Next = async () =>
        {
            await TypeOverAsync(stand, stand.Chain.TableInstanceId, bound, binding.Id, 5m);
            await EnterAsync(stand, mapped, 5m);
        };
        await WriteAsync(754m);

        Assert.Equal(1, meanwhile.Ran);
        Assert.Equal([(bound, 5m), (mapped, 5m)], await ByColumnAsync(stand));
    }

    /// <summary>March does not have the row yet, so the write creates it there; the number of January is typed over meanwhile.</summary>
    /// <remarks>Known red: 754.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_number_typed_over_in_a_row_March_does_not_have_stays()
    {
        await using var w = await MappedAsync();
        await w.RunAsync();
        Assert.Equal([(202601, w.Column, 744m)], await NumbersAsync(w.Stand));

        var march = await InstanceOfAsync(w.Stand, 3);
        Assert.Equal(1, await w.Stand.Db.TableRows.Where(r => r.PeriodKeyValue == 202603 && r.TableInstanceId == march).ExecuteDeleteAsync());
        await w.TenPointsMoreAsync(day: 6);
        w.Meanwhile.Next = () => EnterAsync(w.Stand, w.Column, 5m);
        await w.RunAsync();

        Assert.Equal(1, w.Meanwhile.Ran);
        Assert.Equal([(202601, w.Column, 5m)], await NumbersAsync(w.Stand));
    }

    /// <summary>January has no table when the job plans; the save of the person creates it together with his number.</summary>
    /// <remarks>Known red: 744, the first number of the source.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task The_first_number_of_January_typed_while_the_job_writes_stays()
    {
        await using var w = await MappedAsync();
        var january = w.Stand.Chain.TableInstanceId;
        await w.Stand.Db.TableRows.Where(r => r.PeriodKeyValue == 202601 && r.TableInstanceId == january).ExecuteDeleteAsync();
        await w.Stand.Db.TableInstances.Where(i => i.PeriodKeyValue == 202601 && i.Id == january).ExecuteDeleteAsync();
        w.Stand.Db.ChangeTracker.Clear();

        w.Meanwhile.Next = async () =>
        {
            await w.Stand.InstanceAsync(w.Stand.Chain.DocumentId, new PeriodKey(202601));
            await EnterAsync(w.Stand, w.Column, 5m);
        };
        await w.RunAsync();

        Assert.Equal(1, w.Meanwhile.Ran);
        Assert.Equal([(202601, w.Column, 5m)], await NumbersAsync(w.Stand));
    }

    /// <summary>The number comes from a file, not from the page. The import is played by what it leaves behind: the number and its origin.</summary>
    /// <remarks>Known red: 754.</remarks>
    [Theory]
    [InlineData(CellChangeOrigins.Import)]
    [InlineData(CellChangeOrigins.ImportOverwrite)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_number_imported_while_the_job_writes_stays(string origin)
    {
        await using var w = await MappedAsync();
        await w.RunAsync();
        Assert.Equal([(202601, w.Column, 744m)], await NumbersAsync(w.Stand));

        await w.TenPointsMoreAsync(day: 6);
        w.Meanwhile.Next = () => EnterAsync(w.Stand, w.Column, 5m, origin);
        await w.RunAsync();

        Assert.Equal(1, w.Meanwhile.Ran);
        Assert.Equal([(202601, w.Column, 5m)], await NumbersAsync(w.Stand));
        Assert.Equal(origin, await w.Stand.LastOriginAsync(w.Column));
    }

    /// <summary>F145: the person clears the cell while the job writes. It is given back to the source, so the number of the job is there.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_cell_cleared_while_the_job_writes_is_filled_by_it()
    {
        await using var w = await MappedAsync();
        await w.RunAsync();
        Assert.Equal([(202601, w.Column, 744m)], await NumbersAsync(w.Stand));

        await w.TenPointsMoreAsync(day: 6);
        w.Meanwhile.Next = () => EnterAsync(w.Stand, w.Column, number: null);
        await w.RunAsync();

        Assert.Equal(1, w.Meanwhile.Ran);
        Assert.Equal([(202601, w.Column, 754m)], await NumbersAsync(w.Stand));
    }

    /// <summary>Rows of a source of events go by another method of the writer. The same rule holds there.</summary>
    /// <remarks>Known red: 754.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_number_typed_over_while_the_rows_of_events_are_written_stays()
    {
        await using var w = await MappedAsync();
        var (march, row) = (await InstanceOfAsync(w.Stand, 3), await KeyAsync(w.Stand));

        async Task WriteAsync(decimal number)
        {
            await using var scope = w.Provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationRowsAsync(
                w.Stand.Chain.DocumentId, march, new PeriodKey(202603),
                [new IntegrationRowUpsert(row, [new IntegrationRowCell(w.Column, IntegrationValue.Number(number))])],
                CancellationToken.None);
        }

        await WriteAsync(744m);
        Assert.Equal([(202601, w.Column, 744m)], await NumbersAsync(w.Stand));

        w.Meanwhile.Next = () => EnterAsync(w.Stand, w.Column, 5m);
        await WriteAsync(754m);

        Assert.Equal(1, w.Meanwhile.Ran);
        Assert.Equal([(202601, w.Column, 5m)], await NumbersAsync(w.Stand));
    }

    /// <summary>A row a person had added is deleted while the job writes. It stays deleted, and the log does not tell of a row being changed.</summary>
    /// <remarks>Known red: <c>SkippedWriteConflict</c> in the log, although nobody will ever stop "changing" the row.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_row_deleted_while_the_job_writes_is_not_told_as_a_conflict()
    {
        await using var w = await MappedAsync(TableRowMode.Mixed);
        var template = w.Stand.Chain.RowDefIds[0];
        await w.Stand.Db.RowDefs.Where(r => r.Id == template).ExecuteDeleteAsync();
        await w.RunAsync();
        Assert.Equal([(202601, w.Column, 744m)], await NumbersAsync(w.Stand));

        var document = w.Stand.Chain.DocumentId;
        var rows = w.Stand.Db.TableRows
            .Where(r => w.Stand.Db.TableInstances.Any(i => i.PeriodKeyValue == r.PeriodKeyValue && i.Id == r.TableInstanceId && i.DocumentId == document));
        await w.TenPointsMoreAsync(day: 6);
        w.Meanwhile.Next = () => rows.ExecuteUpdateAsync(
            s => s.SetProperty(r => r.IsDeleted, true).SetProperty(r => r.ModifiedAt, DateTime.UtcNow));
        await w.RunAsync();

        Assert.Equal(1, w.Meanwhile.Ran);
        Assert.Equal(3, await rows.CountAsync(r => r.IsDeleted));
        Assert.Equal(3, await rows.CountAsync());
        Assert.DoesNotContain(await w.Stand.CoverageAsync(), c => c.Status == CollectionCoverage.SkippedWriteConflict);
    }

    /// <summary>
    /// The row a person deleted is there only in January, the month that keeps the cell; March has no such row, so the writer would make it again
    /// and meet the deleted one at every attempt and every run. The row stays deleted, and the other row of the table gets its number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_row_deleted_in_the_month_that_keeps_it_does_not_hold_the_other_rows()
    {
        await using var w = await MappedAsync(TableRowMode.Mixed);
        var template = w.Stand.Chain.RowDefIds[0];
        await w.Stand.Db.RowDefs.Where(r => r.Id == template).ExecuteDeleteAsync();
        var deleted = await KeyAsync(w.Stand);
        var document = w.Stand.Chain.DocumentId;
        var rows = w.Stand.Db.TableRows
            .Where(r => w.Stand.Db.TableInstances.Any(i => i.PeriodKeyValue == r.PeriodKeyValue && i.Id == r.TableInstanceId && i.DocumentId == document));
        await rows.Where(r => r.PeriodKeyValue != 202601).ExecuteDeleteAsync();
        await rows.ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true).SetProperty(r => r.ModifiedAt, DateTime.UtcNow));

        const string healthy = "HEALTHY";
        var id = await new BulkCellLoader(w.Stand.Db.Database.GetConnectionString()!, 1).ReserveIdsAsync("doc.TableRowSeq", 3, CancellationToken.None);
        for (var month = 1; month <= 3; month++)
        {
            w.Stand.Db.TableRows.Add(new TableRow(
                new PeriodKey(202600 + month), id + month - 1, await InstanceOfAsync(w.Stand, month), RowKey.Create(healthy), 5, DateTime.UtcNow));
        }

        await w.Stand.Db.SaveChangesAsync();
        w.Stand.Db.ChangeTracker.Clear();

        await using var scope = w.Provider.CreateAsyncScope();
        using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
        w.Meanwhile.Calls = 0;
        var written = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationAsync(
            document, await InstanceOfAsync(w.Stand, 3), new PeriodKey(202603),
            [new IntegrationCellValue(deleted, w.Column, 744m), new IntegrationCellValue(healthy, w.Column, 744m)],
            CancellationToken.None);

        Assert.True(written.WriteConflicts is null or { Count: 0 });
        Assert.Equal(1, written.Applied);
        Assert.Equal(1, w.Meanwhile.Calls);
        Assert.Equal([(202601, w.Column, 744m)], await NumbersAsync(w.Stand));
        Assert.Equal(1, await rows.CountAsync(r => r.RowKeyValue == deleted));
        Assert.True(await rows.AllAsync(r => r.RowKeyValue != deleted || r.IsDeleted));
    }

    /// <summary>
    /// Two people: the number of the first was known to the job and the source has written over it since; the second types after the job has
    /// read. The number of the second stays.
    /// </summary>
    /// <remarks>Known red: 754. "Somebody has typed here once" is not the question, the newest entry is.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task The_number_of_a_second_person_stays_though_the_job_knew_that_of_the_first()
    {
        await using var w = await MappedAsync();
        await EnterAsync(w.Stand, w.Column, 3m, minutesAgo: 20);
        await EnterAsync(w.Stand, w.Column, 744m, CellChangeOrigins.Integration, minutesAgo: 10);

        await w.TenPointsMoreAsync(day: 6);
        w.Meanwhile.Next = () => EnterAsync(w.Stand, w.Column, 5m);
        await w.RunAsync();

        Assert.Equal(1, w.Meanwhile.Ran);
        Assert.Equal([(202601, w.Column, 5m)], await NumbersAsync(w.Stand));
    }

    /// <summary>
    /// Control: the plan has seen the entry of a person and that of the source after it, and nothing came since. The number is written, whether
    /// the look at the journal before the end of the transaction goes back far enough to find the entry of the person or not.
    /// </summary>
    [Theory]
    [InlineData(180)]
    [InlineData(10)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_number_the_job_knew_does_not_hold_the_cell_for_ever(int minutesAgo)
    {
        await using var w = await MappedAsync();
        await EnterAsync(w.Stand, w.Column, 5m, minutesAgo: minutesAgo);
        await EnterAsync(w.Stand, w.Column, 744m, CellChangeOrigins.Integration, minutesAgo: minutesAgo - 5);

        await w.TenPointsMoreAsync(day: 6);
        await w.RunAsync();

        Assert.Equal([(202601, w.Column, 754m)], await NumbersAsync(w.Stand));
        Assert.Equal(CellChangeOrigins.Integration, await w.Stand.LastOriginAsync(w.Column));
    }

    /// <summary>
    /// Somebody types into the table at every attempt. The other document is written, the numbers of the person stay, and the job ends: the
    /// rest of the table waits for the next run, and the log says so.
    /// </summary>
    /// <remarks>Known red: the job writes at the first attempt, 754 over the first number typed.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task Somebody_typing_all_the_time_does_not_hold_the_job()
    {
        const int typedOver = 4;
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 2, months: 3, columns: typedOver + 2);
        await using var cleanup = stand;
        int[] columns = [.. stand.Chain.ColumnDefIds.Skip(1).Take(typedOver + 1)];
        var fields = new List<string>();
        foreach (var column in columns)
        {
            fields.Add(await stand.LegacyMapAsync(column));
            await stand.PointsAsync(March, 31 * 24, _ => 1m, fields[^1]);
        }

        var meanwhile = new Meanwhile();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var provider = await YearProviderAsync(s =>
        {
            Interrupt<ICellStore>(s, nameof(ICellStore.LimitLockWaitAsync), meanwhile);
            s.AddSingleton(jobs);
        });
        await RunTableOfMarchAsync(provider, stand);
        Assert.Equal(columns.Select(c => (c, (decimal?)744m)), await ByColumnAsync(stand));

        foreach (var field in fields)
        {
            await stand.PointsAsync(March.AddDays(6).AddMinutes(30), 10, _ => 1m, field);
        }

        var next = 0;
        async Task TypeAsync()
        {
            await EnterAsync(stand, columns[next], 5m);
            next++;
            meanwhile.Next = next < typedOver ? TypeAsync : null;
        }

        meanwhile.Next = TypeAsync;
        meanwhile.Calls = 0;
        jobs.ClearReceivedCalls();
        await RunTableOfMarchAsync(provider, stand);

        var numbers = await ByColumnAsync(stand);
        Assert.True(meanwhile.Ran > 0);
        Assert.Equal(columns.Take(meanwhile.Ran).Select(c => (c, (decimal?)5m)), numbers.Take(meanwhile.Ran));
        Assert.Equal((columns[^1], 744m), numbers[^1]);
        Assert.InRange(meanwhile.Calls, 1, 2 * IntegrationCellPatcher.MaxAttempts);
        foreach (var column in columns)
        {
            Assert.Equal(754m, (await OtherDocumentAsync(stand, column)).Value);
        }

        Assert.Contains((CollectionCoverage.SkippedWriteConflict, (int?)202603), await stand.CoverageAsync());
        await jobs.Received(1).EnqueueCoalescedDelayedAsync<IMaterializeCollectedDataJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Is<TimeSpan>(d => d > TimeSpan.Zero), Arg.Any<CancellationToken>(), Arg.Any<int?>());

        // The next run, and nobody types.
        meanwhile.Next = null;
        await RunTableOfMarchAsync(provider, stand);
        numbers = await ByColumnAsync(stand);
        Assert.All(numbers.Take(meanwhile.Ran), n => Assert.Equal(5m, n.Value));
        Assert.All(numbers.Skip(meanwhile.Ran), n => Assert.Equal(754m, n.Value));
    }

    /// <summary>The log of a run has one line for the table with the number of cells, not one for each cell a person holds.</summary>
    /// <remarks>Known red: two lines for two cells.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task Cells_a_person_holds_are_told_once_for_the_table_with_their_number()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3, columns: 3);
        await using var cleanup = stand;
        int[] columns = [stand.Chain.ColumnDefIds[1], stand.Chain.ColumnDefIds[2]];
        foreach (var column in columns)
        {
            await stand.PointsAsync(March, 31 * 24, _ => 1m, await stand.LegacyMapAsync(column));
            await EnterAsync(stand, column, 5m);
        }

        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 3);

        Assert.Equal(columns.Select(c => (c, (decimal?)5m)), await ByColumnAsync(stand));
        var entity = stand.EntityId;
        var said = await stand.Db.CollectionCoverages.AsNoTracking()
            .Where(c => c.SourceEntityId == entity && c.Status == CollectionCoverage.ConflictKeptManual)
            .Select(c => c.Details)
            .ToListAsync();
        Assert.Contains("\"2\"", Assert.Single(said), StringComparison.Ordinal);
    }

    /// <summary>Control: a person types ahead into April before it is opened. The first job of April leaves his number.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task A_number_typed_ahead_into_a_month_not_opened_stays()
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 4);
        await using var cleanup = stand;
        var project = stand.Chain.ProjectId;
        await stand.Db.Periods.Where(p => p.ProjectId == project && p.PeriodKeyValue == 202604)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Scheduled));
        var column = stand.Month(4);
        var field = await stand.LegacyMapAsync(column);
        await EnterAsync(stand, column, 5m, month: 4);

        await stand.SetStateAsync(202604, PeriodState.Open);
        await stand.PointsAsync(Local2026.AddMonths(3), 30 * 24, _ => 1m, field);
        await using var provider = await YearProviderAsync();
        await RunMonthAsync(provider, stand, 4);

        Assert.Equal([(202604, column, 5m)], await NumbersAsync(stand));
    }

    /// <summary>
    /// Control: a file was previewed while the cell held 744, the job writes 754, and then the file is applied from March. The number of the
    /// source is not written over unseen.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task An_import_previewed_before_the_job_wrote_is_refused()
    {
        await using var w = await MappedAsync();
        await w.RunAsync();
        await w.TenPointsMoreAsync(day: 6);
        await w.RunAsync();
        Assert.Equal([(202601, w.Column, 754m)], await NumbersAsync(w.Stand));

        var refusal = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => SaveAsync(w, month: 3, value: 5m, seen: 744m, CellChangeOrigins.Import));

        Assert.Equal("ECR-CELL-0409", refusal.ErrorCode);
        Assert.Equal([(202601, w.Column, 754m)], await NumbersAsync(w.Stand));
    }

    /// <summary>
    /// A known limit, kept on purpose: the number that is there already, typed again, changes nothing and leaves nothing in the journal. The
    /// cell goes on following the source. A bound cell differs: it gets a mark.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "field-mapping-owner-race")]
    public async Task The_same_number_typed_again_does_not_take_a_mapped_cell_from_the_source()
    {
        await using var w = await MappedAsync();
        await w.RunAsync();
        await SaveAsync(w, month: 1, value: 744m, seen: 744m, CellChangeOrigins.UserEdit);
        Assert.Equal(CellChangeOrigins.Integration, await w.Stand.LastOriginAsync(w.Column));

        await w.TenPointsMoreAsync(day: 6);
        await w.RunAsync();

        Assert.Equal([(202601, w.Column, 754m)], await NumbersAsync(w.Stand));
    }

    /// <summary>A year table with one mapped column of the whole year and the points of March, not collected into the cell yet.</summary>
    private async Task<MappedStand> MappedAsync(TableRowMode rowMode = TableRowMode.Fixed)
    {
        var stand = await YearLayoutStandAsync(yearLayout: true, documents: 1, months: 3, rowMode: rowMode);
        var column = stand.Chain.ColumnDefIds[1];
        var field = await stand.LegacyMapAsync(column);
        await stand.PointsAsync(March, 31 * 24, _ => 1m, field);
        var meanwhile = new Meanwhile();
        var provider = await YearProviderAsync(s => Interrupt<ICellStore>(s, nameof(ICellStore.LimitLockWaitAsync), meanwhile));
        return new MappedStand(stand, column, field, meanwhile, provider);
    }

    private sealed record MappedStand(Stand Stand, int Column, string Field, Meanwhile Meanwhile, ServiceProvider Provider) : IAsyncDisposable
    {
        public Task RunAsync() => RunMonthAsync(Provider, Stand, 3);

        public Task TenPointsMoreAsync(int day) => Stand.PointsAsync(March.AddDays(day).AddMinutes(30), 10, _ => 1m, Field);

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            await Stand.DisposeAsync();
        }
    }

    /// <summary>
    /// What a change of the cell leaves behind in the month that keeps it: the number, a new version of the row and the journal.
    /// <c>null</c> - the cell was cleared. After a move to another template version the journal still names the column of the version before
    /// (<paramref name="journalColumn"/>).
    /// </summary>
    private static async Task EnterAsync(
        Stand stand, int column, decimal? number, string origin = CellChangeOrigins.UserEdit, int minutesAgo = 0, int month = 1,
        int? journalColumn = null)
    {
        var journalled = journalColumn ?? column;
        await using var db = new TestDocumentBuilder(stand.Db.Database.GetConnectionString()!).CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (document, period) = (stand.Chain.DocumentId, 202600 + month);
        var row = await (
                from i in db.TableInstances
                where i.PeriodKeyValue == period && i.DocumentId == document
                join r in db.TableRows on new { i.PeriodKeyValue, i.Id } equals new { r.PeriodKeyValue, Id = r.TableInstanceId }
                select r.Id)
            .SingleAsync();
        await db.CellValues.Where(c => c.PeriodKeyValue == period && c.TableRowId == row && c.ColumnDefId == column).ExecuteDeleteAsync();
        if (number is { } value)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(period), row, column), stand.Chain.TableDefId, new CellValueData { ValueNumeric = value }));
            await db.SaveChangesAsync();
        }

        var text = number?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {period} AND Id = {row};
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            SELECT DATEADD(minute, -{minutesAgo}, SYSUTCDATETIME()), {period}, {document}, Id, RowKey, {journalled}, N'744', {text}, 1, {origin}, 0
              FROM doc.TableRow WHERE PeriodKey = {period} AND Id = {row};
            """);
        await transaction.CommitAsync();
    }

    /// <summary>A real person saves the cell through the write path, with a month open and a value seen.</summary>
    private static async Task SaveAsync(MappedStand w, int month, decimal value, decimal seen, string origin)
    {
        var (db, column) = (w.Stand.Db, w.Column);
        var role = new Role(EcrCode.Create($"TNW{Guid.NewGuid():N}"[..16]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Typed number wins" }));
        var person = new User($"tnw_{Guid.NewGuid():N}"[..20], "Typed number wins", AuthProvider.Local);
        person.SetPassword("not-a-real-hash"); // CK_User_Provider: a local user has a hash.
        db.Roles.Add(role);
        db.Users.Add(person);
        await db.SaveChangesAsync();
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, w.Stand.Chain.ProjectId, GrantLevel.Write));
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, person.Id, principalSid: null));
        await db.SaveChangesAsync();

        await using var scope = w.Provider.CreateAsyncScope();
        using var author = scope.ServiceProvider.GetRequiredService<JobActorScope>()
            .Enter(new JobActor(person.Id, person.UserName, "en", [], Guid.NewGuid().ToString("N")));
        var (instance, period) = (await InstanceOfAsync(w.Stand, month), new PeriodKey(202600 + month));
        var rows = await scope.ServiceProvider.GetRequiredService<IRowStore>().GetRowsAsync(instance, period, CancellationToken.None);
        var row = Assert.Single(rows);
        var code = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.Code).SingleAsync();
        await scope.ServiceProvider.GetRequiredService<PatchCellsHandler>().HandleAsync(
            new PatchCellsRequest(
                instance, period.Value, origin,
                [new PatchRow(row.RowKey, row.RowVersion, [new PatchCell(code, value, Expected: new ExpectedCellValue(seen))])]),
            CancellationToken.None);
    }

    /// <summary>The job of March for all documents of the table.</summary>
    private static async Task RunTableOfMarchAsync(ServiceProvider provider, Stand stand)
    {
        var instance = await InstanceOfAsync(stand, 3);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
            new MaterializeTask(
                stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, instance, 202603, March, March.AddDays(31),
                TableDefId: stand.Chain.TableDefId),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }

    private static Task<long> InstanceOfAsync(Stand stand, int month)
    {
        var (document, period) = (stand.Chain.DocumentId, 202600 + month);
        return stand.Db.TableInstances.AsNoTracking()
            .Where(i => i.PeriodKeyValue == period && i.DocumentId == document)
            .Select(i => i.Id)
            .SingleAsync();
    }

    private static Task<string> KeyAsync(Stand stand)
    {
        var january = stand.Chain.TableInstanceId;
        return stand.Db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == 202601 && r.TableInstanceId == january)
            .Select(r => r.RowKeyValue)
            .SingleAsync();
    }

    /// <summary>The numbers of the document by column; all of them are kept in January.</summary>
    private static async Task<List<(int Column, decimal? Value)>> ByColumnAsync(Stand stand)
    {
        var numbers = await NumbersAsync(stand);
        Assert.All(numbers, n => Assert.Equal(202601, n.Period));
        return [.. numbers.OrderBy(n => n.Column).Select(n => (n.Column, n.Value))];
    }
}
