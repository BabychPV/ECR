// src/Ecr.Application/Ports/ISourceDryRunStore.cs
namespace Ecr.Application.Ports;

/// <summary>✎ integ-pi-source-wizard lane 4: довідки пробного читання — пояс майданчика і ключі словника. Лише читання.</summary>
public interface ISourceDryRunStore
{
    /// <summary>Пояс (IANA) проєкту; <c>null</c> — проєкту немає.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<string?> ProjectTimeZoneAsync(int projectId, CancellationToken ct);

    /// <summary>Пояс проєкту першого активного мапінгу подій сутності; <c>null</c> — мапінгів немає.</summary>
    /// <param name="sourceEntityId">Сутність збору.</param>
    /// <param name="ct">Скасування.</param>
    public Task<string?> EntityTimeZoneAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>Коди й назви (усі мови) чинних позицій словника — для зіставлення значень Dimension.</summary>
    /// <param name="registryDefId">Словник.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<string>> RegistryKeysAsync(int registryDefId, CancellationToken ct);
}
