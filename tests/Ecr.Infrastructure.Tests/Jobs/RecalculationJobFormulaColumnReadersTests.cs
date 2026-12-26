// tests/Ecr.Infrastructure.Tests/Jobs/RecalculationJobFormulaColumnReadersTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ F7 (огляд PERF-06, D-566): скрипт місяця q, що читає <c>row.F[m]</c> (F — місячна колонка <c>Formula</c> річної розкладки,
/// власник — період m), отримує прохід читача (<c>ForeignOwnerPass</c>), коли прогін чи каскад переписав F[m]. Доти прохід
/// читача (<c>EnqueueOwnerPeriodReadersAsync</c>) знав лише колонки <c>Calculated</c>, і скрипт лишався зі старим числом.
/// </summary>
/// <remarks>
/// Справжні SQL, <see cref="MonthColumnRouter"/> і <see cref="RecalculationJob"/>; оркестратор — фейк. Читач — з метаданих
/// публікації: псевдонім таблиці (<c>calc.MethodologyReadTable</c>) і ✎ D-568 поля власної таблиці
/// (<c>calc.MethodologyReadField</c>) — тести <c>D568_*</c>: читач іншого місяця, сторож ціни (лише свій місяць — без
/// проходів), версія до D-568 (читач усього) і дозапис старту.
/// <para>
/// МУТАЦІЯ D-568 (локально): у <c>ScriptFieldReads.ReadsForeign</c> не перевіряти ознаку «інший місяць» — червоний
/// <c>D568_скрипт_що_читає_лише_свій_місяць…</c> і <c>D568_версія_до_запису…</c> (після дозапису).
/// </para>
/// <para>
/// Шляхи через змінену функцію (<c>ReaderPeriodsOfOwnersAsync</c>): прогін названого періоду (кнопка місяця, залежні,
/// «з затвердженими», нічні діти) — тести 1–2; каскад від правки джерела (PERF-06; без ланцюжка й крок ланцюжка — та сама
/// постановка) — тест 3; гілка 5 плану кнопки року (<c>ChangedMonthsAsync</c>) — тест 4.
/// </para>
/// <para>
/// МУТАЦІЯ (локально, не комітиться): <c>OwnerReadColumn</c> → лише <c>Calculated</c> — червоні тести 1, 3 і 4 (з читачем).
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "PERF-06")]
public sealed class RecalculationJobFormulaColumnReadersTests(SqlServerFixture sql)
{
    private const int Year = 2099;
    private static readonly int[] NeighbourMonths = [1, 3];
    private static readonly DateTime Now = new(2026, 11, 22, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Прогін_власника_формульної_колонки_ставить_прохід_скрипту_що_читає_таблицю_псевдонімом()
    {
        var world = await ArrangeAsync(Reader.Alias);
        var scheduler = Substitute.For<IBackgroundJobScheduler>();

        await RunAsync(world, scheduler, new Runner(), Request(world, Period(2)));

        await AssertPassesAsync(world, scheduler, 1, 3);
    }

    [Fact]
    public async Task Прив_язана_формульна_методологія_без_псевдоніма_читачем_не_є()
    {
        // Формульні методології місячних колонок рахують лише свій місяць (D-545): прохід не ставиться.
        var world = await ArrangeAsync(Reader.BoundFormulas);
        var scheduler = Substitute.For<IBackgroundJobScheduler>();

        await RunAsync(world, scheduler, new Runner(), Request(world, Period(2)));

        await scheduler.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default, default);
    }

    [Fact]
    public async Task Каскад_від_правки_джерела_за_місяць_2_ставить_прохід_скриптам_інших_місяців()
    {
        var world = await ArrangeAsync(Reader.Alias);
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        var runner = new Runner();

        // PERF-06: задача каскаду року з місяцем 2 (без ланцюжка — оренди черги немає).
        await RunAsync(
            world, scheduler, runner,
            new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: null)
            {
                Year = Year,
                RecalculateSubmitted = true,
                SourceHop = 1,
                CascadePeriods = [Period(2)],
            });

