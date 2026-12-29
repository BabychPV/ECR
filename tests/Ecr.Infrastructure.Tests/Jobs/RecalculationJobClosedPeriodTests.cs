// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobClosedPeriodTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ЗАКРИТИЙ період і ПОДАНИЙ аркуш не переписуються перерахунком — на
/// **шляху запису**, а не лише на HTTP-вході (ФВ-9.7, ФВ-9.17).
/// </summary>
/// <remarks>
/// ⛔ Дефект, який доводять ці тести. <c>RecalculateDocumentHandler</c>
/// стверджував у власному коментарі, що стан періоду перевіряє
/// <c>RunCalculationHandler</c>, «якому задача передає керування». Такої
/// передачі не існувало: обробник кладе задачу в чергу САМ
/// (<c>EnqueueExclusiveAsync&lt;IRecalculationJob&gt;</c>), а
/// <c>RecalculationJob</c> кличе з <c>RunCalculationHandler</c> лише
/// <c>CompleteAsync</c> — метод завершення прогону, у якому періодів немає
/// взагалі. <c>RecalculationService</c> не мав перевірки стану періоду
/// жодної. Отже єдина перевірка ФВ-9.7 у дереві стояла на маршруті ПРОЄКТУ
/// (<c>RunCalculationHandler.HandleAsync</c>), а маршрути документа й нічного
/// розкладу писали в закритий період мовчки.
///
/// ⛔ Тести дивляться на <c>ICellStore.ApplyAsync</c> — тобто на сам ЗАПИС, а
/// не на повернений <c>jobId</c>: до фіксу задача чесно завершувалася
/// «успішно», і саме за виглядом успіху дефекту не було видно.
/// </remarks>
[Collection("SqlServer")]
public sealed class RecalculationJobClosedPeriodTests(SqlServerFixture sql)
{
    /// <summary>Версія шаблону в підставному знімку структури.</summary>
    private const int SnapshotVersion = 1;

    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IDocumentHeaderStore _headers = CreateHeaderStore();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.7")]
    public async Task Закритий_період_не_перераховується_і_не_пише_жодної_комірки()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await CloseAsync(builder, document.ProjectId, document.PeriodKey.Value);
        Arrange(document);

        await using var db = builder.CreateContext();
        var job = Job(db);

        var request = new RecalculationRequest(
            ProjectId: document.ProjectId,
            DocumentId: document.DocumentId,
            PeriodKey: document.PeriodKey.Value,
            TriggeredByUserId: 7);

        // ⛔ ГОЛОВНЕ ТВЕРДЖЕННЯ. До фіксу цей виклик НЕ кидав нічого — задача
        // доходила до `ICellStore.ApplyAsync` і переписувала числа закритого
        // періоду, а прогін завершувався як успішний.
        var thrown = await Record.ExceptionAsync(
            () => job.ExecuteAsync(request, NoOpProgress.Instance, CancellationToken.None));

        // ⛔ ПЕРШЕ твердження — про ЗАПИС, а не про виняток, і саме в цьому
        // порядку: на невиправленому коді виклик вище завершувався БЕЗ
        // помилки, а комірка закритого періоду вже була віддана на запис
        // (`Collection was not empty` — саме такий вигляд мав цей дефект).
        Assert.Empty(AppliedOrEmpty());

