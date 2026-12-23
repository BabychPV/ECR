// tests/Ecr.Application.Tests/Documents/VersionMigrationMonthColumnsTests.cs
using Ecr.Application.Documents.VersionMigration;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ LAND-YEAR L3: планувальник переносу «копія на місяць» → «рік, місяці в колонках». Немісячна колонка <c>F</c> без
/// відповідника за кодом переходить у <c>F_M01..F_M12</c> (або в колонки псевдонімів <c>F</c>) — перенос, не втрата;
/// селектор, чиє ім'я лишилось лише псевдонімом на НАЯВНІ колонки, — «перерахується»; неповний набір — втрата з переліком.
/// </summary>
/// <remarks>
/// Мутаційні докази: у <c>TryMapMonthColumns</c> <c>found.Count == 12</c> → <c>found.Count &gt;= 11</c> — червоніє
/// «11 місяців»; прибрати <c>!sourceColumnCodes.Contains(candidate.Code)</c> — червоніє «ціль уже є у вихідній».
/// </remarks>
public sealed class VersionMigrationMonthColumnsTests
{
    private const int SourceF = 101;
    private const int SourceS = 102;
    private const int SourceX1 = 103;

    [Fact]
    [Trait("Task", "LAND-YEAR-L3")]
    public void F_переходить_у_12_місячних_колонок_за_кодом_це_перенос_а_не_втрата()
    {
        var plan = Plan(Source(), Target(months: 12), [new VersionMigrationCellUsage(SourceF, null, 12)], monthColumns: true);

        Assert.Equal(Enumerable.Range(1, 12).ToList(), plan.MonthColumns.Select(c => c.MonthNumber).ToList());
        Assert.All(plan.MonthColumns, c => Assert.Equal(SourceF, c.SourceColumnDefId));
        Assert.Equal(Enumerable.Range(1, 12).Select(m => 2000 + m).ToList(), plan.MonthColumns.Select(c => c.TargetColumnDefId).ToList());
        Assert.Equal((12L, 12L, 0L), (plan.TransferredValues, plan.MonthTransferredValues, plan.LostValues));
        Assert.Empty(plan.RefusalsFor(VersionMigrationMode.Safe));
        var item = Assert.Single(plan.Items, i => i.Kind == VersionMigrationPlanner.MonthColumnsKind);
        Assert.Equal(("S.T.F", 12L, "F_M01..F_M12"), (item.Path, item.Values, item.NewValue));
    }

    [Fact]
    [Trait("Task", "LAND-YEAR-L3")]
    public void Без_прапора_переходу_на_рік_F_втрачається_як_і_раніше()
    {
        var plan = Plan(Source(), Target(months: 12), [new VersionMigrationCellUsage(SourceF, null, 12)], monthColumns: false);

        Assert.Empty(plan.MonthColumns);
        Assert.Equal(12, plan.LostValues);
        Assert.Contains("dataLoss", plan.RefusalsFor(VersionMigrationMode.Safe));
    }

    [Fact]
    [Trait("Task", "LAND-YEAR-L3")]
    public void Одинадцять_місяців_це_не_мапа_втрата_з_переліком()
    {
        var plan = Plan(Source(), Target(months: 11), [new VersionMigrationCellUsage(SourceF, null, 12)], monthColumns: true);

        Assert.Empty(plan.MonthColumns);
        Assert.Equal(12, plan.LostValues);
        Assert.Equal(["S.T.F"], plan.MonthColumnsUnmapped);
        Assert.Contains("dataLoss", plan.RefusalsFor(VersionMigrationMode.Safe));
    }

    [Fact]
    [Trait("Task", "LAND-YEAR-L3")]
    public void Порожня_колонка_без_цілі_не_потрапляє_в_перелік()
    {
        var plan = Plan(Source(), Target(months: 11), [], monthColumns: true);

        Assert.Empty(plan.MonthColumnsUnmapped);
        Assert.Empty(plan.RefusalsFor(VersionMigrationMode.Safe));
    }

