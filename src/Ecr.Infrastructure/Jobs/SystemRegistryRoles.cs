// src/Ecr.Infrastructure/Jobs/SystemRegistryRoles.cs
using Ecr.Application.Permits.AirLimits;
using Ecr.Application.Registries.Nae;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ no-hardcode-templates PR8 (людина 14.12): системні довідники НВ і дозволів на викиди (дерево НАЕ, регіони, райони,
/// речовини) знаходяться за системною роллю (<c>cfg.RegistryDef.SystemRole</c>). Код із налаштувань — лише запасний шлях
/// для бази, де роль ще не задано, і ім'я, з яким довідник створюється.
/// </summary>
public static class SystemRegistryRoles
{
    /// <summary>Коди довідників за ролями, як вони є в базі (лише довідники з роллю).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="roles">Ролі.</param>
    public static Dictionary<string, string> CodesByRole(EcrDbContext db, IReadOnlyCollection<string> roles)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.RegistryDefs.AsNoTracking()
            .Where(d => d.SystemRole != null && roles.Contains(d.SystemRole))
            .Select(d => new { d.SystemRole, d.Code })
            .ToList()
            .ToDictionary(d => d.SystemRole!, d => d.Code, StringComparer.Ordinal);
    }

    /// <summary>Налаштування дозволів на викиди: довідник за роллю, інакше — код із налаштувань.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="configuration">Налаштування.</param>
    public static AirLimitsSettings Air(EcrDbContext db, IConfiguration configuration)
    {
        var codes = CodesByRole(db, [NaeTreeSchema.Role, AirLimitsSchema.SubstanceRole, AirLimitsSchema.RegionRole, AirLimitsSchema.AreaRole]);
        return new AirLimitsSettings(
            Code(codes, configuration, NaeTreeSchema.Role, "AirLimits:NaeRegistryCode"),
            Code(codes, configuration, AirLimitsSchema.SubstanceRole, "AirLimits:SubstanceRegistryCode"),
            Code(codes, configuration, AirLimitsSchema.RegionRole, "AirLimits:RegionRegistryCode"),
            Code(codes, configuration, AirLimitsSchema.AreaRole, "AirLimits:AreaRegistryCode"));
    }

    /// <summary>Налаштування ручного дерева НАЕ: довідник за роллю, інакше — код із налаштувань.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="configuration">Налаштування.</param>
    public static NaeTreeSettings Nae(EcrDbContext db, IConfiguration configuration)
    {
        var codes = CodesByRole(db, [NaeTreeSchema.Role, AirLimitsSchema.RegionRole]);
        return new NaeTreeSettings(
            Code(codes, configuration, NaeTreeSchema.Role, "AirLimits:NaeRegistryCode"),
            Code(codes, configuration, AirLimitsSchema.RegionRole, "NaeTree:RegionSourceRegistryCode"));
    }

    /// <summary>
    /// Ролі довідникам, заведеним до ролей (або створеним без неї): для кожної ролі секції <see cref="SystemRegistryCodes.Section"/>,
    /// якої немає в жодного довідника, довідник із кодом для створення і без ролі отримує її. Ідемпотентно.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="configuration">Налаштування.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки довідників отримали роль.</returns>
    public static async Task<int> AdoptAsync(EcrDbContext db, IConfiguration configuration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(configuration);
        var wanted = configuration.GetSection(SystemRegistryCodes.Section).GetChildren()
            .Where(c => !string.IsNullOrWhiteSpace(c.Value))
            .ToDictionary(c => c.Key, c => c.Value!, StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            return 0;
        }

        var roles = wanted.Keys.ToList();
        var taken = await db.RegistryDefs.AsNoTracking()
            .Where(d => d.SystemRole != null && roles.Contains(d.SystemRole))
            .Select(d => d.SystemRole!)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var free = wanted.Where(w => !taken.Contains(w.Key, StringComparer.Ordinal)).ToList();
        var codes = free.Select(f => f.Value).ToList();
        var candidates = await db.RegistryDefs
            .Where(d => d.SystemRole == null && codes.Contains(d.Code))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var adopted = 0;
        foreach (var (role, code) in free)
        {
            if (candidates.FirstOrDefault(d => string.Equals(d.Code, code, StringComparison.OrdinalIgnoreCase)) is { } def
                && def.SystemRole is null)
            {
                def.AssignSystemRole(role);
                adopted++;
            }
        }

        if (adopted > 0)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return adopted;
    }

    private static string Code(Dictionary<string, string> byRole, IConfiguration configuration, string role, string legacyKey)
        => byRole.TryGetValue(role, out var code) ? code
            : configuration[legacyKey] is { Length: > 0 } configured ? configured
            : SystemRegistryCodes.For(configuration, role);
}
