using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// fx-table-filter-nested-groups: the slice carries <c>parentRowKey</c> - the row key of the template parent
/// (<c>RowDef.ParentRowDefId</c>) - so the client filter engine nests groups (Group -> Group -> Group -> Item). Taken from the
/// metadata snapshot already loaded for the slice: no extra query. Synthetic template, generated keys.
/// </summary>
/// <remarks>
/// Mutation: drop <c>ParentRowKey:</c> in <c>GetTableSliceHandler</c> - the first test is red; drop <c>row.ParentRowKey</c>
/// in <c>CompactTableSliceDto.From</c> - the second is red.
/// </remarks>
public sealed class TableSliceParentRowKeyTests
{
    private const long Document = 701;
    private const long TableInstance = 501;
    private const int TableDef = 4;
    private const int Period = 202601;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly TemplateVersionSnapshot _snapshot;

    public TableSliceParentRowKeyTests()
    {
        var sheet = new SheetDef(2, EcrCode.Create("S1"), Text("S1"), 1);
        var table = new TableDef(1, EcrCode.Create("T1"), Text("T1"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Mixed);
        SetId(table, TableDef);

        // G1 -> G2 -> G3 -> I3 (depth 3); I1 directly under G1; X under a deleted group; R0 at the root.
        var g1 = Row("G1", 1, RowKind.Group, 101, null);
        var g2 = Row("G2", 2, RowKind.Group, 102, 101);
        var g3 = Row("G3", 3, RowKind.Group, 103, 102);
        var i3 = Row("I3", 4, RowKind.Item, 104, 103);
        var i1 = Row("I1", 5, RowKind.Item, 105, 101);
        var gone = Row("GX", 6, RowKind.Group, 106, null);
        gone.SoftDelete(1, DateTime.UtcNow);
        var x = Row("X", 7, RowKind.Item, 107, 106);
        var r0 = Row("R0", 8, RowKind.Item, 108, null);
        foreach (var row in new[] { g1, g2, g3, i3, i1, gone, x, r0 })
        {
            table.AddRow(row);
        }

        sheet.AddTable(table);
        _snapshot = new TemplateVersionSnapshot(2, 0, [sheet], new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>());

        _rows.ResolveTableInstanceAsync(TableInstance, Arg.Any<CancellationToken>())
             .Returns(new TableInstanceRef(TableInstance, Document, TableDef, 2, Period));
        // DYN: a user-added row, no RowDef.
        _rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, long> { ["G1"] = 1, ["G2"] = 2, ["G3"] = 3, ["I3"] = 4, ["I1"] = 5, ["X"] = 7, ["R0"] = 8, ["DYN"] = 9 });
        _rows.GetRowVersionsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, string>());
        _rows.GetOrphanFlagsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<long, bool>());
        _cells.ReadSliceAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
              .Returns(new List<CellRecord>());
        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(_snapshot);
        _access.CanEditSliceAsync(Arg.Any<AccessProfile>(), TableInstance, Arg.Any<CancellationToken>())
               .Returns(new Dictionary<CellAddress, EditDecision>());
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(_ => ReadScopes.Everything(_snapshot));
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Allow());
    }

    [Fact]
    public async Task Slice_rows_carry_the_row_key_of_their_template_parent_at_every_depth()
    {
        var slice = await Handler().HandleAsync(Document, TableInstance, Profile(), "en", CancellationToken.None);

        var parents = slice.Rows.ToDictionary(r => r.RowKey, r => r.ParentRowKey);
        Assert.Null(parents["G1"]);
        Assert.Equal("G1", parents["G2"]);
        Assert.Equal("G2", parents["G3"]);
        Assert.Equal("G3", parents["I3"]);
        Assert.Equal("G1", parents["I1"]);
        Assert.Null(parents["X"]);    // parent RowDef deleted
        Assert.Null(parents["R0"]);   // root template row
        Assert.Null(parents["DYN"]);  // user-added row: no RowDef, the client places it by row order
    }

    [Fact]
    public async Task Compact_slice_keeps_parent_row_key_under_short_name_and_omits_null()
    {
        var slice = await Handler().HandleAsync(Document, TableInstance, Profile(), "en", CancellationToken.None);

        var compact = CompactTableSliceDto.From(slice);
        var byKey = compact.Rows.ToDictionary(r => r.RowKey);
        Assert.Equal("G2", byKey["G3"].ParentRowKey);
        Assert.Null(byKey["G1"].ParentRowKey);

        var json = JsonSerializer.Serialize(compact.Rows, WebJson);
        using var doc = JsonDocument.Parse(json);
        var rows = doc.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("k").GetString()!);
        Assert.Equal("G2", rows["G3"].GetProperty("p").GetString());
        Assert.False(rows["G1"].TryGetProperty("p", out _));
    }

    private static RowDef Row(string key, int ordinal, RowKind kind, int id, int? parentId)
    {
        var row = new RowDef(TableDef, RowKey.Create(key), ordinal, Text(key), kind);
        SetId(row, id);
        row.SetParent(parentId);
        return row;
    }

    private GetTableSliceHandler Handler()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var styles = Substitute.For<IStyleCatalog>();
        styles.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<int, StyleDef>());
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetMethodologyIdsBoundToTableAsync(TableDef, Arg.Any<CancellationToken>())
                     .Returns(Task.FromResult<IReadOnlyList<int>>([]));

        return new GetTableSliceHandler(
            _rows, _cells, _metadata, units, _access, methodologies, Substitute.For<IPeriodStore>(), styles);
    }

    private static AccessProfile Profile() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p",
        UserId = 9,
        SecurityStamp = "s",
        Permissions = new HashSet<string>(StringComparer.Ordinal) { "Document.View" },
        Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(StringComparer.Ordinal),
        RoleIds = new HashSet<int>(),
    };

    private static LocalizedText Text(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    private static void SetId<T>(T entity, int id)
        where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);
}
