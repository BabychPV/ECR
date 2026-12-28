// tests/Ecr.Application.Tests/Documents/GetValidationResultHandlerTests.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// B-11 follow-up: <c>GetValidationResultHandler</c> має перерезолвити
/// <c>Message</c> мовою ПОТОЧНОГО читача, а не довіряти тексту, збереженому
/// мовою того, хто востаннє запустив перевірку.
/// </summary>
public sealed class GetValidationResultHandlerTests
{
    private const long DocumentId = 700;
    private const int Period = 202601;
    private const int TemplateVersionId = 2;
    private const int TableDefId = 3;
    private const string ColumnCode = "Volume";

    private readonly IValidationResultStore _results = Substitute.For<IValidationResultStore>();
    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();

    public GetValidationResultHandlerTests()
    {
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Document.View").Build());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());

        _documents.GetTemplateVersionIdAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(TemplateVersionId);

        // A reader without denies, by the structure the test has at the time of the call.
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(async _ => ReadScopes.Everything(await _metadata.GetAsync(TemplateVersionId, CancellationToken.None)));
    }

    private readonly IUiStringCatalog _catalog = Substitute.For<IUiStringCatalog>();

    private GetValidationResultHandler Handler() => new(_results, _documents, _metadata, _access, _user, _versions, _catalog);

