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

/// <summary>An approval is told of changes in months that stand on another version of the template.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "fx-old-number-of-other-month")]
public sealed class ApprovalFactsOfOtherMonthsTests
{
    private const long DocumentId = 41;
    private const int Before = 202604;
    private const int Same = 202605;
    private const int Own = 202606;

    private readonly SheetDef _renamed;
    private readonly SheetDef _added;
    private readonly SheetDef _removed;
    private readonly TemplateVersionSnapshot _today;
    private readonly TemplateVersionSnapshot _all;
    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();

    public ApprovalFactsOfOtherMonthsTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _renamed = newer.Sheet("NEW_NAME");
        var table = newer.Table(_renamed, "T");
        _added = newer.Sheet("ADDED");
        newer.Table(_added, "A");
        _today = newer.Build();
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        var former = older.Sheet("OLD_NAME");
        var formerTable = older.Table(former, "T");
        _removed = older.Sheet("REMOVED");
        older.Table(_removed, "R");
        int[] one = [table.Id, formerTable.Id];
        _all = _today with
        {
            Sheets = [.. _today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Same, 2)],
            RenamedTables = one.ToDictionary(id => id, _ => (IReadOnlyList<int>)one),
        };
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
            methodologies, Substitute.For<ITemplateVersionStore>(), metadata, _documents, access, changed);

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
}
