// src/Ecr.Infrastructure/Security/RoleValidityZones.cs
using Ecr.Application.Security;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Security;

/// <summary>Читає пояси проєктів для <see cref="RoleValidityCalendar"/> — одне місце для профілю, діагностики й переліків.</summary>
internal static class RoleValidityZones
{
    /// <summary>The most projects read; above it the read refuses: a project left out would end its roles by another midnight.</summary>
    private const int MaxProjects = 10_000;

    /// <summary>Календар строків ролей на момент <paramref name="utcNow"/>.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="utcNow">Момент (UTC).</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<RoleValidityCalendar> LoadAsync(EcrDbContext db, DateTime utcNow, CancellationToken ct)
    {
        var projects = await db.Projects
            .AsNoTracking()
            .OrderBy(p => p.Id)
            .Take(MaxProjects + 1)
            .Select(p => new { p.Id, p.TimeZoneId, p.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new RoleValidityCalendar(
            utcNow, ReadLimit.Whole(projects, MaxProjects, "projects").ConvertAll(p => new RoleValidityProject(p.Id, p.TimeZoneId, p.Status)));
    }
}