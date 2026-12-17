// src/Ecr.Application/Ports/IOrphanedEditAssignmentStore.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ access-gaps AC-19 (17.12): передачі, чий видавець вимкнений, — за правилом R7 вони НЕ діють, тож виконавець мовчки
/// втрачає доступ. Порт дає лічильник для екрана «Стан системи» і перелік для масового переприв'язування адміністратором.
/// </summary>
public interface IOrphanedEditAssignmentStore
{
    /// <summary>Скільки нестрокових чи ще чинних за строком передач мають вимкненого видавця.</summary>
    /// <param name="utcNow">Поточний час (UTC) — прострочені не рахуються.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int> CountAsync(DateTime utcNow, CancellationToken ct);

    /// <summary>Перелік таких передач (стеля <paramref name="limit"/>), упорядкований за документом і передачею.</summary>
    /// <param name="utcNow">Поточний час (UTC).</param>
    /// <param name="limit">Стеля рядків.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<OrphanedEditAssignment>> ListAsync(DateTime utcNow, int limit, CancellationToken ct);
}

/// <summary>Передача з вимкненим видавцем.</summary>
/// <param name="AssignmentId">Передача.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт документа.</param>
/// <param name="IssuerUserId">Вимкнений видавець.</param>
/// <param name="OwnerUserId">Власник документа.</param>
/// <param name="OwnerActive">Власник активний (інакше переприв'язати до власника не можна — спершу передача власності).</param>
public sealed record OrphanedEditAssignment(
    long AssignmentId, long DocumentId, int ProjectId, int IssuerUserId, int OwnerUserId, bool OwnerActive);
