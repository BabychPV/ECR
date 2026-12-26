using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>Чиста функція Check і знахідки панелі валідації (D-230, схеми — ПРИПУЩЕННЯ).</summary>
public sealed class CheckEvaluatorTests
{
    private static CheckSpec Spec(string tol, CheckToleranceKind kind = CheckToleranceKind.Abs, CheckSeverity sev = CheckSeverity.Warn)
        => new("Fact", "Total", decimal.Parse(tol, System.Globalization.CultureInfo.InvariantCulture), kind, sev);

    [Theory]
    [InlineData("10", "10", "0", true)]
    [InlineData("10", "10.5", "0.5", true)]   // рівність допуску — Pass (≤, не <)
    [InlineData("10", "10.51", "0.5", false)]
    [InlineData("10.5", "10", "0.5", true)]   // знак відхилення не важливий
    [InlineData("9.49", "10", "0.5", false)]
    [InlineData("10", "10.01", "0", false)]
    public void Abs_допуск_включно_і_за_модулем(string left, string right, string tol, bool pass)
    {
        var r = CheckEvaluator.Evaluate(Spec(tol), decimal.Parse(left, System.Globalization.CultureInfo.InvariantCulture),
            decimal.Parse(right, System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(r.Compared);
        Assert.Equal(pass, r.Passed);
    }

    [Fact]
    public void Rel_допуск_рахується_від_модуля_right_а_не_left()
    {
        // 1% від |right|=200 -> 2; відхилення 2 -> Pass; від left=202 було б 2.02 — інше місце межі.
        var spec = Spec("0.01", CheckToleranceKind.Rel);
        Assert.True(CheckEvaluator.Evaluate(spec, 202m, 200m).Passed);
        Assert.False(CheckEvaluator.Evaluate(spec, 202.01m, 200m).Passed);
        Assert.Equal(2m, CheckEvaluator.Evaluate(spec, 202m, 200m).Allowed);
        Assert.True(CheckEvaluator.Evaluate(spec, -202m, -200m).Passed);
    }

    [Fact]
    public void Abs_і_Rel_дають_різний_результат_на_тих_самих_числах()
    {
        Assert.False(CheckEvaluator.Evaluate(Spec("0.01", CheckToleranceKind.Abs), 202m, 200m).Passed);
        Assert.True(CheckEvaluator.Evaluate(Spec("0.01", CheckToleranceKind.Rel), 202m, 200m).Passed);
    }

    [Fact]
    public void Rel_при_right_нуль_вимагає_точної_рівності()
    {
        Assert.True(CheckEvaluator.Evaluate(Spec("0.5", CheckToleranceKind.Rel), 0m, 0m).Passed);
        Assert.False(CheckEvaluator.Evaluate(Spec("0.5", CheckToleranceKind.Rel), 0.01m, 0m).Passed);
    }

    [Fact]
    public void Порожнє_значення_не_порівнюється()
    {
        Assert.False(CheckEvaluator.Evaluate(Spec("0"), null, 1m).Compared);
        Assert.False(CheckEvaluator.Evaluate(Spec("0"), 1m, null).Compared);
        Assert.True(CheckEvaluator.Evaluate(Spec("0"), null, null).Passed);
    }

    [Theory]
    [Trait("Requirement", "A2-04")]
    [InlineData("en", "source row S2")]
    [InlineData("ru", "строка источника S2")]
    [InlineData("kz", "дереккөз жолы S2")]
    public void A2_04_три_рядки_джерела_проти_одного_приймача_дають_розрізнювані_повідомлення(string lang, string s2Fragment)
    {
        // Сценарій A2-04: Check Block без ключів, джерело 3 рядки (7 / 9 / 7), приймач 1 рядок (8).
        var spec = Spec("0", sev: CheckSeverity.Block);
        var source = new[] { Row("S1", "x", fact: 7m), Row("S2", "x", fact: 9m), Row("S3", "x", fact: 7m) };
        var f = CheckEvaluator.Failures(new RelationMatchSpec([]), spec, source, [Row("TOT", "x", total: 8m)]);

        var messages = CheckEvaluator.ToMessages("CHK_TOT_v5", 42, spec, f, lang, sourceTableDefId: 7);

        // Алгоритм не змінено: три знахідки, усі на тій самій адресі приймача.
        Assert.Equal(3, messages.Count);
        Assert.All(messages, m => Assert.Equal(("TOT", "Total", ValidationSeverity.Error), (m.RowKey, m.ColumnCode, m.Severity)));
        // ⛔ Головне: тексти різні (раніше S1 і S3 давали буквально однаковий рядок) і кожен називає свій рядок джерела.
        Assert.Equal(3, messages.Select(m => m.Message).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(["S1", "S2", "S3"], messages.Select(m => m.Params!["sourceRow"]));
        Assert.Contains(s2Fragment, messages[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "A2-04")]
    public void A2_04_повністю_однакові_знахідки_зводяться_в_одну()
    {
        // Той самий рядок джерела з двох екземплярів таблиці (раннер зливає екземпляри в один перелік рядків).
        var spec = Spec("0");
        var f = CheckEvaluator.Failures(new RelationMatchSpec([]), spec, [Row("S1", "x", fact: 7m), Row("S1", "x", fact: 7m), Row("S1", "x", fact: 6m)], [Row("TOT", "x", total: 8m)]);
        Assert.Equal(3, f.Count);

        var messages = CheckEvaluator.ToMessages("CHK", 1, spec, f, "en");

        // Дубль зведено; інше значення того самого рядка — окрема знахідка, не ховається.
        Assert.Equal(["7", "6"], messages.Select(m => m.Params!["leftValue"]));
    }

    private static RelationRow Row(string key, string unit, decimal? fact = null, decimal? total = null)
        => new(key,
            new Dictionary<string, decimal?> { ["Fact"] = fact, ["Total"] = total },
            new Dictionary<string, string?> { ["Unit"] = unit });

    private static readonly RelationMatchSpec ByUnit = new([new RelationKey("Unit", "Unit")]);

    [Fact]
    public void Failures_зіставляє_за_ключем_і_віддає_лише_порушення()
    {
        var source = new[] { Row("s1", "A", fact: 10m), Row("s2", "B", fact: 5m), Row("s3", "C", fact: 7m) };
        var target = new[] { Row("tA", "A", total: 10m), Row("tB", "B", total: 9m) };

        var f = CheckEvaluator.Failures(ByUnit, Spec("0"), source, target);

        var one = Assert.Single(f);
        Assert.Equal("tB", one.TargetRowKey);
        Assert.Equal("s2", one.SourceRowKey);
        Assert.Equal(4m, one.Result.Deviation);
    }

    [Fact]
    public void Failures_порожній_keys_лише_для_однорядкового_приймача()
    {
        var source = new[] { Row("s1", "A", fact: 1m), Row("s2", "A", fact: 2m) };
        var none = new RelationMatchSpec([]);

        Assert.Equal(2, CheckEvaluator.Failures(none, Spec("0"), source, [Row("t", "x", total: 100m)]).Count);
        Assert.Empty(CheckEvaluator.Failures(none, Spec("0"), source, [Row("t1", "x", total: 100m), Row("t2", "x", total: 100m)]));
    }

    [Theory]
    [InlineData(CheckSeverity.Block, ValidationSeverity.Error)]
    [InlineData(CheckSeverity.Warn, ValidationSeverity.Warning)]
    [InlineData(CheckSeverity.Info, ValidationSeverity.Info)]
    public void Серйозність_відображається_у_рівень_панелі_і_не_блокує_збереження(CheckSeverity s, ValidationSeverity expected)
    {
        var spec = Spec("0", sev: s);
        var f = CheckEvaluator.Failures(ByUnit, spec, [Row("s", "A", fact: 1m)], [Row("t", "A", total: 2m)]);

        var m = Assert.Single(CheckEvaluator.ToMessages("REL1", 42, spec, f, "en"));

        Assert.Equal(expected, m.Severity);
        Assert.Equal("REL-REL1", m.RuleCode);
        Assert.Equal(42, m.TableDefId);
        Assert.Equal("t", m.RowKey);
        Assert.Equal("Total", m.ColumnCode);
        Assert.False(m.BlocksSave);
    }

    [Theory]
    [InlineData("en", "deviation 1")]
    [InlineData("ru", "отклонение 1")]
    [InlineData("kz", "ауытқу 1")]
    public void Текст_знахідки_за_мовою_запиту(string lang, string fragment)
    {
        var spec = Spec("0");
        var f = CheckEvaluator.Failures(ByUnit, spec, [Row("s", "A", fact: 1m)], [Row("t", "A", total: 2m)]);
        Assert.Contains(fragment, Assert.Single(CheckEvaluator.ToMessages("R", 1, spec, f, lang)).Message);
    }

    [Fact]
    public void T2_07_знахідка_несе_ключ_каталогу_і_підстановки_для_локалізації_на_читанні()
    {
        var spec = Spec("0.1", CheckToleranceKind.Rel);
        var f = CheckEvaluator.Failures(ByUnit, spec, [Row("s", "A", fact: 1m)], [Row("t", "A", total: 2m)]);

        var m = Assert.Single(CheckEvaluator.ToMessages("R", 1, spec, f, "ru", sourceTableDefId: 7));

        Assert.Equal(ValidationMessageTemplates.CheckMismatchRow, m.MessageKey);
        Assert.Equal("Fact", m.Params!["left"]);
        Assert.Equal("s", m.Params["sourceRow"]);
        Assert.Equal("1", m.Params["leftValue"]);
        Assert.Equal("Total", m.Params["right"]);
        Assert.Equal("2", m.Params["rightValue"]);
        Assert.Equal("1", m.Params["deviation"]);
        Assert.Equal("0.2", m.Params["allowed"]);
        Assert.Equal("rel", m.Params["kind"]);
        // Запасний текст — мовою запиту й збігається з рендером шаблону.
        Assert.Equal(ValidationMessageTemplates.Render(ValidationMessageTemplates.CheckMismatchRow, "ru", m.Params), m.Message);
        // Адреса джерела лишається: за нею читач без права на джерело отримує знеособлене.
        Assert.Equal(7, m.SourceTableDefId);
    }

    // ── RelationCheckRunner: від комірок до знахідок ────────────────────────────

    private sealed class World
    {
        public required ITemplateVersionStore Store { get; init; }
        public required ICellStore Cells { get; init; }
        public required IRowStore Rows { get; init; }
        public required IMetadataCache Metadata { get; init; }
        public required IReadOnlyList<TableInstanceRef> Instances { get; init; }
    }

    private static readonly PeriodKey Period = PeriodKey.Parse(202601);

    private static World Build(string? mapJson, bool active = true, TableRelationKind kind = TableRelationKind.Check,
        decimal? sourceFact = 10m, decimal targetTotal = 10.4m, string? factDefault = null)
    {
        var b = new TemplateBuilder { TemplateVersionId = 7 };
        var sheet = b.Sheet("S");
        var src = b.Table(sheet, "SRC");
        var tgt = b.Table(sheet, "TGT");
        var srcFact = b.Column(src, "Fact");
        srcFact.SetPresentation(factDefault, null, null);
        var srcUnit = b.Column(src, "Unit", CellDataType.String);
        var tgtTotal = b.Column(tgt, "Total");
        var tgtUnit = b.Column(tgt, "Unit", CellDataType.String);

        var relation = new TableRelationDef(
            Ecr.Domain.ValueObjects.EcrCode.Create("REL1"), src.Id, tgt.Id, kind,
            """{"keys":[{"source":"Unit","target":"Unit"}]}""");
        relation.Update(src.Id, tgt.Id, kind, relation.MatchJson, mapJson, 0, active);

        var store = Substitute.For<ITemplateVersionStore>();
        store.ListTableRelationsAsync(7, Arg.Any<CancellationToken>())
            .Returns(new List<TableRelationDef> { relation });

        var srcInstance = new TableInstanceRef(100, 1, src.Id, 7, Period.Value);
        var tgtInstance = new TableInstanceRef(200, 1, tgt.Id, 7, Period.Value);
        var ids = new List<long> { 100, 200 };

        var rows = Substitute.For<IRowStore>();
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Period, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [100] = new Dictionary<string, long> { ["R1"] = 1001 },
                [200] = new Dictionary<string, long> { ["R1"] = 2001 },
            });

        CellRecord Num(long row, int col, int table, decimal v)
            => new(new CellAddress(Period, row, col), table, new CellValueData { ValueNumeric = v });
        CellRecord Str(long row, int col, int table, string v)
            => new(new CellAddress(Period, row, col), table, new CellValueData { ValueString = v });

        var cells = Substitute.For<ICellStore>();
        cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Period, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [100] = sourceFact is { } fact
                    ? new[] { Num(1001, srcFact.Id, src.Id, fact), Str(1001, srcUnit.Id, src.Id, "U") }
                    : new[] { Str(1001, srcUnit.Id, src.Id, "U") },
                [200] = new[] { Num(2001, tgtTotal.Id, tgt.Id, targetTotal), Str(2001, tgtUnit.Id, tgt.Id, "U") },
            });

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(7, Arg.Any<CancellationToken>()).Returns(b.Build());

        return new World { Store = store, Cells = cells, Rows = rows, Metadata = metadata, Instances = [srcInstance, tgtInstance] };
    }

