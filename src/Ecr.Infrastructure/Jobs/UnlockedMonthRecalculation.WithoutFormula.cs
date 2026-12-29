// src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.WithoutFormula.cs
using Ecr.Application.Documents;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using SheetMonth = Ecr.Infrastructure.Jobs.OutOfDateMarks.SheetMonth;

namespace Ecr.Infrastructure.Jobs;

/// <content>Point 61: a closed month or a submitted sheet keeps a number that nothing gives any more; it goes with the first calculation after the opening.</content>
public sealed partial class UnlockedMonthRecalculation
{
    /// <summary>
    /// The opened months, and the first months of their years, that hold such a number which nothing keeps any longer; their sheets are marked out of date.
    /// </summary>
    /// <remarks>
    /// An ordinary opening ends at the list of columns: the versions of the project are asked for once, and the list is in the cache. The number of commands
    /// does not depend on the documents or the months.
    /// </remarks>
    private async Task<IReadOnlyList<CalculationTarget>> MarkNumbersWithoutFormulaAsync(UnlockedMonths scope, CancellationToken ct)
    {
        if (metadata is null || overrides is null || periods is null || scope.PeriodKeys is not { Count: > 0 } opened)
        {
            return [];
        }

        var years = opened.Select(p => p / 100).Distinct().ToList();
        var months = await db.Periods.AsNoTracking()
            .Where(p => p.ProjectId == scope.ProjectId && years.Contains(p.PeriodKeyValue / 100))
            .Select(p => p.PeriodKeyValue)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var asked = opened.Union(months.GroupBy(p => p / 100).Select(g => g.Min())).ToList();
        var documents = db.Documents.AsNoTracking().Where(d => d.ProjectId == scope.ProjectId && (scope.DocumentId == null || d.Id == scope.DocumentId));
        var versions = await (
                from t in documents.Select(d => new { d.TemplateId }).Distinct()
                from p in db.Periods.AsNoTracking().Where(p => p.ProjectId == scope.ProjectId && asked.Contains(p.PeriodKeyValue))
                select t.TemplateId == null
                    ? (int?)EcrDbContext.VersionOf(p.ProjectId, p.PeriodKeyValue)
                    : (int?)EcrDbContext.TemplateVersionOf(p.ProjectId, t.TemplateId.Value, p.PeriodKeyValue))
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var columns = new List<(bool Approvals, ColumnWithoutFormula Column)>();
        foreach (var version in versions.OfType<int>())
        {
            var snapshot = await metadata.GetAsync(version, ct).ConfigureAwait(false);
            var unfilled = await UnfilledColumns
                .OfAsync(
                    metadata, overrides, snapshot,
                    async () => (await periods.FindProjectAsync(scope.ProjectId, ct).ConfigureAwait(false))?.PeriodKind, ct).ConfigureAwait(false);
            columns.AddRange(unfilled.Select(c => (!snapshot.WorkflowNone, c)));
        }

        if (columns.Count == 0)
        {
            return [];
        }

        var closed = await periods
            .FindClosedMonthsAsync(await documents.Select(d => d.Id).ToListAsync(ct).ConfigureAwait(false), months, ct).ConfigureAwait(false);
        var sheets = new List<SheetMonth>();
        foreach (var part in columns.ToLookup(c => c.Approvals, c => c.Column))
        {
            foreach (var held in await DocumentVersionMigrationStore
                         .SheetsWithoutFormulaAsync(db, scope.ProjectId, scope.DocumentId, opened, asked, part.Key, [.. part], closed, ct).ConfigureAwait(false))
            {
                // A number of the year is shown in the opened months too, and their formulas may read it.
                sheets.AddRange((held.OnceForYear ? opened.Where(p => p / 100 == held.PeriodKey / 100) : [])
                    .Append(held.PeriodKey).Select(p => new SheetMonth(held.DocumentId, p, held.SheetDefId)));
            }
        }

        if (sheets.Count == 0)
        {
            return [];
        }

        var targets = await trigger
            .FilterRecalculableAsync([.. sheets.Select(s => new CalculationTarget(s.DocumentId, new PeriodKey(s.PeriodKey))).Distinct()], ct)
            .ConfigureAwait(false);
        var calculated = targets.Select(t => (t.DocumentId, t.PeriodKey.Value)).ToHashSet();
        await MarkOutOfDateAsync(
                scope.ProjectId, [.. sheets.Where(s => calculated.Contains((s.DocumentId, s.PeriodKey))).Distinct()], CellChangeOrigins.CalculationSettings, ct)
            .ConfigureAwait(false);
        return targets;
    }
}