        Assert.Equal([Period(2)], runner.Periods);
        await AssertPassesAsync(world, scheduler, 1, 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Кнопка_року_рахує_місяць_скрипта_якщо_власник_формульної_колонки_має_новіший_прогін(bool withReader)
    {
        // Гілка 5 плану (ChangedMonthsAsync): прохід читача загубився (місяць 2 переписано пізніше за прогони 1 і 3) —
        // місяці 1 і 3 у план. Годинник — у майбутньому, щоб гілки входів (правки після прогону) нічого не бачили; контроль без
        // читача (формульна методологія) — план порожній, тобто місяці додала саме гілка читачів.
        var at = new DateTime(2099, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var world = await ArrangeAsync(withReader ? Reader.Alias : Reader.BoundFormulas);
        foreach (var month in new[] { 1, 3, 2 })
        {
            await RunAsync(world, Substitute.For<IBackgroundJobScheduler>(), new Runner(), Request(world, Period(month)), at);
        }

        await using var db = world.Builder.CreateContext();
        var press = new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7)
        {
            Year = Year,
            SkipUnchanged = true,
        };

        var flagged = await Job(db, Substitute.For<IBackgroundJobScheduler>(), new Runner(), at).ChangedMonthsAsync(
            press, [Period(1), Period(3)], [Period(1), Period(2), Period(3)], [], CancellationToken.None);

        Assert.Equal(withReader ? [Period(1), Period(3)] : [], flagged.Order());
    }

    [Fact]
    public async Task D568_скрипт_власної_таблиці_що_читає_інший_місяць_отримує_прохід()
    {
        var world = await ArrangeAsync(Reader.OwnOtherMonths);
        var scheduler = Substitute.For<IBackgroundJobScheduler>();

        await RunAsync(world, scheduler, new Runner(), Request(world, Period(2)));

        await AssertPassesAsync(world, scheduler, 1, 3);
    }

    /// <summary>
    /// fx-one-cell-two-numbers: a formula may also write into ENTERED month columns. A script of another month reads the owner's number, so it
    /// is run again like the reader of a formula column. Without a formula nobody works the column out: no pass.
    /// </summary>
    [Theory]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_reader_of_an_entered_column_that_a_formula_writes_is_run_again(bool alias, bool formula)
    {
        var world = await ArrangeAsync(alias ? Reader.Alias : Reader.OwnOtherMonths);
        await using (var db = world.Builder.CreateContext())
        {
            var months = world.Doc.MonthColumnDefIds.ToList();
            await db.ColumnDefs.Where(c => months.Contains(c.Id))
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.DataType, CellDataType.Decimal));
            foreach (var column in formula ? months : [])
            {
                var writer = new FormulaDef(world.Doc.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
                writer.AssignColumn(column);
                db.FormulaDefs.Add(writer);
            }

            await db.SaveChangesAsync();
        }

        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        await RunAsync(world, scheduler, new Runner(), Request(world, Period(2)));

        var queued = scheduler.ReceivedCalls()
            .SelectMany(call => call.GetArguments().OfType<RecalculationRequest>())
            .Where(request => request.ForeignOwnerPass)
            .Select(request => request.PeriodKey!.Value % 100)
            .Order();
        Assert.Equal(formula ? NeighbourMonths : [], queued);
    }

