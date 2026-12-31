using Ecr.Application.Audit;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Tests.Documents;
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
    private readonly TemplateVersionSnapshot _today;
    private readonly TemplateVersionSnapshot _all;
    private readonly IColumnPathMapper _paths = Substitute.For<IColumnPathMapper>();
    private readonly IAuditReader _audit = Substitute.For<IAuditReader>();
    private readonly List<CellChangeFilter> _asked = [];
    private readonly List<RowChangeFilter> _askedRows = [];

    public HistoryOfFormerVersionTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _sheet = newer.Sheet("KEPT");
        _table = newer.Table(_sheet, "NEW_T");
        _column = newer.Column(_table, "V");
        var otherTable = newer.Table(_sheet, "U");
        newer.Column(otherTable, "W");
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        _formerSheet = older.Sheet("KEPT");
        _formerTable = older.Table(_formerSheet, "OLD_T");
        _formerColumn = older.Column(_formerTable, "V");
        var formerOtherTable = older.Table(_formerSheet, "U");
        older.Column(formerOtherTable, "W");
        _removed = older.Sheet("REMOVED");
        older.Column(older.Table(_removed, "X"), "Y");
        _today = newer.Build();

        // The move renamed the table T of a sheet that kept its code, so there is a pair for its column; the table U is known by its code.
        _all = _today with
        {
            Sheets = [.. _today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Own, 2)],
            RenamedTables = Pairs((_table.Id, _formerTable.Id)),
            RenamedColumns = Pairs((_column.Id, _formerColumn.Id)),
        };

        IReadOnlyList<int> tables = [_table.Id, _formerTable.Id];
        _paths.TableLineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<int>> { [_table.Id] = tables, [_formerTable.Id] = tables });
        IReadOnlyDictionary<int, IReadOnlyList<int>> lineage = new Dictionary<int, IReadOnlyList<int>>
        {
            [_column.Id] = [_column.Id, _formerColumn.Id, NoLongerUsed],
            [_formerColumn.Id] = [_column.Id, _formerColumn.Id, NoLongerUsed],
        };
        IReadOnlyDictionary<int, IReadOnlyList<int>> inDoubt = new Dictionary<int, IReadOnlyList<int>>();

        // As the real one: only of the columns asked for.
        IReadOnlyDictionary<int, IReadOnlyList<int>> Of(IReadOnlyCollection<int> asked)
            => asked.ToDictionary(id => id, id => lineage.GetValueOrDefault(id) ?? [id]);
        _paths.LineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => Of(call.Arg<IReadOnlyCollection<int>>()));
        _paths.LineageWithDoubtAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => (Of(call.Arg<IReadOnlyCollection<int>>()), inDoubt));

        _audit.ReadCellChangesAsync(Arg.Do<CellChangeFilter>(_asked.Add), Arg.Any<CursorRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<CellChangeView>([], null, null));
        _audit.CountCellChangesByColumnAsync(Arg.Do<CellChangeFilter>(_asked.Add), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns([]);
        _audit.ReadChangedColumnsAsync(Arg.Do<CellChangeFilter>(_asked.Add), Arg.Any<CancellationToken>()).Returns([]);
    }

    private static Dictionary<int, IReadOnlyList<int>> Pairs(params (int Newer, int Older)[] pairs)
        => pairs.SelectMany(p => new[] { p.Newer, p.Older }.Select(id => (Id: id, Same: (IReadOnlyList<int>)[p.Newer, p.Older])))
            .ToDictionary(p => p.Id, p => p.Same);

    /// <summary>
    /// The history of a sheet, for a month and for a year. A column of a version that the project uses no more stays with the one it became. A change of a month
    /// is there when the column it lies under is readable, and so is what that column is in the version of the month.
    /// </summary>
    /// <param name="closed">What the reader does not see.</param>
    /// <param name="own">The columns whose changes of the month on the newer version are found.</param>
    /// <param name="before">The same for the month on the former version.</param>
    /// <param name="rows">The tables whose rows are found in the newer month, and in the former one.</param>
    /// <param name="events">Whether the events of the former month are there.</param>
    [Theory]
    [InlineData("none", "now,former,gone", "now,former,gone", "now,former|now,former", true)]
    [InlineData("REMOVED", "now,former,gone", "now,former,gone", "now,former|now,former", true)]
    [InlineData("COLUMN", "now,gone", "", "now,former|now,former", true)]
    [InlineData("TABLE", "now,gone", "", "now|", true)]
    [InlineData("SHEET", "now,gone", "", "now|", false)]
    [InlineData("NEW COLUMN", "", "", "now,former|now,former", true)]
    [InlineData("NEW TABLE", "", "", "|", true)]
    public async Task The_history_of_a_sheet_keeps_to_the_version_of_each_month(string closed, string own, string before, string rows, bool events)
    {
        var items = await SheetHistoryAsync(Person(closed).Build(), _sheet.Id);

        Assert.Equal((own, before), (Found(Own), Found(Before)));
        Assert.Equal(rows, $"{FoundRows(Own)}|{FoundRows(Before)}");
        Assert.Equal(events ? [Before, Own] : [Own], items.Select(i => i.PeriodKey).Order());
    }

    /// <summary>The sheet may be asked for by the id it has in the former version: what is closed on the version of the month stays closed.</summary>
    [Theory]
    [InlineData("none", "now,former,gone", "now,former")]
    [InlineData("NEW COLUMN", "", "now,former")]
    [InlineData("NEW TABLE", "", "")]
    public async Task The_history_of_a_sheet_by_its_former_id_keeps_to_the_version_of_the_month(string closed, string own, string rows)
    {
        await SheetHistoryAsync(Person(closed).Build(), _formerSheet.Id);

        Assert.Equal((own, rows), (Found(Own), FoundRows(Own)));
    }

    /// <summary>A sheet closed on the version of the month is not there, by whichever of its ids it is asked for.</summary>
    [Fact]
    public async Task A_sheet_closed_on_the_version_of_the_month_has_no_history()
    {
        var reader = Person("NEW SHEET").Build();

        await Assert.ThrowsAsync<NotFoundException>(() => SheetHistoryAsync(reader, _sheet.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => SheetHistoryAsync(reader, _formerSheet.Id));
    }

    /// <summary>What has changed since the submission has the bounds of the history of the sheet.</summary>
    [Theory]
    [InlineData("none", "now,former,gone")]
    [InlineData("COLUMN", "now,gone")]
    [InlineData("NEW COLUMN", "")]
    [InlineData("NEW TABLE", "")]
    [InlineData("NEW SHEET", null)]
    public async Task The_changes_since_the_submission_keep_to_the_version_of_the_month(string closed, string? own)
    {
        var profile = Person(closed).Build();
        var (access, user) = Reader(profile);
        var changes = new SheetChangesSinceSubmission(
            access, user, Substitute.For<IWorkflowStore>(), Substitute.For<ISubmittedSheetChangeStore>(), columnPaths: _paths);
        async Task<string?> ColumnsAsync(int sheet)
            => await changes.ScopeOfApproverAsync(profile, DocumentId, sheet, new PeriodKey(Own), sheetCopyId: null, CancellationToken.None) is { } scope
                ? Named(id => scope.ColumnDefIds.Contains(id))
                : null;

        Assert.Equal(own, await ColumnsAsync(_sheet.Id));
        if (closed != "COLUMN")
        {
            Assert.Equal(own, await ColumnsAsync(_formerSheet.Id));
        }
    }

    /// <summary>The history of a cell, the journal of the document with its number of changes, the summary and the columns to choose from.</summary>
    [Theory]
    [InlineData("cell")]
    [InlineData("cell of the former month")]
    [InlineData("cell of the newer month")]
    [InlineData("cell by its former id")]
    [InlineData("journal")]
    [InlineData("journal of the former month")]
    [InlineData("journal of the newer month")]
    [InlineData("journal of a column")]
    [InlineData("summary")]
    [InlineData("columns")]
    [InlineData("file")]
    public async Task The_history_of_a_cell_and_the_journal_keep_to_the_version_of_each_month(string place)
    {
        await ExpectAsync(place, "none", "now,former,gone", "now,former,gone");
        await ExpectAsync(place, "REMOVED", "now,former,gone", "now,former,gone");
        foreach (var part in new[] { "COLUMN", "TABLE", "SHEET" })
        {
            await ExpectAsync(place, part, "now,gone", "");
            await ExpectAsync(place, "NEW " + part, "", "former,gone");
        }
    }

    /// <summary>
    /// A value of the shown month may be kept in another one, which stands on the former version: the column has to be readable on that version as well, whether
    /// one cell is asked for or the journal.
    /// </summary>
    [Theory]
    [InlineData("cell of the newer month")]
    [InlineData("journal of the newer month")]
    public async Task A_value_kept_in_another_month_keeps_to_the_version_of_that_month(string place)
    {
        await AskAsync("none");
        Assert.Equal("now,former,gone", Found(Before));
        foreach (var part in new[] { "COLUMN", "TABLE", "SHEET" })
        {
            await AskAsync(part);
            Assert.Equal("", Found(Before));
            await AskAsync("NEW " + part);
            Assert.Equal("", Found(Before));
        }

        async Task AskAsync(string closed)
        {
            _asked.Clear();
            await JournalAsync(place, Auditor(closed).Build(), keptInFormerMonth: true);
        }
    }

    /// <summary>A role that closes the column in one month only, over the two versions: that month has nothing of the column, the others all of it.</summary>
    [Theory]
    [InlineData("cell")]
    [InlineData("journal")]
    [InlineData("summary")]
    [InlineData("columns")]
    public async Task A_role_limited_to_a_month_closes_the_column_of_the_version_of_that_month(string place)
    {
        const int next = 202607;
        await JournalAsync(place, NarrowedReader.ClosedIn(Auditor("none").Build(), Own, $"{ResourceKind.Column}:{_column.Id}"));

        Assert.Equal(("now,former,gone", "", "now,former,gone"), (Found(Before), Found(Own), Found(next)));
    }

    /// <summary>
    /// A column of a former version may be the one asked for, and nothing proves it: the answer says that something may be missing. It says so only to who might see
    /// that column. The journal of the whole document lists the changes under that column itself, so nothing is missing there.
    /// </summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("REMOVED", false)]
    public async Task That_something_may_be_missing_is_told_to_who_might_see_it(string closed, bool told)
    {
        var inDoubt = _removed.Tables[0].Columns[0].Id;
        IReadOnlyDictionary<int, IReadOnlyList<int>> certain = new Dictionary<int, IReadOnlyList<int>> { [_column.Id] = [_column.Id, _formerColumn.Id] };
        IReadOnlyDictionary<int, IReadOnlyList<int>> open = new Dictionary<int, IReadOnlyList<int>> { [_column.Id] = [inDoubt] };
        _paths.LineageWithDoubtAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>()).Returns((certain, open));
        var (access, user) = Reader(Auditor(closed).Build());
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(_today);
        var handler = new GetCellChangesHandler(_audit, access, user, metadata: metadata, columns: _paths);
        var ofDocument = new CellChangeFilter(At.AddDays(-20), At, DocumentId);

        async Task<bool> MayMissAsync(CellChangeFilter filter) => (await handler.PageAsync(filter, new CursorRequest(), CancellationToken.None)).MayMissEntries;

        Assert.Equal(told, await MayMissAsync(ofDocument with { RowKey = "R1", ColumnDefId = _column.Id }));
        Assert.Equal(told, await MayMissAsync(ofDocument with { ColumnDefId = _column.Id }));

        _asked.Clear();
        Assert.False(await MayMissAsync(ofDocument));
        Assert.NotEmpty(_asked);
        Assert.All(_asked, f => Assert.Equal(told, f.VisibleColumnIds!.Contains(inDoubt)));
    }

    private static readonly string[] Names = ["now", "former", "gone"];

    /// <summary>The names of the ids of the column that are there.</summary>
    private string Named(Func<int, bool> isThere)
        => string.Join(',', Names.Zip(new[] { _column.Id, _formerColumn.Id, NoLongerUsed }).Where(c => isThere(c.Second)).Select(c => c.First));

    private string Found(int periodKey) => Named(id => _asked.Exists(f => Finds(f, periodKey, id)));

    private string FoundRows(int periodKey)
        => string.Join(',', Names.Zip(new[] { _table.Id, _formerTable.Id })
            .Where(t => _askedRows.Exists(f => f.PeriodKey == periodKey && f.VisibleTableIds.Contains(t.Second))).Select(t => t.First));

    private async Task ExpectAsync(string place, string closed, string own, string before)
    {
        _asked.Clear();
        await JournalAsync(place, Auditor(closed).Build());

        if (!place.EndsWith("former month", StringComparison.Ordinal))
        {
            Assert.Equal((place, closed, own), (place, closed, Found(Own)));
        }

        if (!place.EndsWith("newer month", StringComparison.Ordinal))
        {
            Assert.Equal((place, closed, before), (place, closed, Found(Before)));
        }
    }

    private AccessBuilder Auditor(string closed) => Person(closed).Permission(GetCellChangesHandler.Permission);

    /// <summary>Whether the journal finds a change by this filter, as its query does.</summary>
    private static bool Finds(CellChangeFilter filter, int periodKey, int columnDefId)
        => (filter.PeriodKey is null || filter.PeriodKey == periodKey || filter.OtherPeriodKeys?.Contains(periodKey) == true
            || filter.OwnerPeriodColumns?.Any(o => o.PeriodKey == periodKey && o.ColumnDefIds.Contains(columnDefId)) == true)
           && (filter.ColumnDefId is null || (filter.ColumnLineage ?? [filter.ColumnDefId.Value]).Contains(columnDefId))
           && filter.VisibleColumnIds!.Contains(columnDefId)
           && (filter.MonthColumns is null || filter.MonthColumns.Any(m => m.Holds(periodKey, columnDefId)));

    private AccessBuilder Person(string closed)
    {
        var person = new AccessBuilder { UserId = UserId }.Permission("Document.View").Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        return closed switch
        {
            "none" => person,
            "REMOVED" => person.Deny(ResourceKind.Sheet, _removed.Id),
            "COLUMN" => person.Deny(ResourceKind.Column, _formerColumn.Id),
            "TABLE" => person.Deny(ResourceKind.Table, _formerTable.Id),
            "SHEET" => person.Deny(ResourceKind.Sheet, _formerSheet.Id),
            "NEW COLUMN" => person.Deny(ResourceKind.Column, _column.Id),
            "NEW TABLE" => person.Deny(ResourceKind.Table, _table.Id),
            "NEW SHEET" => person.Deny(ResourceKind.Sheet, _sheet.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(closed), closed, null),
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

    private async Task JournalAsync(string place, AccessProfile profile, bool keptInFormerMonth = false)
    {
        var (access, user) = Reader(profile);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(_today);
        var handler = new GetCellChangesHandler(
            _audit, access, user, monthRouter: keptInFormerMonth ? KeepsTheColumnInTheFormerMonth() : null, metadata: metadata, columns: _paths);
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
            case "file":
                await new ExportCellChangesHandler(handler, Substitute.For<IAuditWriter>(), new TestClock(At), user)
                    .PrepareAsync(ofDocument, maxRows: 100, CancellationToken.None);
                break;
            default:
                var filter = place switch
                {
                    "cell" => ofCell,
                    "cell of the former month" => ofCell with { PeriodKey = Before },
                    "cell of the newer month" => ofCell with { PeriodKey = Own },
                    "cell by its former id" => ofCell with { ColumnDefId = _formerColumn.Id },
                    "journal of the former month" => ofDocument with { PeriodKey = Before },
                    "journal of the newer month" => ofDocument with { PeriodKey = Own },
                    "journal of a column" => ofDocument with { ColumnDefId = _column.Id },
                    _ => ofDocument,
                };
                await handler.HandleAsync(filter, new CursorRequest(), CancellationToken.None);
                break;
        }
    }

    /// <summary>A year table whose column is kept in the former month, whichever month is shown.</summary>
    private IMonthColumnRouter KeepsTheColumnInTheFormerMonth()
    {
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.AppliesToTable(_table).Returns(true);
        router.GetDocumentAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(DocumentId, AccessBuilder.ProjectId, 2));
        router.OwnerPeriodAsync(Arg.Any<MonthRoutingDocument>(), _table, _column, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new PeriodKey(Before));
        router.ForeignColumnsAsync(Arg.Any<MonthRoutingDocument>(), _table, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([new ForeignColumn(_column, new PeriodKey(Before))]);
        return router;
    }

    private async Task<IReadOnlyList<SheetActivityItem>> SheetHistoryAsync(AccessProfile profile, int sheetDefId)
    {
        var (access, user) = Reader(profile);
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetHistoryAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<int>(), Arg.Any<CancellationToken>(), Arg.Any<long?>()).Returns(
        [
            new ApprovalEventRecord("KEPT", DocumentStatus.Draft, DocumentStatus.Submitted, ApprovalAction.Submit, 5, "Editor", At, null, null),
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
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSummary(DocumentId, AccessBuilder.ProjectId, "DOC", At, 1, new Dictionary<string, string>()));

        var handler = new GetSheetActivityHandler(
            new GetDocumentHandler(documents, access, user), new SheetActivityQuery(_audit, workflow, rowChanges: rowChanges), access, user, router, columnPaths: _paths);
        var page = await handler.HandleAsync(
            DocumentId, sheetDefId, Own, byUserId: null, includeSystem: false, limit: 0, cursor: null, CancellationToken.None, year: true);
        return page.Items;
    }
}
