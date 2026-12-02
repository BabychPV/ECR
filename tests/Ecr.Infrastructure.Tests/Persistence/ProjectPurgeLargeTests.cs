using System.Diagnostics;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// b29 (project-delete-large, знахідка приймання project-delete AC-4): час видалення проєкту з ~200 Land-документами
/// виміряно лише на копії з одним документом. Тут — проєкт форми Land: 200 документів × 12 місяців × 6 рядків × 19 числових
/// колонок = ~274 тис. комірок (live HSE401_2026 — 292 437 комірок, 9,8 с в одній транзакції).
/// </summary>
/// <remarks>
/// Дані створюються виробничим кодом (<see cref="TestDocumentBuilder"/>, сутності <see cref="Document"/>,
/// <see cref="TableInstance"/>, <see cref="TableRow"/>) і пакетним завантажувачем комірок; видалення — виробничим
/// <see cref="ProjectPurgeStore"/>. Числа виводяться в протокол тесту (<c>output</c>): стіни за часом немає — час залежить
/// від машини; твердження — про ФОРМУ: порція не більша за бюджет комірок, перша порція лишає решту документів, повторне
/// читання фактів бачить лише залишок (продовження), кінець — порожньо.
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectPurgeLargeTests(ITestOutputHelper output) : IAsyncLifetime
{
    // ⛔ Власна база: ~274 тис. комірок × 2 тести перетинають стелю 192 МБ спільної тестової бази (TestDatabaseSizeTests).
    private readonly SqlServerFixture sql = SqlServerFixture.WithOwnDatabase("_purgelarge");

    public Task InitializeAsync() => sql.InitializeAsync();

    public Task DisposeAsync() => sql.DisposeAsync();

    private const int Documents = 200;
    private const int Months = 12;
    private const int RowsPerInstance = 6;
    private static readonly DateTime At = new(2026, 2, 3, 9, 0, 0, DateTimeKind.Utc);

    private sealed record Built(TestDocumentBuilder Builder, TestDocument Doc, long Cells);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Вимір_видалення_проєкту_200_документів_однією_транзакцією()
    {
        var built = await BuildProjectAsync();

        await using var db = built.Builder.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        var store = Store(db);

        var watch = Stopwatch.StartNew();
        var facts = (await store.ReadFactsAsync(built.Doc.ProjectId, lockForDelete: true, CancellationToken.None))!;
        var readMs = watch.ElapsedMilliseconds;

        watch.Restart();
        var result = await store.PurgeAsync(built.Doc.ProjectId, [.. facts.Documents.Select(d => d.DocumentId)], CancellationToken.None);
        await tx.CommitAsync();
        var purgeMs = watch.ElapsedMilliseconds;

        output.WriteLine(
            $"ОДНА ТРАНЗАКЦІЯ: documents={facts.Documents.Count} cells={result.Cells} read={readMs} мс; purge+commit={purgeMs} мс; "
            + $"на документ={purgeMs / (double)facts.Documents.Count:F1} мс; на 1000 комірок={purgeMs * 1000d / result.Cells:F1} мс; "
            + $"усі {facts.Documents.Count} документів під блокуванням до кінця транзакції");

        Assert.Equal(Documents, facts.Documents.Count);
        Assert.Equal(built.Cells, result.Cells);
        Assert.Equal(0, await ProjectCellsAsync(built));
    }

    /// <remarks>
    /// Мутація: у <c>PurgeProjectHandler.Portions</c> прибрати перевірку бюджету комірок (усе — одна порція) — перша
    /// перевірка червоніє (порція перевищує бюджет); у <c>PurgeDocumentsAsync</c> прибрати видалення документа — друга
    /// перевірка червоніє (фактів після першої порції стільки ж, скільки було).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Видалення_порціями_кожна_у_своїй_транзакції_продовжується_і_завершується()
    {
        var built = await BuildProjectAsync();

        ProjectPurgeFacts first;
        await using (var read = built.Builder.CreateContext())
        {
            first = (await Store(read).ReadFactsAsync(built.Doc.ProjectId, lockForDelete: false, CancellationToken.None))!;
        }

        var portions = PurgeProjectHandler.Portions(first.Documents);
        Assert.True(portions.Count > 1, $"порцій {portions.Count}: проєкт на {Documents} документів мусить ділитися");
        Assert.All(portions, p => Assert.True(
            p.Sum(d => d.Cells) <= PurgeProjectHandler.PortionCellBudget || p.Count == 1,
            $"порція {p.Sum(d => d.Cells)} комірок перевищує бюджет {PurgeProjectHandler.PortionCellBudget}"));
        Assert.Equal(Documents, portions.Sum(p => p.Count));

        var portionMs = new List<long>();
        var watch = new Stopwatch();
        long cells = 0;
        var firstPortion = true;
        foreach (var portion in portions)
        {
            await using var db = built.Builder.CreateContext();
            await using var tx = await db.Database.BeginTransactionAsync();
            watch.Restart();
            var result = await Store(db).PurgeDocumentsAsync(
                built.Doc.ProjectId, [.. portion.Select(d => d.DocumentId)], CancellationToken.None);
            await tx.CommitAsync();
            portionMs.Add(watch.ElapsedMilliseconds);
            cells += result.Cells;

            if (firstPortion)
            {
                firstPortion = false;

                // «Повторний запуск»: факти читаються заново і бачать лише залишок — видалення продовжиться з нього.
                await using var again = built.Builder.CreateContext();
                var remaining = (await Store(again).ReadFactsAsync(built.Doc.ProjectId, lockForDelete: false, CancellationToken.None))!;
                Assert.Equal(Documents - portion.Count, remaining.Documents.Count);
                Assert.DoesNotContain(remaining.Documents, d => portion.Any(p => p.DocumentId == d.DocumentId));
            }
        }

        await using (var db = built.Builder.CreateContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            watch.Restart();
            await Store(db).PurgeProjectRowsAsync(built.Doc.ProjectId, CancellationToken.None);
            await tx.CommitAsync();
            portionMs.Add(watch.ElapsedMilliseconds);
        }

        output.WriteLine(
            $"ПОРЦІЯМИ: portions={portions.Count} (+1 фінальна) documents={Documents} cells={cells}; бюджет порції={PurgeProjectHandler.PortionCellBudget} комірок; "
            + $"найдовша транзакція={portionMs.Max()} мс; сума={portionMs.Sum()} мс; "
            + $"комірок у найбільшій порції={portions.Max(p => p.Sum(d => d.Cells))}");

        Assert.Equal(built.Cells, cells);
        Assert.Equal(0, await ProjectCellsAsync(built));
        await using var check = built.Builder.CreateContext();
        Assert.Equal(0, await check.Projects.LongCountAsync(p => p.Id == built.Doc.ProjectId));
        Assert.Equal(0, await check.Documents.LongCountAsync(d => d.ProjectId == built.Doc.ProjectId));
    }

    private async Task<Built> BuildProjectAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 20, rowCount: RowsPerInstance);
        for (var m = 2; m <= Months; m++)
        {
            await builder.AddPeriodAsync(doc, new PeriodKey(202600 + m));
        }

        List<(string Key, int Ordinal)> rowKeys;
        await using (var db = builder.CreateContext())
        {
            var loaded = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == 202601 && r.TableInstanceId == doc.TableInstanceId)
                .OrderBy(r => r.Ordinal).Select(r => new { r.RowKeyValue, r.Ordinal }).ToListAsync();
            rowKeys = [.. loaded.Select(x => (x.RowKeyValue, x.Ordinal))];
        }

        var docIds = new List<long> { doc.DocumentId };
        await using (var db = builder.CreateContext())
        {
            var tag = Guid.NewGuid().ToString("N")[..8];
            var extra = Enumerable.Range(1, Documents - 1).Select(i => new Document(doc.ProjectId, $"PL{tag}{i}", 1, At)).ToList();
            db.Documents.AddRange(extra);
            await db.SaveChangesAsync();
            docIds.AddRange(extra.Select(d => d.Id));
        }

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceCount = Documents * Months - 1;
        var firstInstanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", instanceCount, CancellationToken.None);
        var firstRowId = await loader.ReserveIdsAsync("doc.TableRowSeq", instanceCount * rowKeys.Count, CancellationToken.None);
        await using (var db = builder.CreateContext())
        {
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            long instanceId = firstInstanceId;
            long rowId = firstRowId;
            for (var d = 0; d < Documents; d++)
            {
                for (var m = 1; m <= Months; m++)
                {
                    if (d == 0 && m == 1)
                    {
                        continue;
                    }

                    var key = new PeriodKey(202600 + m);
                    db.TableInstances.Add(new TableInstance(key, instanceId, docIds[d], doc.TableDefId, At));
                    foreach (var (rowKey, ordinal) in rowKeys)
                    {
                        db.TableRows.Add(new TableRow(key, rowId++, instanceId, RowKey.Create(rowKey), ordinal, At));
                    }

                    instanceId++;
                }
            }

            await db.SaveChangesAsync();
        }

        await using (var db = builder.CreateContext())
        {
            // Числові комірки в кожному рядку проєкту (колонка 1 — рядкова), крім уже заповнених будівником.
            db.Database.SetCommandTimeout(600);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
                SELECT r.PeriodKey, r.Id, c.Id, {doc.TableDefId}, CAST(r.Ordinal % 97 AS decimal(18, 4)) + c.Ordinal
                  FROM doc.TableInstance AS ti
                  JOIN doc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id
                  JOIN cfg.ColumnDef AS c ON c.TableDefId = {doc.TableDefId} AND c.DataType = 2
                 WHERE ti.TableDefId = {doc.TableDefId}
                   AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS x
                                    WHERE x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id AND x.ColumnDefId = c.Id)
                """);
        }

        var built = new Built(builder, doc, 0);
        var cells = await ProjectCellsAsync(built);
        Assert.True(cells > 250_000, $"комірок {cells}: синтетика мусить бути співмірна з live (292 437)");
        return built with { Cells = cells };
    }

    private async Task<long> ProjectCellsAsync(Built built)
    {
        await using var db = built.Builder.CreateContext();
        return await db.Database.SqlQuery<long>($"""
            SELECT COUNT_BIG(*) AS Value FROM doc.CellValue AS c
              JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              JOIN doc.Document AS d ON d.Id = i.DocumentId WHERE d.ProjectId = {built.Doc.ProjectId}
            """).SingleAsync();
    }

    private static ProjectPurgeStore Store(EcrDbContext db)
    {
        var snapshot = new DependencyGraphSnapshot("test", [], [], [], [], [], []);
        var graph = Substitute.For<IDependencyGraphProvider>();
        graph.GetAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        graph.GetFreshAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        return new ProjectPurgeStore(db, new DocumentDeletionStore(db), new ProjectStore(db), graph);
    }
}
