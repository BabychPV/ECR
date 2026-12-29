// tests/Ecr.Application.Tests/Security/DocumentReadScopeTests.cs
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// S6 (enterprise-аудит безпеки, 2026-09-28): заборона на аркуш, таблицю й
/// колонку діє на ЧИТАННЯ, а не лише сірить редагування (ФВ-6.6).
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНИЙ ДОКАЗ: <see cref="EditRules.CanRead"/> повертає <c>true</c>
/// без огляду на заборони (читання «як до S6» — лише рівень проєкту) —
/// червоніють усі тести про заборону, регресійні лишаються зеленими.
/// </remarks>
public sealed class DocumentReadScopeTests
{
    private const int Project = AccessBuilder.ProjectId;

    private const int SheetA = 101;
    private const int SheetB = 102;
    private const int Table1 = 201; // аркуш A
    private const int Table2 = 202; // аркуш A
    private const int Table3 = 203; // аркуш B
    private const int Col1a = 301;
    private const int Col1b = 302;
    private const int Col2a = 311;
    private const int Col3a = 321;

    private static readonly TemplateVersionSnapshot Snapshot = Build();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Без_заборон_видно_все()
    {
        var scope = Scope(Reader());

        Assert.All([Table1, Table2, Table3], t => Assert.True(scope.CanReadTable(t)));
        Assert.All([Col1a, Col1b, Col2a, Col3a], c => Assert.True(scope.CanReadColumn(c)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Заборона_на_таблицю_ховає_її_і_кожну_її_колонку_але_не_сусідню()
    {
        var scope = Scope(Reader().Deny(ResourceKind.Table, Table1));

        Assert.False(scope.CanReadTable(Table1));
        Assert.False(scope.CanReadColumn(Col1a));
        Assert.False(scope.CanReadColumn(Col1b));
        Assert.False(scope.CanReadTableOf(Col1a));

        Assert.True(scope.CanReadTable(Table2));
        Assert.True(scope.CanReadColumn(Col2a));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Заборона_на_колонку_ховає_лише_її_таблиця_лишається_видимою()
    {
        var scope = Scope(Reader().Deny(ResourceKind.Column, Col1b));

        Assert.False(scope.CanReadColumn(Col1b));
        Assert.True(scope.CanReadColumn(Col1a));
        Assert.True(scope.CanReadTable(Table1));
        Assert.True(scope.CanReadTableOf(Col1b));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Заборона_на_аркуш_ховає_всі_його_таблиці_але_не_інший_аркуш()
    {
        var scope = Scope(Reader().Deny(ResourceKind.Sheet, SheetA));

        Assert.False(scope.CanReadTable(Table1));
        Assert.False(scope.CanReadTable(Table2));
        Assert.False(scope.CanReadColumn(Col2a));

        Assert.True(scope.CanReadTable(Table3));
        Assert.True(scope.CanReadColumn(Col3a));
    }

    /// <summary>Заборона виграє і в дрібнішого ГРАНТА — той самий порядок, що й на запис.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Заборона_на_таблицю_перемагає_грант_Manage_на_її_колонку()
    {
        var scope = Scope(Reader()
            .Deny(ResourceKind.Table, Table1)
            .Grant(ResourceKind.Column, Col1a, GrantLevel.Manage));

        Assert.False(scope.CanReadColumn(Col1a));
        Assert.False(scope.CanReadTable(Table1));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Без_гранта_на_проєкт_не_видно_нічого_навіть_із_грантом_на_таблицю()
    {
        var scope = Scope(new AccessBuilder().Grant(ResourceKind.Table, Table1, GrantLevel.Manage));

        Assert.False(scope.CanReadTable(Table1));
        Assert.False(scope.CanReadColumn(Col1a));
    }

    /// <summary>
    /// b25: «що сховано» і межі в періоді рахуються раз на екземпляр — документи переліку з однаковими наданнями ділять його.
    /// Мутація: прибрати <c>??=</c> чи пам'ять <c>InPeriod</c> → червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "b25-perf")]
    public void Сховане_й_межі_періоду_рахуються_раз_на_екземпляр()
    {
        var scope = Scope(Reader().Deny(ResourceKind.Column, Col1b).Deny(ResourceKind.Table, Table2));

        Assert.Same(scope.HiddenColumnIds(), scope.HiddenColumnIds());
        Assert.Same(scope.HiddenTableIds(), scope.HiddenTableIds());
        Assert.Same(scope.HiddenSheetIds(), scope.HiddenSheetIds());
        var period = new Ecr.Domain.ValueObjects.PeriodKey(202601);
        Assert.Same(scope.InPeriod(period), scope.InPeriod(period));
        Assert.NotSame(scope.InPeriod(period), scope.InPeriod(new Ecr.Domain.ValueObjects.PeriodKey(202602)));
        Assert.Equal(scope.HiddenColumnIds(), scope.InPeriod(period).HiddenColumnIds());
    }

    /// <summary>
    /// Адреса повідомлення валідації (таблиця + код колонки): заборонена
    /// колонка, заборонена таблиця й невідомий код — невидимі (S6).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Адреса_повідомлення_шанує_заборони_колонки_й_таблиці()
    {
        var scope = Scope(Reader().Deny(ResourceKind.Column, Col1b).Deny(ResourceKind.Table, Table2));

        Assert.True(scope.CanReadAt(Table1, null));
        Assert.True(scope.CanReadAt(Table1, "C301"));
        Assert.False(scope.CanReadAt(Table1, "C302"));
        Assert.False(scope.CanReadAt(Table1, "C999"));
        Assert.False(scope.CanReadAt(Table2, null));
        Assert.Equal([Table2], scope.HiddenTableIds());
        Assert.Equal([Col1b, Col2a], scope.HiddenColumnIds());
    }

    /// <summary>One closed table or column is enough: the sheet is seen, but not as a whole.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-approve-outdated")]
    public void A_sheet_with_something_closed_is_not_seen_as_a_whole()
    {
        var open = Scope(Reader());
        var sheet = Assert.IsType<int>(open.SheetDefIdOfTableCode(open.TableCodes().Order(StringComparer.Ordinal).First()));

        Assert.True(open.SeesWholeSheet(sheet));
        Assert.False(open.SeesWholeSheet(99_999));
        var withoutColumn = Scope(Reader().Deny(ResourceKind.Column, Col1b));
        Assert.Equal((true, false), (withoutColumn.CanReadSheet(sheet), withoutColumn.SeesWholeSheet(sheet)));
    }

    /// <summary>A column closed in January only: a change made in January, or in a month nobody knows, is not seen from November as a whole.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-approve-outdated")]
    public void A_change_of_another_month_is_seen_as_a_whole_only_when_that_month_is()
    {
        var january = PeriodKey.Create(2026, 1);
        var open = Reader().Build();
        AccessProfile ClosedInJanuary(string deny) => new()
        {
            CacheKey = open.CacheKey,
            UserId = open.UserId,
            SecurityStamp = open.SecurityStamp,
            Permissions = open.Permissions,
            Grants = open.Grants,
            Denies = open.Denies,
            RoleIds = open.RoleIds,
            OwnerScopedProjectIds = open.OwnerScopedProjectIds,
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [Project] = new ScopedProjectAccess(open.Grants, open.Denies, open.RoleIds, open.Permissions)
                {
                    Narrowed =
                    [
                        new NarrowedAccess(
                            null, january, january, new Dictionary<string, GrantLevel>(), new HashSet<string> { deny },
                            new HashSet<int>(), new HashSet<string>()),
                    ],
                },
            },
        };

        (bool Own, bool January, bool February, bool Unknown) Sees(AccessProfile profile)
        {
            var november = DocumentReadScope.For(profile, Project, Snapshot).InPeriod(PeriodKey.Create(2026, 11));
            return (november.SeesWholeSheet(SheetA), november.SeesWholeSheet(SheetA, january.Value), november.SeesWholeSheet(SheetA, 202602), november.SeesWholeSheet(SheetA, null));
        }

        Assert.Equal((true, true, true, true), Sees(open));
        Assert.Equal((true, false, true, false), Sees(ClosedInJanuary($"{ResourceKind.Column}:{Col1b}")));

        (bool Own, bool January, bool February) Reads(AccessProfile profile)
        {
            var november = DocumentReadScope.For(profile, Project, Snapshot).InPeriod(PeriodKey.Create(2026, 11));
            return (november.CanReadSheet(SheetA, null), november.CanReadSheet(SheetA, january.Value), november.CanReadSheet(SheetA, 202602));
        }

        Assert.Equal((true, true, true), Reads(open));
        Assert.Equal((true, false, true), Reads(ClosedInJanuary($"{ResourceKind.Sheet}:{SheetA}")));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Невідома_знімку_колонка_чи_таблиця_невидима()
    {
        var scope = Scope(Reader());

        Assert.False(scope.CanReadColumn(99_999));
        Assert.False(scope.CanReadTable(99_999));
        Assert.False(scope.CanReadTableOf(99_999));
    }

    /// <summary>
    /// Інтеграція читає без грантів (як і <c>CanReadDocumentAsync</c>), але
    /// заборона на таблицю діє і на неї.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Інтеграція_бачить_без_грантів_крім_забороненого()
    {
        var scope = DocumentReadScope.For(
            new AccessProfile
            {
                OwnerScopedProjectIds = new HashSet<int>(),
                CacheKey = "i", UserId = 1, SecurityStamp = "s",
                Permissions = new HashSet<string>(StringComparer.Ordinal),
                Grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal),
                Denies = new HashSet<string>(StringComparer.Ordinal) { $"{ResourceKind.Table}:{Table1}" },
                RoleIds = new HashSet<int>(),
                IsIntegrationWriter = true,
            },
            Project,
            Snapshot);

        Assert.False(scope.CanReadTable(Table1));
        Assert.True(scope.CanReadTable(Table2));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public void Аркуш_видимий_без_заборон_закритий_забороною_на_нього_чи_на_всі_його_таблиці()
    {
        Assert.All([SheetA, SheetB], s => Assert.True(Scope(Reader()).CanReadSheet(s)));
        Assert.All(["SA", "SB"], c => Assert.True(Scope(Reader()).CanReadSheetCode(c)));

        // Заборона на аркуш закриває його, сусідній лишається.
        var sheetDenied = Scope(Reader().Deny(ResourceKind.Sheet, SheetA));
        Assert.False(sheetDenied.CanReadSheet(SheetA));
        Assert.False(sheetDenied.CanReadSheetCode("SA"));
        Assert.True(sheetDenied.CanReadSheet(SheetB));

        // Заборонена одна таблиця з двох - аркуш лишається видимим (бачить іншу).
        Assert.True(Scope(Reader().Deny(ResourceKind.Table, Table1)).CanReadSheet(SheetA));

        // Заборонені всі таблиці аркуша - аркуша для питального немає.
        var allTables = Scope(Reader().Deny(ResourceKind.Table, Table1).Deny(ResourceKind.Table, Table2));
        Assert.False(allTables.CanReadSheet(SheetA));
        Assert.True(allTables.CanReadSheet(SheetB));

        // Невідомий знімку код - закритий.
        Assert.False(Scope(Reader()).CanReadSheetCode("NOPE"));
    }

    /// <summary>
    /// AC-2: код таблиці <c>T7_00</c> є у двох аркушах (S07_0_WATER_CONSOLIDATION і S07_WATER_REPORT, 16 версій live).
    /// Заборона на аркуш однієї з них закриває КОД цілком — чат, підсумок і згадки адресуються кодом.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутації: (1) резолв коду як «перша таблиця з кодом» (<c>TryAdd</c>) → червоніють асерти «false» про код;
    /// (2) <c>SheetDefIdOfTableCode</c> повертає перший аркуш неоднозначного коду → червоніє асерт <c>null</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    [Trait("Finding", "AC-2")]
    public void Неоднозначний_код_таблиці_закритий_коли_схована_бодай_одна_таблиця_з_ним()
    {
        var snapshot = BuildAmbiguous();
        var period = new PeriodKey(202601);

        var denied = DocumentReadScope.For(Reader().Deny(ResourceKind.Sheet, AmbSheetB).Build(), Project, snapshot);
        Assert.True(denied.KnowsTableCode(AmbCode));
        Assert.False(denied.CanReadTableCode(AmbCode));
        Assert.False(denied.CanReadTableCodeIn(AmbCode, period));
        Assert.Null(denied.SheetDefIdOfTableCode(AmbCode));
        Assert.False(denied.CanReadColumnCodeIn(AmbCode, AmbColumn, period));
        // Таблиця видимого аркуша за ІДЕНТИФІКАТОРОМ лишається видимою — закрито лише адресування кодом.
        Assert.True(denied.CanReadTable(AmbTableA));
        Assert.False(denied.CanReadTable(AmbTableB));

        // Заборона на аркуш з ПЕРШОЮ таблицею коду — так само (не залежить від порядку).
        var deniedFirst = DocumentReadScope.For(Reader().Deny(ResourceKind.Sheet, AmbSheetA).Build(), Project, snapshot);
        Assert.False(deniedFirst.CanReadTableCode(AmbCode));
        Assert.False(deniedFirst.CanReadTableCodeIn(AmbCode, period));
        Assert.False(deniedFirst.CanReadColumnCodeIn(AmbCode, AmbColumn, period));

        // Заборона лише на колонку однієї з таблиць — колонку за кодом закрито, таблиці — ні.
        var columnDenied = DocumentReadScope.For(Reader().Deny(ResourceKind.Column, AmbColB).Build(), Project, snapshot);
        Assert.True(columnDenied.CanReadTableCode(AmbCode));
        Assert.False(columnDenied.CanReadColumnCodeIn(AmbCode, AmbColumn, period));

        // Без заборон — код видимий, але аркуш неоднозначного коду не визначений (копії аркуша — 404 для всіх).
        var open = DocumentReadScope.For(Reader().Build(), Project, snapshot);
        Assert.True(open.CanReadTableCode(AmbCode));
        Assert.True(open.CanReadTableCodeIn(AmbCode, period));
        Assert.True(open.CanReadColumnCodeIn(AmbCode, AmbColumn, period));
        Assert.Null(open.SheetDefIdOfTableCode(AmbCode));
    }

    /// <summary>Регресія AC-2: унікальний код поводиться як раніше.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    [Trait("Finding", "AC-2")]
    public void Унікальний_код_таблиці_видимий_за_межами_її_аркуша()
    {
        var snapshot = BuildAmbiguous();
        var period = new PeriodKey(202601);

        var open = DocumentReadScope.For(Reader().Build(), Project, snapshot);
        Assert.True(open.CanReadTableCode(UniqueCode));
        Assert.True(open.CanReadTableCodeIn(UniqueCode, period));
        Assert.Equal(AmbSheetB, open.SheetDefIdOfTableCode(UniqueCode));
        Assert.True(open.CanReadColumnCodeIn(UniqueCode, UniqueColumn, period));

        var denied = DocumentReadScope.For(Reader().Deny(ResourceKind.Sheet, AmbSheetB).Build(), Project, snapshot);
        Assert.False(denied.CanReadTableCode(UniqueCode));
        Assert.False(denied.CanReadTableCodeIn(UniqueCode, period));
        Assert.Equal(AmbSheetB, denied.SheetDefIdOfTableCode(UniqueCode));
        Assert.False(denied.CanReadColumnCodeIn(UniqueCode, UniqueColumn, period));

        var otherDenied = DocumentReadScope.For(Reader().Deny(ResourceKind.Sheet, AmbSheetA).Build(), Project, snapshot);
        Assert.True(otherDenied.CanReadTableCode(UniqueCode));

        Assert.False(open.KnowsTableCode("T_NOPE"));
        Assert.False(open.CanReadTableCode("T_NOPE"));
        Assert.Null(open.SheetDefIdOfTableCode("T_NOPE"));
    }

    /// <summary>
    /// AC-2 (огляд RETURN): знімок-обʼєднання багатоверсійного проєкту (<c>ProjectReadSnapshots.Merge</c>: аркуші поточної
    /// версії першими, далі старих) несе ту саму таблицю кожної версії з РІЗНИМИ id. Це не неоднозначність: код
    /// резолвиться в таблицю поточної версії, як і до AC-2.
    /// The snapshot here does not say from which month each version stands. Where it does, a question about a month takes the table of the version of that
    /// month, and the current version answers only a question without a month: <see cref="CodesOfEachMonthTests"/>.
    /// </summary>
    /// <remarks>⛔ Мутація «групування за id, а не за кодом аркуша» → червоніють асерти про поточну версію.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    [Trait("Finding", "AC-2")]
    public void Та_сама_таблиця_в_кількох_версіях_проєкту_не_неоднозначна()
    {
        var current = Sheet(VerSheetCurrent, "WATER");
        var old = Sheet(VerSheetOld, "WATER");
        var columns = new Dictionary<int, ColumnDef>();
        var currentTable = CodedTable(VerTableCurrent, VerSheetCurrent, VerCode, columns, VerColOld, VerColumnOld);
        var newColumn = new ColumnDef(VerTableCurrent, EcrCode.Create(VerColumnNew), Text("C"), VerColNew, CellDataType.Decimal);
        SetId(newColumn, VerColNew);
        currentTable.AddColumn(newColumn);
        columns[VerColNew] = newColumn;
        current.AddTable(currentTable);
        old.AddTable(CodedTable(VerTableOld, VerSheetOld, VerCode, columns, VerColOldV1, VerColumnOld));
        var merged = new TemplateVersionSnapshot(1, 0, [current, old], columns, new Dictionary<(int, string), RowDef>());
        var period = new PeriodKey(202601);

        // Правило, що ключується id СТАРОЇ версії (заборона на її таблицю), не закриває код поточної.
        var scope = DocumentReadScope.For(Reader().Deny(ResourceKind.Table, VerTableOld).Build(), Project, merged);

        Assert.Equal(VerSheetCurrent, scope.SheetDefIdOfTableCode(VerCode));
        Assert.True(scope.CanReadTableCode(VerCode));
        Assert.True(scope.CanReadTableCodeIn(VerCode, period));
        Assert.True(scope.CanReadColumnCodeIn(VerCode, VerColumnOld, period));

        // Колонка лише в поточній версії — видима без заборон (група за id вимагала б її і в старій таблиці).
        var open = DocumentReadScope.For(Reader().Build(), Project, merged);
        Assert.True(open.CanReadColumnCodeIn(VerCode, VerColumnNew, period));
        Assert.Equal(VerSheetCurrent, open.SheetDefIdOfTableCode(VerCode));

        // Заборона на таблицю ПОТОЧНОЇ версії - як і раніше, закриває.
        var deniedCurrent = DocumentReadScope.For(Reader().Deny(ResourceKind.Table, VerTableCurrent).Build(), Project, merged);
        Assert.False(deniedCurrent.CanReadTableCode(VerCode));
    }

    private const int VerSheetCurrent = 501;
    private const int VerSheetOld = 502;
    private const int VerTableCurrent = 511;
    private const int VerTableOld = 512;
    private const int VerColOld = 521;
    private const int VerColNew = 522;
    private const int VerColOldV1 = 523;
    private const string VerCode = "T9_00";
    private const string VerColumnOld = "C_OLD";
    private const string VerColumnNew = "C_NEW";

    private const int AmbSheetA = 401;
    private const int AmbSheetB = 402;
    private const int AmbTableA = 411;
    private const int AmbTableB = 412;
    private const int AmbTableU = 413;
    private const int AmbColA = 421;
    private const int AmbColB = 422;
    private const int AmbColU = 423;
    private const string AmbCode = "T7_00";
    private const string AmbColumn = "C_V";
    private const string UniqueCode = "T7_01";
    private const string UniqueColumn = "C_U";

    private static TemplateVersionSnapshot BuildAmbiguous()
    {
        var sheetA = Sheet(AmbSheetA, "07_0_WATER_CONSOLIDATION");
        var sheetB = Sheet(AmbSheetB, "07_WATER_REPORT");
        var columns = new Dictionary<int, ColumnDef>();

        sheetA.AddTable(CodedTable(AmbTableA, AmbSheetA, AmbCode, columns, AmbColA, AmbColumn));
        sheetB.AddTable(CodedTable(AmbTableB, AmbSheetB, AmbCode, columns, AmbColB, AmbColumn));
        sheetB.AddTable(CodedTable(AmbTableU, AmbSheetB, UniqueCode, columns, AmbColU, UniqueColumn));

        return new TemplateVersionSnapshot(1, 0, [sheetA, sheetB], columns, new Dictionary<(int, string), RowDef>());
    }

    private static TableDef CodedTable(
        int id, int sheetId, string code, Dictionary<int, ColumnDef> index, int columnId, string columnCode)
    {
        var table = new TableDef(sheetId, EcrCode.Create(code), Text("T"), id, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, id);
        var column = new ColumnDef(id, EcrCode.Create(columnCode), Text("C"), columnId, CellDataType.Decimal);
        SetId(column, columnId);
        table.AddColumn(column);
        index[columnId] = column;
        return table;
    }

    private static AccessBuilder Reader()
        => new AccessBuilder().Grant(ResourceKind.Project, Project, GrantLevel.Read);

    private static DocumentReadScope Scope(AccessBuilder builder)
        => DocumentReadScope.For(builder.Build(), Project, Snapshot);

    private static TemplateVersionSnapshot Build()
    {
        var sheetA = Sheet(SheetA, "A");
        var sheetB = Sheet(SheetB, "B");
        var columns = new Dictionary<int, ColumnDef>();

        sheetA.AddTable(Table(Table1, SheetA, columns, Col1a, Col1b));
        sheetA.AddTable(Table(Table2, SheetA, columns, Col2a));
        sheetB.AddTable(Table(Table3, SheetB, columns, Col3a));

        return new TemplateVersionSnapshot(1, 0, [sheetA, sheetB], columns, new Dictionary<(int, string), RowDef>());
    }

    private static SheetDef Sheet(int id, string code)
    {
        var sheet = new SheetDef(1, EcrCode.Create("S" + code), Text(code), id);
        SetId(sheet, id);
        return sheet;
    }

    private static TableDef Table(int id, int sheetId, Dictionary<int, ColumnDef> index, params int[] columnIds)
    {
        var table = new TableDef(
            sheetId, EcrCode.Create("T" + id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            Text("T"), id, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(table, id);

        foreach (var columnId in columnIds)
        {
            var column = new ColumnDef(
                id, EcrCode.Create("C" + columnId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Text("C"), columnId, CellDataType.Decimal);
            SetId(column, columnId);
            table.AddColumn(column);
            index[columnId] = column;
        }

        return table;
    }

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T e, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(e, id);
}
