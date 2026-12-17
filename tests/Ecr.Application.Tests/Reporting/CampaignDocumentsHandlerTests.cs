using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Reporting;
using Ecr.Application.Reporting.Dto;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Reporting;

/// <summary>
/// ✎ campaign-attention (B1/B2/B4): кампанія по документах — право, класи й кошики, порядок «спершу найгірші», фільтри,
/// курсор, R-1, імена без гранту (B2), «можна відкрити» (B4), строк за правилом шаблону (рішення власника 16.12, п. 2–3).
/// </summary>
/// <remarks>
/// Сьогодні — 20.01.2026, 14:00 у поясі Asia/Atyrau (+5). Проєкти: <c>Mine</c> — строк минув (останній день 15.01),
/// <c>Foreign</c> — останній день 22.01 (2 доби, під ризиком), <c>Later</c> — 10.02 (у строку).
/// </remarks>
public sealed class CampaignDocumentsHandlerTests
{
    private const int Mine = 10;
    private const int Foreign = 11;
    private const int Later = 12;
    private const int RuledTemplate = 50;
    private const string Zone = "Asia/Atyrau";

    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly ICampaignDocumentStore _store = Substitute.For<ICampaignDocumentStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();

    private List<CampaignTemplateRuleFact> _rules = [];

