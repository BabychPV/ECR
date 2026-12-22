// src/Ecr.Infrastructure/Security/RoleValidityZones.cs
using Ecr.Application.Security;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Security;

/// <summary>Читає пояси проєктів для <see cref="RoleValidityCalendar"/> — одне місце для профілю, діагностики й переліків.</summary>
internal static class RoleValidityZones
{
    /// <summary>Календар строків ролей на момент <paramref name="utcNow"/>.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="utcNow">Момент (UTC).</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<RoleValidityCalendar> LoadAsync(EcrDbContext db, DateTime utcNow, CancellationToken ct)
    {
        // ⛔ No limit and no refusal: a project left out would end its roles by another midnight, and a refusal here would close
        // the sign-in of the administrator who has to repair it. Three narrow columns (rule 6: LayerRulesTests.ReadWhole).
        var projects = await db.Projects
            .AsNoTracking()
            .OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.TimeZoneId, p.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new RoleValidityCalendar(
            utcNow, projects.ConvertAll(p => new RoleValidityProject(p.Id, p.TimeZoneId, p.Status)));
    }
}