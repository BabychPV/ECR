// src/Ecr.Infrastructure/Persistence/DirectSourceProjectCheck.cs
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P1 (P-1130-HSE400-NOSRC, AC-4): формули версії документа за період кличуть
/// <c>DOCVALUE('&lt;шаблон&gt;', …)</c>, а в ПРОЄКТІ документа за рік документа цього шаблону немає — «немає даних» з
/// причиною і блок подання/затвердження (<see cref="DocumentSourceMonthGate"/>).
/// </summary>
/// <remarks>
/// ⚠ Документ-джерело — той самий вибір, що в <see cref="Hse400DocumentReader"/>: екземпляр таблиці шаблону-джерела в році
/// в документі проєкту, проєкт золотих тестів — не джерело. Версія без <c>DOCVALUE</c> — один запит формул і нічого більше.
/// </remarks>
internal static partial class DirectSourceProjectCheck
{
    /// <summary>Шаблони-джерела, документа яких у проєкті документа за рік періоду немає; порожньо — перешкоди немає.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Код проєкту споживача і відсутні шаблони.</returns>
    public static async Task<(string ProjectCode, IReadOnlyList<string> Missing)> FindAsync(
        EcrDbContext db, long documentId, int periodKey, CancellationToken ct)
    {
        var owner = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                from pv in db.TemplateVersions.AsNoTracking()
                where pv.Id == (d.TemplateId == null
                    ? EcrDbContext.VersionOf(d.ProjectId, periodKey)
                    : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey))
                select new { d.ProjectId, ProjectCode = p.Code, VersionId = pv.Id })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (owner is null)
        {
            return (string.Empty, []);
        }

        var expressions = await (
                from f in db.FormulaDefs.AsNoTracking()
                where !f.IsDeleted && f.Expression.Contains("DOCVALUE")
                join t in db.TableDefs.AsNoTracking() on f.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                where s.TemplateVersionId == owner.VersionId
                select f.Expression)
            .ToListAsync(ct).ConfigureAwait(false);
        var templates = expressions
            .SelectMany(e => Literal().Matches(e).Select(m => m.Groups["code"].Value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (templates.Count == 0)
        {
            return (owner.ProjectCode, []);
        }

        var year = periodKey / 100;
        var present = await (
                from i in db.TableInstances.AsNoTracking()
                where i.SheetCopyId == null && i.PeriodKeyValue / 100 == year
                join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                where doc.ProjectId == owner.ProjectId
                join project in db.Projects.AsNoTracking() on doc.ProjectId equals project.Id
                where project.Code != Hse400CompositionMapping.GoldProjectCode
                join d in db.TableDefs.AsNoTracking() on i.TableDefId equals d.Id
                join s in db.SheetDefs.AsNoTracking() on d.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                join t in db.Templates.AsNoTracking() on v.TemplateId equals t.Id
                where templates.Contains(t.Code)
                select t.Code)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

        return (owner.ProjectCode, [.. templates.Where(t => !present.Contains(t, StringComparer.OrdinalIgnoreCase))]);
    }

    /// <summary>Перший рядок <see cref="UnapprovedSourceMonth"/> «у проєкті немає джерела»; <c>null</c> — перешкоди немає.</summary>
    public static async Task<UnapprovedSourceMonth?> FirstMissingAsync(
        EcrDbContext db, long documentId, int periodKey, CancellationToken ct)
    {
        var (projectCode, missing) = await FindAsync(db, documentId, periodKey, ct).ConfigureAwait(false);
        return missing.Count == 0
            ? null
            : new UnapprovedSourceMonth(0, periodKey, projectCode, missing[0], SourceProjectMissing: true);
    }

    /// <summary>Рядки проблеми <see cref="ISourceIssueReader.SourceProjectMissing"/> за періоди (один на період і шаблон).</summary>
    public static async Task<IReadOnlyList<SourceIssueRow>> IssuesAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var rows = new List<SourceIssueRow>();
        foreach (var periodKey in periodKeys.Distinct().Order())
        {
            var (projectCode, missing) = await FindAsync(db, documentId, periodKey, ct).ConfigureAwait(false);
            rows.AddRange(missing.Select(template => new SourceIssueRow(
                ISourceIssueReader.SourceProjectMissing, periodKey, periodKey % 100, periodKey, 0,
                projectCode, template, null, null)));
        }

        return rows;
    }

    /// <summary>Літерал шаблону першого аргументу <c>DOCVALUE('…'</c> (діалект шаблону — одинарні лапки).</summary>
    [GeneratedRegex(@"DOCVALUE\s*\(\s*'(?<code>[^']+)'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Literal();
}
