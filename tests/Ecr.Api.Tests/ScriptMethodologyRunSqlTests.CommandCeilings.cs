using System.Collections.Concurrent;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ DESIGN-calc-speedup (Lane 1, P1): стелі SQL-команд задачі перерахунку на РЕАЛЬНОМУ SQL Server крізь справжні
/// <c>RecalculationJob</c> → <c>CalculationOrchestrator</c> → <c>ScriptCalculationModule</c>: довідники lookup-колонок і
/// масштаби виходів — ≤ 1 запит на задачу, хоч би скільки прив'язок; пакетне читання сховища = об'єднання поодиноких.
/// </summary>
/// <remarks>
/// ⛔ Мутація (локально, не в коміті): повернути в <c>JobBatchedReads</c> поодинокий виклик на прив'язку (гілку без кешу
/// задачі) — <see cref="Довідники_lookup_і_масштаби_одним_запитом_на_задачу_хоч_би_скільки_прив_язок"/> червоніє
/// (4 запити замість 1). Числа — лише доказ, без стелі часу (стіна — не CI-ворота).
/// </remarks>
public sealed partial class ScriptMethodologyRunSqlTests
{
    private static readonly AsyncLocal<bool> MeasuringCommands = new();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Довідники_lookup_і_масштаби_одним_запитом_на_задачу_хоч_би_скільки_прив_язок()
    {
        const int methodologies = 4;
        var f = await ArrangeAsync(209911);
        await InsertValuesAsync(f, ("gas", 10m), ("gas", 5m), ("oil", 7m));
        for (var i = 1; i <= methodologies; i++)
        {
            var column = await AddCalculatedColumnAsync(f, $"OUT{i}_{f.Tag}", ordinal: 10 + i);

            // entry() вимагає знімка довідників — без нього prepare не питає lookup-довідники зовсім.
            await PublishScriptAsync(
                f, $"L{i}",
                $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\nvar e = entry(\"NOREG_{f.Tag}\", \"X\");\n"
                + $"output Y{i}: kg = row.{f.C2} * {i};",
                [($"Y{i}", column)]);
        }

        var (texts, total) = await MeasureJobAsync(f);

        // Числа справді пораховано всіма прив'язками.
        var shape = await ShapeAsync(f);
        Assert.Equal(methodologies * 2, shape.Count);
        Assert.Contains("Y4|40", shape);

        var lookups = texts.Count(t => t.Contains(CalculationBindingStore.LookupRegistryIdsTag, StringComparison.Ordinal));
        var scales = texts.Count(t => t.Contains(CalculationBindingStore.OutputScalesTag, StringComparison.Ordinal));
        Assert.True(lookups == 1, $"lookup-довідники: {lookups} запитів на задачу (стеля 1); усього команд {total}");
        Assert.True(scales == 1, $"масштаби виходів: {scales} запитів на задачу (стеля 1); усього команд {total}");
    }

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12, крок 0: храповик «SQL-команд на прогін малого документа» — одна таблиця, два рядки, чотири
    /// скриптові методології з трьома обчисленнями (форма сценарію A3, <c>CalcThousandBenchTests</c>). Другий прогін (перший
    /// створює актуальний прогін, другий — ще й перемикання й перенос). Стеля — заміряне значення +10 %: більше — червоне;
    /// менше після оптимізації — стелю опускають у тому ж коміті (числа — <c>docs/build/perf/CALC-1000.md</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Храповик_SQL_команд_на_прогін_малого_документа_з_чотирма_методологіями()
    {
        const int methodologies = 4;
        var f = await ArrangeAsync(209909);
        await AddOtherMonthsAsync(f, 209909);
        await InsertValuesAsync(f, ("gas", 10m), ("gas", 5m));
        for (var i = 1; i <= methodologies; i++)
        {
            var column = i == 1 ? f.OutAColumnId : await AddCalculatedColumnAsync(f, $"OUT{i}_{f.Tag}", ordinal: 10 + i);
            await PublishScriptAsync(
                f, $"R{i}",
                $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\nvar a = row.{f.C2} * {i};\nvar b = a + {i};\n"
                + $"output Y{i}: kg = a + b;",
                [($"Y{i}", column)]);
        }

        var (_, first) = await MeasureJobAsync(f);
        var (texts, second) = await MeasureJobAsync(f);

        var shape = await ShapeAsync(f);
        Assert.Equal(methodologies * 2, shape.Count);
        Assert.Contains("Y4|84", shape);

        Assert.True(
            second <= SmallRunCommandCeiling,
            $"SQL-команд на прогін малого документа: {second} (перший прогін {first}), стеля {SmallRunCommandCeiling} "
            + "(заміряне +10 %). Зросло — знайдіть нове звернення; зменшилось — опустіть стелю.\n" + Listed(texts));
    }

    /// <summary>
    /// The project gets all months of the year, as in the product. As soon as any template of the database reads another document
    /// (the neighbours of this class leave such ones behind), the months of the year are asked for in one statement, but a month
    /// that doesn't exist by one of its own: eleven statements that no real document has.
    /// </summary>
    private static async Task AddOtherMonthsAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var year = periodKey / 100;
        foreach (var month in Enumerable.Range(1, 12).Where(m => m != periodKey % 100))
        {
            var start = new DateOnly(year, month, 1);
            db.Periods.Add(new Period(
                f.Document.ProjectId, new PeriodKey((year * 100) + month), (byte)month, start, start.AddMonths(1).AddDays(-1)));
        }

        await db.SaveChangesAsync();
    }

