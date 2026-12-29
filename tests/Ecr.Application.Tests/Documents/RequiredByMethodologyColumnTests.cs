// tests/Ecr.Application.Tests/Documents/RequiredByMethodologyColumnTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// <c>ColumnDto.IsRequiredByMethodology</c> — сигнал НА СІТЦІ, ДО спроби
/// зберегти, що колонка є обов'язковим входом чинної методології (директива
/// «правила методологій на сторінці»). До цього поля не існувало взагалі:
/// оператор дізнавався про вимогу лише ПІСЛЯ відхиленого `PATCH /cells`
/// (`PatchCellsHandler.EnforceRequiredInputsAsync`, `ECR-CALC-0437`).
/// </summary>
public sealed class RequiredByMethodologyColumnTests
{
    private const long Document = 700;
    private const long TableInstance = 500;
    private const int Period = 202601;
    private const int VolumeId = 11;
    private const int CategoryId = 12;
    private const int MethodologyId = 100;
    private static readonly string[] Asked1 = { "KIND:Info" };
    private static readonly string[] Asked2 = { "QTY_M06:Warning", "FLOW_M04:Warning" };
    private static readonly string[] Asked3 = { "KIND:Warning" };
    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();

    public RequiredByMethodologyColumnTests()
    {
        var volume = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Volume"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Volume" }), 1, CellDataType.Decimal);
        SetId(volume, VolumeId);

        var category = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Category"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Category" }), 2, CellDataType.String);
        SetId(category, CategoryId);

        var sheet = new SheetDef(2, EcrCode.Create("Water"), Text("Water"), 1);
        var table = new TableDef(1, EcrCode.Create("Main"), Text("Main"), 1,
                                 TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        SetId(table, 3);
        table.AddColumn(volume);
        table.AddColumn(category);
        sheet.AddTable(table);

        _rows.ResolveTableInstanceAsync(TableInstance, Arg.Any<CancellationToken>())
             .Returns(new TableInstanceRef(TableInstance, Document, 3, 2, Period));
        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(2, 0, [sheet],
                new Dictionary<int, ColumnDef> { [VolumeId] = volume, [CategoryId] = category },
                new Dictionary<(int, string), RowDef>()));
        _rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, long>());
        _rows.GetRowVersionsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, string>());
        _rows.GetOrphanFlagsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<long, bool>());
        _cells.ReadSliceAsync(TableInstance, Arg.Any<CancellationToken>()).Returns([]);
        _cells.ReadSliceAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns([]);

        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Allow());
        _access.CanEditSliceAsync(Arg.Any<AccessProfile>(), TableInstance, Arg.Any<CancellationToken>())
               .Returns(new Dictionary<CellAddress, EditDecision>());
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(async _ => ReadScopes.Everything(await _metadata.GetAsync(2, CancellationToken.None)));

        _periods.FindPeriodBoundsAsync(Document, Period, Arg.Any<CancellationToken>())
                .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
    }

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T entity, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static IUnitCatalog Units()
    {
        var catalogue = Substitute.For<IUnitCatalog>();
        catalogue.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        return catalogue;
    }

    /// <summary>Порожній каталог стилів (директива registry-lookup / cell-style, PR B2) — не предмет цих тестів.</summary>
    private static IStyleCatalog Styles()
    {
        var catalogue = Substitute.For<IStyleCatalog>();
        catalogue.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, StyleDef>());
        return catalogue;
    }

    private static AccessProfile Profile() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p", UserId = 9, SecurityStamp = "s",
        Permissions = new HashSet<string>(StringComparer.Ordinal) { "Document.View" },
        Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(), RoleIds = new HashSet<int>(),
    };

    private GetTableSliceHandler Handler()
        => new(_rows, _cells, _metadata, Units(), _access, _methodologies, _periods, Styles());

    /// <summary>Методологія, чинна для таблиці, з обов'язковим входом <c>Category</c>.</summary>
    /// <param name="withRule">
    /// Версія без жодного правила прив'язки ніколи не входить у gate
    /// `PatchCellsHandler.ResolveApplicableAsync` — тест
    /// <see cref="Методологія_без_правила_прив_язки_не_позначає_колонку"/>
    /// перевіряє, що позначка на сітці не бреше про це.
    /// </param>
    /// <param name="engine">Рушій версії (P-1124-1: версія-скрипт без правил позначає колонку).</param>
    private void WithMethodology(bool withRule = true, MethodologyEngine engine = MethodologyEngine.Formulas)
    {
        var version = new MethodologyVersion(MethodologyId, "1.0", CalculationLevel.Configuration, 1, Now, engine);
        var rules = withRule
            ? (IReadOnlyList<MethodologyRule>)[version.AddRule(EcrCode.Create("all"), "{}", 100)]
            : [];
        var requiredInput = version.AddRequiredInput(CategoryId, RequiredInputSeverity.Block, hint: null);
        version.Publish(publishedByUserId: 2, "тестова публікація", new DateOnly(2026, 1, 1), testsPassed: true, Now);

        _methodologies.GetMethodologyIdsBoundToTableAsync(3, Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<int>>([MethodologyId]));
        _methodologies.GetPublishedVersionsAsync(MethodologyId, Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<MethodologyVersion>>([version]));
        _methodologies.GetRulesAsync(version.Id, Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult(rules));
        _methodologies.GetRequiredInputsAsync(version.Id, Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<MethodologyRequiredInput>>([requiredInput]));

        var methodology = new Methodology(EcrCode.Create("ECW_TEST"), Text("Test"));
        SetId(methodology, MethodologyId);
        methodology.AddVersion(version);
        _methodologies.FindByVersionAsync(version.Id, Arg.Any<CancellationToken>()).Returns(methodology);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "MethodologyRequiredInput")]
    public async Task Версія_скрипт_без_правил_позначає_обовязкову_колонку_P_1124_1()
    {
        // ✎ P-1124-1: версія-скрипт правил відбору не має (рядки вибирає скрипт) — gate перевіряє її вимоги на
        // кожному рядку, тож зірочка в заголовку чесна. Мутація: прибрати IsScriptVersionAsync — колонка без позначки.
        WithMethodology(withRule: false, engine: MethodologyEngine.Script);

        var slice = await Handler().HandleAsync(Document, TableInstance, Profile(), "en", CancellationToken.None);

        Assert.True(slice.Columns.Single(c => c.Code == "Category").IsRequiredByMethodology);
        Assert.False(slice.Columns.Single(c => c.Code == "Volume").IsRequiredByMethodology);
    }

    /// <summary>
    /// ✎ D-577 (інспектор комірки): «Read by» — методологія, що вимагає колонку (обов'язковий вхід), «Calculated by» —
    /// прив'язка колонки-виходу з кодом кроку. Рівень колонки, з прив'язок і чинної версії — без трасування.
    /// </summary>
    /// <remarks>
    /// Мутація (локально): у <c>GetTableSliceHandler.ColumnMethodologiesAsync</c> повертати порожні словники — тест червоніє.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "D-577")]
    public async Task D577_колонка_знає_хто_її_читає_і_хто_пише()
    {
        WithMethodology();
        _methodologies.GetVersionLabelsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                      .Returns(ci => Task.FromResult<IReadOnlyDictionary<int, MethodologyVersionLabel>>(
                          ((IReadOnlyCollection<int>)ci[0]).ToDictionary(
                              id => id, id => new MethodologyVersionLabel(id, "ECW_TEST", "1.0", Text("Water emissions")))));
        _methodologies.GetColumnBindingsOfTableAsync(3, Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<ColumnBindingInfo>>(
                          [new ColumnBindingInfo(MethodologyId, "ECW_TEST", Text("Water emissions"), VolumeId, "E_CO2")]));

        var slice = await Handler().HandleAsync(Document, TableInstance, Profile(), "en", CancellationToken.None);

        var reader = Assert.Single(slice.Columns.Single(c => c.Code == "Category").ReadBy!);
        Assert.Equal(new ColumnMethodologyDto("ECW_TEST", "Water emissions", null, true), reader);
        var writer = Assert.Single(slice.Columns.Single(c => c.Code == "Volume").CalculatedBy!);
        Assert.Equal(new ColumnMethodologyDto("ECW_TEST", "Water emissions", "E_CO2", false), writer);
        Assert.Null(slice.Columns.Single(c => c.Code == "Volume").ReadBy);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Обовязковий_вхід_чинної_методології_позначає_колонку()
    {
        WithMethodology();

        var slice = await Handler().HandleAsync(Document, TableInstance, Profile(), "en", CancellationToken.None);

        var category = slice.Columns.Single(c => c.Code == "Category");
        var volume = slice.Columns.Single(c => c.Code == "Volume");

        Assert.True(category.IsRequiredByMethodology);
        Assert.False(volume.IsRequiredByMethodology);

        // ⚠ Вісь `IsRequired` (загальна обов'язковість) не зачеплена: колонки
        // з методологічною вимогою можуть не бути `ColumnDef.IsRequired`.
        Assert.False(category.IsRequired);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "C1")]
    public async Task Вхід_із_колонкою_версії_джерела_позначає_колонку_клон_версії_за_шляхом()
    {
        // C1: вимога ключується Id 12 (версія-джерело), колонка Category документа на клоні має Id 13.
        const int CloneCategoryId = 13;
        WithMethodology();

        var volume = new ColumnDef(
            3, EcrCode.Create("Volume"), Text("Volume"), 1, CellDataType.Decimal);
        SetId(volume, VolumeId);
        var category = new ColumnDef(
            3, EcrCode.Create("Category"), Text("Category"), 2, CellDataType.String);
        SetId(category, CloneCategoryId);
        var sheet = new SheetDef(2, EcrCode.Create("Water"), Text("Water"), 1);
        var table = new TableDef(1, EcrCode.Create("Main"), Text("Main"), 1,
                                 TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        SetId(table, 3);
        table.AddColumn(volume);
        table.AddColumn(category);
        sheet.AddTable(table);
        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(2, 0, [sheet],
                new Dictionary<int, ColumnDef> { [VolumeId] = volume, [CloneCategoryId] = category },
                new Dictionary<(int, string), RowDef>()));

        var mapper = Substitute.For<IColumnPathMapper>();
        mapper.MapToVersionAsync(Arg.Any<IReadOnlyCollection<int>>(), 2, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int> { [CategoryId] = CloneCategoryId });

        var handler = new GetTableSliceHandler(
            _rows, _cells, _metadata, Units(), _access, _methodologies, _periods, Styles(), columnMapper: mapper);
        var slice = await handler.HandleAsync(Document, TableInstance, Profile(), "en", CancellationToken.None);

        Assert.True(slice.Columns.Single(c => c.Code == "Category").IsRequiredByMethodology);
        Assert.False(slice.Columns.Single(c => c.Code == "Volume").IsRequiredByMethodology);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Без_привязаної_методології_жодна_колонка_не_позначена()
    {
        // ⚠ Фікстура вже підставляє порожній `GetMethodologyIdsBoundToTableAsync`
        // за замовчуванням (NSubstitute) — жоден метод крім нього не має
        // бути викликаний, інакше fast-path зламано.
        _methodologies.GetMethodologyIdsBoundToTableAsync(3, Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<int>>([]));

        var slice = await Handler().HandleAsync(Document, TableInstance, Profile(), "en", CancellationToken.None);

        Assert.All(slice.Columns, c => Assert.False(c.IsRequiredByMethodology));
        await _methodologies.DidNotReceive().GetPublishedVersionsAsync(
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Методологія_без_правила_прив_язки_не_позначає_колонку()
    {
        // ⛔ Версія з обов'язковим входом, але БЕЗ жодного правила прив'язки,
        // ніколи не проходить `PatchCellsHandler.ResolveApplicableAsync`
        // (`rules.Count == 0` → методологія пропускається цілком) — тобто
        // вимога, яку вона нібито несе, НІКОЛИ не enforced на записі. Зірочка
        // тут була б брехнею.
        WithMethodology(withRule: false);

        var slice = await Handler().HandleAsync(Document, TableInstance, Profile(), "en", CancellationToken.None);

        Assert.All(slice.Columns, c => Assert.False(c.IsRequiredByMethodology));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Без_відомих_меж_періоду_сітка_читається_без_позначки()
    {
        WithMethodology();
        _periods.FindPeriodBoundsAsync(Document, Period, Arg.Any<CancellationToken>())
                .Returns((PeriodBounds?)null);

        var slice = await Handler().HandleAsync(Document, TableInstance, Profile(), "en", CancellationToken.None);

        // ⚠ Немає меж періоду — не привід відмовити в читанні сітки: лише
        // позначка методології лишається відсутньою.
        Assert.All(slice.Columns, c => Assert.False(c.IsRequiredByMethodology));
    }

    /// <summary>
    /// F245: period 2 of a project of quarters is April-June, cut by the dates of the project. The empty inputs a row is asked for are those of
    /// its own months - when a document is opened, checked and submitted - and never the column of February.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "F245")]
    [InlineData(6, new[] { "KIND:Error", "QTY_M05:Warning", "QTY_M06:Warning" })]
    [InlineData(5, new[] { "KIND:Error", "QTY_M05:Warning" })]
    public async Task The_second_quarter_asks_for_the_columns_of_April_to_June(int lastMonth, string[] expected)
    {
        var quarter = Quarter(lastMonth, new("KIND", false), new("QTY", false));

        Assert.All(await quarter.AskedAsync((Qty(4), 12m)), asked => Assert.Equal(expected, asked));
    }

    /// <summary>F245: a value in the column of February is no data of April-June: the row of the quarter is not refused for its other inputs.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "F245")]
    public async Task A_value_of_February_is_no_data_of_the_second_quarter()
    {
        var quarter = Quarter(6, new("KIND", false), new("QTY", false));

        Assert.All(await quarter.AskedAsync((Qty(2), 12m)), asked => Assert.Equal(Asked1, asked));
    }

    /// <summary>
    /// F245: an input that a script reads in a branch only is asked in each month of the quarter by the condition of that month: April takes the
    /// branch, May does not, and June has no value to decide it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "F245")]
    public async Task A_branch_of_the_second_quarter_is_decided_month_by_month()
    {
        var quarter = Quarter(6, new("QTY", false), new("FLOW", true));

        Assert.All(
            await quarter.AskedAsync((Qty(4), 12m), (Qty(5), 5m)),
            asked => Assert.Equal(Asked2, asked));
    }

    /// <summary>
    /// F245: one column of the whole quarter, read in a branch that its months decide differently: nobody can say that the row needs it, so it is
    /// asked for without a refusal.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Finding", "F245")]
    public async Task A_branch_that_the_months_of_the_quarter_decide_differently_does_not_refuse()
    {
        var quarter = Quarter(6, new("QTY", false), new("KIND", true));

        Assert.All(
            await quarter.AskedAsync((Qty(4), 12m), (Qty(5), 5m), (Qty(6), 5m)),
            asked => Assert.Equal(Asked3, asked));
    }

    private const int SecondQuarterKey = 202602;

    private static int Qty(int month) => 20 + month;

    /// <summary>A script that reads the fields; a conditional one only where <c>QTY</c> is above 10.</summary>
    private static QuarterWorld Quarter(int lastMonth, params ReadField[] reads)
    {
        var table = new TableDef(1, EcrCode.Create("Main"), Text("Main"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        SetId(table, 3);
        void Add(int id, string code, byte? month)
        {
            var column = new ColumnDef(3, EcrCode.Create(code), Text(code), id, CellDataType.Decimal);
            SetId(column, id);
            if (month is { } number)
            {
                column.SetMonth(true, number);
            }

            table.AddColumn(column);
        }

        Add(20, "KIND", null);
        foreach (var month in new byte[] { 2, 4, 5, 6 })
        {
            Add(Qty(month), $"QTY_M{month:00}", month);
            Add(30 + month, $"FLOW_M{month:00}", month);
        }

        var version = new MethodologyVersion(MethodologyId, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        IReadOnlyList<MethodologyRule> rules = [version.AddRule(EcrCode.Create("all"), "{}", 100)];
        version.Publish(publishedByUserId: 2, "quarter", new DateOnly(2026, 1, 1), testsPassed: true, Now);

        var branch = reads.FirstOrDefault(r => r.InBranch)?.Code;
        var guards = branch is null
            ? null
            : Ecr.Scripting.ScriptBranchGuards.Of(
                Ecr.Scripting.ScriptCompiler.Compile(
                    $"rows from Main;\noutput O : t = row.QTY > 10 ? row.{branch} : 0;\n",
                    new Ecr.Scripting.ScriptCompileOptions(NumericMode.Strict, false)).Script!,
                null);

        var store = Substitute.For<IMethodologyStore>();
        store.GetMethodologyIdsBoundToTableAsync(3, Arg.Any<CancellationToken>()).Returns(new List<int> { MethodologyId });
        store.GetMethodologyIdsBoundPerTableAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<int, IReadOnlyList<int>> { [3] = [MethodologyId] });
        store.GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<MethodologyVersion> { version });
        store.GetRulesOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(rules);
        store.GetRequiredInputsOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<MethodologyRequiredInput>());
        store.GetReadFieldsOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(reads
                 .Select(r => new MethodologyReadFieldInfo(version.Id, r.Code, false, r.InBranch, r.InBranch ? guards!.Fields[r.Code] : null))
                 .Prepend(new MethodologyReadFieldInfo(version.Id, "", false, true, guards?.Conditions))
                 .ToList());
        store.GetVersionLabelsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<int, MethodologyVersionLabel> { [version.Id] = new(version.Id, "QUARTER_TEST", "1.0") });

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(Document, SecondQuarterKey, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 4, 1), new DateOnly(2026, lastMonth, 1).AddMonths(1).AddDays(-1)));

        return new QuarterWorld(new Ecr.Application.Documents.RequiredInputs.RequiredInputsScanner(store, periods), table);
    }

    private sealed record ReadField(string Code, bool InBranch);

    private sealed record QuarterWorld(Ecr.Application.Documents.RequiredInputs.RequiredInputsScanner Scanner, TableDef Table)
    {
        /// <summary>What the row is asked for, as <c>column:severity</c>: the way of a document that is opened, then the way of a check and a submission.</summary>
        public async Task<IReadOnlyList<string[]>> AskedAsync(params (int ColumnDefId, decimal Value)[] filled)
        {
            var one = await Scanner.PlanAsync(Document, SecondQuarterKey, 2, Table, CancellationToken.None);
            var many = await Scanner.PlanManyAsync(Document, SecondQuarterKey, 2, [(Table, null)], CancellationToken.None);
            CellRecord[] cells =
            [
                .. filled.Select(f => new CellRecord(
                    new CellAddress(new PeriodKey(SecondQuarterKey), 1, f.ColumnDefId), 3, new CellValueData { ValueNumeric = f.Value })),
            ];
            string[] Asked(Ecr.Application.Documents.RequiredInputs.RequiredInputPlan plan)
                =>
                [
                    .. Ecr.Application.Documents.RequiredInputs.RequiredInputsScanner
                        .Scan(plan, Table, Table.Columns.ToDictionary(c => c.Id), cells, new Dictionary<string, long> { ["R1"] = 1 }, "en")
                        .Select(m => $"{m.ColumnCode}:{m.Severity}"),
                ];

            return [Asked(one!), Asked(many[(3, null)])];
        }
    }
}