    public CampaignDocumentsHandlerTests()
    {
        _user.UserId.Returns(7);
        _store.LoadAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => new CampaignPeriodFacts(
                [
                    Project(Mine, new DateTime(2026, 1, 15, 19, 0, 0, DateTimeKind.Utc)),
                    Project(Foreign, new DateTime(2026, 1, 22, 19, 0, 0, DateTimeKind.Utc)),
                    Project(Later, new DateTime(2026, 2, 10, 19, 0, 0, DateTimeKind.Utc)),
                ],
                _rules,
                [
                    Doc(1, Mine, sheets: 2, draft: 2),
                    Doc(2, Foreign, sheets: 1, submitted: 1, oldestSubmitted: new DateTime(2026, 1, 10, 6, 0, 0, DateTimeKind.Utc)),
                    Doc(3, Later, sheets: 2, approved: 1, rejected: 1),
                    Doc(4, Later, sheets: 1, draft: 1, template: RuledTemplate),
                    Doc(5, Later, sheets: 2, approved: 1, waived: 1),
                ]));
        _store.ResponsibleAsync(Arg.Any<int>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<long>>().ToDictionary(
                id => id,
                id => new CampaignResponsible([$"Entry {id}"], [$"Approver {id}"], Truncated: false)));
        _access.DocumentsWithinRoleScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<long>());
        _access.ParticipatedDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<long>());
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Без_права_кампанії_відмова_і_сховище_не_читається()
    {
        Profile(new AccessBuilder { UserId = 7 }
            .Permission(ListDocumentsHandler.Permission)
            .Grant(ResourceKind.Project, Mine, GrantLevel.Read));

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(Query(), default));

        Assert.Equal(GetCampaignDocumentsHandler.Permission, denied.Details?["permission"]);
        await _store.DidNotReceiveWithAnyArgs().LoadAsync(default, default);
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Типово_лише_ті_що_потребують_уваги_спершу_найгірші()
    {
        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: поміняти місцями Overdue і AtRisk у CampaignAttention (ранг) — червоний порядок.
        CampaignReader();

        var page = await Handler().HandleAsync(Query(), default);

        // Під ризиком: документ 4 (сьогодні) раніше за 2 (2 доби) — менше діб вище.
        Assert.Equal([1L, 4L, 2L, 3L], page.Items.Select(i => i.DocumentId));
        Assert.Equal(
            [CampaignAttention.Overdue, CampaignAttention.AtRisk, CampaignAttention.AtRisk, CampaignAttention.Rework],
            page.Items.Select(i => i.Attention!.Value));
        Assert.Equal(4, page.Matching);
        Assert.Null(page.NextCursor);
        Assert.True(page.FilterApplied);
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Без_проєкту_й_пошуку_підсумки_по_всіх_документах_періоду_і_рівні_чипам()
    {
        CampaignReader();

        var t = (await Handler().HandleAsync(Query(CampaignDocumentFilter.Done), default)).Totals;

        // Behind = Overdue + AtRisk; Attention = Behind + Rework у строку.
        Assert.Equal((3, 5), (t.Projects, t.Documents));
        Assert.Equal((1, 2, 1, 1), (t.Overdue, t.AtRisk, t.InProgress, t.Done));
        Assert.Equal((4, 1, 0), (t.Attention, t.Rework, t.OnTrack));
        Assert.Equal((2, 1, 1, 1), (t.Draft, t.Submitted, t.Rejected, t.Approved));
        Assert.Equal((8, 3, 1, 1, 2, 1), (t.SheetsTotal, t.SheetsDraft, t.SheetsSubmitted, t.SheetsRejected, t.SheetsApproved, t.SheetsWaived));
    }

    [Theory]
    [Trait("Finding", "campaign-attention")]
    [InlineData(CampaignDocumentFilter.Overdue, new long[] { 1 })]
    [InlineData(CampaignDocumentFilter.AtRisk, new long[] { 4, 2 })]
    [InlineData(CampaignDocumentFilter.Rework, new long[] { 3 })]
    [InlineData(CampaignDocumentFilter.Done, new long[] { 5 })]
    [InlineData(CampaignDocumentFilter.All, new long[] { 1, 4, 2, 3, 5 })]
    [InlineData(CampaignDocumentFilter.HasDraft, new long[] { 1, 4 })]
    [InlineData(CampaignDocumentFilter.HasSubmitted, new long[] { 2 })]
    [InlineData(CampaignDocumentFilter.HasRejected, new long[] { 3 })]
    public async Task Чипи_фільтрують_на_сервері(CampaignDocumentFilter filter, long[] expected)
    {
        CampaignReader();

        var page = await Handler().HandleAsync(Query(filter), default);

        Assert.Equal(expected, page.Items.Select(i => i.DocumentId));
    }

    /// <summary>
    /// ✎ F-6 (нічний прогін L9, 16.12): вибраний проєкт звужує ПІДСУМКИ (вердикт, чипи, смуга) і найближчий день, а не лише
    /// перелік; перелік проєктів лишається повним (вибір у шапці).
    /// </summary>
    /// <remarks>Мутація: рахувати <c>Totals</c>/<c>NextDeadline</c> по <c>documents</c>, а не по обсягу, — червоний.</remarks>
    [Fact]
    [Trait("Finding", "F-6")]
    public async Task Вибраний_проєкт_звужує_підсумки_чипи_смугу_і_найближчий_день()
    {
        CampaignReader();

        var page = await Handler().HandleAsync(Query(CampaignDocumentFilter.All) with { ProjectId = Later }, default);
        var t = page.Totals;

        Assert.Equal([4L, 3L, 5L], page.Items.Select(i => i.DocumentId));
        Assert.Equal((1, 3), (t.Projects, t.Documents));
        Assert.Equal((0, 1, 1, 1), (t.Overdue, t.AtRisk, t.InProgress, t.Done));
        Assert.Equal((2, 1, 0), (t.Attention, t.Rework, t.OnTrack));
        Assert.Equal((1, 0, 1, 1), (t.Draft, t.Submitted, t.Rejected, t.Approved));
        Assert.Equal((5, 1, 0, 1, 2, 1), (t.SheetsTotal, t.SheetsDraft, t.SheetsSubmitted, t.SheetsRejected, t.SheetsApproved, t.SheetsWaived));
        Assert.Equal((new DateOnly(2026, 1, 20), 1), (page.NextDeadline!.LastDay, page.NextDeadline.Documents));
        Assert.Equal([$"P{Later}"], page.NextDeadline.ProjectCodes);

        // Перелік проєктів — повний: вибір у шапці й «у періоді взагалі немає документів» (сума по проєктах).
        Assert.Equal([Mine, Foreign, Later], page.Projects.Select(p => p.ProjectId));
        Assert.Equal(5, page.Projects.Sum(p => p.Documents));
    }

    /// <summary>F-6: лічильник чипа — це те, що покаже клік по ньому в тому самому обсязі (фільтр класу обсяг не звужує).</summary>
    [Theory]
    [Trait("Finding", "F-6")]
    [InlineData(CampaignDocumentFilter.Attention)]
    [InlineData(CampaignDocumentFilter.AtRisk)]
    [InlineData(CampaignDocumentFilter.Rework)]
    [InlineData(CampaignDocumentFilter.Done)]
    [InlineData(CampaignDocumentFilter.All)]
    public async Task Лічильник_чипа_в_обсязі_проєкту_дорівнює_переліку_за_чипом(CampaignDocumentFilter filter)
    {
        CampaignReader();

        var page = await Handler().HandleAsync(Query(filter) with { ProjectId = Later }, default);
        var t = page.Totals;
        var chip = filter switch
        {
            CampaignDocumentFilter.Attention => t.Attention,
            CampaignDocumentFilter.AtRisk => t.AtRisk,
            CampaignDocumentFilter.Rework => t.Rework,
            CampaignDocumentFilter.Done => t.Done,
            _ => t.Documents,
        };

        Assert.Equal(chip, page.Matching);
    }

    /// <summary>
    /// F-6: пошук теж звужує підсумки й найближчий день; <c>totals.projects</c> — проєкти зі знайденими документами.
    /// Нічого не знайдено — нулі й без найближчого дня, а перелік проєктів лишається.
    /// </summary>
    [Fact]
    [Trait("Finding", "F-6")]
    public async Task Пошук_звужує_підсумки_і_найближчий_день()
    {
        CampaignReader();

        var one = await Handler().HandleAsync(Query(CampaignDocumentFilter.All) with { Search = "doc-2" }, default);
        var codes = await Handler().HandleAsync(Query(CampaignDocumentFilter.All) with { Search = "p1" }, default);
        var none = await Handler().HandleAsync(Query(CampaignDocumentFilter.All) with { Search = "zzz" }, default);
        var mine = await Handler().HandleAsync(Query(CampaignDocumentFilter.All) with { ProjectId = Mine }, default);

        Assert.Equal([2L], one.Items.Select(i => i.DocumentId));
        Assert.Equal((1, 1, 1, 1), (one.Totals.Projects, one.Totals.Documents, one.Totals.AtRisk, one.Totals.Submitted));
        Assert.Equal((new DateOnly(2026, 1, 22), 2), (one.NextDeadline!.LastDay, one.NextDeadline.DaysLeft));
        Assert.Equal([$"P{Foreign}"], one.NextDeadline.ProjectCodes);

        // Код проєкту — теж пошук: усі три проєкти, усі документи.
        Assert.Equal((3, 5), (codes.Totals.Projects, codes.Totals.Documents));

        Assert.Equal((0, 0, 0), (none.Totals.Projects, none.Totals.Documents, none.Totals.Attention));
        Assert.Null(none.NextDeadline);
        Assert.Equal(3, none.Projects.Count);

        // Проєкт, строк якого минув: найближчого ще не минулого дня в обсязі немає, хоч у періоді він є.
        Assert.Equal((1, 1, 1), (mine.Totals.Projects, mine.Totals.Documents, mine.Totals.Overdue));
        Assert.Null(mine.NextDeadline);
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Курсор_віддає_наступні_рядки_без_пропусків_і_повторів()
    {
        CampaignReader();
        var handler = Handler();

        var seen = new List<long>();
        string? cursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var page = await handler.HandleAsync(Query(CampaignDocumentFilter.All) with { Limit = 2, Cursor = cursor }, default);
            Assert.Equal(5, page.Matching);
            seen.AddRange(page.Items.Select(i => i.DocumentId));
            cursor = page.NextCursor;
            if (cursor is null)
            {
                break;
            }
        }

        Assert.Equal([1L, 4L, 2L, 3L, 5L], seen);
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Зіпсований_курсор_починає_з_першої_сторінки()
    {
        CampaignReader();

        var page = await Handler().HandleAsync(Query() with { Cursor = "not-a-cursor!" }, default);

        Assert.Equal(1L, page.Items[0].DocumentId);
    }

    [Theory]
    [Trait("Finding", "campaign-attention")]
    [InlineData(0)]
    [InlineData(101)]
    public async Task Розмір_сторінки_поза_межами_відхиляється(int limit)
    {
        CampaignReader();

        await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(Query() with { Limit = limit }, default));
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Строк_документа_за_правилом_шаблону_а_не_проєкту()
    {
        // ⛔ Рішення власника 16.12, п. 3: строк документа — за правилом ЙОГО шаблону. Помісячне правило шаблону 50 у
        // Later: «пізні правки» з PeriodEnd − 10 = 21.01 → останній день 20.01 (сьогодні) — під ризиком, хоча проєктний
        // строк 10.02. МУТАЦІЙНИЙ ДОКАЗ: прибрати TemplateDeadline в обробнику — документ 4 стає OnTrack.
        CampaignReader();

        var page = await Handler().HandleAsync(Query(CampaignDocumentFilter.All), default);
        var ruled = page.Items.Single(i => i.DocumentId == 4);
        var plain = page.Items.Single(i => i.DocumentId == 3);

        Assert.Equal((new DateOnly(2026, 1, 20), 0, true, CampaignProgress.AtRisk), (ruled.LastDay, ruled.DaysLeft, ruled.OwnLastDay, ruled.Progress));
        Assert.Equal((new DateOnly(2026, 2, 10), 21, false), (plain.LastDay, plain.DaysLeft, plain.OwnLastDay));
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Правило_шаблону_не_діє_в_неактивному_проєкті()
    {
        // Як стан даних (TemplateRuleFacts): чернетка проєкту — на проєктному строку.
        CampaignReader();
        _store.LoadAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => new CampaignPeriodFacts(
                [Project(Later, new DateTime(2026, 2, 10, 19, 0, 0, DateTimeKind.Utc), ProjectStatus.Draft)],
                _rules,
                [Doc(4, Later, sheets: 1, draft: 1, template: RuledTemplate)]));

        var row = Assert.Single((await Handler().HandleAsync(Query(CampaignDocumentFilter.All), default)).Items);

        Assert.Equal((new DateOnly(2026, 2, 10), false), (row.LastDay, row.OwnLastDay));
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Імена_тих_хто_діє_видно_без_гранту_на_проєкт_B2()
    {
        // ⛔ B2 — розширення Q15-07 (рішення власника 16.12): ім'я погоджувача документа ЧУЖОГО проєкту видно читачу
        // кампанії. Роль — зі станів: чернетки → введення, усе подано → погоджувач.
        CampaignReader();

        var page = await Handler().HandleAsync(Query(CampaignDocumentFilter.All), default);

        var foreign = page.Items.Single(i => i.DocumentId == 2);
        Assert.Equal(CampaignActor.Approver, foreign.NextStep!.Actor);
        Assert.Equal(["Approver 2"], foreign.NextStep.Names);
        Assert.Equal((CampaignActor.DataEntry, "Entry 1"), (page.Items.Single(i => i.DocumentId == 1).NextStep!.Actor,
            page.Items.Single(i => i.DocumentId == 1).NextStep!.Names.Single()));

        var done = page.Items.Single(i => i.DocumentId == 5);
        Assert.Equal(CampaignActor.None, done.NextStep!.Actor);
        Assert.Empty(done.NextStep.Names);

        // Імена — лише для документів, де хтось має діяти, і одним викликом на сторінку.
        await _store.Received(1).ResponsibleAsync(
            Arg.Any<int>(), Arg.Is<IReadOnlyCollection<long>>(ids => !ids.Contains(5) && ids.Count == 4), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Відкрити_можна_лише_документ_проєкту_з_грантом_B4()
    {
        CampaignReader();

        var page = await Handler().HandleAsync(Query(CampaignDocumentFilter.All), default);

        Assert.True(page.Items.Single(i => i.DocumentId == 1).CanOpen);
        Assert.False(page.Items.Single(i => i.DocumentId == 2).CanOpen);
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Учасник_документа_може_його_відкрити_і_без_гранту_B4()
    {
        Profile(new AccessBuilder { UserId = 7, Participant = true }.Permission(GetCampaignDocumentsHandler.Permission));
        _access.ParticipatedDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<long> { 2 });

        var page = await Handler().HandleAsync(Query(CampaignDocumentFilter.All), default);

        Assert.True(page.Items.Single(i => i.DocumentId == 2).CanOpen);
        Assert.False(page.Items.Single(i => i.DocumentId == 3).CanOpen);
    }

    [Fact]
    [Trait("Requirement", "R-1")]
    public async Task Читач_з_прихованими_аркушами_бачить_тире_а_не_нулі_і_без_класового_фільтра()
    {
        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: `allSheets = true` в обробнику — червоніють null-твердження.
        Profile(new AccessBuilder { UserId = 7 }
            .Permission(GetCampaignDocumentsHandler.Permission)
            .Deny(ResourceKind.Sheet, 123));

        var page = await Handler().HandleAsync(Query(CampaignDocumentFilter.Overdue), default);

        // Фільтр класу проігноровано (відбір розкрив би клас), порядок — за кодами, а не «спершу найгірші».
        Assert.False(page.FilterApplied);
        Assert.Equal([1L, 2L, 3L, 4L, 5L], page.Items.Select(i => i.DocumentId));
        Assert.All(page.Items, i =>
        {
            Assert.Null(i.State);
            Assert.Null(i.Draft);
            Assert.Null(i.Rejected);
            Assert.Null(i.Progress);
            Assert.Null(i.Attention);
            Assert.Null(i.WaitingDays);
            Assert.Null(i.NextStep);
        });
        Assert.Null(page.Totals.Overdue);
        Assert.Null(page.Totals.SheetsTotal);
        Assert.Null(page.Totals.Attention);
        Assert.All(page.Projects, p => Assert.Null(p.Approved));
        Assert.Equal(5, page.Totals.Documents);

        // F-6: обсяг (проєкт) діє і для R-1 — кількість документів, без станів.
        var scoped = await Handler().HandleAsync(Query(CampaignDocumentFilter.Overdue) with { ProjectId = Later }, default);
        Assert.Equal((1, 3), (scoped.Totals.Projects, scoped.Totals.Documents));
        Assert.Null(scoped.Totals.Overdue);

        // Строк — з правил, а не зі станів: лишається.
        Assert.NotNull(page.Items[0].LastDay);
        await _store.DidNotReceiveWithAnyArgs().ResponsibleAsync(default, default!, default);
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Очікування_погодження_факт_у_днях_поясу_проєкту()
    {
        CampaignReader();

        var row = (await Handler().HandleAsync(Query(CampaignDocumentFilter.All), default)).Items.Single(i => i.DocumentId == 2);

        Assert.Equal((new DateOnly(2026, 1, 10), 10), (row.WaitingSince, row.WaitingDays));
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Найближчий_останній_день_серед_незатверджених()
    {
        CampaignReader();

        var next = (await Handler().HandleAsync(Query(), default)).NextDeadline!;

        // Документ 4 (правило шаблону) — сьогодні, 20.01; прострочений 15.01 не рахується.
        Assert.Equal((new DateOnly(2026, 1, 20), 0, 1), (next.LastDay, next.DaysLeft, next.Documents));
        Assert.Equal([$"P{Later}"], next.ProjectCodes);
    }

    [Fact]
    [Trait("Finding", "campaign-attention")]
    public async Task Проєкт_секції_має_останній_день_і_кінець_вікна()
    {
        CampaignReader();

        var project = (await Handler().HandleAsync(Query(), default)).Projects.Single(p => p.ProjectId == Mine);

        Assert.Equal((new DateOnly(2026, 1, 15), -5), (project.LastDay, project.DaysLeft));
        Assert.Equal(new DateOnly(2027, 2, 14), project.WindowLastDay);
        Assert.Equal((1, 1, 0), (project.Documents, project.Overdue, project.Approved));
    }

    private void CampaignReader()
    {
        // Помісячне правило шаблону 50 у Later: «пізні правки» з PeriodEnd − 10.
        _rules = [new CampaignTemplateRuleFact(Later, RuledTemplate, ProjectTemplateRuleKind.Monthly, null, 0, -10, 5)];
        Profile(new AccessBuilder { UserId = 7 }
            .Permission(GetCampaignDocumentsHandler.Permission)
            .Permission(ListDocumentsHandler.Permission)
            .Grant(ResourceKind.Project, Mine, GrantLevel.Read));
    }

    private static CampaignDocumentsQuery Query(CampaignDocumentFilter filter = CampaignDocumentFilter.Attention)
        => new(202601, filter);

    private static CampaignProjectFact Project(int id, DateTime deadline, ProjectStatus status = ProjectStatus.Active)
        => new(
            id, $"P{id}", new LocalizedText(new Dictionary<string, string> { ["en"] = $"Project {id}" }), Zone, status,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 45,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), deadline, "Owner");

    private static CampaignDocumentFact Doc(
        long id, int project, int sheets, int draft = 0, int submitted = 0, int approved = 0, int rejected = 0, int waived = 0,
        int? template = null, DateTime? oldestSubmitted = null)
        => new(
            id, project, template, null, $"DOC-{id}", null, OwnerUserId: 99,
            sheets, draft, submitted, approved, rejected, waived, Returned: 0, oldestSubmitted);

    private GetCampaignDocumentsHandler Handler()
        => new(_store, _access, _user, new TestClock(Now), new CampaignProgressPolicy(3),
            ProjectWindowResolver.Instance, FixedProjectWindowDefaults.Builtin);

    private void Profile(AccessBuilder builder)
        => _access.BuildProfileAsync(7, Arg.Any<CancellationToken>()).Returns(builder.Build());
}
