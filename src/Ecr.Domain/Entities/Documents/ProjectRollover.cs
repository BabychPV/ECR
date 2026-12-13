using Ecr.Domain.Enums;

namespace Ecr.Domain.Entities.Documents;

/// <summary>
/// ✎ project-window (план 12.12, етап 5, M3; §8.1): перехід проєкту на наступний рік — один рядок на попередника
/// (<c>doc.ProjectRollover</c>). Каже завданню «для цього проєкту вже вирішено» й тримає слід: що створено, коли
/// активовано, чи нагадано.
/// </summary>
/// <remarks>
/// ⚠ Ключ — попередник (не сурогат): друга спроба для того самого проєкту впирається в первинний ключ, тож два
/// екземпляри завдання не створять двох чернеток.
/// </remarks>
public sealed class ProjectRollover
{
    /// <summary>Найбільша довжина пояснення.</summary>
    public const int MaxMessageLength = 1000;

    private ProjectRollover() { }

    /// <param name="predecessorProjectId">Проєкт, рік якого закінчується.</param>
    /// <param name="targetYear">Рік наступника.</param>
    /// <param name="createdAt">Момент запису (UTC).</param>
    public ProjectRollover(int predecessorProjectId, short targetYear, DateTime createdAt)
    {
        if (predecessorProjectId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(predecessorProjectId), predecessorProjectId, "Id попередника має бути додатним.");
        }

        if (targetYear is < 1900 or > 9999)
        {
            throw new ArgumentOutOfRangeException(nameof(targetYear), targetYear, "Рік наступника — від 1900 до 9999.");
        }

        PredecessorProjectId = predecessorProjectId;
        TargetYear = targetYear;
        CreatedAt = createdAt;
        Status = ProjectRolloverStatus.Skipped;
    }

    /// <summary>Попередник — первинний ключ.</summary>
    public int PredecessorProjectId { get; private set; }

    /// <summary>Рік наступника.</summary>
    public short TargetYear { get; private set; }

    /// <summary>Створений наступник; <c>null</c> — не створено або видалено.</summary>
    public int? SuccessorProjectId { get; private set; }

    /// <summary>Стан.</summary>
    public ProjectRolloverStatus Status { get; private set; }

    /// <summary>Момент останнього рішення про створення (UTC).</summary>
    public DateTime CreatedAt { get; private set; }

    /// <summary>Хто створив чернетку; <c>null</c> — система (завдання).</summary>
    public int? CreatedByUserId { get; private set; }

    /// <summary>Момент активації наступника (UTC).</summary>
    public DateTime? ActivatedAt { get; private set; }

    /// <summary>Момент нагадування про неактивовану чернетку (UTC).</summary>
    public DateTime? RemindedAt { get; private set; }

    /// <summary>Пояснення стану (що пропущено, чому не створено).</summary>
    public string? Message { get; private set; }

    /// <summary>Чернетку створено.</summary>
    /// <param name="successorProjectId">Наступник.</param>
    /// <param name="byUserId">Хто; <c>null</c> — система.</param>
    /// <param name="at">Момент (UTC).</param>
    /// <param name="message">Пояснення (що не перенесено).</param>
    public void MarkCreated(int successorProjectId, int? byUserId, DateTime at, string? message)
    {
        if (successorProjectId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(successorProjectId), successorProjectId, "Id наступника має бути додатним.");
        }

        SuccessorProjectId = successorProjectId;
        Status = ProjectRolloverStatus.Created;
        CreatedAt = at;
        CreatedByUserId = byUserId;
        ActivatedAt = null;
        RemindedAt = null;
        Message = Trim(message);
    }

    /// <summary>Стан без наступника: видалено користувачем, уже є вручну, пропущено, помилка.</summary>
    /// <param name="status">Стан (не <see cref="ProjectRolloverStatus.Created"/>).</param>
    /// <param name="at">Момент (UTC).</param>
    /// <param name="message">Пояснення.</param>
    public void MarkWithoutSuccessor(ProjectRolloverStatus status, DateTime at, string? message)
    {
        if (status == ProjectRolloverStatus.Created || !Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Стан без наступника — не Created.");
        }

        SuccessorProjectId = null;
        Status = status;
        CreatedAt = at;
        Message = Trim(message);
    }

    /// <summary>Наступника активовано (§8.4). Повторний виклик моменту не переписує.</summary>
    /// <param name="at">Момент (UTC).</param>
    public void MarkActivated(DateTime at)
    {
        if (Status == ProjectRolloverStatus.Created && ActivatedAt is null)
        {
            ActivatedAt = at;
        }
    }

    /// <summary>Нагадування про неактивовану чернетку надіслано (§8.3). Повторний виклик моменту не переписує.</summary>
    /// <param name="at">Момент (UTC).</param>
    /// <returns><c>true</c> — позначено цим викликом.</returns>
    public bool MarkReminded(DateTime at)
    {
        if (Status != ProjectRolloverStatus.Created || ActivatedAt is not null || RemindedAt is not null)
        {
            return false;
        }

        RemindedAt = at;
        return true;
    }

    private static string? Trim(string? message)
        => string.IsNullOrWhiteSpace(message)
            ? null
            : message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
}