    /// <summary>
    /// A script that names the formula column of February by its code (<c>row.F_M02</c>) takes the number of February in every month it is
    /// calculated in. Every methodology is calculated in every month; the number of one that fills a column of a single month is shown in that month
    /// only, unless another methodology takes it or a column of another month has the code of one of its outputs. With a table per month, and in a
    /// copy of the sheet, each month shows its own number in every month column, so there it counts in every month.
    /// </summary>
    /// <remarks>
    /// The job reads the layout from the database, not from the registry. The cases with a table per month hold the rule alone: in the application
    /// the registry says the same as the database, and such a document has no passes for other months.
    /// </remarks>
    /// <param name="writes">The month whose column the script fills; 0 - a column of the year.</param>
    /// <param name="others">Who else has its number in other months: a methodology of the year that depends on it, a column by its code, a copy of the sheet.</param>
    /// <param name="passes">The months that are calculated again after February.</param>
    /// <param name="layout">Layout of the version in the database.</param>
    [Theory]
    [Trait("Requirement", "fx-approved-month-later-input")]
    [InlineData(0, "nobody", new[] { 1, 3 })]
    [InlineData(3, "nobody", new[] { 3 })]
    [InlineData(2, "nobody", new int[0])]
    [InlineData(3, "nobody", new[] { 1, 3 }, TemplateLayout.PerMonthCopies)]
    [InlineData(2, "nobody", new[] { 1, 3 }, TemplateLayout.PerMonthCopies)]
    [InlineData(3, "copy", new[] { 1, 3 })]
    [InlineData(1, "methodology", new[] { 1, 3 })]
    [InlineData(2, "methodology", new[] { 1, 3 })]
    [InlineData(1, "column", new[] { 1, 3 })]
    public async Task A_reader_of_a_month_column_by_its_code_is_run_again(
        int writes, string others, int[] passes, TemplateLayout layout = TemplateLayout.YearWithMonthColumns)
    {
        ArgumentNullException.ThrowIfNull(passes);
        var world = await ArrangeAsync(Reader.OwnByCode, layout: layout);
        if (writes != 0)
        {
            await using var db = world.Builder.CreateContext();
            var filled = await db.ColumnDefs
                .Where(c => c.TableDefId == world.Doc.TableDefId && c.MonthNumber == writes)
                .Select(c => c.Id)
                .SingleAsync();
            await db.ColumnDefs.Where(c => c.Id == filled).ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, CellDataType.Calculated));
            await db.CalculationBindings.Where(b => b.MethodologyId == world.MethodologyId)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.ColumnDefId, filled));
            if (others == "methodology")
            {
                var second = new Methodology(EcrCode.Create("F7D_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()), Name("of the year"));
                db.Methodologies.Add(second);
                await db.SaveChangesAsync();
                var version = new MethodologyVersion(second.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Formulas);
                version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
                db.AddRange(
                    version, new MethodologyDependency(second.Id, world.MethodologyId),
                    new CalculationBinding(
                        world.Doc.TableDefId, world.Doc.ColumnDefIds.First(id => !world.Doc.MonthColumnDefIds.Contains(id)), second.Id, "Y", "{}"));
                await db.SaveChangesAsync();
            }

            if (others == "copy")
            {
                var original = new DocumentSheet(world.Doc.DocumentId, world.Doc.SheetDefId);
                db.DocumentSheets.Add(original);
                await db.SaveChangesAsync();
                db.DocumentSheets.Add(original.CreateCopy(2));
                await db.SaveChangesAsync();
            }

            if (others == "column")
            {
                var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
                db.MethodologyOutputs.Add(new MethodologyOutput(world.VersionId, EcrCode.Create($"{world.Field}_M03"), unit, 2));
                await db.SaveChangesAsync();
            }
        }

        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        await RunAsync(world, scheduler, new Runner(), Request(world, Period(2)));

        var queued = scheduler.ReceivedCalls()
            .SelectMany(call => call.GetArguments().OfType<RecalculationRequest>())
            .Where(request => request.ForeignOwnerPass)
            .Select(request => request.PeriodKey!.Value % 100)
            .Order()
            .ToList();
        Assert.True(
            queued.SequenceEqual(passes),
            $"The formula column of month 2 has a new number, and a script reads it by its code "
            + $"(fills month {writes}, taken in other months by {others}, {layout}); months calculated again: "
            + $"{(queued.Count == 0 ? "none" : string.Join(", ", queued))}, expected {(passes.Length == 0 ? "none" : string.Join(", ", passes))}");
    }

    /// <summary>A month column counts as read when the script names its code, whether or not it reads anything by the number of a month.</summary>
    /// <param name="field">The recorded field.</param>
    /// <param name="otherMonths">The record says that it is read for another month.</param>
    /// <param name="reads">Whether the column of October is read.</param>
    [Theory]
    [Trait("Requirement", "fx-approved-month-later-input")]
    [InlineData("GAS_M10", false, true)]
    [InlineData("gas_m10", false, true)]
    [InlineData("GAS_M11", false, false)]
    [InlineData("GAS", false, false)] // the column of the month that is calculated
    [InlineData("GAS", true, true)]
    public void A_month_column_is_read_by_its_code(string field, bool otherMonths, bool reads)
    {
        var october = new ColumnDef(1, EcrCode.Create("GAS_M10"), Name("GAS"), 1, CellDataType.Decimal);
        october.SetMonth(true, 10);
        var fields = new RecalculationJob.ScriptFieldReads(
            false, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { [field] = otherMonths });

        Assert.Equal(reads, fields.ReadsForeign(october, ["GAS"]));
    }

    /// <summary>ms-bindings-month-metadata: the reader of another month is found by the links of the template, not by the codes.</summary>
    [Theory]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    [InlineData(MonthNames.LinkedOtherCode, true)]
    [InlineData(MonthNames.LinkedOtherName, false)]
    public async Task A_reader_of_another_month_is_found_by_the_links(MonthNames names, bool wakes)
    {
        var world = await ArrangeAsync(Reader.OwnOtherMonths, names);
        var scheduler = Substitute.For<IBackgroundJobScheduler>();

        await RunAsync(world, scheduler, new Runner(), Request(world, Period(2)));

        var queued = scheduler.ReceivedCalls()
            .SelectMany(call => call.GetArguments().OfType<RecalculationRequest>())
            .Where(request => request.ForeignOwnerPass)
            .Select(request => request.PeriodKey!.Value % 100)
            .Order();
        Assert.Equal(wakes ? NeighbourMonths : [], queued);
    }

    [Fact]
    public async Task D568_скрипт_що_читає_лише_свій_місяць_проходів_не_додає()
    {
        // Сторож ціни: прив'язаний скрипт, що читає row.F[period.Month], — не читач чужих місяців.
        var world = await ArrangeAsync(Reader.OwnOwnMonth);
        var scheduler = Substitute.For<IBackgroundJobScheduler>();

        await RunAsync(world, scheduler, new Runner(), Request(world, Period(2)));

        await scheduler.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default, default);
    }

    [Fact]
    public async Task D568_версія_до_запису_читач_усього_а_після_дозапису_старту_за_полями()
    {
        // Опублікована до D-568 версія без рядків calc.MethodologyReadField — консервативно читач (прохід є).
        var world = await ArrangeAsync(Reader.OwnLegacy);
        var before = Substitute.For<IBackgroundJobScheduler>();
        await RunAsync(world, before, new Runner(), Request(world, Period(2)));
        await AssertPassesAsync(world, before, 1, 3);

        // Дозапис старту компілює скрипт (читає лише свій місяць) і записує поля; повторний прохід версію не чіпає.
        await using (var db = world.Builder.CreateContext())
        {
            Assert.Equal(1, await new MethodologyReadFieldsBackfill(db) { OnlyVersions = [world.VersionId] }.RunAsync(CancellationToken.None));
            var rows = await db.MethodologyReadFields.AsNoTracking()
                .Where(f => f.MethodologyVersionId == world.VersionId)
                .Select(f => new { f.FieldCode, f.OtherMonths })
                .ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, r => r.FieldCode == MethodologyReadField.RecordedMarker);
            Assert.Contains(rows, r => string.Equals(r.FieldCode, world.Field, StringComparison.OrdinalIgnoreCase) && !r.OtherMonths);

            Assert.Equal(0, await new MethodologyReadFieldsBackfill(db) { OnlyVersions = [world.VersionId] }.RunAsync(CancellationToken.None));
            Assert.Equal(2, await db.MethodologyReadFields.CountAsync(f => f.MethodologyVersionId == world.VersionId));
        }

        var after = Substitute.For<IBackgroundJobScheduler>();
        await RunAsync(world, after, new Runner(), Request(world, Period(2)));
        await after.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default, default);
    }

    [Fact]
    public async Task D568_дозапис_старту_при_гонці_не_лишає_рядків_у_спільному_контексті_і_не_кидає()
    {
        // Огляд b9, п. 2: другий екземпляр устиг дозаписати ту саму версію між читанням і збереженням (UQ_MethodologyReadField).
        var world = await ArrangeAsync(Reader.OwnLegacy);
        await using var db = world.Builder.CreateContext();
        var backfill = new MethodologyReadFieldsBackfill(db)
        {
            OnlyVersions = [world.VersionId],
            BeforeSaveProbe = async ct =>
            {
                await using var rival = world.Builder.CreateContext();
                rival.MethodologyReadFields.Add(new MethodologyReadField(world.VersionId, MethodologyReadField.RecordedMarker, otherMonths: false));
                await rival.SaveChangesAsync(ct);
            },
        };

        Assert.Equal(0, await backfill.RunAsync(CancellationToken.None));

        // Спільний контекст старту чистий: наступний SaveChanges (наступний крок старту) не повторює вставок і не падає.
        Assert.DoesNotContain(db.ChangeTracker.Entries<MethodologyReadField>(), e => e.State == EntityState.Added);
        Assert.Equal(0, await db.SaveChangesAsync());
        Assert.Equal(1, await db.MethodologyReadFields.CountAsync(f => f.MethodologyVersionId == world.VersionId));
    }

    [Fact]
    public async Task D568_дозапис_старту_збій_компіляції_версії_дає_читача_всього_решта_версій_дозаписується()
    {
        // Огляд b9, п. 2: виняток компіляції чи рефлексії (не «не скомпілювалось») — лише ця версія «читає будь-що».
        var broken = await ArrangeAsync(Reader.OwnLegacy);
        var healthy = await ArrangeAsync(Reader.OwnLegacy);
        await using var db = broken.Builder.CreateContext();

        var written = await new MethodologyReadFieldsBackfill(db)
        {
            OnlyVersions = [broken.VersionId, healthy.VersionId],
            BeforeCompileProbe = id =>
            {
                if (id == broken.VersionId)
                {
                    throw new InvalidOperationException("reflection");
                }
            },
        }.RunAsync(CancellationToken.None);

        Assert.Equal(2, written);
        var rows = await db.MethodologyReadFields.AsNoTracking()
            .Where(f => f.MethodologyVersionId == broken.VersionId || f.MethodologyVersionId == healthy.VersionId)
            .Select(f => new { f.MethodologyVersionId, f.FieldCode })
            .ToListAsync();
        Assert.Contains(rows, r => r.MethodologyVersionId == broken.VersionId && r.FieldCode == MethodologyReadField.AllFields);
        Assert.DoesNotContain(rows, r => r.MethodologyVersionId == healthy.VersionId && r.FieldCode == MethodologyReadField.AllFields);
        Assert.Contains(rows, r => r.MethodologyVersionId == healthy.VersionId
                                   && string.Equals(r.FieldCode, healthy.Field, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MSR01_перелік_до_ознаки_умовності_переписується_збій_лишає_поля_з_ознакою_а_версію_без_скрипта_не_чіпає()
    {
        // integ-ms-script-rules: перелік, записаний до IsConditional (null), дозапис старту переписує за скриптом; збій компіляції
        // лишає поля (ознака «не на кожному шляху» — попередження) і версію наступного старту не вибирає; версію без тексту
        // скрипта не чіпає зовсім (DataLineageApiTests: перелік, записаний руками, зникав).
        var stale = await ArrangeAsync(Reader.OwnLegacy);
        var broken = await ArrangeAsync(Reader.OwnLegacy);
        var noScript = await ArrangeAsync(Reader.OwnLegacy);
        await using (var setup = stale.Builder.CreateContext())
        {
            foreach (var id in new[] { stale.VersionId, broken.VersionId, noScript.VersionId })
            {
                setup.MethodologyReadFields.AddRange(
                    new MethodologyReadField(id, MethodologyReadField.RecordedMarker, otherMonths: false),
                    new MethodologyReadField(id, "LegacyField", otherMonths: false));
            }

            await setup.SaveChangesAsync();
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.MethodologyVersion SET ScriptText = NULL WHERE Id = {noScript.VersionId}");
        }

        await using var db = stale.Builder.CreateContext();
        var backfill = new MethodologyReadFieldsBackfill(db)
        {
            OnlyVersions = [stale.VersionId, broken.VersionId, noScript.VersionId],
            BeforeCompileProbe = id =>
            {
                if (id == broken.VersionId)
                {
                    throw new InvalidOperationException("reflection");
                }
            },
        };
        await backfill.RunAsync(CancellationToken.None);

        var rows = await db.MethodologyReadFields.AsNoTracking()
            .Where(f => f.MethodologyVersionId == stale.VersionId || f.MethodologyVersionId == broken.VersionId
                        || f.MethodologyVersionId == noScript.VersionId)
            .Select(f => new { f.MethodologyVersionId, f.FieldCode, f.IsConditional })
            .ToListAsync();
        Assert.DoesNotContain(rows, r => r.MethodologyVersionId == stale.VersionId && r.FieldCode == "LegacyField");
        Assert.Contains(rows, r => r.MethodologyVersionId == stale.VersionId
                                   && string.Equals(r.FieldCode, stale.Field, StringComparison.OrdinalIgnoreCase)
                                   && r.IsConditional == false);
        Assert.Contains(rows, r => r.MethodologyVersionId == broken.VersionId && r.FieldCode == "LegacyField" && r.IsConditional == true);
        Assert.Contains(rows, r => r.MethodologyVersionId == noScript.VersionId && r.FieldCode == "LegacyField" && r.IsConditional == null);

        // Наступний старт: нічого не вибрано.
        db.ChangeTracker.Clear();
        Assert.Equal(0, await new MethodologyReadFieldsBackfill(db)
        {
            OnlyVersions = [stale.VersionId, broken.VersionId, noScript.VersionId],
            BeforeCompileProbe = _ => throw new InvalidOperationException("must not compile again"),
        }.RunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task MSR02_умову_гілок_дозаписано_для_поля_лише_з_гілки_повторно_не_вибирається()
    {
        // integ-ms-script-rules (людина: «блокувати лише тоді, коли гілка справді виконується для рядка»): перелік з ознакою
        // «лише в гілці», але без умови (записаний до MSR02), дозапис старту доповнює умовою гілок — один раз.
        var world = await ArrangeAsync(Reader.OwnLegacy);
        await using (var setup = world.Builder.CreateContext())
        {
            setup.MethodologyReadFields.AddRange(
                new MethodologyReadField(world.VersionId, MethodologyReadField.RecordedMarker, otherMonths: false),
                new MethodologyReadField(world.VersionId, "QBRANCH", otherMonths: false).WithConditional(true),
                new MethodologyReadField(world.VersionId, "KCOND", otherMonths: false).WithConditional(false));
            await setup.SaveChangesAsync();
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.MethodologyVersion SET ScriptText = {"rows from T1;\noutput Z : t = row.KCOND == \"x\" ? row.QBRANCH : 0;\n"} WHERE Id = {world.VersionId}");
        }

        await using var db = world.Builder.CreateContext();
        Assert.Equal(1, await new MethodologyReadFieldsBackfill(db) { OnlyVersions = [world.VersionId] }.RunAsync(CancellationToken.None));

        var rows = await db.MethodologyReadFields.AsNoTracking()
            .Where(f => f.MethodologyVersionId == world.VersionId)
            .Select(f => new { f.FieldCode, f.IsConditional, f.Guard })
            .ToListAsync();
        Assert.False(string.IsNullOrEmpty(rows.Single(r => r.FieldCode == MethodologyReadField.RecordedMarker).Guard));
        var branch = rows.Single(r => string.Equals(r.FieldCode, "QBRANCH", StringComparison.OrdinalIgnoreCase));
        Assert.True(branch.IsConditional);
        Assert.NotNull(Ecr.Scripting.BranchGuard.ParsePaths(branch.Guard));
        Assert.Null(rows.Single(r => string.Equals(r.FieldCode, "KCOND", StringComparison.OrdinalIgnoreCase)).Guard);

        db.ChangeTracker.Clear();
        Assert.Equal(0, await new MethodologyReadFieldsBackfill(db)
        {
            OnlyVersions = [world.VersionId],
            BeforeCompileProbe = _ => throw new InvalidOperationException("must not compile again"),
        }.RunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task MSR02_дозапис_розв_язує_entry_так_само_як_публікація_і_рантайм_включно_з_видаленим_записом()
    {
        // ✎ L-огляд #1315: дозапис бере Id запису тим самим правилом, що публікація (ScriptMaterializer) і рантайм
        // (ScriptCalculationModule) — FindEntryByCodeAsync, який видалених записів не відкидає: entry() на видалений запис у
        // скрипті повертає його Id, тож і умова гілок має обчислюватися з ним, а не розходитися з рантаймом.
        var world = await ArrangeAsync(Reader.OwnLegacy);
        var registry = "MSRREG_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        long gone;
        await using (var setup = world.Builder.CreateContext())
        {
            var def = new RegistryDef(EcrCode.Create(registry), Name("reg"), isTemporal: false);
            setup.RegistryDefs.Add(def);
            await setup.SaveChangesAsync();
            var entry = new Ecr.Domain.Entities.Dictionaries.RegistryEntry(def.Id, EcrCode.Create("GONE"), Name("gone"));
            setup.RegistryEntries.Add(entry);
            await setup.SaveChangesAsync();
            entry.SoftDelete();
            setup.MethodologyReadFields.AddRange(
                new MethodologyReadField(world.VersionId, MethodologyReadField.RecordedMarker, otherMonths: false),
                new MethodologyReadField(world.VersionId, "QBRANCH", otherMonths: false).WithConditional(true),
                new MethodologyReadField(world.VersionId, "KCOND", otherMonths: false).WithConditional(false));
            await setup.SaveChangesAsync();
            gone = entry.Id;
            var script = "rows from T1;\noutput Z : t = row.KCOND == entry(\"" + registry + "\", \"GONE\") ? row.QBRANCH : 0;\n";
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.MethodologyVersion SET ScriptText = {script} WHERE Id = {world.VersionId}");
        }

        await using var db = world.Builder.CreateContext();
        var runtime = await new RegistryStore(db).FindEntryByCodeAsync(
            (await db.RegistryDefs.AsNoTracking().SingleAsync(d => d.Code == registry)).Id, "GONE", CancellationToken.None);
        Assert.Equal(gone, runtime?.Id);
        Assert.Equal(1, await new MethodologyReadFieldsBackfill(db) { OnlyVersions = [world.VersionId] }.RunAsync(CancellationToken.None));

        var rows = await db.MethodologyReadFields.AsNoTracking()
            .Where(f => f.MethodologyVersionId == world.VersionId)
            .Select(f => new { f.FieldCode, f.Guard })
            .ToListAsync();
        var bound = Ecr.Scripting.BranchGuard.Parse(rows.Single(r => r.FieldCode == MethodologyReadField.RecordedMarker).Guard)!
            .Bind(code => string.Equals(code, "KCOND", StringComparison.OrdinalIgnoreCase)
                ? (1, Ecr.Scripting.GuardColumnKind.Registry)
                : (2, Ecr.Scripting.GuardColumnKind.Number));
        var paths = Ecr.Scripting.BranchGuard.ParsePaths(rows.Single(r => string.Equals(r.FieldCode, "QBRANCH", StringComparison.OrdinalIgnoreCase)).Guard)!;
        string? Text(int id, string kcond) => id == 1 ? kcond : null;
        Assert.Equal(
            Ecr.Scripting.BranchGuardOutcome.Executes,
            bound.ForRow(id => id == 1, id => Text(id, gone.ToString(System.Globalization.CultureInfo.InvariantCulture))).Evaluate(paths).Outcome);
        Assert.Equal(
            Ecr.Scripting.BranchGuardOutcome.Skipped,
            bound.ForRow(id => id == 1, id => Text(id, (gone + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))).Evaluate(paths).Outcome);
    }

    [Fact]
    public async Task D568_стеля_версій_досягнута_кожна_методологія_читає_будь_що()
    {
        // Огляд b9, п. 3: дві методології-скрипти, кожна читає лише свій місяць. Стеля 1 обрізала б версії другої — вона
        // виглядала б формульною (не читачем). Парно — без стелі обидві за полями (All = false).
        var first = await ArrangeAsync(Reader.OwnOwnMonth);
        var second = await ArrangeAsync(Reader.OwnOwnMonth);
        int[] ids = [first.MethodologyId, second.MethodologyId];

        await using var db = first.Builder.CreateContext();
        var uncapped = await Job(db, Substitute.For<IBackgroundJobScheduler>(), new Runner(), Now)
            .ScriptFieldReadsAsync(ids, CancellationToken.None);
        Assert.All(ids, id => Assert.False(uncapped[id].All));

        var capped = await Job(db, Substitute.For<IBackgroundJobScheduler>(), new Runner(), Now, readFieldsCap: 1)
            .ScriptFieldReadsAsync(ids, CancellationToken.None);
        Assert.All(ids, id => Assert.True(capped.TryGetValue(id, out var reads) && reads.All));
    }

    [Fact]
    public async Task D568_стеля_імпортів_досягнута_методологія_читає_будь_що()
    {
        // Огляд b9, п. 3: версія імпортує три бібліотеки (без опублікованих версій); стеля 2 обрізала б імпорти.
        var world = await ArrangeAsync(Reader.OwnOwnMonth);
        await using (var arrange = world.Builder.CreateContext())
        {
            for (var i = 0; i < 3; i++)
            {
                var library = new Methodology(EcrCode.Create("F7L_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()), Name("lib"));
                arrange.Methodologies.Add(library);
                await arrange.SaveChangesAsync();
                arrange.MethodologyImports.Add(new MethodologyImport(world.VersionId, library.Id, world.MethodologyId));
            }

            await arrange.SaveChangesAsync();
        }

        await using var db = world.Builder.CreateContext();
        var uncapped = await Job(db, Substitute.For<IBackgroundJobScheduler>(), new Runner(), Now)
            .ScriptFieldReadsAsync([world.MethodologyId], CancellationToken.None);
        Assert.False(uncapped[world.MethodologyId].All);

        var capped = await Job(db, Substitute.For<IBackgroundJobScheduler>(), new Runner(), Now, readFieldsCap: 2)
            .ScriptFieldReadsAsync([world.MethodologyId], CancellationToken.None);
        Assert.True(capped[world.MethodologyId].All);
    }

    // ───── стенд ─────

    /// <summary>How the month columns say which name they hold.</summary>
    public enum MonthNames
    {
        /// <summary>By their codes.</summary>
        ByCode,

        /// <summary>By links of the template; the codes follow another scheme.</summary>
        LinkedOtherCode,

        /// <summary>Links give the columns to another name; the codes still look like the name the script reads.</summary>
        LinkedOtherName,
    }

    private enum Reader
    {
        Alias,
        BoundFormulas,
        OwnOtherMonths,
        OwnOwnMonth,
        OwnByCode,
        OwnLegacy,
    }

    private static async Task AssertPassesAsync(World world, IBackgroundJobScheduler scheduler, params int[] months)
    {
        foreach (var month in months)
        {
            await scheduler.Received(1).EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.TargetOf(world.Doc.DocumentId, new PeriodKey(Period(month))),
                Arg.Is<object?>(p => p is RecalculationRequest
                                     && ((RecalculationRequest)p).ForeignOwnerPass
                                     && ((RecalculationRequest)p).PeriodKey == Period(month)
                                     && ((RecalculationRequest)p).CascadePeriods == null),
                Arg.Any<CancellationToken>(),
                Arg.Any<int?>());
        }

        await scheduler.ReceivedWithAnyArgs(months.Length).EnqueueCoalescedAsync<IRecalculationJob>(default!, default, default, default);
    }

    private static RecalculationRequest Request(World world, int periodKey)
        => new(ProjectId: world.Doc.ProjectId, DocumentId: world.Doc.DocumentId, PeriodKey: periodKey, TriggeredByUserId: 7);

    private static async Task RunAsync(
        World world, IBackgroundJobScheduler scheduler, Runner runner, RecalculationRequest request, DateTime? at = null)
    {
        await using var db = world.Builder.CreateContext();
        await Job(db, scheduler, runner, at ?? Now).ExecuteAsync(request, new NoOpProgress(), CancellationToken.None);
    }

    private static RecalculationJob Job(
        EcrDbContext db, IBackgroundJobScheduler scheduler, Runner runner, DateTime at, int? readFieldsCap = null)
    {
        var clock = new TestClock(at);
        var registry = Substitute.For<ITemplateLayoutRegistry>();
        registry.HasAny.Returns(true);
        registry.IsYearVersion(Arg.Any<int>()).Returns(true);
        registry.IsYearSheet(Arg.Any<int>()).Returns(true);

        return new RecalculationJob(
            db,
            runner,
            RunHandler(db, clock),
            FormulaService(),
            clock,
            jobs: scheduler,
            audit: new AuditWriter(db),
            monthRouter: new MonthColumnRouter(db, Substitute.For<IConfiguration>(), registry))
        {
            CompletionBusyDelay = TimeSpan.Zero,
            ReadFieldsCap = readFieldsCap ?? 5_000, // типова стеля (MaxBindings)
        };
    }

    /// <summary>
    /// Документ річної розкладки, періоди 1–3: місячні колонки M1..M12 — <c>Formula</c>, звичайна колонка — <c>Calculated</c>
    /// (вихід методології-читача).
    /// </summary>
    private async Task<World> ArrangeAsync(
        Reader reader, MonthNames names = MonthNames.ByCode, TemplateLayout layout = TemplateLayout.YearWithMonthColumns)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: Period(1), columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        for (var month = 2; month <= 3; month++)
        {
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Period(month)));
        }

        await using var db = builder.CreateContext();

        // In the database too: the registry of Job() alone would leave a version with a table per month, which has other rules.
        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId).ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, layout));
        foreach (var month in new[] { 1, 2, 3 })
        {
            var period = await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Period(month));
            period.AdvanceTo(PeriodState.Open, Now);
        }

        // Місячні колонки — `F…_Mmm` (поле скрипта `row.F…[m]`, D-568), тип Formula.
        var field = "F" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var monthColumns = doc.MonthColumnDefIds.ToList();
        await db.ColumnDefs.Where(c => monthColumns.Contains(c.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, CellDataType.Formula));
        foreach (var column in await db.ColumnDefs.AsNoTracking().Where(c => monthColumns.Contains(c.Id)).ToListAsync())
        {
            var month = column.MonthNumber!.Value;
            var code = names == MonthNames.LinkedOtherCode ? $"M{month}_{field}" : $"{field}_M{month:00}";
            if (names != MonthNames.ByCode)
            {
                db.MonthInputAliases.Add(new MonthInputAlias(
                    doc.TableDefId, names == MonthNames.LinkedOtherCode ? field : "OTHER", month, column.Id));
            }

            await db.ColumnDefs.Where(c => c.Id == column.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Code, code));
        }
        var output = doc.ColumnDefIds.First(id => !monthColumns.Contains(id));
        await db.ColumnDefs.Where(c => c.Id == output)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, CellDataType.Calculated));
        await db.SaveChangesAsync();

        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId);
        var methodology = new Methodology(EcrCode.Create("F7R_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()), Name("reader"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now,
            reader == Reader.BoundFormulas ? MethodologyEngine.Formulas : MethodologyEngine.Script);
        if (reader != Reader.BoundFormulas)
        {
            var read = reader == Reader.OwnByCode ? $"{field}_M02" : $"{field}[period.Month]";
            version.SetScript($"rows from T1; var a = row.{read}; output Z : t = a;", [1]);
        }

        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        if (reader == Reader.Alias)
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, table.Code));
        }

        // ✎ D-568: перелік полів записано (як при публікації) — крім версії «до D-568».
        if (reader is Reader.Alias or Reader.OwnOtherMonths or Reader.OwnOwnMonth or Reader.OwnByCode)
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
        }

        if (reader is Reader.OwnOtherMonths or Reader.OwnOwnMonth)
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, field, otherMonths: reader == Reader.OwnOtherMonths));
        }

        if (reader == Reader.OwnByCode)
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, $"{field}_M02", otherMonths: false));
        }

        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, output, methodology.Id, "Z", "{}"));
        db.MethodologyOutputs.Add(new MethodologyOutput(
            version.Id, EcrCode.Create("Z"), await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(), 1));
        await db.SaveChangesAsync();

        return new World(builder, doc, version.Id, field, methodology.Id);
    }

    private static RunCalculationHandler RunHandler(EcrDbContext db, TestClock clock)
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            clock);

    private static Ecr.Application.Recalculation.RecalculationService FormulaService()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new(
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            new TestClock(Now),
            Substitute.For<IUnitOfWork>(), Substitute.For<ISheetEditGate>());
    }

    private static int Period(int month) => (Year * 100) + month;

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record World(TestDocumentBuilder Builder, TestDocument Doc, int VersionId, string Field, int MethodologyId);

    /// <summary>Фейк оркестратора: нічого не рахує, лише записує періоди.</summary>
    private sealed class Runner : ICalculationRunner
    {
        public List<int> Periods { get; } = [];

        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            Periods.Add(periodKey.Value);
            return Task.FromResult(new ModuleProfile());
        }
    }

    private sealed class NoOpProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