    private static Task<IReadOnlyList<ValidationMessage>> Run(World w, string lang = "en", bool withDefaults = false)
        => RelationCheckRunner.RunAsync(
            w.Store, w.Cells, w.Rows, w.Metadata, w.Instances, Period, lang, CancellationToken.None,
            withDefaults ? new Ecr.Application.Recalculation.ColumnDefaultValues(w.Metadata, Substitute.For<IRegistryStore>()) : null);

    private const string Block = """{"left":"Fact","right":"Total","tolerance":"0.1","toleranceKind":"abs","severity":"Block"}""";

    [Fact]
    public async Task Runner_віддає_Error_для_Block_коли_відхилення_більше_допуску()
    {
        var m = Assert.Single(await Run(Build(Block)));
        Assert.Equal(ValidationSeverity.Error, m.Severity);
        Assert.Equal("R1", m.RowKey);
        Assert.Equal("Total", m.ColumnCode);
    }

    [Fact]
    [Trait("Requirement", "C-5")]
    public async Task Runner_порівнює_дефолт_незаповненої_комірки_джерела()
    {
        // Fact не заповнено, DefaultValue = 10, Total = 10.4 → відхилення 0.4 > 0.1. Мутація: прибрати Complete — порожньо.
        var m = Assert.Single(await Run(Build(Block, sourceFact: null, factDefault: "10"), withDefaults: true));

        Assert.Equal(ValidationSeverity.Error, m.Severity);
    }

