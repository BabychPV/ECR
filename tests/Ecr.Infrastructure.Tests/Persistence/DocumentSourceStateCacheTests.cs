// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceStateCacheTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ⚡ b32 docopen-followup (AC-2): відбиток стану джерела (<c>SourceStatesAsync</c>, ≈ 85 мс) submission-target читав на КОЖЕН
/// аркуш річного документа (×20 на відкритті). Тепер він один на документ-джерело × періоди × таблиці, поки не змінився токен
/// (штамп рядків, кількість і найбільший Id результатів, чинні прогони); чужий запис токен змінює — відбиток свіжий.
/// </summary>
/// <remarks>
/// Мутація: (1) кеш прибрати (<c>StateCache</c> не читати) — «двадцять читань» червоне; (2) токен без частини прогонів — «новий чинний
/// прогін» червоний; (3) токен сталий — обидва «зміна видна» червоні.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "b32-docopen-followup")]
public sealed class DocumentSourceStateCacheTests(SqlServerFixture sql)
{
    private const int March = SourceIssueWorld.March;

    [Fact]
    public async Task Двадцять_читань_відбитка_джерела_для_двадцяти_аркушів_рахують_його_один_раз()
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        DocumentSourceIssues.ClearStateCache();
        var first = await StatesAsync(world.Land.DocumentId);
        var computed = DocumentSourceIssues.StateComputations;

        for (var sheet = 0; sheet < 19; sheet++)
        {
            Assert.Equal(first, await StatesAsync(world.Land.DocumentId));
        }

        Assert.Equal(computed, DocumentSourceIssues.StateComputations);
        Assert.NotEqual("{}", first); // джерело знайдено — відбиток не порожній
    }

    [Fact]
    public async Task Новий_чинний_прогін_джерела_замість_попереднього_видно_одразу_відбиток_рахується_знову()
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        await AddCurrentRunAsync(world, supersedeOld: false);
        DocumentSourceIssues.ClearStateCache();
        _ = await StatesAsync(world.Land.DocumentId);
        var computed = DocumentSourceIssues.StateComputations;

        // Той самий набір рядків токена (один чинний прогін за період), лише інший Id — токен мусить це побачити.
        await AddCurrentRunAsync(world, supersedeOld: true);
        _ = await StatesAsync(world.Land.DocumentId);

        Assert.Equal(computed + 1, DocumentSourceIssues.StateComputations);
    }

    [Fact]
    public async Task Перший_чинний_прогін_джерела_видно_одразу_відбиток_рахується_знову()
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        DocumentSourceIssues.ClearStateCache();
        _ = await StatesAsync(world.Land.DocumentId);
        var computed = DocumentSourceIssues.StateComputations;

        await AddCurrentRunAsync(world, supersedeOld: false);
        _ = await StatesAsync(world.Land.DocumentId);

        Assert.Equal(computed + 1, DocumentSourceIssues.StateComputations);
    }

    private async Task AddCurrentRunAsync(SourceIssueWorld.World world, bool supersedeOld)
    {
        await using var db = sql.CreateContext();
        if (supersedeOld)
        {
            var source = world.Source.DocumentId;
            await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE DocumentId = {source} AND Status = N'Current'");
        }

        var run = new CalculationRun(world.Source.ProjectId, March, 5, new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc), world.Source.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        run.Complete(CalculationRun.CurrentStatus, new DateTime(2026, 12, 3, 9, 1, 0, DateTimeKind.Utc), null, null);
        await db.SaveChangesAsync();
    }
    [Fact]
    public async Task У_транзакції_відбиток_рахується_напряму_без_кешу()
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        DocumentSourceIssues.ClearStateCache();
        _ = await StatesAsync(world.Land.DocumentId);
        var computed = DocumentSourceIssues.StateComputations;

        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        _ = await new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db))
            .SourceStatesJsonAsync(world.Land.DocumentId, [March / 100], CancellationToken.None);

        Assert.Equal(computed + 1, DocumentSourceIssues.StateComputations);
        await transaction.RollbackAsync();
    }

    /// <summary>
    /// ✎ perf-live-doc96: у пакеті цілей подання (<see cref="Ecr.Application.Ports.ReadBatchMemo"/>) токен чинності читається
    /// раз на пакет — аркуші 2…20 беруть його з пам'яті пакета й дають той самий відбиток; поза пакетом пам'яті немає, і новий
    /// чинний прогін видно одразу (як і раніше). Мутація: прибрати <c>memo.GetOrAddAsync</c> — <c>Hits</c> = 0, червоне.
    /// </summary>
    [Fact]
    public async Task У_пакеті_токен_читається_раз_а_після_пакета_новий_прогін_видно()
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        DocumentSourceIssues.ClearStateCache();
        var outside = await StatesAsync(world.Land.DocumentId);

        using (Ecr.Application.Ports.ReadBatchMemo.Begin())
        {
            var memo = Ecr.Application.Ports.ReadBatchMemo.Current!;
            var recorder = new Jobs.CommandRecorder();
            for (var sheet = 0; sheet < 20; sheet++)
            {
                Assert.Equal(outside, await StatesAsync(world.Land.DocumentId, recorder));
            }

            // Two values are read by the first sheet and reused by the other 19: the token, and the tables of the source template
            // (SourceLinks.TableIdsByTemplateAsync).
            Assert.Single(recorder.Matching("CONCAT(N'R', s.P"));
            Assert.Single(recorder.Matching("INNER LOOP JOIN cfg.TemplateVersion AS v WITH (FORCESEEK) ON v.TemplateId = t.Id"));
            Assert.Equal(2 * 19, memo.Hits);
        }

        Assert.Null(Ecr.Application.Ports.ReadBatchMemo.Current);
        var computed = DocumentSourceIssues.StateComputations;
        await AddCurrentRunAsync(world, supersedeOld: false);
        _ = await StatesAsync(world.Land.DocumentId);
        Assert.Equal(computed + 1, DocumentSourceIssues.StateComputations);
    }

    private async Task<string> StatesAsync(long landDocumentId, Jobs.CommandRecorder? recorder = null)
    {
        await using var db = recorder is null ? sql.CreateContext() : sql.CreateContext(recorder);
        return await new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db))
            .SourceStatesJsonAsync(landDocumentId, [March / 100], CancellationToken.None);
    }
}
