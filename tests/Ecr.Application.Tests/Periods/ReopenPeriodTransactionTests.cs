// tests/Ecr.Application.Tests/Periods/ReopenPeriodTransactionTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Periods;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Periods;

/// <summary>
/// <c>DAT-06</c>: адміністративне відкриття періоду — стан і запис в аудит
/// одним комітом.
/// </summary>
/// <remarks>
/// ⛔ Це ТРЕТІЙ випадок того самого дефекту. Перші два —
/// <c>ReopenDocumentHandler</c> (див. <c>ReopenRaceTests</c>) і
/// <c>PeriodStateJob</c> (<c>PeriodStateJobTransactionTests</c>) — уже
/// виправлені, і цей файл свідомо повторює їхню форму доказу, а не вигадує
/// свою: якщо доказ на всі три випадки виглядає однаково, наступний такий
/// випадок видно одразу.
///
/// ⚠ Тести інтеграційні за побудовою. Підробка <c>IUnitOfWork</c> перевіряла б
/// підробку: предмет тут — чи існує РЕАЛЬНА транзакція СУБД у момент
/// блокування, і чи відкочується РЕАЛЬНИЙ <c>INSERT</c> аудиту.
/// </remarks>
[Collection("SqlServer")]
public sealed class ReopenPeriodTransactionTests(SqlServerFixture sql)
{
    private const int PeriodKeyValue = 202601;
    private const int UserId = 9;
    private static readonly DateTime Now = new(2026, 4, 1, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-1.10a")]
    public async Task Період_береться_під_UPDLOCK_усередині_відкритої_транзакції()
    {
        // ⛔ `ReopenPeriodHandler` кликав `IPeriodStore.LockAsync` поза будь-якою
        // явною транзакцією. `UPDLOCK` поза транзакцією звільняється щойно
        // завершується сам `SELECT` — задовго до `period.Reopen(...)` і до
        // `SaveChangesAsync`. Коментар у порті обіцяв «до кінця транзакції»,
        // а транзакції не було, тож замок не тримав нічого і `PeriodStateJob`
        // міг закрити період посеред операції.
        //
        // ⚠ Доводиться саме МОМЕНТОМ виклику: декоратор фіксує, чи була
        // транзакція відкрита ТОДІ, коли рядок брали під блокування. Перевірити
        // це «за наслідком» неможливо — успішний прогін виглядає однаково і з
        // замком, і без нього.
        var arranged = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);

        await using var db = CreateContext();
        var spy = new TransactionWatchingPeriodStore(new PeriodStore(db), db);

        var handler = Handler(spy, db, new UnitOfWork(db), arranged.ProjectId);

        await handler
            .HandleAsync(arranged.PeriodId, "уточнення за скаргою", Now.AddDays(3), CancellationToken.None)
            .ConfigureAwait(true);

        Assert.True(spy.Called, "LockAsync не викликався — тест нічого не довів.");
        Assert.True(
            spy.TransactionWasOpen,
            "LockAsync викликано поза транзакцією: UPDLOCK звільняється одразу після SELECT.");

        // Контроль: операція справді відбулася, а не «не дійшла до блокування».
        await using var check = CreateContext();
        Assert.Equal(
            PeriodState.Grace,
            await check.Periods.Where(p => p.Id == arranged.PeriodId).Select(p => p.State)
                       .FirstAsync().ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-1.10a")]
    public async Task Збій_збереження_не_лишає_в_аудиті_запису_про_відкриття()
    {
        // ⛔ Друга половина `DAT-06`, і саме вона коштує дорожче за незатриманий
        // замок. `AuditWriter` пише сирим `INSERT` по тому самому підключенню і
        // БЕЗ транзакції комітить його одразу (`AuditWriter.CreateCommand`). До
        // виправлення послідовність була така: аудит закомічено → і лише потім
        // `uow.SaveChangesAsync`. Будь-який збій на другому кроці лишав у
        // `aud.StructureChange` запис «період відкрито» про подію, якої не
        // сталося: період у базі — `Closed`, у журналі — `Reopen`.
        //
        // ⚠ Збій вноситься в `SaveChangesAsync` — тобто РІВНО між двома
        // записами, які мусять бути одним комітом. Підміняти сам `AuditWriter`
        // не можна: перевірявся б підставний журнал, а не справжній `INSERT`.
        var arranged = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);

        await using var db = CreateContext();
        var handler = Handler(new PeriodStore(db), db, new FailingUnitOfWork(new UnitOfWork(db)), arranged.ProjectId);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.HandleAsync(
                arranged.PeriodId, "уточнення за скаргою", Now.AddDays(3), CancellationToken.None))
            .ConfigureAwait(true);

        Assert.Equal(FailingUnitOfWork.Marker, error.Message);

        // ⛔ Журналу немає. Це твердження і падає, якщо прибрати обгортку
        // `ExecuteInTransactionAsync` у `ReopenPeriodHandler`.
        Assert.Equal(0, await AuditRowsAsync(arranged.PeriodId).ConfigureAwait(true));

        // ⚠ І стан не змінився — інакше «нуль записів в аудиті» означав би лише
        // те, що до аудиту не дійшло, а не те, що відкотилося все разом.
        await using var check = CreateContext();
        Assert.Equal(
            PeriodState.Closed,
            await check.Periods.Where(p => p.Id == arranged.PeriodId).Select(p => p.State)
                       .FirstAsync().ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-1.10a")]
    public async Task Успішне_відкриття_лишає_рівно_один_запис_в_аудиті()
    {
        // ⚠ Контроль до тесту вище: без нього «нуль записів при збої» був би
        // зеленим і на системі, яка не пише аудит ВЗАГАЛІ.
        var arranged = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);

        await using var db = CreateContext();
        var handler = Handler(new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId);

        await handler
            .HandleAsync(arranged.PeriodId, "уточнення за скаргою", Now.AddDays(3), CancellationToken.None)
            .ConfigureAwait(true);

        Assert.Equal(1, await AuditRowsAsync(arranged.PeriodId).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task Без_гранта_Manage_на_проєкт_період_не_відкривається_і_журнал_чистий()
    {
        // ⛔ МУТАЦІЙНИЙ ДОКАЗ. Прибрати перевірку `LevelFor(Project) < Manage` у
        // `ReopenPeriodHandler` — і червоним стає рівно цей тест: власник права
        // `Period.Reopen` з грантом лише Write відкриває період чужого проєкту.
        // ⚠ Саме Write, а не «жодного гранта»: так видно, що межа — Manage.
        var arranged = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);

        await using var db = CreateContext();
        var handler = Handler(new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId, GrantLevel.Write);

        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => handler.HandleAsync(
                arranged.PeriodId, "уточнення за скаргою", Now.AddDays(3), CancellationToken.None))
            .ConfigureAwait(true);

        Assert.Equal("err.ECR-AUTH-0403.noProjectManageGrant", error.Details!["messageKey"]);
        Assert.Equal(0, await AuditRowsAsync(arranged.PeriodId).ConfigureAwait(true));

        await using var check = CreateContext();
        Assert.Equal(
            PeriodState.Closed,
            await check.Periods.Where(p => p.Id == arranged.PeriodId).Select(p => p.State)
                       .FirstAsync().ConfigureAwait(true));
    }

    /// <remarks>
    /// Після ручного Reopen ставиться разовий пошук осиротілих рядків — і саме
    /// ПІСЛЯ коміту: у мить постановки інше підключення вже бачить <c>Grace</c>.
    /// Мутація: прибрати виклик <c>EnqueueOrphanScanAsync</c> → постановки
    /// немає, червоний (прогнано).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-1.10")]
    public async Task Ручне_відкриття_ставить_пошук_осиротілих_після_коміту()
    {
        var arranged = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);

        PeriodState? seenAtEnqueue = null;
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueExclusiveAsync<IOrphanScanJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(async _ =>
            {
                await using var other = CreateContext();
                seenAtEnqueue = await other.Periods.Where(p => p.Id == arranged.PeriodId)
                    .Select(p => (PeriodState?)p.State).FirstAsync().ConfigureAwait(false);
                return "IOrphanScanJob~period-reopen~x";
            });

        await using var db = CreateContext();
        await Handler(new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId, jobs: jobs)
            .HandleAsync(arranged.PeriodId, "уточнення за скаргою", Now.AddDays(3), CancellationToken.None)
            .ConfigureAwait(true);

        await jobs.Received(1).EnqueueExclusiveAsync<IOrphanScanJob>(
            ReopenPeriodHandler.OrphanScanTarget, Arg.Any<object?>(), Arg.Any<CancellationToken>(), UserId);
        Assert.Equal(PeriodState.Grace, seenAtEnqueue);
    }

