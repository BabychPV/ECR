using Ecr.Application.Security;
using Ecr.Application.Tests.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// A project stands on two versions of the template. A question by id about a month: the part itself has to be readable, and so has what it is in the version of
/// that month. A part that the version of the month does not have is read only by who has nothing closed there.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "ФВ-6.6")]
public sealed class PartsOfEachMonthTests
{
    private static readonly PeriodKey Before = new(202604);
    private static readonly PeriodKey Own = new(202606);

    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _newer;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _older;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _renamed;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _former;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _added;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _recoded;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _coded;
    private readonly ColumnDef _addedColumn;
    private readonly SheetDef _empty;
    private readonly TemplateVersionSnapshot _all;

    public PartsOfEachMonthTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _newer = Parts(newer, "SHEET", "T", "V");
        _addedColumn = newer.Column(_newer.Table, "X");
        _renamed = Parts(newer, "KEPT", "R", "RV");
        newer.Column(newer.Table(_renamed.Sheet, "BESIDE"), "BV");
        _added = Parts(newer, "ADDED", "A", "AV");
        _recoded = Parts(newer, "NEW_CODE", "C", "CV");
        _empty = newer.Sheet("EMPTY");
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        _older = Parts(older, "SHEET", "T", "V");
        _former = Parts(older, "KEPT", "F", "FV");
        _coded = Parts(older, "OLD_CODE", "C", "CV");
        older.Sheet("EMPTY");
        var today = newer.Build();
        _all = today with
        {
            Sheets = [.. today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Own.Value, 2)],
            RenamedTables = Pair(_renamed.Table.Id, _former.Table.Id),
            RenamedColumns = Pair(_renamed.Column.Id, _former.Column.Id),
        };
    }

    /// <summary>The parts of a sheet known by the same codes, and those of one whose table and column a move renamed.</summary>
    [Theory]
    [InlineData(false, ResourceKind.Sheet)]
    [InlineData(false, ResourceKind.Table)]
    [InlineData(false, ResourceKind.Column)]
    [InlineData(true, ResourceKind.Sheet)]
    [InlineData(true, ResourceKind.Table)]
    [InlineData(true, ResourceKind.Column)]
    public void A_part_is_readable_when_it_is_so_on_the_version_of_the_month_too(bool renamed, ResourceKind kind)
    {
        var (newer, older) = renamed ? (_renamed, _former) : (_newer, _older);

        // The one is closed on the former version: its own month is closed, for both ids, and the newer month is open for the newer id only.
        var former = Closing(kind, IdOf(older, kind));
        Assert.Equal((false, true), Answers(former, kind, IdOf(newer, kind)));
        Assert.Equal((false, false), Answers(former, kind, IdOf(older, kind)));

        // Closed on the newer version: the newer month is closed for both ids.
        var current = Closing(kind, IdOf(newer, kind));
        Assert.Equal((false, false), Answers(current, kind, IdOf(newer, kind)));
        Assert.Equal((true, false), Answers(current, kind, IdOf(older, kind)));

        var open = Closing(kind, id: 0);
        Assert.Equal((true, true), Answers(open, kind, IdOf(newer, kind)));
        Assert.Equal((true, true), Answers(open, kind, IdOf(older, kind)));
    }

    /// <summary>A part that is new in the later version is nothing known in the months of the former one.</summary>
    [Theory]
    [InlineData(ResourceKind.Sheet)]
    [InlineData(ResourceKind.Table)]
    [InlineData(ResourceKind.Column)]
    public void A_part_that_the_version_of_the_month_does_not_have_is_for_who_has_nothing_closed(ResourceKind kind)
    {
        Assert.Equal((true, true), Answers(Closing(kind, id: 0), kind, IdOf(_added, kind)));
        Assert.Equal((false, true), Answers(Closing(ResourceKind.Column, _older.Column.Id), kind, IdOf(_added, kind)));
    }

    /// <summary>A sheet without tables is known by its code; nobody loses a month because of it.</summary>
    [Fact]
    public void A_sheet_without_tables_is_known_by_its_code()
        => Assert.Equal((true, true), Answers(Closing(ResourceKind.Column, _older.Column.Id), ResourceKind.Sheet, _empty.Id));

    /// <summary>Renamed columns are asked by either code.</summary>
    [Theory]
    [InlineData("none", true, true)]
    [InlineData("former", false, true)]
    [InlineData("renamed", true, false)]
    public void A_renamed_column_is_that_of_the_version_of_the_month(string closed, bool before, bool own)
    {
        var scope = Closing(ResourceKind.Column, closed switch { "former" => _former.Column.Id, "renamed" => _renamed.Column.Id, _ => 0 });

        foreach (var (table, column) in new[] { ("R", "RV"), ("F", "FV") })
        {
            Assert.Equal((before, own), (scope.CanReadColumnCodeIn(table, column, Before), scope.CanReadColumnCodeIn(table, column, Own)));
        }
    }

    /// <summary>A sheet whose table a move renamed is known by its code in each version.</summary>
    [Theory]
    [InlineData("none", true, true)]
    [InlineData("former", false, true)]
    [InlineData("renamed", true, false)]
    public void A_sheet_with_a_renamed_table_is_that_of_the_version_of_the_month(string closed, bool before, bool own)
    {
        var scope = Closing(ResourceKind.Sheet, closed switch { "former" => _former.Sheet.Id, "renamed" => _renamed.Sheet.Id, _ => 0 });

        Assert.Equal((before, own), (scope.InPeriod(Before).CanReadSheetCode("KEPT"), scope.InPeriod(Own).CanReadSheetCode("KEPT")));
    }

    /// <summary>
    /// A move finds sheets by their code. One with a new code is a new sheet, and nothing says what it was before: in a month of the other version it is read only
    /// by who has nothing closed.
    /// </summary>
    [Fact]
    public void A_sheet_with_a_new_code_is_another_sheet()
    {
        var open = Closing(ResourceKind.Sheet, id: 0);
        foreach (var (code, id) in new[] { ("NEW_CODE", _recoded.Sheet.Id), ("OLD_CODE", _coded.Sheet.Id) })
        {
            Assert.Equal((true, true), (open.InPeriod(Before).CanReadSheetCode(code), open.InPeriod(Own).CanReadSheetCode(code)));
            Assert.Equal((true, true), Answers(open, ResourceKind.Sheet, id));
        }

        var closed = Closing(ResourceKind.Sheet, _coded.Sheet.Id);
        Assert.Equal((false, true), (closed.InPeriod(Before).CanReadSheetCode("NEW_CODE"), closed.InPeriod(Own).CanReadSheetCode("NEW_CODE")));
        Assert.Equal((false, true), Answers(closed, ResourceKind.Sheet, _recoded.Sheet.Id));
        Assert.Equal((false, false), Answers(closed, ResourceKind.Sheet, _coded.Sheet.Id));
    }

    /// <summary>A sheet by its former id has only the tables it had: when all of them are closed in the version of the month, a new one beside them does not open it.</summary>
    [Fact]
    public void A_new_table_does_not_open_the_former_sheet()
    {
        var own = Closing(ResourceKind.Table, _renamed.Table.Id).InPeriod(Own);

        Assert.True(own.CanReadSheet(_renamed.Sheet.Id));
        Assert.False(own.CanReadSheet(_former.Sheet.Id));
    }

    /// <summary>
    /// The project moved twice. What is closed on the version in the middle is closed in its months only, for every id of the part; the id of the middle is closed
    /// in all months.
    /// </summary>
    [Theory]
    [InlineData(false, ResourceKind.Sheet)]
    [InlineData(false, ResourceKind.Table)]
    [InlineData(false, ResourceKind.Column)]
    [InlineData(true, ResourceKind.Table)]
    [InlineData(true, ResourceKind.Column)]
    public void What_the_version_in_the_middle_closes_is_closed_in_its_months(bool renamed, ResourceKind kind)
    {
        var versions = Enumerable.Range(1, 3).Select(v => new TemplateBuilder { TemplateVersionId = v, NextId = v * 100 }).ToList();
        var parts = versions.ConvertAll(b => Parts(b, "S", renamed ? $"T{b.TemplateVersionId}" : "T", renamed ? $"V{b.TemplateVersionId}" : "V"));
        var built = versions.ConvertAll(b => b.Build());
        Dictionary<int, IReadOnlyList<int>> One(IReadOnlyList<int> ids) => renamed ? ids.ToDictionary(id => id, _ => ids) : [];
        var all = built[2] with
        {
            Sheets = [.. built.SelectMany(b => b.Sheets)],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(202604, 2), new TimelineEntry(202607, 3)],
            RenamedTables = One([.. parts.Select(p => p.Table.Id)]),
            RenamedColumns = One([.. parts.Select(p => p.Column.Id)]),
        };
        var reader = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Deny(kind, IdOf(parts[1], kind)).Build();
        var scope = DocumentReadScope.For(reader, AccessBuilder.ProjectId, all);

        bool[] Months(int id) => [.. new List<int> { 202602, 202605, 202608 }.Select(m => Reads(scope.InPeriod(new PeriodKey(m)), kind, id))];
        Assert.Equal([true, false, true], Months(IdOf(parts[0], kind)));
        Assert.Equal([false, false, false], Months(IdOf(parts[1], kind)));
        Assert.Equal([true, false, true], Months(IdOf(parts[2], kind)));
    }

    /// <summary>
    /// Who has nothing closed in the project is told from the rights alone: neither a large template nor many versions make the question longer. A denial or a grant
    /// on a part of another template changes nothing in that.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Who_has_nothing_closed_costs_the_same_for_a_large_template(bool elsewhere)
    {
        var all = Large();
        const int ofAnotherTemplate = 7;
        var reader = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (elsewhere)
        {
            reader.Grant(ResourceKind.Table, ofAnotherTemplate, GrantLevel.Read).Deny(ResourceKind.Column, ofAnotherTemplate);
        }

        var (scope, counted) = CountedLimits(reader.Build(), all);

        Assert.False(scope.DependsOnPeriod);
        Assert.InRange(counted.Asked, 0, 20);
    }

    /// <summary>
    /// Every month of the year asks whether something is closed. The parts of the three versions are gone over once for that, not once a month.
    /// </summary>
    [Fact]
    public void The_months_of_a_year_go_over_the_parts_once()
    {
        var all = Large();
        var only = all.Sheets.Single(s => s.Code == "ONLY_FIRST").Tables[0].Columns[0].Id;
        var last = all.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Last().Id;
        var reader = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Deny(ResourceKind.Column, last);
        var (scope, counted) = CountedLimits(reader.Build(), all);

        Assert.True(scope.DependsOnPeriod);
        var once = counted.Asked;
        Assert.InRange(once, 3_000, 20_000);

        // The nine months of the later two versions do not have the column, and each of them asks.
        var months = Enumerable.Range(1, 12).Where(m => scope.InPeriod(PeriodKey.Create(2026, m)).CanReadColumn(only)).ToList();

        Assert.Equal([1, 2, 3], months);
        Assert.InRange(counted.Asked - once, 0, 200);
    }

    /// <summary>Three versions of 40 sheets and 1,000 columns each, and a sheet that the first one has alone.</summary>
    private static TemplateVersionSnapshot Large()
    {
        var versions = Enumerable.Range(1, 3).Select(v => new TemplateBuilder { TemplateVersionId = v, NextId = v * 100_000 }).ToList();
        Parts(versions[0], "ONLY_FIRST", "O", "OV");
        foreach (var version in versions)
        {
            for (var t = 0; t < 40; t++)
            {
                var table = version.Table(version.Sheet($"S{t}"), "T");
                for (var c = 0; c < 25; c++)
                {
                    version.Column(table, $"C{c}");
                }
            }
        }

        var built = versions.ConvertAll(b => b.Build());
        return built[2] with
        {
            Sheets = [.. built.SelectMany(b => b.Sheets)],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(202604, 2), new TimelineEntry(202607, 3)],
        };
    }

    private static (DocumentReadScope Scope, Counted Denies) CountedLimits(AccessProfile profile, TemplateVersionSnapshot all)
    {
        var counted = new Counted(profile.Denies);
        var scope = DocumentReadScope.For(
            new AccessProfile
            {
                CacheKey = profile.CacheKey, UserId = profile.UserId, SecurityStamp = profile.SecurityStamp, Permissions = profile.Permissions,
                Grants = profile.Grants, Denies = counted, RoleIds = profile.RoleIds, OwnerScopedProjectIds = profile.OwnerScopedProjectIds,
            },
            AccessBuilder.ProjectId, all);
        return (scope, counted);
    }

    /// <summary>A reader without the project has everything closed, also when no part is named in the rights.</summary>
    [Fact]
    public void Who_has_no_right_in_the_project_reads_nothing()
    {
        var scope = DocumentReadScope.For(new AccessBuilder().Build(), AccessBuilder.ProjectId, _all);

        Assert.True(scope.DependsOnPeriod);
        Assert.Equal((false, false), Answers(scope, ResourceKind.Sheet, _added.Sheet.Id));
        Assert.False(scope.InPeriod(Before).CanReadSheetCode("ADDED"));
    }

    /// <summary>A denial of a role that is held in this project alone, in all months, closes a part as any other does. One of another project closes nothing here.</summary>
    [Theory]
    [InlineData(ResourceKind.Sheet)]
    [InlineData(ResourceKind.Table)]
    [InlineData(ResourceKind.Column)]
    public void A_denial_within_the_project_closes_something(ResourceKind kind)
    {
        DocumentReadScope Within(int project)
        {
            var grants = new Dictionary<string, GrantLevel> { [$"{ResourceKind.Project}:{AccessBuilder.ProjectId}"] = GrantLevel.Read };
            var denies = new HashSet<string> { $"{kind}:{IdOf(_older, kind)}" };
            var reader = new AccessBuilder
            {
                ScopedAccess = new Dictionary<int, ScopedProjectAccess> { [project] = new(grants, denies, new HashSet<int>(), new HashSet<string>()) },
            };
            return DocumentReadScope.For(
                reader.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(), AccessBuilder.ProjectId, _all);
        }

        var here = Within(AccessBuilder.ProjectId);
        Assert.True(here.DependsOnPeriod);
        Assert.Equal((false, true), Answers(here, kind, IdOf(_newer, kind)));
        Assert.Equal((false, true), Answers(here, ResourceKind.Column, _added.Column.Id));

        var elsewhere = Within(AccessBuilder.ProjectId + 1);
        Assert.False(elsewhere.DependsOnPeriod);
        Assert.Equal((true, true), Answers(elsewhere, ResourceKind.Column, _added.Column.Id));
    }

    /// <summary>A set that counts how often it is asked.</summary>
    private sealed class Counted(IReadOnlySet<string> inner) : IReadOnlySet<string>
    {
        public int Asked { get; private set; }

        public int Count => inner.Count;

        public bool Contains(string item)
        {
            Asked++;
            return inner.Contains(item);
        }

        public bool IsProperSubsetOf(IEnumerable<string> other) => inner.IsProperSubsetOf(other);

        public bool IsProperSupersetOf(IEnumerable<string> other) => inner.IsProperSupersetOf(other);

        public bool IsSubsetOf(IEnumerable<string> other) => inner.IsSubsetOf(other);

        public bool IsSupersetOf(IEnumerable<string> other) => inner.IsSupersetOf(other);

        public bool Overlaps(IEnumerable<string> other) => inner.Overlaps(other);

        public bool SetEquals(IEnumerable<string> other) => inner.SetEquals(other);

        public IEnumerator<string> GetEnumerator() => inner.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => inner.GetEnumerator();
    }

    /// <summary>
    /// The spans of months change where the version does. Who has nothing closed has one span as before, and his months have the same limits.
    /// </summary>
    [Fact]
    public void The_limits_change_with_the_version_only_for_who_has_something_closed()
    {
        var open = Closing(ResourceKind.Sheet, id: 0);
        Assert.Single(open.MonthSpans());
        Assert.False(open.DependsOnPeriod);

        var closed = Closing(ResourceKind.Sheet, _newer.Sheet.Id);
        Assert.True(closed.DependsOnPeriod);
        bool Sees(int month) => closed.MonthSpans().Single(s => month >= s.From && month <= s.To).Scope.CanReadColumn(_older.Column.Id);
        Assert.Equal([true, true, false, false], new List<int> { 202512, 202605, 202606, 202701 }.Select(Sees));
    }

    /// <summary>A role over months of both versions closes a column of the later one: the former months keep it, the later ones do not have it by either id.</summary>
    [Fact]
    public void A_role_over_months_of_both_versions_is_asked_version_by_version()
    {
        var basis = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build();
        var scope = DocumentReadScope.For(
            NarrowedReader.ClosedIn(basis, 202603, $"{ResourceKind.Column}:{_newer.Column.Id}", to: 202608), AccessBuilder.ProjectId, _all);

        bool Sees(int month) => scope.MonthSpans().Single(s => month >= s.From && month <= s.To).Scope.CanReadColumn(_older.Column.Id);
        Assert.Equal([true, true, false, false, true], new List<int> { 202602, 202604, 202606, 202608, 202609 }.Select(Sees));
    }

    /// <summary>
    /// What a role over one month closes counts in that month alone: a part that the version of the month does not have is not read in it, and is in the month
    /// after, which stands on the same version.
    /// </summary>
    [Theory]
    [InlineData(ResourceKind.Sheet)]
    [InlineData(ResourceKind.Table)]
    [InlineData(ResourceKind.Column)]
    public void A_role_over_one_month_answers_for_that_month_alone(ResourceKind kind)
    {
        var basis = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build();
        var scope = DocumentReadScope.For(
            NarrowedReader.ClosedIn(basis, Before.Value, $"{ResourceKind.Column}:{_older.Column.Id}", to: Before.Value), AccessBuilder.ProjectId, _all);

        Assert.True(scope.DependsOnPeriod);
        Assert.False(Reads(scope.InPeriod(Before), kind, IdOf(_added, kind)));
        Assert.True(Reads(scope.InPeriod(new PeriodKey(Before.Value + 1)), kind, IdOf(_added, kind)));
    }

    /// <summary>Columns taken out of the limits of one view say nothing about a period asked from them: it answers as the rights do.</summary>
    [Fact]
    public void Columns_taken_out_of_a_view_do_not_count_in_a_period_asked_from_it()
    {
        int[] taken = [_older.Column.Id];

        var open = Closing(ResourceKind.Column, id: 0).Without(taken);
        Assert.False(open.CanReadColumn(_older.Column.Id));
        Assert.True(open.InPeriod(Before).CanReadColumn(_added.Column.Id));
        Assert.False(Closing(ResourceKind.Column, _coded.Column.Id).Without(taken).InPeriod(Before).CanReadColumn(_added.Column.Id));
    }

    /// <summary>A sheet is seen as a whole when nothing is closed in what it is in the version of the month: a column that is new there counts.</summary>
    [Fact]
    public void A_sheet_is_whole_when_that_of_the_version_of_the_month_is()
    {
        var scope = Closing(ResourceKind.Column, _addedColumn.Id);

        Assert.Equal((true, false), (scope.InPeriod(Before).SeesWholeSheet(_older.Sheet.Id), scope.InPeriod(Own).SeesWholeSheet(_older.Sheet.Id)));
        Assert.False(scope.InPeriod(Own).SeesWholeSheet(_newer.Sheet.Id));
        Assert.True(Closing(ResourceKind.Sheet, id: 0).InPeriod(Own).SeesWholeSheet(_older.Sheet.Id));
    }

    private static (SheetDef Sheet, TableDef Table, ColumnDef Column) Parts(TemplateBuilder builder, string sheetCode, string tableCode, string columnCode)
    {
        var sheet = builder.Sheet(sheetCode);
        var table = builder.Table(sheet, tableCode);
        return (sheet, table, builder.Column(table, columnCode));
    }

    private static Dictionary<int, IReadOnlyList<int>> Pair(int newer, int older) => new() { [newer] = [newer, older], [older] = [newer, older] };

    private static int IdOf((SheetDef Sheet, TableDef Table, ColumnDef Column) parts, ResourceKind kind)
        => kind switch { ResourceKind.Sheet => parts.Sheet.Id, ResourceKind.Table => parts.Table.Id, _ => parts.Column.Id };

    private static (bool Before, bool Own) Answers(DocumentReadScope scope, ResourceKind kind, int id)
    {
        bool In(PeriodKey month) => Reads(scope.InPeriod(month), kind, id);
        return (In(Before), In(Own));
    }

    private static bool Reads(DocumentReadScope scope, ResourceKind kind, int id) => kind switch
    {
        ResourceKind.Sheet => scope.CanReadSheet(id),
        ResourceKind.Table => scope.CanReadTable(id),
        _ => scope.CanReadColumn(id),
    };

    /// <param name="kind">What is closed.</param>
    /// <param name="id">Its id; <c>0</c> - nothing.</param>
    private DocumentReadScope Closing(ResourceKind kind, int id)
    {
        var reader = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (id != 0)
        {
            reader.Deny(kind, id);
        }

        return DocumentReadScope.For(reader.Build(), AccessBuilder.ProjectId, _all);
    }
}
