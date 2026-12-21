using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ fx-flert-sync-months-outside-project (AC-1, AC-U, AC-P): the sync reads a margin around the project dates (offsets before
/// and after), so it stores rows of the neighbouring months. A run of such a month cannot succeed (no source project for that
/// year: ECR-CALC-4091) and would show a partial month as calculated. Whatever the stream rules of the project, the sync queues
/// only the months that lie inside the dates of a linked project and have source data; months outside stay dirty, so linking a
/// project of that year later queues them by itself.
/// </summary>
public sealed partial class CalcSubjectSyncHandlerTests
{
    /// <summary>
    /// Project year 2026 with source rows in both read margins (2025-12, 2027-01) and in 2026-03: only 202603 is queued. AC-U:
    /// another calc-subject and project year (2027, rows in 2026-12, 2027-03 and 2028-01): only 202703 is queued. AC-P: one
    /// queued job per sync instead of three under the old rules.
    /// </summary>
    /// <remarks>Red on main: under the old stream rules (<c>enforced = false</c>) 202512 / 202612 and 202801 were queued.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-flert-sync-months-outside-project")]
    [InlineData(2026, false)]
    [InlineData(2026, true)]
    [InlineData(2027, false)]
    [InlineData(2027, true)]
    public async Task Синк_не_ставить_місяць_поза_датами_проєкту(int year, bool enforced)
    {
        var link = new CalcSubjectProjectLink(
            year, "P" + year.ToString(System.Globalization.CultureInfo.InvariantCulture), new DateOnly(year, 1, 1),
            new DateOnly(year, 12, 31), "UTC", 0, 31, 31, [])
        {
            Enforced = enforced,
        };
        // AC-U: the other project year runs on another calc-subject.
        var subjectId = year == 2026 ? SubjectId : SubjectId + 1;
        var (handler, store, source, jobs) = Create(
            links: [link], subject: Subject with { Code = year == 2026 ? "STREAM_A" : "STREAM_B" }, now: () => Utc(year + 1, 1, 20, 0));
        store.PeriodsWithRunsAsync(subjectId, Arg.Any<CancellationToken>()).Returns((IReadOnlySet<int>?)null);
        source.Rows =
        [
            ["E_BEFORE", Utc(year - 1, 12, 20, 0), Utc(year - 1, 12, 21, 0), 1m],
            ["E_IN", Utc(year, 3, 5, 0), Utc(year, 3, 6, 0), 2m],
            ["E_AFTER", Utc(year + 1, 1, 5, 0), Utc(year + 1, 1, 6, 0), 3m],
        ];
        var writes = Capture(store);

        var result = await handler.SyncAsync(subjectId, null, default);

        // All rows are stored (the reports and the neighbouring project see them); only the project month is queued.
        Assert.Equal(["E_AFTER", "E_BEFORE", "E_IN"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey).Order());
        var inside = (year * 100) + 3;
        Assert.Equal([inside], result.EnqueuedPeriods);
        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
            Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
            CalcSubjectService.TargetKey(subjectId, inside), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }
}
