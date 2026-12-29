// tests/Ecr.Infrastructure.Tests/Persistence/RelationRollupRecalculationTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// D-230: хук <c>IRelationRecalculator</c> у <c>RecalculationService.RunAsync</c> на реальному SQL Server.
/// Джерело й приймач — дві таблиці однієї «версії» (дві згенеровані будівником таблиці під одним знімком).
/// </summary>
/// <remarks>
/// Мутація-доказ: прибрати виклик <c>ComputeForDocumentAsync</c> у <c>RecalculationService</c> — тести запису
/// червоніють; прибрати перевірку <c>HasActiveRollupOrCheck</c> в <c>RelationRecalculator</c> — тест «без
/// Rollup» червоніє (зв'язки читаються).
/// </remarks>
[Collection("SqlServer")]
public sealed class RelationRollupRecalculationTests(SqlServerFixture sql)
{
    private const int StringCol = 0;
    private const int DecimalCol = 1;
    private const int FormulaCol = 4;
    private const int TotalCol = 3;
    private const int ColumnFormulaId = 930_001;
    private const int TargetFormulaId = 930_002;
    private const int TargetOwnFormulaId = 930_003;

    private sealed record Pair(TestDocument Source, TestDocument Target);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-2.12")]
    public async Task Rollup_пишеться_в_приймач_після_формул_ідемпотентно_і_слідує_за_джерелом()
    {
        var pair = await ArrangeAsync();

        await using (var db = CreateContext([]))
        {
            var written = await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false)
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
            Assert.Equal(1, written);
        }

        // Рядок приймача з ключем 'A' отримав суму 5 + 10; решта рядків (без ключа) не торкнулась.
        Assert.Equal(15m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
        Assert.Null(await NumericAsync(pair.Target, pair.Target.RowIds[1], FormulaCol));
        Assert.True(await IsCalculatedAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));

