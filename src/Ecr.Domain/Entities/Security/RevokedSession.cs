using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Security;

/// <summary>
/// Відкликаний сеанс входу (PT2-1): cookie з цим ідентифікатором сеансу сервер більше не приймає — ані сама, ані її копії.
/// </summary>
/// <remarks>
/// ⚠ Відкликається ОДИН сеанс, а не всі сеанси користувача: вихід через бездіяльність у цьому браузері не виводить
/// людину з іншого пристрою (D-471). Рядок живе до <see cref="ExpiresAt"/> — абсолютної межі сеансу, після якої cookie
/// мертва й без нього.
/// </remarks>
public sealed class RevokedSession : Entity<Guid>
{
    private RevokedSession() { }

    /// <summary>Створює запис відкликання.</summary>
    /// <param name="sessionId">Ідентифікатор сеансу з cookie.</param>
    /// <param name="userId">Власник сеансу.</param>
    /// <param name="revokedAt">Момент відкликання (UTC).</param>
    /// <param name="expiresAt">Абсолютна межа сеансу (UTC): далі рядок не потрібен.</param>
    /// <param name="reason">Причина: <c>idle-client</c> або <c>idle-server</c>.</param>
    public RevokedSession(Guid sessionId, int userId, DateTime revokedAt, DateTime expiresAt, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        Id = sessionId;
        UserId = userId;
        RevokedAt = revokedAt;
        ExpiresAt = expiresAt;
        Reason = reason;
    }

    /// <summary>Власник сеансу.</summary>
    public int UserId { get; private set; }

    /// <summary>Момент відкликання (UTC).</summary>
    public DateTime RevokedAt { get; private set; }

    /// <summary>Абсолютна межа сеансу (UTC).</summary>
    public DateTime ExpiresAt { get; private set; }

    /// <summary>Причина відкликання.</summary>
    public string Reason { get; private set; } = null!;
}
