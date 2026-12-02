// src/Ecr.Infrastructure/Persistence/DocumentRoleScopeQuery.cs

using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ P-1201-LIMITS (R3): одна межа <see cref="DocumentRoleScope"/> для переліку, зведення й пошуку — документ проєкту, чужі
/// документи якого відкриває лише звужена роль заступника чи супервізора, проходить, лише якщо в його складі (включений,
/// невидалений аркуш) є аркуш області, або це власний документ читача в проєкті «лише власні», або документ-надання (D-443).
/// </summary>
internal static class DocumentRoleScopeQuery
{
    /// <summary>LINQ-форма межі; без проєктів області — запит без змін.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documents">Запит документів.</param>
    /// <param name="scope">Межа; <c>null</c> — немає.</param>
    /// <param name="participatedIds">Документи-надання учасника: їх відкриває надання з власними межами, не роль (D-443).</param>
    /// <param name="participatedQuery">Те саме підзапитом.</param>
    public static IQueryable<Document> Apply(
        EcrDbContext db, IQueryable<Document> documents, DocumentRoleScope? scope,
        long[]? participatedIds = null, IQueryable<long>? participatedQuery = null)
    {
        if (scope is null || scope.ProjectIds.Count == 0)
        {
            return documents;
        }

        var reader = scope.ReaderUserId;
        var ids = participatedIds ?? [];
        var byQuery = participatedQuery is not null;
        var query = participatedQuery ?? db.Documents.Where(_ => false).Select(d => d.Id);
        foreach (var projectId in scope.ProjectIds)
        {
            var project = projectId;
            var own = scope.OwnedProjectIds.Contains(project);
            var anySheet = scope.Sheets.Contains((project, null));
            var codes = scope.Sheets
                .Where(s => s.ProjectId == project && s.SheetCode is not null)
                .Select(s => s.SheetCode!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var anyPair = anySheet || codes.Length > 0;
            documents = documents.Where(d => d.ProjectId != project
                                             || (own && d.CreatedByUserId == reader)
                                             || ids.Contains(d.Id)
                                             || (byQuery && query.Contains(d.Id))
                                             || (anyPair
                                                 && db.DocumentSheets.Any(s => s.DocumentId == d.Id
                                                                               && s.IsIncluded
                                                                               && db.SheetDefs.Any(sd => sd.Id == s.SheetDefId
                                                                                   && !sd.IsDeleted
                                                                                   && (anySheet || codes.Contains(sd.Code))))));
        }

        return documents;
    }

    /// <summary>JSON для сирого SQL: проєкти області, пари «проєкт, код» (<c>c</c> = <c>null</c> — будь-який аркуш) і власні.</summary>
    /// <param name="scope">Межа; <c>null</c> — порожні масиви (умова в SQL істинна для всіх).</param>
    public static (string Projects, string Sheets, string Owned, int Reader) Json(DocumentRoleScope? scope)
        => (JsonSerializer.Serialize(scope?.ProjectIds ?? []),
            JsonSerializer.Serialize((scope?.Sheets ?? []).Select(s => new { p = s.ProjectId, c = s.SheetCode })),
            JsonSerializer.Serialize(scope?.OwnedProjectIds ?? []),
            scope?.ReaderUserId ?? 0);
}