        var error = Assert.IsType<BusinessRuleException>(thrown);
        Assert.Equal("ECR-CALC-4221", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-4221.windowClosed", error.Details?["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.17")]
    public async Task Поданий_аркуш_не_перераховується_навіть_у_відкритому_періоді()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await using (var setup = builder.CreateContext())
        {
            // Період ВІДКРИТИЙ — відмова тримається станом робочого процесу,
            // а не станом календаря (ФВ-9.17): подану цифру змінює Reopen.
            var period = await setup.Periods.SingleAsync(
                p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value);
            period.AdvanceTo(PeriodState.Open, DateTime.UtcNow);

            var state = new ApprovalState(
                document.DocumentId, document.SheetDefId, document.PeriodKey.Value);
            state.Submit(userId: 5, DateTime.UtcNow);
            // ✎ UAT-recalc-ux: ручний перерахунок пропускає лише ЗАТВЕРДЖЕНИЙ аркуш (поданий перераховується).
            state.Approve(userId: 6, DateTime.UtcNow);
            setup.ApprovalStates.Add(state);

            await setup.SaveChangesAsync();
        }

        Arrange(document);

        await using var db = builder.CreateContext();
        var job = Job(db);

        var request = new RecalculationRequest(
            ProjectId: document.ProjectId,
            DocumentId: document.DocumentId,
            PeriodKey: document.PeriodKey.Value,
            TriggeredByUserId: 7);

        var thrown = await Record.ExceptionAsync(
            () => job.ExecuteAsync(request, NoOpProgress.Instance, CancellationToken.None));

        // Той самий порядок, що й у тесті закритого періоду: спершу доказ, що
        // в базу не пішло нічого, і лише потім — що відмова названа кодом.
        Assert.Empty(AppliedOrEmpty());

        var error = Assert.IsType<BusinessRuleException>(thrown);
        Assert.Equal("ECR-CALC-4221", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-4221.sheetsSubmitted", error.Details?["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.7")]
    public async Task Відкритий_назад_період_перераховується_бо_саме_для_цього_Reopen_і_існує()
    {
        // ⚠ Контрольний тест межі: гейт НЕ повинен перетворити Reopen на
        // непотрібну кнопку. `Period.Reopen` переводить закритий період у
        // `Grace` — стан, у якому запис дозволений (`Period.AllowsEditing`),
        // і виправлення, заради якого відкриття й робили, мусить порахуватися.
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await CloseAsync(builder, document.ProjectId, document.PeriodKey.Value);

        await using (var reopen = builder.CreateContext())
        {
            var period = await reopen.Periods.SingleAsync(
                p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value);
            period.Reopen(DateTime.UtcNow.AddDays(3), "Лист №17: помилка коефіцієнта", DateTime.UtcNow);
            await reopen.SaveChangesAsync();
        }

        Arrange(document);

        await using var db = builder.CreateContext();
        var job = Job(db);

        var request = new RecalculationRequest(
            ProjectId: document.ProjectId,
            DocumentId: document.DocumentId,
            PeriodKey: document.PeriodKey.Value,
            TriggeredByUserId: 7);

        await job.ExecuteAsync(request, NoOpProgress.Instance, CancellationToken.None);

        // Перерахунок дійшов до запису і порахував формулу: 10 + 5.
        var upsert = Assert.Single(Applied());
        Assert.Equal(15m, upsert.Value.ValueNumeric);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.7")]
    public async Task Нічний_прогін_на_весь_рік_обминає_закритий_період_і_рахує_відкритий()
    {
        // ⛔ Маршрут нічного розкладу (`NightlyRecalculationScheduling`) кладе
        // payload БЕЗ `PeriodKey` — «увесь рік». Тут відмовляти цілим прогоном
        // не можна: у будь-якому році після січня є закриті періоди, і прогін
        // перестав би працювати назавжди. Тому закритий період ВИЛУЧАЄТЬСЯ зі
        // скоупу ЗАПИСУ, а відкритий рахується — і це не «тихий дозвіл», а
        // протилежне: у закритий не пишеться нічого.
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        var openKey = new PeriodKey(202602);
        long openInstanceId;

        await using (var setup = builder.CreateContext())
        {
            var closed = await setup.Periods.SingleAsync(
                p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value);
            closed.AdvanceTo(PeriodState.Closed, DateTime.UtcNow);

            var open = new Period(
                document.ProjectId, openKey, (byte)openKey.Sequence,
                new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28));
            open.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
            setup.Periods.Add(open);

            var loader = new BulkCellLoader(sql.ConnectionString, 1000);
            openInstanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            setup.TableInstances.Add(new TableInstance(
                openKey, openInstanceId, document.DocumentId, document.TableDefId, DateTime.UtcNow));

            await setup.SaveChangesAsync();
        }

        Arrange(document);

        await using var db = builder.CreateContext();
        var job = Job(db);

        var request = new RecalculationRequest(
            ProjectId: document.ProjectId,
            DocumentId: document.DocumentId,
            PeriodKey: null,
            TriggeredByUserId: null);

        await job.ExecuteAsync(request, NoOpProgress.Instance, CancellationToken.None);

        // ⛔ ГОЛОВНЕ ТВЕРДЖЕННЯ — про ЗАПИС, а не про читання. Закритий січень
        // усе одно ЧИТАЄТЬСЯ: формула лютого має право на `[Period:-1]`, і
        // заборонити читання означало б порахувати лютий зі порожнього січня —
        // тихо неправильне число замість захисту. Заборонено саме писати.
        var written = AppliedOrEmpty();

        var upsert = Assert.Single(written);
        Assert.Equal(openKey.Value, upsert.Address.PeriodKey.Value);
        Assert.Equal(15m, upsert.Value.ValueNumeric);

        // До фіксу тут було ДВА записи, і перший ліг у закритий січень.
        Assert.DoesNotContain(
            written, w => w.Address.PeriodKey.Value == document.PeriodKey.Value);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.7")]
    public async Task Після_Reopen_задача_пише_в_колись_закритий_період()
    {
        // ✎ 07.11 (D-468, квіз людини): закритий місяць має ОДИН шлях — Reopen (з причиною) → звичайний
        // перерахунок. Погодження перерахунку закритого періоду прибрано; тест сторожить, що шлях Reopen
        // справді відкриває запис (Reopen переводить період у `Grace`), інакше закритий місяць став би глухим кутом.
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await CloseAsync(builder, document.ProjectId, document.PeriodKey.Value);
        await using (var reopen = builder.CreateContext())
        {
            var period = await reopen.Periods.SingleAsync(
                p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value);
            period.Reopen(DateTime.UtcNow.AddDays(7), "Виправлення коефіцієнта", DateTime.UtcNow);
            await reopen.SaveChangesAsync();
        }

        Arrange(document);

        await using var db = builder.CreateContext();
        var job = Job(db);

        var request = new RecalculationRequest(
            ProjectId: document.ProjectId,
            DocumentId: document.DocumentId,
            PeriodKey: document.PeriodKey.Value,
            TriggeredByUserId: 7,
            SheetDefId: null);

        await job.ExecuteAsync(request, NoOpProgress.Instance, CancellationToken.None);

        var upsert = Assert.Single(Applied());
        Assert.Equal(document.PeriodKey.Value, upsert.Address.PeriodKey.Value);
        Assert.Equal(15m, upsert.Value.ValueNumeric);
    }

    /// <remarks>
    /// Приймальна 08.11 (i7): закритий місяць, відкритий лише для ЦЬОГО документа, перераховується; інший документ того
    /// самого місяця — ні (наступний тест). Мутація: не застосовувати <c>DocumentPeriodReopenRule</c> у
    /// <c>RecalculationJob.RefusedPeriodsAsync</c> → <c>ECR-CALC-4221 periodClosed</c>, червоне.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.7")]
    public async Task Місяць_відкритий_лише_для_документа_перераховується_для_нього()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await CloseAsync(builder, document.ProjectId, document.PeriodKey.Value);
        await ReopenForDocumentAsync(builder, document.DocumentId, document.PeriodKey.Value);
        Arrange(document);

        await using var db = builder.CreateContext();
        await Job(db).ExecuteAsync(
            new RecalculationRequest(document.ProjectId, document.DocumentId, document.PeriodKey.Value, TriggeredByUserId: 7),
            NoOpProgress.Instance, CancellationToken.None);

        var upsert = Assert.Single(Applied());
        Assert.Equal(document.PeriodKey.Value, upsert.Address.PeriodKey.Value);
        Assert.Equal(15m, upsert.Value.ValueNumeric);
    }

    /// <remarks>
    /// ✎ AC-45 (P-1130-ADMIN-LITERAL): закритий місяць, названий адміністратором (<c>AdminClosedPeriods</c>), рахується без
    /// перевідкриття — і названим періодом, і роком; інший період, задача без документа й архів — ні.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Закритий_місяць_названий_адміністратором_перераховується_інший_ні(bool namedPeriod)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var key = document.PeriodKey.Value;
        await CloseAsync(builder, document.ProjectId, key);
        Arrange(document);

        RecalculationRequest Request(int allowed) => new(
            document.ProjectId, document.DocumentId, namedPeriod ? key : null, TriggeredByUserId: 7, AdminClosedPeriods: [allowed]);

        await using (var db = builder.CreateContext())
        {
            await Record.ExceptionAsync(() => Job(db).ExecuteAsync(Request(key + 1), NoOpProgress.Instance, CancellationToken.None));
        }

        Assert.Empty(AppliedOrEmpty());

        await using (var db = builder.CreateContext())
        {
            await Job(db).ExecuteAsync(Request(key), NoOpProgress.Instance, CancellationToken.None);
        }

        var upsert = Assert.Single(Applied());
        Assert.Equal(key, upsert.Address.PeriodKey.Value);

        Assert.False(new RecalculationRequest(1, 0, null, 7, AdminClosedPeriods: [key]).AllowsClosed(key));
        Assert.False(new RecalculationRequest(1, 5, null, 7).AllowsClosed(key));

        _cells.ClearReceivedCalls();
        await ArchiveAsync(builder, document.ProjectId);
        await using (var db = builder.CreateContext())
        {
            var thrown = await Record.ExceptionAsync(
                () => Job(db).ExecuteAsync(Request(key), NoOpProgress.Instance, CancellationToken.None));
            Assert.Equal("err.ECR-CALC-4221.projectArchived", Assert.IsType<BusinessRuleException>(thrown).Details?["messageKey"]);
        }

        Assert.Empty(AppliedOrEmpty());
    }

    /// <remarks>
    /// Межа (i7): виняток ІНШОГО документа цей документ не відкриває. Мутація: шукати виняток без умови документа
    /// (будь-який документ місяця) → запис проходить, червоне.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.7")]
    public async Task Виняток_іншого_документа_не_відкриває_перерахунок_цього()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await CloseAsync(builder, document.ProjectId, document.PeriodKey.Value);

        long otherDocumentId;
        await using (var setup = builder.CreateContext())
        {
            var other = new Document(document.ProjectId, $"OTHER-{Guid.NewGuid():N}"[..20], 1, DateTime.UtcNow);
            setup.Documents.Add(other);
            await setup.SaveChangesAsync();
            otherDocumentId = other.Id;
        }

        await ReopenForDocumentAsync(builder, otherDocumentId, document.PeriodKey.Value);
        Arrange(document);

        await using var db = builder.CreateContext();
        var thrown = await Record.ExceptionAsync(() => Job(db).ExecuteAsync(
            new RecalculationRequest(document.ProjectId, document.DocumentId, document.PeriodKey.Value, TriggeredByUserId: 7),
            NoOpProgress.Instance, CancellationToken.None));

        Assert.Empty(AppliedOrEmpty());
        var error = Assert.IsType<BusinessRuleException>(thrown);
        Assert.Equal("err.ECR-CALC-4221.windowClosed", error.Details?["messageKey"]);
    }

