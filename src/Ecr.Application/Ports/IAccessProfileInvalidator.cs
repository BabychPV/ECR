namespace Ecr.Application.Ports;

/// <summary>
/// Reset of the access profile cache of the PROCESS without changing the security stamp — for changes of
/// grants that the group fingerprint in the cache key does not see (moving a template version).
/// </summary>
/// <remarks>
/// ⚠ The cache is per process: other application instances are reset only by TTL
/// (<c>Cache:AccessProfileSlidingMinutes</c>, 60 min).
/// </remarks>
public interface IAccessProfileInvalidator
{
    /// <summary>Видаляє ВСІ записи профілю користувача — за будь-якого штампа й відбитку груп.</summary>
    /// <param name="userId">Користувач.</param>
    public void InvalidateUser(int userId);

    /// <summary>Resets the whole profile cache (fail-closed).</summary>
    public void InvalidateAll();

    /// <summary>
    /// Even the full reset failed: the cache goes fail-closed (profiles are neither read nor
    /// cached) until a successful <see cref="InvalidateAll"/>; the failure metric grows.
    /// </summary>
    public void MarkInvalidationFailed();
}
