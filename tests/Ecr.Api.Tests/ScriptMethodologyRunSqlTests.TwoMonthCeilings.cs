using System.Collections.Concurrent;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ DESIGN-calc-speedup (Lane 1, AC-4, огляд RETURN №1): стелі «на ЗАДАЧУ, а не на період» на РЕАЛЬНОМУ SQL Server —
/// одна справжня задача перерахунку документа за ДВА відкриті місяці (рік без названого періоду, два прогони-періоди):
/// lookup-довідники 1 запит, масштаби виходів 1 запит, джерело знімків довідників (<c>FOR SYSTEM_TIME AS OF</c>) — одне
/// читання на набір довідників на задачу.
/// </summary>
/// <remarks>
/// Джерело знімків рахується за запитом первинних ключів довідників (<c>cfg.RegistryKeyDef</c>) — його
/// <c>RegistrySnapshotLoader.LoadSourceAsync</c> робить рівно раз на завантаження.
/// ⛔ Мутації (локально, не в коміті): <c>RegistrySnapshotCache.GetOrLoadAsync</c> без делегування в кеш задачі —
/// джерело 2 (по одному на місяць) → червоне; <c>JobBatchedReads</c> без кешу задачі — lookup/масштаби 2 × 3 → червоне.
/// </remarks>
public sealed partial class ScriptMethodologyRunSqlTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Задача_за_два_місяці_lookup_масштаби_і_джерело_довідників_раз_на_задачу()
    {
        const int methodologies = 3;
        var f = await ArrangeAsync(209908);
        await InsertValuesAsync(f, ("gas", 10m), ("gas", 5m), ("oil", 7m));

        // Другий відкритий місяць того самого документа з тими самими рядками й входами.
        var second = await f.Builder.AddPeriodInstanceAsync(f.Document, new PeriodKey(209909));
        await using (var db = f.Builder.CreateContext())
        {
            var period = await db.Periods.SingleAsync(
                p => p.ProjectId == f.Document.ProjectId && p.PeriodKeyValue == 209909);
            period.AdvanceTo(PeriodState.Open, Now);
            for (var i = 0; i < second.RowIds.Count; i++)
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(second.PeriodKey, second.RowIds[i], f.Document.ColumnDefIds[0]),
                    f.Document.TableDefId, new CellValueData { ValueString = "gas" }));
                db.CellValues.Add(new CellValue(
                    new CellAddress(second.PeriodKey, second.RowIds[i], f.Document.ColumnDefIds[1]),
                    f.Document.TableDefId, new CellValueData { ValueNumeric = i + 1 }));
            }

            // Справжній довідник, на який посилаються скрипти: без нього знімок не вантажиться зовсім.
            db.RegistryDefs.Add(new RegistryDef(EcrCode.Create("RM_" + f.Tag), Name("reg"), isTemporal: false));
            await db.SaveChangesAsync();
        }

        for (var i = 1; i <= methodologies; i++)
        {
            var column = await AddCalculatedColumnAsync(f, $"MM{i}_{f.Tag}", ordinal: 40 + i);
            await PublishScriptAsync(
                f, $"M{i}",
                $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\nvar e = entry(\"RM_{f.Tag}\", \"X\");\n"
                + $"output Y{i}: kg = row.{f.C2} * {i};",
                [($"Y{i}", column)]);
        }

        var texts = new ConcurrentQueue<string>();
        using (var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (!MeasuringCommands.Value)
            {
                return false;
            }

            texts.Enqueue(command.CommandText ?? string.Empty);
            return true;
        }))
        {
            MeasuringCommands.Value = true;
            try
            {
                await using var provider = Provider();
                await using var scope = provider.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IRecalculationJob>().ExecuteAsync(
                    new RecalculationRequest(
                        ProjectId: f.Document.ProjectId,
                        DocumentId: f.Document.DocumentId,
                        PeriodKey: null,
                        TriggeredByUserId: 7,
                        Year: 2099),
                    new NoOpProgress(),
                    CancellationToken.None);
            }
            finally
            {
                MeasuringCommands.Value = false;
            }
        }

        // Обидва місяці справді пораховано всіма методологіями.
        await using (var check = f.Builder.CreateContext())
        {
            var periods = await check.CalculationRuns.AsNoTracking()
                .Where(r => r.DocumentId == f.Document.DocumentId && r.Status == Ecr.Domain.Entities.Calculations.CalculationRun.CurrentStatus)
                .Select(r => r.PeriodKey)
                .ToListAsync();
            Assert.Equal([209908, 209909], periods.Select(p => p ?? 0).Order().ToArray());
            var results = await check.CalculationResults.AsNoTracking()
                .Where(r => r.DocumentId == f.Document.DocumentId)
                .Select(r => new { r.PeriodKey, r.OutputCode })
                .Distinct()
                .ToListAsync();
            Assert.Equal(methodologies * 2, results.Count);
        }

        var lookups = texts.Count(t => t.Contains(CalculationBindingStore.LookupRegistryIdsTag, StringComparison.Ordinal));
        var scales = texts.Count(t => t.Contains(CalculationBindingStore.OutputScalesTag, StringComparison.Ordinal));
        var sources = texts.Count(t => t.Contains("RegistryKeyDef", StringComparison.Ordinal));
        var summary = $"lookup {lookups}, масштаби {scales}, джерело довідників {sources}; усього команд {texts.Count}";
        Assert.True(lookups == 1, "lookup-довідники мають бути 1 на задачу: " + summary);
        Assert.True(scales == 1, "масштаби виходів мають бути 1 на задачу: " + summary);
        Assert.True(sources == 1, "джерело знімків довідників має бути 1 на набір на задачу: " + summary);
    }
}
