// src/Ecr.Infrastructure/Persistence/PeriodVersions.cs
using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// F447: the template version of documents in periods, found before the versions are read. A condition
/// <c>version.Id == VersionOf(...)</c> in a join makes SQL Server go through every version of every template for each period and drop all but one:
/// 1,278 pages for a year where 76 are enough, and more with every new template.
/// </summary>
internal static class PeriodVersions
{
    /// <summary>A document, or documents of a project with one template (<see cref="DocumentId"/> is 0 then).</summary>
    internal sealed class Subject
    {
        public long DocumentId { get; init; }

        public int ProjectId { get; init; }

        public int? TemplateId { get; init; }
    }

    /// <summary>A subject in a period with its version; join <c>cfg.TemplateVersion</c> by <see cref="VersionId"/>.</summary>
    internal sealed class Row
    {
        public long DocumentId { get; init; }

        public int ProjectId { get; init; }

        public int? TemplateId { get; init; }

        public int PeriodKey { get; init; }

        public int VersionId { get; init; }
    }

    /// <summary>Documents as subjects.</summary>
    /// <param name="documents">Documents.</param>
    public static IQueryable<Subject> Each(IQueryable<Document> documents)
        => documents.Select(d => new Subject { DocumentId = d.Id, ProjectId = d.ProjectId, TemplateId = d.TemplateId });

    /// <summary>Versions of the subjects in the periods of their projects.</summary>
    /// <param name="subjects">Subjects.</param>
    /// <param name="periods">Periods, of any project.</param>
    public static IQueryable<Row> Of(IQueryable<Subject> subjects, IQueryable<Period> periods)
        => subjects
            .Join(periods, d => d.ProjectId, p => p.ProjectId, (d, p) => new
            {
                d.DocumentId,
                d.ProjectId,
                d.TemplateId,
                PeriodKey = p.PeriodKeyValue,
                VersionId = d.TemplateId == null
                    ? EcrDbContext.VersionOf(d.ProjectId, p.PeriodKeyValue)
                    : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, p.PeriodKeyValue),
            })
            // The rows are different already and the number is not a limit: without the two the function moves back into the condition of the join.
            .Distinct()
            .OrderBy(r => r.DocumentId).ThenBy(r => r.ProjectId).ThenBy(r => r.TemplateId).ThenBy(r => r.PeriodKey)
            .Take(int.MaxValue)
            .Select(r => new Row
            {
                DocumentId = r.DocumentId, ProjectId = r.ProjectId, TemplateId = r.TemplateId, PeriodKey = r.PeriodKey, VersionId = r.VersionId,
            });
}
