// src/Ecr.Application/Registries/Dto/SystemRegistryCodeDto.cs
namespace Ecr.Application.Registries.Dto;

/// <summary>✎ no-hardcode-templates PR9: код системного довідника за роллю (<c>GET /registries/system-codes</c>).</summary>
/// <param name="Role">Системна роль (<c>gas.stream</c>, <c>nae.tree</c>, <c>air.region</c>…).</param>
/// <param name="Code">Код довідника з цією роллю; якщо його ще немає — код, з яким провізія його створить.</param>
public sealed record SystemRegistryCodeDto(string Role, string Code);
