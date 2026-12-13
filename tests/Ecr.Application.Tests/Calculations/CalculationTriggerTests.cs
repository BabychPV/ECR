// tests/Ecr.Application.Tests/Calculations/CalculationTriggerTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// Автоперерахунок після запису без людини (<see cref="CalculationTrigger"/>, HSE301 A4, V-5 → <c>D-174</c>).
/// </summary>
/// <remarks>
/// ⚠ Тут — правило «куди можна» і форма постановки. Що черга лишає ОДНУ задачу
/// на кілька викликів — доводить справжній планувальник
/// (<c>AutoRecalcAfterMaterializeTests</c>).
/// </remarks>
public sealed class CalculationTriggerTests
{
    private const long DocumentId = 4501;
    private static readonly PeriodKey Period = new(202601);
    private static readonly int[] IncludedThree = [1, 2, 3];
    private static readonly int[] IncludedOne = [1];

    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IWorkflowStore _workflow = Substitute.For<IWorkflowStore>();
    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
    private readonly IDocumentSheetCopyStore _sheetCopies = Substitute.For<IDocumentSheetCopyStore>();

    public CalculationTriggerTests()
    {
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IRecalculationJob~auto");

        // ✎ PSS-07 (D-561): залежні — каскад, ставляться з відкладенням.
        _jobs.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IRecalculationJob~auto");
        _workflow.GetSheetsAsync(DocumentId, Period, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<ApprovalState>());
        _documents.GetIncludedSheetIdsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(Array.Empty<int>());
        _sheetCopies.ListGroupsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(Array.Empty<SheetCopyGroupInfo>());
    }

    private CalculationTrigger Trigger() => new(_jobs, _periods, _workflow, _documents, _sheetCopies);

    private void State(PeriodState? state)
        => _periods.FindPeriodStateAsync(DocumentId, Period.Value, Arg.Any<CancellationToken>()).Returns(state);

    /// <summary>✎ recalc-window: вікно проєкту закінчилось (типово в цих тестах — відкрите).</summary>
    private void WindowEnded()
        => _periods.FindRecalculationWindowAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(RecalculationWindowState.Ended);

