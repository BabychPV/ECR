using Ecr.Application.Common;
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
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// ✎ B79: правило залежних затверджених місяців у <c>AccessDecisionService</c> на справжній базі — межі правила, яких
/// не видно через HTTP: колір і очищення, комірки нового рядка, інтеграція й симуляція, копії аркуша, жива формула,
/// тотожність шляхів (пакет, зріз, поштучний).
/// </summary>
/// <remarks>
/// ⛔ Безпека запису. МУТАЦІЇ (локально, не комітити): (1) у <c>Decide</c> прибрати <c>!ignoreColumnFlags</c> — червоніє
/// «Колір_і_очищення…»; (2) прибрати <c>!newRow</c> — червоніє «Комірки_нового_рядка…»; (3) у запиті
/// <c>DependentsAsync</c> прибрати <c>!formula.IsDeleted</c> — червоніє «Видалена_формула…»; (4) у <c>Decide</c> не
/// ставити <c>DependentInput</c> — червоніє «Дозволене_рішення_несе…»; (5) <c>ApprovedMonths</c> рахувати порожнім —
/// червоніють «Пакет_зріз_і_поштучний…», «Стан_копії…».
/// </remarks>
[Collection("SqlServer")]
public sealed class DependentMonthsAccessDecisionTests(SqlServerFixture sql) : IDisposable
{
    private const int Year = 2099;
    private const int View = 209910;
    private const int Jan = 209901;

    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    public void Dispose() => _memory.Dispose();

    private sealed record World(TestDocumentBuilder Builder, TestDocument Doc, int UserId, int FormulaId)
    {
        public int Fuel => Doc.ColumnDefIds[1];

        public int Free => Doc.ColumnDefIds[2];

        public CellAddress Cell(int column, int row = 0) => new(Doc.PeriodKey, Doc.RowIds[row], column);
    }

