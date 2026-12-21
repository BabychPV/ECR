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
/// <param name="Message">Reason for the warning or failure.</param>
public sealed record CalcSubjectViewResult(int? CalcSubjectId, string ViewName, string Action, string? Message);

/// <summary>Рядки потоку за полем-прапорцем дозволу.</summary>
/// <param name="PermitFlagField">Поле-прапорець правила, що збіглося; <c>null</c> — жодне правило не збіглося.</param>
/// <param name="Matched">Рядків, зіставлених із дозволом.</param>
/// <param name="Unknown">Рядків «Unknown permit».</param>
public sealed record CalcSubjectPermitCount(string? PermitFlagField, int Matched, int Unknown);