    [Fact]
    [Trait("Task", "LAND-YEAR-L3")]
    public void Псевдоніми_F_на_нові_місячні_колонки_теж_мапа()
    {
        // Коди цілей інші (Q_1..Q_12), але псевдонім F місяця m веде в Q_m.
        var target = Target(months: 12, code: m => $"Q_{m}", aliasF: true);
        var plan = Plan(Source(), target, [new VersionMigrationCellUsage(SourceF, null, 3)], monthColumns: true);

        Assert.Equal(12, plan.MonthColumns.Count);
        Assert.Equal(3, plan.MonthTransferredValues);
        Assert.Equal(0, plan.LostValues);
    }

    [Fact]
    [Trait("Task", "LAND-YEAR-L3")]
    public void Селектор_з_псевдонімом_на_наявні_колонки_перерахується_не_втрата()
    {
        var plan = Plan(Source(), Target(months: 12, aliasS: true), [new VersionMigrationCellUsage(SourceS, null, 5)], monthColumns: true);

        Assert.DoesNotContain(plan.MonthColumns, c => c.SourceColumnDefId == SourceS);
        Assert.Equal((5L, 0L, 0L), (plan.RecomputedValues, plan.LostValues, plan.TransferredValues));
        Assert.Contains(plan.Items, i => i.Kind == VersionMigrationPlanner.RecomputedKind && i.Path == "S.T.S");
        Assert.Empty(plan.RefusalsFor(VersionMigrationMode.Safe));
    }

    [Fact]
    [Trait("Task", "LAND-YEAR-L3")]
    public void Ціль_що_вже_є_у_вихідній_таблиці_не_приймає_місячних_значень()
    {
        // F_M05 уже є у вихідній таблиці (переноситься 1:1) — злити на неї значення F травня не можна.
        var plan = Plan(Source(extraCode: "F_M05"), Target(months: 12), [new VersionMigrationCellUsage(SourceF, null, 12)], monthColumns: true);

        Assert.DoesNotContain(plan.MonthColumns, c => c.SourceColumnDefId == SourceF);
        Assert.Equal(12, plan.LostValues);
    }

    /// <summary>
    /// months-by-data: the link of the template decides before the code. <c>F</c> is linked to <c>JanVolume..DecVolume</c>, while
    /// <c>F_M01..F_M12</c> are linked to another name: the values of <c>F</c> must not land in the columns of that name.
    /// </summary>
    [Theory]
    [Trait("Requirement", "months-by-data")]
    [InlineData("G_M")]
    [InlineData("F_M")]
    public void The_link_decides_before_the_code(string otherPrefix)
    {
        var plan = Plan(Source(), LinkedTarget(otherPrefix), [new VersionMigrationCellUsage(SourceF, null, 12)], monthColumns: true);

        Assert.Equal(Enumerable.Range(1, 12).Select(m => 3000 + m).ToList(), plan.MonthColumns.Select(c => c.TargetColumnDefId).ToList());
        Assert.Equal((12L, 0L), (plan.MonthTransferredValues, plan.LostValues));
    }

    /// <summary>months-by-data: the codes name other months than the columns are bound to; the binding and the link decide.</summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void The_month_of_the_column_decides_not_the_number_in_its_code()
    {
        var target = Target(months: 12, code: m => $"F_M{(m % 12) + 1:00}", aliasF: true);
        var plan = Plan(Source(), target, [new VersionMigrationCellUsage(SourceF, null, 12)], monthColumns: true);

        Assert.Equal(
            Enumerable.Range(1, 12).Select(m => (m, 2000 + m)).ToList(),
            plan.MonthColumns.Select(c => (c.MonthNumber, c.TargetColumnDefId)).ToList());
    }

