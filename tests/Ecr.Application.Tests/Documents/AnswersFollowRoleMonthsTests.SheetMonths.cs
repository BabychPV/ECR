using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// The states of a sheet by month, for a table with a column per month and for a table of source events. Another table of the sheet is open in
/// both months, so the months themselves are not hidden.
/// </summary>
public sealed partial class AnswersFollowRoleMonthsTests
{
    private const int OldVersion = 5;
    private const int NewVersion = 6;

    /// <summary>A second role closes the table in May: the state of the sheet in May is told by the limits of May.</summary>
    [Theory]
    [InlineData(true, false, "202605, 202606")]
    [InlineData(true, true, "202606")]
    [InlineData(false, false, "202605, 202606")]
    [InlineData(false, true, "202606")]
    [Trait("Requirement", "F337")]
    public async Task The_months_of_a_sheet_are_those_its_table_is_open_in(bool events, bool closed, string expected)
    {
        var version = SheetOf(NewVersion, 500, events);
        var basis = ReaderOf().Build();

        Assert.Equal(expected, await MonthsAsync(closed ? ClosedInMay(basis, $"{ResourceKind.Table}:{version.Table.Id}") : basis, version, version, events));
    }

    /// <summary>May stands on the version before: its state is not told when the table of that version is closed.</summary>
    [Theory]
    [InlineData(true, false, "202605, 202606")]
    [InlineData(true, true, "202606")]
    [InlineData(false, false, "202605, 202606")]
    [InlineData(false, true, "202606")]
    [Trait("Requirement", "F337")]
    public async Task A_month_of_another_version_goes_by_the_table_of_that_version(bool events, bool closed, string expected)
    {
        var (before, after) = (SheetOf(OldVersion, 1, events), SheetOf(NewVersion, 500, events));
        var reader = ReaderOf();

        // Closing the other table leaves limits to count, and nothing of the asked one closed.
        Assert.Equal(
            expected,
            await MonthsAsync(reader.Deny(ResourceKind.Table, closed ? before.Table.Id : before.Other.Id).Build(), before, after, events));
    }

    /// <summary>
    /// The table of source events got another code with the version of June: the table May was written into is found by its events, not by the code.
    /// </summary>
    /// <remarks>Mutation: the months of events go by the tables of the versions only.</remarks>
    [Theory]
    [InlineData(false, "202605, 202606")]
    [InlineData(true, "202606")]
    [Trait("Requirement", "F337")]
    public async Task A_month_of_events_goes_by_the_table_they_were_written_into(bool closed, string expected)
    {
        var (before, after) = (SheetOf(OldVersion, 1, events: true, "EVENTS_BEFORE"), SheetOf(NewVersion, 500, events: true));

        Assert.Equal(
            expected,
            await MonthsAsync(ReaderOf().Deny(ResourceKind.Table, closed ? before.Table.Id : before.Other.Id).Build(), before, after, events: true));
    }

    private static AccessBuilder ReaderOf()
        => new AccessBuilder { UserId = Reader }
            .Permission(GetSubmissionTargetHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);

    private static (SheetDef Sheet, TableDef Table, TableDef Other, TemplateVersionSnapshot Snapshot) SheetOf(
        int version, int nextId, bool events, string eventsCode = "EVENTS")
    {
        var template = new TemplateBuilder { TemplateVersionId = version, NextId = nextId };
        var sheet = template.Sheet("S");
        var table = events
            ? template.Table(sheet, eventsCode, TableRowMode.Dynamic, TableLayoutKind.Static)
            : template.Table(sheet, "YEAR", TableRowMode.Fixed, TableLayoutKind.MonthsInColumns);
        for (var month = 1; month <= 6; month++)
        {
            template.Column(table, $"C{month}", isMonthColumn: !events);
        }

        var other = template.Table(sheet, "OTHER");
        template.Column(other, "VOL");
        return (sheet, table, other, template.Build() with { YearLayout = true });
    }

    /// <summary>The months with a state in the answer for June; May stands on <paramref name="before"/>.</summary>
    private static async Task<string> MonthsAsync(
        AccessProfile profile, (SheetDef Sheet, TableDef Table, TableDef Other, TemplateVersionSnapshot Snapshot) before,
        (SheetDef Sheet, TableDef Table, TableDef Other, TemplateVersionSnapshot Snapshot) after, bool events)
    {
        var both = ReferenceEquals(before.Snapshot, after.Snapshot)
            ? after.Snapshot
            : after.Snapshot with
            {
                Sheets = [.. after.Snapshot.Sheets, .. before.Snapshot.Sheets],
                ColumnsById = after.Snapshot.ColumnsById.Concat(before.Snapshot.ColumnsById).ToDictionary(c => c.Key, c => c.Value),
            };
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Reader, Arg.Any<CancellationToken>()).Returns(profile);
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, both, Reader, DocumentId));
        access.CanReadDocumentAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanReadDocumentAsync(profile, DocumentId, Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        var user = Substitute.For<Ecr.Application.Common.ICurrentUser>();
        user.UserId.Returns(Reader);
        var documents = Substitute.For<IDocumentStore>();
        documents.HasSheetAsync(DocumentId, after.Sheet.Id, Arg.Any<CancellationToken>()).Returns(true);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(before.Snapshot.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(before.Snapshot);
        metadata.GetAsync(after.Snapshot.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(after.Snapshot);
        var timeline = Substitute.For<IProjectVersionTimeline>();
        timeline.VersionOfAsync(AccessBuilder.ProjectId, Arg.Any<int?>(), May, Arg.Any<CancellationToken>()).Returns(before.Snapshot.TemplateVersionId);
        timeline.VersionOfAsync(AccessBuilder.ProjectId, Arg.Any<int?>(), June, Arg.Any<CancellationToken>()).Returns(after.Snapshot.TemplateVersionId);
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSubmissionCalendarAsync(DocumentId, after.Sheet.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<long?>())
            .Returns(new SubmissionCalendar(
                ProjectStatus.Active, false, PeriodKind.Monthly,
                [
                    new SubmissionCalendarPeriod(May, PeriodState.Open, DocumentStatus.Draft),
                    new SubmissionCalendarPeriod(June, PeriodState.Open, DocumentStatus.Draft),
                ])
            {
                ProjectId = AccessBuilder.ProjectId,
            });
        var months = Substitute.For<IMonthlyEventTables>();
        months.ReadAsync(DocumentId, after.Snapshot, 2026, Arg.Any<CancellationToken>()).Returns(
            events
                ? new MonthlyEventTables(
                    new HashSet<int> { after.Table.Id },
                    [
                        new(after.Table.Id, May, 1, before.Table.Id, before.Snapshot.TemplateVersionId),
                        new(after.Table.Id, June, 2, after.Table.Id, after.Snapshot.TemplateVersionId),
                    ])
                : MonthlyEventTables.None);

        var target = await new GetSubmissionTargetHandler(
                workflow, documents, metadata, access, user, new TestClock(Now), timeline: timeline, eventTables: months)
            .HandleAsync(DocumentId, after.Sheet.Id, June, CancellationToken.None);

        return string.Join(", ", target.MonthColumns.Select(m => m.PeriodKey));
    }
}
