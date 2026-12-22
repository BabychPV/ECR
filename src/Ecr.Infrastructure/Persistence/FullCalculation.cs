using Ecr.Domain.Entities.Calculations;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Since when a month of a document stands calculated in full. The one place for it: a run of one sheet, or one that left approved sheets
/// out, says nothing about the rest of the month.
/// </summary>
internal static class FullCalculation
{
    /// <summary>The moment as SQL.</summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c> in the statement: the current run of the month.</param>
    public static string Since(string run) => $"{run}.StartedAt";

    /// <summary>The same moment for LINQ readers.</summary>
    /// <param name="runs">Runs of documents or of whole projects.</param>
    public static IQueryable<RunMoment> Moments(IQueryable<CalculationRun> runs)
        => runs.Select(r => new RunMoment
        {
            Id = r.Id,
            ProjectId = r.ProjectId,
            DocumentId = r.DocumentId,
            PeriodKey = r.PeriodKey,
            Since = r.StartedAt,
        });

    /// <summary>A run with the moment of <see cref="FullCalculation"/>.</summary>
    internal sealed class RunMoment
    {
        public long Id { get; init; }

        public int? ProjectId { get; init; }

        public long? DocumentId { get; init; }

        public int? PeriodKey { get; init; }

        public DateTime Since { get; init; }
    }
}
