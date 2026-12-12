using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Documents;

/// <summary>
/// ✎ project-window (етап 2, M1): журнал зміни зміщення вікна проєкту (<c>doc.ProjectWindowChange</c>) — старе й нове
/// значення, причина, хто й коли. Дію «змінити зміщення» (з попереднім переглядом) додає наступна порція етапу 2.
/// </summary>
/// <remarks>
/// ⚠ <see cref="OldOffsetDays"/> і <see cref="NewOffsetDays"/> — ВЛАСНІ значення проєкту, тобто <c>null</c> означає
/// «як у системі», а не «невідомо».
/// </remarks>
public sealed class ProjectWindowChange : Entity<long>
{
    /// <summary>Найбільша довжина причини.</summary>
    public const int MaxReasonLength = 400;

    private ProjectWindowChange() { }

    /// <summary>Запис журналу.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="oldOffsetDays">Власне зміщення до зміни; <c>null</c> — «як у системі».</param>
    /// <param name="newOffsetDays">Власне зміщення після зміни; <c>null</c> — «як у системі».</param>
    /// <param name="reason">Причина; обов'язкова.</param>
    /// <param name="changedByUserId">Хто змінив.</param>
    /// <param name="changedAtUtc">Коли (UTC).</param>
    /// <exception cref="ArgumentException">Причина порожня або задовга.</exception>
    public ProjectWindowChange(
        int projectId, int? oldOffsetDays, int? newOffsetDays, string reason, int changedByUserId, DateTime changedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > MaxReasonLength)
        {
            throw new ArgumentException($"Причина зміни вікна проєкту обов'язкова, до {MaxReasonLength} символів.", nameof(reason));
        }

        ProjectId = projectId;
        OldOffsetDays = oldOffsetDays;
        NewOffsetDays = newOffsetDays;
        Reason = reason;
        ChangedByUserId = changedByUserId;
        ChangedAtUtc = changedAtUtc;
    }

    /// <summary>Проєкт.</summary>
    public int ProjectId { get; private set; }

    /// <summary>Власне зміщення до зміни; <c>null</c> — «як у системі».</summary>
    public int? OldOffsetDays { get; private set; }

    /// <summary>Власне зміщення після зміни; <c>null</c> — «як у системі».</summary>
    public int? NewOffsetDays { get; private set; }

    /// <summary>Причина.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>Хто змінив.</summary>
    public int ChangedByUserId { get; private set; }

    /// <summary>Коли змінено (UTC).</summary>
    public DateTime ChangedAtUtc { get; private set; }
}
