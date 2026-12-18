// tests/Ecr.Infrastructure.Tests/Persistence/TemplateVersionCellBindingCarryOverTests.cs
using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ D-603: прив'язки комірок до PI (<c>ext.CellSourceBinding</c>) ідуть за версією шаблону — клон копіює чинні на
/// таблиці й колонки клону за кодами, ціль, якої в клоні немає, не копіюється, видалення цілі в чернетці знімає
/// прив'язку, а відкидання чернетки видаляє її прив'язки разом із нею; публікація доводить до чернетки прив'язки, заведені
/// й зняті на джерелі після клону.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНИЙ ДОКАЗ: прибрати виклик <c>CopyCellBindingsAsync</c> з <c>SaveCloneAsync</c> — червоніє перший тест;
/// прибрати умову <c>nc.IsDeleted = 0</c> чи <c>EXISTS … cfg.RowDef</c> — другий; прибрати <c>DELETE FROM
/// ext.CellSourceBinding</c> з <c>DeleteSql</c> — третій (FK_CSB_Table → відмова 409).
/// </remarks>
[Collection("SqlServer")]
public sealed class TemplateVersionCellBindingCarryOverTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Клон_копіює_чинні_прив_язки_на_таблицю_й_колонки_клону_з_тим_самим_рядком_мапінгом_і_вікном()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 1, rowCount: 2, monthColumns: 3, ct: ct);

        CellSourceBinding shifted, plain, removed;
        await using (var db = builder.CreateContext())
        {
            var row1 = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            var row2 = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 1);
            shifted = await CellSourceBindingTestKit.BindAsync(
                db, doc, doc.MonthColumnDefIds[0], row1, CellWindowSpec.Custom(-1, 26, 6, 0, -2, 6)); // кінець — за 3 дні до кінця місяця (D-603)
            shifted.ChangeFold(AggregationKind.Max, isStep: true, Now);
            shifted.SetAllowManualOverride(false, Now);
            plain = await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[1], row2);
            removed = await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[2], row1);
            removed.Deactivate(Now);
            await db.SaveChangesAsync(ct);
        }

        var draftId = await CloneAsync(builder, doc, ct);

        await using var check = builder.CreateContext();
        var draftTable = await TableOfAsync(check, draftId, ct);
        var copies = await check.CellSourceBindings.AsNoTracking()
            .Where(b => b.TableDefId == draftTable)
            .ToListAsync(ct);
        var codes = await check.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == draftTable || c.TableDefId == doc.TableDefId)
            .ToDictionaryAsync(c => c.Id, c => c.Code, ct);

        // Знята прив'язка (M3) не копіюється; дві чинні — так.
        Assert.Equal(2, copies.Count);
        foreach (var source in new[] { shifted, plain })
        {
            var copy = Assert.Single(copies, c => codes[c.ColumnDefId] == codes[source.ColumnDefId]);
            Assert.NotEqual(source.ColumnDefId, copy.ColumnDefId);
            Assert.Equal(draftTable, copy.TableDefId);
            Assert.Equal(source.RowKey, copy.RowKey);
            Assert.Equal(source.EntityFieldMapId, copy.EntityFieldMapId);
            Assert.Equal(source.Aggregation, copy.Aggregation);
            Assert.Equal(source.IsStep, copy.IsStep);
            Assert.Equal(source.Window, copy.Window);
            Assert.Equal(source.AllowManualOverride, copy.AllowManualOverride);
            Assert.True(copy.IsActive);
            Assert.Equal(Now, copy.CreatedAt);
        }

        // Джерело не зачеплене: три прив'язки, дві чинні.
        var sourceRows = await check.CellSourceBindings.AsNoTracking()
            .Where(b => b.TableDefId == doc.TableDefId).ToListAsync(ct);
        Assert.Equal(3, sourceRows.Count);
        Assert.Equal(2, sourceRows.Count(b => b.IsActive));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Прив_язка_на_видалену_колонку_чи_рядок_у_клон_не_копіюється()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 1, rowCount: 2, monthColumns: 3, ct: ct);

        await using (var db = builder.CreateContext())
        {
            var row1 = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            var row2 = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 1);
            await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[0], row1);
            await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[1], row1);
            await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[2], row2);

            // Версія-джерело — чернетка будівника: м'яко прибираємо колонку M2 і рядок 2, прив'язки на них лишаються.
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE Id = {doc.MonthColumnDefIds[1]}", ct);
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET IsDeleted = 1 WHERE Id = {doc.RowDefIds[1]}", ct);
        }

        var draftId = await CloneAsync(builder, doc, ct);

        await using var check = builder.CreateContext();
        var draftTable = await TableOfAsync(check, draftId, ct);
        var copy = Assert.Single(await check.CellSourceBindings.AsNoTracking()
            .Where(b => b.TableDefId == draftTable).ToListAsync(ct));
        var code = await check.ColumnDefs.AsNoTracking().Where(c => c.Id == copy.ColumnDefId).Select(c => c.Code).SingleAsync(ct);
        var sourceCode = await check.ColumnDefs.AsNoTracking()
            .Where(c => c.Id == doc.MonthColumnDefIds[0]).Select(c => c.Code).SingleAsync(ct);
        Assert.Equal(sourceCode, code);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Видалення_колонки_чи_рядка_в_чернетці_знімає_прив_язку_а_відкидання_чернетки_видаляє_її_прив_язки()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 1, rowCount: 2, monthColumns: 3, ct: ct);

        await using (var db = builder.CreateContext())
        {
            var row1 = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            var row2 = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 1);
            await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[0], row1);
            await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[1], row1);
            await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[2], row2);
        }

        var draftId = await CloneAsync(builder, doc, ct);

        await using (var db = builder.CreateContext())
        {
            var draftTable = await TableOfAsync(db, draftId, ct);
            var copies = await db.CellSourceBindings.AsNoTracking().Where(b => b.TableDefId == draftTable).ToListAsync(ct);
            Assert.Equal(3, copies.Count);
            // Рядок 1 несе дві прив'язки (M1, M2), рядок 2 — одну (M3).
            var byRow = copies.GroupBy(b => b.RowKey, StringComparer.Ordinal).ToList();
            var m2 = byRow.Single(g => g.Count() == 2).Max(b => b.ColumnDefId);
            var row2Key = byRow.Single(g => g.Count() == 1).Key;

            // Чернетка: прибрано колонку однієї прив'язки й рядок іншої — обидві знімає один UPDATE, третя лишається.
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE Id = {m2}", ct);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.RowDef SET IsDeleted = 1 WHERE TableDefId = {draftTable} AND RowKey = {row2Key}", ct);

            Assert.Equal(2, await new CellSourceBindingStore(db).DeactivateDetachedAsync(draftId, Now, ct));
            Assert.Equal(1, await db.CellSourceBindings.AsNoTracking().CountAsync(b => b.TableDefId == draftTable && b.IsActive, ct));
            Assert.Equal(0, await new CellSourceBindingStore(db).DeactivateDetachedAsync(draftId, Now, ct));

            // Джерело іншої версії не зачеплене.
            Assert.Equal(3, await db.CellSourceBindings.AsNoTracking().CountAsync(b => b.TableDefId == doc.TableDefId && b.IsActive, ct));
        }

        IReadOnlyDictionary<string, int> deleted;
        int draftTableId;
        await using (var db = builder.CreateContext())
        {
            draftTableId = await TableOfAsync(db, draftId, ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var store = new TemplateVersionDiscardStore(db);
            Assert.NotNull(await store.LockAsync(draftId, ct));
            Assert.Empty(await store.FindUsagesAsync(draftId, ct));
            deleted = await store.DeleteAsync(draftId, ct);
            await tx.CommitAsync(ct);
        }

        Assert.Equal(3, deleted["ext.CellSourceBinding"]);
        Assert.Equal(1, deleted["cfg.TemplateVersion"]);
        await using var check = builder.CreateContext();
        Assert.False(await check.CellSourceBindings.AsNoTracking().AnyAsync(b => b.TableDefId == draftTableId, ct));
        Assert.Equal(3, await check.CellSourceBindings.AsNoTracking().CountAsync(b => b.TableDefId == doc.TableDefId, ct));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Публікація_доводить_до_чернетки_прив_язки_заведені_й_зняті_на_джерелі_після_клону()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 1, rowCount: 2, monthColumns: 3, ct: ct);
        var later = Now.AddHours(1);

        CellSourceBinding kept, removed;
        string row2;
        await using (var db = builder.CreateContext())
        {
            var row1 = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            row2 = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 1);
            kept = await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[0], row1);
            removed = await CellSourceBindingTestKit.BindAsync(db, doc, doc.MonthColumnDefIds[1], row1);
        }

        var draftId = await CloneAsync(builder, doc, ct);

        // Після клону на джерелі: M2 знято, M3 рядка 2 прив'язано наново.
        CellSourceBinding added;
        await using (var db = builder.CreateContext())
        {
            var source = await db.CellSourceBindings.SingleAsync(b => b.Id == removed.Id, ct);
            source.Deactivate(later);
            var mapId = await CellSourceBindingTestKit.RawFieldMapAsync(db, doc.MonthColumnDefIds[2]);
            added = CellSourceBinding.Create(
                mapId, doc.TableDefId, doc.MonthColumnDefIds[2], row2, AggregationKind.Sum, isStep: false,
                CellWindowSpec.CalendarMonth, allowManualOverride: false, await CellSourceBindingTestKit.AnyUserIdAsync(db), later);
            db.CellSourceBindings.Add(added);
            await db.SaveChangesAsync(ct);
        }

        await using (var db = builder.CreateContext())
        {
            var userId = await CellSourceBindingTestKit.AnyUserIdAsync(db);
            var store = new TemplateVersionStore(db);
            await store.ReconcileCellBindingsAsync(draftId, userId, later.AddHours(1), ct);

            // Повтор нічого не міняє: додана копія вже є, знята вже знята.
            await store.ReconcileCellBindingsAsync(draftId, userId, later.AddHours(2), ct);
        }

        await using var check = builder.CreateContext();
        var draftTable = await TableOfAsync(check, draftId, ct);
        var codes = await check.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == draftTable || c.TableDefId == doc.TableDefId)
            .ToDictionaryAsync(c => c.Id, c => c.Code, ct);
        var draft = await check.CellSourceBindings.AsNoTracking().Where(b => b.TableDefId == draftTable).ToListAsync(ct);

        Assert.Equal(3, draft.Count);
        Assert.True(Assert.Single(draft, b => codes[b.ColumnDefId] == codes[kept.ColumnDefId]).IsActive);
        var gone = Assert.Single(draft, b => codes[b.ColumnDefId] == codes[removed.ColumnDefId]);
        Assert.False(gone.IsActive);
        Assert.Equal(later.AddHours(1), gone.ModifiedAt);
        var copy = Assert.Single(draft, b => codes[b.ColumnDefId] == codes[added.ColumnDefId]);
        Assert.True(copy.IsActive);
        Assert.Equal(row2, copy.RowKey);
        Assert.Equal(added.EntityFieldMapId, copy.EntityFieldMapId);
        Assert.Equal(AggregationKind.Sum, copy.Aggregation);
        Assert.False(copy.AllowManualOverride);
        Assert.Equal(later.AddHours(1), copy.CreatedAt);
    }

    private static async Task<int> CloneAsync(TestDocumentBuilder builder, TestDocument doc, CancellationToken ct)
    {
        await using var db = builder.CreateContext();
        var userId = await CellSourceBindingTestKit.AnyUserIdAsync(db);
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        return await new TemplateVersionStore(db).CloneAsync(
            doc.TemplateVersionId, $"9.{tag.GetHashCode() & 0xFFF}.{tag.GetHashCode() & 0xFF}.1", userId, Now, ct);
    }

    private static Task<int> TableOfAsync(EcrDbContext db, int versionId, CancellationToken ct)
        => db.TableDefs.AsNoTracking()
            .Where(t => db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == versionId))
            .Select(t => t.Id)
            .SingleAsync(ct);
}