    [Theory]
    [InlineData(PeriodState.Open)]
    [InlineData(PeriodState.Grace)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "HSE301-A4")]
    public async Task Відкритий_період_ставить_перерахунок_злиттям_зі_своєю_ціллю_без_автора(PeriodState state)
    {
        State(state);

        var jobId = await Trigger().RequestAsync(DocumentId, Period, CancellationToken.None);

        Assert.Equal("IRecalculationJob~auto", jobId);

        // ⛔ ✎ B83: ціль — своя (`AutoTargetOf`), не ціль кнопки й нічних дочірніх (`TargetOf`): спільна ціль зливала б
        // постановку з чужою задачею, що чекає, і позначка поданих губилась би. Автор — `null`: системна задача.
        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: `EnqueueCoalescedAsync` → `EnqueueExclusiveAsync` у
        // тригері → `Received(1)` нижче червоний, а витіснення виконуваного
        // перерахунку «гарячого» документа повертається.
        await _jobs.Received(1).EnqueueCoalescedAsync<IRecalculationJob>(
            CalculationTrigger.AutoTargetOf(DocumentId, Period),
            Arg.Any<object?>(), Arg.Any<CancellationToken>(), null);
        Assert.NotEqual(
            RecalculateDocumentHandler.TargetOf(DocumentId, Period), CalculationTrigger.AutoTargetOf(DocumentId, Period));
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueExclusiveAsync<IRecalculationJob>(
            default!, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B83")]
    public async Task Payload_без_автора_без_аркуша_з_позначкою_поданих()
    {
        State(PeriodState.Open);
        object? payload = null;
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Do<object?>(p => payload = p), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IRecalculationJob~auto");

        await Trigger().RequestAsync(DocumentId, Period, CancellationToken.None);

        // ⚠ Форма payload — та, що читає `RecalculationJob` (`RecalculationRequest`):
        // без `SheetDefId` рахується весь документ, без `TriggeredByUserId` —
        // це системна задача; `recalculateSubmitted` — подані пишуться з журналом і позначкою (B83).
        var json = System.Text.Json.JsonSerializer.Serialize(payload, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Equal(
            $$"""{"documentId":{{DocumentId}},"periodKey":{{Period.Value}},"triggeredByUserId":null,"sheetDefId":null,"recalculateSubmitted":true}""",
            json);
    }

    [Theory]
    [InlineData(PeriodState.Closed)]
    [InlineData(PeriodState.Scheduled)]
    [InlineData(null)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "HSE301-A4")]
    public async Task Закритий_ще_не_відкритий_чи_невідомий_період_нуль_задач(PeriodState? state)
    {
        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: прибрати перевірку `RecalculationWritePolicy` у
        // тригері → `Closed` ставить задачу, яка впаде в `RecalculationJob`
        // і лишить у журналі провалений перерахунок на кожен пізній збір.
        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): закритий період відмовляє лише ПОЗА вікном проєкту.
        WindowEnded();
        State(state);

        var jobId = await Trigger().RequestAsync(DocumentId, Period, CancellationToken.None);

        Assert.Null(jobId);
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(
            default!, default, default, default);
    }

    /// <summary>
    /// ✎ P-1201-LIMITS: правка адміністратора в закритому місяці ставить той самий відкладений автоперерахунок і називає рівно цей
    /// період; звичайна правка закритого — ні; архів, «затверджено все», не відкритий і невідомий період — ні, навіть адміністратору.
    /// </summary>
    /// <remarks>
    /// Мутації (локально) у <c>CalculationTrigger</c>: закритий відмовляє й адміністраторові; закритий пускає всіх; payload без
    /// <c>AdminClosedPeriods</c>; архів чи затверджене для нього не перевіряється — червоний.
    /// </remarks>
    [Theory]
    [InlineData(PeriodState.Closed, true, false, false, true)]
    [InlineData(PeriodState.Closed, false, false, false, false)]
    [InlineData(PeriodState.Closed, true, true, false, false)]
    [InlineData(PeriodState.Closed, true, false, true, false)]
    [InlineData(PeriodState.Scheduled, true, false, false, false)]
    [InlineData(null, true, false, false, false)]
    [InlineData(PeriodState.Open, false, false, false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task Правка_закритого_місяця_ставить_лише_адміністраторові_поза_архівом_і_затвердженим(
        PeriodState? state, bool admin, bool archived, bool allApproved, bool enqueued)
    {
        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): закритий період відмовляє лише ПОЗА вікном проєкту.
        WindowEnded();
        State(state);
        _periods.IsDocumentProjectArchivedOrArchivingAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(archived);
        if (allApproved)
        {
            Sheets(Approved(1));
        }

        object? payload = null;
        _jobs.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                CalculationTrigger.AutoTargetOf(DocumentId, Period), Arg.Do<object?>(p => payload = p),
                CalculationTrigger.EditDebounce, Arg.Any<CancellationToken>(), null)
            .Returns("IRecalculationJob~edit");

        var jobId = admin
            ? await Trigger().RequestAfterClosedEditAsync(DocumentId, Period, null, CancellationToken.None)
            : await Trigger().RequestAfterEditAsync(DocumentId, Period, CancellationToken.None);

        Assert.Equal(enqueued ? "IRecalculationJob~edit" : null, jobId);
        Assert.Equal(enqueued, payload is not null);
        if (enqueued)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(payload, System.Text.Json.JsonSerializerOptions.Web);
            Assert.Contains(
                admin ? $"\"adminClosedPeriods\":[{Period.Value}]" : "\"adminClosedPeriods\":null", json, StringComparison.Ordinal);
            Assert.Contains("\"recalculateSubmitted\":true", json, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// ⛔ integ-issues-stale-header-2 (тестер b57c, маршрут <c>issues-fresh</c>, бюджет 20 с): від правки до «No issues»
    /// проходять прохід формул правки (~1–2 с), вікно злиття <see cref="CalculationTrigger.EditDebounce"/>, сам прогін і
    /// опитування чипа (3 с). При вікні 20 с проблема не зникала сама в бюджеті ніколи — клієнт був ні до чого.
    /// </summary>
    /// <remarks>
    /// Мутація (локально): <c>EditDebounce = TimeSpan.FromSeconds(20)</c> — червоний; <c>TimeSpan.Zero</c> — червоний (без
    /// вікна серія правок підряд — прогін на кожну).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-577")]
    public void Вікно_злиття_лишає_проблемі_зникнути_в_межах_бюджету_тестера()
    {
        // ✎ fx-calc-issues-ui-1213: ціль людини — ≤ 5 с (b67: 7,5 с); чип опитує щосекунди, поки задача очікується чи рахується.
        var formulaPass = TimeSpan.FromSeconds(1);
        var smallRun = TimeSpan.FromSeconds(1);
        var chipPoll = TimeSpan.FromSeconds(1);
        var testerBudget = TimeSpan.FromSeconds(10);
        var fromEdit = formulaPass + CalculationTrigger.EditDebounce + smallRun + chipPoll;

        Assert.True(CalculationTrigger.EditDebounce > TimeSpan.Zero, "без вікна злиття кожна правка серії — окремий прогін");
        Assert.True(fromEdit <= testerBudget / 2, $"від правки до оновлення Issues {fromEdit.TotalSeconds} с — більше половини бюджету тестера");
    }

    /// <summary>
    /// ⛔ B83 (слово людини 07.11: «тільки погоджені не мають перераховуватися»): автоперерахунок після збору PI на
    /// документі з затвердженим, поданим і чернетковим аркушем ставиться — з позначкою поданих і своєю ціллю (затверджений
    /// пропускає сама задача, <c>RecalculationJob.SkippedScopesAsync</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ ДОКАЗ (локально): повернути в <c>RequestAsync</c> стару перевірку «будь-який поданий/затверджений —
    /// <c>RecalculationWritePolicy.Check(state, submitted)</c>» — <c>null</c>, червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B83")]
    public async Task Збір_на_документі_з_затвердженим_поданим_і_чернеткою_ставиться_з_позначкою_поданих()
    {
        State(PeriodState.Open);
        Sheets(Approved(1), Submitted(2), Draft(3));
        object? payload = null;
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Do<object?>(p => payload = p), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("IRecalculationJob~collected");

        var jobId = await Trigger().RequestAsync(DocumentId, Period, CancellationToken.None);

        Assert.Equal("IRecalculationJob~collected", jobId);
        await _jobs.Received(1).EnqueueCoalescedAsync<IRecalculationJob>(
            CalculationTrigger.AutoTargetOf(DocumentId, Period),
            Arg.Any<object?>(), Arg.Any<CancellationToken>(), null);
        var json = System.Text.Json.JsonSerializer.Serialize(payload, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Contains("\"recalculateSubmitted\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"triggeredByUserId\":null", json, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B83")]
    public async Task Збір_на_документі_лише_з_поданим_аркушем_ставиться()
    {
        State(PeriodState.Open);
        Sheets(Submitted(1));

        Assert.Equal("IRecalculationJob~auto", await Trigger().RequestAsync(DocumentId, Period, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B83")]
    public async Task Збір_на_документі_де_затверджено_все_нуль_задач()
    {
        State(PeriodState.Open);
        Sheets(Approved(1), Approved(2));

        Assert.Null(await Trigger().RequestAsync(DocumentId, Period, CancellationToken.None));
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(
            default!, default, default, default);
    }

    /// <summary>
    /// ⛔ B63 (слово людини 07.11: «тільки погоджені не мають перераховуватися»): залежний документ із затвердженим,
    /// поданим і чернетковим аркушем ставиться на перерахунок — з позначкою поданих і своєю ціллю.
    /// </summary>
    /// <remarks>
    /// ⛔ ДОКАЗ (локально, B63): тіло <c>RequestDependentsAsync</c> → тодішній <c>RequestAsync</c> (будь-який
    /// поданий/затверджений — відмова) — <c>null</c>, червоний. ✎ B83: <c>RequestAsync</c> тепер за тим самим правилом.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B63")]
    public async Task Залежний_із_затвердженим_поданим_і_чернеткою_ставиться_з_позначкою_поданих()
    {
        State(PeriodState.Open);
        Sheets(Approved(1), Submitted(2), Draft(3));
        object? payload = null;
        _jobs.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Do<object?>(p => payload = p), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(),
                Arg.Any<int?>())
            .Returns("IRecalculationJob~dep");

        var jobId = await Trigger().RequestDependentsAsync(DocumentId, Period, CancellationToken.None);

        Assert.Equal("IRecalculationJob~dep", jobId);

        // ✎ PSS-07 (D-561): залежні — каскад, з відкладенням CascadeDebounce (≤ 15 с, рішення людини).
        await _jobs.Received(1).EnqueueCoalescedDelayedAsync<IRecalculationJob>(
            CalculationTrigger.DependentsTargetOf(DocumentId, Period),
            Arg.Any<object?>(), CalculationTrigger.CascadeDebounce, Arg.Any<CancellationToken>(), null);
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default, default);
        var json = System.Text.Json.JsonSerializer.Serialize(payload, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Equal(
            $$"""{"documentId":{{DocumentId}},"periodKey":{{Period.Value}},"triggeredByUserId":null,"sheetDefId":null,"recalculateSubmitted":true}""",
            json);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B63")]
    public async Task Залежний_де_затверджено_все_нуль_задач()
    {
        State(PeriodState.Open);
        Sheets(Approved(1), Approved(2));

        Assert.Null(await Trigger().RequestDependentsAsync(DocumentId, Period, CancellationToken.None));
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(
            default!, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B63")]
    public async Task Залежний_зі_складом_затверджені_стани_але_аркуш_складу_без_стану_ставиться()
    {
        // Аркуш 3 складу ще не подавався (стану немає) — він чернетка, його треба рахувати.
        State(PeriodState.Open);
        Sheets(Approved(1), Approved(2));
        _documents.GetIncludedSheetIdsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(IncludedThree);

        var jobId = await Trigger().RequestDependentsAsync(DocumentId, Period, CancellationToken.None);

        Assert.Equal("IRecalculationJob~auto", jobId);
    }

    /// <summary>
    /// ⛔ B97 (F13 batch-5): затверджений оригінал аркуша з НЕзатвердженою копією (RS) — є що рахувати; затверджені
    /// оригінал і копія — «нічого», задача не ставиться (доти без зареєстрованих сховищ складу вона ставилась і
    /// відмовлялась уже в задачі).
    /// </summary>
    /// <remarks>
    /// ⛔ ДОКАЗ (локально): у <c>AllApprovedAsync</c> ігнорувати копії (порожній <c>copiesBySheet</c>) — «чернеткова
    /// копія» дає <c>null</c>, червоний.
    /// </remarks>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B97")]
    public async Task Копія_аркуша_рахується_окремо_від_оригіналу(bool dependents, bool copyApproved, bool expectQueued)
    {
        const long copyId = 77;
        State(PeriodState.Open);
        _documents.GetIncludedSheetIdsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(IncludedOne);
        _sheetCopies.ListGroupsAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns(new[] { new SheetCopyGroupInfo(1, null, [new SheetCopyOrdinal(copyId, 2)]) });
        Sheets(Approved(1), copyApproved ? Approved(1, copyId) : Submitted(1, copyId));

        var trigger = Trigger();
        var jobId = dependents
            ? await trigger.RequestDependentsAsync(DocumentId, Period, CancellationToken.None)
            : await trigger.RequestAsync(DocumentId, Period, CancellationToken.None);

        Assert.Equal(expectQueued, jobId is not null);
    }

    /// <summary>
    /// ⛔ B97 (F13 batch-5): документ АРХІВОВАНОГО (чи того, що архівується) проєкту не ставиться ні автоперерахунком
    /// збору, ні перерахунком залежних — навіть коли виняток «місяць відкрито для документа» тримає період у
    /// <c>Grace</c>. Доти задача ставилась і відмовлялась уже в <c>RecalculationJob</c> (B69).
    /// </summary>
    /// <remarks>⛔ ДОКАЗ (локально): прибрати перевірку <c>IsDocumentProjectArchivedOrArchivingAsync</c> у тригері — задачу поставлено, червоний.</remarks>
    [Theory]
    [InlineData(false, PeriodState.Open)]
    [InlineData(false, PeriodState.Grace)]
    [InlineData(true, PeriodState.Open)]
    [InlineData(true, PeriodState.Grace)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B97")]
    public async Task Архівований_проєкт_нуль_задач(bool dependents, PeriodState state)
    {
        State(state);
        Sheets(Draft(1));
        _periods.IsDocumentProjectArchivedOrArchivingAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(true);

        var trigger = Trigger();
        var jobId = dependents
            ? await trigger.RequestDependentsAsync(DocumentId, Period, CancellationToken.None)
            : await trigger.RequestAsync(DocumentId, Period, CancellationToken.None);

        Assert.Null(jobId);
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(
            default!, default, default, default);
    }

    [Theory]
    [InlineData(PeriodState.Closed)]
    [InlineData(PeriodState.Scheduled)]
    [InlineData(null)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B63")]
    public async Task Залежний_у_закритому_чи_не_відкритому_періоді_нуль_задач(PeriodState? state)
    {
        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): закритий період відмовляє лише ПОЗА вікном проєкту.
        WindowEnded();
        State(state);
        Sheets(Draft(1));

        Assert.Null(await Trigger().RequestDependentsAsync(DocumentId, Period, CancellationToken.None));
        await _jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(
            default!, default, default, default);
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 1–2): місяць, ЗАКРИТИЙ для вводу, у відкритому
    /// вікні проєкту — автоперерахунок ставиться всіма шляхами тригера: після збору (<c>RequestAsync</c>), каскад залежного
    /// документа (<c>RequestDependentsAsync</c>) і після правки (<c>RequestAfterEditAsync</c>, без <c>AdminClosedPeriods</c>:
    /// обхід адміністратора тут не потрібен). Запланований і невідомий період не ставляться й у вікні.
    /// </summary>
    /// <remarks>Мутація (локально): <c>RecalculationWritePolicy.Check</c> відмовляє за самим <c>Closed</c> — три червоні рядки.</remarks>
    [Theory]
    [InlineData("collect")]
    [InlineData("dependents")]
    [InlineData("edit")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Закритий_для_вводу_місяць_у_вікні_проєкту_ставить_автоперерахунок(string path)
    {
        State(PeriodState.Closed);
        Sheets(Draft(1));
        object? payload = null;
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Do<object?>(p => payload = p), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("job");
        _jobs.EnqueueCoalescedDelayedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Do<object?>(p => payload = p), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("job");

        var jobId = path switch
        {
            "collect" => await Trigger().RequestAsync(DocumentId, Period, CancellationToken.None),
            "dependents" => await Trigger().RequestDependentsAsync(DocumentId, Period, CancellationToken.None),
            _ => await Trigger().RequestAfterEditAsync(DocumentId, Period, CancellationToken.None),
        };

        Assert.Equal("job", jobId);
        var json = System.Text.Json.JsonSerializer.Serialize(payload, System.Text.Json.JsonSerializerOptions.Web);
        Assert.DoesNotContain("\"adminClosedPeriods\":[", json, StringComparison.Ordinal);

        // Контроль: запланований період не ставиться й у вікні.
        State(PeriodState.Scheduled);
        Assert.Null(await Trigger().RequestAsync(DocumentId, Period, CancellationToken.None));
    }

    private void Sheets(params ApprovalState[] states)
        => _workflow.GetSheetsAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(states);

    private static ApprovalState Draft(int sheetDefId, long? sheetCopyId = null)
        => new(DocumentId, sheetDefId, Period.Value, sheetCopyId);

    private static ApprovalState Submitted(int sheetDefId, long? sheetCopyId = null)
    {
        var state = Draft(sheetDefId, sheetCopyId);
        state.Submit(userId: 9, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        return state;
    }

    private static ApprovalState Approved(int sheetDefId, long? sheetCopyId = null)
    {
        var state = Submitted(sheetDefId, sheetCopyId);
        state.Approve(userId: 10, new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc));
        return state;
    }
}
