// src/Ecr.Application/Ports/ICalcSubjectRowSource.cs
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-5): stored input rows of a stream (<c>calc.CalcSubjectSourceRow</c>) and methodology rules — for
/// a run without calling the source.
/// </summary>
public interface ICalcSubjectRowSource
{
    /// <summary>Rows of a stream for a period, ordered by key.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="periodKey">Period YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<StoredCalcSubjectRow>> ReadRowsAsync(int subjectId, int periodKey, CancellationToken ct);

    /// <summary>Rules of the row methodology in order.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectRuleInfo>> ReadMethodologyRulesAsync(int subjectId, CancellationToken ct);
}

/// <summary>Stored row of a stream.</summary>
/// <param name="RowKey">Key.</param>
/// <param name="SourceTime">Event time (UTC).</param>
/// <param name="RowDate">Row date.</param>
/// <param name="ValuesJson">Values (<c>CalcSubjectValues</c>).</param>
public sealed record StoredCalcSubjectRow(string RowKey, DateTime SourceTime, DateTime? RowDate, string ValuesJson);

/// <summary>Stream rule (methodology, permit or project filter).</summary>
/// <param name="Ordinal">Order.</param>
/// <param name="Column">Column; for a permit rule — <c>null</c> (the stream form column).</param>
/// <param name="Op">Operation.</param>
/// <param name="Value">Value.</param>
/// <param name="MethodologyId">Methodology (methodology rule).</param>
/// <param name="PermitFlagField">Flag field (permit rule).</param>
public sealed record CalcSubjectRuleInfo(
    short Ordinal, string? Column, CalcSubjectRuleOp Op, string? Value, int? MethodologyId = null, string? PermitFlagField = null);
