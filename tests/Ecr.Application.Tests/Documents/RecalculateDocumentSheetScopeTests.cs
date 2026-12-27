using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// RC14 (приймальна №10, P2-3): глухий кут «один аркуш затверджено, на іншому — чернетка». Перерахунок
/// ОБЛАСТІ (<c>sheetDefId</c>) чернеткового аркуша не відхиляється через ПОДАНИЙ СУСІДНІЙ аркуш; поданий
/// аркуш області, закритий період і схований аркуш — відхиляються, як і раніше.
/// </summary>
/// <remarks>
/// Мутація (локально): у <c>RecalculateDocumentHandler</c> прибрати фільтр за <c>sheetDefId</c> перед
/// <c>RecalculationWritePolicy.Check</c> — червоніє перший тест.
/// </remarks>
public sealed class RecalculateDocumentSheetScopeTests
{
    private const long Document = 900;
    private const int Project = 1;
    private const int Period = 202610;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-9.17")]
    public async Task Область_чернеткового_аркуша_не_відхиляється_через_поданий_сусідній()
    {
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: null);

        var jobId = await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: 1, CancellationToken.None);

        Assert.Equal("job-1", jobId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-9.17")]
    public async Task Область_самого_затвердженого_аркуша_відхиляється_старим_входом()
    {
        // ✎ UAT-recalc-ux: затверджений аркуш області — «рахувати нічого»; старий вхід (без переліку) лишає 4221.
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: null, approved: true);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: 3, CancellationToken.None));

        Assert.Equal("ECR-CALC-4221", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-4221.sheetsSubmitted", error.Details?["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-9.17")]
    public async Task Перерахунок_усього_документа_з_одним_поданим_аркушем_ставиться_в_чергу_а_не_відхиляється()
    {
        // RC15 (P2-A): подані/затверджені аркуші задача ПРОПУСКАЄ, а не відмовляє цілому запиту; відмова
        // «усі аркуші подані» (немає що рахувати) — у задачі, яка знає склад аркушів періоду.
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: null);

        var jobId = await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);

        Assert.Equal("job-1", jobId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-9.17")]
    public async Task Поданий_але_не_затверджений_аркуш_області_перераховується()
    {
        // ✎ UAT-recalc-ux (слово людини 07.11: «тільки погоджені не мають перераховуватися»).
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: null);

        var outcome = await fixture.Handler.RequestAsync(Document, new PeriodKey(Period), sheetDefId: 3, CancellationToken.None);

        Assert.Equal("job-1", outcome.JobId);
        Assert.Empty(outcome.Skipped);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-9.17")]
    public async Task Затверджено_все_відповідь_без_задачі_з_переліком_аркушів_складу()
    {
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: null, alsoSubmittedSheet: 1, approved: true);
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "S" });
        IReadOnlyList<SkippedSheet> rows =
        [
            new(Document, "D", null, 1, "S1", name, Period, "Approved"),
            new(Document, "D", null, 3, "S3", name, Period, "Approved"),
            new(Document, "D", null, 7, "S7", name, Period, "Approved"),   // поза складом документа — не називається
        ];
        fixture.Workflow.ListApprovedSheetsAsync(null, Document, Period, RecalculationSkips.MaxListed + 1, Arg.Any<CancellationToken>())
               .Returns(rows);

        var outcome = await fixture.Handler.RequestAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);

        Assert.True(outcome.NothingToRecalculate);
        Assert.Equal([1, 3], outcome.Skipped.Select(s => s.SheetDefId));
        await fixture.Jobs.DidNotReceiveWithAnyArgs()
            .EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F13-p218")]
    public async Task Затверджені_оригінали_але_копія_чернетка_документ_і_область_ставляться_в_чергу()
    {
        // F13 p218 (правило людини 07.11): затверджено оригінали обох аркушів складу, але копія аркуша 3 — чернетка.
        // Рахувати є що (копію): ні документ, ні область аркуша 3 не відмовляють 4221 і не відповідають «нічого».
        // Мутація: повернути `IsSubmitted` до «будь-який затверджений рядок аркуша» — обидва виклики дають 4221.
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: null, alsoSubmittedSheet: 1, approved: true, copyOfSheet3: 77);

        var whole = await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);
        var scoped = await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: 3, CancellationToken.None);

        Assert.Equal("job-1", whole);
        Assert.Equal("job-1", scoped);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F13-p218")]
    public async Task Затверджені_оригінал_і_копія_область_відхиляється_як_раніше()
    {
        // Легітимна відмова лишається: затверджено все в області (оригінал і копія) — рахувати нічого.
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: null, approved: true, copyOfSheet3: 77, copyApproved: true);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: 3, CancellationToken.None));

        Assert.Equal("err.ECR-CALC-4221.sheetsSubmitted", error.Details?["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-9.7")]
    public async Task Перерахунок_усього_документа_у_закритому_періоді_поза_вікном_відхиляється()
    {
        // ✎ recalc-window (рішення людини 12.12, план §1.2): відмова закритому періоду — лише ПОЗА вікном проєкту.
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: null, periodState: PeriodState.Closed, windowEnded: true);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None));

        Assert.Equal("err.ECR-CALC-4221.windowClosed", error.Details?["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-9.7")]
    public async Task Область_у_закритому_періоді_поза_вікном_відхиляється_навіть_без_поданих_аркушів()
    {
        // ✎ recalc-window (рішення людини 12.12, план §1.2): відмова закритому періоду — лише ПОЗА вікном проєкту.
        var fixture = Arrange(submittedSheet: null, hiddenSheet: null, periodState: PeriodState.Closed, windowEnded: true);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: 1, CancellationToken.None));

        Assert.Equal("err.ECR-CALC-4221.windowClosed", error.Details?["messageKey"]);

        // У вікні та сама область рахується (поданий сусід не заважає області чернетки).
        var inWindow = Arrange(submittedSheet: null, hiddenSheet: null, periodState: PeriodState.Closed);
        Assert.Equal("job-1", await inWindow.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: 1, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.14")]
    public async Task Схований_аркуш_як_область_дає_404_а_не_стан_і_нічого_не_ставить_у_чергу()
    {
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: 1);

        await Assert.ThrowsAsync<NotFoundException>(
            () => fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: 1, CancellationToken.None));

        await fixture.Jobs.DidNotReceiveWithAnyArgs()
            .EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default);
        await fixture.Jobs.DidNotReceiveWithAnyArgs()
            .EnqueueExclusiveAsync<IRecalculationJob>(default!, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-9.17")]
    public async Task Перерахунок_усього_документа_де_затверджені_усі_аркуші_відхиляється_швидко()
    {
        var fixture = Arrange(submittedSheet: 3, hiddenSheet: null, alsoSubmittedSheet: 1, approved: true);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None));

        Assert.Equal("ECR-CALC-4221", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-4221.sheetsSubmitted", error.Details?["messageKey"]);
        await fixture.Jobs.DidNotReceiveWithAnyArgs()
            .EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.14")]
    public async Task Recalculate_whole_document_with_denied_sheet_is_refused_without_state_oracle()
    {
        // N1-06: перерахунок усього документа пише в таблиці схованого аркуша, а 202/4221 розкривали б його
        // стан. Однакова 403 — і коли схований аркуш у чернетці (раніше 202), і коли подані ВСІ аркуші
        // (раніше 4221 sheetsSubmitted); нічого не ставиться в чергу.
        var draft = Arrange(submittedSheet: null, hiddenSheet: 1);
        var submitted = Arrange(submittedSheet: 1, hiddenSheet: 1, alsoSubmittedSheet: 3);

        var inDraft = await Assert.ThrowsAsync<AccessDeniedException>(
            () => draft.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None));
        var inSubmitted = await Assert.ThrowsAsync<AccessDeniedException>(
            () => submitted.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None));

        Assert.Equal("ECR-AUTH-0403", inDraft.ErrorCode);
        Assert.Equal("err.ECR-AUTH-0403.recalcNeedsFullRead", inDraft.Details?["messageKey"]);
        Assert.Equal(inDraft.ErrorCode, inSubmitted.ErrorCode);
        Assert.Equal(inDraft.Details?["messageKey"], inSubmitted.Details?["messageKey"]);
        Assert.Equal(inDraft.Message, inSubmitted.Message);

        foreach (var fixture in new[] { draft, submitted })
        {
            await fixture.Jobs.DidNotReceiveWithAnyArgs()
                .EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default);
            await fixture.Jobs.DidNotReceiveWithAnyArgs()
                .EnqueueExclusiveAsync<IRecalculationJob>(default!, default, default);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.14")]
    public async Task Перерахунок_усього_документа_без_схованих_аркушів_не_зачіпається_перевіркою_читання()
    {
        // Контроль: читач без заборон на аркуші склад документа перераховує як і раніше.
        var fixture = Arrange(submittedSheet: null, hiddenSheet: null);

        var jobId = await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);

        Assert.Equal("job-1", jobId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "AN-91-N2")]
    public async Task Різні_області_одного_документа_й_періоду_мають_різні_цілі_черги()
    {
        // AN-91 (N2): черга поглинає постановку наявною Queued на ТУ САМУ ціль і лишає її payload. Ціль без
        // аркуша зливала б запит аркуша B (чи автоперерахунок усього документа) у чергову задачу аркуша A —
        // B лишався б застарілим. Мутація: у обробнику `ScopedTargetOf(documentId, periodKey, sheetDefId)` →
        // `TargetOf(documentId, periodKey)` — тест червоніє (усі три цілі збігаються).
        var fixture = Arrange(submittedSheet: null, hiddenSheet: null);
        var period = new PeriodKey(Period);

        await fixture.Handler.HandleAsync(Document, period, sheetDefId: 1, CancellationToken.None);
        await fixture.Handler.HandleAsync(Document, period, sheetDefId: 3, CancellationToken.None);
        await fixture.Handler.HandleAsync(Document, period, sheetDefId: null, CancellationToken.None);

        var targets = fixture.Jobs.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
            .Select(c => (string)c.GetArguments()[0]!)
            .ToList();

        Assert.Equal(3, targets.Count);
        Assert.Equal(3, targets.Distinct(StringComparer.Ordinal).Count());
        // Увесь документ — та сама ціль, що в автоперерахунку, правки шапки й нічного розкладу.
        Assert.Equal(RecalculateDocumentHandler.TargetOf(Document, period), targets[2]);
        Assert.Equal(RecalculateDocumentHandler.ScopedTargetOf(Document, period, 1), targets[0]);
        Assert.Equal(RecalculateDocumentHandler.ScopedTargetOf(Document, period, 3), targets[1]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "AN-91-N2")]
    public void Ціль_без_області_збігається_з_двопараметровою_а_з_областю_не_є_її_префіксом_іншої_області()
    {
        var period = new PeriodKey(Period);

        Assert.Equal(
            RecalculateDocumentHandler.TargetOf(Document, period),
            RecalculateDocumentHandler.ScopedTargetOf(Document, period, null));
        // Аркуш 1 і аркуш 12 — різні цілі (Quartz зіставляє за префіксом із роздільником `~`, але
        // ключ не повинен залежати від цього).
        Assert.NotEqual(
            RecalculateDocumentHandler.ScopedTargetOf(Document, period, 1),
            RecalculateDocumentHandler.ScopedTargetOf(Document, period, 12));
    }

    /// <remarks>
    /// B81 (F13 #877): запобіжник B69 в обробнику не мав модульного тесту. Архівований (чи той, що архівується) проєкт —
    /// відмова <c>err.ECR-CALC-4221.projectArchived</c> ДО стану періоду, і нічого не ставиться в чергу, навіть коли
    /// місяць відкритий (виняток «відкрито для документа» піднімає закритий місяць до Grace). Мутація: прибрати перевірку
    /// <c>IsDocumentProjectArchivedOrArchivingAsync</c> в <c>RecalculateDocumentHandler</c> — задача ставиться, червоний.
    /// Контроль: той самий документ без архівації ставиться в чергу.
    /// </remarks>
    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "B81-4")]
    public async Task Архівований_проєкт_відхиляється_до_стану_періоду_і_нічого_не_ставить_у_чергу(int? sheetDefId)
    {
        var fixture = Arrange(submittedSheet: null, hiddenSheet: null, periodState: PeriodState.Grace, projectArchived: true);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId, CancellationToken.None));

        Assert.Equal("ECR-CALC-4221", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-4221.projectArchived", error.Details?["messageKey"]);
        await fixture.Jobs.DidNotReceiveWithAnyArgs()
            .EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default);
        await fixture.Jobs.DidNotReceiveWithAnyArgs()
            .EnqueueExclusiveAsync<IRecalculationJob>(default!, default, default);

        var control = Arrange(submittedSheet: null, hiddenSheet: null, periodState: PeriodState.Grace);
        Assert.Equal("job-1", await control.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId, CancellationToken.None));
    }

    /// <summary>
    /// ✎ AC-45: адміністратор рахує закритий період без перевідкриття — подія й названий період у задачі; архів і решта — ні.
    /// ✎ recalc-window (рішення людини 12.12): обхід потрібен лише ПОЗА вікном проєкту (у вікні закритий місяць рахує кожен).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Закритий_період_рахує_лише_адміністратор_з_подією(bool mayRecalculate)
    {
        var audit = Substitute.For<IAuditWriter>();
        var plain = Arrange(null, null, PeriodState.Closed, mayRecalculate: mayRecalculate, audit: audit, windowEnded: true);
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => plain.Handler.HandleAsync(Document, new PeriodKey(Period), null, CancellationToken.None));
        Assert.Equal("err.ECR-CALC-4221.windowClosed", refused.Details?["messageKey"]);
        await audit.DidNotReceiveWithAnyArgs().WriteSecurityEventAsync(default!, default);

        // Без рекордера (обхід без сліду) — відмова й адміністратору.
        var silent = Arrange(null, null, PeriodState.Closed, administrator: true, windowEnded: true);
        await Assert.ThrowsAsync<BusinessRuleException>(
            () => silent.Handler.HandleAsync(Document, new PeriodKey(Period), null, CancellationToken.None));

        var admin = Arrange(null, null, PeriodState.Closed, mayRecalculate: mayRecalculate, administrator: true, audit: audit, windowEnded: true);
        Assert.Equal("job-1", await admin.Handler.HandleAsync(Document, new PeriodKey(Period), null, CancellationToken.None));
        await audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == AdminBypassRecorder.EventType && e.DetailsJson!.Contains("ClosedPeriod")),
            Arg.Any<CancellationToken>());
        var payload = admin.Jobs.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name is nameof(IBackgroundJobScheduler.EnqueueExclusiveAsync)
                or nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
            .GetArguments()[1]!;
        Assert.Equal([Period], (int[])payload.GetType().GetProperty("AdminClosedPeriods")!.GetValue(payload)!);

        // Відкритий період — без події й без винятку.
        audit.ClearReceivedCalls();
        var open = Arrange(null, null, PeriodState.Open, mayRecalculate: mayRecalculate, administrator: true, audit: audit);
        await open.Handler.HandleAsync(Document, new PeriodKey(Period), null, CancellationToken.None);
        await audit.DidNotReceiveWithAnyArgs().WriteSecurityEventAsync(default!, default);

        var archived = Arrange(null, null, PeriodState.Closed, projectArchived: true, administrator: true, audit: audit, windowEnded: true);

        // У вікні проєкту закритий період адміністратор рахує як усі — без обходу й без події.
        audit.ClearReceivedCalls();
        var inWindow = Arrange(null, null, PeriodState.Closed, mayRecalculate: mayRecalculate, administrator: true, audit: audit);
        Assert.Equal("job-1", await inWindow.Handler.HandleAsync(Document, new PeriodKey(Period), null, CancellationToken.None));
        await audit.DidNotReceiveWithAnyArgs().WriteSecurityEventAsync(default!, default);
        refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => archived.Handler.HandleAsync(Document, new PeriodKey(Period), null, CancellationToken.None));
        Assert.Equal("err.ECR-CALC-4221.projectArchived", refused.Details?["messageKey"]);
    }

    private static Fixture Arrange(
        int? submittedSheet, int? hiddenSheet, PeriodState periodState = PeriodState.Open, int? alsoSubmittedSheet = null,
        bool approved = false, long? copyOfSheet3 = null, bool copyApproved = false,
        ITemplateLayoutRegistry? layouts = null, Action<IPeriodStore>? configurePeriods = null,
        IProjectVersionTimeline? timeline = null, bool projectArchived = false, bool mayRecalculate = false,
        bool administrator = false, IAuditWriter? audit = null, bool windowEnded = false, AccessProfile? reader = null)
    {
        var builder = new AccessBuilder { UserId = 9 }
            .Permission(RecalculateDocumentHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (mayRecalculate)
        {
            builder.Permission(RecalculateDocumentHandler.PreemptPermission);
        }

        if (hiddenSheet is { } hidden)
        {
            builder.Deny(ResourceKind.Sheet, hidden);
        }

        if (administrator)
        {
            builder.Permission(AccessProfile.AdministerAllPermission);
        }

        var journal = new AdminBypassJournal();
        var profile = reader ?? builder.Build().ForAdministrator(new HashSet<int> { AccessBuilder.ProjectId }, journal);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(Document, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, SnapshotOfTwoSheets()));

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        var documents = Substitute.For<IDocumentStore>();
        documents.HasSheetAsync(Document, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        documents.GetIncludedSheetIdsAsync(Document, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<int>>([1, 3]));

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodStateAsync(Document, Period, Arg.Any<CancellationToken>()).Returns((PeriodState?)periodState);
        periods.IsDocumentProjectArchivedOrArchivingAsync(Document, Arg.Any<CancellationToken>()).Returns(projectArchived);
        periods.FindRecalculationWindowAsync(Document, Arg.Any<CancellationToken>())
            .Returns(windowEnded
                ? Ecr.Application.Calculations.RecalculationWindowState.Ended
                : Ecr.Application.Calculations.RecalculationWindowState.Open);
        configurePeriods?.Invoke(periods);

        var states = new List<ApprovalState>();
        if (submittedSheet is { } submitted)
        {
            var state = new ApprovalState(Document, submitted, Period);
            state.Submit(userId: 5, DateTime.UtcNow);
            if (approved)
            {
                state.Approve(userId: 6, DateTime.UtcNow);
            }

            states.Add(state);
        }

        if (alsoSubmittedSheet is { } also)
        {
            var state = new ApprovalState(Document, also, Period);
            state.Submit(userId: 5, DateTime.UtcNow);
            if (approved)
            {
                state.Approve(userId: 6, DateTime.UtcNow);
            }

            states.Add(state);
        }

        var copies = Substitute.For<IDocumentSheetCopyStore>();
        IReadOnlyList<SheetCopyGroupInfo> groups = copyOfSheet3 is { } copyId
            ? [new SheetCopyGroupInfo(3, null, [new SheetCopyOrdinal(copyId, 2)])]
            : [];
        copies.ListGroupsAsync(Document, Arg.Any<CancellationToken>()).Returns(groups);

        if (copyOfSheet3 is { } approvedCopy && copyApproved)
        {
            var state = new ApprovalState(Document, 3, Period, approvedCopy);
            state.Submit(userId: 5, DateTime.UtcNow);
            state.Approve(userId: 6, DateTime.UtcNow);
            states.Add(state);
        }

        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSheetsAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(states);

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("job-1");
        jobs.EnqueueExclusiveAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("job-1");

        return new Fixture(
            new RecalculateDocumentHandler(jobs, access, user, documents, periods, workflow, copies, layouts, timeline,
                bypass: audit is null
                    ? null
                    : new AdminBypassRecorder(journal, audit, new TestClock(DateTime.UnixEpoch), user)), jobs, workflow);
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2, §6 п. 1 і 5): місяць, ЗАКРИТИЙ для вводу, у відкритому
    /// вікні проєкту — «Перерахувати» ставить звичайну задачу (без <c>AdminClosedPeriods</c>, без права правки аркуша й
    /// без винятку «якір річної розкладки»): і для річної розкладки, і для <c>PerMonthCopies</c>, якір чи ні.
    /// </summary>
    /// <remarks>
    /// Замінює тести правила B24 (<c>ClosedYearAnchorRule</c>, прибране рішенням людини 12.12):
    /// <c>B24_закритий_якір_річної_розкладки_у_відкритому_році_ставиться_в_чергу</c>,
    /// <c>Quiz1204_читач_без_права_правки_закритий_якір_не_перераховує</c>, <c>B24_контроль_PerMonthCopies_закритий_місяць_відмовляє</c>,
    /// <c>B24_контроль_закритий_увесь_рік_відмовляє</c>, <c>B24_контроль_закритий_не_якір_відмовляє</c>.
    /// ⛔ Мутація: у <c>RecalculationWritePolicy.Check</c> відмовляти за самим <c>Closed</c> — 4221, тест червоніє.
    /// </remarks>
    [Theory]
    [InlineData(true, PeriodState.Open, false)]
    [InlineData(false, PeriodState.Open, false)]
    [InlineData(true, PeriodState.Closed, false)]
    [InlineData(true, PeriodState.Open, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Закритий_для_вводу_місяць_у_вікні_проєкту_ставиться_в_чергу(bool yearLayout, PeriodState rest, bool earlier)
    {
        var fixture = ArrangeYear(yearLayout, PeriodState.Closed, rest, rest, earlier: earlier);

        var jobId = await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);

        Assert.Equal("job-1", jobId);
        var payload = fixture.Jobs.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name is nameof(IBackgroundJobScheduler.EnqueueExclusiveAsync)
                or nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
            .GetArguments()[1]!;
        Assert.Null(payload.GetType().GetProperty("AdminClosedPeriods")!.GetValue(payload));
    }

    /// <summary>
    /// ✎ recalc-window: той самий закритий місяць ПОЗА вікном проєкту — відмова <c>windowClosed</c>, нічого не ставиться
    /// (і для річної розкладки: винятку якоря немає).
    /// </summary>
    /// <remarks>⛔ Мутація: <c>Check</c> завжди <c>None</c> для вікна — задача ставиться, тест червоніє.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RECALC-WINDOW")]
    public async Task Закритий_місяць_поза_вікном_проєкту_відмовляє(bool yearLayout)
    {
        var fixture = ArrangeYear(yearLayout, PeriodState.Closed, PeriodState.Open, PeriodState.Open, windowEnded: true);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None));

        Assert.Equal("err.ECR-CALC-4221.windowClosed", error.Details?["messageKey"]);
        await fixture.Jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default, default);
        await fixture.Jobs.DidNotReceiveWithAnyArgs().EnqueueExclusiveAsync<IRecalculationJob>(default!, default, default, default);
    }

    /// <summary>
    /// ✎ LAND-YEAR B59: «Перерахувати» документа річної розкладки — одна задача «увесь рік», звужена до календарного року
    /// періоду (<c>PeriodKey = null</c>, <c>Year</c>), на власну ціль <see cref="RecalculateDocumentHandler.YearScopedTargetOf"/>:
    /// прогін одного місяця писав би лише цілі, якими той володіє, і решта C_Mm лишалась би застарілою.
    /// </summary>
    /// <remarks>
    /// ⛔ Червоне без фіксу: <c>YearLayoutYearAsync</c> → <c>null</c> — payload несе <c>PeriodKey = 202610</c>, тест червоніє;
    /// контроль (PerMonthCopies) — зелений в обох випадках. Без годинника: обробник не читає «зараз».
    /// </remarks>
    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-474")]
    public async Task B59_річний_документ_перераховує_увесь_рік_однією_задачею(int? sheetDefId)
    {
        var fixture = ArrangeYear(yearLayout: true, PeriodState.Open, PeriodState.Open, PeriodState.Open);

        await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId, CancellationToken.None);

        var (target, payload) = SingleEnqueued(fixture);
        Assert.Equal(RecalculateDocumentHandler.YearScopedTargetOf(Document, Period / 100, sheetDefId), target);
        Assert.Null(Property(payload, "PeriodKey"));
        Assert.Equal(Period / 100, Property(payload, "Year"));
        Assert.Equal(sheetDefId, Property(payload, "SheetDefId"));
    }

    /// <summary>Контроль B59: версія <c>PerMonthCopies</c> — названий період і його ціль, як доти.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-474")]
    public async Task B59_контроль_PerMonthCopies_перераховує_названий_період()
    {
        var fixture = ArrangeYear(yearLayout: false, PeriodState.Open, PeriodState.Open, PeriodState.Open);

        await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);

        var (target, payload) = SingleEnqueued(fixture);
        Assert.Equal(RecalculateDocumentHandler.TargetOf(Document, new PeriodKey(Period)), target);
        Assert.Equal(Period, Property(payload, "PeriodKey"));
        Assert.Null(payload.GetType().GetProperty("Year"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-474")]
    public void B59_річна_ціль_відрізняється_від_нічної_і_від_цілі_періоду()
    {
        var year = RecalculateDocumentHandler.YearScopedTargetOf(Document, 2099, null);

        Assert.NotEqual(RecalculateDocumentHandler.YearTargetOf(Document), year);
        Assert.NotEqual(RecalculateDocumentHandler.TargetOf(Document, new PeriodKey(209901)), year);
        Assert.NotEqual(year, RecalculateDocumentHandler.YearScopedTargetOf(Document, 2099, 1));
    }

    /// <summary>
    /// ✎ PERF-01 (D-564a, рішення людини 21.11 §6 п. 1): кнопка року річного документа — «лише змінені місяці + місяць на
    /// екрані» (рішення ухвалює перший крок ланцюжка); і в власника <c>Calculation.Recalculate</c> натискання НЕ витісняє
    /// ланцюжок, що йде (PERF-02, D-564b), — зливається.
    /// </summary>
    /// <remarks>МУТАЦІЯ: <c>SkipUnchanged = true</c> → <c>false</c> чи <c>preempt = mayPreempt</c> — червоний.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "PERF-01")]
    public async Task PERF01_кнопка_року_рахує_лише_змінені_й_місяць_на_екрані_без_витіснення(bool mayRecalculate)
    {
        var fixture = ArrangeYear(yearLayout: true, PeriodState.Open, PeriodState.Open, PeriodState.Open, mayRecalculate: mayRecalculate);

        await fixture.Handler.RequestAsync(Document, new PeriodKey(Period), sheetDefId: null, full: false, CancellationToken.None);

        var (_, payload) = SingleEnqueued(fixture);
        Assert.Equal((true, false), (Property(payload, "SkipUnchanged"), Property(payload, "ForceFull")));
        Assert.Equal([Period], (int[])Property(payload, "ScreenPeriods")!);
        await fixture.Jobs.DidNotReceiveWithAnyArgs().EnqueueExclusiveAsync<IRecalculationJob>(default!, default, default);
    }

    /// <summary>
    /// ✎ PERF-01: «Повний перерахунок» — лише з <c>Calculation.Recalculate</c> (межа на сервері): без права — 403 і нічого в
    /// черзі; з правом — <c>ForceFull</c> і витіснення ланцюжка, що йде (явний перезапуск року).
    /// </summary>
    /// <remarks>МУТАЦІЯ: прибрати перевірку <c>full &amp;&amp; !mayPreempt</c> — червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "PERF-01")]
    public async Task PERF01_повний_перерахунок_лише_з_правом_Calculation_Recalculate()
    {
        var denied = ArrangeYear(yearLayout: true, PeriodState.Open, PeriodState.Open, PeriodState.Open);
        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => denied.Handler.RequestAsync(Document, new PeriodKey(Period), sheetDefId: null, full: true, CancellationToken.None));
        Assert.Equal("ECR-AUTH-0403", error.ErrorCode);
        Assert.Equal(RecalculateDocumentHandler.PreemptPermission, error.Details?["permission"]);
        Assert.DoesNotContain(denied.Jobs.ReceivedCalls(), c => c.GetMethodInfo().Name.StartsWith("Enqueue", StringComparison.Ordinal));

        var allowed = ArrangeYear(yearLayout: true, PeriodState.Open, PeriodState.Open, PeriodState.Open, mayRecalculate: true);
        await allowed.Handler.RequestAsync(Document, new PeriodKey(Period), sheetDefId: null, full: true, CancellationToken.None);
        var (_, payload) = SingleEnqueued(allowed);
        Assert.Equal((false, true), (Property(payload, "SkipUnchanged"), Property(payload, "ForceFull")));
        await allowed.Jobs.Received(1).EnqueueExclusiveAsync<IRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    private static (string Target, object Payload) SingleEnqueued(Fixture fixture)
    {
        var call = Assert.Single(fixture.Jobs.ReceivedCalls(), c =>
            c.GetMethodInfo().Name is nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync)
                or nameof(IBackgroundJobScheduler.EnqueueExclusiveAsync));
        var args = call.GetArguments();
        return ((string)args[0]!, args[1]!);
    }

    private static object? Property(object payload, string name)
        => payload.GetType().GetProperty(name)?.GetValue(payload);

    /// <summary>
    /// ✎ D-577 (огляд H2 (a)): «Перерахувати» на ВЕСЬ документ знімає тихий автоперерахунок після правки (<c>-auto</c>), що чекає,
    /// з посиланням на задачу натискання; річна розкладка — усі місяці року; область аркуша — не знімає (не покриває документ).
    /// </summary>
    /// <remarks>Мутація (локально): прибрати блок <c>CancelQueuedAsync</c> у <c>RecalculateDocumentHandler</c> — червоний.</remarks>
    [Theory]
    [InlineData(false, null, 1)]
    [InlineData(true, null, 12)]
    [InlineData(false, 3, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "D-577")]
    public async Task H2_натискання_на_документ_знімає_автоперерахунок_що_чекає(bool yearLayout, int? sheetDefId, int cancelled)
    {
        var fixture = yearLayout
            ? ArrangeYear(yearLayout: true, PeriodState.Open, PeriodState.Open, PeriodState.Open)
            : Arrange(submittedSheet: null, hiddenSheet: null);

        await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId, CancellationToken.None);

        var calls = fixture.Jobs.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.CancelQueuedAsync))
            .Select(c => ((string)c.GetArguments()[0]!, (string?)c.GetArguments()[1]))
            .ToList();
        Assert.Equal(cancelled, calls.Count);
        Assert.All(calls, c => Assert.Equal("job-1", c.Item2));
        if (cancelled > 0)
        {
            Assert.Contains(calls, c => c.Item1 == Ecr.Application.Calculations.CalculationTrigger.AutoTargetOf(Document, new PeriodKey(Period)));
        }
    }

    /// <summary>
    /// ✎ P-1201-LIMITS: «Перерахувати» на рік закритих місяців ПОЗА вікном проєкту не рахує, тож автоперерахунок правки
    /// адміністратора в закритому місяці, що чекає, НЕ знімається; відкриті — як доти. ✎ recalc-window (рішення людини 12.12):
    /// у вікні закритий місяць прогін року рахує — його автоперерахунок покрито й знімається (12 цілей).
    /// </summary>
    /// <remarks>Мутація (локально): прибрати пропуск <c>Closed</c> у <c>RecalculateDocumentHandler</c> — червоний (12).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task Натискання_на_рік_не_знімає_автоперерахунку_закритого_місяця()
    {
        var fixture = ArrangeYear(
            yearLayout: true, PeriodState.Open, PeriodState.Open, PeriodState.Open, closedMonth: 202608, windowEnded: true);

        await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);

        var targets = Cancelled(fixture);
        Assert.Equal(11, targets.Count);
        Assert.DoesNotContain(
            Ecr.Application.Calculations.CalculationTrigger.AutoTargetOf(Document, new PeriodKey(202608)), targets);

        var inWindow = ArrangeYear(yearLayout: true, PeriodState.Open, PeriodState.Open, PeriodState.Open, closedMonth: 202608);
        await inWindow.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);
        targets = Cancelled(inWindow);
        Assert.Equal(12, targets.Count);
        Assert.Contains(
            Ecr.Application.Calculations.CalculationTrigger.AutoTargetOf(Document, new PeriodKey(202608)), targets);

        static List<string> Cancelled(Fixture f)
            => [.. f.Jobs.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.CancelQueuedAsync))
                .Select(c => (string)c.GetArguments()[0]!)];
    }

    /// <summary>
    /// A person with one role without limits (for another project) and one limited to October starts the recalculation of the whole year:
    /// the summary of that job is theirs to read (<c>JobMessageMonthsByRightTests</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-hidden-months")]
    public async Task A_reader_limited_to_months_can_start_the_recalculation_of_the_year()
    {
        var fixture = ArrangeYear(
            yearLayout: true, PeriodState.Open, PeriodState.Closed, PeriodState.Open, reader: NarrowedReader.Of(Period, Period));

        var jobId = await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);

        Assert.Equal("job-1", jobId);
        var asked = fixture.Jobs.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync)).GetArguments();
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(asked[1]);
        Assert.Equal(2026, payload.GetProperty("Year").GetInt32());
        Assert.Equal(9, payload.GetProperty("TriggeredByUserId").GetInt32());
        Assert.Equal(9, asked[3]);
    }

    /// <summary>
    /// A project of quarters keeps a copy of the document for each of them, whatever the layout: the button on a quarter calculates that quarter, as the
    /// card and the state of the calculation speak of it alone.
    /// </summary>
    /// <param name="kind">Periods of the project.</param>
    /// <param name="ofYear">Whether the whole year is calculated.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "C06")]
    [InlineData(PeriodKind.Monthly, true)]
    [InlineData(PeriodKind.Quarterly, false)]
    public async Task Only_a_project_of_months_is_calculated_by_the_year(PeriodKind kind, bool ofYear)
    {
        var fixture = ArrangeYear(yearLayout: true, PeriodState.Open, PeriodState.Open, PeriodState.Open, kind: kind);

        await fixture.Handler.HandleAsync(Document, new PeriodKey(Period), sheetDefId: null, CancellationToken.None);

        var asked = fixture.Jobs.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name.StartsWith("Enqueue", StringComparison.Ordinal)).GetArguments();
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(asked[1]);
        Assert.Equal(ofYear ? (int?)null : Period, payload.GetProperty("PeriodKey").Deserialize<int?>());
        Assert.Equal(ofYear, payload.TryGetProperty("Year", out _));
    }

    /// <summary>
    /// Календар року проєкту: <see cref="Period"/> (202610) і два наступні місяці зі станами; <paramref name="earlier"/> —
    /// ще й відкритий 202609 (тоді якір — він).
    /// </summary>
    private static Fixture ArrangeYear(
        bool yearLayout, PeriodState anchor, PeriodState november, PeriodState december, bool earlier = false,
        bool mayRecalculate = false, int? closedMonth = null, bool windowEnded = false, AccessProfile? reader = null, PeriodKind? kind = null)
    {
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true);
        layouts.IsYearVersion(7).Returns(yearLayout);

        var timeline = Substitute.For<IProjectVersionTimeline>();
        timeline.VersionOfAsync(AccessBuilder.ProjectId, null, Period, Arg.Any<CancellationToken>()).Returns(7);

        return Arrange(
            submittedSheet: null, hiddenSheet: null, periodState: anchor, layouts: layouts, timeline: timeline,
            mayRecalculate: mayRecalculate, windowEnded: windowEnded, reader: reader,
            configurePeriods: periods =>
            {
                periods.FindPeriodKindAsync(Document, Arg.Any<CancellationToken>()).Returns(kind);
                var calendar = new List<PeriodStateRef>();
                if (earlier)
                {
                    calendar.Add(new PeriodStateRef(202609, PeriodState.Open));
                }

                calendar.Add(new PeriodStateRef(Period, anchor));
                calendar.Add(new PeriodStateRef(202611, november));
                calendar.Add(new PeriodStateRef(202612, december));
                periods.GetPeriodStatesAsync(AccessBuilder.ProjectId, null, Arg.Any<CancellationToken>())
                       .Returns((IReadOnlyList<PeriodStateRef>)calendar);
                if (closedMonth is { } closed)
                {
                    periods.FindPeriodStatesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                        .Returns(new Dictionary<int, PeriodState?> { [closed] = PeriodState.Closed, [Period] = anchor });
                }
            });
    }

    private static TemplateVersionSnapshot SnapshotOfTwoSheets()
    {
        var template = new TemplateBuilder();
        var s1 = template.Sheet("S1");
        template.Table(s1, "T1");
        var s2 = template.Sheet("S2");
        template.Table(s2, "T2");
        return template.Build();
    }

    private sealed record Fixture(RecalculateDocumentHandler Handler, IBackgroundJobScheduler Jobs, IWorkflowStore Workflow);
}