    private static SheetDef SheetWithRule(string ruleCode, LocalizedText message)
    {
        var sheet = new SheetDef(2, EcrCode.Create("Water"), Text("Water"), 1);
        var table = new TableDef(TableDefId, EcrCode.Create("T3"), Text("T3"), 1,
                                  TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        SetId(table, TableDefId);

        // The column the findings name: a finding at a column the structure does not have is not shown to anyone.
        var column = new ColumnDef(TableDefId, EcrCode.Create(ColumnCode), Text(ColumnCode), 1, CellDataType.Decimal);
        SetId(column, 31);
        table.AddColumn(column);
        sheet.AddTable(table);

        table.AddValidationRule(new ValidationRule(
            TableDefId, EcrCode.Create(ruleCode), ValidationSeverity.Error, scope: 1, "true", message));

        return sheet;
    }

    private void SetSnapshot(SheetDef sheet)
    {
        _metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(TemplateVersionId, 0, [sheet],
                new Dictionary<int, ColumnDef>(),
                new Dictionary<(int, string), RowDef>()));
    }

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T e, int id) where T : Domain.Abstractions.Entity<int>
        => typeof(Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(e, id);

    private static ValidationMessage StoredMessage(string ruleCode, string message)
        => new(ValidationSeverity.Error, ruleCode, message, TableDefId, "row-1", ColumnCode, BlocksSave: true);

    /// <summary>Names of the cases.</summary>
    public static TheoryData<string> SharedCases() => [.. SharedNumberCases.Names()];

    /// <summary>The same check decides about a number shared by the year as in the list of documents: both read one file of cases.</summary>
    /// <remarks>Mutation: decide for each number by its newest finding - "each check has another number" and the two "gone" are red.
    /// Proven red in both classes, here and in the list: the month with the most numbers decides, not the last check (4 cases: "the last check is saved
    /// first", "corrected in one month, checked again in the other: gone", "corrected, the month that found it checked again: gone", "the older check has
    /// more"); a submitted month decides too ("the last check is of a submitted month"); of two checks at one time the later month decides ("one time, a
    /// clean check does not take it away", "one time, the earlier month has more").</remarks>
    [Theory]
    [MemberData(nameof(SharedCases))]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "F03")]
    public async Task The_same_check_decides_about_a_shared_number_as_in_the_list(string name)
    {
        var (checks, errors, warnings) = SharedNumberCases.Of(name);
        var sheet = SheetWithRule("RULE", Text("unused"));
        SetId(sheet, 7);
        SetSnapshot(sheet);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.RoutesComputedVersion(Arg.Any<int>()).Returns(true);
        router.YearPeriodKeysAsync(AccessBuilder.ProjectId, 2026, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([202601, 202602]));
        router.GetDocumentAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(DocumentId, AccessBuilder.ProjectId, TemplateVersionId));
        _documents.GetTemplateVersionIdForPeriodAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(TemplateVersionId);
        var submitted = checks.Where(c => c.Submitted).Select(c => new Ecr.Domain.Entities.Workflow.ApprovalState(DocumentId, 7, 202600 + c.Month)).ToList();
        submitted.ForEach(s => s.Submit(1, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)));
        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSheetsForPeriodsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(submitted.ToDictionary(s => s.PeriodKey, s => (IReadOnlyList<Ecr.Domain.Entities.Workflow.ApprovalState>)[s]));
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesOfPeriodsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(checks.DistinctBy(c => c.Month).Where(c => c.HasTables).ToDictionary(
                c => 202600 + c.Month,
                c => (IReadOnlyList<TableInstanceRef>)[new TableInstanceRef(c.Month, DocumentId, TableDefId, TemplateVersionId, 202600 + c.Month)]));
        foreach (var check in checks)
        {
            // Of two checks of one month the store gives the last: the later call here replaces the earlier.
            var found = check.Rows.Select(r => new ValidationMessage(r.Severity, UnitLimitIssues.RuleCode, "140 is not possible.", TableDefId, r.Row, ColumnCode, false)
            {
                Params = new Dictionary<string, string> { [UnitLimitIssues.SharedParameter] = "7" },
            });
            _results.GetLatestAsync(DocumentId, 202600 + check.Month, Arg.Any<CancellationToken>()).Returns(new ValidationSummary(
                DocumentId, 202600 + check.Month, new DateTime(2026, 3, 1, check.At, 0, 0, DateTimeKind.Utc), 1, 0, 0, JsonSerializer.Serialize(found)));
        }

        await using var services = new ServiceCollection()
            .AddSingleton(_results).AddSingleton(_documents).AddSingleton(_metadata).AddSingleton(_access).AddSingleton(_user).AddSingleton(_versions)
            .AddSingleton(_catalog).AddSingleton(router).AddSingleton(workflow).AddSingleton(rows)
            .BuildServiceProvider();
        var year = await ActivatorUtilities.CreateInstance<GetValidationResultHandler>(services)
            .ReadYearAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.Equal(
            (errors, warnings),
            (year!.Messages.Count(m => m.Message.Severity == ValidationSeverity.Error), year.Messages.Count(m => m.Message.Severity == ValidationSeverity.Warning)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-5.19")]
    public async Task UAT_0811_d4_збережений_результат_несе_момент_прогону_і_коли_зауважень_немає()
    {
        // ✎ UAT 08.11 (d4): порожній Issues казав «нічого не знайдено», але не КОЛИ. Момент прогону — з підсумку.
        var runAt = new DateTime(2026, 11, 8, 9, 15, 0, DateTimeKind.Utc);
        _results.GetLatestAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(DocumentId, Period, runAt, 0, 0, 0, "[]"));

        var result = await Handler().ReadAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Empty(result!.Messages);
        Assert.Equal(runAt, result.RunAt);
    }

    /// <summary>
    /// January stands on one version of the template and February on the next: a number shared by the year is found under two ids of its table and is
    /// one number. It is named with the first month whose sheet is not submitted, and with the table of that month. January calls it a warning and
    /// February an error: the last check of a month that is not submitted decides, as in the list of documents.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "F03")]
    [InlineData(false, 202601, 13)]
    [InlineData(true, 202602, 23)]
    [InlineData(false, 202601, 13, "VolumeNew")]
    [InlineData(true, 202602, 23, "VolumeNew")]
    [InlineData(false, 202601, 13, ColumnCode, true)]
    [InlineData(true, 202602, 23, ColumnCode, true)]
    public async Task A_number_shared_by_the_year_is_named_once_when_the_months_have_two_versions(
        bool januarySubmitted, int month, int table, string februaryColumn = ColumnCode, bool januaryLast = false)
    {
        int[] months = [202601, 202602];
        _user.Language.Returns("en");
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.RoutesComputedVersion(Arg.Any<int>()).Returns(true);
        router.YearPeriodKeysAsync(AccessBuilder.ProjectId, 2026, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<int>>(months));
        var sheets = new List<SheetDef>();
        foreach (var (key, i) in months.Select((m, i) => (m, i)))
        {
            var (versionId, sheetId, tableId) = (i + 1, (i * 10) + 12, (i * 10) + 13);
            var sheet = new SheetDef(versionId, EcrCode.Create("Water"), Text("Water"), 1);
            SetId(sheet, sheetId);
            var def = new TableDef(sheetId, EcrCode.Create("T3"), Text("T3"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            SetId(def, tableId);
            var code = i == 0 ? ColumnCode : februaryColumn;
            var column = new ColumnDef(tableId, EcrCode.Create(code), Text(code), 1, CellDataType.Decimal);
            SetId(column, tableId + 100);
            def.AddColumn(column);
            sheet.AddTable(def);
            sheets.Add(sheet);
            _metadata.GetAsync(versionId, Arg.Any<CancellationToken>()).Returns(Snapshot(versionId, sheet));
            _documents.GetTemplateVersionIdForPeriodAsync(DocumentId, key, Arg.Any<CancellationToken>()).Returns(versionId);
            router.GetDocumentAsync(DocumentId, new PeriodKey(key), Arg.Any<CancellationToken>())
                .Returns(new MonthRoutingDocument(DocumentId, AccessBuilder.ProjectId, versionId));
            var found = new ValidationMessage(i == 0 ? ValidationSeverity.Warning : ValidationSeverity.Error, UnitLimitIssues.RuleCode, "140 is not possible.", tableId, "row-1", code, false)
            {
                Params = new Dictionary<string, string>
                {
                    [UnitLimitIssues.SharedParameter] = sheetId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            };
            _results.GetLatestAsync(DocumentId, key, Arg.Any<CancellationToken>()).Returns(new ValidationSummary(
                DocumentId, key, new DateTime(2026, 3, i == 0 && januaryLast ? 3 : 1 + i, 8, 0, 0, DateTimeKind.Utc), 1, 0, 0, JsonSerializer.Serialize<ValidationMessage[]>([found])));
        }

        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(ReadScopes.Everything(Snapshot(1, [.. sheets])));
        var january = new Ecr.Domain.Entities.Workflow.ApprovalState(DocumentId, 12, months[0]);
        if (januarySubmitted)
        {
            january.Submit(1, new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc));
        }

        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSheetsForPeriodsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<Ecr.Domain.Entities.Workflow.ApprovalState>> { [months[0]] = [january] });

        // The move of February renamed the column: what says so are the pairs kept by the moves of the project.
        var paths = Substitute.For<IColumnPathMapper>();
        paths.LineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>().ToDictionary(id => id, _ => (IReadOnlyList<int>)[113, 123]));

        await using var services = new ServiceCollection()
            .AddSingleton(_results).AddSingleton(_documents).AddSingleton(_metadata).AddSingleton(_access).AddSingleton(_user).AddSingleton(_versions)
            .AddSingleton(_catalog).AddSingleton(router).AddSingleton(workflow).AddSingleton(paths)
            .BuildServiceProvider();
        var year = await ActivatorUtilities.CreateInstance<GetValidationResultHandler>(services)
            .ReadYearAsync(DocumentId, new PeriodKey(months[0]), CancellationToken.None);

        var named = Assert.Single(year!.Messages);
        Assert.Equal(
            (month, table, januarySubmitted ? februaryColumn : ColumnCode), (named.PeriodKey, named.Message.TableDefId, named.Message.ColumnCode));
        Assert.Equal(januaryLast && !januarySubmitted ? ValidationSeverity.Warning : ValidationSeverity.Error, named.Message.Severity);
        await paths.Received(februaryColumn == ColumnCode ? 0 : 1)
            .LineageAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());

        static TemplateVersionSnapshot Snapshot(int versionId, params SheetDef[] of)
            => new(versionId, 0, of, new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "B-11")]
    [Trait("Requirement", "ФВ-5.6")]
    public async Task Підсумок_повертається_мовою_читача_а_не_автора_перевірки()
    {
        // Збережений текст — мовою АВТОРА запуску (ru), як його поклав
        // ValidateDocumentHandler.
        var stored = new List<ValidationMessage> { StoredMessage("REQ", "Обязательное поле") };
        _results.GetLatestAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(DocumentId, Period, DateTime.UtcNow, 1, 0, 0, JsonSerializer.Serialize(stored)));

        // Живий знімок версії несе ОБИДВА переклади правила.
        var ruleMessage = new LocalizedText(new Dictionary<string, string>
        {
            ["en"] = "Field is required",
            ["ru"] = "Обязательное поле",
        });
        SetSnapshot(SheetWithRule("REQ", ruleMessage));

        // Читач — англомовний.
        _user.Language.Returns("en");

        var result = await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.NotNull(result);
        var message = Assert.Single(result!);
        // Мутаційний доказ: якби перерезолву не було, тут лишився б
        // збережений "Обязательное поле" — саме той рядок, що впав би, якби
        // прибрати виклик rule.MessageL10n.Get(language) з фікса.
        Assert.Equal("Field is required", message.Message);
        Assert.NotEqual("Обязательное поле", message.Message);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "B-11")]
    [Trait("Requirement", "ФВ-5.6")]
    public async Task Правило_видалене_з_часу_перевірки_лишає_збережений_текст()
    {
        // Код правила в збережених повідомленнях ("OLD") відсутній у
        // поточному знімку версії (правило перейменували чи видалили).
        var stored = new List<ValidationMessage> { StoredMessage("OLD", "Застаріле повідомлення") };
        _results.GetLatestAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(DocumentId, Period, DateTime.UtcNow, 1, 0, 0, JsonSerializer.Serialize(stored)));

        // Знімок несе інше правило ("REQ"), не те, що в збережених даних.
        SetSnapshot(SheetWithRule("REQ", Text("Field is required")));

        _user.Language.Returns("en");

        var result = await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.NotNull(result);
        var message = Assert.Single(result!);
        // Запасний варіант: збережений текст, БЕЗ винятку.
        Assert.Equal("Застаріле повідомлення", message.Message);
    }

    private static Dictionary<string, string> CheckParams() => new Dictionary<string, string>
    {
        ["left"] = "QTY", ["leftValue"] = "50", ["right"] = "QTY", ["rightValue"] = "100.5",
        ["deviation"] = "50.5", ["allowed"] = "1.005", ["kind"] = "rel",
    };

    // Збережено автором запуску мовою ru: готовий текст — лише запасний, ключ + підстановки — джерело правди.
    private static ValidationMessage StoredCheck() => StoredMessage("REL-CHK1", "Сверка: QTY = 50 не сходится с QTY = 100.5: отклонение 50.5, допустимо 1.005 (rel).")
        with
    {
        Severity = ValidationSeverity.Warning,
        BlocksSave = false,
        MessageKey = ValidationMessageTemplates.CheckMismatch,
        Params = CheckParams(),
    };

    private void StoreAndSnapshot(params ValidationMessage[] stored)
    {
        _results.GetLatestAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(DocumentId, Period, DateTime.UtcNow, 0, 1, 0, JsonSerializer.Serialize(stored.ToList())));
        SetSnapshot(SheetWithRule("REQ", Text("Field is required")));
    }

    [Theory]
    [InlineData("en", "Check: QTY = 50 does not match QTY = 100.5: deviation 50.5, allowed 1.005 (rel).")]
    [InlineData("ru", "Сверка: QTY = 50 не сходится с QTY = 100.5: отклонение 50.5, допустимо 1.005 (rel).")]
    [InlineData("kz", "Салыстыру: QTY = 50 мәні QTY = 100.5 мәніне сәйкес келмейді: ауытқу 50.5, рұқсат етілгені 1.005 (rel).")]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "T2-07")]
    public async Task Check_зберігається_з_ключем_і_віддається_мовою_читача_а_не_автора(string reader, string expected)
    {
        StoreAndSnapshot(StoredCheck());
        _user.Language.Returns(reader);

        // Каталог без ключа (сід не накочено): працюють запасні шаблони коду.
        _catalog.GetAsync(reader, Arg.Any<CancellationToken>()).Returns(new UiStringCatalog(reader, 1, new Dictionary<string, string>()));

        var result = await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.Equal(expected, Assert.Single(result!).Message);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "T2-07")]
    public async Task Текст_каталогу_мовою_читача_має_пріоритет_над_запасним_шаблоном()
    {
        StoreAndSnapshot(StoredCheck());
        _user.Language.Returns("kz");
        _catalog.GetAsync("kz", Arg.Any<CancellationToken>()).Returns(new UiStringCatalog("kz", 1, new Dictionary<string, string>
        {
            [ValidationMessageTemplates.CheckMismatch] = "ADMIN {left}={leftValue} vs {right}={rightValue} ({kind})",
        }));

        var result = await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.Equal("ADMIN QTY=50 vs QTY=100.5 (rel)", Assert.Single(result!).Message);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "T2-07")]
    public async Task Структурне_повідомлення_про_обовязкову_колонку_віддається_мовою_читача()
    {
        var stored = StoredMessage("ECR-CELL-0422", "Column \"QTY\" is required.") with
        {
            MessageKey = ValidationMessageTemplates.ColumnRequired,
            Params = new Dictionary<string, string> { ["column"] = "QTY" },
        };
        StoreAndSnapshot(stored);
        _user.Language.Returns("ru");
        _catalog.GetAsync("ru", Arg.Any<CancellationToken>()).Returns(new UiStringCatalog("ru", 1, new Dictionary<string, string>()));

        var result = await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        // The stored code gives way to the header the version has for this column now (fx-names-in-validation).
        Assert.Equal("Колонка «Volume» обязательна.", Assert.Single(result!).Message);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "T2-07")]
    public async Task Старий_результат_без_ключа_віддається_текстом_як_раніше_і_каталог_не_читається()
    {
        StoreAndSnapshot(StoredMessage("REL-CHK1", "Сверка: старий текст"));
        _user.Language.Returns("en");

        var result = await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.Equal("Сверка: старий текст", Assert.Single(result!).Message);
        await _catalog.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "T2-07")]
    public void Формат_збереження_зворотно_сумісний_старий_JSON_читається_новий_несе_ключ_і_підстановки()
    {
        // JSON, записаний ДО змін: жодних полів MessageKey/Params.
        const string legacyJson = """[{"Severity":2,"RuleCode":"REL-X","Message":"old","TableDefId":3,"RowKey":"R1","ColumnCode":"C","BlocksSave":false}]""";
        var legacy = JsonSerializer.Deserialize<List<ValidationMessage>>(legacyJson)!;
        Assert.Equal("old", Assert.Single(legacy).Message);
        Assert.Null(legacy[0].MessageKey);
        Assert.Null(legacy[0].Params);

        var round = JsonSerializer.Deserialize<List<ValidationMessage>>(JsonSerializer.Serialize(new List<ValidationMessage> { StoredCheck() }))!;
        Assert.Equal(ValidationMessageTemplates.CheckMismatch, round[0].MessageKey);
        Assert.Equal("100.5", round[0].Params!["rightValue"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Порожній_перелік_не_ходить_у_метадані()
    {
        _results.GetLatestAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(DocumentId, Period, DateTime.UtcNow, 0, 0, 0, JsonSerializer.Serialize(new List<ValidationMessage>())));

        var result = await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Empty(result!);

        // Дешевий шлях: жодного походу в IDocumentStore/IMetadataCache.
        await _documents.DidNotReceive().GetTemplateVersionIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _metadata.DidNotReceive().GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Перевірку_не_запускали_повертає_null()
    {
        _results.GetLatestAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns((ValidationSummary?)null);

        var result = await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.Null(result);
    }

    // ── ✎ validation-after-recalc (AC-0/1/2) ─────────────────────────────────────────────────────────────

    private IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();

    private GetValidationResultHandler HandlerWithFreshness(CalculationFreshness freshness)
    {
        var sheet = SheetWithRule("REQ", Text("x"));
        SetSnapshot(sheet);
        var snapshot = new TemplateVersionSnapshot(TemplateVersionId, 0, [sheet],
            new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>());
        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new List<TableInstanceRef> { new(500, DocumentId, TableDefId, TemplateVersionId, Period) });
        _methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([5]));
        _methodologies.GetCalculationFreshnessAsync(DocumentId, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(freshness);
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(
                new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
                AccessBuilder.ProjectId, snapshot));
        _user.Language.Returns("en");
        var stored = new List<ValidationMessage>
        {
            new(ValidationSeverity.Error, "ECR-SUB-4221", "stale", TableDefId, null, null, BlocksSave: false,
                MessageKey: Ecr.Application.Workflow.SubmitBlockChecks.StaleMethodologyMessageKey, Params: new Dictionary<string, string>()),
            new(ValidationSeverity.Error, "OTHER", "other finding", TableDefId, null, null, BlocksSave: false),
        };
        _results.GetLatestAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(DocumentId, Period, DateTime.UtcNow, 2, 0, 0, JsonSerializer.Serialize(stored)));

        return new GetValidationResultHandler(_results, _documents, _metadata, _access, _user, _versions, _catalog,
            methodologies: _methodologies, rowStore: _rows);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Після_перерахунку_свіжість_not_stale_збережене_застаріло_знімається_а_решта_лишається()
    {
        var handler = HandlerWithFreshness(new CalculationFreshness(new DateTime(2026, 1, 5, 11, 0, 0, DateTimeKind.Utc), null));

        var result = await handler.ReadAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        // AC-0 + AC-2: застаріле знято, чуже лишилось
        Assert.Equal(["OTHER"], result!.Messages.Select(m => m.RuleCode).ToArray());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Дані_знову_змінили_після_перерахунку_застаріло_лишається()
    {
        var handler = HandlerWithFreshness(new CalculationFreshness(
            new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 5, 11, 0, 0, DateTimeKind.Utc)));

        var result = await handler.ReadAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.Equal(2, result!.Messages.Count);                 // AC-1
        Assert.Contains(result.Messages, m => m.MessageKey == Ecr.Application.Workflow.SubmitBlockChecks.StaleMethodologyMessageKey);
    }

    /// <summary>
    /// R4: the findings of an approved month do not change with a new binding: whether its results are stale is asked for the
    /// methodologies it was approved with, as the grid shows their numbers.
    /// </summary>
    /// <remarks>Mutation: <c>GetMethodologyIdsBoundToTablesAsync</c> for every store in <c>LiveStaleMessagesAsync</c>.</remarks>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task An_approved_month_is_stale_by_the_methodologies_of_its_approval(bool boundAtApproval, bool stale)
    {
        _methodologies = Substitute.For<IMethodologyStore, IApprovedResultBindings>();
        List<ColumnResultBinding> binding = [new(TableDefId, 1, 5, "OUT", "{}", [])];
        ((IApprovedResultBindings)_methodologies)
            .GetResultBindingsWithoutVersionsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new ResultBindings(
                boundAtApproval ? [] : binding,
                [new ApprovedTableBindings(Period, null, TableDefId, boundAtApproval ? binding : [])]));
        var handler = HandlerWithFreshness(new CalculationFreshness(
            new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 5, 11, 0, 0, DateTimeKind.Utc)));

        var result = await handler.ReadAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.Equal(
            stale,
            result!.Messages.Any(m => m.MessageKey == Ecr.Application.Workflow.SubmitBlockChecks.StaleMethodologyMessageKey));
    }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (live b39 A): збережене «документ перераховується» (тимчасові ворота) — кеш: задача завершилась —
    /// зауваження немає; перерахунок ще йде — є. Мутація (локально): у <c>SheetMonthState.Reconcile</c> не замінювати збережені
    /// тимчасові ворота живими — червоний рядок false.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task B39A_збережене_документ_перераховується_рахується_наново(bool stillRunning)
    {
        _ = HandlerWithFreshness(new CalculationFreshness(new DateTime(2026, 1, 5, 11, 0, 0, DateTimeKind.Utc), null));
        var gateMessage = new ValidationMessage(
            ValidationSeverity.Error, "ECR-SUB-4221", "being recalculated", 0, null, null, BlocksSave: false,
            MessageKey: Ecr.Application.Workflow.SourceCascadePendingCheck.OwnRecalculationMessageKey,
            Params: new Dictionary<string, string> { ["periodKey"] = Period.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        var other = new ValidationMessage(ValidationSeverity.Error, "OTHER", "other finding", TableDefId, null, null, BlocksSave: false);
        _results.GetLatestAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(DocumentId, Period, DateTime.UtcNow, 2, 0, 0, JsonSerializer.Serialize(new[] { gateMessage, other })));
        var cascade = Substitute.For<ISourceCascadePendingGate>();
        cascade.GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(stillRunning ? CascadePendingReason.OwnRecalculation : CascadePendingReason.None);
        var handler = new GetValidationResultHandler(_results, _documents, _metadata, _access, _user, _versions, _catalog,
            methodologies: _methodologies, rowStore: _rows, cascadeGate: cascade);

        var result = await handler.ReadAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.Equal(
            stillRunning,
            result!.Messages.Any(m => m.MessageKey == Ecr.Application.Workflow.SourceCascadePendingCheck.OwnRecalculationMessageKey));
        Assert.Contains(result.Messages, m => m.RuleCode == "OTHER");
    }

    // ── ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-0/AC-1): річне читання — період частина ключа знахідки ──────────

    private const int January = 202601;
    private const int December = 202612;

    private GetValidationResultHandler YearHandler()
    {
        SetSnapshot(SheetWithRule("REQ", Text("x")));
        _user.Language.Returns("en");
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.GetDocumentAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(DocumentId, 1, TemplateVersionId));
        router.RoutesComputedVersion(TemplateVersionId).Returns(true);
        router.YearPeriodKeysAsync(1, 2026, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([January, 202602, December]));

        return new GetValidationResultHandler(_results, _documents, _metadata, _access, _user, _versions, _catalog, monthRouter: router);
    }

    private void StoreRun(int period, DateTime runAt, params ValidationMessage[] messages)
        => _results.GetLatestAsync(DocumentId, period, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(DocumentId, period, runAt, messages.Length, 0, 0, JsonSerializer.Serialize(messages.ToList())));

    /// <summary>
    /// AC-1: ОДНА й та сама комірка (правило, таблиця, рядок, колонка, текст) у січні і грудні — дві знахідки з двома
    /// періодами. Мутація (локально): прибрати <c>period</c> з ключа <c>seen</c> — червоний: лишалася лише знахідка січня.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Рік_однакова_комірка_в_різних_місяцях_це_різні_знахідки()
    {
        var finding = StoredMessage("REQ", "Required");
        StoreRun(January, new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc), finding);
        StoreRun(December, new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc), finding);

        var year = await YearHandler().ReadYearAsync(DocumentId, new PeriodKey(January), CancellationToken.None);

        Assert.NotNull(year);
        Assert.Equal([January, December], year!.Messages.Select(m => m.PeriodKey).ToArray());
    }

    /// <summary>
    /// AC-0 (сторона обробника): знахідка грудня, яку ТІЄЇ Ж комірки січня перекривав новіший прогін, лишається грудневою, а
    /// після ревалідації грудня (новий прогін без неї) зникає з грудня, не чіпаючи січня.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Рік_після_ревалідації_грудня_знахідка_грудня_зникає_а_січня_лишається()
    {
        var finding = StoredMessage("REQ", "Required");
        StoreRun(January, new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc), finding);
        StoreRun(December, new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc), finding);
        var handler = YearHandler();

        var before = await handler.ReadYearAsync(DocumentId, new PeriodKey(January), CancellationToken.None);
        Assert.Contains(before!.Messages, m => m.PeriodKey == December);

        StoreRun(December, new DateTime(2026, 12, 4, 11, 0, 0, DateTimeKind.Utc));
        var after = await handler.ReadYearAsync(DocumentId, new PeriodKey(January), CancellationToken.None);

        Assert.Equal([January], after!.Messages.Select(m => m.PeriodKey).ToArray());
    }

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (огляд MED-4a): свіжий документ — жодної поаркушевої перевірки при читанні Issues (лише свіжість
    /// документа). Мутація (локально): прибрати умову <c>freshness.IsStale</c> у <c>ReconcileAsync</c> — червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task MED4a_свіжий_документ_без_поаркушевої_перевірки()
    {
        var handler = HandlerWithFreshness(new CalculationFreshness(new DateTime(2026, 1, 5, 11, 0, 0, DateTimeKind.Utc), null));

        await handler.ReadAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        await _methodologies.DidNotReceiveWithAnyArgs().GetMethodologyIdsBoundToTablesAsync(default!, default);
        await _rows.DidNotReceiveWithAnyArgs().GetTableInstancesAsync(default, default, default);
        await _methodologies.Received(1).GetCalculationFreshnessAsync(
            DocumentId, Period, Arg.Is<IReadOnlyCollection<int>?>(t => t == null), Arg.Any<CancellationToken>());
    }
}