    [Fact]
    [Trait("Requirement", "C-5")]
    public async Task Runner_без_дефолту_порожня_комірка_не_порівнюється()
        => Assert.Empty(await Run(Build(Block, sourceFact: null, factDefault: "10")));

    /// <summary>R4: a row added after the approval of the month is not compared, be it the source or the target of the relation.</summary>
    /// <remarks>MUTATION: do not call <c>LateRows.LeaveOutAsync</c> in <c>RelationCheckRunner.RunAsync</c> - the finding stays.</remarks>
    [Theory]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData(1001L)] // the row of the source
    [InlineData(2001L)] // the row of the target
    public async Task Runner_does_not_compare_a_row_added_after_the_approval_of_the_month(long late)
    {
        var w = Build(Block);
        Assert.Single(await Run(w));

        w.Rows.GetLateRowIdsAsync(
                Arg.Any<IReadOnlyCollection<long>>(), Period, Arg.Is(Ecr.Application.Security.LateRowsOf.Month), Arg.Any<CancellationToken>())
            .Returns(new HashSet<long> { late });

        Assert.Empty(await Run(w));
    }

    [Fact]
    public async Task Runner_нічого_не_віддає_в_межах_допуску()
        => Assert.Empty(await Run(Build(Block, targetTotal: 10.1m)));

    [Theory]
    [InlineData(false, TableRelationKind.Check)]
    [InlineData(true, TableRelationKind.Rollup)]
    [InlineData(true, TableRelationKind.Mirror)]
    public async Task Runner_без_активного_Check_не_читає_ні_комірок_ні_рядків(bool active, TableRelationKind kind)
    {
        var w = Build(Block, active, kind);

        Assert.Empty(await Run(w));

        await w.Cells.DidNotReceiveWithAnyArgs().ReadSlicesAsync(default!, default(PeriodKey), default);
        await w.Rows.DidNotReceiveWithAnyArgs().GetRowIdsBatchAsync(default!, default, default);
    }

    [Fact]
    public async Task Runner_пропускає_зв_язок_зі_збереженою_раніше_хибною_схемою()
        => Assert.Empty(await Run(Build("""{"left":"Fact","right":"Total","severity":"Fatal"}""")));

    private static RelationRow Row(string key)
        => new(key, new Dictionary<string, decimal?>(), new Dictionary<string, string?>());

    [Theory]
    [InlineData(1, 3, true)]   // A2-03: без ключів і приймач із трьох рядків - підказка
    [InlineData(1, 0, true)]
    [InlineData(1, 1, false)]  // один рядок приймача - Check працює, підказки немає
    [InlineData(0, 3, false)]  // у джерелі немає рядків - нічого пояснювати
    public void A2_03_Check_без_ключів_дає_інформаційну_підказку_лише_коли_нічого_не_порівняно(int sources, int targets, bool expected)
    {
        var notice = CheckEvaluator.NoKeysNotice(
            "CHK", 7, new RelationMatchSpec([]),
            [.. Enumerable.Range(0, sources).Select(i => Row("s" + i))],
            [.. Enumerable.Range(0, targets).Select(i => Row("t" + i))],
            "en");

        Assert.Equal(expected, notice is not null);
        if (notice is not null)
        {
            Assert.Equal(ValidationSeverity.Info, notice.Severity);
            Assert.False(notice.BlocksSave);
            Assert.Equal(ValidationMessageTemplates.CheckNoKeys, notice.MessageKey);
            Assert.Equal(targets.ToString(System.Globalization.CultureInfo.InvariantCulture), notice.Params!["targetRows"]);
            Assert.Contains($"it has {targets}", notice.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A2_03_Check_із_ключами_підказки_не_дає()
        => Assert.Null(CheckEvaluator.NoKeysNotice(
            "CHK", 7, new RelationMatchSpec([new RelationKey("A", "A")]), [Row("s")], [Row("t1"), Row("t2")], "en"));

    [Theory]
    [InlineData("en", "(added by a user)")]
    [InlineData("ru", "(добавлена пользователем)")]
    [InlineData("kz", "(пайдаланушы қосқан)")]
    public void RowLabel_Check_службовий_ключ_рядка_джерела_не_потрапляє_в_текст(string lang, string marker)
    {
        // integ-row-label-messages: рядок, доданий людиною, має ключ-GUID; текст каже «added by a user», не 32 символи.
        const string guid = "adc95dc2bdb84fa0bce2d80e0defc581";
        var spec = Spec("0");
        var f = CheckEvaluator.Failures(new RelationMatchSpec([]), spec, [Row(guid, "x", fact: 7m)], [Row("TOT", "x", total: 8m)]);

        var message = Assert.Single(CheckEvaluator.ToMessages("CHK", 1, spec, f, lang));

        Assert.DoesNotContain(guid, message.Message, StringComparison.Ordinal);
        Assert.Contains(marker, message.Message, StringComparison.Ordinal);
        // Збережені підстановки лишають ключ (на читанні `Localize` знову його ховає).
        Assert.Equal(guid, message.Params!["sourceRow"]);
        Assert.DoesNotContain(guid, ValidationMessageTemplates.Localize(message, lang, null).Message, StringComparison.Ordinal);
    }
}
