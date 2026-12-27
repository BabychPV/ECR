using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// Публікація версії методології — **найнебезпечніша операція в системі**:
/// вона тихо змінює числа у вже поданих формах (ФВ-9.6).
/// </summary>
public sealed class MethodologyPublishTests
{
    private const int Author = 7;
    private const int Reviewer = 9;
    private const int VersionId = 51;
    private const int PreviousVersionId = 50;
    private const long CodEntry = 901;

    /// <summary>Друга речовина того самого виходу.</summary>
    private const int NoxEntry = 902;

    private const int TonneUnit = 8;

    private static readonly DateTime Now = new(2026, 2, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly From = new(2026, 6, 1);

    private readonly IMethodologyStore _store = Substitute.For<IMethodologyStore>();
    private readonly ICalculationBindingStore _bindings = Substitute.For<ICalculationBindingStore>();
    private readonly IConstantStore _constants = Substitute.For<IConstantStore>();
    private readonly ICalculationModule _module = Substitute.For<ICalculationModule>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly ICalculationResultStore _results = Substitute.For<ICalculationResultStore>();
    private readonly IWorkflowStore _workflow = Substitute.For<IWorkflowStore>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();

    private readonly Methodology _methodology;
    private readonly MethodologyVersion _version;
    private bool _inTransaction;

    public MethodologyPublishTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(Reviewer);
        _user.CorrelationId.Returns("test");

        // Транзакція виконує операцію, як справжня, і позначає, що ми всередині неї.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                _inTransaction = true;
                try
                {
                    await call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None);
                }
                finally
                {
                    _inTransaction = false;
                }
            });

        // Права видані обом учасникам: предмет цих тестів — правила
        // публікації, а не доступ. Саме право перевіряє AccessDecisionTests.
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Profile());

        _methodology = new Methodology(EcrCode.Create("WATER_DISCHARGE"), Text("Water"));
        _version = AddVersion(VersionId, "1.1.0.0");

        // ⛔ `Strict`, а не типовий `Legacy`, і це не «щоб зелене». Формули
        // цього набору побудовані на `CONVERT` — нашій власній функції, якої в
        // NCalc 1.3.8 немає. Версія в `Legacy` обіцяла б відтворити числа
        // чинного рушія на виразі, якого той не рахував ніколи; саме це й
        // відхиляє `ECR-CALC-0433` (`02b` §8). `Legacy` тут стояв за
        // замовчуванням конструктора, а не за рішенням.
        _version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.ErrorsOnly);

        _store.FindByVersionAsync(VersionId, Arg.Any<CancellationToken>()).Returns(_methodology);
        _store.GetFormulasAsync(VersionId, Arg.Any<CancellationToken>()).Returns(Formulas());
        _store.GetTestCasesAsync(VersionId, Arg.Any<CancellationToken>()).Returns(TestCases());

        // ⚠ Формули вживають `CST.EF`: публікація тепер відхиляє невідому
        // константу поіменно (V-18, `CheckUnknownConstants`), тож набір мусить
        // її мати — інакше кожен тест тут падав би на чужій причині.
        _store.GetConstantsAsync(VersionId, Arg.Any<CancellationToken>())
            .Returns([new MethodologyConstant(VersionId, EcrCode.Create("EF"), 1m, 1)]);

        // ⚠ За замовчуванням — БЕЗ прив'язок: предмет більшості тестів цього
        // класу не структурна перевірка ECR-CALC-0438 (її власні тести нижче
        // налаштовують прив'язки самі), а решта правил публікації. Методологія
        // без жодної прив'язки цю перевірку пропускає (див. `CheckArgumentColumnsAsync`).
        _bindings.ListAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                 .Returns(new List<Ecr.Domain.Entities.Configuration.CalculationBinding>());

        // Модуль повертає числа, що збігаються з очікуваними: набір зелений.
        _module.ExecuteAsync(Arg.Any<CalculationInput>(), Arg.Any<CancellationToken>())
               .Returns(call => Output(call.Arg<CalculationInput>(), 0.912688m));
    }

    /// <remarks>
    /// D-440: правило чотирьох очей скасоване — автор версії публікує її сам, якщо має право
    /// <c>Calculation.Publish</c>. Мутація: повернути відмову автору в обробник або перевірку
    /// автора в <c>MethodologyVersion.Publish</c> — <c>ECR-CALC-0409</c> замість публікації, тест червоний.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)] [Trait("Decision", "D-440")]
    public async Task D440_автор_версії_публікує_її_сам()
    {
        _user.UserId.Returns(Author);
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(AuthorProfile("Calculation.Publish"));
        Assert.Equal(Author, _version.CreatedByUserId);

        await Handler().HandleAsync(VersionId, "Уточнено коефіцієнт", From, CancellationToken.None);

        Assert.True(_version.IsPublished);
        Assert.Equal(Author, _version.PublishedByUserId);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)] [Trait("Decision", "D-440")]
    public async Task D440_автор_без_права_Calculation_Publish_як_і_раніше_отримує_відмову()
    {
        _user.UserId.Returns(Author);
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
               .Returns(AuthorProfile("Calculation.Edit"));

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().HandleAsync(VersionId, "Уточнено коефіцієнт", From, CancellationToken.None));

        Assert.False(_version.IsPublished);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// B-13 (четвертий раунд UX): тест із <c>periodKey: 0</c> давав 422 з кодом
    /// <c>ECR-PRD-0404</c> і текстом «Періоду 0 для документа 0 не існує…».
    /// Мутація: прибрати <c>RequireTestPeriods</c> — модуль отримує нуль-період.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Тест_без_періоду_відхиляється_з_назвою_тесту_до_прогону()
    {
        var broken = TestCases()[0] with
        {
            Code = "NO_PERIOD",
            Input = TestCases()[0].Input with { PeriodKey = new PeriodKey(0), DocumentId = 0 },
        };
        _store.GetTestCasesAsync(VersionId, Arg.Any<CancellationToken>()).Returns([broken]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None));

        Assert.Equal("ECR-CALC-0422", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-0422.goldenTestNoPeriod", error.Details!["messageKey"]);
        Assert.Equal("NO_PERIOD", error.Details!["test"]);
        await _module.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    /// <remarks>
    /// B-13: ключ правильної форми, якого в документі тесту немає, — та сама
    /// людська відмова, а не <c>ECR-PRD-0404</c> модуля. Мутація: прибрати
    /// <c>catch</c> у <c>RunTestAsync</c> — летить <c>DomainException</c>.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Тест_з_періодом_якого_немає_відхиляється_тією_самою_відмовою()
    {
        _module.ExecuteAsync(Arg.Any<CalculationInput>(), Arg.Any<CancellationToken>())
               .Returns<CalculationOutput>(_ => throw new DomainException("ECR-PRD-0404", "Періоду 202601 немає."));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None));

        Assert.Equal("err.ECR-CALC-0422.goldenTestNoPeriod", error.Details!["messageKey"]);
        Assert.Equal("golden-7001001", error.Details!["test"]);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-13.7")]
    [Trait("Requirement", "ФВ-14.7")]
    public async Task Публікація_без_причини_зміни_відхиляється()
    {
        var error = await Assert.ThrowsAsync<DomainException>(
            () => Handler().HandleAsync(VersionId, "   ", From, CancellationToken.None));

        // Пробіли — те саме, що порожньо. Причина потрібна не формі, а тому,
        // хто через півроку звірятиме числа (ФВ-14.7).
        Assert.Equal("ECR-CALC-0422", error.ErrorCode);
        Assert.False(_version.IsPublished);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Публікація_без_дати_набуття_чинності_відхиляється()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(VersionId, "Уточнення", effectiveFrom: null, CancellationToken.None));

        // ⛔ Без дати версія не має місця в часі: незрозуміло, які періоди
        // рахувати нею, а які — попередньою, і VersionOn не має відповіді.
        // У схемі це CK_MV_Published.
        Assert.Equal("ECR-CALC-0422", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-0422.publishNoEffectiveDate", error.Details!["messageKey"]);
        Assert.Null(_version.EffectiveFrom);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Розширення_у_версії_Legacy_відхиляється_ECR_CALC_0433()
    {
        // ⛔ `Legacy` існує рівно для того, щоб відтворити ЧИСЛА чинного рушія
        // (NCalc 1.3.8). `CONVERT` — наша власна функція, якої там немає, отже
        // формула `gsec` не рахувалася чинною системою НІКОЛИ, і відтворювати
        // їй нічого. Мовчазний пропуск дав би версію, яка обіцяє звірку, а
        // звіряти нема з чим (`02b` §8).
        _version.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.ErrorsOnly);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None));

        Assert.Equal("ECR-CALC-0433", error.ErrorCode);

        // ⚠ Повідомлення називає ФОРМУЛУ і ФУНКЦІЮ поіменно: «версія не пройшла
        // перевірок» відправило б методолога перебирати всі чотири формули.
        Assert.Contains("gsec", error.Message, StringComparison.Ordinal);
        Assert.Contains("CONVERT", error.Message, StringComparison.Ordinal);

        // ⛔ І версія лишається чернеткою: відмова публікації — це відмова, а
        // не попередження в журналі.
        Assert.False(_version.IsPublished);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Ядро_каталогу_у_версії_Legacy_проходить()
    {
        // ⛔ Друга половина того самого правила, і без неї перша нічого не
        // варта: сторож, який відхиляє все підряд, зелений із хибної причини.
        // Формули з самих лише `Core`-функцій — а саме такі всі імпортовані з
        // `AF_*` методології — публікуються в `Legacy` без зауважень.
        _version.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.ErrorsOnly);

        _store.GetFormulasAsync(VersionId, Arg.Any<CancellationToken>()).Returns(
        [
            Formula(201, "Volume", "@Jan + @Feb + @Mar"),
            Formula(202, "MassKg", "Round(!Volume * CST.EF, 4)"),
            Formula(203, "Peak", "Max(!MassKg, Pow(2, 3))"),
        ]);

        await Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None);

        Assert.True(_version.IsPublished);
    }

    private void PublishPreviousLegacy()
    {
        var previous = AddVersion(PreviousVersionId, "1.0.0.0");
        previous.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        _methodology.PublishVersion(
            previous, Reviewer, "Базова", new DateOnly(2026, 1, 1), testsPassed: true, Now);
    }

    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.9")]
    [InlineData(2026, 2, 10)]
    [InlineData(2026, 2, 1)]
    public async Task Перехід_у_Strict_заднім_числом_відхиляється_ECR_CALC_0422(int y, int m, int d)
    {
        // ⛔ Strict змінює числа, що вже подані: вмикається лише з нової дати, а
        // «сьогодні» (включно) і минуле — це заднє число, ЯКЩО попередня версія вже має
        // результат (C12-03). Мутація: прибрати `RejectBackdatedStrictAsync` — тест червоний.
        PublishPreviousLegacy();
        StoreHasResults(true);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(VersionId, "Перехід", new DateOnly(y, m, d), CancellationToken.None));

        Assert.Equal("ECR-CALC-0422", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-0422.strictBackdated", error.Details!["messageKey"]);
        Assert.False(_version.IsPublished);
    }

    private void StoreHasResults(bool has)
        => _store.AnyCalculationResultsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(has);

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.9")]
    public async Task Перехід_у_Strict_заднім_числом_без_результатів_попередньої_версії_проходить()
    {
        // ✎ C12-03: попередня Legacy нічого не порахувала — змінювати нічого. Мутація: зробити
        // гард безумовним (прибрати перевірку результатів) — тест червоний.
        PublishPreviousLegacy();
        StoreHasResults(false);

        await Handler().HandleAsync(VersionId, "Перехід", new DateOnly(2026, 2, 1), CancellationToken.None);

        Assert.True(_version.IsPublished);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.9")]
    public async Task Гард_Strict_питає_результати_лише_версій_із_вікна_нової()
    {
        // Три версії: 1.0 (2025-01-01), 1.5 (2026-01-01), далі нова від 2026-02-01 і наступна
        // 3.0 від 2026-04-01. Вікно нової — [2026-02-01, 2026-04-01): зачеплена лише 1.5;
        // 1.0 закінчилась 2026-01-01 і залишається поза перевіркою.
        var oldest = AddVersion(40, "0.9.0.0");
        oldest.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        _methodology.PublishVersion(oldest, Reviewer, "Стара", new DateOnly(2025, 1, 1), testsPassed: true, Now);
        PublishPreviousLegacyFrom(PreviousVersionId, new DateOnly(2026, 1, 1));
        var later = AddVersion(60, "3.0.0.0");
        later.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        _methodology.PublishVersion(later, Reviewer, "Пізня", new DateOnly(2026, 4, 1), testsPassed: true, Now);

        IReadOnlyCollection<int>? asked = null;
        _store.AnyCalculationResultsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                asked = call.Arg<IReadOnlyCollection<int>>();
                return false;
            });

        await Handler().HandleAsync(VersionId, "Перехід", new DateOnly(2026, 2, 1), CancellationToken.None);

        Assert.NotNull(asked);
        Assert.Equal([PreviousVersionId], asked);
    }

    private void PublishPreviousLegacyFrom(int id, DateOnly from)
    {
        var previous = AddVersion(id, "1.0.0.0");
        previous.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        _methodology.PublishVersion(previous, Reviewer, "Базова", from, testsPassed: true, Now);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.9")]
    public async Task Перехід_у_Strict_з_майбутньої_дати_проходить()
    {
        PublishPreviousLegacy();

        await Handler().HandleAsync(VersionId, "Перехід", new DateOnly(2026, 2, 11), CancellationToken.None);

        Assert.True(_version.IsPublished);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.9")]
    public async Task Strict_після_Strict_заднім_числом_проходить()
    {
        // Переходу немає, отже й заборонити нічого: правило про ПЕРЕХІД у Strict.
        var previous = AddVersion(PreviousVersionId, "1.0.0.0");
        previous.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        _methodology.PublishVersion(
            previous, Reviewer, "Базова", new DateOnly(2026, 1, 1), testsPassed: true, Now);

        await Handler().HandleAsync(VersionId, "Уточнення", new DateOnly(2026, 2, 1), CancellationToken.None);

        Assert.True(_version.IsPublished);
    }

    /// <summary>
    /// Аудит L7-08: подія публікації і збереження версії — в ОДНІЙ транзакції.
    /// </summary>
    /// <remarks>
    /// ⛔ Що було. <c>AuditWriter</c> пише одразу й бере транзакцію, лише якщо вона є;
    /// обробник її не відкривав, тож падіння <c>SaveChanges</c> лишало в журналі
    /// «опубліковано з diff» для версії, що лишилась чернеткою.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Подія_публікації_пишеться_в_транзакції_разом_зі_збереженням()
    {
        bool? auditInTransaction = null;
        bool? saveInTransaction = null;
        _audit.WritePublicationEventAsync(Arg.Any<PublicationEventRecord>(), Arg.Any<CancellationToken>())
              .Returns(_ =>
              {
                  auditInTransaction = _inTransaction;
                  return Task.CompletedTask;
              });
        _uow.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            saveInTransaction = (saveInTransaction ?? true) && _inTransaction;

            // The version is saved before the record (the importers are compared in between): the save after the record fails.
            return auditInTransaction is null
                ? Task.FromResult(1)
                : Task.FromException<int>(new InvalidOperationException("deadlock"));
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Handler().HandleAsync(VersionId, "Перша", new DateOnly(2026, 2, 1), CancellationToken.None));

        Assert.True(auditInTransaction);
        Assert.True(saveInTransaction);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.9")]
    public async Task Перша_версія_Strict_заднім_числом_не_зачіпається()
    {
        await Handler().HandleAsync(VersionId, "Перша", new DateOnly(2026, 2, 1), CancellationToken.None);

        Assert.True(_version.IsPublished);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.6")]
    public async Task Публікація_формує_diff_РЕЗУЛЬТАТІВ_а_не_diff_коду()
    {
        // Попередня чинна версія з іншим календарним режимом і іншим числом.
        var previous = AddVersion(PreviousVersionId, "1.0.0.0");

        // ⚠ Числовий режим той самий, що й у версії, яку публікуємо: предмет
        // цього тесту — зміна КАЛЕНДАРЯ, і другий змінений режим сховав би її
        // за собою. Обидва `Strict` з тієї ж причини, що й у конструкторі:
        // формули набору побудовані на `CONVERT`.
        previous.SetModes(NumericMode.Strict, CalendarMode.Fixed360, TraceLevel.ErrorsOnly);
        _methodology.PublishVersion(
            previous, Reviewer, "Базова", new DateOnly(2026, 1, 1), testsPassed: true, Now);

        _module.ExecuteAsync(Arg.Any<CalculationInput>(), Arg.Any<CancellationToken>())
               .Returns(call => Output(
                   call.Arg<CalculationInput>(),
                   call.Arg<CalculationInput>().Methodology.MethodologyVersionId == VersionId
                       ? 0.912688m
                       : 0.880000m));

        var diff = await Handler().HandleAsync(VersionId, "Уточнено ХСК", From, CancellationToken.None);

        // ⚠ Diff — про ЧИСЛА, а не про текст формул. Змінений рядок виразу не
        // каже нічого; змінена на 3.7 % емісія каже все (ФВ-9.6).
        var delta = Assert.Single(diff.Changes);
        Assert.Equal("tons", delta.OutputCode);
        Assert.Equal(0.880000m, delta.Before);
        Assert.Equal(0.912688m, delta.After);
        Assert.NotNull(delta.RelativeChange);

        // ⚠ Обидва режими — ОБОВ'ЯЗКОВО в diff (ФВ-7.8, D-78). Їх зміни не
        // видно в жодному рядку формули, а числа змінюються всі.
        Assert.True(diff.Calendar.IsChanged);
        Assert.Equal(CalendarMode.Fixed360, diff.Calendar.Before);
        Assert.Equal(CalendarMode.Actual, diff.Calendar.After);
        Assert.False(diff.Numeric.IsChanged);
        Assert.True(diff.IsSignificant);

        // Diff іде в журнал публікацій, а не лише на екран.
        await _audit.Received(1).WritePublicationEventAsync(
            Arg.Is<PublicationEventRecord>(e => e.ResultDiffJson != null && e.EntityId == VersionId),
            Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.7")]
    public async Task Закриті_періоди_після_публікації_НЕ_перераховуються_автоматично()
    {
        await Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None);

        Assert.True(_version.IsPublished);

        // ⛔ Жодної задачі перерахунку. Публікація методології заднім числом
        // не має мовчки змінювати подану звітність (ФВ-9.7): перерахунок —
        // окрема операція з власним погодженням.
        await _jobs.DidNotReceive().EnqueueAsync<IRecalculationJob>(
            Arg.Any<object?>(), Arg.Any<CancellationToken>());
        await _jobs.DidNotReceive().ScheduleAsync<IRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Перерахунок_закритого_періоду_поза_вікном_проєкту_лише_після_Reopen()
    {
        // ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): правило ФВ-9.4 тепер діє ПОЗА вікном проєкту;
        // у вікні закритий період перераховується — парний тест нижче.
        _periods.FindProjectRecalculationWindowAsync(1, Arg.Any<CancellationToken>())
                .Returns(Ecr.Application.Calculations.RecalculationWindowState.Ended);
        _periods.GetPeriodStatesAsync(1, 202601, Arg.Any<CancellationToken>())
                .Returns(new List<PeriodStateRef> { new(202601, PeriodState.Closed) });
        _workflow.HasSubmittedSheetsAsync(1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                 .Returns(false);

        // ⚠ Тест перевіряє правило ФВ-9.4 (закритий період — лише після Reopen), а
        // не право на запуск: профіль тут — окремий, із правом
        // `Calculation.Recalculate`, яке спільний `Profile()` класу не несе
        // (той служить `PublishMethodologyHandler`, де це право не потрібне).
        // Грант на сам проєкт (`Q-238`) — теж окремо: без нього перевірка в
        // `RunCalculationHandler` відмовляла б `AccessDeniedException` ДО
        // того, як дійде до правила ФВ-9.4, яке тут і перевіряється.
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = "p",
            UserId = Reviewer,
            SecurityStamp = "s",
            Permissions = new HashSet<string>(StringComparer.Ordinal) { "Calculation.Recalculate" },
            Grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal) { ["Project:1"] = GrantLevel.Read },
            Denies = new HashSet<string>(),
            RoleIds = new HashSet<int>(),
        });

        var handler = new RunCalculationHandler(
            _periods, _workflow, _results, _jobs, _uow, _access, _user, _clock);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => handler.HandleAsync(1, 202601, CancellationToken.None));

        Assert.Equal("ECR-CALC-4221", error.ErrorCode);
        await _jobs.DidNotReceive().EnqueueAsync<IRecalculationJob>(
            Arg.Any<object?>(), Arg.Any<CancellationToken>());
        await _jobs.DidNotReceive().EnqueueCoalescedAsync<IRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());

        // ✎ 07.11 (D-468): погодження прибрано — шлях один, Reopen (період у `Grace`), далі звичайний перерахунок.
        // ✎ UAT recalc-progress (08.11): перерахунок проєкту ставиться ЗЛИТТЯМ з ціллю `project{id}-p{key}` (за нею
        // перелік задач знаходить його для банера прогресу), а не `EnqueueAsync` — заглушка стоїть на новому виклику.
        _periods.GetPeriodStatesAsync(1, 202601, Arg.Any<CancellationToken>())
                .Returns(new List<PeriodStateRef> { new(202601, PeriodState.Grace) });
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                "project1-p202601", Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
             .Returns("job-1");

        var jobId = await handler.HandleAsync(1, 202601, CancellationToken.None);

        Assert.Equal("job-1", jobId);
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): період закритий для вводу, вікно проєкту відкрите
    /// — перерахунок ставиться без Reopen.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "recalc-window")]
    public async Task Перерахунок_закритого_періоду_у_вікні_проєкту_ставиться_без_Reopen()
    {
        _periods.FindProjectRecalculationWindowAsync(1, Arg.Any<CancellationToken>())
                .Returns(Ecr.Application.Calculations.RecalculationWindowState.Open);
        _periods.GetPeriodStatesAsync(1, 202601, Arg.Any<CancellationToken>())
                .Returns(new List<PeriodStateRef> { new(202601, PeriodState.Closed) });
        _workflow.HasSubmittedSheetsAsync(1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                 .Returns(false);
        _access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = "p",
            UserId = Reviewer,
            SecurityStamp = "s",
            Permissions = new HashSet<string>(StringComparer.Ordinal) { "Calculation.Recalculate" },
            Grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal) { ["Project:1"] = GrantLevel.Read },
            Denies = new HashSet<string>(),
            RoleIds = new HashSet<int>(),
        });
        _jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                "project1-p202601", Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
             .Returns("job-1");

        var handler = new RunCalculationHandler(
            _periods, _workflow, _results, _jobs, _uow, _access, _user, _clock);

        Assert.Equal("job-1", await handler.HandleAsync(1, 202601, CancellationToken.None));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Топологічний_порядок_формул_обчислюється_при_публікації()
    {
        var formulas = Formulas();
        _store.GetFormulasAsync(VersionId, Arg.Any<CancellationToken>()).Returns(formulas);

        // До публікації порядок нульовий у всіх: його ніхто не вводить руками.
        Assert.All(formulas, f => Assert.Equal(0, f.EvaluationOrder));

        await Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None);

        // ⚠ Порядок обчислюється САМЕ ПРИ ПУБЛІКАЦІЇ (ФВ-9.4). У рантаймі його
        // ловити пізно: цикл мав би стати тихо неправильним числом замість
        // відмови публікації.
        Assert.All(formulas, f => Assert.True(f.EvaluationOrder > 0));
        Assert.Equal(
            formulas.Select(f => f.EvaluationOrder).Order(),
            Enumerable.Range(1, formulas.Count));

        // Дозволити людині задати порядок руками означало б, що додана формула
        // тихо зміщує решту.
        Assert.Equal(formulas.Count, formulas.Select(f => f.EvaluationOrder).Distinct().Count());

        // ⚠ І порядок саме ТОПОЛОГІЧНИЙ, а не той, у якому формули лежали в
        // списку. У фікстурі вони навмисно задані у зворотному порядку:
        // gsec ← MassKg ← Volume. Перевіряти лише «усі > 0» означало б
        // приймати будь-яку нумерацію, зокрема вхідну.
        var order = formulas.ToDictionary(f => f.Code, f => f.EvaluationOrder, StringComparer.Ordinal);

        Assert.True(order["Volume"] < order["MassKg"], "Volume має рахуватися до MassKg");
        Assert.True(order["MassKg"] < order["gsec"], "MassKg має рахуватися до gsec");
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Аргумент_якого_немає_серед_колонок_прив_язаної_таблиці_відхиляється_ECR_CALC_0438()
    {
        // ⛔ «Volume» вживає `@Jan`, `@Feb`, `@Mar` (Formulas()); таблиця,
        // до якої прив'язана методологія, має колонку лише під `Jan`/`Feb` —
        // `Mar` тут немає ЖОДНОЇ структурної підстави, і збірка
        // (`CalculationInputBuilder`) не побудує для неї аргумент узагалі:
        // без цієї перевірки формула мовчки порахувала б `Volume` без березня.
        const int TableDefId = 900;

        _bindings.ListAsync(_methodology.Id, Arg.Any<CancellationToken>())
                 .Returns([new Ecr.Domain.Entities.Configuration.CalculationBinding(
                     TableDefId, columnDefId: 1, _methodology.Id, "tons", "{}")]);

        _bindings.ListColumnCodesAsync(
                Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(TableDefId)),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<string>>
            {
                [TableDefId] = ["Jan", "Feb"],
            });

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None));

        // ⚠ Повідомлення називає САМЕ ЦЕЙ аргумент і САМЕ ЦЮ таблицю: методолог
        // не має перебирати всі колонки, щоб зрозуміти, чого бракує.
        Assert.Equal("ECR-CALC-0438", error.ErrorCode);
        Assert.Contains("Mar", error.Message, StringComparison.Ordinal);
        Assert.Contains(TableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            error.Message, StringComparison.Ordinal);
        Assert.False(_version.IsPublished);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Аргументи_що_відповідають_усім_колонкам_прив_язаної_таблиці_проходять()
    {
        // Той самий набір формул, але таблиця цього разу має усі три колонки —
        // перевірка не має валити публікацію без причини.
        const int TableDefId = 900;

        _bindings.ListAsync(_methodology.Id, Arg.Any<CancellationToken>())
                 .Returns([new Ecr.Domain.Entities.Configuration.CalculationBinding(
                     TableDefId, columnDefId: 1, _methodology.Id, "tons", "{}")]);

        _bindings.ListColumnCodesAsync(
                Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(TableDefId)),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<string>>
            {
                [TableDefId] = ["Jan", "Feb", "Mar"],
            });

        await Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None);

        Assert.True(_version.IsPublished);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-13.7")]
    public async Task Розбіжність_ДРУГОЇ_речовини_відхиляє_публікацію()
    {
        // ⛔ Це та сама вада, через яку золотий набір був гіршим за відсутній.
        // Звірка брала `FirstOrDefault(v => v.OutputCode == code)` зі списку,
        // який іде ПО ОДНОМУ РЯДКУ НА (речовина × вихід), — отже міряла лише
        // ПЕРШУ речовину. Друга й далі могли бути якими завгодно, і версія
        // публікувалася зеленою: «на золотому наборі жодне число не змінилося»
        // було правдою рівно про одну речовину з N.
        //
        // Тут `tons` для речовини 901 збігається з очікуванням до останнього
        // знака, а для 902 відрізняється у 5 разів.
        _module.ExecuteAsync(Arg.Any<CalculationInput>(), Arg.Any<CancellationToken>())
               .Returns(call => TwoSubstances(call.Arg<CalculationInput>(), 0.912688m, 4.563440m));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None));

        Assert.Equal("ECR-CALC-0422", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-0422.goldenSetDiverged", error.Details!["messageKey"]);

        // ⛔ F-15/B-12: число — РЯДКОМ (підстановка каталогу бере лише рядки, і
        // `int` лишав у тексті сире `{count}`), і відмова називає тест, що
        // розійшовся. Мутація: повернути `["count"] = divergences.Count` — червоне.
        Assert.Equal("1", error.Details!["count"]);
        Assert.Equal("golden-7001001", error.Details!["tests"]);

        // ⚠ Відмова називає РЕЧОВИНУ, вихід і обидва числа. Сама лічба
        // («знайдено проблем — 1») відправила б методолога перебирати всі
        // речовини набору руками, щоб дізнатися, яка саме розійшлася.
        Assert.Contains("902", error.Message, StringComparison.Ordinal);
        Assert.Contains("tons", error.Message, StringComparison.Ordinal);
        Assert.Contains("4.563440", error.Message, StringComparison.Ordinal);
        Assert.Contains("0.912688", error.Message, StringComparison.Ordinal);

        // ⚠ І та сама розбіжність лежить у `details` структурно — клієнт
        // перелічує її, не розбираючи текст повідомлення.
        Assert.NotNull(error.Details);
        Assert.True(error.Details!.ContainsKey("goldenSet"));

        Assert.False(_version.IsPublished);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-13.7")]
    public async Task Збіг_УСІХ_речовин_публікацію_пропускає()
    {
        // ⛔ Друга половина того самого правила, і без неї перша нічого не
        // варта: сторож, який відхиляє все підряд, зелений із хибної причини.
        // Дві речовини, обидві в межах допуску — версія публікується.
        _module.ExecuteAsync(Arg.Any<CalculationInput>(), Arg.Any<CancellationToken>())
               .Returns(call => TwoSubstances(call.Arg<CalculationInput>(), 0.912688m, 0.912688m));

        await Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None);

        Assert.True(_version.IsPublished);
    }

    /// <remarks>
    /// B21: набір, у якому єдиний випадок має <c>expectedJson = {}</c>, нічого не звіряв, і версія публікувалася
    /// «зеленою» за будь-якого виходу — так live C11_01 V5 (PARITY_1 з імпорту AF, 0 результатів і 64 кроки
    /// #VALUE) пройшла ворота. Тепер публікація відмовляє окремим ключем «нічого не перевірено» (goldenNoExpectations, B54; goldenSetEmpty — лише порожній набір) і
    /// називає випадок і причину. Модуль тут видає ВАЛІДНЕ число — відмова саме через відсутність очікувань.
    /// Мутація: прибрати <c>ChecksAnything</c> з <c>GoldenSet.IsGreen(verdicts, testCases)</c> — версія
    /// публікується, тест червоний.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.12")]
    public async Task B21_набір_без_очікувань_не_пропускає_публікацію_і_названий()
    {
        var empty = TestCases()[0] with { Code = "PARITY_1", Expected = new Dictionary<string, decimal>() };
        _store.GetTestCasesAsync(VersionId, Arg.Any<CancellationToken>()).Returns([empty]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None));

        Assert.Equal("ECR-CALC-0422", error.ErrorCode);
        Assert.Equal("err.ECR-CALC-0422.goldenNoExpectations", error.Details!["messageKey"]);
        Assert.Equal("PARITY_1", error.Details!["tests"]);
        Assert.Contains("PARITY_1", error.Message, StringComparison.Ordinal);
        Assert.Contains(GoldenSet.NoExpectationsReason, error.Message, StringComparison.Ordinal);

        Assert.False(_version.IsPublished);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <remarks>
    /// B21, друга половина (сценарій S-26): випадок без очікувань ПОРУЧ зі справжнім — законний (вхід для
    /// трейсу, число якого різне в Legacy і Strict), і публікацію не блокує. Мутація: зробити вердикт
    /// випадку <c>{}</c> червоним — версія не публікується, тест червоний.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ФВ-9.12")]
    public async Task B21_випадок_без_очікувань_поруч_зі_справжнім_публікацію_не_блокує()
    {
        var inputOnly = TestCases()[0] with { Code = "ZERO", Expected = new Dictionary<string, decimal>() };
        _store.GetTestCasesAsync(VersionId, Arg.Any<CancellationToken>()).Returns([TestCases()[0], inputOnly]);

        await Handler().HandleAsync(VersionId, "Уточнення", From, CancellationToken.None);

        Assert.True(_version.IsPublished);
    }

    /// <summary>Профіль автора версії з названим правом (D-440: розподіляють лише ролі).</summary>
    private static AccessProfile AuthorProfile(string permission) => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p-author",
        UserId = Author,
        SecurityStamp = "s",
        Permissions = new HashSet<string>(StringComparer.Ordinal) { permission },
        Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(),
        RoleIds = new HashSet<int>(),
    };

    /// <summary>Профіль із небезпечним правом публікації методології.</summary>
    private static AccessProfile Profile() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p",
        UserId = Reviewer,
        SecurityStamp = "s",
        Permissions = new HashSet<string>(StringComparer.Ordinal) { "Calculation.Publish" },
        Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(),
        RoleIds = new HashSet<int>(),
    };

    private PublishMethodologyHandler Handler()
        => new(
            _module, _store, new RealFormulaEngine(), _bindings, MassUnits(), _uow, _audit, _access, _user, _clock);

    /// <summary>
    /// Довідник одиниць із <c>kg</c> і <c>g</c>: набір пише <c>CONVERT(!MassKg, 'kg', 'g')</c>, і
    /// перевірка одиниць при публікації (ФВ-16.6) резолвить обидва коди. Самі одиниці тут не
    /// предмет — їх веде <c>MethodologyUnitPublishTests</c>.
    /// </summary>
    private static IUnitCatalog MassUnits()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase)
            {
                ["kg"] = new(1, "kg", 1),
                ["g"] = new(2, "g", 1, 0.001m),
            },
            new Dictionary<string, int>(StringComparer.Ordinal)));
        return units;
    }

    private MethodologyVersion AddVersion(int id, string number)
    {
        var version = new MethodologyVersion(
            _methodology.Id, number, Domain.Enums.CalculationLevel.Configuration, Author, Now);

        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(version, id);
        _methodology.AddVersion(version);
        return version;
    }

    private static CalculationOutput Output(CalculationInput input, decimal tons) =>
        new(input.DocumentId, input.SourceRowKey,
            [new CalculationOutputValue(
                input.Methodology.MethodologyVersionId, (int)CodEntry, "tons", tons, TonneUnit)],
            []);

    /// <summary>
    /// Той самий вихід для ДВОХ речовин — форма, яку віддає реальний рушій:
    /// список результатів іде по одному рядку на (речовина × вихід).
    /// </summary>
    private static CalculationOutput TwoSubstances(CalculationInput input, decimal cod, decimal nox) =>
        new(input.DocumentId, input.SourceRowKey,
            [
                new CalculationOutputValue(
                    input.Methodology.MethodologyVersionId, (int)CodEntry, "tons", cod, TonneUnit),
                new CalculationOutputValue(
                    input.Methodology.MethodologyVersionId, NoxEntry, "tons", nox, TonneUnit),
            ],
            []);

    private static List<MethodologyTestCase> TestCases() =>
    [
        new("golden-7001001",
            new CalculationInput(
                new MethodologyDescriptor(
                    0, VersionId, "WATER_DISCHARGE", "1.1.0.0", Domain.Enums.CalculationLevel.Configuration,
                    NumericMode.Legacy, CalendarMode.Actual, TraceLevel.Off),
                DocumentId: 700,
                TableInstanceId: 500,
                PeriodKey: new PeriodKey(202601),
                SourceRowKey: "7001001",
                Arguments: []),
            new Dictionary<string, decimal> { ["tons"] = 0.912688m },
            Tolerance: 0.000001m),
    ];

    /// <summary>
    /// Формули в порядку, ЗВОРОТНОМУ до правильного: gsec залежить від MassKg,
    /// а той — від Volume. Публікація має розкласти їх сама.
    /// </summary>
    private static List<MethodologyFormula> Formulas() =>
    [
        Formula(101, "gsec", "CONVERT(!MassKg, 'kg', 'g') / [Period].Seconds"),
        Formula(102, "MassKg", "!Volume * CST.EF"),
        Formula(103, "Volume", "@Jan + @Feb + @Mar"),
    ];

    private static MethodologyFormula Formula(int id, string code, string expression)
    {
        var formula = new MethodologyFormula(VersionId, EcrCode.Create(code), expression);

        // Ідентифікатор дає база; у тесті — руками, бо саме за ним публікація
        // зіставляє вузли графа з формулами.
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(formula, id);
        return formula;
    }

    private static LocalizedText Text(string value)
        => new(new Dictionary<string, string> { ["en"] = value });
}
