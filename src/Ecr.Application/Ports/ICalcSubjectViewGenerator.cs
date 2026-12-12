namespace Ecr.Application.Ports;

/// <summary>
/// ✎ calc-pi-2b (AC-4, DESIGN calc-universal-pi §5): генерує вʼюхи потоків <c>rpt.cs_&lt;Code&gt;</c> процедурою
/// <c>rpt.usp_GenerateCalcSubjectViews</c> (<c>17-rpt-datasets.sql</c>, <c>EXECUTE AS OWNER</c>: застосунок DDL не виконує, D-66).
/// </summary>
public interface ICalcSubjectViewGenerator
{
    /// <summary>Перегенеровує вʼюху потоку (або всіх потоків і прибирає вʼюхи зниклих).</summary>
    /// <param name="calcSubjectId">Потік; <c>null</c> — усі.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Рядок на вʼюху (і попередження про пропущені колонки).</returns>
    public Task<IReadOnlyList<CalcSubjectViewResult>> GenerateAsync(int? calcSubjectId, CancellationToken ct);

    /// <summary>Чи є вʼюха <c>rpt.cs_&lt;Code&gt;</c> потоку в базі.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Ім'я вʼюхи, якщо вона є; <c>null</c> — немає.</returns>
    public Task<string?> ExistingViewAsync(int calcSubjectId, CancellationToken ct);

    /// <summary>Лічильники кроку «Дозвіл» потоку з <c>rpt.v_CalcSubjectRow</c>.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Рядок на поле-прапорець (<c>null</c> — правило не збіглося).</returns>
    public Task<IReadOnlyList<CalcSubjectPermitCount>> PermitCountsAsync(int calcSubjectId, CancellationToken ct);
}

/// <summary>Результат генерації вʼюхи потоку.</summary>
/// <param name="CalcSubjectId">Потік; <c>null</c> — прибрана вʼюха зниклого потоку.</param>
/// <param name="ViewName">Ім'я вʼюхи (без схеми).</param>
/// <param name="Action">Created, Dropped, Warning, Failed.</param>
/// <param name="Message">Причина попередження чи збою.</param>
public sealed record CalcSubjectViewResult(int? CalcSubjectId, string ViewName, string Action, string? Message);

/// <summary>Рядки потоку за полем-прапорцем дозволу.</summary>
/// <param name="PermitFlagField">Поле-прапорець правила, що збіглося; <c>null</c> — жодне правило не збіглося.</param>
/// <param name="Matched">Рядків, зіставлених із дозволом.</param>
/// <param name="Unknown">Рядків «Unknown permit».</param>
public sealed record CalcSubjectPermitCount(string? PermitFlagField, int Matched, int Unknown);
