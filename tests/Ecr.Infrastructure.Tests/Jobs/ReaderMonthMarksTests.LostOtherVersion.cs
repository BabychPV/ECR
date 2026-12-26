// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.LostOtherVersion.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F-c, F184: the job of an edit of February is lost, and March, which reads February by a formula, stands on the next version of the template (a move "from
/// month", a table per month).
/// </summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>Only the version of March has the formula: its number is old all the same.</summary>
    [Fact]
    [Trait("Finding", "F-c")]
    public async Task A_lost_job_marks_a_month_whose_formula_is_in_another_version()
    {
        var s = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies, calculated: []);
        await BindAsync(s, 0);
        var (table, columns) = await MoveAsync(s, Mar);
        await AddMonthBeforeAsync(s, table, columns[s.Common], columns[s.Doc.ColumnDefIds[2]]);
        Assert.Equal(None, await OutOfDateAsync(s));

        await LoseOverVersionsAsync(s);

        Assert.Equal([Mar], await OutOfDateAsync(s));
    }

    /// <summary>Both versions have the formula. The submission of March looks for the marked tables on the sheet that March has: the mark has to name one of them.</summary>
    /// <param name="moved">March stands on the next version.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Finding", "F184")]
    public async Task The_mark_of_a_lost_job_names_the_sheet_the_month_has(bool moved)
    {
        var s = await FormulasOnlyAsync(kind: 3, offset: -1);
        var table = s.Doc.TableDefId;
        if (moved)
        {
            (table, var columns) = await MoveAsync(s, Mar);
            await AddMonthBeforeAsync(s, table, columns[s.Common], columns[s.Doc.ColumnDefIds[2]]);
        }

        await LoseOverVersionsAsync(s);

        Assert.Equal([Mar], await OutOfDateAsync(s));
        await using var db = s.Builder.CreateContext();
        var march = await new MethodologyStore(db).GetCalculationFreshnessAsync(s.Doc.DocumentId, Mar, tableDefIds: null, CancellationToken.None);
        Assert.Equal([table], march.LostFormulaTables.Keys);
    }

    /// <summary>The column <paramref name="to"/> takes <paramref name="from"/> of the month before; the edge is in the graph of the version.</summary>
    private static async Task AddMonthBeforeAsync(Scenario s, int table, int from, int to)
    {
        await using var db = s.Builder.CreateContext();
        var formula = await db.FormulaDefs.SingleOrDefaultAsync(f => f.TableDefId == table && f.ColumnDefId == to);
        if (formula is null)
        {
            formula = new FormulaDef(table, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(to);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
        }

        db.FormulaDependencies.Add(FormulaDependency.ForFormula(formula.Id, 3, table, rowKey: null, from, filterJson: null, -1, sortOrder: 0));
        await db.SaveChangesAsync();
    }

    /// <summary>The job of an edit of February ended without its result; the versions are read from the database.</summary>
    private static async Task LoseOverVersionsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var edit = new FormulaRecalculationRequest(0, Feb, [new DirtyCell(1, s.Common, PeriodKey: Feb)], s.Doc.DocumentId);
        await new FailedFormulaJobMarks(db, Marks(db, s, DateTime.UtcNow, metadata: new MetadataCache(memory, db)))
            .OnNotDoneAsync("lost", JsonSerializer.Serialize(edit), CancellationToken.None);
    }
}
