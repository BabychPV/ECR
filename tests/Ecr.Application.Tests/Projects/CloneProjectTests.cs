using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// Прив'язка проєкту до версії шаблону (<c>ФВ-1.2</c>) і клонування на
/// наступний рік (<c>ФВ-1.3</c>).
/// </summary>
/// <remarks>
/// ⚠ Обидві вимоги лишалися непокритими: обробник існував від Етапу 3 і не мав
/// жодного тесту. Ціна помилки тут висока й тиха — клон, який приніс би із
/// собою числа минулого року, виявився б уже у відправленому звіті.
/// </remarks>
public sealed class CloneProjectTests
{
    private static readonly DateTime Now = new(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IUserStore _users = Substitute.For<IUserStore>();

    private const int ManagerRoleId = 1;

    private readonly Project _source = new(
        EcrCode.Create("NORD_2026"),
        new LocalizedText(new Dictionary<string, string> { ["en"] = "Nordfield" }),
        new DateOnly(2026, 1, 1),
        new DateOnly(2026, 12, 31),
        templateVersionId: 42,
        PeriodKind.Monthly,
        periodPolicyId: 7,
        timeZoneId: "Asia/Atyrau");

    public CloneProjectTests()
    {
        // ⛔ Q-244: CloneProjectHandler тепер виконує весь блок через
        // IUnitOfWork.ExecuteInTransactionAsync(Func<CancellationToken, Task>, ...).
        // Без цього налаштування NSubstitute ніколи не викликає передане
        // замикання — жодна перевірка нижче не виконалась би насправді.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _periods.FindProjectAsync(1, Arg.Any<CancellationToken>()).Returns(_source);

        // Право й грант видані: предмет цих тестів — правила клонування, а
        // не доступ. Саме право/грант стереже `EndpointCoverageTests`/`Q-179`.
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Project.Manage")
                .Grant(ResourceKind.Project, 1, GrantLevel.Manage)
                .Role(ManagerRoleId)
                .Build());

        // ⛔ Аудит-пас 5: CloneProjectHandler тепер видає творцю грант Manage
        // на щойно СТВОРЕНИЙ КЛОН — той самий механізм, що CreateProjectHandler
        // (Q-179), через ProjectOwnershipGrant. Фікстура задає рівно одну
        // роль творця, що несе Project.Manage.
        _users.FindRoleAsync(ManagerRoleId, Arg.Any<CancellationToken>()).Returns(
            new RoleView(ManagerRoleId, "Manager", IsBuiltIn: false, IsActive: true,
                Permissions: ["Project.Manage"], DangerousPermissions: []));
        _users.ListGrantsAsync(ManagerRoleId, Arg.Any<CancellationToken>())
            .Returns(new List<ResourceGrantDto>());

        // Грант власності — під UPDLOCK на рядку ролі.
        _users.LockRoleForUpdateAsync(ManagerRoleId, Arg.Any<CancellationToken>()).Returns(true);
    }

    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();

    private CloneProjectHandler Handler() => new(_periods, _uow, _audit, _user, _clock, _access, _users);

