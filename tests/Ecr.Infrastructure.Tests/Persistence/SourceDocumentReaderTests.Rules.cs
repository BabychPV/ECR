// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentReaderTests.Rules.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// direct-ref-cleanup P4: поведінка складу HSE400, яку доти тримали тести шару підміни довідника
/// (<c>LandHse400CompositionRegistryTests.Document/SourceGate/SourceHealth</c>), — тепер на <c>DOCVALUE</c>.
/// </summary>
public sealed partial class SourceDocumentReaderTests
{
    private const string CalculatedKey = "F_FuelLowerHeating_20";
    private static readonly int[] FirstMonthOnly = [1];
    private static readonly int[] FirstQuarter = [1, 2, 3];
    private static readonly int[] SecondQuarter = [4, 5, 6];
    private static readonly int[] FourthQuarter = [10, 11, 12];
    private static readonly int[] March = [3];

    /// <summary>
    /// Порожній <c>F_&lt;X&gt;</c> місяця, де весь ввід — нулі, — 0 (як стара система), а місяця з ненульовим вводом — немає
    /// даних; введений нуль — число.
    /// </summary>
    /// <remarks>Мутація: у <c>SourceDocumentCompositionReader</c> не додавати 0 (<c>if (!allZero)</c> → <c>if (true)</c>) — червоний.</remarks>
    [Fact]
    public async Task Порожній_F_місяця_з_нульовим_вводом_дає_0_а_з_ненульовим_немає_даних()
    {
        var m = await MonthsAsync(("Density_20", 1, 0m), ("Vddg", 1, 0m), ("Density_20", 2, 0.8m), ("Vddg", 2, 0m));

        var data = await ReadMonthsAsync(m);

        Assert.NotNull(data);
        Assert.Contains(data.Values, v => v.Month == 1 && IsHeating(v) && v.Value == 0m);
        Assert.DoesNotContain(data.Values, v => v.Month == 2 && IsHeating(v));
        Assert.Contains(data.Values, v => v.Month == 1 && v.Row == "Vddg" && v.Value == 0m);
        Assert.Contains(data.Values, v => v.Month == 2 && v.Value == 0.8m);
    }

    /// <summary>
    /// <c>ApprovedOnly</c>: повернутий у роботу місяць і нульовий паритет незатвердженого місяця даних не дають; затверджена
    /// КОПІЯ аркуша місяця не затверджує.
    /// </summary>
    /// <remarks>Мутація: <c>approvedOnly = false</c> у <c>SourceDocumentReader.GetAsync</c> — червоний.</remarks>
    [Fact]
    public async Task ApprovedOnly_копія_повернення_й_нульовий_паритет()
    {
        var m = await MonthsAsync(("Density_20", 1, 0m), ("Vddg", 1, 0m));
        await using (var db = sql.CreateContext())
        {
            await db.Templates.Where(t => t.Id == m.Document.TemplateId)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.SourceState, DocumentSourceState.ApprovedOnly));

            var original = new DocumentSheet(m.Document.DocumentId, m.Document.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            var copyState = new ApprovalState(m.Document.DocumentId, m.Document.SheetDefId, (Year * 100) + 1, copy.Id);
            copyState.Submit(userId: 5, DateTime.UtcNow);
            copyState.Approve(userId: 6, DateTime.UtcNow);
            db.ApprovalStates.Add(copyState);
            await db.SaveChangesAsync();
        }

        Assert.Empty((await ReadMonthsAsync(m))?.Values ?? []);

        long stateId;
        await using (var db = sql.CreateContext())
        {
            var state = new ApprovalState(m.Document.DocumentId, m.Document.SheetDefId, (Year * 100) + 1);
            state.Submit(userId: 5, DateTime.UtcNow);
            state.Approve(userId: 6, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            stateId = state.Id;
        }

        Assert.Contains((await ReadMonthsAsync(m))!.Values, v => v.Month == 1 && IsHeating(v) && v.Value == 0m);

        await SourceIssueWorld.ReopenAsync(sql, stateId, DateTime.UtcNow);
        Assert.Empty((await ReadMonthsAsync(m))?.Values ?? []);
    }

