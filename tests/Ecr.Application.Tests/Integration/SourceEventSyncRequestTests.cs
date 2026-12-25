using System.Globalization;
using Ecr.Application.Ports;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>Whose month a run of the events of a source reads.</summary>
[Trait("Card", "fx-refresh-event-row-conflict")]
public sealed class SourceEventSyncRequestTests
{
    /// <summary>January is asked for; the run has a start, an end and, for the changes only, their limit.</summary>
    [Theory]
    [InlineData(null, null, null, true)]
    [InlineData("2026-01-01", "2026-02-01", null, true)]
    [InlineData("2025-12-01", null, null, true)]
    [InlineData("2026-01-02", null, null, false)]
    [InlineData(null, "2026-01-31", null, false)]
    [InlineData("2026-02-01", "2026-03-01", null, false)]
    [InlineData(null, null, "2025-12-01", false)]
    public void Run_covers_a_month_only_when_it_reads_all_of_it(string? from, string? to, string? changedSince, bool covers)
        => Assert.Equal(
            covers,
            new SourceEventSyncRequest(5, Day(from), Day(to), ChangedSinceUtc: Day(changedSince)).Covers(Day("2026-01-01")!.Value, Day("2026-02-01")!.Value));

    private static DateTime? Day(string? text)
        => text is null ? null : DateTime.SpecifyKind(DateTime.Parse(text, CultureInfo.InvariantCulture), DateTimeKind.Utc);
}
