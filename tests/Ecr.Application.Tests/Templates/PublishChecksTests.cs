using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Parsing;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// Перевірки публікації (<c>02b</c> §12) — на <see cref="PublishChecks"/> напряму.
/// </summary>
/// <remarks>
/// ⛔ Файл замінив <c>PublishTemplateVersionTests</c> (директива №09 §8.2).
/// Той викликав ОБРОБНИК, а обробникові потрібні десять портів, тож усі десять
/// стояли моками — включно зі сховищем структури. Мок сховища віддавав граф
/// <c>Sheets → Tables → Columns</c>, зібраний рефлексією в пам'яті, тобто
/// перевірка тримала власну відповідь на питання «як виглядає версія, що
/// публікується». Саме на цій відмінності між моком і реалізацією колись і
/// стояв дефект (`A7 §4.3`): версія з незакритою дужкою публікувалася
/// кодом `204`, а всі одинадцять тестів були зелені.
///
/// ⛔ Один із них був самопідтвердним до кінця: «публікація зберігає розкриті
/// діапазони» рахувала очікуваний перелік <c>RangeExpander</c>'ом у самому
/// тесті й порівнювала його з ним же. Тут той самий факт доводиться
/// <see cref="PublishChecks.Dependencies"/> — тобто тим кодом, який справді
/// наповнює <c>cfg.FormulaDependency</c>.
///
/// ⚠ Поведінку ОБРОБНИКА (стан версії, аудит, транзакція, скидання кешу,
/// відповідь сервера) доводять наскрізні сценарії <c>S-08</c> і <c>S-09</c>
/// (<c>tests/Ecr.Scenarios.Tests/StructureScenarios.cs</c>) на живій базі й
/// живому HTTP. Повторювати їх тут моками означало б займати місце перевірки,
/// яку через них ніхто не напише.
///
/// ⚠ Жодного мока в цьому файлі немає ЗОВСІМ: <see cref="PublishChecks"/> —
/// чиста функція над структурою, а рушій береться справжній
/// (<see cref="RealFormulaEngine"/> — бойовий <c>FormulaEngine</c> із
/// справжніми парсером, обхідником AST і топологічним сортувальником).
/// Тому цикл тут — справжній цикл, а не <c>OrderingResult</c>, підсунутий
/// заглушкою.
/// </remarks>
public sealed class PublishChecksTests
{
    /// <summary>Розмірність «маса»; номери збігаються з <c>uom.Dimension</c> у seed.</summary>
    private const byte Mass = 1;

    /// <summary>Розмірність «об'єм».</summary>
    private const byte Volume = 2;

    private const int KilogramUnit = 1;
    private const int CubicMetreUnit = 2;
    private const int TonneUnit = 8;

