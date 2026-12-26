// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.OtherVersion.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F175: the months of a document stand on another version of the template than the entries of the journal.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// F-c. February was edited and its job is lost. March stands on the next version, and there a formula takes the value of February over: the number
    /// of March is the old one, so March is out of date.
    /// </summary>
    [Fact]
    [Trait("Finding", "F175")]
    public async Task A_lost_job_marks_a_month_whose_formula_is_in_another_version()
    {
        var s = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies, calculated: []);
        await BindAsync(s, 0);
        var (table, columns) = await MoveAsync(s, Mar);
        await using (var db = s.Builder.CreateContext())
        {
            var formula = new FormulaDef(table, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(columns[s.Doc.ColumnDefIds[2]]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, 3, table, rowKey: null, columns[s.Common], filterJson: null, -1, sortOrder: 0));
            await db.SaveChangesAsync();
        }

        Assert.Equal(None, await OutOfDateAsync(s));
        await using (var db = s.Builder.CreateContext())
        {
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var edit = new FormulaRecalculationRequest(0, Feb, [new DirtyCell(1, s.Common, PeriodKey: Feb)], s.Doc.DocumentId);
            await new FailedFormulaJobMarks(db, Marks(db, s, DateTime.UtcNow, metadata: new MetadataCache(memory, db)))
                .OnNotDoneAsync("lost", JsonSerializer.Serialize(edit), CancellationToken.None);
        }

        Assert.Equal([Mar], await OutOfDateAsync(s));
    }

    /// <summary>
    /// A month was calculated, then an input was edited, then the document moved to the next version, where no formula and no row is different, so the
    /// move asks for no recalculation. The submission of the sheet still has to say that its numbers are old.
    /// </summary>
    [Fact]
    [Trait("Finding", "F175")]
    public async Task An_edit_before_the_move_still_makes_the_sheet_out_of_date()
    {
        var s = await ArrangeAsync();
        Assert.False(await StaleAsync(s, Jan));
        await EditAsync(s, s.Common);
        Assert.True(await StaleAsync(s, Jan));

        var (table, _) = await MoveAsync(s, Jan, Feb, Mar);

        Assert.True(await StaleAsync(s with { Doc = s.Doc with { TableDefId = table } }, Jan));
    }

    /// <summary>The months stand on a copy of their version, as after a move: the same codes, other ids.</summary>
    /// <returns>The table there, and its columns by the ids they had.</returns>
    private static async Task<(int Table, Dictionary<int, int> Columns)> MoveAsync(Scenario s, params int[] months)
    {
        await using var db = s.Builder.CreateContext();
        var version = await new TemplateVersionStore(db).CloneAsync(
            s.Doc.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, RunAt, CancellationToken.None);
        var code = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        var table = await db.TableDefs
            .Where(t => t.Code == code && db.SheetDefs.Any(x => x.Id == t.SheetDefId && x.TemplateVersionId == version))
            .Select(t => t.Id)
            .SingleAsync();
        var there = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == table).ToDictionaryAsync(c => c.Code, c => c.Id);
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == s.Doc.TableDefId).ToDictionaryAsync(c => c.Id, c => there[c.Code]);
        foreach (var month in months)
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.TableInstance SET TableDefId = {table} WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {month} AND TableDefId = {s.Doc.TableDefId}"));
        }

        return (table, columns);
    }
}
