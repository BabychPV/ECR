// tests/Ecr.Infrastructure.Tests/Persistence/PermitRuntimeRowsTests.Refresh.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// «Оновити з дозволу» (Permits, PM-10): обробник над справжніми правами й базою - додає рядки, не видаляє зниклі,
/// відхиляє закритий період і поданий аркуш тією самою відмовою, що й додавання рядка.
/// </summary>
public sealed partial class PermitRuntimeRowsTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Обробник_оновлення_додає_рядки_повідомляє_про_зниклі_і_ставить_перерахунок()
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var profile = await OpenPeriodProfileAsync(scene);
        await scene.H.SeedPermitAsync(Type, $"N3{_tag}", "Site A", new DateOnly(2026, 1, 15), null, true, ("NEW1", 1m, null), ("NEW2", 2m, "x"));
        var jobs = Jobs();

        var result = await HandleAsync(scene, profile, jobs);

        Assert.Equal(2, result.Added);
        Assert.Equal(3, result.RemovedFromPermit.Count);
        Assert.Equal(5, (await scene.RowsAsync()).Count);
        await jobs.Received(1).EnqueueCoalescedAsync<IFormulaRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());

        // Невідомий код прив'язки - 404.
        await using var db = scene.NewContext();
        await Assert.ThrowsAsync<NotFoundException>(
            () => NewHandler(db, Jobs()).HandleAsync(scene.DocumentId, "NOPE", January.Value, profile, default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Refresh_refuses_an_approved_sheet_and_a_closed_period_and_changes_nothing()
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var profile = await OpenPeriodProfileAsync(scene);
        await scene.H.SeedPermitAsync(Type, $"N3{_tag}", "Site A", new DateOnly(2026, 1, 15), null, true, ("NEW1", 1m, null));

        // Approved.
        await using (var db = scene.NewContext())
        {
            var state = new ApprovalState(scene.DocumentId, scene.Sheet.Doc.SheetDefId, January.Value);
            state.Submit(profile.UserId, Now);
            state.Approve(profile.UserId, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var approved = await Assert.ThrowsAsync<AccessDeniedException>(() => HandleAsync(scene, profile, Jobs()));
        Assert.Equal("ECR-ACCS-0403", approved.ErrorCode);
        Assert.Equal("err.ECR-ACCS-0403.addRowDenied", approved.Details!["messageKey"]);
        Assert.Equal(nameof(EditDenyReason.DocumentApproved), approved.Details["reason"]?.ToString());

        // Закрито.
        await using (var db = scene.NewContext())
        {
            await db.ApprovalStates.Where(s => s.DocumentId == scene.DocumentId).ExecuteDeleteAsync();
            var period = await db.Periods.FirstAsync(p => p.ProjectId == scene.ProjectId && p.PeriodKeyValue == January.Value);
            period.AdvanceTo(PeriodState.Grace, Now);
            period.TransitionTo(PeriodState.Closed, Now);
            await db.SaveChangesAsync();
        }

        var closed = await Assert.ThrowsAsync<AccessDeniedException>(() => HandleAsync(scene, profile, Jobs()));
        Assert.Equal(nameof(EditDenyReason.PeriodClosed), closed.Details!["reason"]?.ToString());

        // Рядки з дозволу створені при заведенні екземпляра (3), нічого не додано.
        Assert.Equal(3, (await scene.RowsAsync()).Count);
    }

    /// <summary>
    /// fx-submitted-sheet-source-data (owner, 21.12): the values of a permit are source data too, so the refresh writes them into the
    /// rows of a submitted sheet, asks for the recalculation and leaves the sheet submitted. A new row of the permit waits, and the
    /// person who clicked is told so.
    /// </summary>
    /// <param name="newRow">The permit in force has a row the sheet doesn't have; otherwise only a limit is different.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-submitted-sheet-source-data")]
    public async Task Refresh_writes_into_a_submitted_sheet_which_stays_submitted(bool newRow)
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var profile = await OpenPeriodProfileAsync(scene);
        if (newRow)
        {
            await scene.H.SeedPermitAsync(Type, $"N3{_tag}", "Site A", new DateOnly(2026, 1, 15), null, true, ("NEW1", 1m, null));
        }
        else
        {
            await SetPermitLimitAsync(scene, scene.Permit.RowEntryIds[0], 99m);
        }

        await using (var db = scene.NewContext())
        {
            var state = new ApprovalState(scene.DocumentId, scene.Sheet.Doc.SheetDefId, January.Value);
            state.Submit(profile.UserId, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var jobs = Jobs();
        var result = await HandleAsync(scene, profile, jobs);

        Assert.Equal((0, newRow ? 0 : 1), (result.Added, result.Updated));
        Assert.Equal(3, (await scene.RowsAsync()).Count);
        Assert.Equal(newRow, result.Warnings.Any(w => w.Code.EndsWith("sheetLocked", StringComparison.Ordinal)));
        await jobs.Received(newRow ? 0 : 1).EnqueueCoalescedAsync<IFormulaRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        await using var check = scene.NewContext();
        Assert.Equal(
            DocumentStatus.Submitted,
            (await check.ApprovalStates.AsNoTracking().SingleAsync(s => s.DocumentId == scene.DocumentId)).Status);

        // The history names the person who clicked and says that the values are the permit's.
        if (newRow)
        {
            Assert.Empty(await check.ApprovalEvents.AsNoTracking().Where(e => e.DocumentId == scene.DocumentId).ToListAsync());
            return;
        }

        var note = await check.ApprovalEvents.AsNoTracking().SingleAsync(e => e.DocumentId == scene.DocumentId);
        Assert.Equal(ApprovalAction.SourceRefreshed, note.Action);
        Assert.Equal(profile.UserId, note.ByUserId);
        Assert.Equal("permitCells=1", note.Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Обробник_оновлення_без_Registry_View_відмовляє_до_будь_якого_запису_і_не_видає_даних_дозволу()
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var withRight = await OpenPeriodProfileAsync(scene);
        await scene.H.SeedPermitAsync(Type, $"N3{_tag}", "Site A", new DateOnly(2026, 1, 15), null, true, ("NEW1", 1m, null));

        // Той самий запис у проєкт, але без права читати реєстри дозволів.
        var noRegistry = new AccessBuilder { UserId = withRight.UserId }
            .Grant(ResourceKind.Project, scene.ProjectId, GrantLevel.Write)
            .Permission("Document.View") // PT-8: оновлення з дозволу — запис у документ; предмет тесту — Registry.View
            .Build();
        var jobs = Jobs();

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => HandleAsync(scene, noRegistry, jobs));

        Assert.Equal(("ECR-AUTH-0403", "Registry.View"), (denied.ErrorCode, denied.Details!["permission"]?.ToString()));
        Assert.DoesNotContain($"N3{_tag}", denied.Message, StringComparison.Ordinal);
        Assert.Equal(3, (await scene.RowsAsync()).Count);
        await jobs.DidNotReceive().EnqueueCoalescedAsync<IFormulaRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());

        // З правом - рядок додається (контроль, що відмова саме про реєстр, а не про проєкт).
        Assert.Equal(1, (await HandleAsync(scene, withRight, Jobs())).Added);
    }

    private async Task<PermitRefreshResultDto> HandleAsync(
        Scene scene, AccessProfile profile, IBackgroundJobScheduler jobs, Func<Task>? afterDecision = null)
    {
        await using var db = scene.NewContext();
        return await NewHandler(db, jobs, afterDecision)
            .HandleAsync(scene.DocumentId, $"B{_tag}", January.Value, profile, default);
    }

    /// <remarks>
    /// ✎ B75 (F13): оновлення з дозволу, що зачіпає чужі заблоковані рядки, — одна відмова RowLocked із переліком УСІХ
    /// таких рядків, нічого не записано; те саме, коли блокування закомічено між рішенням і замком аркуша. Мутації:
    /// прибрати перелік у рішенні (`lockedKeys`) — червоніє перша частина; прибрати перевірку під замком у
    /// `RefreshUnderLockAsync` — друга.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B75")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Обробник_оновлення_з_чужими_заблокованими_рядками_відмовляє_з_переліком(bool betweenDecisionAndLock)
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var profile = await OpenPeriodProfileAsync(scene);
        await scene.H.SeedPermitAsync(Type, $"N3{_tag}", "Site A", new DateOnly(2026, 1, 15), null, true, ("NEW1", 1m, null));
        var keys = (await scene.RowsAsync()).Select(r => r.RowKey).Take(2).ToList();

        async Task LockRowsAsync()
        {
            await using var db = scene.NewContext();
            var locker = new User($"rlp_{Guid.NewGuid():N}"[..20], "B75 locker", AuthProvider.Local);
            locker.SetPassword("not-a-real-hash");
            db.Users.Add(locker);
            await db.SaveChangesAsync();
            var tableCode = await db.TableDefs.Where(t => t.Id == scene.Sheet.Doc.TableDefId).Select(t => t.Code).SingleAsync();
            foreach (var key in keys)
            {
                db.RowLocks.Add(RowLock.Create(
                    scene.DocumentId, January.Value, null, scene.Sheet.Doc.SheetCode, tableCode, key,
                    Now.AddDays(-1), Now.AddDays(5), locker.Id, "permit", Now.AddDays(-2)));
            }

            await db.SaveChangesAsync();
        }

        if (!betweenDecisionAndLock)
        {
            await LockRowsAsync();
        }

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => HandleAsync(scene, profile, Jobs(), betweenDecisionAndLock ? LockRowsAsync : null));

        Assert.Equal(nameof(EditDenyReason.RowLocked), denied.Details!["reason"]?.ToString());
        Assert.All(keys, k => Assert.Contains(k, denied.Details["rowKeys"]?.ToString(), StringComparison.Ordinal));
        Assert.Equal(3, (await scene.RowsAsync()).Count);
    }

    /// <summary>
    /// A year sheet with February approved, refreshed from January: the shared values of a row that was there when February
    /// was approved stay, with a warning; the new row of the permit is added with its values. The approval may come before
    /// the refresh or between its decision and its locks. Controls: February not approved, and a row added after the approval.
    /// </summary>
    /// <param name="when">When February is approved: before, between the decision and the locks, never, or before the rows were added.</param>
    /// <param name="kept">The limit of the existing row stays as it was.</param>
    /// <param name="onReader">The approved February is of another sheet, whose formula reads the limit.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    [InlineData("before", true, false)]
    [InlineData("between", true, false)]
    [InlineData("never", false, false)]
    [InlineData("beforeRows", false, false)]
    [InlineData("before", true, true)]
    [InlineData("between", true, true)]
    [InlineData("never", false, true)]
    [InlineData("beforeRows", false, true)]
    public async Task Refresh_keeps_the_shared_values_of_an_approved_month(string when, bool kept, bool onReader)
    {
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var profile = await OpenPeriodProfileAsync(scene);
        var limitColumn = scene.Sheet.Doc.ColumnDefIds[1];
        var row = (await scene.RowsAsync()).Single(r => r.RowKey == $"P{scene.Permit.RowEntryIds[0]}");
        await using (var db = scene.NewContext())
        {
            await db.TableDefs.Where(t => t.Id == scene.Sheet.Doc.TableDefId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns));
            var february = new Period(scene.ProjectId, new PeriodKey(202602), 2, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28));
            february.AdvanceTo(PeriodState.Open, Now);
            db.Periods.Add(february);
            await db.SaveChangesAsync();
        }

        var approvedSheet = onReader ? await AddReaderSheetAsync(scene, limitColumn) : scene.Sheet.Doc.SheetDefId;
        if (when == "beforeRows")
        {
            await scene.ExecuteAsync(
                "INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, "
                + "ChangedByUserId, Origin) VALUES "
                + $"('{Now.AddHours(1):yyyy-MM-ddTHH:mm:ss}', {scene.DocumentId}, {January.Value}, {await scene.InstanceIdAsync()}, "
                + $"{scene.Sheet.Doc.TableDefId}, {row.Id}, N'{row.RowKey}', {(byte)RowChangeAction.Added}, {profile.UserId}, N'Permit')");
        }

        async Task ApproveAsync()
        {
            await using var db = scene.NewContext();
            var state = new ApprovalState(scene.DocumentId, approvedSheet, 202602);
            state.Submit(profile.UserId, Now);
            state.Approve(profile.UserId, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        if (when is "before" or "beforeRows")
        {
            await ApproveAsync();
        }

        await SetPermitLimitAsync(scene, scene.Permit.RowEntryIds[0], 99m);
        var result = await HandleAsync(scene, profile, Jobs(), when == "between" ? ApproveAsync : null);

        Assert.Equal(kept ? 12.5m : 99m, (await scene.CellsAsync(row.Id))[limitColumn].Number);
        Assert.Equal(kept ? 0 : 1, result.Updated);
        var warning = result.Warnings.SingleOrDefault(w => w.Code.EndsWith("approvedMonths", StringComparison.Ordinal));
        Assert.Equal(kept, warning is not null);
        if (warning is not null)
        {
            // How many cells, which months and on which sheet (by its name): without them nobody knows what to return for editing.
            await using var db = scene.NewContext();
            var sheetName = await db.SheetDefs.Where(s => s.Id == approvedSheet).Select(s => s.NameL10n).SingleAsync();
            Assert.Equal(("1", $"{sheetName.Get("en")}: 02.2026"), (warning.Args?["count"], warning.Args?["months"]));
        }
    }

    /// <summary>
    /// A refresh of a later month takes the locks of the sheet from the first month up, as a save and «Add row» do. Taking
    /// its own month first would let the two wait for each other.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    public async Task Refresh_of_a_later_month_takes_the_locks_of_the_year_in_the_order_of_the_months()
    {
        var february = new PeriodKey(202602);
        var scene = await ArrangeAsync();
        await using var _ = scene.H;
        var profile = await OpenPeriodProfileAsync(scene);
        await using (var db = scene.NewContext())
        {
            await db.TableDefs.Where(t => t.Id == scene.Sheet.Doc.TableDefId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns));
            var period = new Period(scene.ProjectId, february, 2, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28));
            period.AdvanceTo(PeriodState.Open, Now);
            db.Periods.Add(period);
            await db.SaveChangesAsync();
            await NewStore(db, permits: true).EnsureTableInstancesAsync(scene.DocumentId, february, default);
        }

        var months = new List<int>();
        await using var handlerDb = scene.NewContext();
        await NewHandler(handlerDb, Jobs(), gate: SheetLockOrder.Wrap(new SheetEditGate(handlerDb), months))
            .HandleAsync(scene.DocumentId, $"B{_tag}", february.Value, profile, default);

        Assert.Equal([January.Value, february.Value], months.Distinct());
        Assert.Equal(months.Order(), months);
    }

    /// <summary>Another sheet of the same version, in the document, with a formula that reads <paramref name="columnDefId"/>.</summary>
    private static async Task<int> AddReaderSheetAsync(Scene scene, int columnDefId)
    {
        await using var db = scene.NewContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var sheet = new SheetDef(scene.Sheet.Doc.TemplateVersionId, EcrCode.Create($"RS{tag}"), PermitHarness.Text("Reader sheet"), 9);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        db.DocumentSheets.Add(new DocumentSheet(scene.DocumentId, sheet.Id));
        var table = new TableDef(
            sheet.Id, EcrCode.Create($"RT{tag}"), PermitHarness.Text("Reader table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(table.Id, EcrCode.Create($"RC{tag}"), PermitHarness.Text("Reader"), 1, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, "0", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, scene.Sheet.Doc.TableDefId, rowKey: null, columnDefId, filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync();
        return sheet.Id;
    }

    private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

    private static IBackgroundJobScheduler Jobs()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnlistsInCallerTransaction.Returns(false);
        jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns("job-1");
        return jobs;
    }

    private RefreshPermitBindingHandler NewHandler(
        EcrDbContext db, IBackgroundJobScheduler jobs, Func<Task>? afterDecision = null, ISheetEditGate? gate = null, IRecalcOutbox? outbox = null)
    {
        var clock = new TestClock(Now);
        var memory = new MemoryCache(new MemoryCacheOptions());
        var serviceDb = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var access = new AccessDecisionService(
            serviceDb, new MetadataCache(memory, serviceDb), new AccessProfileCache(memory), clock,
            Substitute.For<ICurrentUser>(), new WorkflowStore(serviceDb),
            new MonthColumnRouter(serviceDb, new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [MonthColumnRouter.EnabledKey] = "true" }).Build()));

        IAccessDecisionService decided = afterDecision is null ? access : AfterRowDecision.Wrap(access, afterDecision);

        object[] services =
        [
            NewStore(db, permits: true), new DocumentStore(db), new PermitBindingStore(db), new PeriodStore(db), NewService(db),
            new PermitTypeStore(db), new MetadataCache(memory, db), decided, new UnitOfWork(db), clock, gate ?? new SheetEditGate(db), jobs,
            new EditAssignmentStore(db), new RowLockStore(db), new WorkflowStore(db),
        ];

        // The outbox only where the container gives it; the other tests are the handler without one.
        return outbox is null
            ? ActivatorUtilities.CreateInstance<RefreshPermitBindingHandler>(NoServices, services)
            : ActivatorUtilities.CreateInstance<RefreshPermitBindingHandler>(
                new ServiceCollection().AddSingleton(outbox).BuildServiceProvider(), services);
    }

    /// <summary>Користувач із записом у проєкт; період відкрито, а рядки з дозволу вже заведені відкриттям документа.</summary>
    private async Task<AccessProfile> OpenPeriodProfileAsync(Scene scene, params int[] hiddenSheets)
    {
        await using (var db = scene.NewContext())
        {
            await NewStore(db, permits: true).EnsureTableInstancesAsync(scene.DocumentId, January, default);
        }

        await using var setup = scene.NewContext();
        var period = await setup.Periods.FirstAsync(p => p.ProjectId == scene.ProjectId && p.PeriodKeyValue == January.Value);
        period.AdvanceTo(PeriodState.Open, Now);
        var user = new User($"pm10_{Guid.NewGuid():N}"[..20], "PM-10 refresh test user", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        setup.Users.Add(user);
        await setup.SaveChangesAsync();

        var access = new AccessBuilder { UserId = user.Id };
        foreach (var sheetDefId in hiddenSheets)
        {
            access.Deny(ResourceKind.Sheet, sheetDefId);
        }

        return access
            .Grant(ResourceKind.Project, scene.ProjectId, GrantLevel.Write)
            .Permission("Registry.View")
            .Permission("Document.View") // PT-8: оновлення з дозволу — запис у документ
            .Build();
    }
}

