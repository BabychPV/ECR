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

    /// <summary>Правила методології рядка за порядком.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectRuleInfo>> ReadMethodologyRulesAsync(int subjectId, CancellationToken ct);
}

/// <summary>Збережений рядок потоку.</summary>
/// <param name="RowKey">Ключ.</param>
/// <param name="SourceTime">Час події (UTC).</param>
/// <param name="RowDate">Дата рядка.</param>
/// <param name="ValuesJson">Значення (<c>CalcSubjectValues</c>).</param>
public sealed record StoredCalcSubjectRow(string RowKey, DateTime SourceTime, DateTime? RowDate, string ValuesJson)
{
    /// <summary>✎ sync-months-outside-project: month of the row; <c>null</c> — the reader did not ask for it.</summary>
    public int? PeriodKey { get; init; }
}

/// <summary>Правило потоку (методології, дозволу чи фільтра проєкту).</summary>
/// <param name="Ordinal">Порядок.</param>
/// <param name="Column">Колонка; для правила дозволу — <c>null</c> (колонка форми потоку).</param>
/// <param name="Op">Операція.</param>
/// <param name="Value">Значення.</param>
/// <param name="MethodologyId">Методологія (правило методології).</param>
/// <param name="PermitFlagField">Поле-прапорець (правило дозволу).</param>
public sealed record CalcSubjectRuleInfo(
    short Ordinal, string? Column, CalcSubjectRuleOp Op, string? Value, int? MethodologyId = null, string? PermitFlagField = null);
