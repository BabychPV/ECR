using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using NamedMonths = Ecr.Application.Security.NamedMonths;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// F337: a year document moved to another version from July on. January stands on the first version, August on the second, and each has its own
/// ids of the same table and columns. The months of the event table go by the limits of their own version and by those of the version on screen.
/// </summary>
public sealed class EventMonthsOfTwoVersionsTests
{
    private const long Document = 910;
    private const int January = 209901;
    private const int August = 209908;

    private readonly VersionOfTable _first = new(5, 1, January, 11m, 12m);
    private readonly VersionOfTable _second = new(6, 500, August, 81m, 82m);

    [Theory]
    [InlineData(January)]
    [InlineData(August)]
    [Trait("Requirement", "F337")]
    public async Task Without_limits_the_file_has_both_months(int period)
        => Assert.Equal(["209901 VOL=11 NOTE=12", "209908 VOL=81 NOTE=82"], await FileAsync(period, new AccessBuilder()));

    /// <summary>The table is closed in one version only: the month of that version is not in a file made for the other.</summary>
    [Theory]
    [InlineData(January, false, "209901 VOL=11 NOTE=12")]
    [InlineData(August, true, "209908 VOL=81 NOTE=82")]
    [Trait("Requirement", "F337")]
    public async Task A_table_closed_in_the_other_version_is_left_out(int period, bool closedInFirst, string left)
        => Assert.Equal([left], await FileAsync(period, new AccessBuilder().Deny(ResourceKind.Table, Of(closedInFirst).Table.Id)));

    /// <summary>The same for one column: the month stays, the column does not.</summary>
    [Theory]
    [InlineData(January, false, "209901 VOL=11 NOTE=12", "209908 VOL=81")]
    [InlineData(August, true, "209901 VOL=11", "209908 VOL=81 NOTE=82")]
    [Trait("Requirement", "F337")]
    public async Task A_column_closed_in_the_other_version_is_left_out(int period, bool closedInFirst, string first, string second)
        => Assert.Equal([first, second], await FileAsync(period, new AccessBuilder().Deny(ResourceKind.Column, Of(closedInFirst).Note.Id)));

    /// <summary>Closed in the version of the file: the other month does not show it either.</summary>
    [Theory]
    [InlineData(January, true)]
    [InlineData(August, false)]
    [Trait("Requirement", "F337")]
    public async Task A_column_closed_in_the_version_of_the_file_is_in_no_month(int period, bool closedInFirst)
        => Assert.Equal(
            ["209901 VOL=11", "209908 VOL=81"],
            await FileAsync(period, new AccessBuilder().Deny(ResourceKind.Column, Of(closedInFirst).Note.Id)));

    /// <summary>The limits of a single month name the table of the version that month stands on.</summary>
    [Theory]
    [InlineData(January, August, false, "209901 VOL=11 NOTE=12")]
    [InlineData(August, January, true, "209908 VOL=81 NOTE=82")]
    [Trait("Requirement", "F337")]
    public async Task A_month_closed_by_the_table_of_its_own_version_is_left_out(int period, int closedMonth, bool closedInFirst, string left)
    {
        var months = new NamedMonths(
            false,
            Enumerable.Range(1, 12).Select(m => 209900 + m)
                .ToDictionary(m => m, m => (IReadOnlyList<int>)(m == closedMonth ? [Of(closedInFirst).Table.Id] : [])));

        Assert.Equal([left], await FileAsync(period, new AccessBuilder(), months));
    }

    /// <summary>The page is not given a month whose own table the reader cannot open.</summary>
    [Theory]
    [InlineData(January, false, January)]
    [InlineData(August, true, August)]
    [Trait("Requirement", "F337")]
    public async Task The_list_of_tables_names_only_the_months_that_open(int period, bool closedInFirst, int left)
    {
        var tables = await TablesAsync(period, new AccessBuilder { UserId = 9 }.Deny(ResourceKind.Table, Of(closedInFirst).Table.Id));

        Assert.Equal([left], Assert.Single(tables).MonthInstances!.Select(m => m.PeriodKey));
    }

    [Theory]
    [InlineData(January)]
    [InlineData(August)]
    [Trait("Requirement", "F337")]
    public async Task Without_limits_the_list_of_tables_names_both_months(int period)
        => Assert.Equal([January, August], Assert.Single(await TablesAsync(period, new AccessBuilder { UserId = 9 })).MonthInstances!.Select(m => m.PeriodKey));

    private VersionOfTable Of(bool first) => first ? _first : _second;

    private VersionOfTable On(int period) => Of(period == January);

    /// <summary>The structure the limits of a reader are counted on: the versions of the project together, as the access service reads it.</summary>
    private DocumentReadScope ScopeOf(AccessProfile profile)
        => DocumentReadScope.For(
            profile, AccessBuilder.ProjectId,
            _second.Snapshot with
            {
                Sheets = [.. _second.Snapshot.Sheets, .. _first.Snapshot.Sheets],
                ColumnsById = _second.Snapshot.ColumnsById.Concat(_first.Snapshot.ColumnsById).ToDictionary(c => c.Key, c => c.Value),
            });

