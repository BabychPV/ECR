// src/Ecr.Application/Ports/ICalcSubjectRowSource.cs
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-5): збережені вхідні рядки потоку (<c>calc.CalcSubjectSourceRow</c>) і правила методології — для
/// прогону без звернення до джерела.
/// </summary>
public interface ICalcSubjectRowSource
{
    /// <summary>Рядки потоку за період, упорядковані за ключем.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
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
public sealed record StoredCalcSubjectRow(string RowKey, DateTime SourceTime, DateTime? RowDate, string ValuesJson);

/// <summary>Правило потоку (методології, дозволу чи фільтра проєкту).</summary>
/// <param name="Ordinal">Порядок.</param>
/// <param name="Column">Колонка; для правила дозволу — <c>null</c> (колонка форми потоку).</param>
/// <param name="Op">Операція.</param>
/// <param name="Value">Значення.</param>
/// <param name="MethodologyId">Методологія (правило методології).</param>
/// <param name="PermitFlagField">Поле-прапорець (правило дозволу).</param>
public sealed record CalcSubjectRuleInfo(
    short Ordinal, string? Column, CalcSubjectRuleOp Op, string? Value, int? MethodologyId = null, string? PermitFlagField = null);