    /// <summary>
    /// months-by-data, the result of today that must stay: the month columns <c>F_M01..F_M12</c> are linked only under another name
    /// (that is the name a methodology reads them by). The code is the identity of the data, so every value arrives, both from the
    /// month columns of the old version and from the one column <c>F</c>.
    /// </summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void Values_of_columns_linked_only_under_another_name_arrive_by_the_code()
    {
        var target = Yearly(2, 2000, m => $"F_M{m:00}", (_, _) => ["G"]);
        var one = Plan(Source(), target, [new VersionMigrationCellUsage(SourceF, null, 12)], monthColumns: true);
        Assert.Equal(
            Enumerable.Range(1, 12).Select(m => (m, 2000 + m)), one.MonthColumns.Select(c => (c.MonthNumber, c.TargetColumnDefId)));
        AssertAllMoved(one, 12);

        var twelve = Plan(Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => []), target, MonthCells(1000), monthColumns: true);
        AssertPairs(twelve, m => 2000 + m);
        AssertAllMoved(twelve, 78);
    }

    /// <summary>months-by-data: the plan says that such a column is taken by its code and what it is linked to; nobody is stopped.</summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void A_column_taken_by_its_code_is_shown_with_its_link()
    {
        var plan = Plan(
            Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => []), Yearly(2, 2000, m => $"F_M{m:00}", (_, _) => ["G", "H"]), MonthCells(1000),
            monthColumns: true);

        var note = Assert.Single(plan.Items, i => i.Kind == VersionMigrationPlanner.TakenByCodeKind);
        Assert.Equal(("S.T.F_M01..F_M12", 78L, "F", "G, H"), (note.Path, note.Values, note.OldValue, note.NewValue));
        Assert.Empty(plan.RefusalsFor(VersionMigrationMode.Safe));
    }

    /// <summary>months-by-data: no note where the link names the same value, also next to another name of the column.</summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void A_column_linked_to_its_own_name_has_no_note()
    {
        var plan = Plan(
            Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => []), Yearly(2, 2000, m => $"F_M{m:00}", (_, _) => ["G", "f"]), MonthCells(1000),
            monthColumns: true);

        Assert.DoesNotContain(plan.Items, i => i.Kind == VersionMigrationPlanner.TakenByCodeKind);
        AssertAllMoved(plan, 78);
    }

    /// <summary>
    /// months-by-data: the codes of the month columns differ between two yearly versions, their links name the same month of the same
    /// name: that is the same data. Names are compared like the calculation does it, without case.
    /// </summary>
    [Theory]
    [Trait("Requirement", "months-by-data")]
    [InlineData("G")]
    [InlineData("g")]
    public void Columns_with_other_codes_are_paired_by_the_same_name_and_month(string targetName)
    {
        var plan = Plan(
            Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => ["G"]), Yearly(2, 2000, m => $"Q_{m}", (_, _) => [targetName]), MonthCells(1000),
            monthColumns: false);

        AssertPairs(plan, m => 2000 + m);
        AssertAllMoved(plan, 78);
        Assert.Contains(plan.Items, i => i is { Kind: "Renamed", Path: "S.T.F_M05", NewValue: "Q_5", Values: 5 });
    }

    /// <summary>months-by-data: a column with several names is found by any of them.</summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void One_common_name_of_several_is_enough()
    {
        var plan = Plan(
            Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => ["G", "H"]), Yearly(2, 2000, m => $"Q_{m}", (_, _) => ["K", "H"]), MonthCells(1000),
            monthColumns: false);

        AssertPairs(plan, m => 2000 + m);
        AssertAllMoved(plan, 78);
    }

    /// <summary>months-by-data: the link wins where it is, the other months arrive by the code; the sum stays the same.</summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void A_family_linked_in_some_months_moves_as_a_whole()
    {
        var target = Yearly(2, 2000, m => m <= 6 ? $"Q_{m}" : $"F_M{m:00}", (_, m) => m <= 6 ? ["F"] : []);

        var one = Plan(Source(), target, [new VersionMigrationCellUsage(SourceF, null, 12)], monthColumns: true);
        Assert.Equal(Enumerable.Range(1, 12).Select(m => 2000 + m), one.MonthColumns.Select(c => c.TargetColumnDefId));
        AssertAllMoved(one, 12);

        var twelve = Plan(Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => []), target, MonthCells(1000), monthColumns: true);
        AssertPairs(twelve, m => 2000 + m);
        AssertAllMoved(twelve, 78);
    }

    /// <summary>
    /// months-by-data: the new version swaps the links of two families. Swapped links can't be told from swapped codes, so a code that
    /// both versions have stays the identity of the data, and the plan notes which columns are linked to another name now.
    /// </summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void An_equal_code_wins_over_the_link()
    {
        var source = Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => ["G"], m => $"Q_{m}", ["H"]);
        var target = Yearly(2, 2000, m => $"F_M{m:00}", (_, _) => ["H"], m => $"Q_{m}", ["G"]);

        var plan = Plan(source, target, [.. MonthCells(1000), .. MonthCells(1100)], monthColumns: false);

        AssertPairs(plan, m => 2000 + m, m => 2100 + m);
        AssertAllMoved(plan, 156);
        Assert.Equal(
            [("G", "H", 78L), ("H", "G", 78L)],
            plan.Items.Where(i => i.Kind == VersionMigrationPlanner.TakenByCodeKind)
                .Select(i => (i.OldValue, i.NewValue, i.Values)).Order());
    }

    /// <summary>
    /// months-by-data: the new version gives the name to other columns and keeps the old ones. The numbers stay where they were: neither
    /// moved into the other family (<paramref name="otherExisted"/> = false) nor refused without a way out (true).
    /// </summary>
    [Theory]
    [Trait("Requirement", "months-by-data")]
    [InlineData(false)]
    [InlineData(true)]
    public void A_name_given_to_other_columns_does_not_empty_the_old_ones(bool otherExisted)
    {
        var source = otherExisted
            ? Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => ["X"], m => $"Q_M{m:00}", [])
            : Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => ["X"]);
        var target = Yearly(2, 2000, m => $"F_M{m:00}", (_, _) => [], m => $"Q_M{m:00}", ["X"]);

        var plan = Plan(source, target, otherExisted ? [.. MonthCells(1000), .. MonthCells(1100)] : MonthCells(1000), monthColumns: false);

        AssertPairs(plan, m => 2000 + m, otherExisted ? m => 2100 + m : null);
        AssertAllMoved(plan, otherExisted ? 156 : 78);
        Assert.Empty(plan.MonthLinkConflicts);
        Assert.DoesNotContain(plan.Items, i => i.Kind == "Renamed");
    }

    /// <summary>
    /// months-by-data: two columns of the new version claim the same name and month. The move is refused and names both; a column
    /// without values stops nobody.
    /// </summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void Two_new_columns_of_one_name_and_month_are_refused_by_name()
    {
        var source = Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => ["G"]);
        var target = Yearly(2, 2000, m => $"Q_{m}", (_, _) => ["G"], m => $"R_{m}", ["g"]);

        var plan = Plan(source, target, [new VersionMigrationCellUsage(1005, null, 3)], monthColumns: false);

        Assert.Equal([new VersionMigrationMonthLinkConflict("S.T.Q_5", "S.T.R_5", "G", 5)], plan.MonthLinkConflicts);
        Assert.Contains("monthLinkConflict", plan.RefusalsFor(VersionMigrationMode.Safe));
        Assert.Contains(plan.Items, i => i is { Kind: "MonthLinkConflict", Path: "S.T.Q_5", Field: "G (05)", NewValue: "S.T.R_5" });
        Assert.Empty(Plan(source, target, [], monthColumns: false).MonthLinkConflicts);
    }

    /// <summary>months-by-data: two old columns lead into one new column: refused by name, never written into one place.</summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void Two_old_columns_of_one_new_column_are_refused_by_name()
    {
        var source = Yearly(1, 1000, m => $"F_M{m:00}", (_, _) => ["G"], m => $"Q_{m}", []);
        var target = Yearly(2, 2000, m => $"Q_{m}", (_, _) => ["G"]);

        var plan = Plan(
            source, target, [new VersionMigrationCellUsage(1005, null, 3), new VersionMigrationCellUsage(1105, null, 4)], monthColumns: false);

        Assert.Equal([new VersionMigrationMonthLinkConflict("S.T.F_M05", "S.T.Q_5", "G", 5)], plan.MonthLinkConflicts);
        Assert.Equal((3L, 4L), (plan.LostValues, plan.TransferredValues));
        Assert.Contains("monthLinkConflict", plan.RefusalsFor(VersionMigrationMode.Safe));
    }

    /// <summary>
    /// months-by-data: the entered column <c>F</c> is linked to columns the old version already has with values of their own.
    /// </summary>
    [Fact]
    [Trait("Requirement", "months-by-data")]
    public void An_entered_column_linked_to_a_column_that_stays_is_refused_by_name()
    {
        var source = Yearly(1, 1000, m => $"Q_{m}", (_, _) => []);
        Add(source.Sheets[0].Tables[0], SourceF, "F", CellDataType.Decimal, month: null);
        var target = Yearly(2, 2000, m => $"Q_{m}", (_, _) => ["F"]);

        var plan = Plan(source, target, [new VersionMigrationCellUsage(SourceF, null, 12), .. MonthCells(1000)], monthColumns: true);

        Assert.Equal([new VersionMigrationMonthLinkConflict("S.T.F", "S.T.Q_1", "F", 1)], plan.MonthLinkConflicts);
        Assert.Equal((12L, 78L), (plan.LostValues, plan.TransferredValues));
    }

    /// <summary>Month m holds m values: 78 in a year.</summary>
    private static List<VersionMigrationCellUsage> MonthCells(int firstId)
        => [.. Enumerable.Range(1, 12).Select(m => new VersionMigrationCellUsage(firstId + m, null, m))];

    private static void AssertAllMoved(VersionMigrationPlan plan, long values)
    {
        Assert.Equal((values, 0L), (plan.TransferredValues, plan.LostValues));
        Assert.Empty(plan.RefusalsFor(VersionMigrationMode.Safe));
    }

    /// <summary>Month m of the family from 1000 goes to the first target, of the family from 1100 to the second.</summary>
    private static void AssertPairs(VersionMigrationPlan plan, Func<int, int> first, Func<int, int>? second = null)
        => Assert.Equal(
            Enumerable.Range(1, 12).Select(m => (1000 + m, first(m)))
                .Concat(second is null ? [] : Enumerable.Range(1, 12).Select(m => (1100 + m, second(m)))),
            plan.Columns.Select(c => (c.SourceColumnDefId, c.TargetColumnDefId)).Order());

    /// <summary>S → T with month columns from <paramref name="firstId"/> and, if asked, a second family 100 further.</summary>
    private static TemplateVersionSnapshot Yearly(
        int versionId, int firstId, Func<int, string> code, Func<int, int, string[]> names, Func<int, string>? otherCode = null,
        string[]? otherNames = null)
    {
        var (sheet, table) = Shell(versionId);
        var aliases = new Dictionary<(int, int), IReadOnlyList<MonthInputAlias>>();
        for (var m = 1; m <= 12; m++)
        {
            Add(table, firstId + m, code(m), CellDataType.Decimal, month: (byte)m);
            var links = names(firstId, m).Select(n => new MonthInputAlias(table.Id, n, (byte)m, firstId + m)).ToList();
            if (otherCode is not null)
            {
                Add(table, firstId + 100 + m, otherCode(m), CellDataType.Decimal, month: (byte)m);
                links.AddRange((otherNames ?? []).Select(n => new MonthInputAlias(table.Id, n, (byte)m, firstId + 100 + m)));
            }

            aliases[(table.Id, m)] = links;
        }

        return Snapshot(versionId, sheet) with { MonthInputAliases = aliases };
    }

    /// <summary>The columns of <c>F</c> have codes of another scheme; next to them are the month columns of the name <c>G</c>.</summary>
    private static TemplateVersionSnapshot LinkedTarget(string otherPrefix)
    {
        string[] names = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
        var (sheet, table) = Shell(2);
        var aliases = new Dictionary<(int, int), IReadOnlyList<MonthInputAlias>>();
        for (var m = 1; m <= 12; m++)
        {
            Add(table, 2000 + m, $"{otherPrefix}{m:00}", CellDataType.Decimal, month: (byte)m);
            Add(table, 3000 + m, $"{names[m - 1]}Volume", CellDataType.Decimal, month: (byte)m);
            aliases[(table.Id, m)] =
                [new MonthInputAlias(table.Id, "G", (byte)m, 2000 + m), new MonthInputAlias(table.Id, "F", (byte)m, 3000 + m)];
        }

        return Snapshot(2, sheet) with { MonthInputAliases = aliases };
    }

    private static VersionMigrationPlan Plan(
        TemplateVersionSnapshot source, TemplateVersionSnapshot target, IReadOnlyList<VersionMigrationCellUsage> values, bool monthColumns)
        => VersionMigrationPlanner.Plan(source, target, values, new Dictionary<int, long>(), monthColumns: monthColumns);

    /// <summary>Вихідна: S → T (місяці в колонках): X1 (місячний ввід 1), F (немісячна формула), S (селектор).</summary>
    private static TemplateVersionSnapshot Source(string? extraCode = null)
    {
        var (sheet, table) = Shell(1);
        Add(table, SourceX1, "X1", CellDataType.Decimal, month: 1);
        Add(table, SourceF, "F", CellDataType.Formula, month: null);
        Add(table, SourceS, "S", CellDataType.Formula, month: null);
        if (extraCode is not null)
        {
            Add(table, 104, extraCode, CellDataType.Formula, month: 5);
        }

        return Snapshot(1, sheet);
    }

    private static TemplateVersionSnapshot Target(int months, Func<int, string>? code = null, bool aliasF = false, bool aliasS = false)
    {
        var (sheet, table) = Shell(2);
        Add(table, 1001, "X1", CellDataType.Decimal, month: 1);
        var aliases = new Dictionary<(int, int), IReadOnlyList<MonthInputAlias>>();
        for (var m = 1; m <= months; m++)
        {
            var id = 2000 + m;
            Add(table, id, code?.Invoke(m) ?? $"F_M{m:00}", CellDataType.Formula, month: (byte)m);
            var list = new List<MonthInputAlias>();
            if (aliasF)
            {
                list.Add(new MonthInputAlias(table.Id, "F", (byte)m, id));
            }

            if (aliasS)
            {
                list.Add(new MonthInputAlias(table.Id, "S", (byte)m, 1001));   // селектор: наявний місячний ввід
            }

            aliases[(table.Id, m)] = list;
        }

        return Snapshot(2, sheet) with { MonthInputAliases = aliases };
    }

    private static (SheetDef Sheet, TableDef Table) Shell(int versionId)
    {
        var sheet = new SheetDef(versionId, EcrCode.Create("S"), Name("S"), 1);
        SetId(sheet, versionId * 10);
        var table = new TableDef(1, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        SetId(table, versionId * 100);
        sheet.AddTable(table);
        return (sheet, table);
    }

    private static void Add(TableDef table, int id, string code, CellDataType type, byte? month)
    {
        var column = new ColumnDef(table.Id, EcrCode.Create(code), Name(code), id, type);
        SetId(column, id);
        if (month is { } m)
        {
            column.SetMonth(true, m);
        }

        table.AddColumn(column);
    }

    private static TemplateVersionSnapshot Snapshot(int versionId, SheetDef sheet)
        => new(versionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef>(), RowsByKey: new Dictionary<(int, string), RowDef>());

    private static void SetId(object entity, int id)
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
