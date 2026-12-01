// src/Ecr.Infrastructure/Security/RoleValidityZones.cs
using Ecr.Application.Security;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Security;

/// <summary>Читає пояси проєктів для <see cref="RoleValidityCalendar"/> — одне місце для профілю, діагностики й переліків.</summary>
internal static class RoleValidityZones
{
    /// <summary>Стеля проєктів (запобіжник, а не робоча межа): решта — доба майданчика.</summary>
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
            .Take(MaxProjects)
            .Select(p => new { p.Id, p.TimeZoneId, p.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new RoleValidityCalendar(
            utcNow, projects.ConvertAll(p => new RoleValidityProject(p.Id, p.TimeZoneId, p.Status)));
    }
}