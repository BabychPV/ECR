using Ecr.Application;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ integ-flert-ui (DESIGN-pi-composition-methodology §4.5–4.6) на РЕАЛЬНОМУ SQL Server: перерахунок розрахунку-суб'єкта за
/// зміною складу (AC-4, A→B без ручних кроків: правка довідника → прохід штампів → прогін → нове число; погоджений період
/// незмінний — AC-3) і експорт із <c>rpt.v_FlaringResults</c>.
/// </summary>
/// <remarks>
/// Дані — вигадані (правило власника 10.12): довідник <c>CSX_*</c>, вихід <c>Y = Volume × FACTOR</c>, періоди 2097xx.
/// Довідник читає скрипт (<c>REGFIELD(REGFIND(…))</c>); ребро «версія → довідник» — <c>cfg.RegistryUse</c>, як його пише
/// <c>ScriptMaterializer</c> при публікації. Правка значення — разом із <c>BumpDataRevision</c>, як у <c>RegistryEntryWriter</c>.
/// Мутаційні докази (локально, не комітити): (1) у <see cref="CalcSubjectCompositionSweep"/> не порівнювати штамп (ставити
/// кожен відкритий) — червоніє <see cref="Свіжий_період_не_ставиться_повторно"/>; (2) ставити й погоджені — червоніє
/// <see cref="Зміна_складу_перераховує_відкритий_період_сама__погоджений_не_чіпає"/>; (3) <c>CompleteRunAsync</c> не пише
/// штамп — червоніють обидва.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcSubjectCompositionSqlTests(SqlServerFixture sql)
{
    private static readonly System.Text.Json.JsonSerializerOptions WebOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    private static readonly DateTime Now = new(2097, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-4")]
    public async Task Зміна_складу_перераховує_відкритий_період_сама__погоджений_не_чіпає()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m), Row("EF2", 5m)];
        await RunAsync(f, 209703);
        await RunAsync(f, 209704);
        await ApproveAsync(f, 209704);
        Assert.Equal(["EF1|20", "EF2|10"], await CurrentShapeAsync(f, 209703));

        // A: нова версія складу — значення довідника змінено, ревізія даних піднялась (як пише RegistryEntryWriter).
        await SetFactorAsync(f, 3m);

        // Прохід штампів (розклад кожні 10 хв або постановка з екрана складу) — без жодної дії людини.
        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal((1, 1, 0), (sweep.Queued, sweep.ApprovedChanged, sweep.Failed));
        var request = Assert.Single(queued);
        Assert.Equal((f.SubjectId, 209703, (int?)null), (request.SubjectId, request.PeriodKey, request.UserId));

        // Поставлену задачу виконує черга — тим самим обробником, що й кнопка «Перерахувати».
        await RunAsync(f, request.PeriodKey, userId: null);

        // B: числа відкритого періоду — на новому складі; погоджений — незмінний.
        Assert.Equal(["EF1|30", "EF2|15"], await CurrentShapeAsync(f, 209703));
        Assert.Equal(["EF1|20", "EF2|10"], await CurrentShapeAsync(f, 209704));

        // Після перерахунку відкритий свіжий; погоджений лишається «склад змінено після погодження».
        queued.Clear();
        var again = await SweepAsync(f, queued);
        Assert.Equal((0, 1), (again.Queued, again.ApprovedChanged));
        Assert.Empty(queued);
    }

    /// <summary>
    /// ✎ fx-flert-fg-new-version (AC-2): нова версія методології від тієї ж дати (як <c>flert-provision --new-version</c>: стара —
    /// <c>Deprecated</c>) входів не змінює, але прохід сам ставить ВІДКРИТИЙ період, пораханий старою версією; прогін бере нову;
    /// погоджений період — незмінний, на старій версії; після перерахунку — нічого не ставиться. ⛔ Мутація (локально): у проході
    /// не дивитися <c>PeriodsOnSupersededVersionsAsync</c> — червоне (0 поставлено); ставити й погоджені — червоне (2).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Нова_версія_від_тієї_ж_дати_перераховує_відкритий_період__погоджений_на_старій_версії()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209703);
        await RunAsync(f, 209704);
        await ApproveAsync(f, 209704);

        var (oldId, newId) = await SupersedeAsync(f);

        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal((1, 0), (sweep.Queued, sweep.ApprovedChanged));
        Assert.Equal(209703, Assert.Single(queued).PeriodKey);

        await RunAsync(f, 209703, userId: null);
        Assert.Equal(["EF1|200"], await CurrentShapeAsync(f, 209703));
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209704));
        Assert.Equal([newId], await VersionsOfAsync(f, 209703));
        Assert.Equal([oldId], await VersionsOfAsync(f, 209704));

        queued.Clear();
        Assert.Equal(0, (await SweepAsync(f, queued)).Queued);
        Assert.Empty(queued);
    }

    /// <summary>
    /// ✎ fx-flert-fg-new-version (MED-1 огляду #1167): прогін, що впав на тому самому складі ДО нової версії, не блокує перерахунку на
    /// новій версії — прохід ставить період один раз на кожну нову версію; повторне падіння вже на новій версії не ставиться щоразу.
    /// ⛔ Доказ: прибрати умову позначки версій у проході — червоне (0 поставлено замість 1).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Прогін_що_впав_до_нової_версії__ставиться_раз_на_нову_версію()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209705);
        f.Source.Fail = true;
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(f, 209705, userId: null));

        await SupersedeAsync(f);

        var queued = new List<CalcSubjectRunRequest>();
        Assert.Equal(1, (await SweepAsync(f, queued)).Queued);

        // Прогін на новій версії теж падає (джерело недоступне) — більше не ставиться щоразу.
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(f, 209705, userId: null));
        queued.Clear();
        Assert.Equal(0, (await SweepAsync(f, queued)).Queued);

        f.Source.Fail = false;
        await RunAsync(f, 209705, userId: null);
        Assert.Equal(["EF1|200"], await CurrentShapeAsync(f, 209705));
    }

    /// <summary>
    /// ✎ fx-calc-subject-superseded-scan (MED-2 огляду #1167): прохід «період на заміщеній версії» не читає результати вічно. Погоджений
    /// період на старій версії не читається й не повертається (B69); відкритий — знаходиться; після перерахунку на новій версії
    /// суб'єкт звірено, і подальші проходи результатів не читають, доки не з'явиться новий прогін.
    /// ⛔ Мутації (локально): прибрати <c>MarkClean</c> — «звірено» червоне (читань росте); не відсіювати погоджені — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Прохід_заміщених_версій_зупиняється_після_звірки__погоджені_не_читаються()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209703);
        await RunAsync(f, 209704);
        await ApproveAsync(f, 209704);
        await SupersedeAsync(f);
        var memo = new CalcSubjectSupersededScanMemo();

        async Task<IReadOnlyCollection<int>> ScanAsync()
        {
            await using var db = f.Builder.CreateContext();
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)), supersededMemo: memo);
            return (await store.PeriodsOnSupersededVersionsAsync(f.SubjectId, [209703, 209704], default)).Periods;
        }

        // Відкритий на старій версії — знайдено; погоджений (теж на старій) — ні.
        Assert.Equal([209703], await ScanAsync());
        Assert.Equal(1, memo.Reads);
        Assert.Equal([209703], await ScanAsync()); // знайдене застаріле читається знову, не запам'ятовується

        await RunAsync(f, 209703, userId: null);
        var before = memo.Reads;
        Assert.Empty(await ScanAsync()); // звірено: одне читання підтвердило
        Assert.Equal(before + 1, memo.Reads);
        for (var i = 0; i < 3; i++)
        {
            Assert.Empty(await ScanAsync());
        }

        Assert.Equal(before + 1, memo.Reads); // далі — без читання результатів

        // Новий прогін (змінився відбиток) — звірка знову, один раз.
        await RunAsync(f, 209703, userId: null);
        Assert.Empty(await ScanAsync());
        Assert.Empty(await ScanAsync());
        Assert.Equal(before + 2, memo.Reads);
    }

    /// <summary>Суб'єкт у стані «звірено»: відкритий 209703 на новій версії, погоджений 209704 на старій; пам'ять уже має «чисто».</summary>
    private async Task<(Fixture F, CalcSubjectSupersededScanMemo Memo, Func<Task<IReadOnlyCollection<int>>> Scan)> CleanStateAsync()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209703);
        await RunAsync(f, 209704);
        await ApproveAsync(f, 209704);
        await SupersedeAsync(f);
        await RunAsync(f, 209703, userId: null);
        var memo = new CalcSubjectSupersededScanMemo();
        var scan = async () =>
        {
            await using var db = f.Builder.CreateContext();
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)), supersededMemo: memo);
            return (IReadOnlyCollection<int>)(await store.PeriodsOnSupersededVersionsAsync(f.SubjectId, [209703, 209704], default)).Periods;
        };
        Assert.Empty(await scan());
        var reads = memo.Reads;
        Assert.Empty(await scan());
        Assert.Equal(reads, memo.Reads); // «чисто» запам'ятано
        return (f, memo, scan);
    }

    /// <summary>
    /// ✎ огляд #1174 MED-2: після «чисто» публікація ще однієї версії (набір заміщених змінюється) повертає період, пораханий
    /// попередньою «новою» версією. ⛔ Мутація «відбиток = лише останній прогін» — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Публікація_після_чисто_повертає_період_на_щойно_заміщеній_версії()
    {
        var (f, _, scan) = await CleanStateAsync();
        await SupersedeAsync(f);
        Assert.Equal([209703], await scan());
    }

    /// <summary>✎ огляд #1174 MED-2: Reopen погодженого періоду на старій версії після «чисто» повертає його. ⛔ Мутація «лише останній прогін» — червоне.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Reopen_після_чисто_повертає_період_на_старій_версії()
    {
        var (f, _, scan) = await CleanStateAsync();
        await using (var db = f.Builder.CreateContext())
        {
            _ = await db.CalcSubjectPeriods
                .Where(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == 209704)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, CalcSubjectPeriodStatus.Open));
        }

        Assert.Equal([209704], await scan());
    }

    /// <summary>
    /// ✎ огляд #1174 MED-1/MED-2: поки в суб'єкта є прогін Running (стартував до публікації, ще не Current), «чисто» не
    /// запам'ятовується; після завершення — звірка один раз. ⛔ Мутація «лише останній прогін / MarkClean при Running» — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Прогін_у_польоті_не_дає_запам_ятати_чисто()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209703);
        await SupersedeAsync(f);
        await RunAsync(f, 209703, userId: null);

        long runId;
        await using (var db = f.Builder.CreateContext())
        {
            runId = await new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)))
                .StartRunAsync(f.SubjectId, 209703, null, Now, default);
        }

        var memo = new CalcSubjectSupersededScanMemo();
        async Task ScanAsync()
        {
            await using var db = f.Builder.CreateContext();
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)), supersededMemo: memo);
            _ = await store.PeriodsOnSupersededVersionsAsync(f.SubjectId, [209703], default);
        }

        await ScanAsync();
        await ScanAsync();
        await ScanAsync();
        Assert.Equal(3, memo.Reads); // Running — щоразу читаємо, нічого не запам'ятовано

        await using (var db = f.Builder.CreateContext())
        {
            _ = await db.CalculationRuns.Where(r => r.Id == runId)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Failed"));
        }

        await ScanAsync();
        await ScanAsync();
        Assert.Equal(4, memo.Reads);
    }

    /// <summary>Нова версія від тієї ж дати (як `flert-provision --new-version`): стара — Deprecated, нова — Y × 10.</summary>
    private static async Task<(int OldId, int NewId)> SupersedeAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        var methodologyId = await db.CalcSubjects.Where(s => s.Id == f.SubjectId).Select(s => s.MethodologyId!.Value).SingleAsync();
        var old = await db.MethodologyVersions.SingleAsync(v => v.MethodologyId == methodologyId && v.Status == TemplateVersionStatus.Published);
        var text = old.ScriptText!.Replace("row.Volume * factor", "row.Volume * factor * 10", StringComparison.Ordinal);
        var label = (await db.MethodologyVersions.CountAsync(v => v.MethodologyId == methodologyId) + 1) + ".0";
        var next = new MethodologyVersion(methodologyId, label, CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        next.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        next.SetScript(text, ScriptCompiler.Hash(text));
        old.Deprecate();
        next.Publish(2, "new version, same date", old.EffectiveFrom!.Value, testsPassed: true, Now);
        db.MethodologyVersions.Add(next);
        await db.SaveChangesAsync();
        var output = new MethodologyOutput(next.Id, EcrCode.Create("Y"), await db.Units.Where(u => u.Code == f.UnitCode).Select(u => u.Id).FirstAsync(), 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(next.Id, "script", f.RegistryId, fieldPath: null));
        await db.SaveChangesAsync();
        return (old.Id, next.Id);
    }

    private static async Task<List<int>> VersionsOfAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var rows = await new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)))
            .ReadResultsAsync(f.SubjectId, periodKey, 100, default);
        return [.. rows.Select(r => r.MethodologyVersionId).Distinct()];
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-4")]
    public async Task Свіжий_період_не_ставиться_повторно()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209705);

        await using (var db = f.Builder.CreateContext())
        {
            var period = await db.CalcSubjectPeriods.AsNoTracking().SingleAsync(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == 209705);
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
            Assert.Equal((await store.CompositionStampsAsync(f.SubjectId, [209705], default))[209705], period.CompositionStamp);
            Assert.Equal(64, period.CompositionStamp!.Length);
        }

        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal(0, sweep.Queued);
        Assert.Empty(queued);
    }

    /// <summary>
    /// ✎ fx-low-followups-1312 (огляд #1100 LOW, AC-1): прохід у межах правки — суб'єкт, що НЕ читає змінений довідник, і періоди
    /// поза діапазоном правки не перераховуються й не міряються; межі приходять і з payload черги. Повний прохід (розклад) ловить усе.
    /// ⛔ Докази: прибрати фільтр <c>scope.Contains</c> або <c>ReadsAnyRegistryAsync</c> у проході — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-1")]
    public async Task Прохід_у_межах_правки_чіпає_лише_читачів_довідника_і_періоди_діапазону()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209703);
        await RunAsync(f, 209705);
        await SetFactorAsync(f, 3m);

        await using (var db = f.Builder.CreateContext())
        {
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
            Assert.True(await store.ReadsAnyRegistryAsync(f.SubjectId, [f.RegistryId], default));
            Assert.False(await store.ReadsAnyRegistryAsync(f.SubjectId, [f.RegistryId + 900_000], default));
        }

        // Інший довідник — суб'єкт не читає: нічого не ставиться.
        var queued = new List<CalcSubjectRunRequest>();
        await SweepAsync(f, queued, new CalcSubjectSweepScope([f.RegistryId + 900_000], 209703, null));
        Assert.Empty(queued);

        // Свій довідник, але діапазон правки лише 2097-05: січневий-березневий 209703 лишається.
        await SweepAsync(f, queued, new CalcSubjectSweepScope([f.RegistryId], 209705, 209712));
        Assert.Equal([209705], queued.Select(r => r.PeriodKey).ToList());

        // Межі з payload черги (JsonElement): діапазон 2097-03…2097-03 — лише 209703.
        queued.Clear();
        await SweepAsync(f, queued, new CalcSubjectSweepScope([f.RegistryId], 209703, 209703), viaJobPayload: true);
        Assert.Equal([209703], queued.Select(r => r.PeriodKey).ToList());

        // Повний прохід (розклад) — обидва.
        queued.Clear();
        await SweepAsync(f, queued);
        Assert.Equal([209703, 209705], queued.Select(r => r.PeriodKey).Order().ToList());
    }

    /// <summary>Межі проходу — частина цілі злиття: різні межі не зливаються (інакше правка гублена).</summary>
    [Fact]
    public void Ціль_злиття_залежить_від_меж()
    {
        var a = new CalcSubjectSweepScope([2, 1], 209703, null).TargetKey();
        Assert.Equal(a, new CalcSubjectSweepScope([1, 2, 2], 209703, null).TargetKey());
        Assert.NotEqual(a, new CalcSubjectSweepScope([1, 2], 209704, null).TargetKey());
        Assert.NotEqual(a, new CalcSubjectSweepScope([1, 3], 209703, null).TargetKey());
        Assert.StartsWith(CalcSubjectCompositionSweep.Target, a, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ AZ-9 (аудит calc-perf): сховище само відмовляє погодити відкритий період, чий склад змінився після прогону, — у
    /// транзакції погодження (раніше вирішувала лише служба ДО виклику, і сховище погоджувало будь-який порахований відкритий
    /// період: <c>Approved</c>). Після перерахунку той самий період погоджується. ⛔ Доказ: прибрати порівняння штампів у
    /// <c>CalcSubjectStore.ApproveAsync</c> — червоне (повертає <c>Approved</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-4")]
    public async Task Сховище_не_погоджує_період_зі_складом_зміненим_після_прогону()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209706);
        await SetFactorAsync(f, 3m);

        await using (var db = f.Builder.CreateContext())
        {
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
            Assert.Equal(CalcSubjectApproveOutcome.CompositionStale, await store.ApproveAsync(f.SubjectId, 209706, 7, Now, default));
            var period = await store.FindPeriodAsync(f.SubjectId, 209706, default);
            Assert.Equal(CalcSubjectPeriodStatus.Open, period!.Status);
        }

        await RunAsync(f, 209706);
        await ApproveAsync(f, 209706);
    }

    /// <summary>
    /// ✎ огляд #1100 №1: періоди, пораховані до штампів (<c>CompositionStamp = NULL</c>), після викатки — не «склад змінено»:
    /// прохід не ставить відкритий на перерахунок і не позначає погоджений, а ставить обом вихідний штамп; наступна правка
    /// складу вже видна. ⛔ Доказ: прибрати гілку <c>CompositionStamp is null</c> у проході — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-3")]
    public async Task Період_без_штампа_отримує_вихідний_штамп_без_перерахунку()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209707);
        await RunAsync(f, 209708);
        await ApproveAsync(f, 209708);
        var approvedAtBefore = await ApprovedAtAsync(f, 209708);
        Assert.NotNull(approvedAtBefore);
        await using (var db = f.Builder.CreateContext())
        {
            // Як після викатки: прогони до цієї гілки штампа не писали.
            await db.CalcSubjectPeriods.Where(p => p.CalcSubjectId == f.SubjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.CompositionStamp, (string?)null));
        }

        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal((0, 0), (sweep.Queued, sweep.ApprovedChanged));
        Assert.Empty(queued);

        // ✎ fx-low-followups-1312 (огляд #1100 LOW): дозапис вихідного штампа не чіпає погодження.
        Assert.Equal(approvedAtBefore, await ApprovedAtAsync(f, 209708));

        await using (var db = f.Builder.CreateContext())
        {
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
            var periods = await store.ListPeriodsAsync(f.SubjectId, default);
            var stamps = await store.CompositionStampsAsync(f.SubjectId, [.. periods.Select(p => p.PeriodKey)], default);
            Assert.All(periods, p => Assert.Equal(stamps[p.PeriodKey], p.CompositionStamp));
        }

        // Наступна правка складу — уже зміна: відкритий ставиться, погоджений лічиться.
        await SetFactorAsync(f, 3m);
        var after = await SweepAsync(f, queued);
        Assert.Equal((1, 1), (after.Queued, after.ApprovedChanged));
    }

    /// <summary>
    /// ✎ огляд #1100 №2: прогін, що впав на поточному складі, не ставиться знову кожні 10 хв; нова правка складу — ставиться.
    /// ⛔ Доказ: прибрати перевірку <c>FailedAttemptStampAsync</c> у проході — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогін_що_впав_на_тому_самому_складі_не_ставиться_знову()
    {
        var f = await ArrangeAsync(factor: 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209709);
        await SetFactorAsync(f, 3m);

        var queued = new List<CalcSubjectRunRequest>();
        Assert.Equal(1, (await SweepAsync(f, queued)).Queued);

        // Поставлений прогін падає (джерело недоступне) — штамп періоду лишається старим.
        f.Source.Fail = true;
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(f, 209709, userId: null));
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209709));

        queued.Clear();
        Assert.Equal(0, (await SweepAsync(f, queued)).Queued);
        Assert.Empty(queued);

        // Новий склад — нова спроба.
        f.Source.Fail = false;
        await SetFactorAsync(f, 4m);
        Assert.Equal(1, (await SweepAsync(f, queued)).Queued);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Експорт_читає_rpt_v_FlaringResults__лише_актуальний_прогін_і_фільтр_суб_єкта()
    {
        var a = await ArrangeAsync(factor: 2m);
        var b = await ArrangeAsync(factor: 1m);
        a.Source.Rows = [Row("EF1", 10m)];
        b.Source.Rows = [Row("EF9", 4m)];
        await RunAsync(a, 209706);
        a.Source.Rows = [Row("EF1", 7m), Row("EF2", 1m)];
        await RunAsync(a, 209706);   // заміняє перший: у виді — лише другий прогін
        await RunAsync(b, 209706);
        await ApproveAsync(b, 209706);

        await using var db = a.Builder.CreateContext();
        var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));

        var onlyA = await store.ReadExportAsync(209706, a.SubjectId, 100, default);
        Assert.Equal(
            [$"{a.Code}|EF1|Y|14|Open", $"{a.Code}|EF2|Y|2|Open"],
            onlyA.Select(r => FormattableString.Invariant($"{r.SubjectCode}|{r.SourceRowKey}|{r.OutputCode}|{r.Value:0.####}|{r.PeriodStatus}")).ToList());
        Assert.All(onlyA, r => Assert.Equal(a.UnitCode, r.UnitCode));

        var all = await store.ReadExportAsync(209706, null, 100, default);
        Assert.Contains(all, r => r.SubjectCode == b.Code && r.SourceRowKey == "EF9" && r.Value == 4m && r.PeriodStatus == "Approved");
        Assert.Equal(3, all.Count(r => r.SubjectCode == a.Code || r.SubjectCode == b.Code));

        // Стеля — у запиті, а не після читання.
        Assert.Single(await store.ReadExportAsync(209706, a.SubjectId, 1, default));
    }

    /// <summary>
    /// ✎ PERF-5 (аудит calc-perf): в області проходу (<c>ShareRegistryTokens</c>) агрегат токенів значень довідників читається
    /// ОДИН раз на кілька суб'єктів (до правки — раз на кожен: 2 на двох), а штампи — ті самі, що без області.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прохід_читає_токени_довідників_раз_а_штампи_ті_самі()
    {
        var a = await ArrangeAsync(factor: 2m);
        var b = await ArrangeAsync(factor: 1m);
        a.Source.Rows = [Row("EF1", 10m)];
        b.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(a, 209707);
        await RunAsync(b, 209707);

        var counter = new TokenQueryCounter();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
        var plainA = await store.CompositionStampsAsync(a.SubjectId, [209707], default);
        var plainB = await store.CompositionStampsAsync(b.SubjectId, [209707], default);
        Assert.Equal(2, counter.Count);

        IReadOnlyDictionary<int, string> sharedA, sharedB;
        using (store.ShareRegistryTokens())
        {
            sharedA = await store.CompositionStampsAsync(a.SubjectId, [209707], default);
            sharedB = await store.CompositionStampsAsync(b.SubjectId, [209707], default);
        }

        Assert.Equal(3, counter.Count);
        Assert.Equal(plainA[209707], sharedA[209707]);
        Assert.Equal(plainB[209707], sharedB[209707]);

        // Після області — знову свіжі токени на кожен виклик.
        _ = await store.CompositionStampsAsync(a.SubjectId, [209707], default);
        Assert.Equal(4, counter.Count);
    }

    /// <summary>Лічильник запитів-агрегатів токенів значень довідників.</summary>
    private sealed class TokenQueryCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM dic.RegistryValue x", StringComparison.Ordinal)
                && command.CommandText.Contains("GROUP BY e.RegistryDefId", StringComparison.Ordinal))
            {
                Count++;
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // ─── Допоміжне ────────────────────────────────────────────────────────────

    private sealed record Fixture(
        TestDocumentBuilder Builder, int SubjectId, string Code, int RegistryId, long EntryId, int FieldId, string UnitCode, FakeTableSource Source);

    private async Task<Fixture> ArrangeAsync(decimal factor)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();

        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => new { u.Id, u.Code }).FirstAsync();

        // Вигаданий довідник складу: запис C1 з числовим полем FACTOR.
        var registry = new RegistryDef(EcrCode.Create("CSX_" + tag), Name("composition"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var field = new RegistryFieldDef(registry.Id, EcrCode.Create("FACTOR"), Name("factor"), CellDataType.Decimal, 1);
        db.RegistryFieldDefs.Add(field);
        var entry = new RegistryEntry(registry.Id, EcrCode.Create("C1"), Name("c1"), 1, Now);
        entry.SetOrdinal(1);
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        var value = new RegistryValue(entry.Id, field.Id);
        value.Set(CellDataType.Decimal, factor, null);
        db.RegistryValues.Add(value);

        var methodology = new Methodology(EcrCode.Create("CSC_" + tag), Name("subject"));
        db.Methodologies.Add(methodology);
        var source = new DataSource(EcrCode.Create("SRC_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        var text = $"rows from FLERT;\nvar factor = REGFIELD(REGFIND(\"CSX_{tag}\", \"C1\"), \"FACTOR\");\noutput Y: kg = row.Volume * factor;";
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(2097, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var output = new MethodologyOutput(version.Id, EcrCode.Create("Y"), unit.Id, 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);

        // Ребро «версія читає довідник» — як ScriptMaterializer.ReplaceRegistryUsesAsync при публікації.
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "script", registry.Id, fieldPath: null));

        var code = "FLERT_TEST_" + tag;
        var subject = new CalcSubject(
            code, "Test " + tag, source.Id,
            "SELECT EFID, StartTime, Volume FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
            "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();

        return new Fixture(builder, subject.Id, code, registry.Id, entry.Id, field.Id, unit.Code, new FakeTableSource());
    }

    private static async Task SetFactorAsync(Fixture f, decimal factor)
    {
        await using var db = f.Builder.CreateContext();
        var value = await db.RegistryValues.SingleAsync(v => v.RegistryEntryId == f.EntryId && v.RegistryFieldDefId == f.FieldId);
        value.Set(CellDataType.Decimal, factor, null);
        var registry = await db.RegistryDefs.SingleAsync(r => r.Id == f.RegistryId);
        registry.BumpDataRevision();
        await db.SaveChangesAsync();
    }

    private static object?[] Row(string efid, decimal volume) => [efid, new DateTime(2097, 3, 5, 10, 0, 0), volume];

    private async Task RunAsync(Fixture f, int periodKey, int? userId = 7)
    {
        f.Source.Month = periodKey % 100;
        await using var provider = Provider(f.Source, Substitute.For<IBackgroundJobScheduler>());
        await using var scope = provider.CreateAsyncScope();
        _ = await scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>()
            .RunAsync(f.SubjectId, periodKey, userId, CancellationToken.None);
    }

    private async Task<CalcSubjectSweepResult> SweepAsync(Fixture f, List<CalcSubjectRunRequest> queued, CalcSubjectSweepScope? scope = null, bool viaJobPayload = false)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<ICalcSubjectRunJob>(default!, default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                var request = (CalcSubjectRunRequest)call.ArgAt<object?>(1)!;
                Assert.Equal(CalcSubjectService.TargetKey(request.SubjectId, request.PeriodKey), call.ArgAt<string>(0));

                // Прохід бачить усі суб'єкти спільної тестової бази — беремо лише свій.
                if (request.SubjectId == f.SubjectId)
                {
                    queued.Add(request);
                }

                return "job-" + request.PeriodKey;
            });
        // ✎ PERF-1: потік ставиться маркером лейна recalc — той самий облік.
        jobs.EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(default!, default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                var request = (CalcSubjectRunRequest)call.ArgAt<object?>(1)!;
                Assert.Equal(CalcSubjectService.TargetKey(request.SubjectId, request.PeriodKey), call.ArgAt<string>(0));

                // Прохід бачить усі суб'єкти спільної тестової бази — беремо лише свій.
                if (request.SubjectId == f.SubjectId)
                {
                    queued.Add(request);
                }

                return "job-" + request.PeriodKey;
            });

        await using var provider = Provider(f.Source, jobs);
        await using var scope2 = provider.CreateAsyncScope();
        var sweepService = scope2.ServiceProvider.GetRequiredService<CalcSubjectCompositionSweep>();
        CalcSubjectSweepResult result;
        if (viaJobPayload)
        {
            // ✎ fx-low-followups-1312: задача розбирає payload черги (JsonElement) у межі проходу.
            var payload = System.Text.Json.JsonSerializer.SerializeToElement(
                scope, WebOptions);
            await new Ecr.Infrastructure.Jobs.CalcSubjectCompositionJob(sweepService)
                .ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None);
            result = new CalcSubjectSweepResult(0, 0, 0, null);
        }
        else
        {
            result = await sweepService.RunAsync(scope, CancellationToken.None);
        }

        // Лічильники — лише свого суб'єкта: прохід бачить і суб'єкти інших тестів спільної бази.
        await using var db = f.Builder.CreateContext();
        var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
        var periods = await store.ListPeriodsAsync(f.SubjectId, default);
        var stamps = periods.Count == 0
            ? new Dictionary<int, string>()
            : await store.CompositionStampsAsync(f.SubjectId, [.. periods.Select(p => p.PeriodKey)], default);
        var approvedChanged = periods
            .Count(p => p.Status == CalcSubjectPeriodStatus.Approved && p.LastRunId is not null && p.CompositionStamp != stamps[p.PeriodKey]);
        Assert.Equal(0, result.Failed);
        return new CalcSubjectSweepResult(queued.Count, approvedChanged, result.Failed, result.FirstError);
    }

    private static async Task<DateTime?> ApprovedAtAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        return (await db.CalcSubjectPeriods.AsNoTracking()
            .SingleAsync(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == periodKey)).ApprovedAt;
    }

    private async Task ApproveAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
        Assert.Equal(CalcSubjectApproveOutcome.Approved, await store.ApproveAsync(f.SubjectId, periodKey, 7, Now, default));
    }

    private static async Task<List<string>> CurrentShapeAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var rows = await new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)))
            .ReadResultsAsync(f.SubjectId, periodKey, 100, default);
        return [.. rows.Select(r => FormattableString.Invariant($"{r.SourceRowKey}|{r.Value:0.####}")).Order(StringComparer.Ordinal)];
    }

    private ServiceProvider Provider(FakeTableSource source, IBackgroundJobScheduler jobs)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton<ICurrentUser>(Substitute.For<ICurrentUser>());
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
        services.AddScoped(_ => jobs);
        services.AddSingleton<IExternalTableSource>(source);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Джерело-фейк SQL: віддає задані рядки (дата — у місяці прогону).</summary>
    private sealed class FakeTableSource : IExternalTableSource
    {
        public IReadOnlyList<object?[]> Rows { get; set; } = [];

        public int Month { get; set; } = 3;

        /// <summary>Джерело недоступне: прогін падає (огляд #1100 №2).</summary>
        public bool Fail { get; set; }

        public ExternalTransport Transport => ExternalTransport.Sql;

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => ReadTableAsync(dataSourceId, queryKey, fallbackQuery, new Dictionary<string, object?>(), maxRows, ct);

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId,
            string queryKey,
            string? fallbackQuery,
            IReadOnlyDictionary<string, object?> parameters,
            int maxRows,
            CancellationToken ct)
            => Fail
                ? throw new InvalidOperationException("source unavailable (test)")
                : Task.FromResult(new ExternalTable(
                ["EFID", "StartTime", "Volume"],
                [.. Rows.Select(r => (IReadOnlyList<object?>)new object?[] { r[0], new DateTime(2097, Month, 5, 10, 0, 0), r[2] })],
                false));
    }
}