    /// <summary>The counted statements, equal ones together: a red run names what was asked, not only how often.</summary>
    private static string Listed(IReadOnlyList<string> texts)
        => string.Join('\n', texts
            .Select(t => string.Join(' ', t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .GroupBy(t => t.Length > 160 ? t[..160] : t, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Count()} x {g.Key}"));

    /// <summary>Стеля храповика: заміряне значення другого прогону +10 % (CALC-1000.md).</summary>
    private const int SmallRunCommandCeiling = 159;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Пакетні_lookup_довідники_й_масштаби_сховища_дорівнюють_об_єднанню_поодиноких()
    {
        var f = await ArrangeAsync(209912);
        var second = await CreateSecondTableAsync(f, "Q");
        int registryId;
        int[] ids;
        await using (var db = f.Builder.CreateContext())
        {
            var registry = new RegistryDef(EcrCode.Create("RQ_" + f.Tag), Name("reg"), isTemporal: false);
            db.RegistryDefs.Add(registry);
            await db.SaveChangesAsync();
            registryId = registry.Id;

            // Lookup-колонки в обох таблицях; у другій — ще й видалена (не рахується).
            var lookupA = new ColumnDef(f.Document.TableDefId, EcrCode.Create("LKA_" + f.Tag), Name("lk"), 30, CellDataType.Lookup);
            lookupA.SetLookup(registry.Id);
            var lookupB = new ColumnDef(second.TableDefId, EcrCode.Create("LKB_" + f.Tag), Name("lk"), 30, CellDataType.Lookup);
            lookupB.SetLookup(registry.Id);
            db.ColumnDefs.AddRange(lookupA, lookupB);

            // Колонки виходів з різними масштабами: «y» (інший регістр) без масштабу перемагає 2 і 4.
            var s2 = new ColumnDef(f.Document.TableDefId, EcrCode.Create("S2_" + f.Tag), Name("s2"), 31, CellDataType.Calculated);
            s2.SetNumericFormat(18, 2);
            var s4 = new ColumnDef(second.TableDefId, EcrCode.Create("S4_" + f.Tag), Name("s4"), 32, CellDataType.Calculated);
            s4.SetNumericFormat(18, 4);
            var sn = new ColumnDef(second.TableDefId, EcrCode.Create("SN_" + f.Tag), Name("sn"), 33, CellDataType.Calculated);
            var z3 = new ColumnDef(f.Document.TableDefId, EcrCode.Create("Z3_" + f.Tag), Name("z3"), 34, CellDataType.Calculated);
            z3.SetNumericFormat(18, 3);
            db.ColumnDefs.AddRange(s2, s4, sn, z3);
            await db.SaveChangesAsync();

            var m = new List<int>();
            for (var i = 0; i < 3; i++)
            {
                var methodology = new Methodology(EcrCode.Create($"BQ{i}_{f.Tag}"), Name("batch"));
                db.Methodologies.Add(methodology);
                await db.SaveChangesAsync();
                m.Add(methodology.Id);
            }

            // m0: обидві таблиці, вихід Y у трьох колонках (2, 4, без масштабу через «y»); m1: лише перша таблиця, вихід Z
            // (3) і НЕАКТИВНА прив'язка (lookup рахує, масштаб — ні); m2: прив'язок немає.
            db.CalculationBindings.AddRange(
                new CalculationBinding(f.Document.TableDefId, s2.Id, m[0], "Y", "{}"),
                new CalculationBinding(second.TableDefId, s4.Id, m[0], "Y", "{}"),
                new CalculationBinding(second.TableDefId, sn.Id, m[0], "y", "{}"),
                new CalculationBinding(f.Document.TableDefId, z3.Id, m[1], "Z", "{}"));
            var inactive = new CalculationBinding(second.TableDefId, s4.Id, m[1], "W", "{}");
            inactive.Update("{}", isActive: false);
            db.CalculationBindings.Add(inactive);
            await db.SaveChangesAsync();
            ids = [.. m];
        }

        await using var check = f.Builder.CreateContext();
        var store = new CalculationBindingStore(check);
        var lookups = await store.ListLookupRegistryIdsForMethodologiesAsync(ids, default);
        var scales = await store.ListOutputScalesForMethodologiesAsync(ids, default);
        foreach (var id in ids)
        {
            var single = await store.ListLookupRegistryIdsAsync(id, default);
            Assert.Equal(single, lookups.TryGetValue(id, out var batched) ? batched : []);

            var singleScales = await store.ListOutputScalesAsync(id, default);
            var batchedScales = scales.TryGetValue(id, out var s) ? s : new Dictionary<string, byte?>();
            Assert.Equal(
                singleScales.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key.ToUpperInvariant()}={p.Value}"),
                batchedScales.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key.ToUpperInvariant()}={p.Value}"));
        }

        // Самі числа (не лише рівність): Y — «усі знаки» (колонка без масштабу перемагає), Z — 3, W неактивна.
        Assert.Contains(registryId, lookups[ids[0]]);
        Assert.Contains(registryId, lookups[ids[1]]);
        Assert.False(lookups.ContainsKey(ids[2]));
        Assert.Null(scales[ids[0]]["Y"]);
        Assert.Equal((byte)3, scales[ids[1]]["z"]);
        Assert.False(scales[ids[1]].ContainsKey("W"));
        Assert.False(scales.ContainsKey(ids[2]));
    }

    private async Task<int> AddCalculatedColumnAsync(Fixture f, string code, int ordinal)
    {
        await using var db = f.Builder.CreateContext();
        var column = new ColumnDef(f.Document.TableDefId, EcrCode.Create(code), Name(code), ordinal, CellDataType.Calculated);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        return column.Id;
    }

    /// <summary>Задача перерахунку з підрахунком SQL-команд лише цього потоку виконання (AsyncLocal).</summary>
    private async Task<(IReadOnlyList<string> Texts, int Total)> MeasureJobAsync(Fixture f)
    {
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

        MeasuringCommands.Value = true;
        try
        {
            await RunJobAsync(f.Document, sheetDefId: null);
        }
        finally
        {
            MeasuringCommands.Value = false;
        }

        return ([.. texts], texts.Count);
    }
}
