// tests/Ecr.Application.Tests/Documents/ValidateDocumentHandlerTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Validation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// <c>ValidateDocumentHandler</c> — бюджет **p95 3 с** на весь документ
/// (`ФВ-5.1`), і похід у базу на кожну з ~90 таблиць у нього не вкладається.
/// </summary>
public sealed class ValidateDocumentHandlerTests
{
    private const long DocumentId = 700;
    private const int Period = 202601;
    private const int TemplateVersionId = 2;
    private const long Instance1 = 500;
    private const long Instance2 = 501;
    private const long InstanceNoRules = 502;

    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly IValidationResultStore _results = Substitute.For<IValidationResultStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();

    /// <summary>Шапка документа — тести цього файлу її не читають.</summary>
    private readonly IDocumentHeaderStore _headers = CreateHeaderStore();

    private static IDocumentHeaderStore CreateHeaderStore()
    {
        var store = Substitute.For<IDocumentHeaderStore>();
        store.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        // ✎ B2 L2: перевірка шапки читає значення у Id полів версії періоду — тести задають їх через `GetValuesAsync`
        // (одна версія), тож версійне читання повертає те саме.
        store.GetValuesForVersionAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => store.GetValuesAsync(call.ArgAt<long>(0), call.ArgAt<CancellationToken>(2)));
        return store;
    }

    public ValidateDocumentHandlerTests()
    {
        var (sheet, tableWithRule1) = TableWithRule(tableDefId: 3, columnId: 40);
        var (_, tableWithRule2) = (sheet, AddTable(sheet, tableDefId: 4, columnId: 41, withRule: true));
        AddTable(sheet, tableDefId: 5, columnId: 42, withRule: false);

        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new List<TableInstanceRef>
             {
                 new(Instance1, DocumentId, tableWithRule1.Id, TemplateVersionId, Period),
                 new(Instance2, DocumentId, tableWithRule2.Id, TemplateVersionId, Period),
                 new(InstanceNoRules, DocumentId, 5, TemplateVersionId, Period),
             });

        _metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(TemplateVersionId, 0, [sheet],
                new Dictionary<int, ColumnDef>(),
                new Dictionary<(int, string), RowDef>()));

        // ⚠ Рядків НЕМАЄ навмисно (порожні словники): предмет цих тестів —
        // ЧИ ПАКЕТУЄТЬСЯ читання, а не сама логіка правил (її доводять
        // окремі тести `TableValidation`/`ValidationEngine`). Без рядків
        // цикл усередині `TableValidation.Run` не виконується жодного разу
        // і формульний рушій не потрібен.
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
              {
                  [Instance1] = [],
                  [Instance2] = [],
              });
        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
             {
                 [Instance1] = new Dictionary<string, long>(StringComparer.Ordinal),
                 [Instance2] = new Dictionary<string, long>(StringComparer.Ordinal),
             });

        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Document.View").Build());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());

        // A reader without denies, by the structure the test has at the time of the call.
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(async _ => ReadScopes.Everything(await _metadata.GetAsync(TemplateVersionId, CancellationToken.None)));
    }

    private static (SheetDef Sheet, TableDef Table) TableWithRule(int tableDefId, int columnId)
    {
        var sheet = new SheetDef(2, EcrCode.Create("Water"), Text("Water"), 1);
        var table = AddTable(sheet, tableDefId, columnId, withRule: true);
        return (sheet, table);
    }

    private static TableDef AddTable(SheetDef sheet, int tableDefId, int columnId, bool withRule)
    {
        var table = new TableDef(tableDefId, EcrCode.Create($"T{tableDefId}"), Text($"T{tableDefId}"), 1,
                                  TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        SetId(table, tableDefId);
        var column = new ColumnDef(columnId, EcrCode.Create("Volume"), Text("Volume"), 1, CellDataType.Decimal);
        SetId(column, columnId);
        table.AddColumn(column);

        if (withRule)
        {
            table.AddValidationRule(new ValidationRule(
                tableDefId, EcrCode.Create("REQ"), ValidationSeverity.Error, scope: 1,
                "true", Text("required")));
        }

        sheet.AddTable(table);
        return table;
    }

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T e, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(e, id);

    private ValidateDocumentHandler Handler() => new(
        _cells, _rows, _metadata, _results, new ValidationEngine(Substitute.For<IFormulaEngine>()),
        _headers, _clock, _uow, _access, _user, Substitute.For<IRegistryStore>(), Substitute.For<ITemplateVersionStore>());

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-5.1")]
    public async Task Немає_запиту_на_кожну_таблицю()
    {
        await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        // ⛔ Q-165: рівно ОДИН пакетний виклик на весь документ, скільки б
        // таблиць у ньому не було з правилами валідації.
        // O3c: з ключем партиції документо-періоду, не пошуком по всіх.
        await _cells.Received(1).ReadSlicesAsync(
            Arg.Any<IReadOnlyList<long>>(), new PeriodKey(Period), Arg.Any<CancellationToken>());
        await _cells.DidNotReceive().ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
        await _rows.Received(1).GetRowIdsBatchAsync(
            Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());

        await _cells.DidNotReceive().ReadSliceAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _rows.DidNotReceive().GetRowIdsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// D-230: знахідка зв'язку Check потрапляє в панель валідації і в збережений підсумок як Error.
    /// Мутація: прибрати <c>RelationCheckRunner.RunAsync</c> з <c>ValidateDocumentHandler</c> — тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Знахідка_зв_язку_Check_Block_потрапляє_в_панель_і_в_підсумок_як_Error()
    {
        var snapshot = await _metadata.GetAsync(TemplateVersionId, CancellationToken.None);
        var columns = snapshot.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).ToDictionary(c => c.Id);
        _metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(TemplateVersionId, 0, snapshot.Sheets, columns, new Dictionary<(int, string), RowDef>()));

        var relation = new TableRelationDef(EcrCode.Create("REL1"), 3, 4, TableRelationKind.Check, "{}");
        relation.Update(3, 4, TableRelationKind.Check, "{}",
            """{"left":"Volume","right":"Volume","tolerance":"0","severity":"Block"}""", 0, true);
        var store = Substitute.For<ITemplateVersionStore>();
        store.ListTableRelationsAsync(TemplateVersionId, Arg.Any<CancellationToken>())
            .Returns(new List<TableRelationDef> { relation });

        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [Instance1] = new Dictionary<string, long> { ["R1"] = 1 },
                [Instance2] = new Dictionary<string, long> { ["R1"] = 2 },
            });
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [Instance1] = [new CellRecord(new CellAddress(new PeriodKey(Period), 1, 40), 3, new CellValueData { ValueNumeric = 10m })],
                [Instance2] = [new CellRecord(new CellAddress(new PeriodKey(Period), 2, 41), 4, new CellValueData { ValueNumeric = 12m })],
            });
        var handler = new ValidateDocumentHandler(
            _cells, _rows, _metadata, _results, new ValidationEngine(new RealFormulaEngine()),
            _headers, _clock, _uow, _access, _user, Substitute.For<IRegistryStore>(), store);

        ValidationSummary? saved = null;
        await _results.SaveAsync(Arg.Do<ValidationSummary>(s => saved = s), Arg.Any<CancellationToken>());

        await handler.HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.NotNull(saved);
        Assert.Equal(1, saved!.ErrorCount);
        Assert.Contains("REL-REL1", saved.MessagesJson);
    }

    /// <summary>
    /// T1-01 / T2-07: «Перевірити» читача із забороною на джерело Check не віддає значень джерела
    /// ні в тексті, ні в Params (DTO їх не несе взагалі); зберігається ж підсумок цілком.
    /// Мутація: у лямбді <c>ForViewer</c> прибрати перевірку джерела (CanSee → лише місце приймача) — червоніє.
    /// </summary>
    [Theory]
    [InlineData(ResourceKind.Table, 3)]
    [InlineData(ResourceKind.Column, 40)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task Check_із_забороненим_джерелом_у_Перевірити_віддається_знеособленим_без_значень(ResourceKind kind, int id)
    {
        var snapshot = await _metadata.GetAsync(TemplateVersionId, CancellationToken.None);
        var columns = snapshot.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).ToDictionary(c => c.Id);
        var full = new TemplateVersionSnapshot(TemplateVersionId, 0, snapshot.Sheets, columns, new Dictionary<(int, string), RowDef>());
        _metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(full);

        var relation = new TableRelationDef(EcrCode.Create("REL1"), 3, 4, TableRelationKind.Check, "{}");
        relation.Update(3, 4, TableRelationKind.Check, "{}",
            """{"left":"Volume","right":"Volume","tolerance":"0","severity":"Block"}""", 0, true);
        var store = Substitute.For<ITemplateVersionStore>();
        store.ListTableRelationsAsync(TemplateVersionId, Arg.Any<CancellationToken>())
            .Returns(new List<TableRelationDef> { relation });

        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [Instance1] = new Dictionary<string, long> { ["R1"] = 1 },
                [Instance2] = new Dictionary<string, long> { ["R1"] = 2 },
            });
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [Instance1] = [new CellRecord(new CellAddress(new PeriodKey(Period), 1, 40), 3, new CellValueData { ValueNumeric = 777.5m })],
                [Instance2] = [new CellRecord(new CellAddress(new PeriodKey(Period), 2, 41), 4, new CellValueData { ValueNumeric = 55m })],
            });
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(
                new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Deny(kind, id).Build(),
                AccessBuilder.ProjectId, full));
        var handler = new ValidateDocumentHandler(
            _cells, _rows, _metadata, _results, new ValidationEngine(new RealFormulaEngine()),
            _headers, _clock, _uow, _access, _user, Substitute.For<IRegistryStore>(), store);

        ValidationSummary? saved = null;
        await _results.SaveAsync(Arg.Do<ValidationSummary>(s => saved = s), Arg.Any<CancellationToken>());

        var result = await handler.HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        // Підсумок зберігається цілком (його читає подання): значення там є.
        Assert.Contains("777.5", saved!.MessagesJson, StringComparison.Ordinal);
        Assert.Contains("MessageKey", saved.MessagesJson, StringComparison.Ordinal);

        // Читачеві — лише знеособлене зауваження.
        Assert.True(HiddenValidationIssues.IsPlaceholder(Assert.Single(result)));
        var json = System.Text.Json.JsonSerializer.Serialize(result);
        foreach (var leak in new[] { "777.5", "722.5", "REL-REL1" })
        {
            Assert.DoesNotContain(leak, json, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task У_пакетний_запит_ідуть_лише_таблиці_з_правилами()
    {
        await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        // Таблиця без жодного правила (`InstanceNoRules`) валідацію не
        // проходить узагалі — і не має потрапляти в пакетний запит комірок:
        // інакше "лише реально потрібні таблиці" (Q-165) залишилось би
        // непідтвердженим твердженням у коментарі.
        await _cells.Received(1).ReadSlicesAsync(
            Arg.Is<IReadOnlyList<long>>(ids => ids.Count == 2
                && ids.Contains(Instance1) && ids.Contains(Instance2)
                && !ids.Contains(InstanceNoRules)),
            new PeriodKey(Period),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Без_права_Document_View_валідація_не_запускається()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Build());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        await _cells.DidNotReceive().ReadSlicesAsync(
            Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Без_гранта_на_документ_валідація_не_запускається()
    {
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Deny(EditDenyReason.NoGrant));

        // ⛔ B-08: невидимий документ — 404, як і відсутній, а не 403.
        var denied = await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None));

        Assert.Equal("ECR-DOC-0404", denied.ErrorCode);
    }

    /// <summary>
    /// L6-09: таблиця БЕЗ правил, але з обов'язковою колонкою — «Перевірити» показує
    /// незаповнену комірку так само, як подання на ній відмовляє.
    /// Мутація: повернути фільтр «лише таблиці з правилами» — тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-5.4")]
    public async Task Перевірити_показує_незаповнену_обовязкову_колонку()
    {
        var snapshot = await _metadata.GetAsync(TemplateVersionId, CancellationToken.None);
        var noRules = snapshot.Sheets.SelectMany(s => s.Tables).Single(t => t.Id == 5);
        noRules.Columns.Single().SetRequired(true);

        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [InstanceNoRules] = new Dictionary<string, long>(StringComparer.Ordinal) { ["R1"] = 7 },
            });
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>());

        ValidationSummary? saved = null;
        await _results.SaveAsync(Arg.Do<ValidationSummary>(s => saved = s), Arg.Any<CancellationToken>());

        await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.NotNull(saved);
        Assert.Equal(1, saved!.ErrorCount);
        Assert.Contains("ECR-CELL-0422", saved.MessagesJson);
        Assert.Contains("\"R1\"", saved.MessagesJson);
    }

    /// <summary>
    /// ✎ C-5 (рішення PO 11.11, 02b §6.3): обов'язкова колонка з придатним дефолтом і без запису комірки — заповнена
    /// (сітка показує дефолт); явна порожнеча (<c>IsEmpty = 1</c>) — ні. Мутація: прибрати <c>Complete</c> з
    /// <c>ValidateDocumentHandler</c> — перший випадок червоніє (ErrorCount 1).
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "C-5")]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Обовязкова_колонка_з_дефолтом_заповнена_явна_порожнеча_ні(bool explicitEmpty, int errors)
    {
        var snapshot = await _metadata.GetAsync(TemplateVersionId, CancellationToken.None);
        var noRules = snapshot.Sheets.SelectMany(s => s.Tables).Single(t => t.Id == 5);
        var column = noRules.Columns.Single();
        column.SetRequired(true);
        column.SetPresentation("12.5", null, null);

        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [InstanceNoRules] = new Dictionary<string, long>(StringComparer.Ordinal) { ["R1"] = 7 },
            });
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [InstanceNoRules] = explicitEmpty
                    ? [new CellRecord(new CellAddress(new PeriodKey(Period), 7, column.Id), 5, new CellValueData { IsEmpty = true })]
                    : [],
            });

        ValidationSummary? saved = null;
        await _results.SaveAsync(Arg.Do<ValidationSummary>(s => saved = s), Arg.Any<CancellationToken>());

        await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.NotNull(saved);
        Assert.Equal(errors, saved!.ErrorCount);
    }

    private static HeaderFieldDef RequiredHeader(int id, string code, Dictionary<string, string>? label = null)
    {
        var field = new HeaderFieldDef(
            TemplateVersionId, EcrCode.Create(code), label is null ? Text(code) : new LocalizedText(label), 1, CellDataType.String);
        SetId(field, id);
        field.SetRequired(true);
        return field;
    }

    private async Task<TemplateVersionSnapshot> WithHeaderFieldsAsync(params HeaderFieldDef[] fields)
    {
        var snapshot = await _metadata.GetAsync(TemplateVersionId, CancellationToken.None);
        var columns = snapshot.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).ToDictionary(c => c.Id);
        var full = new TemplateVersionSnapshot(TemplateVersionId, 0, snapshot.Sheets, columns, new Dictionary<(int, string), RowDef>())
        {
            HeaderFields = fields,
        };
        _metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(full);
        return full;
    }

    /// <summary>
    /// R-B3 / D-PS: «Перевірити» показує порожнє обов'язкове поле шапки так само, як подання на ньому відмовляє:
    /// Error <c>ECR-HDR-0422</c> з ключем <c>requiredAtSubmit</c>, лише коди полів, без значень шапки.
    /// Мутація: прибрати перевірку в <c>ValidateDocumentHandler</c> — тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-5.4")]
    public async Task Перевірити_показує_порожнє_обовязкове_поле_шапки_кодом_без_значень()
    {
        await WithHeaderFieldsAsync(
            RequiredHeader(55, "PERMIT", new() { ["en"] = "Permit no.", ["ru"] = "Разрешение №" }), RequiredHeader(56, "FILLED"));
        _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DocumentHeaderValueData> { [56] = new() { ValueString = "СекретнеЗначення" } });

        ValidationSummary? saved = null;
        await _results.SaveAsync(Arg.Do<ValidationSummary>(s => saved = s), Arg.Any<CancellationToken>());

        await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.NotNull(saved);
        Assert.Equal(1, saved!.ErrorCount);
        Assert.Contains("ECR-HDR-0422", saved.MessagesJson, StringComparison.Ordinal);
        Assert.Contains("err.ECR-HDR-0422.requiredAtSubmit", saved.MessagesJson, StringComparison.Ordinal);
        Assert.Contains("PERMIT", saved.MessagesJson, StringComparison.Ordinal);
        Assert.DoesNotContain("FILLED", saved.MessagesJson, StringComparison.Ordinal);

        // fx-names-in-validation: whoever reads the stored result sees the label in their language; the code stays a parameter.
        var stored = Assert.Single(System.Text.Json.JsonSerializer.Deserialize<List<ValidationMessage>>(saved.MessagesJson)!);
        Assert.Equal("PERMIT", stored.Params!["headerFieldCodes"]);
        foreach (var (language, label) in new[] { ("en", "Permit no."), ("ru", "Разрешение №"), ("kz", "Permit no.") })
        {
            var catalog = new UiStringCatalog(
                language, 1, new Dictionary<string, string> { [stored.MessageKey!] = "Empty: {headerFieldCodes}." });
            Assert.Equal($"Empty: {label}.", ValidationMessageTemplates.Localize(stored, language, catalog).Message);
        }

        Assert.DoesNotContain("СекретнеЗначення", saved.MessagesJson, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-5.4")]
    public async Task Перевірити_із_заповненою_обовязковою_шапкою_помилок_не_дає()
    {
        await WithHeaderFieldsAsync(RequiredHeader(55, "PERMIT"));
        _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DocumentHeaderValueData> { [55] = new() { ValueString = "P-1" } });

        ValidationSummary? saved = null;
        await _results.SaveAsync(Arg.Do<ValidationSummary>(s => saved = s), Arg.Any<CancellationToken>());

        await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        Assert.NotNull(saved);
        Assert.Equal(0, saved!.ErrorCount);
    }

    /// <summary>
    /// Шапка не має Column/Table-видимості: читач із забороною на таблицю бачить саме відмову шапки (код полів),
    /// а не знеособлене «поза видимістю».
    /// Мутація: прибрати виняток шапки з <c>HiddenValidationIssues.CanSee</c> — тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task Відмова_шапки_видима_читачеві_із_забороною_на_таблицю()
    {
        var full = await WithHeaderFieldsAsync(RequiredHeader(55, "PERMIT"));
        _headers.GetValuesAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DocumentHeaderValueData>());
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(DocumentReadScope.For(
                new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
                    .Deny(ResourceKind.Table, 3).Build(),
                AccessBuilder.ProjectId, full));

        var result = await Handler().HandleAsync(DocumentId, new PeriodKey(Period), CancellationToken.None);

        var message = Assert.Single(result);
        Assert.False(HiddenValidationIssues.IsPlaceholder(message));
        Assert.Equal("ECR-HDR-0422", message.RuleCode);
        Assert.Contains("PERMIT", System.Text.Json.JsonSerializer.Serialize(message), StringComparison.Ordinal);
    }
}