    private MonthlyEventTables MonthsOn(VersionOfTable shown)
        => new(
            new HashSet<int> { shown.Table.Id },
            [.. new[] { _first, _second }.Select(v => new EventTableMonth(shown.Table.Id, v.Period, v.Instance, v.Table.Id, v.Id))]);

    private IMonthlyEventTables Events(VersionOfTable shown)
    {
        var events = Substitute.For<IMonthlyEventTables>();
        events.ReadAsync(Document, shown.Snapshot, 2099, Arg.Any<CancellationToken>()).Returns(MonthsOn(shown));
        return events;
    }

    private IMetadataCache Metadata()
    {
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(_first.Id, Arg.Any<CancellationToken>()).Returns(_first.Snapshot);
        metadata.GetAsync(_second.Id, Arg.Any<CancellationToken>()).Returns(_second.Snapshot);
        return metadata;
    }

    private IRowStore Rows()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => InstancesOf(On(call.Arg<PeriodKey>().Value)));
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyList<long>>().ToDictionary(
                id => id, id => (IReadOnlyDictionary<string, long>)new Dictionary<string, long> { [$"E{id}"] = 100 + id }));
        return rows;
    }

    private static IReadOnlyList<TableInstanceRef> InstancesOf(VersionOfTable version)
        => [new TableInstanceRef(version.Instance, Document, version.Table.Id, version.Id, version.Period)];

    /// <summary>The months of the event table in a file, each with its values.</summary>
    private async Task<List<string>> FileAsync(int period, AccessBuilder limits, NamedMonths? months = null)
    {
        var readable = ScopeOf(limits.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build());
        var cells = Substitute.For<ICellStore>();
        cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyList<long>>().ToDictionary(id => id, _ => On(call.Arg<PeriodKey>().Value).Cells()));

        var file = await new DocumentDataExporter(
                cells, Rows(), Metadata(), Substitute.For<IRegistryStore>(), eventTables: Events(On(period)))
            .ExportAsync(
                Document, period, DocumentExportFormat.Json, includeFormulas: false, readable.HiddenTableIds(), readable.HiddenColumnIds(),
                CancellationToken.None, namedMonths: months ?? NamedMonths.For(readable, new PeriodKey(period)));

        using var json = JsonDocument.Parse(file);
        return
        [
            .. json.RootElement.GetProperty("tables").EnumerateArray().Select(t =>
            {
                var text = t.GetProperty("rows").GetRawText();
                var line = new StringBuilder(t.GetProperty("periodKey").GetInt32().ToString(CultureInfo.InvariantCulture));
                foreach (var (name, value) in new[] { _first, _second }.SelectMany(v => v.Named()))
                {
                    if (text.Contains(value, StringComparison.Ordinal))
                    {
                        line.Append(CultureInfo.InvariantCulture, $" {name}={value}");
                    }
                }

                return line.ToString();
            }),
        ];
    }

    private async Task<IReadOnlyList<DocumentTableDto>> TablesAsync(int period, AccessBuilder limits)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(
            limits.Permission(GetDocumentTablesHandler.Permission).Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(call => ScopeOf(call.Arg<AccessProfile>()));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var copies = Substitute.For<IDocumentSheetCopyStore>();
        copies.ListGroupsAsync(Document, Arg.Any<CancellationToken>()).Returns([]);
        copies.ChatMessageCountsAsync(Document, Arg.Any<CancellationToken>()).Returns(new Dictionary<long, int>());

        return await new GetDocumentTablesHandler(
                Rows(), Substitute.For<IPermitBindingStore>(), Metadata(), access, user, copies, eventTables: Events(On(period)))
            .HandleAsync(Document, period, CancellationToken.None);
    }

    /// <summary>One version of the event table and its month with one event.</summary>
    private sealed class VersionOfTable
    {
        private readonly decimal _volume;
        private readonly decimal _noteValue;
        private readonly ColumnDef _vol;

        public VersionOfTable(int id, int nextId, int period, decimal volume, decimal note)
        {
            (Id, Period, _volume, _noteValue) = (id, period, volume, note);
            var template = new TemplateBuilder { TemplateVersionId = id, NextId = nextId };
            Table = template.Table(template.Sheet("PLANT"), "EVENTS", TableRowMode.Dynamic, TableLayoutKind.Static);
            _vol = template.Column(Table, "VOL");
            Note = template.Column(Table, "NOTE");
            Snapshot = template.Build() with { YearLayout = true };
        }

        public int Id { get; }

        public int Period { get; }

        public long Instance => Id;

        public TableDef Table { get; }

        public ColumnDef Note { get; }

        public TemplateVersionSnapshot Snapshot { get; }

        public IReadOnlyList<CellRecord> Cells()
            =>
            [
                new CellRecord(new CellAddress(new PeriodKey(Period), 100 + Instance, _vol.Id), Table.Id, new CellValueData { ValueNumeric = _volume }),
                new CellRecord(new CellAddress(new PeriodKey(Period), 100 + Instance, Note.Id), Table.Id, new CellValueData { ValueNumeric = _noteValue }),
            ];

        public IEnumerable<(string Name, string Value)> Named()
            => [("VOL", _volume.ToString(CultureInfo.InvariantCulture)), ("NOTE", _noteValue.ToString(CultureInfo.InvariantCulture))];
    }
}
