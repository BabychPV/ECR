// tests/Ecr.Application.Tests/Documents/StandIns/OwnerStandInStateTests.cs
using Ecr.Application.Documents.StandIns;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Application.Tests.Documents.StandIns;

/// <summary>F384: where an entry is in time, by the days of the project and not of the server.</summary>
public sealed class OwnerStandInStateTests
{
    /// <summary>March 10 to 12, 2027, in a zone of UTC+5 without summer time: from 19:00 UTC on March 9 to 19:00 UTC on March 12.</summary>
    [Theory]
    [InlineData("2027-03-09T18:59:59", OwnerStandInState.Planned)]
    [InlineData("2027-03-09T19:00:00", OwnerStandInState.OnNow)]
    [InlineData("2027-03-12T18:59:59", OwnerStandInState.OnNow)]
    [InlineData("2027-03-12T19:00:00", OwnerStandInState.Ended)]
    public void The_state_changes_at_midnight_of_the_project(string utcNow, OwnerStandInState expected)
        => Assert.Equal(expected, OwnerStandInRules.StateOf(Row(endedAt: null), Utc(utcNow)));

    [Theory]
    [InlineData("2027-03-09T18:59:59", OwnerStandInState.Cancelled)]
    [InlineData("2027-03-09T19:00:00", OwnerStandInState.EndedEarly)]
    [InlineData("2027-03-12T18:59:59", OwnerStandInState.EndedEarly)]
    [InlineData("2027-03-12T19:00:00", OwnerStandInState.Ended)]
    public void An_ended_entry_keeps_the_state_of_the_moment_it_was_ended(string endedAt, OwnerStandInState expected)
        => Assert.Equal(expected, OwnerStandInRules.StateOf(Row(Utc(endedAt)), Utc("2027-06-01T00:00:00")));

    private static DateTime Utc(string text)
        => DateTime.SpecifyKind(DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

    private static OwnerStandInRow Row(DateTime? endedAt)
        => new()
        {
            Id = 1,
            Project = new StandInProject(7, "NORTH2027", DocumentAccessMode.OwnerScoped, ProjectStatus.Active, false, "Asia/Karachi"),
            OwnerUserId = 3,
            OwnerDisplayName = "A. Example",
            OwnerDocumentCount = 6,
            StandInUserId = 4,
            StandInDisplayName = "B. Example",
            StandInIsActive = true,
            FirstDay = new DateOnly(2027, 3, 10),
            LastDay = new DateOnly(2027, 3, 12),
            AllDocuments = true,
            Documents = [],
            MayApprove = false,
            CreatedByDisplayName = "A. Example",
            EndedAt = endedAt,
            EndedByDisplayName = null,
            RowVersion = [1],
        };
}