    /// <summary>Факти здоров'я джерела HSE400: стан-ворота, затверджені місяці, незатверджений місяць із даними, рік без документа.</summary>
    /// <remarks>Мутація: <c>UnapprovedMonthWithData</c> завжди <c>false</c> чи затверджені місяці = 12 — червоний.</remarks>
    [Fact]
    public async Task Факти_здоров_я_стан_затверджені_місяці_і_незатверджений_місяць_з_даними()
    {
        var m = await MonthsAsync(("Density_20", 1, 0.81m), ("Density_20", 2, 0.82m));
        var now = new DateTime(Year, 11, 17, 12, 0, 0, DateTimeKind.Utc);

        // Шаблон не «один документ на проєкт» — не джерело: фактів немає.
        Assert.Empty((await HealthAsync(m, now)).SourceDocuments);

        await using (var db = sql.CreateContext())
        {
            await db.Templates.Where(t => t.Id == m.Document.TemplateId)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true));
        }

        // ✎ no-hardcode PR4: шаблон «один документ на проєкт», але його ніхто не читає (немає ребра DOCVALUE) — фактів немає.
        Assert.Empty((await HealthAsync(m, now)).SourceDocuments);
        await ConsumerEdgeAsync(m.Document);

        var any = Assert.Single((await HealthAsync(m, now)).SourceDocuments);
        Assert.False(any.ApprovedOnly);
        Assert.Equal(0, any.ApprovedMonths);
        Assert.True(any.UnapprovedMonthWithData);

        await using (var db = sql.CreateContext())
        {
            await db.Templates.Where(t => t.Id == m.Document.TemplateId)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.SourceState, DocumentSourceState.ApprovedOnly));
        }

        await SourceIssueWorld.AddStateAsync(sql, m.Document.DocumentId, m.Document.SheetDefId, (Year * 100) + 1, DateTime.UtcNow, DateTime.UtcNow);
        var january = Assert.Single((await HealthAsync(m, now)).SourceDocuments);
        Assert.True(january.ApprovedOnly);
        Assert.Equal(1, january.ApprovedMonths);
        Assert.True(january.UnapprovedMonthWithData);

        await SourceIssueWorld.AddStateAsync(sql, m.Document.DocumentId, m.Document.SheetDefId, (Year * 100) + 2, DateTime.UtcNow, DateTime.UtcNow);
        var both = Assert.Single((await HealthAsync(m, now)).SourceDocuments);
        Assert.Equal(2, both.ApprovedMonths);
        Assert.False(both.UnapprovedMonthWithData);

        var otherYear = Assert.Single((await HealthAsync(m, now.AddYears(1))).SourceDocuments);
        Assert.Null(otherYear.ApprovedMonths);
        Assert.False(otherYear.UnapprovedMonthWithData);
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (AC-1): затверджені частини документа-джерела за місяць (для штампа розрахунку-суб'єкта)
    /// — за будь-якого стану-воріт (тут <c>Any</c>): затверджений січень дає частини січня, лютий — ні; затверджена КОПІЯ аркуша
    /// не рахується; затвердження аркуша без таблиць-потоків (DOCVALUE його не читає) не рахується; повернення в роботу прибирає;
    /// чужий проєкт — нічого.
    /// </summary>
    /// <remarks>
    /// Мутації: у <c>ApprovedPartsAsync</c> не фільтрувати проєкт документа — рядок «чужий проєкт» червоний; прибрати фільтр
    /// таблиць-потоків (огляд #1115 LOW) — січень дає 2 частини (і таблиця не-потоку) і березень зі стороннім аркушем, червоний.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "fx-calc-subject-approve-trigger-AC-1")]
    public async Task Затверджені_частини_документа_джерела_за_місяць()
    {
        var m = await MonthsAsync(("Density_20", 1, 0.81m), ("Density_20", 2, 0.82m));
        Assert.Empty(await PartsAsync(m, m.Document.ProjectId));

        var january = await SourceIssueWorld.AddStateAsync(sql, m.Document.DocumentId, m.Document.SheetDefId, (Year * 100) + 1, DateTime.UtcNow, DateTime.UtcNow);
        await SourceIssueWorld.AddCopyStateAsync(sql, m.Document.DocumentId, m.Document.SheetDefId, (Year * 100) + 2, DateTime.UtcNow, DateTime.UtcNow);

        // Сторонній аркуш шаблону лише з таблицею, яку DOCVALUE не читає (статична, ✎ no-hardcode PR4), затверджений за березень.
        var otherSheet = await SourceIssueWorld.AddSheetAsync(sql, m.Document);
        await using (var db = sql.CreateContext())
        {
            db.TableDefs.Add(new TableDef(otherSheet, EcrCode.Create("NOTES"), Name("notes"), 1, TableLayoutKind.Static, TableRowMode.Fixed));
            await db.SaveChangesAsync();
        }

        await SourceIssueWorld.AddStateAsync(sql, m.Document.DocumentId, otherSheet, (Year * 100) + 3, DateTime.UtcNow, DateTime.UtcNow);

        var parts = await PartsAsync(m, m.Document.ProjectId);
        Assert.Equal(1, parts.GetValueOrDefault(1));
        Assert.False(parts.ContainsKey(2), "затверджена лише копія лютого");
        Assert.False(parts.ContainsKey(3), "аркуш без таблиць-потоків");

        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        Assert.Empty(await PartsAsync(m, other.ProjectId));

        await SourceIssueWorld.ReopenAsync(sql, january, DateTime.UtcNow);
        Assert.Empty(await PartsAsync(m, m.Document.ProjectId));
    }

    /// <remarks>Мутація (B80-M5, період-власник): у <c>OwnedMonths</c> річний період = 1 місяць — червоний.</remarks>
    [Fact]
    public void Період_володіє_місяцями_за_періодичністю_проєкту()
    {
        Assert.Equal(FirstMonthOnly, DocumentSourceGate.OwnedMonths(PeriodKind.Monthly, 1));
        Assert.Equal(Enumerable.Range(1, 12), DocumentSourceGate.OwnedMonths(PeriodKind.Yearly, 1));

        // F231: the key of a quarter holds its number, 1-4 (PeriodCalendar.KeyFor), not its first month: no project of quarters has a period
        // with the number 7 or 10. This line used to say that number 4 is April-June, so the wrong months were what the test asked for.
        Assert.Equal(FirstQuarter, DocumentSourceGate.OwnedMonths(PeriodKind.Quarterly, 1));
        Assert.Equal(SecondQuarter, DocumentSourceGate.OwnedMonths(PeriodKind.Quarterly, 2));
        Assert.Equal(FourthQuarter, DocumentSourceGate.OwnedMonths(PeriodKind.Quarterly, 4));
        Assert.Equal(209902, DocumentSourceIssues.OwnerPeriod(PeriodKind.Quarterly, 2099, 5));
        Assert.Equal(209904, DocumentSourceIssues.OwnerPeriod(PeriodKind.Quarterly, 2099, 12));
        Assert.Equal(209901, DocumentSourceIssues.OwnerPeriod(PeriodKind.Yearly, 2099, 12));

        Assert.Equal(March, DocumentSourceGate.OwnedMonths(PeriodKind.Custom, 3));
    }

    private sealed record Months(TestDocument Document, string Code);

    private static bool IsHeating(SourceDocumentValue v) => v.Row.Contains("FuelLowerHeating", StringComparison.OrdinalIgnoreCase);

    /// <summary>Документ року з потоком <c>FG_Internal</c> (колонки M01, M02; рядок F_ без результату) і введеними значеннями.</summary>
    private async Task<Months> MonthsAsync(params (string Key, int Month, decimal Value)[] cells)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var anchor = (Year * 100) + 1;
        var a = await builder.BuildAsync(anchor, columnCount: 1, rowCount: 1);
        await builder.AddPeriodInstanceAsync(a, new PeriodKey(anchor + 1));
        var now = DateTime.UtcNow;
        var ids = new BulkCellLoader(sql.ConnectionString, 1000);
        await using var db = builder.CreateContext();
        var table = new TableDef(a.SheetDefId, EcrCode.Create(Stream), Name(Stream), 50, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        // integ-source-doc-reader-generic: a source table as SD01 leaves it (month columns -> the zero-month rule).
        table.SetZeroInputMonthGivesZeroResults(true);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var columns = new Dictionary<int, ColumnDef>();
        foreach (var month in new[] { 1, 2 })
        {
            var column = new ColumnDef(table.Id, EcrCode.Create($"M0{month}"), Name($"M0{month}"), month, CellDataType.Decimal);
            column.SetMonth(true, (byte)month);
            db.ColumnDefs.Add(column);
            columns[month] = column;
        }

        var keys = cells.Select(c => c.Key).Append(CalculatedKey).Distinct().ToList();
        foreach (var (key, index) in keys.Select((k, i) => (k, i)))
        {
            db.RowDefs.Add(CalculatedRowFixture.Mark(new RowDef(table.Id, RowKey.Create(key), index + 1, Name(key), RowKind.Item)));
        }

        await db.SaveChangesAsync();
        var instance = await ids.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(anchor), instance, a.DocumentId, table.Id, now));
        foreach (var (key, index) in keys.Select((k, i) => (k, i)))
        {
            var row = await ids.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableRows.Add(new TableRow(new PeriodKey(anchor), row, instance, RowKey.Create(key), index + 1, now));
            foreach (var cell in cells.Where(c => c.Key == key))
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(anchor), row, columns[cell.Month].Id), table.Id, new CellValueData { ValueNumeric = cell.Value }));
            }
        }

        await db.SaveChangesAsync();
        return new Months(a, await db.Templates.Where(t => t.Id == a.TemplateId).Select(t => t.Code).SingleAsync());
    }

    private async Task<SourceDocumentData?> ReadMonthsAsync(Months m)
    {
        await using var db = sql.CreateContext();
        return await Reader(db).GetAsync(m.Document.ProjectId, m.Code, Year, CancellationToken.None);
    }

    private async Task<IReadOnlyDictionary<int, int>> PartsAsync(Months m, int projectId)
    {
        await using var db = sql.CreateContext();
        var parts = await Reader(db).ApprovedPartsAsync(projectId, m.Code, Year, CancellationToken.None);
        Assert.All(parts, p => Assert.NotNull(p.ApprovedAt));
        return parts.GroupBy(p => p.Month).ToDictionary(g => g.Key, g => g.Count());
    }

    private async Task<SystemHealthSnapshot> HealthAsync(Months m, DateTime utcNow)
    {
        await using var db = sql.CreateContext();
        // ✎ fx-source-tables-month-rule AC-3: лише своє джерело — чужі ребра спільної EcrTest_* не змінюють «найгірше».
        return await new SystemHealthStore(db, NullLogger<SystemHealthStore>.Instance) { OnlySourceTemplates = [m.Document.TemplateId] }
            .ReadAsync(utcNow, CancellationToken.None);
    }

    /// <summary>Ребро DOCVALUE (вид 6) формули на шаблон документа — тобто в шаблону-джерела є споживач.</summary>
    internal static async Task ConsumerEdgeAsync(SqlServerFixture sql, TestDocument source)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Expression) VALUES ({source.TableDefId}, 0, {source.ColumnDefIds[0]}, N'DOCVALUE(''X'', ''T'', ''V'')');
            INSERT cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, SourceTemplateId, SortOrder) VALUES (0, SCOPE_IDENTITY(), 6, {source.TemplateId}, 0);
            """);
    }

    private Task ConsumerEdgeAsync(TestDocument source) => ConsumerEdgeAsync(sql, source);
}
