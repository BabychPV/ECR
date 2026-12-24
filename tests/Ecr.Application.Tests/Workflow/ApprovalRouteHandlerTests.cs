using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// Налаштування маршруту погодження проєкту (ФВ-5.17).
/// </summary>
/// <remarks>
/// ⛔ Головне тут — що маршрут узагалі МОЖНА завести. Сутність і таблиці
/// існували від Етапу 3, а способу наповнення не було: список кроків
/// приватний, ендпоінта немає, seed нічого не створює.
/// </remarks>
// ⛔ Трейт `ФВ-6.12` знятий (директива №09 §8.2). Вимога каже, що
// НЕБЕЗПЕЧНІ права (`Calculation.Publish`, `Integration.Manage`,
// `Period.Reopen`) видаються поіменно і не входять до складених ролей, а
// seed створює ролі порожніми за ними. Жодна перевірка тут цього не
// торкається: вона питає заглушку про профіль, який сама ж і задала, і
// дивиться, чи відмовив обробник. Це про гатування входу в обробник,
// а не про склад ролей.
//
// ⚠ Самі перевірки ЛИШАЮТЬСЯ — «без права обробник відмовляє і нічого
// не зберігає» варте перевірки саме по собі (`A7-53`). Змінилася НЕ
// поведінка, а ЗАЯВКА про те, що вони покривають. Саму `ФВ-6.12` доводить
// `Ecr.Infrastructure.Tests/Persistence/SeedTests` на живій базі: ролі seed справді
// порожні за небезпечними правами.
public sealed class ApprovalRouteHandlerTests
{
    private const int ProjectId = 10;

    private readonly IWorkflowStore _workflow = Substitute.For<IWorkflowStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();

    public ApprovalRouteHandlerTests()
    {
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Project.Manage")
                .Grant(Ecr.Domain.Enums.ResourceKind.Project, ProjectId, Ecr.Domain.Enums.GrantLevel.Manage)
                .Build());

        _workflow.FirstMissingRoleAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns((int?)null);

