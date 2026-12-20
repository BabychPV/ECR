namespace Ecr.Application.Ports;

/// <summary>
/// ✎ calc-pi-2b (AC-4, DESIGN calc-universal-pi §5): generates the stream views <c>rpt.cs_&lt;Code&gt;</c> with the procedure
/// <c>rpt.usp_GenerateCalcSubjectViews</c> (<c>17-rpt-datasets.sql</c>, <c>EXECUTE AS OWNER</c>: the application does not run DDL, D-66).
/// </summary>
public interface ICalcSubjectViewGenerator
{
    /// <summary>Regenerates a stream view (or of all streams and removes views of vanished ones).</summary>
    /// <param name="calcSubjectId">Stream; <c>null</c> — all.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A row per view (and a warning about skipped columns).</returns>
    public Task<IReadOnlyList<CalcSubjectViewResult>> GenerateAsync(int? calcSubjectId, CancellationToken ct);

    /// <summary>Whether the stream's view <c>rpt.cs_&lt;Code&gt;</c> exists in the database.</summary>
    /// <param name="calcSubjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>View name if it exists; <c>null</c> — it does not.</returns>
    public Task<string?> ExistingViewAsync(int calcSubjectId, CancellationToken ct);

    /// <summary>Counters of the stream's "Permit" step from <c>rpt.v_CalcSubjectRow</c>.</summary>
    /// <param name="calcSubjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A row per flag field (<c>null</c> — the rule did not match).</returns>
    public Task<IReadOnlyList<CalcSubjectPermitCount>> PermitCountsAsync(int calcSubjectId, CancellationToken ct);
}

/// <summary>Result of generating a stream view.</summary>
/// <param name="CalcSubjectId">Stream; <c>null</c> — the view of a vanished stream was removed.</param>
/// <param name="ViewName">View name (without schema).</param>
/// <param name="Action">Created, Dropped, Warning, Failed.</param>
/// <param name="Message">Reason for the warning or failure.</param>
public sealed record CalcSubjectViewResult(int? CalcSubjectId, string ViewName, string Action, string? Message);

/// <summary>Stream rows by the permit flag field.</summary>
/// <param name="PermitFlagField">Flag field of the matched rule; <c>null</c> — no rule matched.</param>
/// <param name="Matched">Rows matched with the permit.</param>
/// <param name="Unknown">"Unknown permit" rows.</param>
public sealed record CalcSubjectPermitCount(string? PermitFlagField, int Matched, int Unknown);
