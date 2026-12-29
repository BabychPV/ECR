using Ecr.Application.Audit;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Audit;

/// <summary>
/// A project stands on two versions of the template: its first months on the former one. The changes of those months lie under the columns and tables of that
/// version, and the history has of them what the grid of those months has.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "fx-old-number-of-other-month")]
public sealed class HistoryOfFormerVersionTests
{
    private const long DocumentId = 41;
    private const int UserId = 9;
    private const int Before = 202604;
    private const int Own = 202606;
    private const int NoLongerUsed = 9000;
    private static readonly DateTime At = new(2026, 6, 10, 8, 0, 0, DateTimeKind.Utc);

    private readonly SheetDef _sheet;
    private readonly TableDef _table;
    private readonly ColumnDef _column;
    private readonly SheetDef _formerSheet;
    private readonly TableDef _formerTable;
    private readonly ColumnDef _formerColumn;
    private readonly SheetDef _removed;
    private readonly TemplateVersionSnapshot _all;
    private readonly IColumnPathMapper _paths = Substitute.For<IColumnPathMapper>();
    private readonly IAuditReader _audit = Substitute.For<IAuditReader>();
    private readonly List<CellChangeFilter> _asked = [];
    private readonly List<RowChangeFilter> _askedRows = [];

    public HistoryOfFormerVersionTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _sheet = newer.Sheet("NEW_NAME");
        _table = newer.Table(_sheet, "T");
        _column = newer.Column(_table, "V");
        newer.Column(newer.Table(_sheet, "U"), "W");
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        _formerSheet = older.Sheet("OLD_NAME");
        _formerTable = older.Table(_formerSheet, "T");
        _formerColumn = older.Column(_formerTable, "V");
        older.Column(older.Table(_formerSheet, "U"), "W");
        _removed = older.Sheet("REMOVED");
        older.Column(older.Table(_removed, "X"), "Y");
        var today = newer.Build();
        _all = today with { Sheets = [.. today.Sheets, .. older.Build().Sheets] };

