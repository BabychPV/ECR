// src/Ecr.Application/Registries/GetSystemRegistryCodesHandler.cs
using Ecr.Application.Ports;
using Ecr.Application.Registries.Dto;

namespace Ecr.Application.Registries;

/// <summary>
/// ✎ no-hardcode-templates PR9: коди системних довідників за роллю для клієнта (склад газу, НАЕ, регіони, райони…). Будь-який
/// автентифікований користувач: код довідника не розкриває його записів, а самі записи й далі за правами.
/// </summary>
public sealed class GetSystemRegistryCodesHandler(ISystemRegistryCodeReader reader)
{
    /// <summary>Роль → код.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<SystemRegistryCodeDto>> HandleAsync(CancellationToken ct) => reader.ListAsync(ct);
}
