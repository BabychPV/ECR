// src/Ecr.Infrastructure/Jobs/SystemRegistryCodeReader.cs
using Ecr.Application.Ports;
using Ecr.Application.Registries.Dto;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ no-hardcode-templates PR9: роль → код системного довідника. Довідник із роллю в базі перекриває налаштування
/// (<see cref="SystemRegistryCodes.Section"/>) — те саме правило, що <see cref="SystemRegistryRoles"/> для серверних читачів.
/// </summary>
public sealed class SystemRegistryCodeReader(EcrDbContext db, IConfiguration configuration) : ISystemRegistryCodeReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<SystemRegistryCodeDto>> ListAsync(CancellationToken ct)
    {
        var codes = configuration.GetSection(SystemRegistryCodes.Section).GetChildren()
            .Where(c => !string.IsNullOrWhiteSpace(c.Value))
            .ToDictionary(c => c.Key, c => c.Value!, StringComparer.Ordinal);
        var roles = await db.RegistryDefs.AsNoTracking()
            .Where(d => d.SystemRole != null)
            .Select(d => new { Role = d.SystemRole!, d.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var role in roles)
        {
            codes[role.Role] = role.Code;
        }

        return [.. codes.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => new SystemRegistryCodeDto(c.Key, c.Value))];
    }
}
