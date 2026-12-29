using System.Collections.Concurrent;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ DESIGN-calc-speedup (Lane 1, AC-4): стеля «prepare ≤ 6 SQL-команд на прив'язку» (тут — точніша: 27 на 8 prepare) на РЕАЛЬНОМУ SQL Server — справжній
/// <see cref="ScriptCalculationModule.PrepareAsync(Ecr.Application.Ports.MethodologyDescriptor, long, PeriodKey, RegistrySnapshotCache?, CancellationToken)"/>
/// зі справжніми сховищами (DI хоста) у кеші задачі: чотири методології-скрипти × два прогони задачі (як два місяці).
/// </summary>
/// <remarks>
/// ⛔ Мутація (локально, не в коміті): <c>JobCachedAsync</c> у <c>ScriptCalculationModule</c> без кешу задачі (склад версії,
/// програма, межі періоду, одиниці щоразу з бази) — тест червоніє. Стіна — не CI-ворота: лише кількість команд.
/// </remarks>
public sealed partial class ScriptMethodologyRunSqlTests
{
    /// <summary>
    /// Стеля на ВСІ 8 prepare (4 методології × 2 прогони): зелене значення 26 команд (3,25 на прив'язку; дизайн AC-4 — ≤ 6)
    /// + 1 команда запасу. Число детерміноване; запас лише на одне можливе додаткове читання метаданих (напр. розщеплення
    /// запиту одиниць), а будь-яка регресія «на прив'язку» додає ≥ 8 команд і стелю ламає (мутант без кешу задачі — 49).
    /// <para>
    /// 28 since C01 (a result is stored in the unit of its column): one command of the job more, for all its methodologies together. It is not a part of
    /// the batch of the scales: that one gives a row per output, this one a row per output and table, with a limit of its own.
    /// </para>
    /// </summary>
    private const int PrepareCommandsCeiling = 28;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Prepare_прив_язки_скрипта_у_задачі_не_більше_6_SQL_команд_на_прив_язку()
    {
        const int methodologies = 4;
        const int runs = 2;
        var f = await ArrangeAsync(209910);
        var ids = new List<int>();
        for (var i = 1; i <= methodologies; i++)
        {
            var column = await AddCalculatedColumnAsync(f, $"PRE{i}_{f.Tag}", ordinal: 20 + i);
            var (methodologyId, _) = await PublishScriptAsync(
                f, $"P{i}",
                $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\nvar e = entry(\"NOREG_{f.Tag}\", \"X\");\n"
                + $"output Y{i}: kg = row.{f.C2} * {i};",
                [($"Y{i}", column)]);
            ids.Add(methodologyId);
        }

        await using var provider = Provider();
        await using var scope = provider.CreateAsyncScope();
        var resolver = scope.ServiceProvider.GetRequiredService<MethodologyResolver>();
        var module = scope.ServiceProvider.GetRequiredService<ScriptCalculationModule>();
        var onDate = new DateOnly(2099, 10, 31);
        var descriptors = new List<MethodologyDescriptor>();
        foreach (var id in ids)
        {
            descriptors.Add((await resolver.ResolveBindingVersionAsync(id, onDate, default)).Descriptor!);
        }

        var texts = new ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (!MeasuringCommands.Value)
            {
                return false;
            }

            texts.Enqueue(command.CommandText ?? string.Empty);
            return true;
        });

        var prepared = 0;
        using (var job = CalculationJobCache.Begin())
        {
            job.Cache.Announce(ids);
            MeasuringCommands.Value = true;
            try
            {
                for (var run = 0; run < runs; run++)
                {
                    var registries = new RegistrySnapshotCache(registryAsOfUtc: null);
                    foreach (var descriptor in descriptors)
                    {
                        var context = await module.PrepareAsync(descriptor, f.Document.DocumentId, f.Document.PeriodKey, registries, default);
                        Assert.NotNull(context.Script);
                        prepared++;
                    }
                }
            }
            finally
            {
                MeasuringCommands.Value = false;
            }
        }

        Assert.Equal(methodologies * runs, prepared);
        var perBinding = (double)texts.Count / prepared;
        Assert.True(
            texts.Count <= PrepareCommandsCeiling,
            $"prepare: {texts.Count} команд на {prepared} прив'язок ({perBinding:0.0} на прив'язку, стеля {PrepareCommandsCeiling} на всі).\n"
            + string.Join("\n", texts.Select(t => t.Length > 160 ? t[..160] : t)));
    }
}
