namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// ✎ project-window (план 12.12, етап 4, M2; рішення 15-A): проєкт-джерело документів суб'єкта розрахунку на рік —
/// таблиця «рік → проєкт» замість одного <see cref="CalcSubject.SourceProjectId"/>.
/// </summary>
/// <remarks>
/// Етап 4a — таблиця й перенесення чинних значень; з етапу 4 (§7.7) прогін і штамп входів беруть проєкт звідси за роком
/// періоду, <see cref="CalcSubject.SourceProjectId"/> для запуску не читається (рік без запису — відмова ECR-CALC-4091).
/// </remarks>
public sealed class CalcSubjectSourceProject
{
    /// <summary>Найменший рік.</summary>
    public const short MinYear = 1900;

    /// <summary>Найбільший рік.</summary>
    public const short MaxYear = 9999;

    private CalcSubjectSourceProject() { }

    /// <summary>Створює запис.</summary>
    /// <param name="calcSubjectId">Суб'єкт.</param>
    /// <param name="year">Рік періоду.</param>
    /// <param name="projectId">Проєкт документів-джерел цього року.</param>
    /// <exception cref="ArgumentOutOfRangeException">Рік поза межами.</exception>
    public CalcSubjectSourceProject(int calcSubjectId, short year, int projectId)
    {
        if (year is < MinYear or > MaxYear)
        {
            throw new ArgumentOutOfRangeException(nameof(year), year, $"Рік — від {MinYear} до {MaxYear}.");
        }

        CalcSubjectId = calcSubjectId;
        Year = year;
        ProjectId = projectId;
    }

    /// <summary>Суб'єкт.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Рік періоду.</summary>
    public short Year { get; private set; }

    /// <summary>Проєкт документів-джерел.</summary>
    public int ProjectId { get; private set; }
}

/// <summary>
/// ✎ project-window (план 12.12, етап 4, M2; §7.4): розбіжність потоку за місяць БЕЗ запуску — джерело змінилось, а місяць
/// заморожений (вікно власника закрите або місяць погоджено). <c>calc.CalculationIssue</c> для цього не годиться:
/// її <c>CalculationRunId</c> обов'язковий.
/// </summary>
/// <remarks>Етап 4a — лише таблиця й сутність; пише її порція «заморожені місяці» (§7.4).</remarks>
public sealed class CalcSubjectIssue
{
    /// <summary>Вид: джерело змінилось після закриття вікна проєкту-власника.</summary>
    public const string SourceChangedAfterWindowKind = "SourceChangedAfterWindow";

    /// <summary>Вид: джерело змінилось після погодження місяця потоку.</summary>
    public const string SourceChangedAfterApprovalKind = "SourceChangedAfterApproval";

    /// <summary>Найдовший вид.</summary>
    public const int MaxKindLength = 32;

    private CalcSubjectIssue() { }

    /// <summary>Фіксує розбіжність.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="periodKey">Місяць (YYYYMM).</param>
    /// <param name="rowKey">Ключ рядка потоку.</param>
    /// <param name="kind">Вид.</param>
    /// <param name="detectedAt">Коли виявлено (UTC).</param>
    /// <param name="details">Подробиці (JSON); <c>null</c> — немає.</param>
    public CalcSubjectIssue(int calcSubjectId, int periodKey, string rowKey, string kind, DateTime detectedAt, string? details)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        if (rowKey.Length > CalcSubjectSourceRow.MaxRowKeyLength)
        {
            throw new ArgumentException($"Ключ рядка довший за {CalcSubjectSourceRow.MaxRowKeyLength} символів.", nameof(rowKey));
        }

        if (kind.Length > MaxKindLength)
        {
            throw new ArgumentException($"Вид довший за {MaxKindLength} символів.", nameof(kind));
        }

        CalcSubjectId = calcSubjectId;
        PeriodKey = periodKey;
        RowKey = rowKey;
        Kind = kind;
        DetectedAt = detectedAt;
        Details = details;
    }

    /// <summary>Сурогатний ключ.</summary>
    public long Id { get; private set; }

    /// <summary>Потік.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Місяць (YYYYMM).</summary>
    public int PeriodKey { get; private set; }

    /// <summary>Ключ рядка потоку.</summary>
    public string RowKey { get; private set; } = null!;

    /// <summary>Вид.</summary>
    public string Kind { get; private set; } = null!;

    /// <summary>Коли виявлено (UTC).</summary>
    public DateTime DetectedAt { get; private set; }

    /// <summary>Коли знято (UTC); <c>null</c> — чинна.</summary>
    public DateTime? ResolvedAt { get; private set; }

    /// <summary>Подробиці (JSON).</summary>
    public string? Details { get; private set; }

    /// <summary>Знімає розбіжність (місяць розморожено й зміну застосовано).</summary>
    /// <param name="utcNow">Коли.</param>
    public void Resolve(DateTime utcNow) => ResolvedAt ??= utcNow;
}
