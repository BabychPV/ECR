// tests/Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.Reopened.cs
using Ecr.Application.Documents.Dto;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F417: a month that is opened again reads everything the source has not answered yet, whatever the age of the windows.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>Far beyond the days of repeated reading.</summary>
    private static readonly DateTime MuchLater = Now.AddDays(30);

    /// <param name="answer">What the source said before the month was closed.</param>
    /// <param name="monthOfTarget">The column belongs to this month of a table with months in columns; else a table of one month.</param>
    [Theory]
    [InlineData(RowWindowValueStatus.NoData, null)]
    [InlineData(RowWindowValueStatus.Partial, null)]
    [InlineData(RowWindowValueStatus.SourceError, null)]
    [InlineData(RowWindowValueStatus.NoData, 2)]
    [InlineData(RowWindowValueStatus.Partial, 2)]
    [InlineData(RowWindowValueStatus.SourceError, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_month_opened_again_reads_the_windows_without_an_answer_whatever_their_age(RowWindowValueStatus answer, int? monthOfTarget)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(answer));
        Assert.Equal(answer, Assert.Single(await ValuesAsync(stand)).Status);

        await SetJanuaryAsync(stand, PeriodState.Closed);
        Assert.Empty(await OpenedAsync(stand)); // Not opened: nothing to ask, and the record stays.
        Assert.True(Assert.Single(await ValuesAsync(stand)).IsCurrent);

        await SetJanuaryAsync(stand, PeriodState.Grace);
        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater);

        Assert.Equal(5m, await NumberAsync(stand));
        Assert.Equal(RowWindowValueStatus.Fetched, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
    }

    /// <summary>A row that was never read has no record. The hourly job looks at records, so only the opening can bring its table.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_month_opened_again_reads_a_row_that_was_never_read()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await SetJanuaryAsync(stand, PeriodState.Closed);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        Assert.Empty(await ValuesAsync(stand));

        await SetJanuaryAsync(stand, PeriodState.Open);

        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
    }

    /// <summary>
    /// A sheet comes back while its month is closed: nothing can be read into it yet, so the refusal of the approved month stays on record until the
    /// month is opened.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_sheet_returned_in_a_closed_month_gets_its_refused_window_when_the_month_is_opened()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ApproveJanuaryAsync(stand);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        var refused = Assert.Single(await ValuesAsync(stand));
        Assert.Equal((RowWindowValueStatus.SourceError, ErrorCodes.AccessDenied), (refused.Status, refused.ErrorCode));

        await SetJanuaryAsync(stand, PeriodState.Closed);
        await using (var db = sql.CreateContext())
        {
            await db.ApprovalStates.Where(a => a.DocumentId == stand.DocumentId).ExecuteDeleteAsync();
        }

        Assert.Empty(await ReturnedAsync(stand));
        Assert.True(Assert.Single(await ValuesAsync(stand)).IsCurrent);

        await SetJanuaryAsync(stand, PeriodState.Open);
        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater);
        Assert.Equal(5m, await NumberAsync(stand));
    }

    /// <summary>In an open month the return asks at once, as before.</summary>
    /// <remarks>A guard: green before the repair as well.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_sheet_returned_in_an_open_month_gets_its_refused_window_at_once()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ApproveJanuaryAsync(stand);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));

        Assert.Equal([stand.InstanceId], await ReturnedAsync(stand));
        Assert.False(Assert.Single(await ValuesAsync(stand)).IsCurrent);
    }

    /// <summary>The month is opened, but its sheet is still approved: the cell stays as it was approved.</summary>
    /// <remarks>A guard: green before the repair as well.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task An_approved_sheet_of_a_month_opened_again_keeps_its_number()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(RowWindowValueStatus.Partial));
        var approved = await NumberAsync(stand);
        Assert.NotNull(approved);
        await ApproveJanuaryAsync(stand);
        await SetJanuaryAsync(stand, PeriodState.Closed);
        await SetJanuaryAsync(stand, PeriodState.Open);

        await OpenedAsync(stand);
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater);

        Assert.Equal(approved, await NumberAsync(stand));
    }

    /// <summary>The number of a person stays, also one typed over a number the source gave in part and that no load has met since.</summary>
    /// <param name="met">A load has found the number of the person already.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task The_number_of_a_person_stays_when_the_month_is_opened_again(bool met)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(RowWindowValueStatus.Partial));
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, 42m));
        if (met)
        {
            await RunAsync(stand, new FakeWindowSource(Result(5m)), now: Now.AddMinutes(30));
        }

        await SetJanuaryAsync(stand, PeriodState.Closed);
        await SetJanuaryAsync(stand, PeriodState.Open);

        await OpenedAsync(stand);
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater);

        Assert.Equal(42m, await NumberAsync(stand));
        Assert.Equal(RowWindowValueStatus.KeptManual, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
    }

    /// <summary>Only the months of the project that has been opened: the tables of another project keep their records.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_month_opened_again_asks_for_the_tables_of_its_project_only()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await using var other = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        foreach (var each in new[] { stand, other })
        {
            await AddRowAsync(each, "R1", LocalStart, LocalEnd);
            await RunAsync(each, Answering(RowWindowValueStatus.NoData));
        }

        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));

        Assert.False(Assert.Single(await ValuesAsync(stand)).IsCurrent);
        Assert.True(Assert.Single(await ValuesAsync(other)).IsCurrent);
    }

    /// <summary>The opening sends as many commands for ten documents as for one, and queues all of their tables in one go.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task The_commands_of_an_opening_do_not_grow_with_the_documents()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        var one = await CommandsAsync(stand, tables: 1);
        await ExecuteAsync(
            $"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new
            SELECT d.ProjectId, LEFT(CONVERT(nvarchar(36), NEWID()), 30), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d CROSS JOIN (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9)) AS n (N)
             WHERE d.Id = {stand.DocumentId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT t.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, n.Id, t.TableDefId, t.CreatedAt, t.ModifiedAt
              FROM @new AS n CROSS JOIN doc.TableInstance AS t
             WHERE t.PeriodKey = 202601 AND t.Id = {stand.InstanceId};
            """);

        Assert.Equal(one, await CommandsAsync(stand, tables: 10));
    }

    private async Task<int> CommandsAsync(Stand stand, int tables)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueuesInBatch.Returns(true);
        var cost = new StatementCost();
        await using var db = cost.Context(sql.ConnectionString);
        await new MaterializationScheduler(db, jobs).EnqueueAfterTransitionAsync(stand.ProjectId, [202601], CancellationToken.None);
        var batch = Assert.Single(
            jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedManyAsync));
        Assert.Equal(typeof(IRowWindowFetchJob), batch.GetMethodInfo().GetGenericArguments()[0]);
        Assert.Equal(tables, ((IReadOnlyList<(string, object?)>)batch.GetArguments()[0]!).Count);
        return cost.Commands;
    }

    private static FakeWindowSource Answering(RowWindowValueStatus status) => status switch
    {
        RowWindowValueStatus.Partial => new FakeWindowSource(Result(3m, percentGood: 1m)),
        RowWindowValueStatus.SourceError => new FakeWindowSource(Result(3m)) { Fail = _ => true },
        _ => new FakeWindowSource(Result(null, percentGood: 0m)),
    };

    private Task SetJanuaryAsync(Stand stand, PeriodState state)
        => ExecuteAsync($"UPDATE doc.Period SET State = {(byte)state} WHERE ProjectId = {stand.ProjectId} AND PeriodKey = 202601");

    private Task<List<long>> OpenedAsync(Stand stand)
        => QueuedAsync(stand, s => s.EnqueueAfterTransitionAsync(stand.ProjectId, [202601], CancellationToken.None));

    private async Task<List<long>> ReturnedAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var sheet = await db.TableInstances.Where(i => i.PeriodKeyValue == 202601 && i.Id == stand.InstanceId)
            .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId).SingleAsync();
        return await QueuedAsync(stand, s => s.EnqueueAfterSheetReturnAsync(stand.DocumentId, sheet, 202601, CancellationToken.None));
    }

    /// <summary>The tables whose windows are queued.</summary>
    private async Task<List<long>> QueuedAsync(Stand stand, Func<MaterializationScheduler, Task> call)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var db = sql.CreateContext();
        await call(new MaterializationScheduler(db, jobs, monthRouter: scope.ServiceProvider.GetRequiredService<IMonthColumnRouter>()));
        return [.. jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<RowWindowFetchRequest>().Select(r => r.TableInstanceId)];
    }
}
