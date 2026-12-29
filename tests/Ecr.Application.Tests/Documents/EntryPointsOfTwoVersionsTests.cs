using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Discussions;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Errors;
using Ecr.Application.Integration.RawData;
using Ecr.Application.Permits.History;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// A project stands on two versions of the template, its first months on the older one, with the same codes in both. Every place that tells something of a month
/// keeps to the version of that month.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "ФВ-6.6")]
public sealed class EntryPointsOfTwoVersionsTests
{
    private const long DocumentId = 41;
    private const int UserId = 9;
    private const int Before = 202604;
    private const int Own = 202606;
    private const int EntityId = 5;
    private const int MapId = 6;
    private static readonly DateTime Now = new(2026, 6, 20, 8, 0, 0, DateTimeKind.Utc);

    private readonly Version _older = new(1, 100, "O");
    private readonly Version _newer = new(2, 1, "N");
    private readonly TemplateVersionSnapshot _all;

    public EntryPointsOfTwoVersionsTests()
        => _all = _newer.Snapshot with
        {
            Sheets = [.. _newer.Snapshot.Sheets, .. _older.Snapshot.Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Own, 2)],
        };

    /// <summary>
    /// What is kept by a code or by the ids of its month follows that month alone. What is kept by the ids of the newer version for every month (a map of
    /// events, a change of a permit) has to be readable by them as well.
    /// </summary>
    [Theory]
    [InlineData("mentions", "none", true, true)]
    [InlineData("mentions", "older", false, true)]
    [InlineData("mentions", "newer", true, false)]
    [InlineData("source of a cell", "none", true, true)]
    [InlineData("source of a cell", "older", false, true)]
    [InlineData("source of a cell", "newer", true, false)]
    [InlineData("events", "none", true, true)]
    [InlineData("events", "older", false, true)]
    [InlineData("events", "newer", false, false)]
    [InlineData("removed events", "none", true, true)]
    [InlineData("removed events", "older", false, true)]
    [InlineData("removed events", "newer", false, false)]
    [InlineData("permits", "none", true, true)]
    [InlineData("permits", "older", false, true)]
    [InlineData("permits", "newer", false, false)]
    public async Task A_month_is_told_by_the_version_it_stands_on(string place, string closed, bool before, bool own)
    {
        foreach (var kind in new[] { ResourceKind.Sheet, ResourceKind.Table })
        {
            var reader = Reader(closed, kind);

            Assert.Equal((kind, before, own), (kind, await IsShownAsync(place, reader, Before), await IsShownAsync(place, reader, Own)));
        }
    }

    /// <summary>A permit lies under a column, and the source of a number is asked for one: a closed column closes them, also where its table is open.</summary>
    [Theory]
    [InlineData("permits", "older", false, true)]
    [InlineData("permits", "newer", false, false)]
    [InlineData("source of a cell", "older", false, true)]
    [InlineData("source of a cell", "newer", true, false)]
    public async Task What_lies_under_a_column_follows_the_column(string place, string closed, bool before, bool own)
    {
        var reader = Reader(closed, ResourceKind.Column);

        Assert.Equal((before, own), (await IsShownAsync(place, reader, Before), await IsShownAsync(place, reader, Own)));
    }

    /// <summary>The names of columns that a move could not carry over belong to no month: they are told when the column is readable in both versions.
    /// Of one that is not, nothing is told, also not that there was one.</summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("older", false)]
    [InlineData("newer", false)]
    public async Task The_columns_of_a_move_are_told_when_both_versions_show_them(string closed, bool told)
        => Assert.Equal((told ? 1 : 0, false), await ColumnsOfMoveAsync(closed, "SHEET.T.V"));

    /// <summary>A column that no version has any more: it is told to who is shown everything, and to others only that there was one that cannot be told.</summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("newer", false)]
    public async Task A_column_of_a_move_that_is_gone_is_omitted_where_something_is_closed(string closed, bool told)
        => Assert.Equal((told ? 1 : 0, !told), await ColumnsOfMoveAsync(closed, "SHEET.T.GONE"));

    private async Task<(int Told, bool Omitted)> ColumnsOfMoveAsync(string closed, string column)
    {
        var (access, user) = Access(Reader(closed, ResourceKind.Column));
        var record = JsonSerializer.Serialize(new VersionMoveRecord(3, true, "1", "2", Own, [column], 1), JsonSerializerOptions.Web);
        var audit = Substitute.For<IAuditReader>();
        audit.ReadStructureChangesAsync(Arg.Any<IReadOnlyList<string>>(), AccessBuilder.ProjectId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new StructureChangeView(
                Now, VersionMoveRecord.EntityType, AccessBuilder.ProjectId, VersionMoveRecord.Operation, null, record, null, UserId, "Person")]);
        var documents = Substitute.For<IRepository<Document, long>>();
        documents.FindAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Document(AccessBuilder.ProjectId, "DOC", createdByUserId: 1, Now, templateId: null));

        var answer = await new GetDocumentVersionMovesHandler(
                audit, documents, access, user, Substitute.For<IMonthColumnRouter>(), Substitute.For<IDocumentStore>())
            .HandleAsync(DocumentId, Own, year: false, CancellationToken.None);

        var move = Assert.Single(answer.Moves);
        return (move.TypedColumns.Count, move.TypedColumnsOmitted);
    }

    /// <summary>
    /// Numbers submitted in the older version, in a month that stands on the newer one by now: they are listed when the sheet is readable as it was and as it
    /// is.
    /// </summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("older", false)]
    [InlineData("newer", false)]
    public async Task Submitted_numbers_are_listed_when_the_sheet_is_readable_then_and_now(string closed, bool listed)
    {
        var (access, user) = Access(Reader(closed, ResourceKind.Sheet));
        var versions = Substitute.For<IDocumentVersionStore>();
        versions.ListAsync(DocumentId, new PeriodKey(Own), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new DocumentVersionRecord(1, _older.Sheet.Id, Own, Now, UserId, "Person", TemplateVersionId: 1)]);
        var documents = Documents();

        var list = await new ListDocumentVersionsHandler(
                new GetDocumentHandler(documents, access, user), versions, access, user, Metadata(), documents)
            .HandleAsync(DocumentId, Own, CancellationToken.None);

        int[] expected = listed ? [_newer.Sheet.Id] : [];
        Assert.Equal(expected, list.Select(v => v.SheetDefId));
    }

    /// <summary>
    /// The same numbers against those of today. A column that was closed then is left out, also when it had no number; a row of a table closed then is not told.
    /// </summary>
    /// <param name="closed">What the reader does not see.</param>
    /// <param name="expected">The columns that have changed, and the rows that were removed.</param>
    [Theory]
    [InlineData("none", "V, W, X|2")]
    [InlineData("older V", "W, X|2")]
    [InlineData("older W", "V, X|2")]
    [InlineData("older T", "X|")]
    [InlineData("newer V", "W, X|2")]
    [InlineData("newer T", "X|")]
    [InlineData("older SHEET", null)]
    [InlineData("newer SHEET", null)]
    public async Task Submitted_numbers_are_compared_by_what_is_readable_then_and_now(string closed, string? expected)
    {
        SubmissionPayloadCell[] then =
        [
            new(1, _older.V.Id, "1", null), new(2, _older.V.Id, "1", null), new(3, _older.X.Id, "1", null),
        ];
        var handler = Comparing(closed, then, [new(1, _newer.V.Id, "2", null), new(1, _newer.W.Id, "2", null), new(3, _newer.X.Id, "2", null)]);

        async Task<string> CompareAsync()
        {
            var compared = await handler.HandleAsync(DocumentId, 77, CompareDocumentVersionsHandler.Current, CancellationToken.None);
            return $"{string.Join(", ", compared.Changes.Select(c => c.ColumnCode))}|{string.Join(", ", compared.RemovedRows.Select(r => r.RowId))}";
        }

        if (expected is null)
        {
            await Assert.ThrowsAsync<NotFoundException>(CompareAsync);
        }
        else
        {
            Assert.Equal(expected, await CompareAsync());
        }
    }

    /// <summary>
    /// Rows added since, and a number in a column that is new since: of a table closed then nothing is told, whichever column the number is in. Where only a column
    /// was closed the rows are told.
    /// </summary>
    [Theory]
    [InlineData("none", "N, X|4, 5, 6")]
    [InlineData("older V", "N, X|4, 5, 6")]
    [InlineData("older T", "X|6")]
    [InlineData("newer T", "X|6")]
    [InlineData("newer N", "X|4, 5, 6")]
    public async Task A_row_added_since_in_a_table_closed_then_is_not_told(string closed, string expected)
    {
        SubmissionPayloadCell[] then = [new(1, _older.V.Id, "1", null), new(3, _older.X.Id, "1", null)];
        SubmissionPayloadCell[] now =
        [
            new(1, _newer.V.Id, "1", null), new(1, _newer.Only.Id, "2", null), new(3, _newer.X.Id, "2", null),
            new(4, _newer.V.Id, "2", null), new(4, _newer.Only.Id, "2", null), new(5, _newer.Only.Id, "2", null), new(6, _newer.X.Id, "2", null),
        ];

        var compared = await Comparing(closed, then, now).HandleAsync(DocumentId, 77, CompareDocumentVersionsHandler.Current, CancellationToken.None);

        Assert.Equal(expected, $"{string.Join(", ", compared.Changes.Select(c => c.ColumnCode).Order())}|{string.Join(", ", compared.AddedRows.Select(r => r.RowId))}");

        // Said by the tables alone, not by the rows: only where a table that was closed then is open now.
        Assert.Equal(closed == "older T", compared.MayMissRows);
    }

    /// <summary>The row had its only number in a column that the newer version does not have. It is told as removed only where its table was open.</summary>
    [Theory]
    [InlineData("none", "2")]
    [InlineData("older T", "")]
    public async Task A_removed_row_with_a_number_in_a_dropped_column_follows_its_table(string closed, string expected)
    {
        var compared = await Comparing(closed, [new(1, _older.X.Id, "1", null), new(2, _older.Only.Id, "1", null)], [new(1, _newer.X.Id, "1", null)])
            .HandleAsync(DocumentId, 77, CompareDocumentVersionsHandler.Current, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", compared.RemovedRows.Select(r => r.RowId)));
    }

    /// <summary>
    /// The move renamed the table, and none of its columns leads from one to the other for certain. Its rows of now are still those of the table closed then.
    /// </summary>
    [Theory]
    [InlineData("none", "4, 6")]
    [InlineData("older T", "6")]
    public async Task A_renamed_table_closed_then_is_not_told_by_its_new_code(string closed, string expected)
    {
        var renamed = new Version(2, 1, "N", "R");
        IReadOnlyList<int> same = [renamed.T.Id, _older.T.Id];
        var structure = _all with
        {
            Sheets = [.. renamed.Snapshot.Sheets, .. _older.Snapshot.Sheets],
            RenamedTables = new Dictionary<int, IReadOnlyList<int>> { [renamed.T.Id] = same, [_older.T.Id] = same },
        };

        var compared = await Comparing(
                closed, [new(3, _older.X.Id, "1", null)],
                [new(3, renamed.X.Id, "1", null), new(4, renamed.V.Id, "2", null), new(6, renamed.X.Id, "2", null)],
                structure: structure, newer: renamed.Snapshot)
            .HandleAsync(DocumentId, 77, CompareDocumentVersionsHandler.Current, CancellationToken.None);

        Assert.Equal((expected, closed == "older T"), (string.Join(", ", compared.AddedRows.Select(r => r.RowId)), compared.MayMissRows));
    }

    /// <summary>The sheet was removed from its version after the submission: the numbers of then have no column any more, and those of now are still told.</summary>
    [Fact]
    public async Task A_version_whose_sheet_was_removed_since_is_still_compared()
    {
        var compared = await Comparing(
                "none", [new(1, _older.V.Id, "1", null), new(2, _older.V.Id, "1", null)], [new(1, _newer.V.Id, "2", null)],
                structure: _all with { Sheets = _newer.Snapshot.Sheets }, older: _older.Snapshot with { Sheets = [] })
            .HandleAsync(DocumentId, 77, CompareDocumentVersionsHandler.Current, CancellationToken.None);

        var change = Assert.Single(compared.Changes);
        Assert.Equal(("V", null, "2"), (change.ColumnCode, change.OldValue, change.NewValue));
        Assert.Empty(compared.AddedRows.Concat(compared.RemovedRows));
        Assert.False(compared.MayMissRows);
    }

    /// <summary>Two submitted versions of a month, one from before the move and one from after it, in either order: what either closes is left out.</summary>
    [Theory]
    [InlineData("none", "V, X")]
    [InlineData("older V", "X")]
    [InlineData("older T", "X")]
    [InlineData("newer V", "X")]
    [InlineData("newer T", "X")]
    [InlineData("older W", "V, X")]
    [InlineData("older SHEET", null)]
    public async Task Two_submitted_versions_are_compared_by_what_both_show(string closed, string? expected)
    {
        var handler = Comparing(
            closed,
            [new(1, _older.V.Id, "1", null), new(3, _older.X.Id, "1", null)],
            [new(1, _newer.V.Id, "2", null), new(3, _newer.X.Id, "2", null)]);
        foreach (var (from, to) in new[] { (77, "78"), (78, "77") })
        {
            if (expected is null)
            {
                await Assert.ThrowsAsync<NotFoundException>(() => handler.HandleAsync(DocumentId, from, to, CancellationToken.None));
                continue;
            }

            var compared = await handler.HandleAsync(DocumentId, from, to, CancellationToken.None);
            Assert.Equal(expected, string.Join(", ", compared.Changes.Select(c => c.ColumnCode).Order()));
            Assert.Empty(compared.AddedRows.Concat(compared.RemovedRows));
        }
    }

    /// <summary>A move renamed the column: closed by its former id it is left out under the new one, with a number then or without.</summary>
    [Theory]
    [InlineData("none", true, "N, V")]
    [InlineData("older O", true, "V")]
    [InlineData("older O", false, "V")]
    [InlineData("newer N", true, "V")]
    public async Task A_renamed_column_closed_then_is_left_out(string closed, bool number, string expected)
    {
        var paths = Substitute.For<IColumnPathMapper>();
        paths.LineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(0).ToDictionary(
                id => id,
                IReadOnlyList<int> (id) => id == _newer.Only.Id ? [id, _older.Only.Id]
                    : id == _newer.V.Id ? [id, _older.V.Id] : id == _newer.W.Id ? [id, _older.W.Id] : id == _newer.X.Id ? [id, _older.X.Id] : [id]));
        List<SubmissionPayloadCell> then = [new(1, _older.V.Id, "1", null)];
        if (number)
        {
            then.Add(new(1, _older.Only.Id, "1", null));
        }

        var compared = await Comparing(closed, then, [new(1, _newer.V.Id, "2", null), new(1, _newer.Only.Id, "2", null)], paths)
            .HandleAsync(DocumentId, 77, CompareDocumentVersionsHandler.Current, CancellationToken.None);

        Assert.Equal(expected, string.Join(", ", compared.Changes.Select(c => c.ColumnCode).Order()));
    }

    /// <summary>Version 77 was submitted on the older version of the template; the newer numbers are both those of today and version 78.</summary>
    private CompareDocumentVersionsHandler Comparing(
        string closed, IReadOnlyList<SubmissionPayloadCell> then, IReadOnlyList<SubmissionPayloadCell> now, IColumnPathMapper? paths = null,
        TemplateVersionSnapshot? structure = null, TemplateVersionSnapshot? newer = null, TemplateVersionSnapshot? older = null)
    {
        var (access, user) = Access(Reader(closed), structure ?? (paths is null ? _all : Renamed()));
        var documents = Documents();
        var versions = Substitute.For<IDocumentVersionStore>();
        versions.FindAsync(DocumentId, 77, Arg.Any<CancellationToken>())
            .Returns(new DocumentVersionPayload(77, Own, JsonSerializer.Serialize(then), _older.Sheet.Id, TemplateVersionId: 1));
        versions.FindAsync(DocumentId, 78, Arg.Any<CancellationToken>())
            .Returns(new DocumentVersionPayload(78, Own, JsonSerializer.Serialize(now), _newer.Sheet.Id, TemplateVersionId: 2));
        versions.ReadCurrentAsync(DocumentId, new PeriodKey(Own), Arg.Any<CancellationToken>()).Returns([.. now]);
        versions.DescribeRowsAsync(default, default, default!, default).ReturnsForAnyArgs(new Dictionary<long, RowLabel>());
        versions.ColumnCodesAsync(default!, default).ReturnsForAnyArgs(new Dictionary<int, string>
        {
            [_newer.V.Id] = "V", [_newer.W.Id] = "W", [_newer.X.Id] = "X", [_newer.Only.Id] = "N",
        });
        return new CompareDocumentVersionsHandler(
            new GetDocumentHandler(documents, access, user), versions, documents, Metadata(newer, older), Substitute.For<IDocumentHeaderStore>(), access, user,
            columnPaths: paths);
    }

    private Task<bool> IsShownAsync(string place, AccessBuilder reader, int month) => place switch
    {
        "mentions" => IsMentionShownAsync(reader, month),
        "source of a cell" => IsCellSourceAskedAsync(reader, month),
        "events" => IsRowOfEventShownAsync(reader, month, removed: false),
        "removed events" => IsRowOfEventShownAsync(reader, month, removed: true),
        "permits" => ArePermitsReadAsync(reader, month),
        _ => throw new ArgumentOutOfRangeException(nameof(place), place, null),
    };

    private async Task<bool> IsMentionShownAsync(AccessBuilder reader, int month)
    {
        var (access, user) = Access(reader);
        var store = Substitute.For<ITableDiscussionStore>();
        store.MyMentionsAsync(UserId, Arg.Any<long?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new TableDiscussionMentionRow(1, DocumentId, "T", month, 7, "Person", "Text", Now)]);

        var mentions = await new TableDiscussionQueries(
                access, user, store, Substitute.For<IDocumentSheetCopyStore>(), Substitute.For<IEditAssignmentManagementStore>(), Substitute.For<IClock>())
            .MyMentionsAsync(limit: null, CancellationToken.None);

        return mentions.Items.Count > 0;
    }

    /// <summary>The rows of the table are asked for only when the cell may be shown; the row is not there, so the answer is the same in both cases.</summary>
    private async Task<bool> IsCellSourceAskedAsync(AccessBuilder reader, int month)
    {
        const long instance = 70;
        var (access, user) = Access(reader);
        var version = month == Before ? _older : _newer;
        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(instance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(instance, DocumentId, version.T.Id, version.Snapshot.TemplateVersionId, month));
        rows.GetRowIdsAsync(instance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, long>());
        var handler = new CellSourceHandler(
            rows, Metadata(), Substitute.For<ICellSourceStore>(), Substitute.For<IRawDataReader>(), Substitute.For<IUnitCatalog>(), access, user);

        await Assert.ThrowsAsync<NotFoundException>(
            () => handler.SummaryAsync(DocumentId, instance, "R1", version.V.Id, fromUtc: null, toUtc: null, CancellationToken.None));

        return rows.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IRowStore.GetRowIdsAsync));
    }

    /// <summary>The map of the events names the table of the newer version for the rows of every month.</summary>
    private async Task<bool> IsRowOfEventShownAsync(AccessBuilder reader, int month, bool removed)
    {
        var (access, user) = Access(reader);
        var map = new PiEventMap(MapId, EntityId, "ENTITY", null, DocumentId, "DOC", _newer.T.Id, "T", "UTC", IsActive: true, []);
        var store = Substitute.For<ISourceEventViewStore>();
        store.MapsAsync(EntityId, Arg.Any<CancellationToken>()).Returns([map]);
        store.ContextAsync(map, Arg.Any<CancellationToken>())
            .Returns(new PiEventMapContext([], new Dictionary<int, byte?>(), null, [], new HashSet<int>(), new HashSet<int>()));
        store.LinksAsync(MapId, Arg.Any<PiEventFilter>(), Arg.Any<PiEventCursor?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new PiEventLink(
                1, MapId, "E1", null, Now.AddDays(-1), Now, null, null, SourceEventLinkStatus.Synced, month, 70, "R1", null, null, Now, Now, Now)]);
        store.ValuesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns([]);
        store.RemovalsAsync(EntityId, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new PiEventRemoval(Now, "E1", null, null, month, MapId, DocumentId, 70, "R1", null)]);
        var entities = Substitute.For<IRawDataReader>();
        entities.FindEntityAsync(EntityId, Arg.Any<CancellationToken>()).Returns(new RawSourceEntity(EntityId, "ENTITY", null, null, IsActive: true));
        var handler = new PiEventDataHandler(store, entities, access, user, new TestClock(Now), Substitute.For<IAuditWriter>());

        if (removed)
        {
            var gone = Assert.Single((await handler.RemovalsAsync(EntityId, null, null, CancellationToken.None)).Items);
            Assert.Equal(gone.Row is null, gone.RowHidden);
            return gone.Row is not null;
        }

        var page = await handler.EventsAsync(EntityId, MapId, null, null, null, null, null, null, 0, CancellationToken.None);
        var shown = Assert.Single(page.Items);
        Assert.Equal(shown.Row is null, shown.RowHidden);
        return shown.Row is not null;
    }

    /// <summary>A change of a permit lies under the column of the newer version for every month. The tables are asked for only when it may be shown.</summary>
    private async Task<bool> ArePermitsReadAsync(AccessBuilder reader, int month)
    {
        var (access, user) = Access(reader);
        var store = Substitute.For<IPermitHistoryStore>();
        store.ListAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(
        [
            new PermitSegmentRecord(
                PermitSegment.ForRow(DocumentId, _newer.T.Id, null, "R1", _newer.V.Id, new DateOnly(2026, 4, 10), 3, UserId, Now), "Person"),
        ]);
        store.PartsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns([]);
        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetValuesForVersionAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<int, DocumentHeaderValueData>());
        var registries = Substitute.For<IRegistryStore>();
        registries.FindEntriesByIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns([]);
        var paths = Substitute.For<IColumnPathMapper>();
        IReadOnlyList<int> same = [_newer.V.Id, _older.V.Id];
        paths.LineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<int>> { [_newer.V.Id] = same, [_older.V.Id] = same });

        await new GetPermitHistoryHandler(
                store, rows, Substitute.For<ICellStore>(), Documents(), headers, Metadata(), registries, access, user, columnMapper: paths)
            .HandleAsync(DocumentId, month, CancellationToken.None);

        return rows.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IRowStore.GetTableInstancesAsync));
    }

    private AccessBuilder Reader(string closed, ResourceKind kind)
        => closed == "none"
            ? Reader(closed)
            : Reader($"{closed} {kind switch { ResourceKind.Sheet => "SHEET", ResourceKind.Table => "T", _ => "V" }}");

    /// <param name="closed">"none", or the version and the code of what is closed in it.</param>
    private AccessBuilder Reader(string closed)
    {
        var reader = new AccessBuilder { UserId = UserId }
            .Permission("Document.View").Permission(RawDataHandler.ViewPermission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (closed == "none")
        {
            return reader;
        }

        var words = closed.Split(' ');
        var version = words[0] == "older" ? _older : _newer;
        return words[1] switch
        {
            "SHEET" => reader.Deny(ResourceKind.Sheet, version.Sheet.Id),
            "T" => reader.Deny(ResourceKind.Table, version.T.Id),
            "V" => reader.Deny(ResourceKind.Column, version.V.Id),
            "W" => reader.Deny(ResourceKind.Column, version.W.Id),
            "O" or "N" => reader.Deny(ResourceKind.Column, version.Only.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(closed), closed, null),
        };
    }

    private (IAccessDecisionService Access, ICurrentUser User) Access(AccessBuilder reader, TemplateVersionSnapshot? structure = null)
    {
        var profile = reader.Build();
        var scope = DocumentReadScope.For(profile, AccessBuilder.ProjectId, structure ?? _all);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns((int?)AccessBuilder.ProjectId);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, EditDecision> { [DocumentId] = EditDecision.Allow() });
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(scope);
        access.ReadScopesAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, DocumentReadScope> { [DocumentId] = scope });
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return (access, user);
    }

    /// <summary>The same project whose move renamed the one column of its own that each version has.</summary>
    private TemplateVersionSnapshot Renamed()
    {
        IReadOnlyList<int> same = [_newer.Only.Id, _older.Only.Id];
        return _all with { RenamedColumns = new Dictionary<int, IReadOnlyList<int>> { [_newer.Only.Id] = same, [_older.Only.Id] = same } };
    }

    private IMetadataCache Metadata(TemplateVersionSnapshot? newer = null, TemplateVersionSnapshot? older = null)
    {
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(1, Arg.Any<CancellationToken>()).Returns(older ?? _older.Snapshot);
        metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(newer ?? _newer.Snapshot);
        return metadata;
    }

    private static IDocumentStore Documents()
    {
        var documents = Substitute.For<IDocumentStore>();
        documents.FindAsync(DocumentId, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns(new DocumentSummary(DocumentId, AccessBuilder.ProjectId, "DOC", Now, 1, new Dictionary<string, string>()));
        documents.GetTemplateVersionIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(2);
        documents.GetTemplateVersionIdForPeriodAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<int>(1) < Own ? 1 : 2);
        return documents;
    }

    /// <summary>A version of the template: one sheet with two tables. The first has a column of a code of its own.</summary>
    private sealed class Version
    {
        public Version(int id, int firstId, string only, string table = "T")
        {
            var template = new TemplateBuilder { TemplateVersionId = id, NextId = firstId };
            Sheet = template.Sheet("SHEET");
            T = template.Table(Sheet, table);
            V = template.Column(T, "V");
            W = template.Column(T, "W");
            X = template.Column(template.Table(Sheet, "U"), "X");
            Only = template.Column(T, only);
            Snapshot = template.Build();
        }

        public SheetDef Sheet { get; }

        public TableDef T { get; }

        public ColumnDef V { get; }

        public ColumnDef W { get; }

        public ColumnDef X { get; }

        /// <summary>A column of the first table that the other version does not have by this code.</summary>
        public ColumnDef Only { get; }

        public TemplateVersionSnapshot Snapshot { get; }
    }
}
