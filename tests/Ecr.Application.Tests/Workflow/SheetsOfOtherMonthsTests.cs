using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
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
        _all = _today with { Sheets = [.. _today.Sheets, .. older.Build().Sheets] };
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
        var find = await LoadAsync((_renamed.Id, Before), (_renamed.Id, Same), (_added.Id, Before), (_added.Id, Same), (_renamed.Id, Own), (_renamed.Id, null));

        Assert.Equal([_former.Id, _renamed.Id], find(_renamed.Id, Before));
        Assert.Equal([_renamed.Id], find(_renamed.Id, Same));
        Assert.Equal([_renamed.Id], find(_renamed.Id, Own));
        Assert.Equal([_former.Id, _renamed.Id], find(_renamed.Id, null));
        Assert.Null(find(_added.Id, Before));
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

    private Task<Func<int, int?, IReadOnlyList<int>?>> LoadAsync(params (int, int?)[] changes)
    {
        var profile = new AccessBuilder { UserId = 9 }
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Deny(ResourceKind.Sheet, _removed.Id).Build();
        return SheetsOfOtherMonths.LoadAsync(
            profile, DocumentReadScope.For(profile, AccessBuilder.ProjectId, _all), _today, DocumentId, Own, changes, _documents, _timeline, _paths,
            CancellationToken.None);
    }
}