        IReadOnlyList<int> tables = [_table.Id, _formerTable.Id];
        _paths.TableLineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<int>> { [_table.Id] = tables, [_formerTable.Id] = tables });
        IReadOnlyDictionary<int, IReadOnlyList<int>> lineage = new Dictionary<int, IReadOnlyList<int>>
        {
            [_column.Id] = [_column.Id, _formerColumn.Id, NoLongerUsed],
            [_formerColumn.Id] = [_column.Id, _formerColumn.Id, NoLongerUsed],
        };
        IReadOnlyDictionary<int, IReadOnlyList<int>> inDoubt = new Dictionary<int, IReadOnlyList<int>>();
        _paths.LineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>()).Returns(lineage);
        _paths.LineageWithDoubtAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns((lineage, inDoubt));

        _audit.ReadCellChangesAsync(Arg.Do<CellChangeFilter>(_asked.Add), Arg.Any<CursorRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<CellChangeView>([], null, null));
        _audit.CountCellChangesByColumnAsync(Arg.Do<CellChangeFilter>(_asked.Add), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _audit.ReadChangedColumnsAsync(Arg.Do<CellChangeFilter>(_asked.Add), Arg.Any<CancellationToken>()).Returns([]);
    }

    /// <summary>
    /// The history of a sheet, for a month and for a year. A column of a version that the project uses no more stays with the one it became.
    /// </summary>
    [Theory]
    [InlineData("none", true, true, true)]
    [InlineData("REMOVED", true, true, true)]
    [InlineData("COLUMN", false, true, true)]
    [InlineData("TABLE", false, false, true)]
    [InlineData("SHEET", false, false, false)]
    public async Task The_history_of_a_sheet_keeps_to_the_version_of_each_month(string closed, bool cells, bool rows, bool events)
    {
        var items = await SheetHistoryAsync(Person(closed).Build());

        var filter = Assert.Single(_asked);
        Assert.Equal(cells, Finds(filter, Own, _formerColumn.Id));
        Assert.Equal(cells, Finds(filter, Before, _formerColumn.Id));
        Assert.True(Finds(filter, Own, _column.Id));
        Assert.True(Finds(filter, Own, NoLongerUsed));
        Assert.Equal(events, Finds(filter, Before, _column.Id));
        Assert.Equal(rows, FindsRows(Own, _formerTable.Id));
        Assert.Equal(rows, FindsRows(Before, _formerTable.Id));
        Assert.True(FindsRows(Own, _table.Id));
        Assert.Equal(events ? [Before, Own] : [Own], items.Select(i => i.PeriodKey).Order());
    }

    /// <summary>The history of a cell, the journal of the document with its number of changes, the summary and the columns to choose from.</summary>
    [Theory]
    [InlineData("cell")]
    [InlineData("cell of a month")]
    [InlineData("journal")]
    [InlineData("journal of a month")]
    [InlineData("journal of a column")]
    [InlineData("summary")]
    [InlineData("columns")]
    public async Task The_history_of_a_cell_and_the_journal_keep_to_the_version_of_each_month(string place)
    {
        await ExpectAsync(place, "none", found: true);
        await ExpectAsync(place, "REMOVED", found: true);
        await ExpectAsync(place, "COLUMN", found: false);
        await ExpectAsync(place, "TABLE", found: false);
        await ExpectAsync(place, "SHEET", found: false);
    }

    private async Task ExpectAsync(string place, string closed, bool found)
    {
        _asked.Clear();
        await JournalAsync(place, Person(closed).Permission(GetCellChangesHandler.Permission).Build());

        Assert.NotEmpty(_asked);
        Assert.All(_asked, filter =>
        {
            Assert.Equal(found, Finds(filter, filter.PeriodKey ?? Before, _formerColumn.Id));
            Assert.True(Finds(filter, filter.PeriodKey ?? Own, _column.Id));
            Assert.True(Finds(filter, filter.PeriodKey ?? Own, NoLongerUsed));
        });
    }

    /// <summary>Whether the journal finds a change by this filter, as its query does.</summary>
    private static bool Finds(CellChangeFilter filter, int periodKey, int columnDefId)
        => (filter.PeriodKey is null || filter.PeriodKey == periodKey || filter.OtherPeriodKeys?.Contains(periodKey) == true
            || filter.OwnerPeriodColumns?.Any(o => o.PeriodKey == periodKey && o.ColumnDefIds.Contains(columnDefId)) == true)
           && (filter.ColumnDefId is null || (filter.ColumnLineage ?? [filter.ColumnDefId.Value]).Contains(columnDefId))
           && filter.VisibleColumnIds!.Contains(columnDefId)
           && (filter.MonthColumns is null || filter.MonthColumns.Any(m => m.Holds(periodKey, columnDefId)));

    private bool FindsRows(int periodKey, int tableDefId) => _askedRows.Any(f => f.PeriodKey == periodKey && f.VisibleTableIds.Contains(tableDefId));

    private AccessBuilder Person(string closed)
    {
        var person = new AccessBuilder { UserId = UserId }.Permission("Document.View").Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        return closed switch
        {
            "none" => person,
            "REMOVED" => person.Deny(ResourceKind.Sheet, _removed.Id),
            "COLUMN" => person.Deny(ResourceKind.Column, _formerColumn.Id),
            "TABLE" => person.Deny(ResourceKind.Table, _formerTable.Id),
            _ => person.Deny(ResourceKind.Sheet, _formerSheet.Id),
        };
    }

    private (IAccessDecisionService Access, ICurrentUser User) Reader(AccessProfile profile)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns((int?)AccessBuilder.ProjectId);
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, _all));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return (access, user);
    }

    private async Task JournalAsync(string place, AccessProfile profile)
    {
        var (access, user) = Reader(profile);
        var handler = new GetCellChangesHandler(_audit, access, user, columns: _paths);
        var (from, to) = (At.AddDays(-20), At);
        var ofDocument = new CellChangeFilter(from, to, DocumentId);
        var ofCell = ofDocument with { RowKey = "R1", ColumnDefId = _column.Id };
        switch (place)
        {
            case "summary":
                await handler.SummaryAsync(ofDocument, CancellationToken.None);
                break;
            case "columns":
                await handler.ChangedColumnsAsync(from, to, DocumentId, CancellationToken.None);
                break;
            default:
                var filter = place switch
                {
                    "cell" => ofCell,
                    "cell of a month" => ofCell with { PeriodKey = Before },
                    "journal of a month" => ofDocument with { PeriodKey = Before },
                    "journal of a column" => ofDocument with { ColumnDefId = _column.Id },
                    _ => ofDocument,
                };
                await handler.HandleAsync(filter, new CursorRequest(), CancellationToken.None);
                break;
        }
    }

    private async Task<IReadOnlyList<SheetActivityItem>> SheetHistoryAsync(AccessProfile profile)
    {
        var (access, user) = Reader(profile);
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetHistoryAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<int>(), Arg.Any<CancellationToken>(), Arg.Any<long?>()).Returns(
        [
            new ApprovalEventRecord("NEW_NAME", DocumentStatus.Draft, DocumentStatus.Submitted, ApprovalAction.Submit, 5, "Editor", At, null, null),
        ]);
        var rowChanges = Substitute.For<IRowChangeAudit>();
        rowChanges.ReadRowChangesAsync(
            Arg.Do<RowChangeFilter>(_askedRows.Add), Arg.Any<int>(), Arg.Any<(DateTime At, long Id)?>(), Arg.Any<CancellationToken>()).Returns([]);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.GetDocumentAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(DocumentId, AccessBuilder.ProjectId, 2));
        router.RoutesComputedVersion(2).Returns(true);
        router.YearPeriodKeysAsync(AccessBuilder.ProjectId, 2026, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<int>)[Before, Own]);
        var documents = Substitute.For<IDocumentStore>();
        documents.FindTemplateIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(3);
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSummary(DocumentId, AccessBuilder.ProjectId, "DOC", At, 1, new Dictionary<string, string>()));
        var timeline = Substitute.For<IProjectVersionTimeline>();
        timeline.VersionOfAsync(AccessBuilder.ProjectId, 3, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.ArgAt<int>(2) == Before ? 1 : 2);

        var handler = new GetSheetActivityHandler(
            new GetDocumentHandler(documents, access, user), new SheetActivityQuery(_audit, workflow, rowChanges: rowChanges), access, user,
            new OutOfDateReasons(documents, timeline, _paths), router, columnPaths: _paths);
        var page = await handler.HandleAsync(
            DocumentId, _sheet.Id, Own, byUserId: null, includeSystem: false, limit: 0, cursor: null, CancellationToken.None, year: true);
        return page.Items;
    }
}