    /// <remarks>
    /// B69 (G1): виняток «місяць відкрито для документа», що пережив архівацію, не пускає перерахунок в архівований
    /// проєкт — ні названим періодом, ні роком. Червоне без фіксу: прибрати перевірку проєкту в
    /// <c>RecalculationJob.RefusedPeriodsAsync</c> — виняток піднімає місяць до Grace, і прогін пише (як у
    /// <see cref="Місяць_відкритий_лише_для_документа_перераховується_для_нього"/>).
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B69-G1")]
    public async Task Архівований_проєкт_із_винятком_документа_не_перераховується(bool namedPeriod)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();

        await CloseAsync(builder, document.ProjectId, document.PeriodKey.Value);
        await ReopenForDocumentAsync(builder, document.DocumentId, document.PeriodKey.Value);
        await ArchiveAsync(builder, document.ProjectId);
        Arrange(document);

        await using var db = builder.CreateContext();
        var thrown = await Record.ExceptionAsync(() => Job(db).ExecuteAsync(
            new RecalculationRequest(
                document.ProjectId, document.DocumentId, namedPeriod ? (int?)document.PeriodKey.Value : null, TriggeredByUserId: 7),
            NoOpProgress.Instance, CancellationToken.None));

        Assert.Empty(AppliedOrEmpty());
        var error = Assert.IsType<BusinessRuleException>(thrown);
        Assert.Equal("ECR-CALC-4221", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-4221.projectArchived", error.Details?["messageKey"]);
    }

