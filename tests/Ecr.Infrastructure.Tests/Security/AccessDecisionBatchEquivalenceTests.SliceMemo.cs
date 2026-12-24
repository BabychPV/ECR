using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// ⚡ Перф зрізу: <c>CanEditSliceAsync</c>/<c>CanStyleSliceAsync</c> рахують рішення один раз на «клас рядка × колонку»
/// (мемо в <c>AccessDecisionService.SliceDecisionsAsync</c>). Тут — що мемо дає РІВНО те саме, що поштучний шлях без
/// мемо (<c>CanEditCellsAsync</c> / <c>CanClearCellsAsync</c> — той самий <c>Decide</c> на кожну адресу), на кожній
/// комірці, кожному профілі й кожному екземплярі строкатого набору.
/// </summary>
public sealed partial class AccessDecisionBatchEquivalenceTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "PERF-SLICE")]
    public async Task Мемо_зрізу_тотожне_поштучним_рішенням_для_запису_і_фарбування()
    {
        var world = await ArrangeAsync();

        // Класи рядків, які мемо мусить розрізняти: рядок «лише читання» серед редагованих (базова таблиця A), і
        // колонка «лише читання» (для фарбування ознаки колонки не діють — гілка ignoreColumnFlags). Рядок із вікном
        // чинності дозволу (таблиця SB) — у наборі вже є (`ArrangePermitAsync`).
        await ExecuteAsync("UPDATE cfg.RowDef SET IsReadOnly = 1 WHERE Id = @id", ("@id", world.Base.RowDefIds[1]));
        await ExecuteAsync("UPDATE cfg.ColumnDef SET IsReadOnly = 1 WHERE Id = @id", ("@id", world.Base.ColumnDefIds[2]));

        var reasons = new HashSet<EditDenyReason>();
        var allowed = 0;
        var compared = 0;

        foreach (var (name, profile) in world.Profiles)
        {
            foreach (var instanceId in world.InstanceIds)
            {
                await using var db = world.Builder.CreateContext();
                var service = Service(db);

                var edit = await service.CanEditSliceAsync(profile, instanceId, CancellationToken.None);
                var style = await service.CanStyleSliceAsync(profile, instanceId, CancellationToken.None);

                Assert.NotEmpty(edit);
                Assert.Equal(edit.Keys.OrderBy(Key), style.Keys.OrderBy(Key));

                var period = edit.Keys.First().PeriodKey;
                var editCells = await service.CanEditCellsAsync(profile, instanceId, period, [.. edit.Keys], CancellationToken.None);
                var clearCells = await service.CanClearCellsAsync(profile, instanceId, period, [.. style.Keys], CancellationToken.None);

                AssertRecordsEqual($"запис, профіль «{name}», екземпляр {instanceId}", editCells, edit);
                AssertRecordsEqual($"фарбування, профіль «{name}», екземпляр {instanceId}", clearCells, style);

                foreach (var decision in edit.Values.Concat(style.Values))
                {
                    reasons.Add(decision.Reason);
                    allowed += decision.IsAllowed ? 1 : 0;
                    compared++;
                }
            }
        }

        // ⛔ Проти хибнозеленого: набір мусить справді містити класи, які мемо розрізняє.
        Assert.True(allowed > 0 && compared > allowed, "Набір не перевіряє і дозволу, і відмови.");
        Assert.Contains(EditDenyReason.RowReadOnly, reasons);
        Assert.Contains(EditDenyReason.ColumnReadOnly, reasons);
        Assert.Contains(EditDenyReason.OutsidePermitWindow, reasons);
        Assert.Contains(EditDenyReason.NoGrant, reasons);
        Assert.Contains(EditDenyReason.DocumentSubmitted, reasons);
    }

    /// <summary>
    /// The two questions about a whole table, "may be edited" and "may be coloured", answered from one set of conditions
    /// are the same decisions as when each reads its own.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-open-table-once")]
    public async Task One_set_of_conditions_gives_the_same_decisions_for_every_cell()
    {
        var world = await ArrangeAsync();
        await ExecuteAsync("UPDATE cfg.RowDef SET IsReadOnly = 1 WHERE Id = @id", ("@id", world.Base.RowDefIds[1]));
        await ExecuteAsync("UPDATE cfg.ColumnDef SET IsReadOnly = 1 WHERE Id = @id", ("@id", world.Base.ColumnDefIds[2]));

        var reasons = new HashSet<EditDenyReason>();
        foreach (var (name, profile) in world.Profiles)
        {
            foreach (var instanceId in world.InstanceIds)
            {
                await using var db = world.Builder.CreateContext();
                var service = Service(db);
                var edit = await service.CanEditSliceAsync(profile, instanceId, CancellationToken.None);
                var style = await service.CanStyleSliceAsync(profile, instanceId, CancellationToken.None);

                using (service.ReuseSliceContexts(rowsStayAsTheyAre: true))
                {
                    AssertRecordsEqual($"edit, {name}, {instanceId}", edit, await service.CanEditSliceAsync(profile, instanceId, CancellationToken.None));
                    AssertRecordsEqual($"colour, {name}, {instanceId}", style, await service.CanStyleSliceAsync(profile, instanceId, CancellationToken.None));
                }

                Assert.NotEmpty(edit);
                reasons.UnionWith(edit.Values.Concat(style.Values).Select(d => d.Reason));
            }
        }

        Assert.Superset(
            new HashSet<EditDenyReason>
            {
                EditDenyReason.None, EditDenyReason.NoGrant, EditDenyReason.DocumentSubmitted, EditDenyReason.DocumentApproved,
                EditDenyReason.PeriodClosed, EditDenyReason.RowReadOnly, EditDenyReason.ColumnReadOnly, EditDenyReason.OutsidePermitWindow,
            },
            reasons);
    }

    /// <summary>
    /// ✎ perf-open (all1217): комірочні факти (комірочна формула, ручне значення формули) — частина класу рядка в мемо, а
    /// не поштучний шлях. Тут — що мемо з цими класами дає РІВНО те саме, що поштучний шлях: базова таблиця з формулою
    /// колонки, що дозволяє ручне значення, комірочними формулами (з ручною позначкою і без) і звичайними комірками.
    /// Мутація: прибрати комірочні факти з ключа мемо (клас — лише опис рядка) → червоне (рішення комірки формули
    /// переходить на звичайну комірку того самого рядка-класу).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "PERF-SLICE")]
    public async Task Мемо_зрізу_з_комірочними_фактами_тотожне_поштучним_рішенням()
    {
        var world = await ArrangeAsync();
        var table = world.Base;

        // Колонка C2 — формула колонки з дозволом ручного значення; C0 рядків 0 і 1 — комірочні формули без дозволу,
        // рядок 1 уже має ручну позначку на C0; рядок 2 — звичайний.
        await ExecuteAsync("UPDATE cfg.ColumnDef SET DataType = 6 WHERE Id = @id", ("@id", table.ColumnDefIds[2]));
        await using (var db = world.Builder.CreateContext())
        {
            var column = new Ecr.Domain.Entities.Configuration.FormulaDef(table.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
            column.AssignColumn(table.ColumnDefIds[2]);
            column.SetAllowManualOverride(true);
            var cell0 = new Ecr.Domain.Entities.Configuration.FormulaDef(table.TableDefId, FormulaScope.Cell, "2", ExpressionDialect.Template);
            cell0.AssignCell(table.RowDefIds[0], table.ColumnDefIds[0]);
            var cell1 = new Ecr.Domain.Entities.Configuration.FormulaDef(table.TableDefId, FormulaScope.Cell, "3", ExpressionDialect.Template);
            cell1.AssignCell(table.RowDefIds[1], table.ColumnDefIds[0]);
            db.FormulaDefs.AddRange(column, cell0, cell1);
            db.CellFormulaOverrides.Add(new Ecr.Domain.Entities.Documents.CellFormulaOverride(
                new CellAddress(new PeriodKey(PeriodKeyValue), table.RowIds[1], table.ColumnDefIds[0]), table.TableInstanceId,
                "manual", 1, Now));
            await db.SaveChangesAsync(CancellationToken.None);
        }

        var reasons = new HashSet<EditDenyReason>();
        foreach (var (name, profile) in world.Profiles)
        {
            await using var db = world.Builder.CreateContext();
            var service = Service(db);

            var edit = await service.CanEditSliceAsync(profile, table.TableInstanceId, CancellationToken.None);
            Assert.NotEmpty(edit);
            var period = edit.Keys.First().PeriodKey;
            var editCells = await service.CanEditCellsAsync(profile, table.TableInstanceId, period, [.. edit.Keys], CancellationToken.None);

            AssertRecordsEqual($"запис із комірочними фактами, профіль «{name}»", editCells, edit);
            foreach (var decision in edit.Values)
            {
                reasons.Add(decision.Reason);
            }
        }

        // ⛔ Проти хибнозеленого: набір справді містить комірки, які рахує формула, і звичайні дозволені.
        Assert.Contains(EditDenyReason.CalculatedCell, reasons);
        Assert.Contains(EditDenyReason.None, reasons);
    }

    /// <summary>
    /// ✎ perf-open (all1217): сторінка зрізу (<c>SliceRowsDecisionsAsync</c>: запис і фарбування з одного контексту) — РІВНО рішення
    /// зрізу цілком на рядках сторінки: ті самі адреси (лише цих рядків) і ті самі записи, на кожному профілі й екземплярі
    /// строкатого набору. Мутація: не фільтрувати рядки (сторінка = увесь зріз) або загубити рядок → червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "PERF-SLICE")]
    public async Task Сторінка_зрізу_тотожна_зрізу_цілком_на_своїх_рядках()
    {
        var world = await ArrangeAsync();
        await ExecuteAsync("UPDATE cfg.RowDef SET IsReadOnly = 1 WHERE Id = @id", ("@id", world.Base.RowDefIds[1]));
        // Колонка «лише читання»: запис і фарбування на ній розходяться (фарбування ознак колонки не бачить) — інакше
        // спільний виклик сторінки міг би віддати одне рішення за обидва і тест цього не помітив би.
        await ExecuteAsync("UPDATE cfg.ColumnDef SET IsReadOnly = 1 WHERE Id = @id", ("@id", world.Base.ColumnDefIds[2]));

        var compared = 0;
        var differ = 0;
        foreach (var (name, profile) in world.Profiles)
        {
            foreach (var instanceId in world.InstanceIds)
            {
                await using var db = world.Builder.CreateContext();
                var service = Service(db);

                var edit = await service.CanEditSliceAsync(profile, instanceId, CancellationToken.None);
                var style = await service.CanStyleSliceAsync(profile, instanceId, CancellationToken.None);

                // Сторінка — кожен другий рядок зрізу (і рядок, якого в зрізі немає: його мовчки пропущено).
                var rowIds = edit.Keys.Select(a => a.TableRowId).Distinct().Order().ToList();
                var page = rowIds.Where((_, i) => i % 2 == 0).Append(long.MaxValue).ToHashSet();

                var both = await service.SliceRowsDecisionsAsync(profile, instanceId, page, CancellationToken.None);
                var (editPage, stylePage) = (both.Edit, both.Style);

                AssertRecordsEqual(
                    $"сторінка запису, профіль «{name}», екземпляр {instanceId}",
                    edit.Where(kv => page.Contains(kv.Key.TableRowId)).ToDictionary(),
                    editPage);
                AssertRecordsEqual(
                    $"сторінка фарбування, профіль «{name}», екземпляр {instanceId}",
                    style.Where(kv => page.Contains(kv.Key.TableRowId)).ToDictionary(),
                    stylePage);

                // doc-server-paging: with the instance, structure and row keys given by the caller - the same decisions.
                var rows = db.TableRows.AsNoTracking().Where(r => page.Contains(r.Id) && !r.IsDeleted).ToDictionary(r => r.Id, r => r.RowKeyValue);
                var instance = db.TableInstances.AsNoTracking().Single(t => t.Id == instanceId);
                var scope = await service.ReadScopeAsync(profile, instance.DocumentId, CancellationToken.None);
                var given = await service.PageDecisionsAsync(
                    profile,
                    new TableInstanceRef(
                        instanceId, instance.DocumentId, instance.TableDefId, scope.Snapshot.TemplateVersionId, instance.PeriodKeyValue,
                        instance.SheetCopyId),
                    scope, rows, CancellationToken.None);
                AssertRecordsEqual($"page, edit, profile {name}, instance {instanceId}", editPage, given.Edit);
                AssertRecordsEqual($"page, style, profile {name}, instance {instanceId}", stylePage, given.Style);
                Assert.True(rowIds.Count < 2 || editPage.Count < edit.Count, "Сторінка не відфільтрувала рядки.");
                compared += editPage.Count;
                differ += editPage.Count(kv => stylePage.TryGetValue(kv.Key, out var st) && st.Reason != kv.Value.Reason);
            }
        }

        Assert.True(compared > 0, "Набір не порівняв жодної комірки сторінки.");
        Assert.True(differ > 0, "Запис і фарбування сторінки ніде не розходяться — тест не відрізнить одне від іншого.");

        // Порожня сторінка — жодного рішення (а не «увесь зріз»).
        await using var ctx = world.Builder.CreateContext();
        var empty = await Service(ctx).SliceRowsDecisionsAsync(
            world.Profiles.First().Value, world.Base.TableInstanceId, new HashSet<long>(), CancellationToken.None);
        Assert.Empty(empty.Edit);
        Assert.Empty(empty.Style);
    }

    /// <summary>Повна рівність записів рішень (усі поля <see cref="EditDecision"/>), набір адрес — той самий.</summary>
    private static void AssertRecordsEqual(
        string what,
        IReadOnlyDictionary<CellAddress, EditDecision> expected,
        IReadOnlyDictionary<CellAddress, EditDecision> actual)
    {
        Assert.Equal(expected.Keys.OrderBy(Key), actual.Keys.OrderBy(Key));

        foreach (var (address, e) in expected)
        {
            Assert.True(e == actual[address], $"{what}, {address}: очікувано {e}, отримано {actual[address]}");
        }
    }
}
