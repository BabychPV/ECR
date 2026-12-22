namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// ✎ sync-months-outside-project (AC-D): why the calculated numbers of a subject month are out of date. Derived on every read from
/// facts already stored (runs, dirty months of the stream, project links), so there is no second flag to keep in step;
/// the composition stamp stays what it is — the mark of a changed composition. The same text values are in
/// <c>rpt.v_FlaringResults</c>, <c>rpt.v_CalcSubjectIssue</c> (<c>OutdatedReason</c>) and the export.
/// </summary>
public static class CalcSubjectOutdated
{
    /// <summary>
    /// The month belongs to no linked project of the stream and its source rows changed or disappeared (or its last run failed): it
    /// is not recalculated, the owner decides.
    /// </summary>
    public const string OutsideProjects = "OutsideProjects";

    /// <summary>The last run failed: the numbers come from an earlier run.</summary>
    public const string LastRunFailed = "LastRunFailed";

    /// <summary>The reason; <c>null</c> — the numbers are not out of date (or there are none).</summary>
    /// <param name="hasResult">The month has a current run.</param>
    /// <param name="outsideProjects">The stream month lies in no linked project.</param>
    /// <param name="sourceChanged">The month is dirty: its source rows changed after the run.</param>
    /// <param name="lastRunFailed">A run newer than the current one failed (not refused).</param>
    public static string? Reason(bool hasResult, bool outsideProjects, bool sourceChanged, bool lastRunFailed)
        => !hasResult ? null
            : outsideProjects && (sourceChanged || lastRunFailed) ? OutsideProjects
            : lastRunFailed ? LastRunFailed
            : null;
}
