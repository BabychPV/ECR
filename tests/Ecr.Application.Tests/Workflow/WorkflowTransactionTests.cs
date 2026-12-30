// tests/Ecr.Application.Tests/Workflow/WorkflowTransactionTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// <c>DAT-06</c>: подання і затвердження — стан і побічні записи ОДНИМ комітом.
/// </summary>
/// <remarks>
/// ⛔ Обидва обробники писали в базу кількома комітами. У <c>Submit</c> їх було
/// три: <c>WorkflowStore.SaveSnapshotAsync</c> кличе <c>SaveChangesAsync</c>
/// сам (йому потрібен <c>IDENTITY</c> зрізу), потім проведення в зріз звітності
/// (✎ P-1124-3: прибрано разом зі зрізами), і аж наприкінці
/// <c>uow.SaveChangesAsync</c>. У <c>Approve</c> транзакції не було зовсім, а
/// <c>AuditWriter</c> поза транзакцією комітить свій <c>INSERT</c> одразу
/// (<c>AuditWriter.CreateCommand</c>).
///
/// ⚠ Доказ у кожному тесті — ЗБІЙ у середині, не успішний прогін: успіх
/// виглядає однаково і з транзакцією, і без неї. Кожному тесту на збій
/// відповідає контрольний тест на успіх — інакше «у базі нічого» було б
/// зеленим і на системі, яка не пише нічого ніколи.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class WorkflowTransactionTests(SqlServerFixture sql)
{
    private const int PeriodKeyValue = 202601;
    private const int UserId = 9;

    /// <summary>
    /// Погоджувач, ІНШИЙ за <see cref="UserId"/> (F-25): та сама людина не
    /// може подати й погодити власний аркуш, тож усі тести цього класу, де
    /// `Approve` йде за `Submit`, мусять використовувати різних користувачів
    /// — інакше `ApproveSheetHandler` тепер законно відмовляє.
    /// </summary>
    private const int ApproverId = 11;

    private const int RoleId = 77;
    private static readonly DateTime Now = new(2026, 4, 1, 6, 0, 0, DateTimeKind.Utc);

    /// <summary>Текст, за яким тести впізнають саме внесений збій.</summary>
    private const string Marker = "збій одразу після побічного запису";

    // ───────────────────────────── Submit ─────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.17")]
    public async Task Збій_після_збереження_зрізу_не_лишає_зрізу_в_базі()
    {
        // ⛔ `SaveSnapshotAsync` комітив зріз сам, тож падіння НАСТУПНОГО кроку
        // лишало в `calc.SubmissionSnapshot` зріз подання, якого не було: аркуш
        // у `wf.ApprovalState` — чернетка, а «доказ того, що пішло
        // регуляторові» — вже є. Розбіжність тиха: обидві таблиці окремо
        // виглядають справними.
        //
        // ⚠ Збій вноситься в `access.CurrentApprovalStepAsync` — перший виклик
        // ПІСЛЯ збереження зрізу (`SubmitSheetHandler:221`). Тобто відтворює
        // рівно те вікно, у якому дефект і жив.
        var world = await ArrangeAsync().ConfigureAwait(true);

        await using var db = CreateContext();
        var access = Access();
        access.CurrentApprovalStepAsync(
                  world.DocumentId, world.SheetDefId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
              .Returns<Task<ApprovalStepView?>>(_ => throw new InvalidOperationException(Marker));

        var handler = Submit(world, db, access);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.HandleAsync(world.DocumentId, world.SheetDefId, PeriodKeyValue, CancellationToken.None))
            .ConfigureAwait(true);

        Assert.Equal(Marker, error.Message);

        // ⛔ Це твердження падає, якщо прибрати `ExecuteInTransactionAsync` із
        // `SubmitSheetHandler`: зріз лишається закоміченим власним
        // `SaveChangesAsync` усередині сховища.
        Assert.Equal(0, await SnapshotsAsync(world.DocumentId).ConfigureAwait(true));

        // ⚠ І аркуш не поданий — інакше «зрізу немає» означало б лише те, що до
        // зрізу не дійшло.
        Assert.NotEqual(DocumentStatus.Submitted, await StatusAsync(world).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.17")]
    public async Task Успішне_подання_лишає_рівно_один_зріз_і_поданий_аркуш()
    {
        // Контроль до тесту вище.
        var world = await ArrangeAsync().ConfigureAwait(true);

        await using var db = CreateContext();
        await Submit(world, db, Access())
            .HandleAsync(world.DocumentId, world.SheetDefId, PeriodKeyValue, CancellationToken.None)
            .ConfigureAwait(true);

        Assert.Equal(1, await SnapshotsAsync(world.DocumentId).ConfigureAwait(true));
        Assert.Equal(DocumentStatus.Submitted, await StatusAsync(world).ConfigureAwait(true));
    }

    /// <summary>
    /// F22 4a: a queue that keeps its jobs outside the database is asked after the commit. The sheet is submitted then, so a queue that does not
    /// answer is not an error of the submission.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F22-4a")]
    public async Task A_queue_that_fails_after_the_commit_does_not_make_the_submission_an_error()
    {
        var world = await ArrangeAsync().ConfigureAwait(true);
        var recalculation = Substitute.For<Ecr.Application.Recalculation.ISubmitRecalculation>();
        recalculation.FindOldYearNumbersAsync(default, default, default, default, default)
            .ReturnsForAnyArgs(new Ecr.Application.Recalculation.OldYearNumbers(new PeriodKey(PeriodKeyValue), []));
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(default!, default, default)
            .ReturnsForAnyArgs(Task.FromException<string>(new InvalidOperationException(Marker)));

        await using var db = CreateContext();
        await Submit(world, db, Access(), recalculation: recalculation, jobs: jobs)
            .HandleAsync(world.DocumentId, world.SheetDefId, PeriodKeyValue, CancellationToken.None)
            .ConfigureAwait(true);

        await jobs.ReceivedWithAnyArgs(1).EnqueueCoalescedAsync<IFormulaRecalculationJob>(default!, default, default);
        Assert.Equal(1, await SnapshotsAsync(world.DocumentId).ConfigureAwait(true));
        Assert.Equal(DocumentStatus.Submitted, await StatusAsync(world).ConfigureAwait(true));
    }

    // ──────────────────────────── Approve ─────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-5.17")]
    public async Task Збій_після_запису_проміжного_підпису_не_лишає_його_в_журналі()
    {
        // ⛔ `ApproveSheetHandler` не відкривав транзакції зовсім, а
        // `IAuditWriter` пише сирим `INSERT` і поза транзакцією комітить його
        // одразу. Тобто `ApprovalStepPassed` лягав у `aud.SecurityEvent` ще до
        // `SaveChangesAsync`, і збій нижче лишав у журналі підпис під кроком,
        // якого не сталося. Проміжні кроки заводять саме заради
        // відповідальності — журнал, що розходиться зі станом, її підробляє.
        //
        // ⚠ Збій вноситься в `IUnitOfWork.SaveChangesAsync` — перший виклик ПІСЛЯ запису в аудит
        // (✎ P-1124-3: доти — у проведення стану в зрізи звітності, яке прибрано разом зі зрізами).
        // Транзакцію відкриває справжній `UnitOfWork`, тож відкат іде тим самим шляхом, що в застосунку.
        var world = await ArrangeAsync(submitted: true).ConfigureAwait(true);

        await using var db = CreateContext();
        var handler = Approve(world, db, new FailingSaveUnitOfWork(new UnitOfWork(db)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.HandleAsync(
                world.DocumentId, world.SheetDefId, PeriodKeyValue, approved: true, reason: null,
                CancellationToken.None))
            .ConfigureAwait(true);

        Assert.Equal(Marker, error.Message);

        // ⛔ Це твердження падає, якщо прибрати `ExecuteInTransactionAsync` із
        // `ApproveSheetHandler`.
        Assert.Equal(0, await SecurityEventsAsync(world.DocumentId).ConfigureAwait(true));

        // ⚠ І стан аркуша не зрушив: підпис і стан або разом, або ніяк.
        Assert.Equal(DocumentStatus.Submitted, await StatusAsync(world).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-5.17")]
    public async Task Успішне_затвердження_лишає_рівно_один_проміжний_підпис()
    {
        // Контроль до тесту вище.
        var world = await ArrangeAsync(submitted: true).ConfigureAwait(true);

        await using var db = CreateContext();

        await Approve(world, db)
            .HandleAsync(
                world.DocumentId, world.SheetDefId, PeriodKeyValue, approved: true, reason: null,
                CancellationToken.None)
            .ConfigureAwait(true);

        Assert.Equal(1, await SecurityEventsAsync(world.DocumentId).ConfigureAwait(true));
    }

    // ────────────────────────────── збірка ────────────────────────────

    private SubmitSheetHandler Submit(
        World world, EcrDbContext db, IAccessDecisionService access, ISheetEditGate? gate = null,
        SheetWorkflowNotifier? notifier = null,
        IDocumentStore? documents = null, ISourceMonthApprovalGate? sourceMonthGate = null,
        ISourceCascadePendingGate? cascadeGate = null, Ecr.Application.Recalculation.ISubmitRecalculation? recalculation = null,
        IBackgroundJobScheduler? jobs = null)
    {
        var cells = Substitute.For<ICellStore>();
        cells.ReadSliceAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
             .Returns(new List<CellRecord>());

        var rows = Substitute.For<IRowStore>();
        rows.GetOrphanedRowIdsAsync(world.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<long>>([]);
        rows.GetTableInstancesAsync(world.DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<TableInstanceRef>>(
                [new TableInstanceRef(
                    TableInstanceId: 1, DocumentId: world.DocumentId, TableDefId: 1,
                    TemplateVersionId: world.TemplateVersionId, PeriodKey: PeriodKeyValue)]);
        rows.GetRowIdsAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, long>());

        if (documents is null)
        {
            documents = Substitute.For<IDocumentStore>();
            documents.HasSheetAsync(world.DocumentId, world.SheetDefId, Arg.Any<CancellationToken>())
                     .Returns(true);
            documents.FindProjectIdAsync(world.DocumentId, Arg.Any<CancellationToken>())
                     .Returns(world.ProjectId);
        }

        // ⚠ AN-36b: подання звіряє аркуш із версією під блокуванням структури —
        // знімок мусить містити аркуш світу (таблиць у нього тут немає).
        var sheetDef = new SheetDef(
            world.TemplateVersionId, EcrCode.Create("WFTX"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Sheet" }), 1);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(sheetDef, world.SheetDefId);

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(world.TemplateVersionId, Arg.Any<CancellationToken>())
                .Returns(new TemplateVersionSnapshot(
                    world.TemplateVersionId, PresentationRevision: 1, Sheets: [sheetDef],
                    ColumnsById: new Dictionary<int, ColumnDef>(),
                    RowsByKey: new Dictionary<(int, string), RowDef>()));

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        // ⚠ Предмет цього класу — межа коміту (`DAT-06`), не F-05: жодного
        // прогону розрахунку методологій тут немає, тож свіжість завжди
        // «числа актуальні» (`CalculatedAt = null` → `IsStale = false`).
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(null, null));

        return new SubmitSheetHandler(
            cells, rows, new WorkflowStore(db), documents, metadata, access,
            new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
            headers,
            new UnitOfWork(db), User(), new TestClock(Now), gate ?? new SheetEditGate(db),
            recalculation ?? NSubstitute.Substitute.For<Ecr.Application.Recalculation.ISubmitRecalculation>(),
            methodologies,
            NSubstitute.Substitute.For<ITemplateVersionStore>(),
            NSubstitute.Substitute.For<IRegistryStore>(),
            new AuditWriter(db),
            notifier,
            sourceMonthGate: sourceMonthGate,
            cascadeGate: cascadeGate,
            jobs: jobs);
    }

    private ApproveSheetHandler Approve(World world, EcrDbContext db, IUnitOfWork? uow = null)
    {
        var documents = Substitute.For<IDocumentStore>();
        documents.FindProjectIdAsync(world.DocumentId, Arg.Any<CancellationToken>())
                 .Returns(world.ProjectId);

        return new ApproveSheetHandler(
            new WorkflowStore(db), Access(),
            uow ?? new UnitOfWork(db), Approver(), new TestClock(Now), new AuditWriter(db), documents);
    }

    /// <summary>
    /// Справжня транзакція, але збереження всередині неї падає з <see cref="Marker"/> — збій ПІСЛЯ побічних
    /// записів (аудит), тобто рівно те вікно, яке має закрити транзакція.
    /// </summary>
    private sealed class FailingSaveUnitOfWork(IUnitOfWork inner) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken ct) => throw new InvalidOperationException(Marker);

        public Task<IAsyncDisposable> BeginTransactionAsync(CancellationToken ct) => inner.BeginTransactionAsync(ct);

        public Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken ct)
            => inner.ExecuteInTransactionAsync(operation, ct);
    }

    /// <summary>Дозволяє все і повертає маршрут із ДВОХ кроків.</summary>
    /// <remarks>
    /// ⚠ Саме два: аудит проміжного підпису пишеться лише тоді, коли крок НЕ
    /// останній (<c>step is { NextStepId: not null }</c>). З одноетапним
    /// маршрутом запису в журнал не було б узагалі — і тест на його відкат
    /// лишався б зеленим ні про що.
    /// </remarks>
    private static IAccessDecisionService Access()
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.AnswerBatchesOneByOne();

        // ⚠ Будь-який `userId`, а не лише `UserId`: `Approve()` тепер кличе
        // цей самий фабричний метод із `Approver()` (F-25), і профіль мусить
        // будуватися для того користувача, що насправді викликає, а не для
        // жорстко зашитого `UserId`.
        access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
              .Returns(call => new AccessBuilder { UserId = call.Arg<int>() }.Permission("Document.View").Build());

        // S2 / B-08: обробники робочого процесу першою питають видимість
        // документа; тут документ видимий — предмет тесту транзакції, а не прав.
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CanSubmitAsync(
                  Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<PeriodKey>(),
                  Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CanApproveAsync(
                  Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<PeriodKey>(),
                  Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CurrentApprovalStepAsync(
                  Arg.Any<long>(), Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
              .Returns(new ApprovalStepView(StepId: 1, Ordinal: 1, RoleId: RoleId, NextStepId: 2, TotalSteps: 2));

        return access;
    }

    private static ICurrentUser User()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return user;
    }

    /// <summary>Погоджувач для тестів `Approve` (F-25) — див. <see cref="ApproverId"/>.</summary>
    private static ICurrentUser Approver()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(ApproverId);
        return user;
    }

    // ────────────────────────────── перевірки ─────────────────────────

    private async Task<int> SnapshotsAsync(long documentId)
    {
        await using var db = CreateContext();
        return await db.SubmissionSnapshots.AsNoTracking()
                       .CountAsync(s => s.DocumentId == documentId).ConfigureAwait(false);
    }

    private async Task<DocumentStatus> StatusAsync(World world)
    {
        await using var db = CreateContext();
        var state = await db.ApprovalStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.DocumentId == world.DocumentId
                                      && s.SheetDefId == world.SheetDefId
                                      && s.PeriodKey == PeriodKeyValue)
            .ConfigureAwait(false);

        return state?.Status ?? DocumentStatus.Draft;
    }

    /// <summary>Скільки проміжних підписів по цьому документу лежить у журналі.</summary>
    private async Task<int> SecurityEventsAsync(long documentId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM aud.SecurityEvent "
            + "WHERE EventType = N'ApprovalStepPassed' AND DetailsJson LIKE @pattern;";

        // ⚠ Документ у кожного прогону свій (IDENTITY), тож шаблон адресує саме
        // цей тест і не бачить сусідніх: база одна на всю збірку.
        command.Parameters.AddWithValue(
            "@pattern",
            $"%\"documentId\":{documentId.ToString(System.Globalization.CultureInfo.InvariantCulture)}%");

        return (int)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    // ────────────────────────────── підготовка ────────────────────────

    private async Task<World> ArrangeAsync(bool submitted = false)
    {
        await using var db = CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..10];

        var template = new Template(
            EcrCode.Create($"T{tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Workflow tx" }),
            createdByUserId: 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new TemplateVersion(template.Id, "1.0.0.0", createdByUserId: 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var sheet = new SheetDef(
            version.Id, EcrCode.Create($"S{tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Sheet" }), 1);
        db.SheetDefs.Add(sheet);

        var project = new Project(
            EcrCode.Create($"P{tag}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Workflow tx" }),
            new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            templateVersionId: version.Id, PeriodKind.Monthly, periodPolicyId: 1, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var period = new Period(
            project.Id, new PeriodKey(PeriodKeyValue), 1,
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
        period.RecomputeBoundaries(ProjectBuilder.Policy(), ProjectBuilder.Zone());
        period.AdvanceTo(PeriodState.Open, Now);
        db.Periods.Add(period);

        var document = new Document(project.Id, $"DOC-{Guid.NewGuid():N}"[..20], 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync().ConfigureAwait(false);

        if (submitted)
        {
            var state = new ApprovalState(document.Id, sheet.Id, PeriodKeyValue);
            state.Submit(UserId, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return new World(project.Id, version.Id, document.Id, sheet.Id);
    }

    private EcrDbContext CreateContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.CommandTimeout(30))
            .Options);

    private sealed record World(int ProjectId, int TemplateVersionId, long DocumentId, int SheetDefId);
}
