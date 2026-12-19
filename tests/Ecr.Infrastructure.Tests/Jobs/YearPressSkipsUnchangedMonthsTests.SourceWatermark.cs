// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.SourceWatermark.cs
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
/// змін» і «повторне натискання»; (2) порівняння відбитка завжди «однаково» — червоний «справжня зміна».
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>Повне натискання споживача після появи джерела: кожен місяць записує стан джерела, який бачив.</summary>
    private static readonly DateTime SeenSource = Baseline.AddHours(1);

    /// <summary>
    /// AC-2: новий актуальний прогін березня джерела без зміни чисел (рядки й результати ті самі) — після прогону споживача і
    /// в межах 60-хвилинного запасу. Доти будив березень (прогін джерела «новіший» за межу − 60 хв).
    /// </summary>
    [Fact]
    public async Task Перерахунок_джерела_без_зміни_чисел_не_будить_споживача()
    {
        var (builder, document, source) = await SeenSourceAsync();
        await using (var db = Sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                VALUES ({source.ProjectId}, 202603, {source.DocumentId}, N'Current', {SeenSource.AddMinutes(1)}, {SeenSource.AddMinutes(2)});
                """);
        }

        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601], run.Steps);
    }

    /// <summary>
    /// AC-R + AC-1: справжня правка березня джерела (запис рядка і журнал) будить березень один раз; наступне натискання (той
    /// самий стан джерела вже побачено) — лише екран, хоч правка й молодша за межу − 60 хв.
    /// </summary>
    [Fact]
    public async Task Побачена_зміна_джерела_не_будить_споживача_вдруге()
    {
        var (builder, document, source) = await SeenSourceAsync();
        await using (var db = Sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE doc.TableRow SET IsDeleted = IsDeleted WHERE Id = {source.RowIds[0]}");
        }

        await CellChangeAsync(
            source, 202603, source.MonthColumnDefIds[2], Application.Documents.CellChangeOrigins.UserEdit, SeenSource.AddMinutes(1));

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601, 202603], first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>Споживач читає березень джерела (ребро «місяць») і вже побачив джерело повним натисканням.</summary>
    private async Task<(TestDocumentBuilder Builder, TestDocument Document, TestDocument Source)> SeenSourceAsync()
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        var (source, _) = await ConsumerReadsSourceAsync(builder, document, "month");
        var seen = await PressAsync(builder, document, screen: 202601, SeenSource, full: true);
        Assert.Equal(Months, seen.Steps);

        await using var db = Sql.CreateContext();
        var states = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == document.DocumentId && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus)
            .Select(r => r.SourceStateJson)
            .ToListAsync();
        Assert.All(states, s => Assert.Contains($":{source.DocumentId}:202603\"", s, StringComparison.Ordinal));
        return (builder, document, source);
    }
}
