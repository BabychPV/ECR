namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// Стан суб'єкта розрахунку за період (DESIGN-pi-composition-methodology §4.3): відкритий чи погоджений, останній прогін.
/// </summary>
/// <remarks>
/// ⛔ Погоджений період незмінний (B69): прогін і перерахунок за зміною складу його не чіпають (AC-3). Повернення в
/// <see cref="CalcSubjectPeriodStatus.Open"/> — лише окремим словом людини, у цій гілці такої дії немає.
/// </remarks>
public sealed class CalcSubjectPeriod
{
    /// <summary>Найдовший штамп складу.</summary>
    public const int MaxStampLength = 64;

    /// <summary>Найдовша причина повернення в роботу.</summary>
    public const int MaxReopenReasonLength = 400;

    private CalcSubjectPeriod() { }

    /// <summary>Новий відкритий період.</summary>
    /// <param name="calcSubjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період (YYYYMM).</param>
    public CalcSubjectPeriod(int calcSubjectId, int periodKey)
    {
        CalcSubjectId = calcSubjectId;
        PeriodKey = periodKey;
        Status = CalcSubjectPeriodStatus.Open;
    }

    /// <summary>Суб'єкт.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Період (YYYYMM).</summary>
    public int PeriodKey { get; private set; }

    /// <summary>Стан.</summary>
    public CalcSubjectPeriodStatus Status { get; private set; }

    /// <summary>Останній успішний прогін; <c>null</c> — ще не рахувався.</summary>
    public long? LastRunId { get; private set; }

    /// <summary>Скільки рядків джерела порахував останній прогін.</summary>
    public int SourceRows { get; private set; }

    /// <summary>Скільки результатів записав останній прогін.</summary>
    public int ResultRows { get; private set; }

    /// <summary>Штамп складу, на якому пораховано (перерахунок за зміною складу — L3); <c>null</c> — немає.</summary>
    public string? CompositionStamp { get; private set; }

    /// <summary>Коли останній раз пораховано (UTC).</summary>
    public DateTime? CalculatedAt { get; private set; }

    /// <summary>Коли погоджено (UTC).</summary>
    public DateTime? ApprovedAt { get; private set; }

    /// <summary>Хто погодив.</summary>
    public int? ApprovedByUserId { get; private set; }

    /// <summary>
    /// ✎ project-window (етап 4, M2; рішення 10-A): хто останнім повернув погоджений місяць у роботу; <c>null</c> — не
    /// повертали. Етап 4a — лише колонки журналу; сама дія (право, причина, перехід Approved → Open) — порція §7.6.
    /// </summary>
    public int? ReopenedByUserId { get; private set; }

    /// <summary>Коли місяць останній раз повернуто в роботу (UTC).</summary>
    public DateTime? ReopenedAt { get; private set; }

    /// <summary>Причина останнього повернення в роботу.</summary>
    public string? ReopenReason { get; private set; }

    /// <summary>Погоджений — незмінний.</summary>
    public bool IsApproved => Status == CalcSubjectPeriodStatus.Approved;

    /// <summary>Фіксує успішний прогін.</summary>
    /// <param name="runId">Прогін.</param>
    /// <param name="sourceRows">Рядків джерела.</param>
    /// <param name="resultRows">Результатів.</param>
    /// <param name="compositionStamp">Штамп складу; <c>null</c> — немає.</param>
    /// <param name="utcNow">Момент.</param>
    /// <exception cref="InvalidOperationException">Період погоджено.</exception>
    public void RecordRun(long runId, int sourceRows, int resultRows, string? compositionStamp, DateTime utcNow)
    {
        if (IsApproved)
        {
            throw new InvalidOperationException($"Період {PeriodKey} суб'єкта {CalcSubjectId} погоджено: результати незмінні.");
        }

        LastRunId = runId;
        SourceRows = sourceRows;
        ResultRows = resultRows;
        CompositionStamp = compositionStamp;
        CalculatedAt = utcNow;
    }

    /// <summary>Погоджує період.</summary>
    /// <param name="userId">Хто.</param>
    /// <param name="utcNow">Коли.</param>
    /// <exception cref="InvalidOperationException">Ще не пораховано або вже погоджено.</exception>
    public void Approve(int userId, DateTime utcNow)
    {
        if (IsApproved)
        {
            throw new InvalidOperationException($"Період {PeriodKey} суб'єкта {CalcSubjectId} уже погоджено.");
        }

        if (LastRunId is null)
        {
            throw new InvalidOperationException($"Період {PeriodKey} суб'єкта {CalcSubjectId} ще не пораховано.");
        }

        Status = CalcSubjectPeriodStatus.Approved;
        ApprovedAt = utcNow;
        ApprovedByUserId = userId;
    }
}

/// <summary>Стан періоду суб'єкта розрахунку.</summary>
public enum CalcSubjectPeriodStatus : byte
{
    /// <summary>Відкритий: прогін замінює результати.</summary>
    Open = 0,

    /// <summary>Погоджений: незмінний.</summary>
    Approved = 1,
}
