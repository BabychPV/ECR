namespace Ecr.Domain.Enums;

/// <summary>
/// ✎ project-window (план 12.12, етап 5, M3): стан переходу проєкту на наступний рік (<c>doc.ProjectRollover.Status</c>).
/// </summary>
public enum ProjectRolloverStatus : byte
{
    /// <summary>Чернетку наступного року створено (завданням або дією людини).</summary>
    Created = 1,

    /// <summary>Чернетку видалив користувач: завдання її не відновлює (рішення 20-A), лише дія «створити».</summary>
    DeletedByUser = 2,

    /// <summary>Проєкт на той рік уже є вручну (той самий попередник або зайнятий код): завдання не створює.</summary>
    ManualExists = 3,

    /// <summary>Пропущено (проєкт не на один календарний рік тощо).</summary>
    Skipped = 4,

    /// <summary>Спроба створення завершилась помилкою; текст — у <c>Message</c>.</summary>
    Failed = 5,
}
