using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The one place that says since when a run of calculations vouches for the whole month of its document. A partial run never does.
/// </summary>
/// <remarks>
/// <para>
/// There are two readings, because a run may not say whether it was full, and the two users pay differently for a mistake.
/// <see cref="Since"/> is strict: unknown is <c>NULL</c>. It is for the opened months, where the wrong answer it prefers is one more
/// calculation. <see cref="SinceOrAssumed"/> is lenient: it always has a moment and never reads the scope. It is for the staleness marks:
/// the strict one would mark every month whose run recorded no scope.
/// </para>
/// <para>
/// <c>FullAsOfUtc</c> answers for every run from after the column (<see cref="PartialRunInheritance"/> fills it): a full run has its own
/// start, a partial one the moment it took over. The rest is for runs from before the column.
/// </para>
/// <para>
/// Full is a run that recorded the scope <see cref="ModuleProfile.DocumentInputsScope"/>. A run of one sheet is not full: the other
/// sheets keep their old numbers. A run without a recorded scope (before the scope was recorded, a reader pass, a run of a whole
/// project) is unknown.
/// </para>
/// <para>
/// ⚠ A document run skips approved sheets and does not record that, so the scope does not know it. The caller of the strict reading
/// covers it: a sheet returned to work brings the time of its approval (<see cref="Ecr.Application.Ports.ReturnedSheet"/>). The lenient
/// reading needs nothing: such a run carried the approved results over and has <c>InputsAsOfUtc</c>.
/// </para>
/// </remarks>
internal static class FullCalculation
{
    /// <summary>Strict, SQL: since when the month is calculated in full, <c>NULL</c> - not known.</summary>
    /// <param name="run">
    /// Alias of <c>calc.CalculationRun</c> in the statement. It goes into the text of the statement: a constant of the code only,
    /// never a value.
    /// </param>
    public static string Since(string run) => $"""
        COALESCE({run}.FullAsOfUtc, CASE WHEN {Scope(run)} = {WholeDocument} THEN {run}.StartedAt END)
        """;

    /// <summary>
    /// SQL expression: the start of the run if it calculated this sheet - it was full or a run of this very sheet - otherwise <c>NULL</c>.
    /// ⚠ The sheets a document run left out as approved are not recorded in it: the caller looks at the approval.
    /// </summary>
    /// <param name="run">Alias of <c>calc.CalculationRun</c>, as in <see cref="Since"/>.</param>
    /// <param name="sheetDefId">Sheet as it is written in the statement.</param>
    public static string SinceOfSheet(string run, string sheetDefId)
        => $"CASE WHEN {Scope(run)} IN ({WholeDocument}, CONCAT(N'sheet:', {sheetDefId})) THEN {run}.StartedAt END";

    /// <summary>SQL condition: the run is known to have calculated everything. ⚠ Not met by a run from before the column.</summary>
    /// <param name="run">As in <see cref="Since"/>.</param>
    public static string IsKnownFull(string run) => $"{run}.FullAsOfUtc = {run}.StartedAt";

    /// <summary>
    /// The current run a partial one follows. A document run counts as full: the approved sheets it left out hold no change it has not
    /// seen, nobody may edit them.
    /// </summary>
    /// <param name="startedAt">Its start.</param>
    /// <param name="fullAsOf">Its <c>FullAsOfUtc</c>.</param>
    /// <param name="profileJson">Its profile.</param>
    public static SheetMoments.PreviousRun Previous(DateTime startedAt, DateTime? fullAsOf, string? profileJson)
        => new(startedAt, fullAsOf == startedAt || ModuleProfile.ReadInputsScope(profileJson) == ModuleProfile.DocumentInputsScope, profileJson);

    private const string WholeDocument = $"N'{ModuleProfile.DocumentInputsScope}'";

    private static string Scope(string run)
        => $"CASE WHEN ISJSON({run}.ModulesProfileJson) = 1 THEN JSON_VALUE({run}.ModulesProfileJson, '$.inputsScope') END";

    /// <summary>
    /// Lenient, SQL: <c>FullAsOfUtc</c>, then <c>InputsAsOfUtc</c> (the run carried older results over), then the start of the run.
    /// </summary>
    /// <param name="run">As in <see cref="Since"/>.</param>
    public static string SinceOrAssumed(string run) => $"COALESCE({run}.FullAsOfUtc, {run}.InputsAsOfUtc, {run}.StartedAt)";

    /// <summary>
    /// Current runs with the moment of <see cref="SinceOrAssumed"/>, to be joined into a LINQ query. The same SQL text, so the two
    /// cannot differ.
    /// </summary>
    /// <param name="db">Context.</param>
    public static IQueryable<RunMoment> Moments(EcrDbContext db)
        => db.Database.SqlQuery<RunMoment>(FormattableStringFactory.Create(
            $$"""
            SELECT r.Id AS Id, r.ProjectId AS ProjectId, r.DocumentId AS DocumentId, r.PeriodKey AS PeriodKey,
                   {{SinceOrAssumed("r")}} AS Since
              FROM calc.CalculationRun AS r
             WHERE r.Status = {0}
            """,
            CalculationRun.CurrentStatus));

    /// <summary>A current run and since when its month counts as calculated.</summary>
    internal sealed class RunMoment
    {
        public long Id { get; init; }

        public int? ProjectId { get; init; }

        public long? DocumentId { get; init; }

        public int? PeriodKey { get; init; }

        public DateTime Since { get; init; }
    }
}