    private AccessDecisionService Service(EcrDbContext db, bool yearLayout = false)
    {
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.IsYearVersion(Arg.Any<int>()).Returns(yearLayout);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "true" })
            .Build();

        return new AccessDecisionService(
            db,
            new MetadataCache(_memory, db),
            new AccessProfileCache(_memory),
            new TestClock(Now),
            Substitute.For<ICurrentUser>(),
            new WorkflowStore(db),
            new MonthColumnRouter(db, configuration, layouts));
    }

    private static AccessProfile Writer(World w)
        => new AccessBuilder { UserId = w.UserId }.Grant(ResourceKind.Project, w.Doc.ProjectId, GrantLevel.Write).Build();

    private async Task<IReadOnlyDictionary<CellAddress, EditDecision>> BatchAsync(
        World w, AccessProfile profile, params CellAddress[] addresses)
    {
        await using var db = w.Builder.CreateContext();
        return await Service(db).CanEditCellsAsync(
            profile, w.Doc.TableInstanceId, w.Doc.PeriodKey, addresses, CancellationToken.None);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Пакет_зріз_і_поштучний_шлях_однаково_відхиляють_стовпець_із_залежними_а_сусідній_ні()
    {
        var w = await ArrangeAsync();
        await StateAsync(w, Jan, DocumentStatus.Approved);
        var writer = Writer(w);

        var batch = await BatchAsync(w, writer, w.Cell(w.Fuel), w.Cell(w.Free), w.Cell(w.Fuel, row: 1));
        await using var db = w.Builder.CreateContext();
        var service = Service(db);
        var slice = await service.CanEditSliceAsync(writer, w.Doc.TableInstanceId, CancellationToken.None);
        var single = await service.CanEditCellAsync(writer, w.Doc.DocumentId, w.Cell(w.Fuel), CancellationToken.None);

        foreach (var decision in new[] { batch[w.Cell(w.Fuel)], batch[w.Cell(w.Fuel, row: 1)], slice[w.Cell(w.Fuel)], slice[w.Cell(w.Fuel, row: 1)], single })
        {
            Assert.Equal(EditDenyReason.DependentMonthsLocked, decision.Reason);
            Assert.Equal(new[] { Jan }, decision.BlockingMonths);
        }

        // fx-shared-value-edit-in-approved-month (changed decision): the neighbour shared column nothing reads is refused
        // too once a month is approved; a month column of an open month is still written.
        Assert.Equal(EditDenyReason.DependentMonthsLocked, batch[w.Cell(w.Free)].Reason);
        Assert.Equal(EditDenyReason.DependentMonthsLocked, slice[w.Cell(w.Free)].Reason);
        Assert.Equal(new[] { Jan }, batch[w.Cell(w.Free)].BlockingMonths);
        Assert.True(slice[w.Cell(w.Doc.MonthColumnDefIds[9])].IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Дозволене_рішення_несе_ознаку_стовпця_із_залежними_для_повторної_перевірки_під_замком()
    {
        var w = await ArrangeAsync();
        await StateAsync(w, Jan, DocumentStatus.Submitted);

        var decisions = await BatchAsync(w, Writer(w), w.Cell(w.Fuel), w.Cell(w.Free));

        Assert.True(decisions[w.Cell(w.Fuel)].IsAllowed);
        Assert.True(decisions[w.Cell(w.Fuel)].DependentInput);
        Assert.Contains(Jan, decisions[w.Cell(w.Fuel)].AnnualPeriods!);
        Assert.Null(decisions[w.Cell(w.Fuel)].BlockingMonths);
        Assert.True(decisions[w.Cell(w.Free)].IsAllowed);
        Assert.False(decisions[w.Cell(w.Free)].DependentInput);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Колір_і_очищення_комірки_правило_залежних_місяців_не_чіпає()
    {
        var w = await ArrangeAsync();
        await StateAsync(w, Jan, DocumentStatus.Approved);
        var writer = Writer(w);

        await using var db = w.Builder.CreateContext();
        var service = Service(db);
        var edit = await service.CanEditCellsAsync(
            writer, w.Doc.TableInstanceId, w.Doc.PeriodKey, [w.Cell(w.Fuel)], CancellationToken.None);
        var clear = await service.CanClearCellsAsync(
            writer, w.Doc.TableInstanceId, w.Doc.PeriodKey, [w.Cell(w.Fuel)], CancellationToken.None);
        var style = await service.CanStyleSliceAsync(writer, w.Doc.TableInstanceId, CancellationToken.None);

        Assert.Equal(EditDenyReason.DependentMonthsLocked, edit[w.Cell(w.Fuel)].Reason);
        Assert.True(clear[w.Cell(w.Fuel)].IsAllowed);
        Assert.False(clear[w.Cell(w.Fuel)].DependentInput);
        Assert.True(style[w.Cell(w.Fuel)].IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Комірки_нового_рядка_лишаються_на_річному_агрегаті()
    {
        var w = await ArrangeAsync();
        await StateAsync(w, Jan, DocumentStatus.Approved);

        await using var db = w.Builder.CreateContext();
        var created = await Service(db).CanCreateRowsAsync(
            Writer(w), w.Doc.TableInstanceId, ["B79_NEW"], CancellationToken.None);

        Assert.True(created["B79_NEW"].Row.IsAllowed);
        Assert.True(created["B79_NEW"].Columns[w.Fuel].IsAllowed);
        Assert.False(created["B79_NEW"].Columns[w.Fuel].DependentInput);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Integration_keeps_the_rule_of_an_approved_month_and_a_simulation_sees_SimulationReadOnly()
    {
        var w = await ArrangeAsync();
        await StateAsync(w, Jan, DocumentStatus.Approved);
        var own = Writer(w);
        var integration = IntegrationOf(own);
        var simulation = new AccessBuilder { UserId = w.UserId }
            .Grant(ResourceKind.Project, w.Doc.ProjectId, GrantLevel.Write)
            .Build(simulation: true, simulatedFor: 42);

        var byIntegration = await BatchAsync(w, integration, w.Cell(w.Fuel));
        var bySimulation = await BatchAsync(w, simulation, w.Cell(w.Fuel));
        var byUser = await BatchAsync(w, own, w.Cell(w.Fuel));

        Assert.Equal(EditDenyReason.DependentMonthsLocked, byIntegration[w.Cell(w.Fuel)].Reason);
        Assert.Equal(new[] { Jan }, byIntegration[w.Cell(w.Fuel)].BlockingMonths);
        Assert.Equal(EditDenyReason.SimulationReadOnly, bySimulation[w.Cell(w.Fuel)].Reason);
        Assert.Null(bySimulation[w.Cell(w.Fuel)].BlockingMonths);
        Assert.Equal(EditDenyReason.DependentMonthsLocked, byUser[w.Cell(w.Fuel)].Reason);
    }

    private static AccessProfile IntegrationOf(AccessProfile own)
        => new()
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = own.CacheKey + "|integration-job",
            UserId = own.UserId,
            SecurityStamp = own.SecurityStamp,
            Permissions = own.Permissions,
            Grants = own.Grants,
            Denies = own.Denies,
            RoleIds = own.RoleIds,
            IsIntegrationWriter = true,
        };

    /// <summary>
    /// A shared value that a formula of another sheet reads: the approved month of THAT sheet shows a number made from it, so
    /// an integration doesn't change it either. A column nobody reads stays open.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-integration-approved-month")]
    public async Task Integration_keeps_the_shared_value_an_approved_month_of_another_sheet_reads()
    {
        var w = await ArrangeAsync(readerOnOtherSheet: true);
        int reader;
        await using (var db = w.Builder.CreateContext())
        {
            reader = await db.FormulaDefs.Where(f => f.Id == w.FormulaId)
                .Join(db.TableDefs, f => f.TableDefId, t => t.Id, (f, t) => t.SheetDefId).SingleAsync();
            var state = new ApprovalState(w.Doc.DocumentId, reader, Jan);
            state.Submit(w.UserId, Now.AddDays(-2));
            state.Approve(w.UserId, Now.AddDays(-1));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var free = w.Cell(w.Doc.ColumnDefIds[2]);
        var decisions = await BatchAsync(w, IntegrationOf(Writer(w)), w.Cell(w.Fuel), free);

        Assert.Equal(EditDenyReason.DependentMonthsLocked, decisions[w.Cell(w.Fuel)].Reason);
        Assert.Equal(new[] { Jan }, decisions[w.Cell(w.Fuel)].BlockingMonths);
        Assert.True(decisions[free].IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Стан_копії_аркуша_оригінал_не_блокує_а_стан_оригіналу_блокує()
    {
        var w = await ArrangeAsync();
        long copyId;
        await using (var db = w.Builder.CreateContext())
        {
            copyId = (await new DocumentSheetCopyStore(db).AddCopyAsync(w.Doc.DocumentId, w.Doc.SheetDefId, default)).SheetCopyId;
            await db.SaveChangesAsync();
        }

        await StateAsync(w, Jan, DocumentStatus.Approved, copyId);
        var copyOnly = await BatchAsync(w, Writer(w), w.Cell(w.Fuel));
        Assert.True(copyOnly[w.Cell(w.Fuel)].IsAllowed);

        await StateAsync(w, Jan, DocumentStatus.Approved);
        var original = await BatchAsync(w, Writer(w), w.Cell(w.Fuel));
        Assert.Equal(EditDenyReason.DependentMonthsLocked, original[w.Cell(w.Fuel)].Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    public async Task Видалена_формула_залежних_не_дає()
    {
        // fx-shared-value-edit-in-approved-month: an approved month now refuses the column with or without readers, so
        // the mark of dependents is observed on a submitted month, where the decision is allowed and carries it.
        var w = await ArrangeAsync();
        await StateAsync(w, Jan, DocumentStatus.Submitted);

        var live = await BatchAsync(w, Writer(w), w.Cell(w.Fuel));
        Assert.True(live[w.Cell(w.Fuel)].IsAllowed);
        Assert.True(live[w.Cell(w.Fuel)].DependentInput);

        await using (var connection = new SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync(CancellationToken.None);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE cfg.FormulaDef SET IsDeleted = 1 WHERE Id = @id";
            command.Parameters.AddWithValue("@id", w.FormulaId);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }

        _memory.Clear();

        var deleted = await BatchAsync(w, Writer(w), w.Cell(w.Fuel));
        Assert.True(deleted[w.Cell(w.Fuel)].IsAllowed);
        Assert.False(deleted[w.Cell(w.Fuel)].DependentInput);
    }

    /// <remarks>
    /// ✎ F13 AU (правило 437): стовпець FUEL читає лише формула ІНШОГО аркуша (у ньому нічого не затверджено), а весь рік
    /// аркуша правки (оригіналу або КОПІЇ) затверджено. Рішення для всіх шляхів запису — PATCH
    /// (<c>CanEditCellsAsync</c>), книга (<c>CanEditCellsBatchAsync</c>), зріз (<c>CanEditSliceAsync</c>) — однаково
    /// <c>DocumentApproved</c>: затверджені значення не змінюються. Контроль: інший бік (копія, коли затверджено
    /// оригінал, і навпаки) пишеться. МУТАЦІЯ (AU): у <c>Decide</c> зводити <c>Approved</c> до <c>Draft</c> без
    /// <c>OwnSheetReads</c> — червоніють обидва рядки.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B79")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Читач_лише_інший_аркуш_затверджений_рік_аркуша_правки_DocumentApproved_на_всіх_шляхах_і_для_копії(
        bool onCopy)
    {
        var w = await ArrangeAsync(readerOnOtherSheet: true);
        var (copyId, copyInstance, copyRow) = await AddCopyInstanceAsync(w);
        for (var m = 1; m <= 12; m++)
        {
            await StateAsync(w, (Year * 100) + m, DocumentStatus.Approved, onCopy ? copyId : null);
        }

        var writer = Writer(w);
        var originalCell = w.Cell(w.Fuel);
        var copyCell = new CellAddress(w.Doc.PeriodKey, copyRow, w.Fuel);
        var (instance, cell, otherInstance, otherCell) = onCopy
            ? (copyInstance, copyCell, w.Doc.TableInstanceId, originalCell)
            : (w.Doc.TableInstanceId, originalCell, copyInstance, copyCell);

        await using var db = w.Builder.CreateContext();
        var service = Service(db);
        var patch = await service.CanEditCellsAsync(writer, instance, w.Doc.PeriodKey, [cell], CancellationToken.None);
        var workbook = await service.CanEditCellsBatchAsync(
            writer, [new CellsAccessRequest(instance, w.Doc.PeriodKey, [cell])], CancellationToken.None);
        var slice = await service.CanEditSliceAsync(writer, instance, CancellationToken.None);
        var other = await service.CanEditCellsAsync(
            writer, otherInstance, w.Doc.PeriodKey, [otherCell], CancellationToken.None);

        foreach (var decision in new[] { patch[cell], workbook[instance][cell], slice[cell] })
        {
            Assert.Equal(EditDenyReason.DocumentApproved, decision.Reason);
            Assert.Null(decision.BlockingMonths);
        }

        Assert.True(other[otherCell].IsAllowed);
        Assert.True(other[otherCell].DependentOnlyOtherSheets);
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    /// <summary>
    /// fx-shared-value-edit-in-approved-month: a sheet copy counts its own months only. January approved on one of the two
    /// sheets refuses the shared value that nothing reads on that sheet and leaves the other one open.
    /// </summary>
    /// <param name="onCopy">January is approved on the copy; otherwise on the original.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_value_nothing_reads_is_refused_only_on_the_sheet_whose_month_is_approved(bool onCopy)
    {
        var w = await ArrangeAsync();
        var (copyId, copyInstance, copyRow) = await AddCopyInstanceAsync(w);
        await StateAsync(w, Jan, DocumentStatus.Approved, onCopy ? copyId : null);

        var originalCell = w.Cell(w.Free);
        var copyCell = new CellAddress(w.Doc.PeriodKey, copyRow, w.Free);
        await using var db = w.Builder.CreateContext();
        var service = Service(db);
        var original = (await service.CanEditCellsAsync(
            Writer(w), w.Doc.TableInstanceId, w.Doc.PeriodKey, [originalCell], CancellationToken.None))[originalCell];
        var copy = (await service.CanEditCellsAsync(
            Writer(w), copyInstance, w.Doc.PeriodKey, [copyCell], CancellationToken.None))[copyCell];

        var (approved, other) = onCopy ? (copy, original) : (original, copy);
        Assert.Equal(EditDenyReason.DependentMonthsLocked, approved.Reason);
        Assert.Equal(new[] { Jan }, approved.BlockingMonths);
        Assert.True(other.IsAllowed);
        Assert.True(other.SharedYearInput);
    }

    /// <summary>
    /// The table view decides once for all rows added after the same approvals, so a long table of such rows costs as many
    /// decisions as one row; each of them is open and the older rows stay protected.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    public async Task Rows_added_after_the_same_approvals_share_one_decision_per_column()
    {
        async Task<(int Decisions, int Open, bool OldOpen)> ReadAsync(int later)
        {
            var w = await ArrangeAsync();
            await StateAsync(w, Jan, DocumentStatus.Approved);
            var loader = new BulkCellLoader(sql.ConnectionString, 1000);
            var first = await loader.ReserveIdsAsync("doc.TableRowSeq", later * 2, CancellationToken.None);
            await using var db = w.Builder.CreateContext();
            var home = await db.TableInstances.SingleAsync(i => i.DocumentId == w.Doc.DocumentId && i.PeriodKeyValue == Jan);
            for (var i = 0; i < later; i++)
            {
                var key = RowKey.Create($"LATER{i}");
                db.TableRows.Add(new TableRow(new PeriodKey(Jan), first + (2 * i), home.Id, key, 10 + i, Now));
                db.TableRows.Add(new TableRow(w.Doc.PeriodKey, first + (2 * i) + 1, w.Doc.TableInstanceId, key, 10 + i, Now));
            }

            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action,
                                           ChangedByUserId, Origin)
                SELECT {Now}, {w.Doc.DocumentId}, r.PeriodKey, r.TableInstanceId, {w.Doc.TableDefId}, r.Id, r.RowKey,
                       {(byte)RowChangeAction.Added}, {w.UserId}, N'UserEdit'
                FROM doc.TableRow r WHERE r.PeriodKey = {Jan} AND r.TableInstanceId = {home.Id} AND r.RowKey LIKE N'LATER%'
                """);

            var slice = await Service(db).CanEditSliceAsync(Writer(w), w.Doc.TableInstanceId, CancellationToken.None);
            return (

                // Every decision on this column builds its own list of reader sheets, so the lists count the decisions.
                slice.Where(d => d.Key.ColumnDefId == w.Fuel).Select(d => (object)d.Value.DependentReaderSheets!)
                    .ToHashSet(ReferenceEqualityComparer.Instance).Count,
                slice.Count(d => d.Key.ColumnDefId == w.Free && d.Value.IsAllowed),
                slice[w.Cell(w.Free)].IsAllowed);
        }

        var one = await ReadAsync(1);
        var many = await ReadAsync(1000);

        // Two classes of rows: the ones that existed and the later ones.
        Assert.Equal((2, 1, false), one);
        Assert.Equal((2, 1000, false), many);
    }

    /// <summary>Копія аркуша таблиці з екземпляром перегляду і першим рядком (той самий ключ рядка).</summary>
    /// <summary>
    /// A manual value over the formula of a shared column. In the year layout it is one value for all months: open while no
    /// month is approved, refused with the months once January is. Without that layout each month keeps its own value, so an
    /// approved January does not stop October.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-shared-value-edit-in-approved-month")]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    public async Task Manual_value_over_a_shared_formula_follows_the_same_rule(bool yearLayout, bool approved, bool refused)
    {
        var w = await ArrangeAsync();
        await using (var db = w.Builder.CreateContext())
        {
            await db.ColumnDefs.Where(c => c.Id == w.Free)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.DataType, CellDataType.Formula));
            var formula = new FormulaDef(w.Doc.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(w.Free);
            formula.SetAllowManualOverride(true);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
        }

        if (approved)
        {
            await StateAsync(w, Jan, DocumentStatus.Approved);
        }

        var profile = new AccessBuilder { UserId = w.UserId }
            .Grant(ResourceKind.Project, w.Doc.ProjectId, GrantLevel.Write)
            .Permission(EditRules.OverrideFormulaPermission)
            .Build();
        await using var read = w.Builder.CreateContext();
        var decision = (await Service(read, yearLayout).CanEditCellsAsync(
            profile, w.Doc.TableInstanceId, w.Doc.PeriodKey, [w.Cell(w.Free)], CancellationToken.None))[w.Cell(w.Free)];

        Assert.Equal(refused ? EditDenyReason.DependentMonthsLocked : EditDenyReason.None, decision.Reason);
        if (refused)
        {
            Assert.Equal(new[] { Jan }, decision.BlockingMonths);
        }
    }

    /// <summary>
    /// fx-common-column-added-mid-year: January was approved before the column came, so its approval doesn't protect the column; the other
    /// shared column stays protected. Another approved month that covers the column still refuses, and so does a year of approved months.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public async Task A_shared_column_added_after_the_approval_can_be_edited(bool read, bool laterMonthApproved, bool open)
    {
        var w = await ArrangeAsync();
        var (late, other) = read ? (w.Fuel, w.Free) : (w.Free, w.Fuel);
        await StateAsync(w, Jan, DocumentStatus.Approved);
        await MarkLateAsync(w, late, Jan);
        if (laterMonthApproved)
        {
            await StateAsync(w, Jan + 1, DocumentStatus.Approved);
        }

        await AssertAllPathsAsync(w, late, open ? null : [Jan + 1]);
        await AssertAllPathsAsync(w, other, laterMonthApproved ? [Jan, Jan + 1] : [Jan]);
    }

    /// <summary>Every month is approved without the column: no open month could show the value, so it is not entered either.</summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_column_of_a_year_with_only_approved_months_is_refused(bool read)
    {
        var w = await ArrangeAsync();
        var late = read ? w.Fuel : w.Free;
        for (var month = Jan; month < Jan + 12; month++)
        {
            await StateAsync(w, month, DocumentStatus.Approved);
            await MarkLateAsync(w, late, month);
        }

        var decision = (await BatchAsync(w, Writer(w), w.Cell(late)))[w.Cell(late)];

        Assert.False(decision.IsAllowed);
    }

    /// <summary>
    /// The approved month of another sheet, whose formula reads the column, is older than the column too.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task The_approval_of_a_reading_sheet_does_not_protect_a_late_column(bool marked, bool open)
    {
        var w = await ArrangeAsync(readerOnOtherSheet: true);
        int reader;
        await using (var db = w.Builder.CreateContext())
        {
            reader = await db.DocumentSheets.Where(s => s.DocumentId == w.Doc.DocumentId && s.SheetDefId != w.Doc.SheetDefId)
                .Select(s => s.SheetDefId).SingleAsync();
            var state = new ApprovalState(w.Doc.DocumentId, reader, Jan);
            state.Submit(w.UserId, Now.AddDays(-2));
            state.Approve(w.UserId, Now.AddDays(-1));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        if (marked)
        {
            await MarkLateAsync(w, w.Fuel, Jan, reader);
        }

        await AssertAllPathsAsync(w, w.Fuel, open ? null : [Jan]);
    }

    private async Task AssertAllPathsAsync(World w, int column, int[]? blocking)
    {
        await using var db = w.Builder.CreateContext();
        var service = Service(db);
        var cell = w.Cell(column);
        var patch = await service.CanEditCellsAsync(Writer(w), w.Doc.TableInstanceId, w.Doc.PeriodKey, [cell], CancellationToken.None);
        var slice = await service.CanEditSliceAsync(Writer(w), w.Doc.TableInstanceId, CancellationToken.None);
        foreach (var decision in new[] { patch[cell], slice[cell] })
        {
            Assert.Equal(blocking is null, decision.IsAllowed);
            if (blocking is null)
            {
                // The write reads the months again under their locks and must not stop at these.
                Assert.NotNull(decision.ApprovedBeforeRow);
            }
            else
            {
                Assert.Equal(EditDenyReason.DependentMonthsLocked, decision.Reason);
                Assert.Equal(blocking, decision.BlockingMonths);
            }
        }
    }

    private static async Task MarkLateAsync(World w, int column, int month, int? sheetDefId = null)
    {
        await using var db = w.Builder.CreateContext();
        var sheet = sheetDefId ?? w.Doc.SheetDefId;
        var marked = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
            SELECT Id, {column} FROM wf.ApprovalState
            WHERE DocumentId = {w.Doc.DocumentId} AND SheetDefId = {sheet} AND PeriodKey = {month} AND SheetCopyId IS NULL
            """);
        Assert.Equal(1, marked);
    }

    /// <summary>
    /// An edit of a shared value also locks the copies of the sheets that read it. Also when the project has moved from a later
    /// year on: the sheets of the document name the version of that year, and this year stands on the old one.
    /// </summary>
    /// <param name="moved">The sheets of the document name the version of a later year.</param>
    /// <param name="integration">An integration writes the value; otherwise a person.</param>
    /// <remarks>Mutation: find the copies by the id of the sheet.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B14")]
    public async Task Copies_of_a_reading_sheet_are_named_for_the_locks(bool moved, bool integration)
    {
        var w = await ArrangeAsync(readerOnOtherSheet: true);
        var (reader, copy) = await CopyReaderAsync(w);
        if (moved)
        {
            await MoveSheetsAsync(w);
        }

        var decisions = await BatchAsync(w, integration ? IntegrationOf(Writer(w)) : Writer(w), w.Cell(w.Fuel));

        var locked = Assert.Single(decisions[w.Cell(w.Fuel)].DependentReaderSheets!);
        Assert.Equal(reader, locked.SheetDefId);
        Assert.Equal(new[] { copy }, locked.CopyIds ?? []);
    }

    /// <summary>
    /// The version the document names has no sheet with the code of the reading one: its copy belongs to another sheet and is not
    /// found, and the edit is decided as without copies.
    /// </summary>
    /// <remarks>Mutation: take every sheet of the template for the sheet of the copy.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B14")]
    public async Task A_copy_whose_sheet_has_no_pair_by_code_is_not_found()
    {
        var w = await ArrangeAsync(readerOnOtherSheet: true);
        var (reader, _) = await CopyReaderAsync(w);
        var version = await MoveSheetsAsync(w);
        await using (var db = w.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE there SET Code = N'OTHER'
                  FROM cfg.SheetDef AS there
                  JOIN cfg.SheetDef AS here ON here.Code = there.Code
                 WHERE there.TemplateVersionId = {version} AND here.Id = {reader}
                """));
        }

        var decision = (await BatchAsync(w, Writer(w), w.Cell(w.Fuel)))[w.Cell(w.Fuel)];

        Assert.True(decision.IsAllowed);
        var locked = Assert.Single(decision.DependentReaderSheets!);
        Assert.Equal(reader, locked.SheetDefId);
        Assert.Empty(locked.CopyIds ?? []);
    }

    /// <summary>Adds a copy of the sheet whose formula reads FUEL.</summary>
    private static async Task<(int Reader, long Copy)> CopyReaderAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var reader = await db.FormulaDefs.Where(f => f.Id == w.FormulaId)
            .Join(db.TableDefs, f => f.TableDefId, t => t.Id, (f, t) => t.SheetDefId).SingleAsync();
        var (copy, _) = await new DocumentSheetCopyStore(db).AddCopyAsync(w.Doc.DocumentId, reader, CancellationToken.None);
        return (reader, copy);
    }

    /// <summary>What a move from a later year leaves: the sheets of the document name the new version, the tables of this year the old one.</summary>
    /// <returns>The new version.</returns>
    private static async Task<int> MoveSheetsAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var version = await new TemplateVersionStore(db).CloneAsync(
            w.Doc.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), w.UserId, Now,
            CancellationToken.None);
        Assert.Equal(3, await db.Database.ExecuteSqlAsync($"""
            UPDATE d SET SheetDefId = there.Id
              FROM doc.DocumentSheet AS d
              JOIN cfg.SheetDef AS here ON here.Id = d.SheetDefId
              JOIN cfg.SheetDef AS there ON there.TemplateVersionId = {version} AND there.Code = here.Code
             WHERE d.DocumentId = {w.Doc.DocumentId}
            """));
        return version;
    }

    private async Task<(long CopyId, long Instance, long Row)> AddCopyInstanceAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var copyId = (await new DocumentSheetCopyStore(db).AddCopyAsync(w.Doc.DocumentId, w.Doc.SheetDefId, default)).SheetCopyId;
        await db.SaveChangesAsync();

        var rowKey = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == View && r.Id == w.Doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(w.Doc.PeriodKey, instanceId, w.Doc.DocumentId, w.Doc.TableDefId, Now, copyId));
        db.TableRows.Add(new TableRow(w.Doc.PeriodKey, rowId, instanceId, RowKey.Create(rowKey), 1, Now));
        await db.SaveChangesAsync();
        return (copyId, instanceId, rowId);
    }

    private static async Task StateAsync(World w, int periodKey, DocumentStatus status, long? sheetCopyId = null)
    {
        await using var db = w.Builder.CreateContext();
        var state = new ApprovalState(w.Doc.DocumentId, w.Doc.SheetDefId, periodKey, sheetCopyId);
        state.Submit(w.UserId, Now.AddDays(-2));
        if (status == DocumentStatus.Approved)
        {
            state.Approve(w.UserId, Now.AddDays(-1));
        }

        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Документ 2099 року з таблицею «місяці в колонках» (екземпляри 01 і 10), усі місяці календаря відкриті; формула
    /// M12 читає другий стовпець (FUEL), третій (FREE) не читає ніхто.
    /// </summary>
    /// <param name="readerOnOtherSheet">✎ F13 AU: FUEL читає не M12 аркуша, а формула аркуша B тієї ж версії.</param>
    private async Task<World> ArrangeAsync(bool readerOnOtherSheet = false)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            View, columnCount: 3, rowCount: 2, rowMode: TableRowMode.Mixed,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12, ct: CancellationToken.None);

        int userId;
        int formulaId;
        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = (Year * 100) + m;
                var period = key == View
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == View)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(Year, m, 1), new DateOnly(Year, m, DateTime.DaysInMonth(Year, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            var user = new User($"dm_{Guid.NewGuid():N}"[..20], "B79 user", AuthProvider.Local);
            user.SetPassword("not-a-real-hash");
            db.Users.Add(user);

            var fuelCode = await db.ColumnDefs.Where(c => c.Id == doc.ColumnDefIds[1]).Select(c => c.Code).SingleAsync();
            FormulaDef formula;
            if (readerOnOtherSheet)
            {
                var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
                var sheetB = new SheetDef(
                    doc.TemplateVersionId, EcrCode.Create($"SHB{tag}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader sheet" }), 2);
                db.SheetDefs.Add(sheetB);
                await db.SaveChangesAsync();
                var tableB = new TableDef(
                    sheetB.Id, EcrCode.Create($"TBB{tag}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader table" }), 1,
                    TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
                db.TableDefs.Add(tableB);
                await db.SaveChangesAsync();
                var readerColumn = new ColumnDef(
                    tableB.Id, EcrCode.Create($"RB{tag}"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader" }), 1, CellDataType.Formula);
                db.ColumnDefs.Add(readerColumn);
                db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, sheetB.Id));
                await db.SaveChangesAsync();
                formula = new FormulaDef(tableB.Id, FormulaScope.Column, "0", ExpressionDialect.Template);
                formula.AssignColumn(readerColumn.Id);
            }
            else
            {
                formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, $"[{fuelCode}] * 2", ExpressionDialect.Template);
                formula.AssignColumn(doc.MonthColumnDefIds[11]);
            }

            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();

            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, doc.TableDefId, rowKey: null, doc.ColumnDefIds[1],
                filterJson: null, periodOffset: null, sortOrder: 0));
            await db.SaveChangesAsync();
            userId = user.Id;
            formulaId = formula.Id;
        }

        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Jan));
        return new World(builder, doc, userId, formulaId);
    }
}
