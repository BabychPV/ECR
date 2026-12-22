namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// ✎ sync-months-outside-project (AC-D): why the calculated numbers of a subject month are out of date. Derived on every read by
/// <c>rpt.fn_CalcSubjectMonthState</c> from facts already stored (runs, dirty months of the stream, project links), so there is no
/// second flag to keep in step; the composition stamp stays what it is — the mark of a changed composition. The report views
/// and the export show the same text values.
/// </summary>
public static class CalcSubjectOutdated
{
    /// <summary>
    /// The month belongs to none of the projects linked to the stream and its source rows changed or disappeared (or its last run failed): it
    /// is not recalculated, the owner decides.
    /// </summary>
    public const string OutsideProjects = "OutsideProjects";

    /// <summary>The last run failed: the numbers come from an earlier run.</summary>
    public const string LastRunFailed = "LastRunFailed";
}
