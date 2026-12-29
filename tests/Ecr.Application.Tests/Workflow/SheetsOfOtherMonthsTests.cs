using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>What a sheet is in the version of the template that another month stands on.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "fx-old-number-of-other-month")]
public sealed class SheetsOfOtherMonthsTests
{
    private const long DocumentId = 41;
    private const int Template = 3;
    private const int Before = 202604;
    private const int Same = 202605;
    private const int Own = 202606;

    private readonly SheetDef _renamed;
    private readonly SheetDef _added;
    private readonly SheetDef _former;
    private readonly SheetDef _removed;
    private readonly TemplateVersionSnapshot _today;
    private readonly TemplateVersionSnapshot _all;
    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
    private readonly IProjectVersionTimeline _timeline = Substitute.For<IProjectVersionTimeline>();
    private readonly IColumnPathMapper _paths = Substitute.For<IColumnPathMapper>();

    public SheetsOfOtherMonthsTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _renamed = newer.Sheet("NEW_NAME");
        var table = newer.Table(_renamed, "T");
        _added = newer.Sheet("ADDED");
        var addedTable = newer.Table(_added, "A");
        _today = newer.Build();
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        _former = older.Sheet("OLD_NAME");
        var formerTable = older.Table(_former, "T");
        _removed = older.Sheet("REMOVED");
        older.Table(_removed, "R");
        int[] one = [table.Id, formerTable.Id];
        _all = _today with
        {
            Sheets = [.. _today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Same, 2)],
            RenamedTables = one.ToDictionary(id => id, _ => (IReadOnlyList<int>)one),
        };
        _documents.FindTemplateIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(Template);
        _timeline.VersionOfAsync(AccessBuilder.ProjectId, Template, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<int>(2) == Before ? 1 : 2);
        _paths.TableLineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<int>> { [table.Id] = [table.Id, formerTable.Id], [addedTable.Id] = [addedTable.Id] });
    }

    /// <summary>
    /// A renamed sheet is found by the pair the move kept. A sheet that was removed belongs to no sheet of today, and one that was added is nothing known in the
    /// older version. A month on the version of today has the sheet itself.
    /// </summary>
    [Fact]
    public async Task A_sheet_is_found_in_the_version_of_the_month()
    {
        var find = await LoadAsync((_renamed.Id, Before), (_renamed.Id, Same), (_added.Id, Before), (_added.Id, Same), (_renamed.Id, Own), (_renamed.Id, null),
            (_added.Id, null));

        Assert.Equal([_former.Id, _renamed.Id], find(_renamed.Id, Before));
        Assert.Equal([_renamed.Id], find(_renamed.Id, Same));
        Assert.Equal([_renamed.Id], find(_renamed.Id, Own));
        Assert.Equal([_former.Id, _renamed.Id], find(_renamed.Id, null));
        Assert.Null(find(_added.Id, Before));
        Assert.Null(find(_added.Id, null));
        Assert.Equal([_added.Id], find(_added.Id, Same));
        Assert.Single(_documents.ReceivedCalls());
        Assert.Single(_paths.ReceivedCalls());
    }

    /// <summary>Months of the same version need no lineage, the own month needs nothing at all.</summary>
    [Fact]
    public async Task Nothing_is_read_that_the_changes_do_not_need()
    {
        var own = await LoadAsync((_renamed.Id, Own));
        Assert.Equal([_renamed.Id], own(_renamed.Id, Own));
        Assert.Empty(_documents.ReceivedCalls());

        var same = await LoadAsync((_renamed.Id, Same));
        Assert.Equal([_renamed.Id], same(_renamed.Id, Same));
        Assert.Empty(_paths.ReceivedCalls());
    }

    /// <summary>The facts of an approval name each change by what its sheet is in the version of the month.</summary>
    [Fact]
    public async Task The_facts_of_an_approval_name_the_changes_of_other_months()
    {
        var at = new DateTime(2026, 6, 10, 8, 0, 0, DateTimeKind.Utc);
        ChangedInput Change(SheetDef sheet, int? month, int minutes)
            => new(sheet.Id, month, at.AddMinutes(minutes), 5, "Editor", CellChangeOrigins.FormulasNotWorkedOut);
        var profile = Profile();
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(DocumentId, Own, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(at, at.AddMinutes(9)) { RunStartedAt = at, LastInputAt = at.AddMinutes(9) });
        methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([7]);
        var changed = Substitute.For<IChangedInputStore>();
        changed.LastBySheetAsync(default, default, default, default, default!, default!, default).ReturnsForAnyArgs(
        [
            Change(_added, Same, 4), Change(_renamed, Before, 3), Change(_added, Before, 2), Change(_renamed, Same, 1),
        ]);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(_today);
        _documents.GetTemplateVersionIdForPeriodAsync(DocumentId, Own, Arg.Any<CancellationToken>()).Returns(2);
        var access = Substitute.For<IAccessDecisionService>();
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, _all));
        var approval = new OutOfDateApproval(
            methodologies, Substitute.For<ITemplateVersionStore>(), metadata, _documents, access, changed, _timeline, _paths);

        var found = await approval.FindAsync(profile, DocumentId, _renamed.Id, new PeriodKey(Own), CancellationToken.None);

        Assert.NotNull(found.Facts);
        Assert.Equal(
            [
                (_added.Id, Same, at.AddMinutes(4), "Editor"), (_renamed.Id, Before, at.AddMinutes(3), "Editor"),
                (_renamed.Id, Same, at.AddMinutes(1), "Editor"), (_added.Id, null, null, null),
            ],
            found.Facts.Changes.Select(c => ((int, int?, DateTime?, string?))(c.SheetDefId, c.PeriodKey, c.ChangedAt, c.ChangedBy)));
    }

    private AccessProfile Profile()
        => new AccessBuilder { UserId = 9 }
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Deny(ResourceKind.Sheet, _removed.Id).Build();

    private Task<Func<int, int?, IReadOnlyList<int>?>> LoadAsync(params (int, int?)[] changes)
    {
        var profile = Profile();
        return SheetsOfOtherMonths.LoadAsync(
            profile, DocumentReadScope.For(profile, AccessBuilder.ProjectId, _all), _today, DocumentId, Own, changes, _documents, _timeline, _paths,
            CancellationToken.None);
    }
}
