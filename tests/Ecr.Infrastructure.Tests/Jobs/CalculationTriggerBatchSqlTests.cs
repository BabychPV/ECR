// tests/Ecr.Infrastructure.Tests/Jobs/CalculationTriggerBatchSqlTests.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-calc-trigger-batch (AC-1, AC-2, AC-R) на СПРАВЖНІХ сховищах: пакетна постановка
/// (<see cref="CalculationTrigger.RequestManyAsync(IReadOnlyCollection{CalculationTarget}, CascadeOrigins, CancellationToken)"/>) ставить ті самі задачі, що поштучна, а звернень до SQL робить стільки ж на
/// 1, 10 і 100 документів пакета (поштучно — ≈ 4 на документ). Документи — копії одного ланцюга (<c>INSERT … SELECT</c>), склад
/// аркушів із копіями (RS), частина документів затверджена повністю (B79: задачі немає), частина — подана.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНИЙ ДОКАЗ (локально): у <c>CalculationTrigger.RequestManyAsync</c> читати архів поштучно
/// (<c>IsDocumentProjectArchivedOrArchivingAsync</c> у циклі) → храповик кількості червоний (росте з N); прибрати
/// <c>AllApproved</c> → рівність червона (затверджені документи отримують задачу).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "integ-calc-trigger-batch")]
public sealed class CalculationTriggerBatchSqlTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly DateTime Now = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Fact]
    [Trait("Finding", "B79")]
    public async Task Пакет_на_справжніх_сховищах_ставить_те_саме_що_поштучно_без_затверджених()
    {
        var (builder, chain, documents) = await ArrangeAsync(24);
        var targets = documents.Select(d => new CalculationTarget(d, chain.PeriodKey)).ToList();

        var single = new List<string>();
        await using (var db = builder.CreateContext())
        {
            var trigger = Trigger(db, Recording(single));
            foreach (var target in targets)
            {
                await trigger.RequestAsync(target.DocumentId, target.PeriodKey, CancellationToken.None);
            }
        }

        var batch = new List<string>();
        await using (var db = builder.CreateContext())
        {
            await Trigger(db, Recording(batch)).RequestManyAsync(targets, CascadeOrigins.System, CancellationToken.None);
        }

        Assert.Equal(single.Order(StringComparer.Ordinal), batch.Order(StringComparer.Ordinal));

        // B79: кожен четвертий документ затверджено повністю (оригінал і копія) — задачі немає; решта — є.
        var approved = documents.Where((_, i) => i % 4 == 0).ToHashSet();
        Assert.Equal(documents.Count - approved.Count, batch.Count);
        Assert.DoesNotContain(batch, b => approved.Any(d => b.StartsWith(CalculationTrigger.AutoTargetOf(d, chain.PeriodKey) + "|", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Звернень_до_SQL_на_пакет_стільки_ж_на_1_10_і_100_документів()
    {
        var (builder, chain, documents) = await ArrangeAsync(100);

        var batch = new Dictionary<int, int>();
        var single = new Dictionary<int, int>();
        foreach (var n in new[] { 1, 10, 100 })
        {
            var targets = documents.Take(n).Select(d => new CalculationTarget(d, chain.PeriodKey)).ToList();
            batch[n] = await CountAsync(builder, trigger => trigger.RequestManyAsync(targets, CascadeOrigins.System, CancellationToken.None));
            single[n] = await CountAsync(builder, async trigger =>
            {
                foreach (var target in targets)
                {
                    await trigger.RequestAsync(target.DocumentId, target.PeriodKey, CancellationToken.None);
                }
            });
            output.WriteLine($"N={n}: batch {batch[n]} SQL, single {single[n]} SQL");
        }

        // ⛔ Стала кількість на пакет: стан, архів, склад, копії, аркуші — по одному зверненню (один період).
        Assert.Equal(batch[1], batch[10]);
        Assert.Equal(batch[1], batch[100]);
        Assert.InRange(batch[100], 1, 5);

        // Контраст: поштучно — росте з N (інакше храповик нічого не доводить).
        Assert.True(single[100] >= 3 * 100, $"поштучно на 100 документів лише {single[100]} звернень");
    }

    /// <remarks>
    /// ✎ Черга в БД (<c>Jobs:Queue:Mode=Database</c>): ті самі задачі в <c>itg.JobProgress</c>, що поштучно, і сталі звернення
    /// на пакет разом із постановкою (поштучно — + 2 на документ). Мутація «пакет постановки поштучно» → храповик червоний.
    /// </remarks>
    [Fact]
    public async Task Черга_в_БД_пакет_ставить_ті_самі_задачі_сталими_зверненнями()
    {
        // Документ 0 затверджено (B79: задачі немає) — пакети починаються з документа 1, щоб N = 1 теж ставив задачу.
        var (builder, chain, documents) = await ArrangeAsync(101);
        var batch = new Dictionary<int, int>();
        foreach (var n in new[] { 1, 10, 100 })
        {
            var targets = documents.Skip(1).Take(n).Select(d => new CalculationTarget(d, chain.PeriodKey)).ToList();
            await CountAsync(builder, async trigger =>
            {
                foreach (var target in targets)
                {
                    await trigger.RequestAsync(target.DocumentId, target.PeriodKey, CancellationToken.None);
                }
            }, DbQueue);
            var single = await QueuedAsync(builder, documents, purge: true);

            batch[n] = await CountAsync(builder, trigger => trigger.RequestManyAsync(targets, CascadeOrigins.System, CancellationToken.None), DbQueue);
            var batched = await QueuedAsync(builder, documents, purge: true);

            output.WriteLine($"DB queue N={n}: batch {batch[n]} SQL, {batched.Count} jobs");
            Assert.Equal(single, batched);
            Assert.NotEmpty(batched);
        }

        Assert.Equal(batch[1], batch[10]);
        Assert.Equal(batch[1], batch[100]);
    }

    private static IBackgroundJobScheduler DbQueue(EcrDbContext db)
        => new DbBackgroundJobScheduler(
            new DbJobQueue(db, new SystemClock()),
            new QuartzJobScheduler(null, new JobProgressStore(db), new SystemClock()),
            new JobQueueSignal());

    /// <summary>Задачі документів у черзі в БД (ціль, стан, payload, автор), потім — прибрати їх.</summary>
    private static async Task<List<string>> QueuedAsync(TestDocumentBuilder builder, List<long> documents, bool purge)
    {
        await using var db = builder.CreateContext();
        var rows = await db.JobProgresses.AsNoTracking()
            .Where(j => j.Lane != null && j.DocumentId != null && documents.Contains(j.DocumentId.Value))
            .Select(j => j.TargetKey + "|" + j.State + "|" + j.Payload + "|" + j.CreatedByUserId)
            .ToListAsync();
        if (purge)
        {
            await db.JobProgresses.Where(j => j.Lane != null && j.DocumentId != null && documents.Contains(j.DocumentId.Value))
                .ExecuteDeleteAsync();
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static async Task<int> CountAsync(
        TestDocumentBuilder builder, Func<CalculationTrigger, Task> act, Func<EcrDbContext, IBackgroundJobScheduler>? jobs = null)
    {
        await using var db = builder.CreateContext();
        var trigger = Trigger(db, jobs?.Invoke(db) ?? Recording([]));
        await db.Database.OpenConnectionAsync();
        var tally = new CommandTally();
        using var counter = new SqlClientCommandCounter(tally, _ => Measuring.Value is { Value: true });
        Measuring.Value = new StrongBox<bool>(true);
        try
        {
            await act(trigger);
        }
        finally
        {
            Measuring.Value!.Value = false;
        }

        counter.AssertObserved();
        return tally.Snapshot().Total;
    }

    private static CalculationTrigger Trigger(EcrDbContext db, IBackgroundJobScheduler jobs)
        => new(jobs, new PeriodStore(db), new WorkflowStore(db), new DocumentStore(db), new DocumentSheetCopyStore(db));

    /// <summary>Черга — підробка, що пише «ціль|payload|автор» кожної постановки (звернень до SQL не робить).</summary>
    private static IBackgroundJobScheduler Recording(List<string> queued)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(ci =>
            {
                queued.Add($"{ci.ArgAt<string>(0)}|{JsonSerializer.Serialize(ci.ArgAt<object?>(1), JsonSerializerOptions.Web)}|{ci.ArgAt<int?>(3)}");
                return Task.FromResult($"IRecalculationJob~{ci.ArgAt<string>(0)}");
            });
        return jobs;
    }

    /// <summary>
    /// Ланцюг + <paramref name="count"/> − 1 копій документа (той самий проєкт і період, відкритий); у кожного — склад з аркуша
    /// ланцюга, кожен третій — з копією аркуша; кожен четвертий затверджено повністю, кожен п'ятий — подано.
    /// </summary>
    private async Task<(TestDocumentBuilder Builder, TestDocument Chain, List<long> Documents)> ArrangeAsync(int count)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await builder.OpenPeriodAsync(chain);

        await using var db = builder.CreateContext();
        var prefix = $"TB{Guid.NewGuid():N}"[..12];
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(@prefix, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                           FROM sys.all_objects) AS n
             WHERE d.Id = @doc;
            """,
            new SqlParameter("@prefix", prefix),
            new SqlParameter("@count", count - 1),
            new SqlParameter("@doc", chain.DocumentId));

        var documents = await db.Documents
            .Where(d => d.ProjectId == chain.ProjectId)
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .ToListAsync();
        Assert.Equal(count, documents.Count);

        var originals = documents.Select(d => new DocumentSheet(d, chain.SheetDefId)).ToList();
        db.DocumentSheets.AddRange(originals);
        await db.SaveChangesAsync();

        var copies = originals.Where((_, i) => i % 3 == 0).ToDictionary(o => o.DocumentId, o => o.CreateCopy(2));
        db.DocumentSheets.AddRange(copies.Values);
        await db.SaveChangesAsync();

        for (var i = 0; i < documents.Count; i++)
        {
            var document = documents[i];
            if (i % 4 != 0 && i % 5 != 0)
            {
                continue;
            }

            var sheets = new List<ApprovalState> { new(document, chain.SheetDefId, chain.PeriodKey.Value) };
            if (copies.TryGetValue(document, out var copy))
            {
                sheets.Add(new ApprovalState(document, chain.SheetDefId, chain.PeriodKey.Value, copy.Id));
            }

            foreach (var sheet in sheets)
            {
                sheet.Submit(userId: 5, Now);
                if (i % 4 == 0)
                {
                    sheet.Approve(userId: 6, Now);
                }
            }

            db.ApprovalStates.AddRange(sheets);
        }

        await db.SaveChangesAsync();
        return (builder, chain, documents);
    }
}