    private readonly RealFormulaEngine _engine = new();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Версія_зі_структурою_і_без_формул_не_дає_жодного_зауваження()
    {
        // ⚠ Мінімальна структура БЕЗ формул відрізняє «версія коректна» від
        // «версії немає»: до появи `CheckStructure` (`S-09`) порожня версія
        // теж не давала зауважень — і публікувалася.
        var fixture = Structure();

        Assert.Empty(Run(fixture.Version));
        Assert.Empty(PublishChecks.CheckStructure(fixture.Version));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Версія_без_жодного_аркуша_відхиляється_із_ECR_TMPL_0422()
    {
        // ⛔ Саме цей стан публікувався кодом `204`, виміряно живим прогоном
        // (директива №09 §6.5, `S-09`). Ні `TemplateVersion.Publish` (лише
        // перемикає стан, ФВ-2.9), ні сервер цієї перевірки не мали.
        var version = new TemplateBuilder { TemplateVersionId = 1 }.Version();

        var diagnostic = Assert.Single(PublishChecks.CheckStructure(version));
        Assert.Equal("ECR-TMPL-0422", diagnostic.Code);

        // ⚠ Перевірки виразів мовчать: формул немає, звітувати нема про що.
        // Без `CheckStructure` мовчали б ОБИДВІ — і публікація проходила б.
        Assert.Empty(Run(version));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Колонка_Calculated_без_прив_язки_публікацію_НЕ_блокує()
    {
        // ⛔ Це твердження ЗМІНЕНО, і причина важливіша за саму зміну. Спершу
        // перевірка вимагала джерело від БУДЬ-ЯКОЇ обчислюваної колонки, і
        // `Calculated` без прив'язки публікацію відхиляла. Це виявилося
        // занадто суворо: джерело `Calculated`-колонки живе ПОЗА версією
        // шаблону (`cfg.CalculationBinding`), і заводить його ІНША людина —
        // методолог — уже після публікації, бо доти методологію немає до чого
        // прив'язувати.
        //
        // ⚠ Знайдено падінням, а не міркуванням:
        // `CalculationOrchestratorConcurrencyScenarios` заводить дві
        // `Calculated`-колонки, публікує версію й лише потім створює
        // методології та прив'язує їх. Це штатний порядок ролей, і перевірка
        // його забороняла.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        builder.Column(table, "Jan", isMonthColumn: true);
        builder.Column(table, "Emission", CellDataType.Calculated);
        builder.Row(table, "7001001", 1);

        var version = builder.Version();

        Assert.Empty(Run(version));
        Assert.Empty(PublishChecks.CheckRules(version));

        // ⚠ Ціна цього рішення названа прямо: така колонка в опублікованій
        // формі лишається порожньою клітинкою, яку оператор не має права
        // заповнити. Ловити це має інша перевірка — не на публікації
        // структури, а там, де вже видно ОБИДВІ половини конфігурації.
        //
        // ⛔ Ця перевірка тепер існує —
        // `ConsistencyCheckJob.UnboundCalculatedColumnsAsync`, знахідка
        // `UNBOUND_CALCULATED_COLUMN` (доводять
        // `ConsistencyCheckJobDetectionTests.Виявляє_колонку_Calculated_без_жодної_прив_язки`
        // і парний до нього). ЦЕЙ тест лишається сторожем протилежного боку:
        // він доводить, що вона не заповзла назад у публікацію структури, бо
        // саме там вона вже одного разу зламала штатний порядок ролей (`#276`
        // → `#284`).
        Assert.Empty(PublishChecks.CheckStructure(version));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Прив_язка_методології_на_колонку_Formula_знімає_зауваження()
    {
        // ⚠ Друга половина, без якої перша нічого не означає: перевірка не
        // забороняє тип колонки, вона вимагає ДЖЕРЕЛО — і приймає джерело
        // будь-якого з двох видів. Прив'язка методології на `Formula`-колонку
        // законна (значення пише методологія), і зауваження має зникнути.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        builder.Column(table, "Jan", isMonthColumn: true);
        var bound = builder.Column(table, "Total", CellDataType.Formula);
        builder.Row(table, "7001001", 1);

        var version = builder.Version();

        Assert.Empty(PublishChecks.CheckStructure(version, new HashSet<int> { bound.Id }));

        // ⛔ І та сама версія з прив'язкою на ІНШУ колонку лишається
        // відхиленою: інакше тест був би зеленим і від «будь-яка прив'язка в
        // версії пробачає будь-яку колонку».
        Assert.Single(PublishChecks.CheckStructure(version, new HashSet<int> { bound.Id + 1000 }));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Колонка_Formula_без_формули_шаблону_відхиляє_публікацію()
    {
        // ⚠ Той самий дефект з іншого боку: для типу `Formula` джерелом є
        // формула шаблону, і її відсутність так само лишає оператора з
        // порожньою клітинкою, якої не можна заповнити.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        var jan = builder.Column(table, "Jan", isMonthColumn: true);
        var total = builder.Column(table, "Total", CellDataType.Formula);
        builder.Row(table, "7001001", 1);

        var version = builder.Version();

        var diagnostic = Assert.Single(PublishChecks.CheckStructure(version));
        Assert.Equal("ECR-TMPL-4226", diagnostic.Code);
        Assert.Contains("Total", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("err.ECR-TMPL-4226.calculatedWithoutSource", diagnostic.MessageKey);
        Assert.Equal("Total", diagnostic.MessageParams!["columnCode"]);

        // Формула на цю ж колонку знімає зауваження — і це доводить, що
        // перевірка дивиться саме на джерело, а не на тип колонки.
        builder.Formula(table, "SUM([Jan])", column: total);

        Assert.Empty(PublishChecks.CheckStructure(version));

        // ⚠ `jan` лишається звичайною колонкою: якби перевірка вимагала
        // джерело від УСІХ колонок, зауваження було б і тут.
        Assert.False(jan.IsComputed);
    }

    /// <summary>
    /// A formula of a row fills its own row only. The column has its numbers without a formula of its own only when every row of data has one, and
    /// never in a table where people add rows.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "row-formula-readers")]
    [InlineData(TableRowMode.Fixed, 1, false)]
    [InlineData(TableRowMode.Fixed, 21, true)]
    [InlineData(TableRowMode.Dynamic, 21, false)]
    [InlineData(TableRowMode.Mixed, 21, false)]
    public void A_formula_column_beside_ordinary_rows_needs_a_formula_in_every_row(TableRowMode mode, int rowsWithFormula, bool published)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var table = builder.Table(builder.Sheet("Water"), "Main", mode);
        builder.Column(table, "Sum", CellDataType.Formula);
        builder.Row(table, "HEAD", 1, RowKind.Header);
        var rows = new List<RowDef> { builder.Row(table, "TOTAL", 2) };
        rows.AddRange(Enumerable.Range(1, 20).Select(i => builder.Row(table, $"R{i}", i + 2)));
        foreach (var row in rows.Take(rowsWithFormula))
        {
            builder.Formula(table, "1", FormulaScope.Row, row: row);
        }

        var found = PublishChecks.CheckStructure(builder.Version()).Count(d => d.Code == ExpressionErrors.CalculatedWithoutSource);

        Assert.Equal(published ? 0 : 1, found);
    }

    /// <summary>The only row of the table has a formula, so the column has a value in every row: the version can be published.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "row-formula-readers")]
    [InlineData(FormulaScope.Cell)]
    [InlineData(FormulaScope.Row)]
    public void A_formula_column_written_by_a_formula_of_a_cell_or_of_a_row_can_be_published(FormulaScope scope)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var table = builder.Table(builder.Sheet("Water"), "Main");
        var total = builder.Column(table, "Total", CellDataType.Formula);
        var row = builder.Row(table, "TOTAL", 1);
        builder.Formula(table, "1", scope, scope == FormulaScope.Cell ? total : null, row);

        Assert.Empty(PublishChecks.CheckStructure(builder.Version()));
    }

    /// <remarks>
    /// ⛔ FP-5 (прохід «від першого обличчя» 2026-10-11): приймач Rollup мусить бути <c>Formula</c>
    /// (D-230), а публікація вимагала для <c>Formula</c> формулу шаблону — приймач не мав ні її, ні
    /// прив'язки, і єдиним обходом була фіктивна формула <c>0</c>. Приймач активного Rollup — теж
    /// джерело значення.
    /// <para>
    /// Мутація: прибрати об'єднання <c>rollupTargets</c> у <c>PublishTemplateVersionHandler</c> — тут
    /// не змінюється (чиста функція), зате червоніє <c>RollupTargetColumnIds</c>-перелік нижче.
    /// </para>
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-2.12")]
    public void Приймач_активного_Rollup_знімає_зауваження_4226_а_неактивний_і_чужа_колонка_ні()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var detail = builder.Table(sheet, "Detail");
        builder.Column(detail, "Amount");
        builder.Row(detail, "7001001", 1);

        var summary = builder.Table(sheet, "Summary");
        var total = builder.Column(summary, "Total", CellDataType.Formula);
        var other = builder.Column(summary, "Other", CellDataType.Formula);
        builder.Row(summary, "7001002", 1);

        var version = builder.Version();

        // До зв'язку: обидві Formula-колонки без джерела.
        Assert.Equal(2, PublishChecks.CheckStructure(version).Count(d => d.Code == "ECR-TMPL-4226"));

        var relation = new TableRelationDef(
            EcrCode.Create("ROLL"), detail.Id, summary.Id, TableRelationKind.Rollup, "{}");
        relation.Update(
            detail.Id, summary.Id, TableRelationKind.Rollup, "{}",
            """{"sourceColumn":"Amount","targetColumn":"Total","aggregate":"sum"}""", 0, isActive: true);

        var targets = PublishChecks.RollupTargetColumnIds(version, [relation]);
        Assert.Equal([total.Id], targets.ToArray());

        // Приймач Rollup — джерело; чужа Formula-колонка Other лишається без джерела.
        var diagnostic = Assert.Single(PublishChecks.CheckStructure(version, targets));
        Assert.Equal("ECR-TMPL-4226", diagnostic.Code);
        Assert.Equal("Other", diagnostic.MessageParams!["columnCode"]);
        Assert.NotEqual(other.Id, total.Id);

        // Вимкнений зв'язок нічого не джерелить.
        relation.Update(
            detail.Id, summary.Id, TableRelationKind.Rollup, "{}",
            """{"sourceColumn":"Amount","targetColumn":"Total","aggregate":"sum"}""", 0, isActive: false);
        Assert.Empty(PublishChecks.RollupTargetColumnIds(version, [relation]));

        // Зв'язок на неіснуючу колонку чи з неприйнятним MapJson — теж ні.
        relation.Update(
            detail.Id, summary.Id, TableRelationKind.Rollup, "{}",
            """{"sourceColumn":"Amount","targetColumn":"Nope","aggregate":"sum"}""", 0, isActive: true);
        Assert.Empty(PublishChecks.RollupTargetColumnIds(version, [relation]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Фіксована_таблиця_без_жодного_рядка_відхиляє_публікацію()
    {
        // ⛔ Живий стенд, 2026-09-25: шаблон версії 1, 92 таблиці, 0 RowDef —
        // нові документи з такого шаблону створювалися без жодного рядка у
        // фіксованих таблицях. `Run` цього не бачив: формул тут нема на який
        // рядок писатися, а публікація все одно проходила.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main", TableRowMode.Fixed);
        builder.Column(table, "Jan", isMonthColumn: true);

        var version = builder.Version();

        var diagnostic = Assert.Single(PublishChecks.CheckStructure(version));
        Assert.Equal("ECR-TMPL-4228", diagnostic.Code);
        Assert.Contains("Main", diagnostic.Message, StringComparison.Ordinal);
        // P3 (walk-reg): діагностика несе ключ каталогу й підстановку, а не лише українське речення.
        Assert.Equal("err.ECR-TMPL-4228.fixedTableWithoutRows", diagnostic.MessageKey);
        Assert.Equal("Main", diagnostic.MessageParams!["tableCode"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Фіксована_таблиця_з_рядком_проходить_публікацію()
    {
        // Друга половина, без якої перша нічого не означає: перевірка
        // дивиться на НАЯВНІСТЬ рядка, а не забороняє тип таблиці цілком.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main", TableRowMode.Fixed);
        builder.Column(table, "Jan", isMonthColumn: true);
        builder.Row(table, "7001001", 1);

        var version = builder.Version();

        Assert.Empty(PublishChecks.CheckStructure(version));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Фіксована_таблиця_з_УСІМА_видаленими_рядками_відхиляє_публікацію()
    {
        // ⚠ `!IsDeleted`, а не `Rows.Count == 0`: таблиця з рядком, який
        // м'яко видалили і не замінили новим, — для оператора та сама
        // порожня таблиця, що й таблиця без жодного рядка від початку.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main", TableRowMode.Fixed);
        builder.Column(table, "Jan", isMonthColumn: true);
        var row = builder.Row(table, "7001001", 1);

        Assert.Empty(PublishChecks.CheckStructure(builder.Version()));

        TemplateBuilder.Delete(row);

        var diagnostic = Assert.Single(PublishChecks.CheckStructure(builder.Version()));
        Assert.Equal("ECR-TMPL-4228", diagnostic.Code);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Динамічна_таблиця_без_рядків_НЕ_блокує_публікацію()
    {
        // ⚠ `TableDef.AddRow` сам забороняє рядок для `RowMode.Dynamic` — тож
        // «нуль рядків» тут єдиний можливий стан на момент публікації, і він
        // законний: рядки додає користувач під час роботи.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main", TableRowMode.Dynamic);
        builder.Column(table, "Jan", isMonthColumn: true);

        var version = builder.Version();

        Assert.Empty(PublishChecks.CheckStructure(version));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Змішана_таблиця_без_попередньо_заведених_рядків_НЕ_блокує_публікацію()
    {
        // ⛔ Свідоме звуження перевірки, назване прямо: `Mixed` — фіксовані
        // рядки ПЛЮС можливість додавати свої (`TableDef.AllowsDynamicRows`).
        // Нуль рядків на момент публікації — стартовий стан таблиці, яку
        // заповнюють з нуля, а не дефект структури. Перевірка, що вимагала б
        // рядка й тут, відхиляла б легітимну конфігурацію.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main", TableRowMode.Mixed);
        builder.Column(table, "Jan", isMonthColumn: true);

        var version = builder.Version();

        Assert.Empty(PublishChecks.CheckStructure(version));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Синтаксична_помилка_у_виразі_дає_зауваження()
    {
        var fixture = Structure();
        fixture.Formula("SUM([Jan]");

        Assert.NotEmpty(Run(fixture.Version));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Посилання_на_неіснуючу_колонку_названо_поіменно()
    {
        // Нерезолвлене посилання має зупинити ПУБЛІКАЦІЮ, а не зіпсувати
        // число в проді: у рантаймі воно дало б #REF у звіті через місяць.
        var fixture = Structure();
        fixture.Formula("SUM([Jan], [Apr])");

        Assert.Contains("Apr", Render(Run(fixture.Version)), StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-2.9")]
    public void Перелік_містить_УСІ_проблеми_а_не_лише_першу()
    {
        // Зупинка на першій помилці змусила б користувача публікувати версію
        // десятки разів, виправляючи по одній.
        var fixture = Structure();
        fixture.Formula("SUM([Apr])");
        fixture.Formula("SUM([May])");
        fixture.Formula("SUM([Jun])");

        var text = Render(Run(fixture.Version));

        Assert.Contains("Apr", text, StringComparison.Ordinal);
        Assert.Contains("May", text, StringComparison.Ordinal);
        Assert.Contains("Jun", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public void Цикл_із_двох_формул_названо_шляхом_циклу()
    {
        // ⛔ Цикл тут СПРАВЖНІЙ: дві колонкові формули читають колонки одна
        // одної, ребра будує бойовий обхід AST, а порядок — справжній
        // `TopologicalSorter`. Попередник цього тесту підсовував
        // `OrderingResult(false, [], [7, 8, 7])` заглушкою і доводив рівно
        // одне: що текст діагностики склеюється з переданих чисел.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        var left = builder.Column(table, "Left");
        var right = builder.Column(table, "Right");
        builder.Row(table, "7001001", 1);

        var toLeft = builder.Formula(table, "[Right]", column: left);
        var toRight = builder.Formula(table, "[Left]", column: right);

        var version = builder.Version();
        var text = Render(Run(version));

        // Шлях циклу — у відповіді. Прапорця «є цикл» замало: у графі на
        // тисячі формул пошук винуватця без шляху — ручна робота.
        Assert.Contains(ExpressionErrors.Cycle, text, StringComparison.Ordinal);
        Assert.Contains(
            toLeft.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            text, StringComparison.Ordinal);
        Assert.Contains(
            toRight.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public void Формула_яка_читає_власну_колонку_відхиляється_як_цикл()
    {
        // ⛔ Раніше цей випадок не доходив до графа взагалі: обидва викликачі
        // відсіювали самопосилання перед побудовою, хоч рушій документував,
        // що має бачити їх як цикл. Обіцянка була недосяжна.
        //
        // ⚠ Формула колонки `Total`, яка читає `[Total]`, читає те саме, що
        // пише. Порядку обчислення для неї не існує, і в чинній системі вона
        // мовчки не рахувалася зовсім.
        //
        // ⛔ Попередник тесту зупинявся на півдорозі: він ловив мокнутим
        // рушієм перелік вузлів і перевіряв, що саморебро в ньому Є. Що з
        // цього робить ПУБЛІКАЦІЯ — не перевіряв ніхто, і вона могла б
        // мовчки пропустити таку версію.
        var fixture = Structure();
        fixture.Formula("SUM([Total])");

        Assert.Contains(ExpressionErrors.Cycle, Render(Run(fixture.Version)), StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public void Цикл_через_REGFIELD_виявляється_так_само_як_цикл_через_Cell()
    {
        // ⛔ Registry-ребро (`DependsOnKind = 2`) мусить брати участь у ТІЙ
        // САМІЙ побудові топологічного порядку, що й Cell — `PublishChecks.
        // DependsOn` не фільтрує за видом залежності, лише за адресою
        // (TableDefId/RowKey/ColumnDefId). Формула на "Result" читає поле
        // довідника через Lookup-колонку "Permit" (Registry-ребро), а формула
        // на "Permit" читає назад "Result" (звичайне Cell-ребро) — справжній
        // цикл, зібраний з ДВОХ різних видів залежності.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        var permit = builder.Column(table, "Permit", CellDataType.Lookup);
        var result = builder.Column(table, "Result");
        builder.Row(table, "7001001", 1);

        var toResult = builder.Formula(table, "REGFIELD([Permit], 'Limit')", column: result);
        var toPermit = builder.Formula(table, "[Result]", column: permit);

        var version = builder.Version();
        var text = Render(Run(version));

        Assert.Contains(ExpressionErrors.Cycle, text, StringComparison.Ordinal);
        Assert.Contains(
            toResult.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            text, StringComparison.Ordinal);
        Assert.Contains(
            toPermit.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-2.9")]
    public void REGFIELD_публікується_і_потрапляє_в_граф_залежностей_як_Registry()
    {
        // ⚠ «Коректно проходить перевірку залежностей» — тут буквально:
        // публікація не дає жодного зауваження, а `PublishChecks.Dependencies`
        // (та сама функція, що наповнює `cfg.FormulaDependency`) віддає
        // Registry-запис поряд зі звичайним Cell для тієї самої Lookup-комірки.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        var permit = builder.Column(table, "Permit", CellDataType.Lookup);
        var result = builder.Column(table, "Result");
        builder.Row(table, "7001001", 1);
        builder.Formula(table, "REGFIELD([Permit], 'Limit')", column: result);

        var version = builder.Version();

        Assert.Empty(Run(version));

        var dependencies = PublishChecks.Dependencies(version, _engine);

        Assert.Contains(dependencies, d => d.DependsOnKind == DependencyExtractor.KindCell && d.ColumnDefId == permit.Id);
        var registry = Assert.Single(
            dependencies, d => d.DependsOnKind == DependencyExtractor.KindRegistry);
        Assert.Equal(permit.Id, registry.ColumnDefId);
        Assert.Equal("Limit", registry.FilterJson);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-16.7")]
    public void Несумісні_одиниці_без_CONVERT_відхиляють_публікацію()
    {
        // Дві колонки однієї розмірності, але в різних одиницях: тонни й
        // кілограми. Формула складає їх без CONVERT.
        var version = UnitStructure("[Jan] + [Total]");

        // ⛔ ECR-TMPL-4223 саме при ПУБЛІКАЦІЇ (ФВ-16.7). Помилка одиниць,
        // виявлена під час нічного перерахунку, — це неправильні числа у
        // звіті, які хтось помітить через місяць на звірці. Виявлена тут —
        // червоний екран конфігуратора, який виправляють за хвилину.
        Assert.Contains(
            ExpressionErrors.UnitMismatch,
            Render(Run(version, Units())),
            StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-16.7")]
    public void Той_самий_вираз_із_явним_CONVERT_проходить()
    {
        // ⚠ Друга половина, без якої перша нічого не означає: механізм не
        // «полегшує» конверсію, він вимагає, щоб автор формули сказав, у чому
        // саме він хоче результат (D-74). Без цього тесту перший був би
        // зеленим і від «відхиляти будь-який вираз з одиницями».
        var version = UnitStructure("CONVERT([Jan], 't', 'kg') + [Total]");

        Assert.Empty(Run(version, Units()));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-16.7")]
    public void Комірочна_формула_між_таблицями_з_діленням_на_1000_публікується_без_зауважень()
    {
        // ⛔ D1 (7.0 Water consolidation ← 7. Water Report): Cell-формула суми
        // кількох рядків ІНШОГО аркуша, поділена на літерал 1000. Перевірка
        // одиниць (ФВ-16.7) цього не блокує: літерал безрозмірний (`* 1000` не
        // робить із м3 тис. м3 — це робить формула автора), а результат не
        // звіряється з одиницею цільової колонки — звіряються лише операнди.
        var (version, formula) = CellConsolidation(
            "([Water_Report].[Report].[7001001].[Jan] + [Water_Report].[Report].[7001002].[Jan]) / 1000",
            CubicMetreUnit, CubicMetreUnit);

        Assert.Empty(Run(version, Units()));
        Assert.Empty(FormulaTargetConflicts.Check(version, _engine));

        // Ребра графа — на обидва джерельні рядки, прив'язані до САМОЇ комірочної формули.
        var sources = PublishChecks.Dependencies(version, _engine)
            .Where(d => d.FormulaDefId == formula.Id && d.RowKey is not null)
            .Select(d => d.RowKey)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(["7001001", "7001002"], sources);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-16.7")]
    public void Комірочна_формула_не_обходить_перевірку_одиниць_операндів()
    {
        // Друга половина: комірочна область не послаблює ФВ-16.7 — додати
        // кубометри до тонн без CONVERT і тут відмова (інакше попередній тест
        // був би зеленим і від «Cell не перевіряється взагалі»).
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var source = builder.Table(builder.Sheet("Water_Report"), "Report");
        builder.Column(source, "Jan", isMonthColumn: true, unitId: CubicMetreUnit);
        builder.Column(source, "Feb", isMonthColumn: true, unitId: TonneUnit);
        builder.Row(source, "7001001", 1);
        var total = builder.Table(builder.Sheet("Water_Total"), "Total");
        var target = builder.Column(total, "Jan", CellDataType.Formula, unitId: CubicMetreUnit);
        var row = builder.Row(total, "R02", 1);
        builder.Formula(
            total,
            "([Water_Report].[Report].[7001001].[Jan] + [Water_Report].[Report].[7001001].[Feb]) / 1000",
            FormulaScope.Cell, target, row);

        Assert.Contains(
            ExpressionErrors.UnitMismatch,
            Render(Run(builder.Version(), Units())),
            StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-5.11")]
    public void Комірочна_формула_не_знімає_обовязковість_з_усієї_колонки()
    {
        // Червоний до фіксу: Cell-формула однієї комірки R02 · Total приховувала 4225 для колонки
        // цілком. Контроль нижче: формула області Column колонку справді покриває.
        var cell = CellConsolidationRequired(FormulaScope.Cell);
        var column = CellConsolidationRequired(FormulaScope.Column);

        Assert.Contains(ExpressionErrors.RequiredNotCovered, Render(PublishChecks.CheckRules(cell)), StringComparison.Ordinal);
        Assert.DoesNotContain(ExpressionErrors.RequiredNotCovered, Render(PublishChecks.CheckRules(column)), StringComparison.Ordinal);
    }

    private static TemplateVersion CellConsolidationRequired(FormulaScope scope)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var total = builder.Table(builder.Sheet("Water_Total"), "Total");
        var target = builder.Column(total, "Jan", CellDataType.Formula, isMonthColumn: true);
        target.SetRequired(true);
        var row = builder.Row(total, "R02", 1);
        builder.Row(total, "R03", 2);
        _ = scope == FormulaScope.Cell
            ? builder.Formula(total, "1 + 1", FormulaScope.Cell, target, row)
            : builder.Formula(total, "1 + 1", FormulaScope.Column, target);

        return builder.Version();
    }

    /// <summary>
    /// Дві таблиці на різних аркушах: джерело (<c>Water_Report.Report</c>, два
    /// рядки) і консолідація (<c>Water_Total.Total</c>, комірка <c>R02·Jan</c>
    /// з Cell-формулою).
    /// </summary>
    private static (TemplateVersion Version, FormulaDef Formula) CellConsolidation(
        string expression, int sourceUnit, int targetUnit)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var report = builder.Table(builder.Sheet("Water_Report"), "Report");
        builder.Column(report, "Jan", isMonthColumn: true, unitId: sourceUnit);
        builder.Row(report, "7001001", 1);
        builder.Row(report, "7001002", 2);

        var total = builder.Table(builder.Sheet("Water_Total"), "Total");
        var target = builder.Column(total, "Jan", CellDataType.Formula, isMonthColumn: true, unitId: targetUnit);
        var row = builder.Row(total, "R02", 1);
        var formula = builder.Formula(total, expression, FormulaScope.Cell, target, row);

        return (builder.Version(), formula);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public void Залежності_несуть_формулу_і_колонку()
    {
        // ⛔ `A7-63`. Таблиця `cfg.FormulaDependency` не наповнювалася НІЧИМ,
        // і наслідок був найтихішим із можливих: граф порожній, каскадний
        // перерахунок не бачить похідних комірок, числа лишаються старими —
        // без жодної помилки на екрані.
        var fixture = Structure();
        fixture.Formula("SUM([Jan])");

        var saved = PublishChecks.Dependencies(fixture.Version, _engine);

        Assert.NotEmpty(saved);

        // ⚠ Кожна залежність названа ФОРМУЛОЮ і колонкою: без цього зворотний
        // індекс «які формули залежать від цієї комірки» не побудувати.
        Assert.All(saved, d =>
        {
            Assert.NotNull(d.FormulaDefId);
            Assert.NotNull(d.ColumnDefId);
            Assert.Equal(0, d.SourceKind);
        });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public void Діапазон_розкривається_у_конкретні_рядки_а_не_лишається_діапазоном()
    {
        // ⛔ Саме це робить пізнішу зміну `Ordinal` безпечною: у рантаймі
        // діапазонів не існує (`B03` §4), тож порядок рядків після публікації
        // на результат не впливає.
        //
        // ⚠ Очікуваний перелік написаний РУКАМИ. Попередник рахував його
        // `RangeExpander`'ом у самому тесті й порівнював із ним же — тобто
        // лишався зеленим і тоді, коли публікація не розкривала нічого.
        var fixture = Structure();
        fixture.Formula("SUM([Main].[7001001:7001003].[Jan])");

        var expanded = PublishChecks.Dependencies(fixture.Version, _engine)
            .Where(d => d.RowKey is not null)
            .Select(d => d.RowKey)
            .ToList();

        Assert.Equal(["7001001", "7001002", "7001003"], expanded);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public void Порядок_обчислення_фіксується_перевіркою_а_не_рантаймом()
    {
        // Сортувати граф на кожен запит — витрата, якої бюджет не передбачає
        // (ФВ-9.4), тому порядок проставляється один раз тут.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        var jan = builder.Column(table, "Jan", isMonthColumn: true);
        var total = builder.Column(table, "Total");
        builder.Row(table, "7001001", 1);

        // `Total` читає `Jan`, тож формула на `Jan` мусить обчислюватися
        // ПЕРШОЮ. Порядок тут — не «в порядку оголошення», а результат
        // топологічного сортування справжнього графа.
        var first = builder.Formula(table, "1", column: jan);
        var second = builder.Formula(table, "SUM([Jan])", column: total);

        var version = builder.Version();
        Assert.Empty(Run(version));

        Assert.True(
            first.EvaluationOrder < second.EvaluationOrder,
            $"формула на Jan має обчислюватися першою: {first.EvaluationOrder} vs {second.EvaluationOrder}");
    }

    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Прогін усіх перевірок виразів із типами й одиницями.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Зламана_формула_у_видаленій_таблиці_не_блокує_публікацію()
    {
        // ⛔ Аудит 2026-09-16, §4.1. `DeleteTableDefHandler` ставить
        // `IsDeleted = true` БЕЗ каскаду на дітей, а `PublishChecks` обходив
        // `version.Sheets.SelectMany(s => s.Tables)` без жодного фільтра — тож
        // формули «мертвої» таблиці проганялися через перевірки й обґрунтовано
        // відхиляли публікацію через вміст, який користувач вважає видаленим.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");

        var live = builder.Table(sheet, "Main");
        builder.Column(live, "Jan", isMonthColumn: true);
        builder.Column(live, "Total");
        builder.Row(live, "7001001", 1);

        var dead = builder.Table(sheet, "Dead");
        var deadColumn = builder.Column(dead, "Broken");
        builder.Row(dead, "9001001", 1);
        builder.Formula(dead, "SUM([Jan]", column: deadColumn);

        var version = builder.Version();

        // Поки таблиця жива — зауваження є, і це доводить, що формула справді
        // зламана (інакше тест нижче був би зеленим ні про що).
        Assert.NotEmpty(Run(version));

        TemplateBuilder.Delete(dead);

        Assert.Empty(Run(version));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Зламана_формула_у_видаленому_АРКУШІ_не_блокує_публікацію()
    {
        // Той самий фільтр на рівні АРКУША: `CheckRules` уже фільтрував
        // таблиці, але не аркуші, тож видалення аркуша цілком лишало його
        // таблиці «живими» для кожної перевірки.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };

        var liveSheet = builder.Sheet("Water");
        var live = builder.Table(liveSheet, "Main");
        builder.Column(live, "Jan", isMonthColumn: true);
        builder.Row(live, "7001001", 1);

        var deadSheet = builder.Sheet("Dead");
        var dead = builder.Table(deadSheet, "DeadTable");
        var deadColumn = builder.Column(dead, "Broken");
        builder.Row(dead, "9001001", 1);
        builder.Formula(dead, "SUM([Jan]", column: deadColumn);

        var version = builder.Version();

        Assert.NotEmpty(Run(version));

        TemplateBuilder.Delete(deadSheet);

        Assert.Empty(Run(version));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Посилання_на_колонку_видаленої_таблиці_не_резолвиться_у_справжній_тип()
    {
        // ⛔ Другий, ДЗЕРКАЛЬНИЙ бік §4.1 — надто дозволяючий.
        // `GetColumnType`/`GetColumnUnit` резолвили посилання через
        // `snapshot.ColumnsById`, зібраний тією ж нефільтрованою побудовою: жива
        // формула, що читає колонку ВИДАЛЕНОЇ таблиці, отримувала справжній тип
        // замість помилки про мертве посилання — і публікація проходила.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");

        var live = builder.Table(sheet, "Main");
        var total = builder.Column(live, "Total");
        builder.Row(live, "7001001", 1);

        var dead = builder.Table(sheet, "Dead");
        builder.Column(dead, "Ghost");
        builder.Row(dead, "9001001", 1);

        builder.Formula(live, "[Dead].[9001001].[Ghost] + 1", column: total);

        var version = builder.Version();

        // Поки таблиця жива, посилання резолвиться і зауважень немає.
        Assert.Empty(Run(version));

        TemplateBuilder.Delete(dead);

        // А після видалення посилання мусить перестати резолвитися —
        // `ECR-TMPL-4222`, а не тихий «справжній тип мертвої колонки».
        var afterDelete = Run(version);
        Assert.NotEmpty(afterDelete);
        Assert.Contains(afterDelete, d => d.Code == ExpressionErrors.Unresolved);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Snapshot_переносить_HeaderFields_версії_а_не_лишає_їх_порожніми()
    {
        // ⛔ `TemplateVersionSnapshot.HeaderFields` — `init`-властивість із
        // дефолтом `[]`, і виклик конструктора в `Snapshot()` її не
        // встановлював: знімок публікації завжди бачив ПОРОЖНІЙ перелік полів
        // шапки, навіть якщо `version.HeaderFields` реально мав записи. Цей
        // тест — саме на межі `Snapshot()`, без формул і без резолвінгу.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        builder.Table(sheet, "Main");
        var version = builder.Version();

        version.AddHeaderField(HeaderField(version.Id, "Area"));

        var snapshot = PublishChecks.Snapshot(version);

        var field = Assert.Single(snapshot.HeaderFields);
        Assert.Equal("Area", field.Code);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Snapshot_не_переносить_мяко_видалені_поля_шапки()
    {
        // Той самий фільтр, що вже застосовує `MetadataCache.LoadAsync` для
        // рантайму (`Caching/MetadataCache.cs`, сьомий запит): публікація і
        // рантайм мусять бачити ту саму шапку.
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        builder.Table(sheet, "Main");
        var version = builder.Version();

        var field = HeaderField(version.Id, "Area");
        version.AddHeaderField(field);
        field.SoftDelete(userId: 1, DateTime.UtcNow);

        var snapshot = PublishChecks.Snapshot(version);

        Assert.Empty(snapshot.HeaderFields);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void HDR_з_невідомим_кодом_поля_відхиляє_публікацію()
    {
        // ⛔ Наскрізний доказ дефекту з опису задачі: `HDR("TYPO")` у формулі
        // шаблону мусить зупинити ПУБЛІКАЦІЮ так само, як невідома таблиця чи
        // колонка (`Посилання_на_неіснуючу_колонку_названо_поіменно` вище) —
        // а не мовчки рахуватися як Null у рантаймі.
        var fixture = Structure();
        fixture.Version.AddHeaderField(HeaderField(fixture.Version.Id, "Area"));
        fixture.Formula("HDR.TYPO");

        var text = Render(Run(fixture.Version));

        Assert.Contains("TYPO", text, StringComparison.Ordinal);
        Assert.Contains(ExpressionErrors.Unresolved, text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void HDR_з_відомим_кодом_поля_публікується_і_потрапляє_в_граф_залежностей()
    {
        // Друга половина, без якої перша нічого не означає: правильний код
        // публікується без зауважень і дає Header-залежність
        // (`DependsOnKind = 1`) у тому самому переліку, що йде в
        // `cfg.FormulaDependency`.
        var fixture = Structure();
        fixture.Version.AddHeaderField(HeaderField(fixture.Version.Id, "Area"));
        fixture.Formula("HDR.Area");

        Assert.Empty(Run(fixture.Version));

        var dependencies = PublishChecks.Dependencies(fixture.Version, _engine);
        var header = Assert.Single(dependencies, d => d.DependsOnKind == DependencyExtractor.KindHeader);
        Assert.Equal("Area", header.RowKey);
    }

    /// <summary>Поле шапки версії, типу String, для тестів HDR-резолвінгу.</summary>
    private static HeaderFieldDef HeaderField(int templateVersionId, string code)
        => new(
            templateVersionId, EcrCode.Create(code),
            new LocalizedText(new Dictionary<string, string> { ["en"] = code }), ordinal: 1, CellDataType.String);

    private IReadOnlyList<ExpressionDiagnostic> Run(
        TemplateVersion version, UnitCatalogSnapshot? catalogue = null)
    {
        var snapshot = PublishChecks.Snapshot(version);

        // ⚠ Обидва контексти передаються ЯВНО — рівно як в обробнику. Без
        // контексту типів перевірка №3 мовчки не виконується (`Q-072`), без
        // контексту одиниць — перевірка сумісності (ФВ-16.6).
        return PublishChecks.Run(
            version,
            _engine,
            new SnapshotTypeContext(snapshot),
            new SnapshotUnitContext(snapshot, catalogue ?? UnitCatalogSnapshot.Empty));
    }

    /// <summary>Версія з одним аркушем, однією таблицею, двома колонками і трьома рядками.</summary>
    /// <remarks>
    /// ⚠ Будівник повертається разом із версією: формули додаються ПІСЛЯ, і
    /// їхні ідентифікатори мусять іти з того самого лічильника. Другий
    /// будівник почав би нумерацію спочатку, і <c>FormulaDefId</c> збігся б із
    /// <c>ColumnDefId</c> — граф залежностей замкнувся б сам на себе там, де
    /// циклу немає.
    /// </remarks>
    private static Fixture Structure()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        builder.Column(table, "Jan", isMonthColumn: true);
        builder.Column(table, "Total");
        builder.Row(table, "7001001", 1);
        builder.Row(table, "7001002", 2);
        builder.Row(table, "7001003", 3);

        return new Fixture(builder, builder.Version(), table);
    }

    /// <summary>Готова структура: будівник, версія і таблиця, у яку пишуть формули.</summary>
    private sealed record Fixture(TemplateBuilder Builder, TemplateVersion Version, TableDef Table)
    {
        /// <summary>Додає колонкову формулу на <c>Total</c>.</summary>
        public FormulaDef Formula(string expression)
            => Builder.Formula(Table, expression, FormulaScope.Column, Table.Columns[1]);
    }

    /// <summary>
    /// Версія з одиницями: <c>Jan</c> у тоннах, <c>Total</c> у кілограмах.
    /// </summary>
    /// <remarks>
    /// ⛔ Формула пишеться в ТРЕТЮ колонку, а не в `Total`. Інакше вона читала
    /// б власну колонку, і до зауваження про одиниці додалося б зауваження про
    /// цикл — тест про CONVERT став би червоним із зовсім іншої причини.
    /// Попередник цього не бачив, бо тримав топологію заглушеною успіхом.
    /// </remarks>
    private static TemplateVersion UnitStructure(string expression)
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var sheet = builder.Sheet("Water");
        var table = builder.Table(sheet, "Main");
        builder.Column(table, "Jan", isMonthColumn: true, unitId: TonneUnit);
        builder.Column(table, "Total", unitId: KilogramUnit);
        var result = builder.Column(table, "Result", unitId: KilogramUnit);
        builder.Row(table, "7001001", 1);

        builder.Formula(table, expression, column: result);

        return builder.Version();
    }

    /// <summary>Довідник одиниць: кілограм, тонна, кубометр.</summary>
    private static UnitCatalogSnapshot Units()
        => new(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase)
            {
                ["kg"] = new(KilogramUnit, "kg", Mass),
                ["t"] = new(TonneUnit, "t", Mass, FactorToBase: 1000m),
                ["m3"] = new(CubicMetreUnit, "m3", Volume),
            },
            new Dictionary<string, int>(StringComparer.Ordinal));

    /// <summary>Тексти діагностик, склеєні для пошуку підрядка.</summary>
    private static string Render(IEnumerable<ExpressionDiagnostic> diagnostics)
        => string.Join(" | ", diagnostics.Select(d => $"{d.Code} {d.Message}"));
}
