using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// Створення проєкту: часовий пояс задається явно (<c>D-5</c>).
/// </summary>
/// <remarks>
/// ⛔ Пояс — вічна властивість проєкту: після відкриття першого періоду його
/// вже не змінити (<c>ФВ-1.1a</c>, <c>D-110</c>). Мовчазна підстановка
/// зробила б цю вічну властивість наслідком того, де стоїть сервер, — і
/// помітили б це лише тоді, коли хтось не встиг подати форму «вчасно», бо
/// період закрився на кілька годин раніше.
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
public sealed class CreateProjectTests
{
    private static readonly DateTime Now = new(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly IProjectStore _projects = Substitute.For<IProjectStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IUserStore _users = Substitute.For<IUserStore>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();

    private const int ManagerRoleId = 1;
    private const int PolicyId = 7;

    public CreateProjectTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Project.Manage").Role(ManagerRoleId).Build());

        // ⛔ Q-179 (побічна знахідка): CreateProjectHandler тепер видає
        // творцю грант Manage на щойно створений проєкт — через КОЖНУ роль
        // творця, яка сама несе Project.Manage. Фікстура задає рівно одну
        // таку роль.
        _users.FindRoleAsync(ManagerRoleId, Arg.Any<CancellationToken>()).Returns(
            new RoleView(ManagerRoleId, "Manager", IsBuiltIn: false, IsActive: true,
                Permissions: ["Project.Manage"], DangerousPermissions: []));
        _users.ListGrantsAsync(ManagerRoleId, Arg.Any<CancellationToken>())
            .Returns(new List<ResourceGrantDto>());

        // Грант власності йде транзакцією під UPDLOCK на рядку ролі: без цих
        // двох налаштувань NSubstitute не виконав би замикання й «не знайшов»
        // би роль.
        _users.LockRoleForUpdateAsync(ManagerRoleId, Arg.Any<CancellationToken>()).Returns(true);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        // ⛔ T6/#37: обробник ЗАВАНТАЖУЄ політику, а не лише перевіряє, що
        // ідентифікатор додатний. Без цього стаба кожен тест, що доходить до
        // `new Project(...)`, падав би `NullReferenceException`.
        _periods.GetPolicyAsync(PolicyId, Arg.Any<CancellationToken>())
            .Returns(new PeriodPolicy(EcrCode.Create("STD"), 0, 15, 45, yearGraceOffsetDays: 45));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-1.1a")]
    public async Task Без_поясу_проєкт_не_створюється_ECR_CFG_4221(string? timeZoneId)
    {
        // ⛔ Не мовчазний `UTC`. Сервер стоїть де завгодно, а межі періодів
        // рахуються в поясі МАЙДАНЧИКА (`D-68`).
        var error = await Assert.ThrowsAsync<DomainException>(
            () => Create(timeZoneId!));

        Assert.Equal("ECR-CFG-4221", error.ErrorCode);
        await _periods.DidNotReceiveWithAnyArgs().AddProjectAsync(null!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-1.1a")]
    public async Task Невідомий_пояс_це_422_а_не_збій_сервера()
    {
        // ⚠ `TimeZoneNotFoundException` пройшов би нагору як 500, і той, хто
        // надіслав опечатку, побачив би «внутрішня помилка сервера» замість
        // назви поля, у якому помилився. `DomainException` конвеєр мапить у
        // 422 з кодом і текстом (`ExceptionHandlingMiddleware`).
        var error = await Assert.ThrowsAsync<DomainException>(
            () => Create("Asia/Atlantis"));

        Assert.Equal("ECR-CFG-4221", error.ErrorCode);
        Assert.Contains("Asia/Atlantis", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Central Asia Standard Time")]
    [InlineData("West Asia Standard Time")]
    [InlineData("UTC+13")]
    [InlineData("+05:00")]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-1.1b")]
    public async Task Windows_ідентифікатор_і_зсув_не_приймаються(string timeZoneId)
    {
        // ⛔ Саме тут була дірка. Обробник перевіряв пояс
        // `TimeZoneInfo.FindSystemTimeZoneById`, а той на Windows приймає і
        // Windows-ідентифікатори, і `UTC+13` (виміряно). Тобто вимогу «IANA»
        // (директива ПК-1 №06 §3) код проходив лише на вигляд: у базу лягало
        // `Central Asia Standard Time` — рівно те, що стояло в DEFAULT
        // колонки з першої міграції.
        var error = await Assert.ThrowsAsync<DomainException>(() => Create(timeZoneId));

        Assert.Equal("ECR-CFG-4221", error.ErrorCode);
        await _periods.DidNotReceiveWithAnyArgs().AddProjectAsync(null!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-1.1")]
    public async Task Звітний_рік_береться_в_поясі_майданчика_а_не_сервера()
    {
        // ⛔ 31 грудня 21:00 UTC — це вже 1 січня 02:00 на `Asia/Atyrau`
        // (UTC+5). Тут стояло `clock.UtcNow.Year`, тобто проєкт, створений
        // на майданчику вночі проти Нового року, отримував МИНУЛИЙ рік:
        // дванадцять періодів із ключами `202512xx` замість `202601xx`.
        // `PeriodKey` — ключ партиціонування (R-A6), тож дані поїхали б у
        // чужі партиції й у чужий архів.
        _clock.UtcNow.Returns(new DateTime(2025, 12, 31, 21, 0, 0, DateTimeKind.Utc));

        await new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
            .HandleAsync(
                "NORD_2026",
                new Dictionary<string, string> { ["en"] = "Nordfield" },
                "Asia/Atyrau",
                PeriodKind.Monthly,
                year: null,
                templateVersionId: 42,
                periodPolicyId: 7,
                CancellationToken.None);

        var call = _periods.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IPeriodStore.AddProjectAsync));

        var project = (Project)call.GetArguments()[0]!;

        Assert.Equal(2026, project.PeriodStart.Year);
        Assert.Equal(2026, project.PeriodEnd.Year);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-1.1a")]
    public async Task Заданий_пояс_зберігається_на_проєкті()
    {
        await Create("Asia/Atyrau");

        var call = _periods.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IPeriodStore.AddProjectAsync));

        var project = (Project)call.GetArguments()[0]!;

        Assert.Equal("Asia/Atyrau", project.TimeZoneId);

        // ✎ project-window (етап 2, рішення 24-A): власник — творець.
        Assert.Equal(9, project.OwnerUserId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-1.8")]
    public async Task Новий_проєкт_успадковує_системне_вікно_хоч_яке_число_в_політиці()
    {
        // ✎ project-window (рішення 13.12): «Year grace» політики на вікно нового проєкту не впливає — власне число
        // лишається NULL, чинне — системне типове, джерело «система». Мутація: брати число політики — червоне (90).
        _periods.GetPolicyAsync(PolicyId, Arg.Any<CancellationToken>())
            .Returns(new PeriodPolicy(EcrCode.Create("LONG"), 0, 15, 60, yearGraceOffsetDays: 90));

        var project = await CreatedProjectAsync();

        Assert.Null(project.WindowOffsetDays);
        var window = ProjectWindowResolver.Instance.Resolve(ProjectWindowFacts.Of(project), 45);
        Assert.Equal(45, window.OffsetDays);
        Assert.Equal(ProjectWindowSource.System, window.Source);
    }

    private async Task<Project> CreatedProjectAsync()
    {
        await Create("Asia/Atyrau");

        var call = _periods.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IPeriodStore.AddProjectAsync));
        return (Project)call.GetArguments()[0]!;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "ФВ-1.8")]
    public async Task Явне_зміщення_вікна_стає_власним_значенням_проєкту()
    {
        _periods.GetPolicyAsync(PolicyId, Arg.Any<CancellationToken>())
            .Returns(new PeriodPolicy(EcrCode.Create("LONG"), 0, 15, 60, yearGraceOffsetDays: 90));

        await new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
            .HandleAsync(
                "NORD_2026",
                new Dictionary<string, string> { ["en"] = "Nordfield" },
                "Asia/Atyrau",
                PeriodKind.Monthly,
                year: 2026,
                templateVersionId: 42,
                periodPolicyId: 7,
                CancellationToken.None,
                windowOffsetDays: 180);

        var call = _periods.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IPeriodStore.AddProjectAsync));
        var project = (Project)call.GetArguments()[0]!;

        Assert.Equal(180, project.WindowOffsetDays);
    }

    /// <summary>✎ no-hardcode-templates PR6: «не є джерелом даних» — прапор проєкту при створенні (за замовчуванням — ні).</summary>
    /// <remarks>Мутація: обробник не ставить прапор — червоне.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "no-hardcode-templates")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Прапор_не_є_джерелом_даних_ставиться_при_створенні(bool exclude)
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = 9 }.Permission("Project.Manage").Permission("Project.DeleteWithData").Role(ManagerRoleId).Build());
        await new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
            .HandleAsync(
                "GOLD_2026",
                new Dictionary<string, string> { ["en"] = "Gold" },
                "Asia/Atyrau",
                PeriodKind.Yearly,
                year: 2026,
                templateVersionId: 42,
                periodPolicyId: 7,
                CancellationToken.None,
                excludeFromSources: exclude);

        var call = _periods.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IPeriodStore.AddProjectAsync));
        Assert.Equal(exclude, ((Project)call.GetArguments()[0]!).ExcludeFromSources);
    }

    /// <summary>✎ L-огляд #1216: «не джерело даних» лише з Project.DeleteWithData — інакше 403 і нічого не створено.</summary>
    /// <remarks>Мутація: прибрати перевірку права в обробнику — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Прапор_не_є_джерелом_даних_без_права_видалення_з_даними_403()
    {
        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
                .HandleAsync(
                    "GOLD_2026",
                    new Dictionary<string, string> { ["en"] = "Gold" },
                    "Asia/Atyrau",
                    PeriodKind.Yearly,
                    year: 2026,
                    templateVersionId: 42,
                    periodPolicyId: 7,
                    CancellationToken.None,
                    excludeFromSources: true));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        Assert.Equal("Project.DeleteWithData", denied.Details!["permission"]);
        await _periods.DidNotReceiveWithAnyArgs().AddProjectAsync(null!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Неіснуюча_політика_дає_ECR_PRD_0422_замість_падіння_на_SaveChanges_T6_37()
    {
        _periods.GetPolicyAsync(999, Arg.Any<CancellationToken>())
            .Returns<PeriodPolicy>(_ => throw new NotFoundException(
                "ECR-PRD-0422", "Політику періодів 999 не знайдено."));

        var error = await Assert.ThrowsAsync<NotFoundException>(
            () => new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
                .HandleAsync(
                    "NORD_2026", new Dictionary<string, string> { ["en"] = "Nordfield" }, "Asia/Atyrau",
                    PeriodKind.Monthly, year: 2026, templateVersionId: 42, periodPolicyId: 999,
                    CancellationToken.None));

        Assert.Equal("ECR-PRD-0422", error.ErrorCode);
        await _periods.DidNotReceiveWithAnyArgs().AddProjectAsync(null!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Без_версії_шаблону_проєкт_не_створюється()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
                .HandleAsync(
                    "NORD_2026", new Dictionary<string, string> { ["en"] = "Nordfield" }, "Asia/Atyrau",
                    PeriodKind.Monthly, year: 2026, templateVersionId: 0, periodPolicyId: PolicyId,
                    CancellationToken.None));

        // B-19: був "ECR-TMPL-0404" (404 за §7), хоча кидається
        // BusinessRuleException, що без власного арма в Map доїжджає як 422 —
        // код обіцяв 404, відповідь несла 422. TemplateInvalid (0422) прибирає
        // розбіжність: причина — не "не знайдено", а незаповнене поле форми.
        Assert.Equal(ErrorCodes.TemplateInvalid, error.ErrorCode);
        Assert.Equal("err.ECR-TMPL-0422.versionRequired", error.Details!["messageKey"]);
        await _periods.DidNotReceiveWithAnyArgs().AddProjectAsync(null!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Без_політики_періодів_проєкт_не_створюється()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
                .HandleAsync(
                    "NORD_2026", new Dictionary<string, string> { ["en"] = "Nordfield" }, "Asia/Atyrau",
                    PeriodKind.Monthly, year: 2026, templateVersionId: 42, periodPolicyId: 0,
                    CancellationToken.None));

        Assert.Equal("ECR-PRD-0422", error.ErrorCode);
        Assert.Equal("err.ECR-PRD-0422.periodPolicyRequired", error.Details!["messageKey"]);
        await _periods.DidNotReceiveWithAnyArgs().AddProjectAsync(null!, default);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData(5)]
    [InlineData(0)]
    [InlineData(13)]
    public async Task Custom_кількість_яка_не_ділить_рік_нарівно_відхиляється_ECR_PRD_4224(int customCount)
    {
        // ⛔ T6/#36. `5` — приклад «неможливого значення» з D-134: 12/5
        // округлюється цілочисельно, і листопад та грудень лишилися б БЕЗ
        // жодного періоду — календар виглядав би зібраним, а частина року не
        // мала б куди прийняти дані.
        var error = await Assert.ThrowsAsync<DomainException>(
            () => new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
                .HandleAsync(
                    "NORD_2026", new Dictionary<string, string> { ["en"] = "Nordfield" }, "Asia/Atyrau",
                    PeriodKind.Custom, year: 2026, templateVersionId: 42, periodPolicyId: PolicyId,
                    CancellationToken.None, customPeriodCount: customCount));

        Assert.Equal("ECR-PRD-4224", error.ErrorCode);
        await _periods.DidNotReceiveWithAnyArgs().AddProjectAsync(null!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Custom_кількість_яка_ділить_рік_нарівно_зберігається_на_проєкті_T6_36()
    {
        await new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
            .HandleAsync(
                "NORD_2026", new Dictionary<string, string> { ["en"] = "Nordfield" }, "Asia/Atyrau",
                PeriodKind.Custom, year: 2026, templateVersionId: 42, periodPolicyId: PolicyId,
                CancellationToken.None, customPeriodCount: 6);

        var call = _periods.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IPeriodStore.AddProjectAsync));
        var project = (Project)call.GetArguments()[0]!;

        Assert.Equal(6, project.CustomPeriodCount);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Custom_кількість_ігнорується_для_решти_періодичностей_T6_36()
    {
        // Monthly сам визначає 12 — довільний `customPeriodCount` тут не
        // означає нічого і не має зберігатися як властивість проєкту.
        await new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
            .HandleAsync(
                "NORD_2026", new Dictionary<string, string> { ["en"] = "Nordfield" }, "Asia/Atyrau",
                PeriodKind.Monthly, year: 2026, templateVersionId: 42, periodPolicyId: PolicyId,
                CancellationToken.None, customPeriodCount: 5);

        var call = _periods.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IPeriodStore.AddProjectAsync));
        var project = (Project)call.GetArguments()[0]!;

        Assert.Null(project.CustomPeriodCount);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-1.1")]
    public async Task Політики_періодів_доступні_для_вибору()
    {
        // ⛔ `A7-56`. Обробник відхиляє створення без політики
        // (`ECR-PRD-0422`), а перелічити політики не було чим — форма
        // надсилала запит без неї, і створення проєкту з інтерфейсу не
        // працювало ЖОДНОГО разу.
        _periods.ListPoliciesAsync(Arg.Any<CancellationToken>()).Returns(
            [new PeriodPolicy(EcrCode.Create("ECR_Standard"), 0, 15, 45, 45)]);

        var policies = await new ListPeriodPoliciesHandler(_periods, _access, _user)
            .HandleAsync(CancellationToken.None);

        var policy = Assert.Single(policies);
        Assert.Equal("ECR_Standard", policy.Code);
        Assert.Equal(15, policy.GraceOffsetDays);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Створення_видає_творцю_грант_Manage_на_новий_проєкт()
    {
        // ⛔ Побічна знахідка при Q-179: Activate/Archive/Clone/маршрут
        // погодження вимагають GrantLevel.Manage на КОНКРЕТНИЙ projectId
        // після Q-179 — а створення проєкту не видавало жодного гранта
        // нікому. Творець власного щойно створеного проєкту не міг би
        // активувати ЙОГО Ж, доки хтось не видасть грант окремим кроком.
        var projectId = await Create("Asia/Atyrau");

        await _users.Received(1).ReplaceGrantsAsync(
            ManagerRoleId,
            Arg.Is<IReadOnlyList<ResourceGrantDto>>(grants =>
                grants.Any(g => g.ResourceKind == ResourceKind.Project
                                 && g.ResourceId == projectId
                                 && g.Level == GrantLevel.Manage
                                 && !g.IsDeny)),
            Arg.Any<CancellationToken>());

        // ⚠ НЕ RotateStampsForRoleAsync: перша версія фікса його викликала й
        // розлоговувала творця його ж власною дією (Unauthorized на
        // наступному запиті тією самою сесією — підтверджено сценарієм
        // Творець_одразу_активує_власний_проєкт_без_стороннього_гранта).
        // Замість цього — точкове скидання кешованого профілю ЛИШЕ творця,
        // без зміни штампа: сесія лишається дійсною, а профіль перебудується
        // на наступному запиті.
        await _users.DidNotReceive().RotateStampsForRoleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _access.Received(1).InvalidateProfileAsync(9, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Наявні_гранти_ролі_на_інші_проєкти_не_губляться()
    {
        // ⛔ ReplaceGrantsAsync ЗАМІНЮЄ набір цілком (не додає по одному) —
        // тому обробник мусить прочитати наявні гранти ролі ПЕРЕД заміною,
        // а не просто написати список з одного нового елемента.
        _users.ListGrantsAsync(ManagerRoleId, Arg.Any<CancellationToken>())
            .Returns(new List<ResourceGrantDto>
            {
                new(ResourceKind.Project, 999, GrantLevel.Write, IsDeny: false),
            });

        var projectId = await Create("Asia/Atyrau");

        await _users.Received(1).ReplaceGrantsAsync(
            ManagerRoleId,
            Arg.Is<IReadOnlyList<ResourceGrantDto>>(grants =>
                grants.Count == 2
                && grants.Any(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == 999)
                && grants.Any(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == projectId)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Без_права_Project_Manage_перелік_політик_недоступний()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Build());

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => new ListPeriodPoliciesHandler(_periods, _access, _user)
                .HandleAsync(CancellationToken.None));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
    }

    // ── D-474 (4): річний проєкт і розкладка версії ─────────────────────

    [Fact]
    [Trait("Requirement", "D-474")]
    public async Task Річний_проєкт_на_версії_з_місячними_копіями_відхиляється_422()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => CreateOn(PeriodKind.Yearly, TemplateLayout.PerMonthCopies));

        Assert.Equal(ErrorCodes.TemplateInvalid, error.ErrorCode);
        Assert.Equal("err.ECR-TMPL-0422.yearlyProjectNeedsYearLayout", error.Details!["messageKey"]);
        await _periods.DidNotReceiveWithAnyArgs().AddProjectAsync(null!, default);
    }

    [Theory]
    [InlineData(PeriodKind.Yearly, TemplateLayout.YearWithMonthColumns)]
    [InlineData(PeriodKind.Monthly, TemplateLayout.PerMonthCopies)]
    [InlineData(PeriodKind.Monthly, TemplateLayout.YearWithMonthColumns)]
    [Trait("Requirement", "D-474")]
    public async Task Решта_поєднань_періодичності_й_розкладки_дозволені(PeriodKind kind, TemplateLayout layout)
    {
        await CreateOn(kind, layout);

        await _periods.Received(1).AddProjectAsync(Arg.Any<Project>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "P-1130-ACCESS-ON")]
    public async Task Новий_проєкт_типово_в_режимі_власника_явний_Legacy_лише_з_правом_керувати_ролями()
    {
        Task<int> With(DocumentAccessMode? mode) => new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
            .HandleAsync(
                "NORD_2026", new Dictionary<string, string> { ["en"] = "Nordfield" }, "Asia/Atyrau", PeriodKind.Monthly,
                year: 2026, templateVersionId: 42, periodPolicyId: PolicyId, CancellationToken.None, documentAccessMode: mode);
        Project Last() => (Project)_periods.ReceivedCalls()
            .Last(c => c.GetMethodInfo().Name == nameof(IPeriodStore.AddProjectAsync)).GetArguments()[0]!;

        await With(null);
        Assert.Equal(DocumentAccessMode.OwnerScoped, Last().DocumentAccessMode);

        _periods.ClearReceivedCalls();
        await Assert.ThrowsAsync<Ecr.Application.Errors.AccessDeniedException>(() => With(DocumentAccessMode.Legacy));
        await _periods.DidNotReceiveWithAnyArgs().AddProjectAsync(null!, default);

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = 9 }.Permission("Project.Manage").Permission("Security.ManageRoles").Role(ManagerRoleId).Build());
        await With(DocumentAccessMode.Legacy);
        Assert.Equal(DocumentAccessMode.Legacy, Last().DocumentAccessMode);
    }

    private Task<int> CreateOn(PeriodKind kind, TemplateLayout layout)
    {
        var version = new Domain.Entities.Configuration.TemplateVersion(
            templateId: 1, version: "1.0.0.0", createdByUserId: 9, utcNow: Now);
        version.SetLayout(layout);
        var versions = Substitute.For<IRepository<Domain.Entities.Configuration.TemplateVersion, int>>();
        versions.FindAsync(42, Arg.Any<CancellationToken>()).Returns(version);

        return new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock, versions)
            .HandleAsync(
                "NORD_2026",
                new Dictionary<string, string> { ["en"] = "Nordfield" },
                "Asia/Atyrau",
                kind,
                year: 2026,
                templateVersionId: 42,
                periodPolicyId: PolicyId,
                CancellationToken.None);
    }

    private Task<int> Create(string timeZoneId)
        => new CreateProjectHandler(_periods, _access, _users, _audit, _uow, _user, _clock)
            .HandleAsync(
                "NORD_2026",
                new Dictionary<string, string> { ["en"] = "Nordfield" },
                timeZoneId,
                PeriodKind.Monthly,
                year: 2026,
                templateVersionId: 42,
                periodPolicyId: 7,
                CancellationToken.None);
}