    /// <remarks>
    /// B81 (F13 #877): розклад ПРОЄКТУ з названим періодом на архівованому проєкті пропускає документи (рядок журналу)
    /// і завершується, а не валить батьківську задачу винятком <c>ProjectArchived</c>. Червоне без фіксу: перевірка
    /// «усе подано» пропускала далі лише <c>SheetsSubmitted</c>, і відмова B69 виходила з <c>ExecuteAsync</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B81-4")]
    public async Task Розклад_проєкту_з_періодом_на_архівованому_проєкті_пропускає_документи_а_не_падає()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        await ArchiveAsync(builder, document.ProjectId);
        Arrange(document);

        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var reported = new List<string?>();
        var progress = Substitute.For<IJobProgress>();
        progress.ReportAsync(Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                reported.Add(call.ArgAt<string?>(1));
                return Task.CompletedTask;
            });

        await using var db = builder.CreateContext();
        var job = new RecalculationJob(
            db, new StubRunner(), RunHandler(), Formulas(), new TestClock(DateTime.UtcNow), jobs: scheduler);

        await job.ExecuteAsync(
            new RecalculationRequest(document.ProjectId, DocumentId: 0, document.PeriodKey.Value, TriggeredByUserId: 7),
            progress, CancellationToken.None);

        await scheduler.DidNotReceiveWithAnyArgs()
            .EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default);
        Assert.Contains(reported, m => m is not null && m.Contains("jobs.recalcFannedOut", StringComparison.Ordinal));
        Assert.Empty(AppliedOrEmpty());
    }

    /// <remarks>
    /// ✎ P6b (project-window §7a #5): рік ПЕРЕНЕСЕНО справжньою <c>arc.usp_ArchiveYear</c> — перерахунок документа (названим
    /// періодом і всім скоупом) відмовляє <c>ProjectArchived</c> ДО першого запису: у гарячих <c>calc.*</c>/<c>doc.*</c>
    /// перенесеного періоду нічого (ні прогону, навіть <c>Failed</c>, ні результатів, ні екземплярів), <c>arc.*</c> не змінено.
    /// Другий стовпчик — проєкт після перенесення знову «активний» (стан, якого застосунок не робить, але база дозволяє):
    /// відмова — за самим фактом перенесення. Мутації: (1) прибрати ранній гейт задачі (<c>EnsureNotArchivedAsync</c> до
    /// прогону названого періоду) — <c>Failed</c>-прогін у гарячому <c>calc.CalculationRun</c>; (2) не передавати факт
    /// перенесення (<c>periodTransferred: false</c>) — прогін пише. Кожен випадок — свій далекий рік, повертається в
    /// <c>finally</c> (<c>arc.usp_RestoreYear</c>).
    /// </remarks>
    [Theory]
    [InlineData(204901, true, true)]
    [InlineData(205001, false, true)]
    [InlineData(205101, true, false)]
    [InlineData(205201, false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §7a #5 (P6b)")]
    public async Task Перенесений_рік_не_перераховується_і_гарячі_calc_doc_порожні(int periodKey, bool namedPeriod, bool projectArchived)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, periodKey, periodKey);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: periodKey, rowCount: 1);
        await ExecuteSqlAsync(builder, $"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {document.ProjectId};
            EXEC arc.usp_ArchiveYear @ProjectId = {document.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {periodKey}, @ToPeriodKey = {periodKey};
            """);
        try
        {
            if (!projectArchived)
            {
                await ExecuteSqlAsync(builder, $"UPDATE doc.Project SET Status = 1, ClosedAt = NULL WHERE Id = {document.ProjectId};");
            }

            var fingerprint = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            Arrange(document);

            await using (var db = builder.CreateContext())
            {
                var thrown = await Record.ExceptionAsync(() => Job(db).ExecuteAsync(
                    new RecalculationRequest(
                        document.ProjectId, document.DocumentId, namedPeriod ? (int?)periodKey : null, TriggeredByUserId: 7),
                    NoOpProgress.Instance, CancellationToken.None));

                var error = Assert.IsType<BusinessRuleException>(thrown);
                Assert.Equal("err.ECR-CALC-4221.projectArchived", error.Details?["messageKey"]);
            }

            Assert.Empty(AppliedOrEmpty());
            Assert.Equal(0, await CountAsync(builder, $"""
                SELECT (SELECT COUNT(*) FROM calc.CalculationRun WHERE PeriodKey = {periodKey} OR DocumentId = {document.DocumentId})
                     + (SELECT COUNT(*) FROM calc.CalculationResult WHERE PeriodKey = {periodKey})
                     + (SELECT COUNT(*) FROM calc.CalculationRowStatus WHERE PeriodKey = {periodKey})
                     + (SELECT COUNT(*) FROM doc.TableInstance WHERE PeriodKey = {periodKey})
                     + (SELECT COUNT(*) FROM doc.TableRow WHERE PeriodKey = {periodKey})
                     + (SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {periodKey})
                """));
            ArchiveFingerprint.AssertUnchanged(fingerprint, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
        }
        finally
        {
            await ExecuteSqlAsync(builder, $"""
                UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {document.ProjectId};
                EXEC arc.usp_RestoreYear @ProjectId = {document.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {periodKey}, @ToPeriodKey = {periodKey};
                """);
        }
    }

    private async Task ExecuteSqlAsync(TestDocumentBuilder builder, string text)
        => _ = await CommandAsync(text, scalar: false);

    private async Task<int> CountAsync(TestDocumentBuilder builder, string query)
        => Convert.ToInt32(await CommandAsync(query, scalar: true), System.Globalization.CultureInfo.InvariantCulture);

    private async Task<object?> CommandAsync(string text, bool scalar)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        return scalar ? await command.ExecuteScalarAsync() : await command.ExecuteNonQueryAsync();
    }

    /// <summary>Активує проєкт, закриває всі його періоди й архівує (шлях D-123), без перевірки винятків документа.</summary>
    private static async Task ArchiveAsync(TestDocumentBuilder builder, int projectId)
    {
        await using var db = builder.CreateContext();
        var now = DateTime.UtcNow;
        var project = await db.Projects.Include(p => p.Periods).SingleAsync(p => p.Id == projectId);
        project.Activate(now);
        foreach (var period in project.Periods)
        {
            period.AdvanceTo(PeriodState.Closed, now);
        }

        project.Archive(now);
        await db.SaveChangesAsync();
    }

    /// <summary>Діючий виняток «місяць відкрито для документа» на три доби (автор — новий користувач).</summary>
    private static async Task ReopenForDocumentAsync(TestDocumentBuilder builder, long documentId, int periodKey)
    {
        await using var db = builder.CreateContext();
        var name = $"rj_{Guid.NewGuid():N}"[..20];
        var user = new Ecr.Domain.Entities.Security.User(name, name, AuthProvider.Local);
        user.SetPassword(new Ecr.Infrastructure.Security.PasswordHasher().Hash("Recalc-Doc-Reopen-2026!"));
        db.Users.Add(user);
        await db.SaveChangesAsync();

        db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
            documentId, periodKey, DateTime.UtcNow.AddDays(3), "Лист №18: лише цей документ", user.Id, DateTime.UtcNow));
        await db.SaveChangesAsync();
    }

    /// <summary>Переводить період проєкту в <c>Closed</c>.</summary>
    private static async Task CloseAsync(TestDocumentBuilder builder, int projectId, int periodKey)
    {
        await using var db = builder.CreateContext();
        var period = await db.Periods.SingleAsync(
            p => p.ProjectId == projectId && p.PeriodKeyValue == periodKey);
        period.AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
        await db.SaveChangesAsync();
    }

    /// <summary>Комірки, віддані на запис; порожньо — запису не було зовсім.</summary>
    /// <remarks>
    /// ⚠ Окремо від <see cref="Applied"/>: той вимагає РІВНО одного виклику
    /// <c>ApplyAsync</c> і на нулі падає сам, тобто не вміє відрізнити «запису
    /// не було» від «тест зламався». Тут потрібне саме перше.
    /// </remarks>
    private IReadOnlyList<CellRecord> AppliedOrEmpty()
        => [.. _cells.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICellStore.ApplyBatchAsync))
            .SelectMany(c => (IReadOnlyCollection<CellChangeSet>)c.GetArguments()[0]!)
            .SelectMany(set => set.Upserts)];

    /// <summary>Комірки, які служба віддала на запис.</summary>
    /// <remarks>O2: документо-період пишеться одним пакетом (<c>ApplyBatchAsync</c>).</remarks>
    private IReadOnlyList<CellRecord> Applied()
    {
        var call = _cells.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(ICellStore.ApplyBatchAsync));

        return [.. ((IReadOnlyCollection<CellChangeSet>)call.GetArguments()[0]!).SelectMany(set => set.Upserts)];
    }

    /// <summary>
    /// Знімок структури з ОДНІЄЮ формулою підсумку і значеннями входів —
    /// щоб перерахунок мав що записати, коли гейт його пропустить.
    /// </summary>
    private void Arrange(TestDocument document)
    {
        var template = new TemplateBuilder { TemplateVersionId = SnapshotVersion };
        var sheet = template.Sheet("Water");
        var table = template.Table(sheet, "Main");

        var jan = template.Column(table, "Jan", isMonthColumn: true);
        var feb = template.Column(table, "Feb", isMonthColumn: true);
        var total = template.Column(table, "Total");
        template.Row(table, "7001001", 1);
        template.Formula(table, "[Jan] + [Feb]", column: total);

        _metadata.GetAsync(SnapshotVersion, Arg.Any<CancellationToken>()).Returns(template.Build());
        _versions.ListFormulaDependenciesAsync(SnapshotVersion, Arg.Any<CancellationToken>()).Returns([]);

        const long rowId = 1001;

        // ⚠ Той самий екземпляр на будь-який період: тест про ГЕЙТ, а не про
        // адресацію екземплярів — головне, щоб запис був можливий у кожному
        // періоді, який гейт пропустить.
        _rows.GetTableInstancesAsync(document.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var key = (PeriodKey)callInfo[1]!;

                return (IReadOnlyList<TableInstanceRef>)
                [
                    new TableInstanceRef(
                        document.TableInstanceId, document.DocumentId, table.Id, SnapshotVersion, key.Value),
                ];
            });

        _rows.GetRowIdsBatchAsync(
                Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [document.TableInstanceId] = new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["7001001"] = rowId,
                },
            });

        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [document.TableInstanceId] =
                [
                    new CellRecord(
                        new CellAddress(document.PeriodKey, rowId, jan.Id), table.Id,
                        new CellValueData { ValueNumeric = 10m }),
                    new CellRecord(
                        new CellAddress(document.PeriodKey, rowId, feb.Id), table.Id,
                        new CellValueData { ValueNumeric = 5m }),
                ],
            });

        _cells.ReadCellsAsync(Arg.Any<IReadOnlyList<CellAddress>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<CellAddress, CellValueData>());

        _periods.FindPeriodBoundsAsync(
                document.DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
    }

    private RecalculationJob Job(Ecr.Infrastructure.Persistence.EcrDbContext db)
        => new(db, new StubRunner(), RunHandler(), Formulas(), new TestClock(DateTime.UtcNow));

    private RecalculationService Formulas()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        // ⛔ Заглушку `IUnitOfWork` треба НАЛАШТУВАТИ на виклик замикання.
        // `DAT-02` п.4 обгорнув тіло циклу `RecalculationService.RunAsync` у
        // `ExecuteInTransactionAsync`, а NSubstitute за замовчуванням повертає
        // `Task.CompletedTask` і передане замикання НЕ ВИКЛИКАЄ взагалі — тобто
        // `ApplyAsync` не відбувається, і три тести цього файлу починають
        // падати на `Applied()` з «Sequence contains no matching element».
        //
        // ⚠ Той самий різновид пастки вже описано в конструкторі
        // `PatchCellsTests` (`Q-243`): без цього рядка тест мовчки перестає
        // щось доводити — тут він хоча б падає гучно.
        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
           .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        return new(
            _cells,
            _rows,
            _periods,
            _metadata,
            _versions,
            new RealFormulaEngine(),
            units,
            Substitute.For<IRegistryStore>(),
            _headers,
            Substitute.For<IAuditWriter>(),
            new TestClock(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            uow, Substitute.For<Ecr.Application.Ports.ISheetEditGate>());
    }

    /// <summary>Порожня шапка документа — тести цього файлу її не читають.</summary>
    private static IDocumentHeaderStore CreateHeaderStore()
    {
        var store = Substitute.For<IDocumentHeaderStore>();
        store.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());
        return store;
    }

    private static RunCalculationHandler RunHandler()
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            Substitute.For<ICalculationResultStore>(),
            Substitute.For<IBackgroundJobScheduler>(),
            Substitute.For<IUnitOfWork>(),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            new TestClock(DateTime.UtcNow));

    /// <summary>Оркестратор методологій: прогін завжди «успішний і порожній».</summary>
    private sealed class StubRunner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }

    private sealed class NoOpProgress : IJobProgress
    {
        public static readonly NoOpProgress Instance = new();

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