        // Ідемпотентність: той самий прогін нічого не змінює.
        await using (var db = CreateContext([]))
        {
            var again = await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false)
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
            Assert.Equal(0, again);
        }

        // Джерело змінилось — приймач слідує.
        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 7 WHERE TableRowId = {pair.Source.RowIds[0]} " +
            $"AND ColumnDefId = {pair.Source.ColumnDefIds[DecimalCol]}");

        await using (var db = CreateContext([]))
        {
            var changed = await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false)
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
            Assert.Equal(1, changed);
        }

        Assert.Equal(17m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Версія_без_активного_Rollup_не_читає_зв_язки_і_не_додає_запитів()
    {
        var pair = await ArrangeAsync();

        // База: формула колонки приймача, хука немає. З хуком, але без прапора, — ті самі звернення до бази.
        var baseline = new List<string>();
        int baselineWritten;
        await using (var db = CreateContext(baseline))
        {
            baselineWritten = await Build(db, pair, flag: false, withRollup: true, withHook: false, withColumnFormula: true)
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
        }

        Assert.True(baselineWritten > 0, "Базовий прогін мусить щось писати, інакше порівняння порожнє.");
        await ExecuteAsync(
            $"DELETE FROM doc.CellValue WHERE ColumnDefId = {pair.Target.ColumnDefIds[FormulaCol]}");

        var withHook = new List<string>();
        var versionsSpy = Substitute.For<ITemplateVersionStore>();
        await using (var db = CreateContext(withHook))
        {
            var written = await Build(
                    db, pair, flag: false, withRollup: true, withHook: true, withColumnFormula: true, versionsSpy)
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
            Assert.Equal(baselineWritten, written);
        }

        Assert.Equal(baseline.Count, withHook.Count);
        await versionsSpy.DidNotReceive().ListTableRelationsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-2.12")]
    public async Task Формула_над_ціллю_Rollup_перераховується_у_повному_прогоні_після_запису_цілі()
    {
        var pair = await ArrangeAsync();

        await using (var db = CreateContext([]))
        {
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false, withTargetFormula: true)
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
        }

        // Ціль стала 5 + 10; CTOT = CFRM * 2 мусить прочитати НОВУ ціль, а не порожню/стару.
        Assert.Equal(15m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
        Assert.Equal(30m, await NumericAsync(pair.Target, pair.Target.RowIds[0], TotalCol));

        // Джерело змінилось — і ціль, і формула над нею слідують за ним.
        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 7 WHERE TableRowId = {pair.Source.RowIds[0]} " +
            $"AND ColumnDefId = {pair.Source.ColumnDefIds[DecimalCol]}");

        await using (var db = CreateContext([]))
        {
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false, withTargetFormula: true)
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
        }

        Assert.Equal(17m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
        Assert.Equal(34m, await NumericAsync(pair.Target, pair.Target.RowIds[0], TotalCol));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-2.12")]
    public async Task Формула_над_ціллю_Rollup_перераховується_після_правки_джерела_інкрементним_прогоном()
    {
        var pair = await ArrangeAsync();

        // Правка комірки джерела (як PatchCells): значення вже в базі, брудне насіння — ця комірка.
        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 7 WHERE TableRowId = {pair.Source.RowIds[0]} " +
            $"AND ColumnDefId = {pair.Source.ColumnDefIds[DecimalCol]}");
        var dirty = new DirtySet();
        dirty.Add(new CellAddress(pair.Source.PeriodKey, pair.Source.RowIds[0], pair.Source.ColumnDefIds[DecimalCol]));

        await using (var db = CreateContext([]))
        {
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false, withTargetFormula: true)
                .RecalculateAsync(pair.Source.TableInstanceId, dirty, CancellationToken.None);
        }

        Assert.Equal(17m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
        Assert.Equal(34m, await NumericAsync(pair.Target, pair.Target.RowIds[0], TotalCol));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.6")]
    public async Task Rollup_і_формула_над_ціллю_після_м_якого_видалення_рядка_джерела_рахуються_без_нього_D3()
    {
        // D3-A: насіння — адреса ВИДАЛЕНОГО рядка (його вже немає серед живих, а в плані адреси немає).
        // Rollup рахується для документа цілком, формула над ціллю — каскадом від цілі.
        var pair = await ArrangeAsync();
        await using (var db = CreateContext([]))
        {
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false, withTargetFormula: true)
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
        }

        Assert.Equal(15m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));

        await ExecuteAsync(
            $"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {pair.Source.PeriodKey.Value} "
            + $"AND Id = {pair.Source.RowIds[1]}");
        var dirty = new DirtySet();
        dirty.Add(new CellAddress(pair.Source.PeriodKey, pair.Source.RowIds[1], pair.Source.ColumnDefIds[DecimalCol]));

        await using (var db = CreateContext([]))
        {
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false, withTargetFormula: true)
                .RecalculateAsync(pair.Source.TableInstanceId, dirty, CancellationToken.None);
        }

        Assert.Equal(5m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
        Assert.Equal(10m, await NumericAsync(pair.Target, pair.Target.RowIds[0], TotalCol));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-2.12")]
    public async Task Формула_над_ціллю_Rollup_із_власним_виразом_цілі_перераховується_у_повному_прогоні_R15b1()
    {
        var pair = await ArrangeAsync();

        // Повний прогін двічі: перший пише ціль 15 у порожню комірку (значення змінилось), другий бачить, що
        // Rollup збігається зі збереженим, а власний вираз цілі `[CDEC] * 0` щойно дав 0 — формула над ціллю
        // мусить прочитати Rollup (15), а не 0 виразу.
        for (var pass = 0; pass < 3; pass++)
        {
            await using var db = CreateContext([]);
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false,
                    withTargetFormula: true, targetOwnExpression: "[CDEC] * 0")
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);

            Assert.Equal(15m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
            Assert.Equal(30m, await NumericAsync(pair.Target, pair.Target.RowIds[0], TotalCol));
        }

        // Джерело змінилось — повний прогін слідує.
        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 7 WHERE TableRowId = {pair.Source.RowIds[0]} " +
            $"AND ColumnDefId = {pair.Source.ColumnDefIds[DecimalCol]}");
        await using (var db = CreateContext([]))
        {
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false,
                    withTargetFormula: true, targetOwnExpression: "[CDEC] * 0")
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
        }

        Assert.Equal(17m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
        Assert.Equal(34m, await NumericAsync(pair.Target, pair.Target.RowIds[0], TotalCol));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-2.12")]
    public async Task Ціль_Rollup_із_виразом_CDEC_на_1_повний_та_інкрементний_прогони_дають_однакові_числа_R15b1()
    {
        var pair = await ArrangeAsync();

        // Повний: проміжний CFRM = CDEC = 4, Rollup = 15 → CTOT мусить бути 30, а не 8.
        for (var pass = 0; pass < 2; pass++)
        {
            await using var db = CreateContext([]);
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false,
                    withTargetFormula: true, targetOwnExpression: "[CDEC] * 1")
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);

            Assert.Equal(15m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
            Assert.Equal(30m, await NumericAsync(pair.Target, pair.Target.RowIds[0], TotalCol));
        }

        // Інкрементний після правки джерела (VAL 5 → 7): 17 / 34, потім повний — ті самі числа.
        await ExecuteAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = 7 WHERE TableRowId = {pair.Source.RowIds[0]} " +
            $"AND ColumnDefId = {pair.Source.ColumnDefIds[DecimalCol]}");
        var dirty = new DirtySet();
        dirty.Add(new CellAddress(pair.Source.PeriodKey, pair.Source.RowIds[0], pair.Source.ColumnDefIds[DecimalCol]));
        await using (var db = CreateContext([]))
        {
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false,
                    withTargetFormula: true, targetOwnExpression: "[CDEC] * 1")
                .RecalculateAsync(pair.Source.TableInstanceId, dirty, CancellationToken.None);
        }

        Assert.Equal(17m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
        Assert.Equal(34m, await NumericAsync(pair.Target, pair.Target.RowIds[0], TotalCol));

        await using (var db = CreateContext([]))
        {
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: false,
                    withTargetFormula: true, targetOwnExpression: "[CDEC] * 1")
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
        }

        Assert.Equal(17m, await NumericAsync(pair.Target, pair.Target.RowIds[0], FormulaCol));
        Assert.Equal(34m, await NumericAsync(pair.Target, pair.Target.RowIds[0], TotalCol));
    }

    /// <summary>
    /// A person has typed 20 into the target. The rollup leaves it alone, what reads the cell goes by it, and the journal does not say that the sum came
    /// instead - also when the target has lost its formula and only the relation is left.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_rollup_leaves_a_typed_number_alone(bool ownFormula, bool withReader)
    {
        var pair = await ArrangeAsync();
        var (period, row, column) = (pair.Target.PeriodKey.Value, pair.Target.RowIds[0], pair.Target.ColumnDefIds[FormulaCol]);
        await ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
            $"({period}, {row}, {column}, {pair.Target.TableDefId}, 20, 0, 0); " +
            "INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetAt, SetByUserId, SourceKind) VALUES " +
            $"({period}, {row}, {column}, {pair.Target.TableInstanceId}, N'measured', '2026-02-01', 1, 0);");

        for (var pass = 0; pass < 2; pass++)
        {
            await using var db = CreateContext([]);
            await Build(db, pair, flag: true, withRollup: true, withHook: true, withColumnFormula: ownFormula, withTargetFormula: withReader, withMarks: true)
                .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);
        }

        Assert.Equal(20m, await NumericAsync(pair.Target, row, FormulaCol));
        Assert.Equal(withReader ? 40m : null, await NumericAsync(pair.Target, row, TotalCol));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM aud.CellChange WHERE DocumentId = {pair.Target.DocumentId} AND ColumnDefId = {column}"));
    }

    /// <summary>P61: a version in which formulas fill every calculated column costs a calculation nothing. Only for one without a formula it asks what else fills it.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_version_with_all_its_formulas_pays_nothing_for_numbers_without_one(bool allFilled, int commands)
    {
        var pair = await ArrangeAsync();
        var executed = new List<string>();
        await using var db = CreateContext(executed);

        await Build(db, pair, flag: false, withRollup: false, withHook: false, withColumnFormula: true, withMarks: true, allFilled: allFilled)
            .RecalculateAllAsync(pair.Target.DocumentId, pair.Target.PeriodKey, CancellationToken.None);

        Assert.NotEmpty(executed);
        Assert.Equal(commands, executed.Count(c => c.Contains("CalculationBinding", StringComparison.Ordinal)));
    }

    private async Task<Pair> ArrangeAsync()
    {
        var source = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(columnCount: 5, rowCount: 3, ct: CancellationToken.None);
        var target = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(columnCount: 5, rowCount: 3, ct: CancellationToken.None);

        Assert.Equal(source.PeriodKey, target.PeriodKey);

        var key = source.PeriodKey.Value;
        await ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, IsCalculated, IsEmpty) VALUES " +
            $"({key}, {source.RowIds[0]}, {source.ColumnDefIds[StringCol]}, {source.TableDefId}, N'A', 0, 0), " +
            $"({key}, {source.RowIds[1]}, {source.ColumnDefIds[StringCol]}, {source.TableDefId}, N'A', 0, 0), " +
            $"({key}, {target.RowIds[0]}, {target.ColumnDefIds[StringCol]}, {target.TableDefId}, N'A', 0, 0);");
        await ExecuteAsync(
            "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES " +
            $"({key}, {source.RowIds[0]}, {source.ColumnDefIds[DecimalCol]}, {source.TableDefId}, 5, 0, 0), " +
            $"({key}, {source.RowIds[1]}, {source.ColumnDefIds[DecimalCol]}, {source.TableDefId}, 10, 0, 0), " +
            $"({key}, {target.RowIds[0]}, {target.ColumnDefIds[DecimalCol]}, {target.TableDefId}, 4, 0, 0);");

        return new Pair(source, target);
    }

    private static RecalculationService Build(
        EcrDbContext db, Pair pair, bool flag, bool withRollup, bool withHook, bool withColumnFormula,
        ITemplateVersionStore? versionsOverride = null, bool withTargetFormula = false,
        string? targetOwnExpression = null, bool withMarks = false, bool allFilled = false)
    {
        var target = pair.Target;
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var clock = new FixedClock(new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc));

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(target.DocumentId, target.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        periods.FindPeriodStateAsync(target.DocumentId, target.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns((PeriodState?)PeriodState.Open);

        var versions = versionsOverride ?? Substitute.For<ITemplateVersionStore>();
        // Формула над ціллю Rollup (CTOT = CFRM * 2) має в графі ребро на колонку цілі, як після справжньої публікації.
        var edgeList = new List<FormulaDependency>();
        if (withTargetFormula)
        {
            edgeList.Add(FormulaDependency.ForFormula(TargetFormulaId, 0, target.TableDefId, null, target.ColumnDefIds[FormulaCol], null, null, 0));
        }

        // R15b-1: власний вираз цілі читає CDEC (як `[LIMIT] * 0` у шаблоні) — ребро ставить його ПЕРЕД формулою над ціллю.
        if (targetOwnExpression is not null)
        {
            edgeList.Add(FormulaDependency.ForFormula(TargetOwnFormulaId, 0, target.TableDefId, null, target.ColumnDefIds[DecimalCol], null, null, 0));
        }

        IReadOnlyList<FormulaDependency> edges = edgeList;
        versions.ListFormulaDependenciesAsync(target.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(edges);

        if (withRollup)
        {
            var relation = new TableRelationDef(
                EcrCode.Create("ROLL1"), pair.Source.TableDefId, target.TableDefId, TableRelationKind.Rollup,
                """{"keys":[{"source":"CSTR","target":"CSTR"}]}""");
            relation.Update(
                pair.Source.TableDefId, target.TableDefId, TableRelationKind.Rollup, relation.MatchJson,
                """{"sourceColumn":"CDEC","targetColumn":"CFRM","aggregate":"sum"}""", 0, true);
            versions.ListTableRelationsAsync(target.TemplateVersionId, Arg.Any<CancellationToken>())
                    .Returns([relation]);
        }

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<string, ExpressionValue>());

        // Екземпляри обох документів — «один документ»: джерело видається за екземпляр документа-приймача.
        var real = new RowStore(db, bulk, clock);
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var period = call.ArgAt<PeriodKey>(1);
                var both = new List<TableInstanceRef>();
                foreach (var doc in new[] { pair.Source, pair.Target })
                {
                    both.AddRange((await real.GetTableInstancesAsync(doc.DocumentId, period, CancellationToken.None))
                        .Select(i => i with { DocumentId = target.DocumentId, TemplateVersionId = target.TemplateVersionId }));
                }

                return (IReadOnlyList<TableInstanceRef>)both;
            });
        rows.ResolveTableInstanceAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(async call => (await real.ResolveTableInstanceAsync(call.ArgAt<long>(0), CancellationToken.None))
                with { DocumentId = target.DocumentId, TemplateVersionId = target.TemplateVersionId });
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => real.GetRowIdsBatchAsync(
                call.ArgAt<IReadOnlyList<long>>(0), call.ArgAt<PeriodKey>(1), CancellationToken.None));

        var cells = new NormalizedCellStore(db);
        IRelationRecalculator? hook = withHook ? new RelationRecalculator(versions, cells) : null;

        var metadata = Metadata(pair, flag, withColumnFormula, withTargetFormula, targetOwnExpression, allFilled);
        return new RecalculationService(
            cells, rows, periods, withMarks ? new LoadingCache(metadata) : metadata, versions,
            new RealFormulaEngine(), units, Substitute.For<IRegistryStore>(), headers,
            new AuditWriter(db), clock, new UnitOfWork(db), new SheetEditGate(db), hook,
            formulaOverrides: withMarks ? new FormulaOverrideStore(db) : null);
    }

    private static IMetadataCache Metadata(
        Pair pair, bool flag, bool withColumnFormula, bool withTargetFormula = false, string? targetOwnExpression = null,
        bool allFilled = false)
    {
        var target = pair.Target;
        var sheet = new SheetDef(target.TemplateVersionId, EcrCode.Create(target.SheetCode), Name("Sheet"), 1);
        SetId(sheet, target.SheetDefId);

        var columns = new Dictionary<int, ColumnDef>();
        foreach (var doc in new[] { pair.Source, pair.Target })
        {
            var table = new TableDef(target.SheetDefId, EcrCode.Create($"TB{doc.TableDefId}"), Name("Table"), 1,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            SetId(table, doc.TableDefId);

            foreach (var (index, code, type) in new[]
                     {
                         (StringCol, "CSTR", CellDataType.String), (DecimalCol, "CDEC", CellDataType.Decimal),
                         (TotalCol, "CTOT", CellDataType.Decimal), (FormulaCol, "CFRM", allFilled && doc == pair.Source ? CellDataType.Decimal : CellDataType.Formula),
                     })
            {
                var def = new ColumnDef(doc.TableDefId, EcrCode.Create(code), Name(code), index + 1, type);
                SetId(def, doc.ColumnDefIds[index]);
                table.AddColumn(def);
                columns[def.Id] = def;
            }

            if (withColumnFormula && doc == pair.Target)
            {
                var formula = new FormulaDef(table.Id, FormulaScope.Column, "[CDEC] * 2", ExpressionDialect.Template);
                SetId(formula, ColumnFormulaId);
                formula.AssignColumn(doc.ColumnDefIds[FormulaCol]);
                formula.SetEvaluationOrder(1);
                table.AddFormula(formula);
            }

            // R15b-1: ціль Rollup має ВЛАСНИЙ вираз (валідатор вимагає Formula-колонку), напр. `[CDEC] * 0`.
            if (targetOwnExpression is not null && doc == pair.Target)
            {
                var own = new FormulaDef(table.Id, FormulaScope.Column, targetOwnExpression, ExpressionDialect.Template);
                SetId(own, TargetOwnFormulaId);
                own.AssignColumn(doc.ColumnDefIds[FormulaCol]);
                own.SetEvaluationOrder(1);
                table.AddFormula(own);
            }

            if (withTargetFormula && doc == pair.Target)
            {
                var overTarget = new FormulaDef(table.Id, FormulaScope.Column, "[CFRM] * 2", ExpressionDialect.Template);
                SetId(overTarget, TargetFormulaId);
                overTarget.AssignColumn(doc.ColumnDefIds[TotalCol]);
                overTarget.SetEvaluationOrder(2);
                table.AddFormula(overTarget);
            }

            sheet.AddTable(table);
        }

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: target.TemplateVersionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: columns, RowsByKey: new Dictionary<(int, string), RowDef>())
        {
            HasActiveRollupOrCheck = flag,
        };

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(target.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);
        return metadata;
    }

    private static void SetId(object entity, int id)
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    private async Task<decimal?> NumericAsync(TestDocument doc, long rowId, int column)
    {
        var result = await ScalarAsync(
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} " +
            $"AND TableRowId = {rowId} AND ColumnDefId = {doc.ColumnDefIds[column]}");
        return result is null or DBNull ? null : (decimal)result;
    }

    private async Task<bool> IsCalculatedAsync(TestDocument doc, long rowId, int column)
        => (bool?)await ScalarAsync(
            $"SELECT IsCalculated FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} " +
            $"AND TableRowId = {rowId} AND ColumnDefId = {doc.ColumnDefIds[column]}") == true;

    private async Task<object?> ScalarAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        return await command.ExecuteScalarAsync();
    }

    private EcrDbContext CreateContext(List<string> executed)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .LogTo(executed.Add, [RelationalEventId.CommandExecuted])
            .Options);

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>What is derived from a version is read every time; the rest is as in the other tests.</summary>
    internal sealed class LoadingCache(IMetadataCache inner) : IMetadataCache
    {
        public Task<TemplateVersionSnapshot> GetAsync(int templateVersionId, CancellationToken ct) => inner.GetAsync(templateVersionId, ct);

        public Task InvalidateAsync(int templateVersionId, CancellationToken ct) => Task.CompletedTask;

        public Task<T> GetDerivedAsync<T>(
            int templateVersionId, string kind, Func<CancellationToken, Task<T>> load, CancellationToken ct, Func<T, bool>? shortLived = null)
            where T : class
            => load(ct);
    }

    private sealed class FixedClock(DateTime utcNow) : IClock
    {
        public DateTime UtcNow { get; } = utcNow;
    }
}
