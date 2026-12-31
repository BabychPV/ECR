using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Two requests for the events of one source are one job. Whichever comes first, the run reads what both ask for, and whoever waits for one of
/// them does not see the end of a run that did only the other.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "fx-refresh-event-row-conflict")]
public sealed class SourceEventMergeDbTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private const string January = "2026-01-01T00:00:00Z";
    private const string February = "2026-02-01T00:00:00Z";
    private const string March = "2026-03-01T00:00:00Z";

    /// <summary>Requests as "from|to|changes since|busy documents", in both orders.</summary>
    [Theory]
    [InlineData(January + "|" + February + "||", February + "|" + March + "||", January + "|" + March + "||")]
    [InlineData(February + "|" + March + "||", "|||", "|||")]
    [InlineData(February + "|" + March + "||7", "|||", "|||")]
    [InlineData("||" + February + "|", "|||7", "|||")]
    [InlineData("||" + February + "|", "||" + January + "|", "||" + January + "|")]
    [InlineData("|||7", "|||7,8", "|||7,8")]
    public async Task Requests_of_one_source_become_one_run_for_both(string one, string other, string expected)
    {
        Assert.Equal(expected, await MergedAsync(one, other));
        Assert.Equal(expected, await MergedAsync(other, one));
    }

    /// <summary>The run is tried again and gives way to the request that waits behind it.</summary>
    [Theory]
    [InlineData("|||", February + "|" + March + "||")]
    [InlineData(February + "|" + March + "||", "|||")]
    public async Task Run_that_gives_way_passes_its_window_on(string running, string behind)
    {
        await using var host = NewHost();
        var jobs = Scheduler(host);
        var target = SourceEventSyncTarget.Of(5);
        await jobs.EnqueueCoalescedAsync<ISourceEventSyncJob>(target, Request(running), CancellationToken.None);
        var claimed = await host.ClaimLaneOfAsync<ISourceEventSyncJob>();
        Assert.NotNull(claimed);
        var waiting = await jobs.EnqueueCoalescedAsync<ISourceEventSyncJob>(target, Request(behind), CancellationToken.None);

        Assert.True(await host.Queue.DeferAsync(claimed.Claim, TimeSpan.Zero, CancellationToken.None));

        Assert.Equal("|||", Text(SourceEventSyncRequest.Parse((await RowAsync(waiting))!.Payload)));
    }

    /// <summary>
    /// A person confirmed a removal while a run waits: the run has the confirmation, whichever request came first. Of two numbers for one mapping
    /// the smaller holds: more than somebody has seen is never removed. Two that were shown different rows have confirmed none in common (F373).
    /// </summary>
    [Fact]
    public async Task Confirmation_of_a_removal_survives_the_merge()
    {
        var plain = new SourceEventSyncRequest(5);
        var confirmed = new SourceEventSyncRequest(5, ConfirmRemoval: true, ConfirmedRemovals: [new(3, 40, "seen40__"), new(4, 7, "seen7___")]);
        var other = new SourceEventSyncRequest(5, ConfirmRemoval: true, ConfirmedRemovals: [new(3, 25, "seen25__"), new(9, 1)]);
        var again = new SourceEventSyncRequest(5, ConfirmRemoval: true, ConfirmedRemovals: [new(3, 40, "seen40__")]);
        // Differs from the first only in the case of its letters: other rows.
        var otherCase = new SourceEventSyncRequest(5, ConfirmRemoval: true, ConfirmedRemovals: [new(3, 40, "SEEN40__")]);
        var withoutRows = new SourceEventSyncRequest(5, ConfirmRemoval: true, ConfirmedRemovals: [new(3, 40)]);
        // A list without the confirmation itself opens nothing.
        var unconfirmed = new SourceEventSyncRequest(5, ConfirmedRemovals: [new(8, 1000)]);

        foreach (var (one, two, expected) in new[]
                 {
                     (plain, confirmed, "3:40:seen40__ 4:7:seen7___"), (confirmed, other, "3:25: 4:7:seen7___ 9:1:-"), (confirmed, otherCase, "3:40: 4:7:seen7___"),
                     (confirmed, withoutRows, "3:40:- 4:7:seen7___"),
                     (unconfirmed, confirmed, "3:40:seen40__ 4:7:seen7___"), (confirmed, again, "3:40:seen40__ 4:7:seen7___"), (plain, plain, "-"),
                 })
        {
            Assert.Equal(expected, Confirmed(await MergedAsync(one, two)));
            Assert.Equal(expected, Confirmed(await MergedAsync(two, one)));
            Assert.Equal(expected, Confirmed(one.MergedWith(two)));
            Assert.Equal(expected, Confirmed(two.MergedWith(one)));
        }

        static string Confirmed(SourceEventSyncRequest request) => !request.ConfirmRemoval
            ? "-"
            : string.Join(' ', (request.ConfirmedRemovals ?? []).OrderBy(c => c.MapId).Select(c => $"{c.MapId}:{c.Candidates}:{c.Rows ?? "-"}"));
    }

    private async Task<string> MergedAsync(string first, string second) => Text(await MergedAsync(Request(first), Request(second)));

    private async Task<SourceEventSyncRequest> MergedAsync(SourceEventSyncRequest first, SourceEventSyncRequest second)
    {
        await using var host = NewHost();
        var jobs = Scheduler(host);
        var target = $"source-events-{Guid.NewGuid():N}";
        var id = await jobs.EnqueueCoalescedAsync<ISourceEventSyncJob>(target, first, CancellationToken.None);
        Assert.Equal(id, await jobs.EnqueueCoalescedAsync<ISourceEventSyncJob>(target, second, CancellationToken.None));
        return SourceEventSyncRequest.Parse((await RowAsync(id))!.Payload);
    }

    private static SourceEventSyncRequest Request(string text)
    {
        var parts = text.Split('|');
        return new SourceEventSyncRequest(5, Moment(parts[0]), Moment(parts[1]), ChangedSinceUtc: Moment(parts[2]))
        {
            Busy = parts[3].Length == 0
                ? null
                : [.. parts[3].Split(',').Select(d => new SourceEventBusyRows(long.Parse(d, CultureInfo.InvariantCulture), 202601))],
        };

        static DateTime? Moment(string part)
            => part.Length == 0 ? null : DateTime.Parse(part, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
    }

    private static string Text(SourceEventSyncRequest request)
    {
        return $"{Moment(request.FromUtc)}|{Moment(request.ToUtc)}|{Moment(request.ChangedSinceUtc)}|"
               + string.Join(',', (request.Busy ?? []).Select(b => b.DocumentId).Order());

        static string? Moment(DateTime? at) => at?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    private static DbBackgroundJobScheduler Scheduler(Host host)
        => new(host.Queue, new QuartzJobScheduler(null, new JobProgressStore(host.Db), new SystemClock()), new JobQueueSignal());
}