/// <summary>
/// ✎ B75: декоратор служби доступу — усе пересилає справжній, а після <c>CanCreateRowsAsync</c> виконує втручання (точка
/// перемикання «між рішенням і замком»).
/// </summary>
public class AfterRowDecision : System.Reflection.DispatchProxy
{
    private IAccessDecisionService _inner = null!;
    private Func<Task> _hook = null!;

    /// <summary>Обгортає службу.</summary>
    public static IAccessDecisionService Wrap(IAccessDecisionService inner, Func<Task> hook)
    {
        var proxy = Create<IAccessDecisionService, AfterRowDecision>();
        var self = (AfterRowDecision)(object)proxy;
        self._inner = inner;
        self._hook = hook;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var result = targetMethod.Invoke(_inner, args);
        return targetMethod.Name == nameof(IAccessDecisionService.CanCreateRowsAsync)
            && result is Task<IReadOnlyDictionary<string, NewRowAccess>> decisions
                ? ThenAsync(decisions)
                : result;
    }

    private async Task<IReadOnlyDictionary<string, NewRowAccess>> ThenAsync(Task<IReadOnlyDictionary<string, NewRowAccess>> decisions)
    {
        var found = await decisions.ConfigureAwait(false);
        await _hook().ConfigureAwait(false);
        return found;
    }
}

/// <summary>Writes down the month of every sheet lock, in the order the locks are taken.</summary>
public class SheetLockOrder : System.Reflection.DispatchProxy
{
    private ISheetEditGate _inner = null!;
    private List<int> _months = null!;

    /// <summary>Wraps the gate.</summary>
    public static ISheetEditGate Wrap(ISheetEditGate inner, List<int> months)
    {
        var proxy = Create<ISheetEditGate, SheetLockOrder>();
        var self = (SheetLockOrder)(object)proxy;
        self._inner = inner;
        self._months = months;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (args?.OfType<PeriodKey>().FirstOrDefault() is { Value: > 0 } period)
        {
            _months.Add(period.Value);
        }

        return targetMethod.Invoke(_inner, args);
    }
}