    /// <remarks>
    /// Відкат — без постановки; збій самої постановки не валить уже закомічене
    /// відкриття (інакше 500 на успішну дію).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-1.10")]
    public async Task Пошук_осиротілих_не_ставиться_при_відкаті_а_його_збій_не_валить_відкриття()
    {
        var rolledBack = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);
        var jobs = Substitute.For<IBackgroundJobScheduler>();

        await using (var db = CreateContext())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => Handler(new PeriodStore(db), db, new FailingUnitOfWork(new UnitOfWork(db)), rolledBack.ProjectId, jobs: jobs)
                    .HandleAsync(rolledBack.PeriodId, "уточнення", Now.AddDays(3), CancellationToken.None))
                .ConfigureAwait(true);
        }

        await jobs.DidNotReceive().EnqueueExclusiveAsync<IOrphanScanJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());

        var committed = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);
        var failing = Substitute.For<IBackgroundJobScheduler>();
        failing.EnqueueExclusiveAsync<IOrphanScanJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(Task.FromException<string>(new InvalidOperationException("черга недоступна")));

        await using (var db = CreateContext())
        {
            await Handler(new PeriodStore(db), db, new UnitOfWork(db), committed.ProjectId, jobs: failing)
                .HandleAsync(committed.PeriodId, "уточнення", Now.AddDays(3), CancellationToken.None)
                .ConfigureAwait(true);
        }

        await using var check = CreateContext();
        Assert.Equal(
            PeriodState.Grace,
            await check.Periods.Where(p => p.Id == committed.PeriodId).Select(p => p.State)
                       .FirstAsync().ConfigureAwait(true));
    }

    /// <remarks>
    /// ⛔ F2-02 (аудит R11). Черга в базі (<c>EnlistsInCallerTransaction</c>): постановка
    /// матеріалізації — усередині транзакції переходу. Доти вона йшла після коміту, і її
    /// збій лишав <c>Grace</c> без задачі. Мутація: повернути постановку після
    /// <c>ExecuteInTransactionAsync</c> → тест червоний (період <c>Grace</c>, аудит 1).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F2-02")]
    public async Task Збій_постановки_матеріалізації_у_черзі_в_базі_відкочує_відкриття_разом_з_аудитом()
    {
        var arranged = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);

        var materialization = Substitute.For<IMaterializationScheduler>();
        materialization.EnlistsInCallerTransaction.Returns(true);
        materialization.EnqueueAfterTransitionAsync(
                Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("черга недоступна")));

        await using (var db = CreateContext())
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Handler(new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId, materialization: materialization)
                    .HandleAsync(arranged.PeriodId, "уточнення", Now.AddDays(3), CancellationToken.None))
                .ConfigureAwait(true);
            Assert.Equal("черга недоступна", error.Message);
        }

        // Відкриття відкотилося разом із невдалою постановкою: повтор адміністратора побачить Closed.
        await using var check = CreateContext();
        Assert.Equal(
            PeriodState.Closed,
            await check.Periods.Where(p => p.Id == arranged.PeriodId).Select(p => p.State)
                       .FirstAsync().ConfigureAwait(true));
        Assert.Equal(0, await AuditRowsAsync(arranged.PeriodId).ConfigureAwait(true));
    }

    /// <remarks>
    /// F2-02: черга в базі — постановка В транзакції (а не після коміту); черга поза базою
    /// (Quartz) — ПІСЛЯ коміту, коли транзакції на контексті вже немає.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F2-02")]
    public async Task Матеріалізація_ставиться_в_транзакції_лише_для_черги_в_базі(bool enlists)
    {
        var arranged = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);
        await using var db = CreateContext();

        bool? inTransaction = null;
        var materialization = Substitute.For<IMaterializationScheduler>();
        materialization.EnlistsInCallerTransaction.Returns(enlists);
        materialization.EnqueueAfterTransitionAsync(
                Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                inTransaction = db.Database.CurrentTransaction is not null;
                return Task.CompletedTask;
            });

        await Handler(new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId, materialization: materialization)
            .HandleAsync(arranged.PeriodId, "уточнення", Now.AddDays(3), CancellationToken.None)
            .ConfigureAwait(true);

        await materialization.Received(1).EnqueueAfterTransitionAsync(
            arranged.ProjectId, Arg.Is<IReadOnlyCollection<int>>(k => k.SequenceEqual(new[] { PeriodKeyValue })),
            Arg.Any<CancellationToken>());
        Assert.Equal(enlists, inTransaction);
    }

    /// <remarks>
    /// ⛔ X1-05 / W1-07 (аудит R11). Період ефективно закритий (межа закриття минула), а збережений
    /// стан до години лишається <c>Grace</c> — адміністратор бачить «Закрито», а Reopen відмовляв
    /// <c>ECR-PRD-0409</c> «лише закритий». Тепер збережений стан доганяє ефективний тією ж
    /// транзакцією, і відкриття проходить. Мутація: прибрати блок `AdvanceTo(Closed)` — червоний.
    /// </remarks>
    [Theory]
    [InlineData(PeriodState.Grace)]
    [InlineData(PeriodState.Open)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "X1-05")]
    public async Task Ефективно_закритий_період_зі_збереженим_відкритим_станом_відкривається(PeriodState stored)
    {
        var arranged = await ArrangeAsync(stored, activeProject: true).ConfigureAwait(true);

        await using (var db = CreateContext())
        {
            await Handler(new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId)
                .HandleAsync(arranged.PeriodId, "уточнення за скаргою", Now.AddDays(3), CancellationToken.None)
                .ConfigureAwait(true);
        }

        await using var check = CreateContext();
        var period = await check.Periods.AsNoTracking().SingleAsync(p => p.Id == arranged.PeriodId).ConfigureAwait(true);
        Assert.Equal(PeriodState.Grace, period.State);
        Assert.Equal(Now.AddDays(3), period.ReopenedUntil);
        Assert.Equal(1, await AuditRowsAsync(arranged.PeriodId).ConfigureAwait(true));
    }

    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 6, рішення 2-C): перемикач автоповернення не чіпає РУЧНЕ відкриття — закритий
    /// місяць активного проєкту відкривається до свого строку однаково з увімкненим і з вимкненим перемикачем.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Ручне_відкриття_працює_за_будь_якого_перемикача_автоповернення(bool yearEndAutoReopen)
    {
        var arranged = await ArrangeAsync(PeriodState.Closed, activeProject: true).ConfigureAwait(true);

        await using (var db = CreateContext())
        {
            await Handler(
                    new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId,
                    windowDefaults: new Ecr.Application.Projects.FixedProjectWindowDefaults(45, yearEndAutoReopen))
                .HandleAsync(arranged.PeriodId, "Лист №17", Now.AddDays(3), CancellationToken.None)
                .ConfigureAwait(true);
        }

        await using var check = CreateContext();
        var period = await check.Periods.AsNoTracking().SingleAsync(p => p.Id == arranged.PeriodId).ConfigureAwait(true);
        Assert.Equal(PeriodState.Grace, period.State);
        Assert.Equal(Now.AddDays(3), period.ReopenedUntil);
        Assert.Equal(1, await AuditRowsAsync(arranged.PeriodId).ConfigureAwait(true));
    }

    /// <remarks>
    /// X1-05: доганяння стану — лише для АКТИВНОГО проєкту (як у рішенні про запис): період чернетки
    /// за датами не просувається, і збережений `Grace` лишається «не закритим» — відмова як і була.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "X1-05")]
    public async Task Період_чернетки_зі_збереженим_Grace_не_відкривається_як_закритий()
    {
        var arranged = await ArrangeAsync(PeriodState.Grace).ConfigureAwait(true);

        await using var db = CreateContext();
        var error = await Assert.ThrowsAsync<DomainException>(
            () => Handler(new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId)
                .HandleAsync(arranged.PeriodId, "уточнення", Now.AddDays(3), CancellationToken.None))
            .ConfigureAwait(true);

        Assert.Equal("err.ECR-PRD-0409.reopenOnlyClosed", error.Details!["messageKey"]);
    }

    /// <summary>
    /// ✎ аудит BL-5: строк відкриття закритого періоду обмежений <see cref="ReopenDeadlineLimit.MaxDays"/> діб — тією ж
    /// стелею, що й строк передачі (<c>EditAssignment.MaxLifetimeDays</c>). Доти приймався будь-який майбутній момент
    /// (9999 рік), і «тимчасове» відкриття закритого періоду фактично ставало постійним.
    /// </summary>
    /// <remarks>Мутація: прибрати <c>ReopenDeadlineLimit.Ensure</c> з обробника — період відкривається, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "BL-5")]
    public async Task BL_5_строк_відкриття_далі_за_366_діб_відхиляється_і_період_лишається_закритим()
    {
        // ✎ Рішення 6-A (12.12): ручне відкриття не далі кінця вікна проєкту. Щоб межа 366 діб («на межі — проходить»)
        // лежала всередині вікна, проєкт має власне широке вікно; відмову за вікном перевіряє тест нижче.
        var arranged = await ArrangeAsync(PeriodState.Closed, windowOffsetDays: 400).ConfigureAwait(true);

        await using var db = CreateContext();
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler(new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId)
                .HandleAsync(arranged.PeriodId, "уточнення", new DateTime(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None))
            .ConfigureAwait(true);

        Assert.Equal("ECR-PRD-0422", error.ErrorCode);
        Assert.Equal("err.ECR-PRD-0422.reopenUntilTooFar", error.Details!["messageKey"]);
        Assert.Equal(0, await AuditRowsAsync(arranged.PeriodId).ConfigureAwait(true));

        await using var check = CreateContext();
        Assert.Equal(
            PeriodState.Closed,
            await check.Periods.Where(p => p.Id == arranged.PeriodId).Select(p => p.State).FirstAsync().ConfigureAwait(true));

        // На межі — проходить.
        await using var again = CreateContext();
        await Handler(new PeriodStore(again), again, new UnitOfWork(again), arranged.ProjectId)
            .HandleAsync(arranged.PeriodId, "уточнення", Now.AddDays(ReopenDeadlineLimit.MaxDays), CancellationToken.None)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// ✎ Рішення 6-A (12.12): строк у межах 366 діб, але пізніший за кінець типового вікна (рік 2026 + типове зміщення системи) —
    /// відмова <c>reopenUntilAfterWindow</c>, період лишається закритим, журнал чистий.
    /// </summary>
    [Fact]
    public async Task Строк_у_межах_366_діб_але_за_кінцем_вікна_проєкту_відхиляється()
    {
        var arranged = await ArrangeAsync(PeriodState.Closed).ConfigureAwait(true);

        // Кінець типового вікна 2026: 31.12.2026 19:00 UTC (Asia/Atyrau) + типове зміщення; строк — на добу пізніше, але ≤ 366 діб.
        var until = new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc)
            .AddDays(Ecr.Application.Ports.ProjectWindowSettings.DefaultOffsetDays + 1);
        Assert.True((until - Now).TotalDays <= 366, "строк має лишатися в межах 366 діб, інакше тест перевіряє інше правило");

        await using var db = CreateContext();
        var error = await Assert.ThrowsAsync<DomainException>(
            () => Handler(new PeriodStore(db), db, new UnitOfWork(db), arranged.ProjectId)
                .HandleAsync(arranged.PeriodId, "уточнення", until, CancellationToken.None))
            .ConfigureAwait(true);

        Assert.Equal("ECR-PRD-0422", error.ErrorCode);
        Assert.Equal("err.ECR-PRD-0422.reopenUntilAfterWindow", error.Details!["messageKey"]);
        Assert.Equal(0, await AuditRowsAsync(arranged.PeriodId).ConfigureAwait(true));

        await using var check = CreateContext();
        Assert.Equal(
            PeriodState.Closed,
            await check.Periods.Where(p => p.Id == arranged.PeriodId).Select(p => p.State).FirstAsync().ConfigureAwait(true));
    }

    private ReopenPeriodHandler Handler(
        IPeriodStore periods, EcrDbContext db, IUnitOfWork uow, int projectId,
        GrantLevel projectGrant = GrantLevel.Manage, IBackgroundJobScheduler? jobs = null,
        IMaterializationScheduler? materialization = null, IProjectWindowDefaults? windowDefaults = null)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
              .Returns(new AccessBuilder { UserId = UserId }
                  .Permission(ReopenPeriodHandler.Permission)
                  .Grant(ResourceKind.Project, projectId, projectGrant)
                  .Build());

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);

        return new ReopenPeriodHandler(
            periods, access, uow, new AuditWriter(db), user, new TestClock(Now), materialization, jobs,
            windowDefaults: windowDefaults);
    }

    /// <summary>Скільки записів «Reopen» про цей період лежить у журналі.</summary>
    private async Task<int> AuditRowsAsync(int periodId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM aud.StructureChange "
            + "WHERE EntityType = N'Period' AND EntityId = @id AND Operation = N'Reopen';";
        command.Parameters.AddWithValue("@id", periodId);

        return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    /// <summary>Проєкт із періодом у заданому стані.</summary>
    private async Task<Arranged> ArrangeAsync(PeriodState state, bool activeProject = false, int? windowOffsetDays = null)
    {
        await using var db = CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..10];

        var template = new Template(
            EcrCode.Create($"T{tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Reopen period" }),
            createdByUserId: 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new TemplateVersion(template.Id, "1.0.0.0", createdByUserId: 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var project = new Project(
            EcrCode.Create($"P{tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Reopen period" }),
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            templateVersionId: version.Id, PeriodKind.Monthly, periodPolicyId: 1, "Asia/Atyrau",
            windowOffsetDays: windowOffsetDays);
        db.Projects.Add(project);
        await db.SaveChangesAsync().ConfigureAwait(false);

        if (activeProject)
        {
            project.Activate(Now);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var period = new Period(
            project.Id, new PeriodKey(PeriodKeyValue), 1,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
        period.RecomputeBoundaries(ProjectBuilder.Policy(), ProjectBuilder.Zone());
        period.AdvanceTo(state, Now);

        db.Periods.Add(period);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Arranged(project.Id, period.Id);
    }

    private EcrDbContext CreateContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.CommandTimeout(30))
            .Options);

    private sealed record Arranged(int ProjectId, int PeriodId);

    /// <summary>
    /// Сховище-декоратор, що фіксує, чи була транзакція відкрита в момент
    /// блокування періоду.
    /// </summary>
    private sealed class TransactionWatchingPeriodStore(IPeriodStore inner, EcrDbContext db) : IPeriodStore
    {
        /// <summary>Чи викликали блокування взагалі.</summary>
        public bool Called { get; private set; }

        /// <summary>Чи була транзакція відкрита саме в цей момент.</summary>
        public bool TransactionWasOpen { get; private set; }

        public Task<Period?> LockAsync(int periodId, CancellationToken ct)
        {
            Called = true;
            TransactionWasOpen = db.Database.CurrentTransaction is not null;
            return inner.LockAsync(periodId, ct);
        }

        public Task<Project?> FindProjectAsync(int projectId, CancellationToken ct)
            => inner.FindProjectAsync(projectId, ct);

        public Task<PeriodPolicy> GetPolicyAsync(int periodPolicyId, CancellationToken ct)
            => inner.GetPolicyAsync(periodPolicyId, ct);

        public Task<IReadOnlyList<PeriodPolicy>> ListPoliciesAsync(CancellationToken ct)
            => inner.ListPoliciesAsync(ct);

        public void AddPolicy(PeriodPolicy policy) => inner.AddPolicy(policy);

        public Task<IReadOnlyList<int>> ListProjectIdsUsingPolicyAsync(int periodPolicyId, CancellationToken ct)
            => inner.ListProjectIdsUsingPolicyAsync(periodPolicyId, ct);

        public void AddRange(IEnumerable<Period> periods) => inner.AddRange(periods);

        public Task AddProjectAsync(Project project, CancellationToken ct)
            => inner.AddProjectAsync(project, ct);

        public Task<IReadOnlyList<PeriodStateRef>> GetPeriodStatesAsync(
            int projectId, int? periodKey, CancellationToken ct)
            => inner.GetPeriodStatesAsync(projectId, periodKey, ct);

        public Task<PeriodBounds?> FindPeriodBoundsAsync(long documentId, int periodKey, CancellationToken ct)
            => inner.FindPeriodBoundsAsync(documentId, periodKey, ct);

        public Task<PeriodState?> FindPeriodStateAsync(long documentId, int periodKey, CancellationToken ct)
            => inner.FindPeriodStateAsync(documentId, periodKey, ct);

        public Task<bool> HasReopenedSheetAsync(
            long documentId, IReadOnlyCollection<int> sheetDefIds, int periodKey, CancellationToken ct)
            => inner.HasReopenedSheetAsync(documentId, sheetDefIds, periodKey, ct);

        public Task LockProjectForArchivingAsync(int projectId, CancellationToken ct)
            => inner.LockProjectForArchivingAsync(projectId, ct);

        public Task<bool> IsProjectArchivedOrArchivingAsync(int projectId, CancellationToken ct)
            => inner.IsProjectArchivedOrArchivingAsync(projectId, ct);

        public Task<bool> IsVersionMoveUnfinishedAsync(int projectId, CancellationToken ct)
            => inner.IsVersionMoveUnfinishedAsync(projectId, ct);

        public Task<bool> IsDocumentProjectArchivedOrArchivingAsync(long documentId, CancellationToken ct)
            => inner.IsDocumentProjectArchivedOrArchivingAsync(documentId, ct);

        public Task<PeriodEvaluationState?> FindEvaluationStateAsync(long documentId, int periodKey, CancellationToken ct)
            => inner.FindEvaluationStateAsync(documentId, periodKey, ct);

        public Task<Ecr.Application.Calculations.RecalculationWriteDenial> HoldForRecalculationAsync(
            long documentId, int periodKey, bool allowClosed, CancellationToken ct)
            => inner.HoldForRecalculationAsync(documentId, periodKey, allowClosed, ct);

        public Task<Ecr.Application.Calculations.RecalculationWindowState> FindRecalculationWindowAsync(
            long documentId, CancellationToken ct)
            => inner.FindRecalculationWindowAsync(documentId, ct);

        public Task<Ecr.Application.Calculations.RecalculationWindowState> FindProjectRecalculationWindowAsync(
            int projectId, CancellationToken ct)
            => inner.FindProjectRecalculationWindowAsync(projectId, ct);
    }

    /// <summary>
    /// Справжня транзакція, але <c>SaveChangesAsync</c> завжди падає.
    /// </summary>
    /// <remarks>
    /// ⚠ Саме так відтворюється збій МІЖ двома записами. Транзакцію відкриває
    /// справжній <c>UnitOfWork</c>, тож перевіряється справжній відкат СУБД, а
    /// не поведінка підробки.
    /// </remarks>
    private sealed class FailingUnitOfWork(IUnitOfWork inner) : IUnitOfWork
    {
        /// <summary>Текст, за яким тест упізнає саме внесений збій.</summary>
        public const string Marker = "збій збереження після запису в аудит";

        public Task<int> SaveChangesAsync(CancellationToken ct)
            => throw new InvalidOperationException(Marker);

        public Task<IAsyncDisposable> BeginTransactionAsync(CancellationToken ct)
            => inner.BeginTransactionAsync(ct);

        public Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken ct)
            => inner.ExecuteInTransactionAsync(operation, ct);
    }
}