    /// <summary>Проєкт, який обробник передав сховищу.</summary>
    private Project Cloned()
    {
        var call = _periods.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IPeriodStore.AddProjectAsync));

        return (Project)call.GetArguments()[0]!;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.2")]
    public async Task Клон_успадковує_версію_шаблону_а_не_шаблон()
    {
        await Handler().HandleAsync(1, "NORD_2027", CancellationToken.None);

        // ⛔ Проєкт прив'язаний до ВЕРСІЇ, а не до шаблону: публікація нової
        // версії не змінює вже прив'язані проєкти автоматично. Інакше форма,
        // яку заповнюють у грудні, змінила б структуру посеред періоду.
        Assert.Equal(42, Cloned().TemplateVersionId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.3")]
    public async Task Клон_копіює_налаштування()
    {
        await Handler().HandleAsync(1, "NORD_2027", CancellationToken.None);

        var clone = Cloned();

        Assert.Equal("NORD_2027", clone.Code);

        // ✎ project-window (етап 2, рішення 24-A): власник клону — той, хто клонує.
        Assert.Equal(9, clone.OwnerUserId);
        Assert.Equal(PeriodKind.Monthly, clone.PeriodKind);
        Assert.Equal(7, clone.PeriodPolicyId);

        // ⚠ Пояс — майданчика, а не сервера: межі періоду рахуються в ньому
        // (`D-6`), і клон, який втратив би пояс, зсунув би кінець місяця.
        Assert.Equal("Asia/Atyrau", clone.TimeZoneId);

        // ✎ AC-35: джерело — Legacy, клон — у режимі власника.
        Assert.Equal(DocumentAccessMode.Legacy, _source.DocumentAccessMode);
        Assert.Equal(DocumentAccessMode.OwnerScoped, clone.DocumentAccessMode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.3")]
    public async Task Клон_зсуває_рік_і_не_несе_ані_періодів_ані_даних()
    {
        await Handler().HandleAsync(1, "NORD_2027", CancellationToken.None);

        var clone = Cloned();

        // ⛔ Рік зсунуто: два проєкти з однаковими датами дали б однакові
        // `PeriodKey` — конфлікт у партиційному ключі (R-A6).
        Assert.Equal(new DateOnly(2027, 1, 1), clone.PeriodStart);
        Assert.Equal(new DateOnly(2027, 12, 31), clone.PeriodEnd);

        // ⛔ Періоди НЕ копіюються: їх будує календар за датами нового
        // проєкту. Скопійовані, вони принесли б стани старого року — включно
        // з `Closed`, який зробив би новий проєкт мертвим від народження.
        Assert.Empty(clone.Periods);

        // ⛔ І головне: клон — це ЧЕРНЕТКА без жодного документа. Дані
        // документів не клонуються ніколи; перенесені числа перетворилися б
        // на «минулорічні, які всі забули оновити».
        Assert.Equal(ProjectStatus.Draft, clone.Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-1.3")]
    public async Task Клонування_потрапляє_в_аудит()
    {
        await Handler().HandleAsync(1, "NORD_2027", CancellationToken.None);

        // ⚠ Клон проєкту — структурна зміна конфігурації, і через рік питання
        // «звідки взявся цей проєкт» має мати відповідь.
        await _audit.Received(1).WriteStructureChangeAsync(
            Arg.Is<StructureChangeRecord>(r => r.Operation == "Clone" && r.ChangedByUserId == 9),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Анонімний_запит_клонувати_не_може()
    {
        _user.UserId.Returns((int?)null);

        await Assert.ThrowsAsync<Application.Errors.AccessDeniedException>(
            () => Handler().HandleAsync(1, "NORD_2027", CancellationToken.None));

        await _periods.DidNotReceive().AddProjectAsync(Arg.Any<Project>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Клонування_видає_творцю_грант_Manage_на_клон()
    {
        // ⛔ Аудит-пас 5: до фіксу творець клону не отримував ЖОДНОГО гранта
        // на щойно клонований проєкт — не міг сам активувати/архівувати чи
        // погодити власний клон, доки хтось не видасть грант окремим кроком
        // (той самий клас дефекту, що Q-179 уже виправив для СТВОРЕННЯ).
        await Handler().HandleAsync(1, "NORD_2027", CancellationToken.None);

        var clone = Cloned();

        await _users.Received(1).ReplaceGrantsAsync(
            ManagerRoleId,
            Arg.Is<IReadOnlyList<ResourceGrantDto>>(grants =>
                grants.Any(g => g.ResourceKind == ResourceKind.Project
                                 && g.ResourceId == clone.Id
                                 && g.Level == GrantLevel.Manage
                                 && !g.IsDeny)),
            Arg.Any<CancellationToken>());

        await _access.Received(1).InvalidateProfileAsync(9, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.14")]
    [Trait("Finding", "S1-02")]
    public async Task Роль_яку_творець_має_лише_в_області_гранта_власності_на_клон_не_отримує()
    {
        // Творець: Manager — без області (саме вона дала право створювати),
        // PlantManager — лише в області «проєкт 1», теж із Project.Manage.
        const int scopedRoleId = 2;
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Project.Manage")
                .Grant(ResourceKind.Project, 1, GrantLevel.Manage)
                .Role(ManagerRoleId)
                .ScopedRole(scopedRoleId)
                .Build());
        _users.FindRoleAsync(scopedRoleId, Arg.Any<CancellationToken>()).Returns(
            new RoleView(scopedRoleId, "PlantManager", IsBuiltIn: false, IsActive: true,
                Permissions: ["Project.Manage"], DangerousPermissions: []));
        _users.ListGrantsAsync(scopedRoleId, Arg.Any<CancellationToken>())
            .Returns(new List<ResourceGrantDto>());
        _users.LockRoleForUpdateAsync(scopedRoleId, Arg.Any<CancellationToken>()).Returns(true);

        await Handler().HandleAsync(1, "NORD_2027", CancellationToken.None);

        // ⛔ S1-02: грант `Project:клон` на PlantManager творцеві не діє (клон поза
        // його областю), зате дістався б УСІМ безобласним носіям PlantManager.
        await _users.DidNotReceive().ReplaceGrantsAsync(
            scopedRoleId, Arg.Any<IReadOnlyList<ResourceGrantDto>>(), Arg.Any<CancellationToken>());
        await _users.Received(1).ReplaceGrantsAsync(
            ManagerRoleId, Arg.Any<IReadOnlyList<ResourceGrantDto>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Без_гранта_на_проєкт_джерело_клонування_відхиляється()
    {
        // ⛔ Q-179 (аудит фази 2, авторизація). Глобальне `Project.Manage`
        // саме по собі не давало права клонувати БУДЬ-ЯКИЙ проєкт — потрібен
        // грант на КОНКРЕТНЕ джерело.
        // ⚠ S17: грант Read — джерело видиме, бракує рівня Manage (без гранта — 404).
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Project.Manage")
                .Grant(ResourceKind.Project, 1, GrantLevel.Read)
                .Build());

        var denied = await Assert.ThrowsAsync<Application.Errors.AccessDeniedException>(
            () => Handler().HandleAsync(1, "NORD_2027", CancellationToken.None));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        await _periods.DidNotReceive().AddProjectAsync(Arg.Any<Project>(), Arg.Any<CancellationToken>());
    }
}