        // ✎ BL-2: заміна йде шляхом області (проєкт, –) — транзакція з реальним виконанням замикання, чинні маршрути й
        // подані аркуші (за замовчуванням — жодного).
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _workflow.ListActiveRoutesAsync(Arg.Any<CancellationToken>()).Returns([]);
        _workflow.ListInFlightSheetsAsync(Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns([]);
        _workflow.GetStatesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns([]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.17")]
    public async Task Маршрут_створюється_з_переліку_ролей()
    {
        var steps = await Replace([11, 22, 33]);

        Assert.Equal(3, steps);

        var route = Added();
        Assert.Equal(ProjectId, route.ProjectId);
        Assert.Equal([11, 22, 33], route.Steps.OrderBy(s => s.Ordinal).Select(s => s.RoleId));
        Assert.Equal([1, 2, 3], route.Steps.OrderBy(s => s.Ordinal).Select(s => s.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.17")]
    public async Task Порожній_перелік_прибирає_маршрут()
    {
        // ⛔ Без цього маршрут, заведений помилково, лишався б назавжди, і
        // повернути одноетапне затвердження було б нічим.
        var existing = Route();
        // ✎ BL-2: маршрут із кроком — порожній маршрут і порожній набір шлях області вважає «без змін» (IsNoOp).
        existing.AddStep(11);
        _workflow.FindScopedRouteAsync(ProjectId, null, Arg.Any<CancellationToken>()).Returns(existing);

        var steps = await Replace([]);

        Assert.Equal(0, steps);

        // ⚠ Порівняння за ПОСИЛАННЯМ, а не через `Received(...)` з аргументом:
        // `Entity<TId>.Equals` навмисно повертає `false` для нового запису
        // (`Id = 0`) — навіть для нього самого. Це правильна семантика
        // тотожності, але зіставлення аргументів NSubstitute спирається саме
        // на `Equals`, і перевірка мовчки не спрацювала б.
        var removed = _workflow.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IWorkflowStore.RemoveRouteAsync))
            .Select(c => c.GetArguments()[0])
            .ToList();

        Assert.Same(existing, Assert.Single(removed));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.17")]
    public async Task Неіснуюча_роль_відхиляє_весь_набір()
    {
        // ⛔ Крок на неіснуючу роль дав би маршрут, який неможливо пройти:
        // документ подали б і не затвердили ніколи, а причина була б видима
        // лише в базі.
        _workflow.FirstMissingRoleAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(22);

        var error = await Assert.ThrowsAsync<NotFoundException>(() => Replace([11, 22]));

        Assert.Equal("ECR-SEC-0404", error.ErrorCode);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.17")]
    public async Task Дві_однакові_ролі_поспіль_відхиляються()
    {
        // ⚠ Та сама роль на двох різних кроках законна — наприклад, до і
        // після розрахунку. А поспіль другий крок пройде той самий
        // користувач одразу за першим, тобто погодження не додасться.
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Replace([11, 11]));

        Assert.Equal("ECR-DOC-0422", error.ErrorCode);

        // Та сама роль через крок — проходить.
        Assert.Equal(3, await Replace([11, 22, 11]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.17")]
    public async Task Проєкт_без_маршруту_повертає_порожній_опис_а_не_помилку()
    {
        // ⚠ «Маршруту немає» — стан налаштування, а не помилка. `404` змусив
        // би клієнт розрізняти його від «проєкту немає» за тим самим кодом.
        _workflow.FindScopedRouteAsync(ProjectId, null, Arg.Any<CancellationToken>())
            .Returns((ApprovalRoute?)null);

        var dto = await new GetApprovalRouteHandler(_workflow, _access, _user)
            .HandleAsync(ProjectId, CancellationToken.None);

        Assert.False(dto.HasRoute);
        Assert.Empty(dto.Steps);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.17")]
    public async Task Проміжний_крок_лишає_слід_в_аудиті()
    {
        // ⛔ На рядку стану є лише ОДИН `ApprovedByUserId`. Після маршруту з
        // трьох кроків там лишиться останній, а перших двох не буде ніде —
        // тобто багатоетапність, яку заводять заради відповідальності,
        // відповідальність би й губила.
        var audit = Substitute.For<IAuditWriter>();
        var workflow = Substitute.For<IWorkflowStore>();
        var access = Substitute.For<IAccessDecisionService>();
        var uow = Substitute.For<IUnitOfWork>();
        var clock = Substitute.For<Ecr.Domain.Abstractions.IClock>();

        // ⛔ Той самий клас дефекту в ТЕСТІ, що вже описаний у конструкторі
        // `SubmitApproveTests`. `ApproveSheetHandler` тепер виконує зміну
        // стану, аудит і статус зрізу одним замиканням через
        // `IUnitOfWork.ExecuteInTransactionAsync` (`DAT-06`). Без цього
        // налаштування NSubstitute повертає typed-default
        // (`Task.CompletedTask`) і НІКОЛИ не викликає передане замикання —
        // тест мовчки перестав би щось доводити (виміряно: падав на
        // `Assert.Single(events)` з порожньою колекцією). Тут — виклик
        // замикання НАПРАВДУ, тим самим `ct`, що йому передали.
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
           .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        var now = new DateTime(2026, 3, 10, 9, 0, 0, DateTimeKind.Utc);
        clock.UtcNow.Returns(now);

        var state = new ApprovalState(documentId: 1, sheetDefId: 2, periodKey: 202603);
        state.Submit(userId: 5, now, firstStepId: 100);

        workflow.GetOrCreateAsync(1, 2, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(state);

        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Build());

        // S2 / B-08: `ApproveSheetHandler` першою питає видимість документа.
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), 1, Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        access.CanApproveAsync(
                Arg.Any<AccessProfile>(), 1, 2, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());

        // Крок 1 із двох: попереду ще один.
        access.CurrentApprovalStepAsync(1, 2, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new ApprovalStepView(StepId: 100, Ordinal: 1, RoleId: 42, NextStepId: 200, TotalSteps: 2));

        var waiting = Substitute.For<IWaitingValueStore>();
        await new ApproveSheetHandler(workflow, access, uow, _user, clock, audit, Substitute.For<IDocumentStore>(), waitingValues: waiting)
            .HandleAsync(1, 2, 202603, approved: true, reason: null, CancellationToken.None);

        // Not approved yet: a decision to leave an approved value stays.
        await waiting.DidNotReceive().EndDecisionsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());

        // Аркуш НЕ затверджений…
        Assert.Equal(Ecr.Domain.Enums.DocumentStatus.Submitted, state.Status);

        // …а слід про пройдений крок є.
        var events = audit.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteSecurityEventAsync))
            .Select(c => (SecurityEventRecord)c.GetArguments()[0]!)
            .ToList();

        var passed = Assert.Single(events);
        Assert.Equal("ApprovalStepPassed", passed.EventType);
        Assert.Equal(42, passed.TargetRoleId);
        Assert.Equal(9, passed.ChangedByUserId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Без_права_Project_Manage_маршрут_не_змінюється()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Build());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => Replace([11]));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Без_гранта_на_проєкт_маршрут_не_змінюється()
    {
        // ⛔ Q-179 (аудит фази 2, авторизація). Глобальне `Project.Manage`
        // саме по собі не давало права міняти маршрут БУДЬ-ЯКОГО проєкту —
        // потрібен грант на КОНКРЕТНИЙ.
        // ⚠ S17: грант Read — проєкт видимий, бракує рівня Manage (без гранта — 404).
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(ReaderProfile());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => Replace([11]));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Без_гранта_на_проєкт_читання_маршруту_відхиляється()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(ReaderProfile());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => new GetApprovalRouteHandler(_workflow, _access, _user)
                .HandleAsync(ProjectId, CancellationToken.None));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
    }

    /// <summary>Право є, проєкт видимий (грант Read), рівня Manage немає.</summary>
    private static AccessProfile ReaderProfile()
        => new AccessBuilder { UserId = 9 }
            .Permission("Project.Manage")
            .Grant(Ecr.Domain.Enums.ResourceKind.Project, ProjectId, Ecr.Domain.Enums.GrantLevel.Read)
            .Build();

    /// <summary>
    /// A1-06: довжина маршруту обмежена ДО будь-якого запиту до бази; на межі — проходить.
    /// </summary>
    /// <remarks>Мутація: прибрати перевірку <c>MaxSteps</c> — перше твердження червоне (маршрут з 21 кроку приймається).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "A1-06")]
    public async Task A1_06_маршрут_довший_за_межу_відхиляється_422_до_запитів_до_бази()
    {
        var tooLong = Enumerable.Range(0, ReplaceApprovalRouteHandler.MaxSteps + 1).Select(i => 100 + (i % 2)).ToArray();

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Replace(tooLong));

        Assert.Equal("ECR-DOC-0422", error.ErrorCode);
        Assert.Equal("err.ECR-DOC-0422.approvalRouteTooLong", error.Details!["messageKey"]);
        await _workflow.DidNotReceive().FirstMissingRoleAsync(
            Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());

        var atLimit = tooLong.Take(ReplaceApprovalRouteHandler.MaxSteps).ToArray();
        Assert.Equal(ReplaceApprovalRouteHandler.MaxSteps, await Replace(atLimit));
    }

    /// <summary>A1-06: існування ролей перевіряється ОДНИМ запитом на весь набір, а не по запиту на крок.</summary>
    /// <remarks>Мутація: повернути перевірку по одній ролі в циклі — викликів стане стільки, скільки кроків.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "A1-06")]
    public async Task A1_06_ролі_маршруту_перевіряються_одним_запитом()
    {
        await Replace([11, 22, 11, 33, 44]);

        await _workflow.Received(1).FirstMissingRoleAsync(
            Arg.Is<IReadOnlyCollection<int>>(ids => ids.Count == 5), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ аудит BL-2: маршрут ПРОЄКТУ в режимі власника — той самий fail-closed, що й маршрут області (b25a M2): менеджер
    /// без <c>Document.ViewAll</c> не змінює маршрут, який повернув би на перший крок чужі подані аркуші.
    /// </summary>
    /// <remarks>
    /// Доти <c>PUT /projects/{id}/approval-route</c> ішов окремим обробником без цієї перевірки (і без аудиту, транзакції
    /// й перезапуску поданих): менеджер звужував маршрут до кроку, який тримає сам, затверджував і відновлював маршрут.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Finding", "BL-2")]
    public async Task BL_2_режим_власника_без_ViewAll_маршрут_проєкту_з_чужими_поданими_не_змінюється()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9, OwnerScopedProjects = new HashSet<int> { ProjectId } }
                .Permission("Project.Manage")
                .Grant(Ecr.Domain.Enums.ResourceKind.Project, ProjectId, Ecr.Domain.Enums.GrantLevel.Manage)
                .Build());
        _workflow.ListInFlightSheetsAsync(ProjectId, null, Arg.Any<CancellationToken>())
            .Returns([new InFlightSheet(1, 100, 5, 202601, null, ProjectId, 3, 7, 11)]);

        await Assert.ThrowsAsync<AccessDeniedException>(() => Replace([11]));

        await _workflow.DidNotReceive().AddRouteAsync(Arg.Any<ApprovalRoute>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private Task<int> Replace(int[] roleIds)
        => new ReplaceApprovalRouteHandler(new ReplaceScopedApprovalRouteHandler(
                _workflow, _access, _uow, Substitute.For<IAuditWriter>(), Substitute.For<Ecr.Domain.Abstractions.IClock>(), _user))
            .HandleAsync(ProjectId, roleIds, CancellationToken.None);

    /// <summary>Маршрут, який обробник передав сховищу.</summary>
    private ApprovalRoute Added()
    {
        var call = _workflow.ReceivedCalls()
            .Last(c => c.GetMethodInfo().Name == nameof(IWorkflowStore.AddRouteAsync));

        return (ApprovalRoute)call.GetArguments()[0]!;
    }

    private static ApprovalRoute Route()
        => new(
            EcrCode.Create($"PRJ_{ProjectId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Route" }),
            ProjectId);
}
