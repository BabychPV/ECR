// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.SourceWatermark.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-recalc-source-skew: гілка документів-джерел детектора кнопки року порівнює ДАНІ, а не годинник. Стан джерела,
/// який бачив прогін споживача (<c>CalculationRun.SourceStateJson</c>, відбиток рядків і результатів <c>F_</c>), проти стану
/// зараз: перерахунок джерела з тими самими числами не будить споживача, а вже побачена правка джерела не будить його вдруге
/// в межах 60-хвилинного запасу D-562.
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально): (1) <c>SourceMonthsProbe</c> не рішає за відбитком (усе — в SQL за часом) — червоні «перерахунок без
/// змін», «повторне натискання», «кілька джерел»; (2) порівняння відбитка завжди «однаково» — червоні «справжня зміна»,
/// «зміна F_», «видалення рядка», «кілька джерел», «дані року».
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>Повне натискання споживача після появи джерела: кожен місяць записує стан джерела, який бачив.</summary>
    private static readonly DateTime SeenSource = Baseline.AddHours(1);

    /// <summary>
    /// AC-2: новий актуальний прогін березня джерела замість попереднього (той знято з актуальності), числа ті самі — після
    /// прогону споживача і в межах 60-хвилинного запасу. Доти будив березень (прогін джерела «новіший» за межу − 60 хв).
    /// </summary>
    [Fact]
    public async Task Перерахунок_джерела_без_зміни_чисел_не_будить_споживача()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await SourceRunAsync(sources[0], 1.5m, SeenSource.AddMinutes(1));

        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601], run.Steps);
    }

    /// <summary>Новий актуальний прогін джерела з ІНШИМ значенням <c>F_</c> будить березень (рядки джерела не змінено).</summary>
    [Fact]
    public async Task Перерахунок_джерела_зі_зміною_F_будить_споживача()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await SourceRunAsync(sources[0], 2.5m, SeenSource.AddMinutes(1));

        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// AC-R + AC-1: справжня правка березня джерела (запис рядка і журнал) будить березень один раз; наступне натискання (той
    /// самий стан джерела вже побачено) — лише екран, хоч правка й молодша за межу − 60 хв.
    /// </summary>
    [Fact]
    public async Task Побачена_зміна_джерела_не_будить_споживача_вдруге()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await TouchRowAsync(sources[0]);
        await CellChangeAsync(
            sources[0], 202603, sources[0].MonthColumnDefIds[2], Application.Documents.CellChangeOrigins.UserEdit, SeenSource.AddMinutes(1));

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601, 202603], first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>
    /// Видалення рядка джерела без журналу комірок (подія): відбиток рядків інший — рішення за журналами, березень будиться;
    /// повторне натискання — лише екран.
    /// </summary>
    [Fact]
    public async Task Видалення_рядка_джерела_будить_споживача_один_раз()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await using (var db = Sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE Id = {sources[0].RowIds[0]}");
        }

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Contains(202603, first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>
    /// Два джерела: перерахунок одного без змін — лише екран; справжня зміна другого — березень. Відбиток кожного джерела —
    /// свій ключ (<c>t{шаблон}:{документ}:{період}</c>), зміна одного не маскується іншим.
    /// </summary>
    [Fact]
    public async Task Кілька_джерел_будить_лише_зміна_даних()
    {
        var (builder, document, sources) = await SeenSourceAsync(count: 2);
        await SourceRunAsync(sources[0], 1.5m, SeenSource.AddMinutes(1));

        var unchanged = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        await SourceRunAsync(sources[1], 9.5m, SeenSource.AddMinutes(6));
        var changed = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601], unchanged.Steps);
        Assert.Equal([202601, 202603], changed.Steps);
    }

    /// <summary>
    /// Дані року (не-місячна колонка якоря джерела, таблиця з місячними колонками) — для кожного місяця: змінений відбиток
    /// передає рішення журналам, і будяться всі місяці; повторне натискання — лише екран.
    /// </summary>
    [Fact]
    public async Task Зміна_даних_року_джерела_будить_усі_місяці_один_раз()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await TouchRowAsync(sources[0]);
        await CellChangeAsync(
            sources[0], 202603, sources[0].ColumnDefIds[1], Application.Documents.CellChangeOrigins.UserEdit, SeenSource.AddMinutes(1));

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal(Months, first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>
    /// Прогони споживача без записаного стану (до міграції: <c>SourceStateJson = NULL</c>) — рішення за журналами, як доти:
    /// новий прогін джерела в межах запасу будить березень (безпечно), а не пропускається.
    /// </summary>
    [Fact]
    public async Task Без_записаного_стану_рішення_за_журналами()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await using (var db = Sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET SourceStateJson = NULL WHERE DocumentId = {document.DocumentId}");
        }

        await SourceRunAsync(sources[0], 1.5m, SeenSource.AddMinutes(1));
        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// Джерело додано до залежностей ПІСЛЯ прогону споживача (у записаному стані його немає) — рішення за журналами: новий
    /// прогін джерела будить березень, а не пропускається як «однаково».
    /// </summary>
    [Fact]
    public async Task Нове_джерело_в_залежностях_рішення_за_журналами()
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        var seen = await PressAsync(builder, document, screen: 202601, SeenSource, full: true);
        Assert.Equal(Months, seen.Steps);

        var (source, _) = await ConsumerReadsSourceAsync(builder, document, "month");
        await SourceRunAsync(source, 1.5m, SeenSource.AddMinutes(1));
        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// Записи v1 (до SQL-відбитка; неповний прогін, як натискання аркуша, переносить записаний стан) порівнюються з «зараз»
    /// у v1: перерахунок джерела без змін — лише екран (не журнали з 60-хвилинним запасом), справжня зміна — березень.
    /// </summary>
    [Fact]
    public async Task Записаний_стан_v1_порівнюється_у_форматі_v1()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await using (var db = Sql.CreateContext())
        {
            var legacy = await new Ecr.Infrastructure.Persistence.DocumentSourceIssues(db, SourceDependencyWorld.Graph(db))
                .SourceStatesJsonAsync(document.DocumentId, [Year], CancellationToken.None, legacy: true);
            Assert.Contains($":{sources[0].DocumentId}:202603\"", legacy, StringComparison.Ordinal);
            Assert.DoesNotContain(Ecr.Infrastructure.Persistence.DocumentSourceIssues.ResultsMarkerV2, legacy, StringComparison.Ordinal);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET SourceStateJson = {legacy} WHERE DocumentId = {document.DocumentId} AND Status = N'Current'");
        }

        await SourceRunAsync(sources[0], 1.5m, SeenSource.AddMinutes(1));
        var unchanged = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        await SourceRunAsync(sources[0], 2.5m, SeenSource.AddMinutes(6));
        var changed = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601], unchanged.Steps);
        Assert.Equal([202601, 202603], changed.Steps);
    }

    /// <summary>
    /// Споживач читає березень <paramref name="count"/> джерел (ребро «місяць»), у кожного — актуальний прогін березня з
    /// <c>F_1 = 1,5</c>, і вже побачив їх повним натисканням.
    /// </summary>
    private async Task<(TestDocumentBuilder Builder, TestDocument Document, IReadOnlyList<TestDocument> Sources)> SeenSourceAsync(
        int count = 1)
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        IReadOnlyList<TestDocument> sources = count == 1
            ? [(await ConsumerReadsSourceAsync(builder, document, "month")).Source]
            : await ConsumerReadsSourcesAsync(builder, document, count);
        foreach (var source in sources)
        {
            await SourceRunAsync(source, 1.5m, Baseline.AddMinutes(30));
        }

        var seen = await PressAsync(builder, document, screen: 202601, SeenSource, full: true);
        Assert.Equal(Months, seen.Steps);

        await using var db = Sql.CreateContext();
        var states = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == document.DocumentId && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.SourceStateJson)
            .ToListAsync();
        Assert.All(sources, source => Assert.All(
            states, s => Assert.Contains($":{source.DocumentId}:202603\"", s, StringComparison.Ordinal)));
        return (builder, document, sources);
    }

    /// <summary>Кілька джерел, одна формула споживача читає всі (<c>DOCVALUE(A) + DOCVALUE(B) …</c>).</summary>
    private async Task<IReadOnlyList<TestDocument>> ConsumerReadsSourcesAsync(
        TestDocumentBuilder builder, TestDocument document, int count)
    {
        var sources = new List<TestDocument>();
        var codes = new List<string>();
        await using var db = builder.CreateContext();
        for (var k = 0; k < count; k++)
        {
            var source = await builder.BuildAsync(periodKey: 202603, monthColumns: 12);
            await SourceDependencyWorld.MakeSourceAsync(Sql, source.TemplateId);
            codes.Add(await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync());
            await SourceDependencyWorld.MoveAsync(Sql, source.DocumentId, document.ProjectId);
            sources.Add(source with { ProjectId = document.ProjectId });
        }

        var formula = new FormulaDef(
            document.TableDefId, FormulaScope.Column,
            string.Join(" + ", codes.Select(c => $"DOCVALUE('{c}', 'FG_Internal', 'Density20')")), ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[2]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        return sources;
    }

    /// <summary>
    /// Новий актуальний прогін березня джерела з результатом <c>F_1 = <paramref name="value"/></c>; попередній актуальний
    /// прогін знято з актуальності (заміна результатів, як у справжньому перерахунку).
    /// </summary>
    private async Task SourceRunAsync(TestDocument source, decimal value, DateTime at)
    {
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE calc.CalculationRun SET Status = N'Superseded'
             WHERE DocumentId = {source.DocumentId} AND PeriodKey = 202603 AND Status = N'Current';
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES ({source.ProjectId}, 202603, {source.DocumentId}, N'Current', {at}, {at.AddSeconds(30)});
            DECLARE @run bigint = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, @run, {_methodologyVersionId}, 202603, {source.DocumentId},
                    N'F_1', N'CO2', {value}, {_unitId}, {source.TableInstanceId});
            """);
    }

    /// <summary>Запис рядка джерела (новий <c>RowVersion</c>), як збереження комірки.</summary>
    private async Task TouchRowAsync(TestDocument source)
    {
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE doc.TableRow SET IsDeleted = IsDeleted WHERE Id = {source.RowIds[0]}");
    }
}
