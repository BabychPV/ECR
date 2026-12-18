// tests/Ecr.Infrastructure.Tests/Persistence/CalculationRowStatusDeadlockTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 2): паралельні транзакції завершення прогонів (кожна тримає X на СВОЄМУ рядку
/// <c>calc.CalculationRun</c>, як <c>SwitchCurrentRunAsync</c>, і пише статуси рядків) одна одну не блокують навхрест.
/// </summary>
/// <remarks>
/// Аудит 18.12, сценарій A3: 42 взаємоблокування на 250 прогонів, 60/60 графів — <c>insert bulk [calc].[CalculationRowStatus]</c>
/// (перевірка <c>FK_CRowStatus_Run</c> сканом <c>PK_CalculationRun</c>, S на чужих ключах). Мутація (локально): повернути
/// <c>SqlBulkCopy(CheckConstraints)</c> у <c>CalculationRowStatusStore.BulkInsertAsync</c> — тест червоний (1205).
/// </remarks>
[Collection("SqlServer")]
public sealed class CalculationRowStatusDeadlockTests(SqlServerFixture sql)
{
    private const int Finalisations = 50;
    private const int RowsPerRun = 600;

    private static readonly DateTime T0 = new(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "CALC-ENGINE-PERF-2")]
    public async Task П_ятдесят_паралельних_завершень_пишуть_статуси_рядків_без_взаємоблокувань()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202612);
        var runs = new List<long>();
        await using (var db = f.Builder.CreateContext())
        {
            for (var i = 0; i < Finalisations; i++)
            {
                runs.Add(await PurgeKit.AddRunAsync(db, f, "Running", T0.AddSeconds(i)));
            }
        }

        var deadlocks = 0;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = runs.Select(async run =>
        {
            await start.Task;
            await using var db = f.Builder.CreateContext();
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync();

                // Як транзакція завершення: X на своєму рядку прогону до коміту.
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE calc.CalculationRun SET ErrorMessage = NULL WHERE Id = {run}");
                await new CalculationRowStatusStore(db).WriteAsync(
                    run,
                    [.. Enumerable.Range(1, RowsPerRun).Select(r => new RowStatusInput(
                        f.Document.DocumentId, f.Document.TableInstanceId, $"R{r}", f.MethodologyId, RowCalculationReason.Counted))],
                    [f.Document.TableInstanceId], [], CancellationToken.None);
                await tx.CommitAsync();
            }
            catch (Exception ex) when (FindDeadlock(ex))
            {
                Interlocked.Increment(ref deadlocks);
            }
        }).ToList();

        start.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(0, deadlocks);
        await using var check = f.Builder.CreateContext();
        var written = await check.CalculationRowStatuses.CountAsync(s => runs.Contains(s.CalculationRunId));
        Assert.Equal(Finalisations * RowsPerRun, written);
    }

    private static bool FindDeadlock(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is SqlException { Number: 1205 })
            {
                return true;
            }
        }

        return false;
    }
}
