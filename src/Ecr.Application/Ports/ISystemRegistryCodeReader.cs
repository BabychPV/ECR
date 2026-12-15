// src/Ecr.Application/Ports/ISystemRegistryCodeReader.cs
using Ecr.Application.Registries.Dto;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ no-hardcode-templates PR9: коди системних довідників за роллю — для клієнта, щоб він не тримав кодів довідників у коді.
/// </summary>
public interface ISystemRegistryCodeReader
{
    /// <summary>
    /// Роль → код: довідник із цією роллю в базі (<c>cfg.RegistryDef.SystemRole</c>), інакше — код, з яким провізія його створить
    /// (налаштування <c>SystemRegistries</c>). За роллю, без огляду на права читача: код довідника — не дані.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>За роллю (ordinal), одна пара на роль.</returns>
    public Task<IReadOnlyList<SystemRegistryCodeDto>> ListAsync(CancellationToken ct);
}
