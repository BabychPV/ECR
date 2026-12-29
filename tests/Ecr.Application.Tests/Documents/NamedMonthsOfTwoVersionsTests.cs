using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// The document has the sheets of the later version of the template, and a text names a month of the former one: the sheet is asked as what it is in the version
/// of the month.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "ФВ-6.6")]
public sealed class NamedMonthsOfTwoVersionsTests
{
    private const long DocumentId = 41;
    private const int Before = 202604;
    private const int Own = 202606;

    private readonly TableDef _table;
    private readonly SheetDef _newer;
    private readonly SheetDef _older;
    private readonly TemplateVersionSnapshot _all;

    public NamedMonthsOfTwoVersionsTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _newer = newer.Sheet("SHEET");
        _table = newer.Table(_newer, "T", TableRowMode.Dynamic);
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        _older = older.Sheet("SHEET");
        older.Table(_older, "T", TableRowMode.Dynamic);
        var today = newer.Build();
        _all = today with
        {
            Sheets = [.. today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Own, 2)],
        };
    }

    [Theory]
    [InlineData("none", true, true)]
    [InlineData("older", false, true)]
    [InlineData("newer", false, false)]
    public async Task A_month_is_named_when_its_version_shows_a_sheet_of_the_document(string closed, bool before, bool own)
    {
        var (access, profile) = Reader(closed);
        var documents = Substitute.For<IDocumentStore>();
        documents.GetIncludedSheetIdsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns([_newer.Id]);

        var sees = Ecr.Application.Documents.NamedMonths.For(access, profile, documents);

        Assert.Equal(
            (before, own), (await sees(DocumentId, Before, CancellationToken.None), await sees(DocumentId, Own, CancellationToken.None)));
    }

    /// <summary>The approved months that did not take new rows are named by the same rule.</summary>
    [Theory]
    [InlineData("none", "2026-04, 2026-06", false)]
    [InlineData("older", "2026-06", true)]
    public async Task The_approved_months_without_the_new_rows_are_named_by_the_same_rule(string closed, string expected, bool hidden)
    {
        var (access, profile) = Reader(closed);
        var rows = Substitute.For<IRowStore>();
        rows.GetRowIdsAsync(9, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, long> { ["NEW"] = 1 });

        var told = await RowsLeftOut.ToldAsync(
            rows, access, periods: null, profile, new TableInstanceRef(9, DocumentId, _table.Id, 2, 202607), _table,
            new HashSet<int> { Before, Own }, ["NEW"], "en", CancellationToken.None);

        Assert.Equal((expected, hidden), (told?.Months, told?.HiddenMonths ?? false));
    }

    private (IAccessDecisionService Access, AccessProfile Profile) Reader(string closed)
    {
        var reader = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (closed != "none")
        {
            reader.Deny(ResourceKind.Sheet, closed == "older" ? _older.Id : _newer.Id);
        }

        var profile = reader.Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, _all));
        return (access, profile);
    }
}
