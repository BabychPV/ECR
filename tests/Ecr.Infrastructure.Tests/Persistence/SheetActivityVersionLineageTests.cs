using Ecr.Application.Audit;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// B73 (V-4 для журналу аркуша): журнал дій аркуша НЕ обривається на переносі проєкту між версіями шаблону.
/// <c>aud.CellChange</c> незмінний і лишається на Id колонок старої версії; межі журналу — видимі колонки поточної версії
/// разом з їхнім родоводом (<see cref="ColumnPathMapper.LineageAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// Стан «після переносу» відтворено напряму (як <see cref="CellHistoryVersionLineageTests"/>): документ на версії V, рядки
/// журналу — на колонках попередньої версії P того самого шаблону з тими самими кодами. У P є ще таблиця з ІНШИМ кодом і
/// колонкою коду C1 — її правка в журнал аркуша не потрапляє (шлях, а не код).
/// </para>
/// <para>
/// Справжні <see cref="GetSheetActivityHandler"/>, <see cref="SheetActivityQuery"/>, <see cref="AuditReader"/>,
/// <see cref="ColumnPathMapper"/> і межі читання <see cref="AccessDecisionService"/>; підмінено лише побудову профілю.
/// Без фіксу перший тест червоний: журнал — лише «8».
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class SheetActivityVersionLineageTests(SqlServerFixture sql) : IDisposable
{
    private const int UserId = 1;

    /// <summary>Тестовий період далеко від реальних (правило: 2099xx).</summary>
    private const int Key = 209910;

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    /// <inheritdoc />
    public void Dispose() => _memory.Dispose();

    private sealed record World(TestDocument Doc, string RowKey, int C0, int C1, int P0, int P1, int PX);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task Журнал_аркуша_після_переносу_показує_правки_до_нього()
    {
        var world = await ArrangeAsync();
        await AuditAsync(world);

        var items = await ActivityAsync(world, Reader(world));

        // Нова правка (Id версії V), правки до переносу (Id тих самих колонок у P); найновіша першою.
        Assert.Equal(["8", "7", "a"], items.Select(i => i.NewValue));
        Assert.Equal([world.C1, world.P1, world.P0], items.Select(i => i.ColumnDefId!.Value));

        // ⛔ Той самий код колонки в ІНШІЙ таблиці версії P («99») — не правка цього аркуша.
        Assert.DoesNotContain(items, i => i.ColumnDefId == world.PX);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task Deny_колонки_ховає_і_її_правки_до_переносу_диференційно()
    {
        var world = await ArrangeAsync();
        await AuditAsync(world);

        // Той самий запит; різниться лише Deny C1: родовід розширюється лише від ВИДИМИХ колонок.
        var allowed = await ActivityAsync(world, Reader(world));
        var denied = await ActivityAsync(world, Reader(world).Deny(ResourceKind.Column, world.C1));

        Assert.Contains(allowed, i => i.ColumnDefId == world.P1);
        Assert.Equal(["a"], denied.Select(i => i.NewValue));
    }

    /// <summary>
    /// ✎ B102: рядки «додано/видалено» (<c>aud.RowChange</c>) до переносу лежать на <c>TableDefId</c> версії P — журнал
    /// аркуша їх показує: та сама таблиця (шлях) у P і таблиця RN версії P, перейменована при
    /// переносі в R2 (пара <c>cfg.ColumnRename</c>). Таблиця з іншим кодом у P (OT) — не цього аркуша.
    /// F183: the R2 of version P is not here either. RN has taken its code with the move, so that one was dropped and is another table.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    public async Task B102_Журнал_рядків_після_переносу_показує_рядки_до_нього()
    {
        var world = await ArrangeAsync();
        var rows = await ArrangeRowTablesAsync(world);
        await RowAuditAsync(world, rows);

        var items = await RowActivityAsync(world, Reader(world));

        // Найновіший першим: «rC» (таблиця V), «rN» (RN@P → R2@V), «rA» (та сама таблиця @P).
        Assert.Equal(["rC", "rN", "rA"], items.Select(i => i.RowKey));
        Assert.DoesNotContain(items, i => i.RowKey == "rX");
    }

    /// <summary>
    /// ✎ B102, диференційно: Deny таблиці R2 поточної версії ховає і її рядки до переносу (RN@P) — родовід
    /// розширюється лише від ВИДИМИХ таблиць. Решта запиту та сама.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task B102_Deny_таблиці_ховає_і_її_рядки_до_переносу_диференційно()
    {
        var world = await ArrangeAsync();
        var rows = await ArrangeRowTablesAsync(world);
        await RowAuditAsync(world, rows);

        var allowed = await RowActivityAsync(world, Reader(world));
        var denied = await RowActivityAsync(world, Reader(world).Deny(ResourceKind.Table, rows.R2));

        Assert.Contains(allowed, i => i.RowKey == "rN");
        Assert.Equal(["rC", "rA"], denied.Select(i => i.RowKey));
    }

    /// <summary>
    /// B127: перейменування RN → R2 застосував перенос ІНШОГО проєкту тих самих версій шаблону — рядки RN@P у журнал
    /// аркуша цього документа не потрапляють; решта (R2@P, та сама таблиця @P) — як у B102. Мутація: передати
    /// <c>null</c> замість документа в <c>TableLineageAsync</c> (<c>GetSheetActivityHandler.WithTableLineageAsync</c>) → «rN» є.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B127")]
    public async Task B127_Журнал_рядків_не_бере_перейменування_таблиці_чужого_проєкту()
    {
        var world = await ArrangeAsync();
        var foreign = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(Key, columnCount: 1, rowCount: 1);
        var rows = await ArrangeRowTablesAsync(world, foreign.ProjectId);
        await RowAuditAsync(world, rows);

        var items = await RowActivityAsync(world, Reader(world));

        Assert.Equal(["rC", "rB", "rA"], items.Select(i => i.RowKey));
    }

    /// <summary>
    /// The project stands on both versions, the months before this one on the former. A change of this month lies under a column of the former version: it is
    /// there when what that column is in the version of the month is readable, for the history of the sheet by either id and for the journal. A change of a
    /// month of the former version is not touched by what is closed on the later one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task A_change_is_shown_by_the_version_its_month_stands_on()
    {
        const int formerMonth = 209901;
        var world = await ArrangeAsync();
        await AuditAsync(world);
        int formerSheet;
        await using (var db = CreateContext())
        {
            var former = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == world.P0)
                .Join(db.TableDefs, c => c.TableDefId, t => t.Id, (_, t) => t.SheetDefId)
                .Join(db.SheetDefs, id => id, s => s.Id, (_, s) => new { s.Id, s.TemplateVersionId }).SingleAsync();
            formerSheet = former.Id;
            db.ProjectTemplateVersions.AddRange(
                new ProjectTemplateVersion(world.Doc.ProjectId, world.Doc.TemplateId, formerMonth, former.TemplateVersionId),
                new ProjectTemplateVersion(world.Doc.ProjectId, world.Doc.TemplateId, Key, world.Doc.TemplateVersionId));
            await db.SaveChangesAsync();
            var at = DateTime.UtcNow.AddDays(-302);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange
                    (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                VALUES ({at}, {formerMonth}, {world.Doc.DocumentId}, {world.Doc.RowIds[0]}, {world.RowKey}, {world.P1},
                        NULL, {"1"}, {UserId}, N'UserEdit')
                """);
        }

        AccessBuilder Closed() => Reader(world).Deny(ResourceKind.Column, world.C1);
        async Task<IEnumerable<string?>> SheetAsync(AccessBuilder reader, int sheet)
            => (await ActivityAsync(world, reader, sheetDefId: sheet)).Select(i => i.NewValue);

        Assert.Equal(["8", "7", "a"], await SheetAsync(Reader(world), world.Doc.SheetDefId));
        Assert.Equal(["8", "7", "99", "a"], await SheetAsync(Reader(world), formerSheet));
        Assert.Equal(["a"], await SheetAsync(Closed(), world.Doc.SheetDefId));
        Assert.Equal(["a"], await SheetAsync(Closed(), formerSheet));
        await Assert.ThrowsAsync<NotFoundException>(
            () => SheetAsync(Reader(world).Deny(ResourceKind.Sheet, world.Doc.SheetDefId), formerSheet));

        Assert.Equal(["8", "7", "99", "a", "1"], await JournalAsync(world, Reader(world), columnDefId: null));
        Assert.Equal(["a", "1"], await JournalAsync(world, Closed(), columnDefId: null));
        Assert.Equal(["8", "7", "1"], await JournalAsync(world, Reader(world), world.C1));
        Assert.Equal(["1"], await JournalAsync(world, Closed(), world.C1));
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    /// <summary>Таблиці журналу рядків: P-таблиця тим самим шляхом, R2 (V і P), RN@P (перейменована в R2@V), OT@P.</summary>
    private sealed record RowWorld(int PTable, int R2, int PR2, int PRN, int POT);

    private async Task<RowWorld> ArrangeRowTablesAsync(World world, int? renameProject = null)
    {
        var tag = world.Doc.SheetCode["SHEET".Length..];
        await using var db = CreateContext();

        var vSheet = world.Doc.SheetDefId;
        var pTable = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == world.P0).Select(c => c.TableDefId).SingleAsync();
        var pOt = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == world.PX).Select(c => c.TableDefId).SingleAsync();
        var pSheet = await db.TableDefs.AsNoTracking().Where(t => t.Id == pTable).Select(t => t.SheetDefId).SingleAsync();

        var r2Code = $"R2_{tag}";
        var r2Columns = await TableAsync(db, vSheet, r2Code, "K");
        var pr2Columns = await TableAsync(db, pSheet, r2Code, "K");
        var prnColumns = await TableAsync(db, pSheet, $"RN_{tag}", "K");

        // Перейменування таблиці RN → R2 при переносі P → V зберігається парою колонок (VersionMigrationRenames).
        db.ColumnRenames.Add(new ColumnRename(prnColumns[0], r2Columns[0]));

        // ✎ B127: пару застосував перенос проєкту ЦЬОГО документа.
        db.ColumnRenameProjects.Add(new ColumnRenameProject(prnColumns[0], r2Columns[0], renameProject ?? world.Doc.ProjectId));
        await db.SaveChangesAsync();

        var tableOf = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.Id == r2Columns[0] || c.Id == pr2Columns[0] || c.Id == prnColumns[0])
            .ToDictionaryAsync(c => c.Id, c => c.TableDefId);
        return new RowWorld(pTable, tableOf[r2Columns[0]], tableOf[pr2Columns[0]], tableOf[prnColumns[0]], pOt);
    }

    /// <summary>
    /// Журнал рядків після переносу: «rA» на таблиці P тим самим шляхом, «rX» на OT@P, «rB» на R2@P, «rN» на RN@P,
    /// «rC» на таблиці документа версії V. Незмінний (тригер) — на власному документі, 2099, ~300 днів тому.
    /// </summary>
    private async Task RowAuditAsync(World world, RowWorld rows)
    {
        var now = DateTime.UtcNow.AddDays(-296);
        await using var db = CreateContext();
        foreach (var (table, key, at) in new[]
                 {
                     (rows.PTable, "rA", now.AddDays(-5)),
                     (rows.POT, "rX", now.AddDays(-4)),
                     (rows.PR2, "rB", now.AddDays(-3)),
                     (rows.PRN, "rN", now.AddDays(-2)),
                     (world.Doc.TableDefId, "rC", now.AddDays(-1)),
                 })
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.RowChange
                    (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action,
                     ChangedByUserId, Origin, CorrelationId)
                VALUES ({at}, {world.Doc.DocumentId}, {Key}, 0, {table}, {world.Doc.RowIds[0]}, {key}, 1,
                        {UserId}, N'UserEdit', NULL)
                """);
        }
    }

    private Task<IReadOnlyList<SheetActivityItem>> RowActivityAsync(World world, AccessBuilder reader)
        => ActivityAsync(world, reader, SheetActivityKinds.RowChange);

    private static AccessBuilder Reader(World world)
        => new AccessBuilder { UserId = UserId }
            .Grant(ResourceKind.Project, world.Doc.ProjectId, GrantLevel.Write)
            .Permission(GetSheetActivityHandler.Permission);

    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(Key, columnCount: 2, rowCount: 1);
        var tag = doc.SheetCode["SHEET".Length..];

        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        await db.SaveChangesAsync();

        var tableCode = await db.TableDefs.AsNoTracking().Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var codes = await db.ColumnDefs.AsNoTracking()
            .Where(c => doc.ColumnDefIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code);
        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        var c0 = doc.ColumnDefIds[0];
        var c1 = doc.ColumnDefIds[1];

        // Попередня версія P: той самий аркуш і таблиця з тими самими колонками, плюс інша таблиця з колонкою коду C1.
        var v = new TemplateVersion(doc.TemplateId, $"0.9.0.{tag}", 1, DateTime.UtcNow, doc.TemplateVersionId);
        db.TemplateVersions.Add(v);
        await db.SaveChangesAsync();
        var pSheet = new SheetDef(v.Id, EcrCode.Create(doc.SheetCode), Name("Sheet"), 1);
        db.SheetDefs.Add(pSheet);
        await db.SaveChangesAsync();

        var p = await TableAsync(db, pSheet.Id, tableCode, codes[c0], codes[c1]);
        var px = (await TableAsync(db, pSheet.Id, $"OT_{tag}", codes[c1]))[0];

        return new World(doc, rowKey, c0, c1, p[0], p[1], px);
    }

    private static async Task<IReadOnlyList<int>> TableAsync(
        EcrDbContext db, int sheetId, string tableCode, params string[] columnCodes)
    {
        var table = new TableDef(
            sheetId, EcrCode.Create(tableCode), Name("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();

        var columns = columnCodes
            .Select((code, i) => new ColumnDef(table.Id, EcrCode.Create(code), Name(code), i + 1, CellDataType.String))
            .ToList();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();

        return [.. columns.Select(c => c.Id)];
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>
    /// Журнал після переносу (людські правки, у вікні журналу аркуша від поточного моменту): «a» на C0 версії P,
    /// «99» на колонці коду C1 в іншій таблиці P, «7» на C1 версії P, «8» на C1 версії V.
    /// </summary>
    /// <remarks>
    /// Прибирання (retro 375): <c>aud.CellChange</c> незмінний (тригер), тож рядки не видаляються — вони лежать на
    /// власному <c>DocumentId</c> і періоді 2099, а час — ~300 днів тому (усередині вікна журналу аркуша, 396 днів, але
    /// далеко від «останніх змін», які читають інші тести спільної бази). Інший стан тест не змінює: версії шаблону й
    /// склад — лише свого шаблону й документа.
    /// </remarks>
    private async Task AuditAsync(World world)
    {
        var now = DateTime.UtcNow.AddDays(-296);
        await using var db = CreateContext();
        foreach (var (column, value, at) in new[]
                 {
                     (world.P0, "a", now.AddDays(-4)),
                     (world.PX, "99", now.AddDays(-3)),
                     (world.P1, "7", now.AddDays(-2)),
                     (world.C1, "8", now.AddDays(-1)),
                 })
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange
                    (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                VALUES ({at}, {Key}, {world.Doc.DocumentId}, {world.Doc.RowIds[0]}, {world.RowKey}, {column},
                        NULL, {value}, {UserId}, N'UserEdit')
                """);
        }
    }

    private async Task<IReadOnlyList<SheetActivityItem>> ActivityAsync(
        World world, AccessBuilder reader, string kind = SheetActivityKinds.CellEdit, int? sheetDefId = null)
    {
        await using var db = CreateContext();
        var metadata = new MetadataCache(_memory, db);
        var (access, user) = Access(db, metadata, reader);

        var handler = new GetSheetActivityHandler(
            new GetDocumentHandler(new DocumentStore(db), access, user),
            new SheetActivityQuery(new AuditReader(db), new WorkflowStore(db), clock: null, rowChanges: new RowChangeAudit(db)),
            access, user,
            new Ecr.Application.Workflow.OutOfDateReasons(
                Substitute.For<IDocumentStore>(), Substitute.For<IProjectVersionTimeline>(), Substitute.For<IColumnPathMapper>()),
            monthRouter: null, metadata: metadata, columnPaths: new ColumnPathMapper(db));

        var page = await handler.HandleAsync(
            world.Doc.DocumentId, sheetDefId ?? world.Doc.SheetDefId, Key, byUserId: null, includeSystem: false, limit: 100,
            cursor: null, CancellationToken.None);
        return [.. page.Items.Where(i => i.Kind == kind)];
    }

    /// <summary>The values of the journal of the document, or of the history of one cell, without a month.</summary>
    private async Task<IReadOnlyList<string?>> JournalAsync(World world, AccessBuilder reader, int? columnDefId)
    {
        await using var db = CreateContext();
        var metadata = new MetadataCache(_memory, db);
        var (access, user) = Access(db, metadata, reader.Permission(GetCellChangesHandler.Permission));
        var handler = new GetCellChangesHandler(new AuditReader(db), access, user, metadata: metadata, columns: new ColumnPathMapper(db));
        var now = DateTime.UtcNow;
        var filter = new CellChangeFilter(now.AddDays(-310), now.AddDays(-290), world.Doc.DocumentId);
        if (columnDefId is not null)
        {
            filter = filter with { RowKey = world.RowKey, ColumnDefId = columnDefId };
        }

        return [.. (await handler.HandleAsync(filter, new CursorRequest(), CancellationToken.None)).Items.Select(i => i.NewValue)];
    }

    private static (IAccessDecisionService Access, ICurrentUser User) Access(EcrDbContext db, MetadataCache metadata, AccessBuilder reader)
    {
        var real = new AccessDecisionService(
            db, metadata, new AccessProfileCache(_memory), new TestClock(DateTime.UtcNow), Substitute.For<ICurrentUser>(),
            new WorkflowStore(db));
        var profile = reader.Build();

        // Межі читання — справжні; підмінено лише побудову профілю (ролей у базі тут немає).
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(c => real.CanReadDocumentAsync(c.ArgAt<AccessProfile>(0), c.ArgAt<long>(1), c.ArgAt<CancellationToken>(2)));
        access.DocumentProjectIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(c => real.DocumentProjectIdAsync(c.ArgAt<long>(0), c.ArgAt<CancellationToken>(1)));
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(c => real.ReadScopeAsync(c.ArgAt<AccessProfile>(0), c.ArgAt<long>(1), c.ArgAt<CancellationToken>(2)));

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return (access, user);
    }

    private EcrDbContext CreateContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);
}
