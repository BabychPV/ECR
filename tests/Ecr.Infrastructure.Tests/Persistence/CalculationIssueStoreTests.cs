// tests/Ecr.Infrastructure.Tests/Persistence/CalculationIssueStoreTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// AN-69: <c>calc.CalculationIssue</c> тримає лише поточні проблеми - прохід замінює свої рядки, копія аркуша не
/// змішується з оригіналом, стеля 1000 на таблицю, читання - одна SQL-команда.
/// </summary>
/// <remarks>
/// ⚠ Потребують таблиці <c>calc.CalculationIssue</c> - запускаються лише після міграції CI01 (до неї модель EF
/// розходиться зі схемою, фікстура не будує базу). Мутації (після CI01): прибрати <c>ExecuteDeleteAsync</c> у
/// <c>ReplaceAsync</c> - червоніє тест заміни; прибрати <c>Take(MaxPerTable)</c> - тест стелі; прибрати умову
/// <c>SheetCopyId</c> у <c>ListAsync</c> - тест копії.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalculationIssueStoreTests(SqlServerFixture sql)
{
    private static readonly DateTime T0 = new(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Другий_прохід_замінює_перший_а_виправлені_рядки_зникають()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202611);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;

        await store.ReplaceAsync(run, [table], [Issue(table, 1), Issue(table, 2), Issue(table, 3)], CancellationToken.None);
        await db.SaveChangesAsync();
        Assert.Equal([1, 2, 3], await RowNumbersAsync(store, f, null));

        await store.ReplaceAsync(run, [table], [Issue(table, 2)], CancellationToken.None);
        await db.SaveChangesAsync();
        Assert.Equal([2], await RowNumbersAsync(store, f, null));

        // Таблиця перераховано, проблем немає - порожньо (а не «лишилося старе»).
        await store.ReplaceAsync(run, [table], [], CancellationToken.None);
        await db.SaveChangesAsync();
        Assert.Empty(await RowNumbersAsync(store, f, null));
    }

    /// <remarks>
    /// ✎ 10.11 (doc 95): відхилений правилом категорії рядок зберігається своїм видом і методологією — читання виводить з
    /// них правило й колонки. Мутація: не передавати <c>issue.Kind</c> у конструктор — вид стає NoMatchingRule, тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відхилений_правилом_категорії_рядок_зберігається_своїм_видом_і_методологією()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202704);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;

        await store.ReplaceAsync(
            run,
            [table],
            [
                Issue(table, 1),
                new CalculationIssueInput(table, 2, "R2", f.MethodologyId, ICalculationIssueStore.CategoryRuleRejected),
            ],
            CancellationToken.None);
        await db.SaveChangesAsync();

        var rows = await store.ListAsync(f.Document.DocumentId, f.Period, null, CancellationToken.None);
        Assert.Equal(ICalculationIssueStore.NoMatchingRule, rows.Single(r => r.RowNumber == 1).Kind);
        var rejected = rows.Single(r => r.RowNumber == 2);
        Assert.Equal(ICalculationIssueStore.CategoryRuleRejected, rejected.Kind);
        Assert.Equal(f.MethodologyId, rejected.MethodologyId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Копія_аркуша_не_змішується_з_оригіналом_і_заміна_оригіналу_її_не_чіпає()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202612);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;

        // AN-160: таблиця без активної прив'язки проблем не тримає - для цього тесту вона прив'язана.
        db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
            f.Document.TableDefId, f.Document.ColumnDefIds[0], f.MethodologyId, "OUT1", "{}"));
        await db.SaveChangesAsync();

        // Проблема копії записана напряму (екземпляр копії вимагає ланцюга DocumentSheet, тут не потрібного).
        db.CalculationIssues.Add(new CalculationIssue(
            f.Document.DocumentId, f.Period, f.Document.TableDefId, sheetCopyId: 77, "RC", 9, null, run, T0));
        await db.SaveChangesAsync();

        await store.ReplaceAsync(run, [table], [Issue(table, 1)], CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal([1], await RowNumbersAsync(store, f, null));
        Assert.Equal([9], await RowNumbersAsync(store, f, 77));
        Assert.Empty(await RowNumbersAsync(store, f, 78));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Понад_стелю_на_таблицю_зберігається_1000_найменших_номерів_а_решта_рахується()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202701);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;

        var dropped = await store.ReplaceAsync(
            run, [table], [.. Enumerable.Range(1, 1005).Select(n => Issue(table, n))], CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal(5, dropped);
        var stored = await RowNumbersAsync(store, f, null);
        Assert.Equal(ICalculationIssueStore.MaxPerTable, stored.Count);
        Assert.Equal(1, stored[0]);
        Assert.Equal(1000, stored[^1]);
    }

    /// <remarks>
    /// ⚡ b31 issues-sql: читання кількох періодів — ОДНА команда, для кожного періоду той самий перелік (порядок, коди), що й
    /// <c>ListAsync</c>; період без проблем — порожній. Мутація: фільтр <c>keys.Contains(i.PeriodKey)</c> замінити на перший
    /// ключ — червоніє на періоді з проблемами, що не перший.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Читання_кількох_періодів_дві_команди_і_той_самий_перелік_що_по_періоду()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202705);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;
        await store.ReplaceAsync(
            run, [table], [Issue(table, 1, f.MethodologyId), Issue(table, 2), Issue(table, 3)], CancellationToken.None);
        await db.SaveChangesAsync();

        var empty = f.Period + 1;
        var single = await store.ListAsync(f.Document.DocumentId, f.Period, null, CancellationToken.None);

        using var counter = new SqlClientCommandCounter(new CommandTally());
        counter.Tally.Reset();
        var many = await store.ListForPeriodsAsync(f.Document.DocumentId, [empty, f.Period], null, CancellationToken.None);

        // The stored entries, and the rows without a result of the year (LateRowYearResults): two for any number of periods.
        counter.AssertObserved();
        Assert.Equal(2, counter.Tally.Snapshot().Total);
        Assert.Empty(many[empty]);
        Assert.Equal(3, single.Count);
        Assert.Equal(
            single.Select(r => (r.TableCode, r.RowNumber, r.RowKey, r.Kind, r.MethodologyCode, r.MethodologyId)),
            many[f.Period].Select(r => (r.TableCode, r.RowNumber, r.RowKey, r.Kind, r.MethodologyCode, r.MethodologyId)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Код_методології_у_читанні_це_код_методології_а_не_мітка_версії()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202703);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;
        var code = await db.Methodologies.AsNoTracking().Where(m => m.Id == f.MethodologyId).Select(m => m.Code).SingleAsync();
        var label = await db.MethodologyVersions.AsNoTracking().Where(v => v.Id == f.VersionId).Select(v => v.Version).SingleAsync();

        await store.ReplaceAsync(run, [table], [Issue(table, 1, f.MethodologyId), Issue(table, 2)], CancellationToken.None);
        await db.SaveChangesAsync();

        var rows = await store.ListAsync(f.Document.DocumentId, f.Period, null, CancellationToken.None);
        Assert.Equal(code, rows.Single(r => r.RowNumber == 1).MethodologyCode);
        Assert.NotEqual(label, rows.Single(r => r.RowNumber == 1).MethodologyCode);
        Assert.Null(rows.Single(r => r.RowNumber == 2).MethodologyCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Читання_проблем_це_дві_SQL_команди()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202702);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;
        await store.ReplaceAsync(run, [table], [Issue(table, 1), Issue(table, 2)], CancellationToken.None);
        await db.SaveChangesAsync();

        await using var reader = f.Builder.CreateContext();
        var readStore = new CalculationIssueStore(reader, new TestClock(T0));
        using var counter = new SqlClientCommandCounter(new CommandTally());
        counter.Tally.Reset();

        var rows = await readStore.ListAsync(f.Document.DocumentId, f.Period, null, CancellationToken.None);

        counter.AssertObserved();
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, counter.Tally.Snapshot().Total);
    }

    /// <remarks>
    /// B66: StepError зберігає крок, код і кількість кроків, RowInactive — кількість відсіяних рядків; повторний прохід
    /// замінює їх, як і решту видів (без дублів). Мутація: не передавати <c>issue.StepCode</c>/<c>issue.AffectedCount</c> у
    /// конструктор у <c>ReplaceAsync</c> (або не читати їх у <c>ListAsync</c>) — тест червоний; прибрати
    /// <c>ExecuteDeleteAsync</c> — червоніє перевірка «без дублів».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task StepError_і_RowInactive_зберігають_деталі_і_замінюються_без_дублів()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 209911);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;
        CalculationIssueInput[] pass =
        [
            new(table, 3, "R3", f.MethodologyId, ICalculationIssueStore.StepError, "Total", "#VALUE", 2),
            new(table, 5, "R5", f.MethodologyId, ICalculationIssueStore.RowInactive, AffectedCount: 1500),
        ];

        for (var i = 0; i < 2; i++)
        {
            await store.ReplaceAsync(run, [table], pass, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        var rows = await store.ListAsync(f.Document.DocumentId, f.Period, null, CancellationToken.None);
        Assert.Equal(2, rows.Count);
        var step = rows.Single(r => r.Kind == ICalculationIssueStore.StepError);
        Assert.Equal(
            (3, "R3", (string?)"Total", (string?)"#VALUE", (int?)2),
            (step.RowNumber, step.RowKey, step.StepCode, step.ErrorCode, step.AffectedCount));
        var inactive = rows.Single(r => r.Kind == ICalculationIssueStore.RowInactive);
        Assert.Equal((5, (int?)1500, (string?)null), (inactive.RowNumber, inactive.AffectedCount, inactive.StepCode));
    }

    /// <remarks>
    /// B66 (F13): підсумок RowInactive у стелю MaxPerTable не входить — 1005 рядків без правила з меншими номерами його не
    /// відсікають. Мутація: повернути один <c>OrderBy(RowNumber).Take(MaxPerTable)</c> для всіх видів — тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Підсумок_RowInactive_не_відсікається_стелею_на_таблицю()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 209912);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;

        var dropped = await store.ReplaceAsync(
            run,
            [table],
            [
                .. Enumerable.Range(1, 1005).Select(n => Issue(table, n)),
                new CalculationIssueInput(table, 1006, "R1006", null, ICalculationIssueStore.RowInactive, AffectedCount: 40),
            ],
            CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal(5, dropped);
        var rows = await store.ListAsync(f.Document.DocumentId, f.Period, null, CancellationToken.None);
        Assert.Equal(ICalculationIssueStore.MaxPerTable + 1, rows.Count);
        Assert.Equal(40, Assert.Single(rows, r => r.Kind == ICalculationIssueStore.RowInactive).AffectedCount);
    }

    /// <summary>
    /// F400: notes stored while the switch of hidden owners was on are not shown once it is off, in one month and in all of them; problems stay.
    /// </summary>
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F400-1")]
    public async Task Notes_about_hidden_owners_are_shown_only_while_the_switch_is_on(string? setting, bool shown)
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202708);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;
        await store.ReplaceAsync(
            run,
            [table],
            [Issue(table, 1), new CalculationIssueInput(table, 2, "R2", null, ICalculationIssueStore.RegistryNote, "Ended", AffectedCount: 3)],
            CancellationToken.None);
        await db.SaveChangesAsync();

        // Rolled back: the setting is one for the whole database.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {Ecr.Application.Calculations.HiddenOwnerRules.SettingKey}");
        if (setting is not null)
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO sys_ecr.SystemSetting ([Key], Value, ModifiedAt) VALUES ({Ecr.Application.Calculations.HiddenOwnerRules.SettingKey}, {setting}, SYSUTCDATETIME())");
        }

        var month = await store.ListAsync(f.Document.DocumentId, f.Period, null, CancellationToken.None);
        var months = await store.ListForPeriodsAsync(f.Document.DocumentId, [f.Period], null, CancellationToken.None);

        int[] expected = shown ? [1, 2] : [1];
        Assert.Equal(expected, month.Select(r => r.RowNumber).Order());
        Assert.Equal(expected, months[f.Period].Select(r => r.RowNumber).Order());
        await transaction.RollbackAsync();
    }

    /// <remarks>
    /// ✎ b29 required-inputs-server (P-1202-REQUIRED-SUBMITTED-NO-MARKS, AC-1): «бракує входів» ПОДАНОГО/ЗАТВЕРДЖЕНОГО місяця
    /// читання не віддає (будь-який шаблон — місячний і річна розкладка); чернетка й повернений у чернетку — віддає; інші види
    /// проблем і копія аркуша (власний стан) не зачеплені. Мутація: прибрати умову стану в <c>ListAsync</c> — червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task MissingInputs_поданого_і_затвердженого_місяця_не_читаються_а_у_чернетці_повертаються()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202706);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var store = new CalculationIssueStore(db, new TestClock(T0));
        var table = f.Document.TableInstanceId;
        await store.ReplaceAsync(
            run,
            [table],
            [
                new CalculationIssueInput(table, 1, "R1", f.MethodologyId, ICalculationIssueStore.MissingInputs),
                Issue(table, 2),
            ],
            CancellationToken.None);
        db.CalculationIssues.Add(new CalculationIssue(
            f.Document.DocumentId, f.Period, f.Document.TableDefId, sheetCopyId: 77, "RC", 9, f.MethodologyId, run, T0,
            ICalculationIssueStore.MissingInputs));
        await db.SaveChangesAsync();
        Assert.Equal([1, 2], await RowNumbersAsync(store, f, null));

        var state = new Ecr.Domain.Entities.Workflow.ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Period);
        db.ApprovalStates.Add(state);
        state.Submit(userId: 1, T0);
        await db.SaveChangesAsync();
        Assert.Equal([2], await RowNumbersAsync(store, f, null));
        Assert.Equal([9], await RowNumbersAsync(store, f, 77));

        state.Approve(userId: 1, T0);
        await db.SaveChangesAsync();
        Assert.Equal([2], await RowNumbersAsync(store, f, null));

        state.Reopen(userId: 1, "правка", T0);
        await db.SaveChangesAsync();
        Assert.Equal([1, 2], await RowNumbersAsync(store, f, null));
    }

    private static CalculationIssueInput Issue(long tableInstanceId, int row, int? methodologyId = null)
        => new(tableInstanceId, row, $"R{row}", methodologyId);

    private static async Task<List<int>> RowNumbersAsync(CalculationIssueStore store, PurgeStand f, long? copy)
        => [.. (await store.ListAsync(f.Document.DocumentId, f.Period, copy, CancellationToken.None))
            .Select(r => r.RowNumber)];
}
