using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ 25.11: видалення НЕ-чернетки проєкту з усіма даними (людина: видалити активні HSE401_2026, TEST_COORD_2026,
/// HSE400_GOLD через інтерфейс). Право <c>Project.DeleteWithData</c>; код і причина; архів (B69) і залежні (B80) —
/// відмова; журнал безпеки з причиною.
/// </summary>
/// <remarks>
/// Мутаційні докази (вручну, RED → GREEN): (1) у <c>PurgeProjectHandler</c> право <c>Permission</c> замінити на
/// <c>Project.Manage</c> — червоніє <c>Без_права…</c>; (2) прибрати гілку архіву в <c>BlockerKey</c> — червоніють
/// <c>Архівований…</c> і <c>Період_в_архіві…</c>; (3) прибрати <c>Dependants.Count &gt; 0</c> — <c>Залежні…</c>;
/// (4) прибрати порівняння коду — <c>Код_не_збігся…</c>; (5) прибрати перевірку причини — <c>Без_причини…</c>;
/// (6) прибрати запис журналу безпеки — <c>Активний_проєкт_видаляється…</c>.
/// </remarks>
public sealed class PurgeProjectTests
{
    private const int UserId = 9;
    private const int ProjectId = 10;
    private const string Code = "HSE401_2026";
    private static readonly DateTime Now = new(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc);

    private readonly IProjectPurgeStore _purge = Substitute.For<IProjectPurgeStore>();
    private readonly ISheetEditGate _gate = Substitute.For<ISheetEditGate>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();

    public PurgeProjectTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(UserId);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        Rights(PurgeProjectHandler.Permission);
    }

    private void Rights(params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = UserId }.Grant(ResourceKind.Project, ProjectId, GrantLevel.Manage);
        foreach (var permission in permissions)
        {
            builder.Permission(permission);
        }

        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(builder.Build());
    }

    private void Facts(
        ProjectStatus status = ProjectStatus.Active,
        bool archiving = false,
        IReadOnlyList<int>? archived = null,
        IReadOnlyList<ProjectPurgeDependant>? dependants = null,
        IReadOnlyList<ProjectPurgeDependant>? eventMaps = null,
        IReadOnlyList<string>? warnings = null)
        => _purge.ReadFactsAsync(ProjectId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new ProjectPurgeFacts(
                Code, status, archiving, 2,
                [new ProjectPurgeDocument(101, "HSE401-A", "HSE400", 40), new ProjectPurgeDocument(102, "HSE401-B", "HSE400", 2)],
                new ProjectPurgeCounts(42, 7, 2, 1, 5, 4, 3, 12),
                [202601, 202602],
                archived ?? [],
                dependants ?? [],
                eventMaps ?? [],
                [202602],
                warnings ?? []));

    private readonly IProjectStore _projectStore = Substitute.For<IProjectStore>();

    private PurgeProjectHandler Handler() => new(_purge, _gate, _access, _user, _uow, _audit, _clock, _projectStore);

    private static PurgeProjectRequest Request(string? code = Code, string? reason = "тестовий проєкт, дані не потрібні")
        => new(code, reason);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Активний_проєкт_видаляється_з_даними_і_журнал_безпеки_має_причину_й_підсумок()
    {
        Facts();
        _purge.PurgeAsync(ProjectId, Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>()).Returns(new ProjectPurgeResult(42, 3));

        await Handler().HandleAsync(ProjectId, Request(), CancellationToken.None);

        await _purge.Received(1).PurgeAsync(
            ProjectId, Arg.Is<IReadOnlyList<long>>(ids => ids.SequenceEqual(new long[] { 101, 102 })), Arg.Any<CancellationToken>());
        await _gate.Received(1).EnterStructureAsync(101, true, Arg.Any<CancellationToken>());
        await _gate.Received(1).EnterStructureAsync(102, true, Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e =>
                e.EventType == PurgeProjectHandler.DeletedEventType
                && e.ChangedByUserId == UserId
                && e.DetailsJson!.Contains(Code)
                && e.DetailsJson.Contains("HSE401-A")
                && e.DetailsJson.Contains("\"cells\":42")
                && e.DetailsJson.Contains("202602")
                && e.DetailsJson.Contains("\"approvedMonthsDeletedWithoutReopen\":[202602]")
                && e.DetailsJson.Contains("\"cancelledJobs\":3")),
            Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => System.Text.Json.JsonDocument.Parse(e.DetailsJson!).RootElement
                .GetProperty("reason").GetString() == "тестовий проєкт, дані не потрібні"),
            Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.EntityId == ProjectId && r.Operation == "Delete" && r.ChangeReason != null),
            Arg.Any<CancellationToken>());
    }

    private static ProjectPurgeFacts FactsOf(params ProjectPurgeDocument[] documents)
        => FactsOf(null, documents);

    private static ProjectPurgeFacts FactsOf(ProjectPurgeProgress? incomplete, params ProjectPurgeDocument[] documents)
        => new(
            Code, ProjectStatus.Active, false, 2, documents,
            new ProjectPurgeCounts(documents.Sum(d => d.Cells), 0, 0, 0, 0, 0, 0, 1),
            [202601], [], [], [], [], [], incomplete);

    private static ProjectPurgeDocument Big(long id) => new(id, $"LAND-{id}", "LAND", PurgeProjectHandler.PortionCellBudget);

    private int Transactions => _uow.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IUnitOfWork.ExecuteInTransactionAsync));

    /// <remarks>
    /// b29 (project-delete-large, ~200 Land-документів): проєкт, що не вміщається в одну порцію, не видаляється однією
    /// транзакцією з усіма блокуваннями. Мутація: прибрати гілку <c>Portions(...).Count &gt; 1</c> — <c>PurgeAsync</c> викликається
    /// один раз, транзакцій одна: тест червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Великий_проєкт_видаляється_порціями_кожна_у_своїй_транзакції()
    {
        _purge.ReadFactsAsync(ProjectId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(FactsOf(Big(101), Big(102), Big(103)), FactsOf());
        _purge.PurgeDocumentsAsync(ProjectId, Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>())
            .Returns(new ProjectPurgeResult(PurgeProjectHandler.PortionCellBudget, 1));

        await Handler().HandleAsync(ProjectId, Request(), CancellationToken.None);

        // Перевірка + 3 порції + фінальна: п'ять транзакцій, а не одна на весь проєкт.
        Assert.Equal(5, Transactions);
        await _purge.DidNotReceive().PurgeAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
        foreach (var id in new long[] { 101, 102, 103 })
        {
            await _purge.Received(1).PurgeDocumentsAsync(
                ProjectId, Arg.Is<IReadOnlyList<long>>(ids => ids.SequenceEqual(new[] { id })), Arg.Any<CancellationToken>());
            await _gate.Received(1).EnterStructureAsync(id, true, Arg.Any<CancellationToken>());
        }

        await _purge.Received(1).PurgeProjectRowsAsync(ProjectId, Arg.Any<CancellationToken>());
        await _audit.Received(3).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == PurgeProjectHandler.PortionEventType), Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == PurgeProjectHandler.DeletedEventType
                && e.DetailsJson!.Contains("\"cells\":" + 3 * PurgeProjectHandler.PortionCellBudget)
                && e.DetailsJson.Contains("\"cancelledJobs\":3")),
            Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.EntityId == ProjectId && r.Operation == "Delete"), Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// b29: збій у другій порції — перша лишається видаленою (її транзакція зафіксована, запис журналу є), проєкт не
    /// видалено; повторний запуск читає факти заново (там лише залишок) і ПРОДОВЖУЄ: ті самі документи вдруге не чіпає.
    /// Мутація: у <c>PurgePortionedAsync</c> брати документи з першого читання фактів при повторі — перший документ видаляється двічі.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Збій_у_другій_порції_лишає_першу_видаленою_а_повторний_запуск_продовжує()
    {
        _purge.ReadFactsAsync(ProjectId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(FactsOf(Big(101), Big(102), Big(103)), FactsOf(new ProjectPurgeProgress(1, 3), Big(102), Big(103)), FactsOf());
        _purge.PurgeDocumentsAsync(ProjectId, Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => new ProjectPurgeResult(1, 0),
                _ => throw new InvalidOperationException("збій у другій порції"),
                _ => new ProjectPurgeResult(1, 0),
                _ => new ProjectPurgeResult(1, 0));

        // ✎ AC-5: збій — не загальна 500, а 409 «видалення не завершено: видалено 1 з 3» (ключ каталогу, N і M у подробицях).
        var failure = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().HandleAsync(ProjectId, Request(), CancellationToken.None));
        Assert.Equal(PurgeProjectHandler.IncompleteKey, failure.Details!["messageKey"]);
        Assert.Equal("1", failure.Details["deleted"]);
        Assert.Equal("3", failure.Details["total"]);

        // Маркер: на старті (0 з 3), після першої порції (1 з 3); лічильник другої порції не записано — її відкат.
        await _purge.Received(1).MarkPurgeIncompleteAsync(ProjectId, new ProjectPurgeProgress(0, 3), Arg.Any<CancellationToken>());
        await _purge.Received(1).MarkPurgeIncompleteAsync(ProjectId, new ProjectPurgeProgress(1, 3), Arg.Any<CancellationToken>());
        await _purge.DidNotReceive().MarkPurgeIncompleteAsync(ProjectId, new ProjectPurgeProgress(2, 3), Arg.Any<CancellationToken>());

        await _purge.DidNotReceive().PurgeProjectRowsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().WriteStructureChangeAsync(Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == PurgeProjectHandler.PortionEventType), Arg.Any<CancellationToken>());

        await Handler().HandleAsync(ProjectId, Request(), CancellationToken.None);

        // ✎ AC-5: повтор не скидає total (3, а не 2 документи, що лишились) і веде лічильник далі: 2 з 3, потім 3 з 3.
        await _purge.Received(2).MarkPurgeIncompleteAsync(ProjectId, new ProjectPurgeProgress(1, 3), Arg.Any<CancellationToken>());
        await _purge.Received(1).MarkPurgeIncompleteAsync(ProjectId, new ProjectPurgeProgress(2, 3), Arg.Any<CancellationToken>());
        await _purge.Received(1).MarkPurgeIncompleteAsync(ProjectId, new ProjectPurgeProgress(3, 3), Arg.Any<CancellationToken>());

        // Документ 101 видалено першим запуском і другим не чіпано; 102 (збій) і 103 — продовження.
        await _purge.Received(1).PurgeDocumentsAsync(
            ProjectId, Arg.Is<IReadOnlyList<long>>(ids => ids.SequenceEqual(new long[] { 101 })), Arg.Any<CancellationToken>());
        await _purge.Received(2).PurgeDocumentsAsync(
            ProjectId, Arg.Is<IReadOnlyList<long>>(ids => ids.SequenceEqual(new long[] { 102 })), Arg.Any<CancellationToken>());
        await _purge.Received(1).PurgeDocumentsAsync(
            ProjectId, Arg.Is<IReadOnlyList<long>>(ids => ids.SequenceEqual(new long[] { 103 })), Arg.Any<CancellationToken>());
        await _purge.Received(1).PurgeProjectRowsAsync(ProjectId, Arg.Any<CancellationToken>());
    }

    /// <remarks>b29: порції за бюджетом комірок; малий проєкт — одна порція (однією транзакцією, як і раніше).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Порції_за_бюджетом_комірок_а_малий_проєкт_одна_порція()
    {
        var docs = Enumerable.Range(1, 200).Select(i => new ProjectPurgeDocument(i, $"L{i}", "LAND", 1_368)).ToList();

        var portions = PurgeProjectHandler.Portions(docs);

        // 200 документів по 1 368 комірок: бюджет (100 тис.) вмістив би по 73, але порція не більша за PortionMaxDocuments (25).
        Assert.Equal(8, portions.Count);
        Assert.All(portions, p => Assert.InRange(p.Count, 1, PurgeProjectHandler.PortionMaxDocuments));
        Assert.Equal(200, portions.Sum(p => p.Count));
        Assert.All(portions, p => Assert.InRange(p.Sum(d => d.Cells), 1, PurgeProjectHandler.PortionCellBudget));
        Assert.Single(PurgeProjectHandler.Portions(
            [new ProjectPurgeDocument(1, "A", "T", 40), new ProjectPurgeDocument(2, "B", "T", 2)]));
        Assert.Empty(PurgeProjectHandler.Portions([]));
        Assert.Equal(2, PurgeProjectHandler.Portions([Big(1), Big(2)]).Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Без_права_DeleteWithData_відмова_403_навіть_з_Project_Manage_і_грантом()
    {
        Rights("Project.Manage");
        Facts();

        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(ProjectId, Request(), CancellationToken.None));
        Assert.Equal("ECR-AUTH-0403", error.ErrorCode);
        await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().PreviewAsync(ProjectId, CancellationToken.None));
        await _purge.DidNotReceive().PurgeAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData(ProjectStatus.Archived, false)]
    [InlineData(ProjectStatus.Active, true)]
    public async Task Архівований_або_той_що_архівується_проєкт_не_видаляється(ProjectStatus status, bool archiving)
    {
        Facts(status, archiving);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().HandleAsync(ProjectId, Request(), CancellationToken.None));

        Assert.Equal("ECR-PRD-0409", error.ErrorCode);
        Assert.Equal(PurgeProjectHandler.ArchivedKey, error.Details!["messageKey"]);
        await _purge.DidNotReceive().PurgeAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Період_в_архіві_B69_відмова_з_переліком_періодів()
    {
        Facts(archived: [202501, 202502]);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().HandleAsync(ProjectId, Request(), CancellationToken.None));

        Assert.Equal(PurgeProjectHandler.ArchivedKey, error.Details!["messageKey"]);
        Assert.Equal("202501, 202502", error.Details["periods"]);
        Assert.Equal(PurgeProjectHandler.ArchivedKey, (await Handler().PreviewAsync(ProjectId, CancellationToken.None)).Blocker);
        await _purge.DidNotReceive().PurgeAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Залежні_документи_інших_проєктів_B80_відмова_з_переліком()
    {
        Facts(dependants: [new ProjectPurgeDependant(501, "LAND-2026", "LANDUI2026", "SourceBinding:HSE400_COMPOSITION:2026")]);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().HandleAsync(ProjectId, Request(), CancellationToken.None));

        Assert.Equal(PurgeProjectHandler.DependantsKey, error.Details!["messageKey"]);
        Assert.Equal("LANDUI2026/LAND-2026", error.Details["dependants"]);
        var preview = await Handler().PreviewAsync(ProjectId, CancellationToken.None);
        Assert.Equal(PurgeProjectHandler.DependantsKey, preview.Blocker);
        Assert.Single(preview.Dependants);
        await _purge.DidNotReceive().PurgeAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>AC-1 (P-1201-LIMITS): залежний документ іншого проєкту, якого викликач не бачить, — без кількості й без назв чужих.</summary>
    /// <remarks>Мутація: не фільтрувати залежних за <c>CanReadDocumentAsync</c> — червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Невидимі_залежні_документи_не_названо_й_не_пораховано()
    {
        Facts(dependants:
        [
            new ProjectPurgeDependant(501, "LAND-2026", "LANDUI2026", "x"),
            new ProjectPurgeDependant(502, "SECRET-2026", "OTHER", "x"),
        ]);
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), 502, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Deny(EditDenyReason.NoGrant));

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().HandleAsync(ProjectId, Request(), CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0409.purgeHasDependantsHidden", error.Details!["messageKey"]);
        Assert.Equal("LANDUI2026/LAND-2026", error.Details["dependants"]);
        Assert.False(error.Details.ContainsKey("count"));
        Assert.DoesNotContain("2", error.Message.Replace("HSE401_2026", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    /// <remarks>
    /// ✎ R3 C2-b: мапа подій на ВЛАСНОМУ документі — своя причина («приберіть у Sources»), а не «читають інші проєкти».
    /// Мутація: прибрати гілку <c>EventMaps.Count &gt; 0</c> у <c>BlockerKey</c> — червоніє (відмови немає).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Мапа_подій_на_власному_документі_окрема_відмова_а_не_залежні_інших_проєктів()
    {
        Facts(eventMaps: [new ProjectPurgeDependant(101, "HSE401-A", Code, "SourceEventMap")]);

        var error = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().HandleAsync(ProjectId, Request(), CancellationToken.None));

        Assert.Equal(PurgeProjectHandler.EventMapKey, error.Details!["messageKey"]);
        Assert.Equal("HSE401-A", error.Details["documents"]);
        var preview = await Handler().PreviewAsync(ProjectId, CancellationToken.None);
        Assert.Equal(PurgeProjectHandler.EventMapKey, preview.Blocker);
        Assert.Empty(preview.Dependants);
        await _purge.DidNotReceive().PurgeAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// ✎ R3 C2-g: попередження — лише для проєкту золотих тестів HSE400; ✎ no-hardcode-templates PR6: ознака — прапор
    /// <c>Project.ExcludeFromSources</c>, не код. Мутація: <c>For</c> завжди порожній — червоніє.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Попередження_HSE400_GOLD_лише_для_проєкту_золотих_тестів(bool excludeFromSources, bool warned)
        => Assert.Equal(warned ? [ProjectPurgeWarnings.Hse400Tools] : [], ProjectPurgeWarnings.For(excludeFromSources));

    /// <remarks>✎ R3 C2-g: попередження (інструменти tools/hse400) показується, але видалення НЕ блокує.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Попередження_не_блокує_видалення()
    {
        Facts(warnings: [ProjectPurgeWarnings.Hse400Tools]);
        _purge.PurgeAsync(ProjectId, Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>()).Returns(new ProjectPurgeResult(1, 0));

        var preview = await Handler().PreviewAsync(ProjectId, CancellationToken.None);
        Assert.Null(preview.Blocker);
        Assert.Equal([ProjectPurgeWarnings.Hse400Tools], preview.Warnings);

        await Handler().HandleAsync(ProjectId, Request(), CancellationToken.None);
        await _purge.Received(1).PurgeAsync(ProjectId, Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData("hse401_2026")]
    [InlineData("HSE401")]
    [InlineData(null)]
    public async Task Код_не_збігся_точно_422_і_нічого_не_видалено(string? typed)
    {
        Facts();

        var error = await Assert.ThrowsAsync<DomainException>(
            () => Handler().HandleAsync(ProjectId, Request(code: typed), CancellationToken.None));

        Assert.Equal("ECR-PRD-0422", error.ErrorCode);
        Assert.Equal("err.ECR-PRD-0422.purgeCodeMismatch", error.Details!["messageKey"]);
        await _purge.DidNotReceive().PurgeAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task Без_причини_422_і_нічого_не_видалено(string? reason)
    {
        Facts();

        var error = await Assert.ThrowsAsync<DomainException>(
            () => Handler().HandleAsync(ProjectId, Request(reason: reason), CancellationToken.None));

        Assert.Equal("err.ECR-PRD-0422.purgeReasonRequired", error.Details!["messageKey"]);
        await _purge.DidNotReceive().PurgeAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Попередній_перегляд_віддає_документи_кількості_й_місяці_без_причини_відмови()
    {
        Facts();

        var preview = await Handler().PreviewAsync(ProjectId, CancellationToken.None);

        Assert.Equal(Code, preview.Code);
        Assert.Equal("Active", preview.Status);
        Assert.Equal(["HSE401-A", "HSE401-B"], preview.Documents.Select(d => d.BusinessKey));
        Assert.Equal(42, preview.Counts.Cells);
        Assert.Equal([202601, 202602], preview.DataMonths);
        Assert.Null(preview.Blocker);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Проєкту_немає_404()
    {
        _purge.ReadFactsAsync(ProjectId, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns((ProjectPurgeFacts?)null);

        await Assert.ThrowsAsync<NotFoundException>(() => Handler().PreviewAsync(ProjectId, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => Handler().HandleAsync(ProjectId, Request(), CancellationToken.None));
    }
}
