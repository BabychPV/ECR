// src/Ecr.Infrastructure/Persistence/DocumentSourceStore.cs
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ P4: шаблони-джерела прямого посилання (<c>DOCVALUE</c>) з налаштуваннями <c>cfg.Template</c>.</summary>
/// <param name="db">Контекст.</param>
/// <param name="graph">Граф залежностей (споживачі).</param>
public sealed class DocumentSourceStore(EcrDbContext db, IDependencyGraphProvider graph) : IDocumentSourceStore
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<DocumentSourceView>> ListAsync(CancellationToken ct)
    {
        var snapshot = await graph.GetAsync(ct).ConfigureAwait(false);
        var direct = snapshot.TemplateDependencies.Select(d => d.SourceTemplateId).Distinct().ToList();
        var links = await SourceLinks.LoadAsync(db, ct, direct).ConfigureAwait(false);
        var templateCodes = snapshot.Nodes
            .Where(n => n.Ref.Kind == Ecr.Application.DocumentDependencies.DependencyNodeKind.Template)
            .ToDictionary(n => n.Ref.Id, n => n.Code);

        return [.. links.OrderBy(l => l.TemplateCode, StringComparer.Ordinal).Select(l => new DocumentSourceView(
            l.SourceTemplateId,
            l.TemplateCode,
            l.State,
            l.Policy,
            l.RecalculateDependents,
            [.. snapshot.TemplateDependencies
                .Where(d => d.SourceTemplateId == l.SourceTemplateId && templateCodes.ContainsKey(d.ConsumerTemplateId))
                .Select(d => templateCodes[d.ConsumerTemplateId])
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)],
            l.UpdatedAt))];
    }

    /// <inheritdoc/>
    public async Task<Template?> LockAsync(int templateId, CancellationToken ct)
    {
        // ✎ P4 рев'ю L1: той самий перелік джерел, що в ListAsync (шаблони ребер графа плюс правило без графа): джерело, яке
        // екран не показує, перемкнути не можна.
        var direct = (await graph.GetAsync(ct).ConfigureAwait(false)).TemplateDependencies
            .Select(d => d.SourceTemplateId).Distinct().ToList();
        if (!(await SourceLinks.LoadAsync(db, ct, direct).ConfigureAwait(false)).Exists(l => l.SourceTemplateId == templateId))
        {
            return null;
        }

        // Блокування рядка серіалізує два перемикання одного джерела.
        var locked = await db.Database
            .SqlQueryRaw<int>("SELECT t.Id AS Value FROM cfg.Template AS t WITH (UPDLOCK, ROWLOCK) WHERE t.Id = {0}", templateId)
            .ToListAsync(ct).ConfigureAwait(false);
        if (locked.Count == 0)
        {
            return null;
        }

        var template = await db.Templates.FirstOrDefaultAsync(t => t.Id == templateId, ct).ConfigureAwait(false);
        if (template is not null)
        {
            await db.Entry(template).ReloadAsync(ct).ConfigureAwait(false);
        }

        return template;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SourceDocumentFacts>> ChosenSourceDocumentsAsync(int templateId, int year, CancellationToken ct)
    {
        var tableIds = await SourceLinks.TableIdsAsync(db, templateId, ct).ConfigureAwait(false);
        if (tableIds.Count == 0)
        {
            return [];
        }

        // Кожен проєкт читає СВІЙ документ — перевіряються всі.
        var (first, last) = (year * 100, (year + 1) * 100);
        var projects = await (
                from i in db.TableInstances.AsNoTracking()
                where tableIds.Contains(i.TableDefId) && i.SheetCopyId == null && i.PeriodKeyValue >= first && i.PeriodKeyValue < last
                join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where !p.ExcludeFromSources
                select p.Id)
            .Distinct().OrderBy(id => id).ToListAsync(ct).ConfigureAwait(false);

        var found = new List<SourceDocumentFacts>();
        foreach (var project in projects)
        {
            if (await ChosenSourceDocumentAsync(tableIds, year, ct, project).ConfigureAwait(false) is { } chosen)
            {
                found.Add(chosen);
            }
        }

        return found;
    }

    /// <summary>Обраний документ-джерело року (найбільший Id, без проєктів, виключених із джерел (ExcludeFromSources)).</summary>
    /// <param name="tableIds">Таблиці джерела.</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="projectId">Проєкт; <c>null</c> — усі.</param>
    internal async Task<SourceDocumentFacts?> ChosenSourceDocumentAsync(
        IReadOnlyCollection<int> tableIds, int year, CancellationToken ct, int? projectId = null)
    {
        var yearStart = year * 100;
        var yearEnd = (year + 1) * 100;
        if (tableIds.Count == 0)
        {
            return null;
        }

        // By key instead of a scan of the instances: the documents of the source's templates from the largest Id down, and for each one a
        // seek per month (UQ_TableInstance); the first document that has a table of the source in the year ends the search. A document that
        // names no template (the main one of its project) is asked too. The second branch finds a key of the year that is not
        // month 1-12 (normally none). The template version is the newest one among the document's tables of that year.
        // The candidates come from the index by template and are put in order (TOP of all rows keeps that order, so the search ends at the
        // first document found): a document of another template is never looked at. As a condition on doc.Document its template was
        // compared document by document, six pages for each of them.
        // With the project known the index is sought by template and project: not even an entry of a document of another project is read.
        // Two texts, because one text for both cases has one plan for both.
        var tables = System.Text.Json.JsonSerializer.Serialize(tableIds.Order());
        var months = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1, 12).Select(m => yearStart + m));
        var gaps = System.Text.Json.JsonSerializer.Serialize(new[] { new[] { yearStart, yearStart }, new[] { yearStart + 13, yearStart + 99 } });
        var found = await SourceLinks.ReadOnceAsync($"source-choice|{year}|{projectId}|{tables}", () => db.Database.SqlQueryRaw<ChosenRow>(
                projectId is null ? ChoiceSql : ChoiceOfProjectSql,
                projectId is { } project ? [tables, months, gaps, project] : [tables, months, gaps]).ToListAsync(ct)).ConfigureAwait(false);
        if (found.Count > 0)
        {
            return new SourceDocumentFacts(
                found[0].DocumentId, (Domain.Enums.PeriodKind)found[0].PeriodKind, (Domain.Enums.WorkflowMode)found[0].WorkflowMode);
        }

        // ✎ project-window (етап 7, §10.6 п. 4): рік, перенесений в архів, — гарячих екземплярів немає; джерело
        // шукається в `arc.TableInstance` (лише читання), інакше перевірка казала б «проєкту-джерела немає».
        return await ArchivedSourceDocumentAsync(tableIds, yearStart, yearEnd, projectId, ct).ConfigureAwait(false);
    }

    /// <summary>The templates that own the source tables {0}, joined with their documents <c>e</c> in the text that follows.</summary>
    private const string ChoiceTemplates = """
        SELECT e.Id
          FROM (SELECT DISTINCT v.TemplateId
                  FROM tables AS t
                  JOIN cfg.TableDef AS td ON td.Id = t.Id
                  JOIN cfg.SheetDef AS s ON s.Id = td.SheetDefId
                  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId) AS own

        """;

    /// <summary>Documents that may hold the source tables {0}: of their templates, or without a template named. Index entries only.</summary>
    private const string ChoiceCandidates = ChoiceTemplates + """
         INNER LOOP JOIN doc.Document AS e WITH (FORCESEEK (IX_Document_Template (TemplateId))) ON e.TemplateId = own.TemplateId
        UNION ALL
        SELECT e.Id
          FROM doc.Document AS e WITH (FORCESEEK (IX_Document_Template (TemplateId)))
         WHERE e.TemplateId IS NULL
        """;

    /// <summary>The same documents of the project {3} only.</summary>
    private const string ChoiceCandidatesOfProject = ChoiceTemplates + """
         INNER LOOP JOIN doc.Document AS e WITH (FORCESEEK (IX_Document_Template (TemplateId, ProjectId)))
               ON e.TemplateId = own.TemplateId AND e.ProjectId = {3}
        UNION ALL
        SELECT e.Id
          FROM doc.Document AS e WITH (FORCESEEK (IX_Document_Template (TemplateId, ProjectId)))
         WHERE e.TemplateId IS NULL AND e.ProjectId = {3}
        """;

    /// <summary>The first of <c>src</c> with a source table in the months {1} or the other keys of the year {2}.</summary>
    private const string ChoiceOfFirst = """
        SELECT TOP (1) src.Id AS DocumentId, src.PeriodKind, latest.WorkflowMode
          FROM src
         CROSS APPLY (SELECT TOP (1) v.Id, v.WorkflowMode
                        FROM (SELECT i.TableDefId
                                FROM OPENJSON({1}) WITH (PeriodKey int '$') AS k
                               INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                     ON i.PeriodKey = k.PeriodKey AND i.DocumentId = src.Id
                               WHERE i.SheetCopyId IS NULL
                              UNION ALL
                              SELECT i.TableDefId
                                FROM OPENJSON({2}) WITH (Lo int '$[0]', Hi int '$[1]') AS g
                               INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey)))
                                     ON i.PeriodKey >= g.Lo AND i.PeriodKey <= g.Hi AND i.DocumentId = src.Id
                               WHERE i.SheetCopyId IS NULL) AS x
                        JOIN tables AS t ON t.Id = x.TableDefId
                        JOIN cfg.TableDef AS td ON td.Id = x.TableDefId
                        JOIN cfg.SheetDef AS s ON s.Id = td.SheetDefId
                        JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                       ORDER BY v.Id DESC) AS latest
         ORDER BY src.Id DESC
        """;

    /// <summary>The choice among all projects: tables {0}, months {1}, other keys of the year {2}.</summary>
    private const string ChoiceSql =
        "WITH tables AS (SELECT j.Id FROM OPENJSON({0}) WITH (Id int '$') AS j),\n"
        + "named AS (SELECT TOP (9223372036854775807) c.Id FROM (\n" + ChoiceCandidates + "\n) AS c ORDER BY c.Id DESC),\n"
        + """
        src AS (SELECT d.Id, p.PeriodKind
                  FROM named AS n
                 INNER LOOP JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = n.Id
                 INNER LOOP JOIN doc.Project AS p WITH (FORCESEEK (PK_Project (Id))) ON p.Id = d.ProjectId
                 WHERE p.ExcludeFromSources = 0)

        """
        + ChoiceOfFirst;

    /// <summary>The choice in the project {3}; the rest as in <see cref="ChoiceSql"/>.</summary>
    private const string ChoiceOfProjectSql =
        "WITH tables AS (SELECT j.Id FROM OPENJSON({0}) WITH (Id int '$') AS j),\n"
        + "named AS (SELECT TOP (9223372036854775807) c.Id FROM (\n" + ChoiceCandidatesOfProject + "\n) AS c ORDER BY c.Id DESC),\n"
        + """
        src AS (SELECT n.Id, p.PeriodKind
                  FROM doc.Project AS p WITH (FORCESEEK (PK_Project (Id)))
                 CROSS JOIN named AS n
                 WHERE p.Id = {3} AND p.ExcludeFromSources = 0)

        """
        + ChoiceOfFirst;

    /// <summary>The chosen source document of a year.</summary>
    private sealed record ChosenRow(long DocumentId, byte PeriodKind, byte WorkflowMode);

    /// <summary>
    /// Обраний документ-джерело року, перенесеного в архів (✎ project-window, етап 7, §10.6 п. 4): те саме правило, що й
    /// для гарячих екземплярів (найбільший Id, без проєктів, виключених із джерел (ExcludeFromSources)), але над <c>arc.TableInstance</c>.
    /// </summary>
    private async Task<SourceDocumentFacts?> ArchivedSourceDocumentAsync(
        IReadOnlyCollection<int> tableIds, int yearStart, int yearEnd, int? projectId, CancellationToken ct)
    {
        var tables = System.Text.Json.JsonSerializer.Serialize(tableIds);
        var rows = await db.Database
            .SqlQuery<ArchivedSourceRow>($"""
                SELECT TOP (1) a.DocumentId, a.TableDefId
                FROM arc.TableInstance a
                JOIN doc.Document d ON d.Id = a.DocumentId
                JOIN doc.Project p ON p.Id = d.ProjectId
                WHERE a.SheetCopyId IS NULL AND a.PeriodKey >= {yearStart} AND a.PeriodKey < {yearEnd}
                  AND a.TableDefId IN (SELECT CAST(j.value AS int) FROM OPENJSON({tables}) j)
                  AND ({projectId} IS NULL OR d.ProjectId = {projectId})
                  AND p.ExcludeFromSources = 0
                ORDER BY a.DocumentId DESC, a.TableDefId DESC
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var (chosen, tableDefId) = (rows[0].DocumentId, rows[0].TableDefId);
        return await (
                from t in db.TableDefs.AsNoTracking()
                where t.Id == tableDefId
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                from d in db.Documents.AsNoTracking()
                where d.Id == chosen
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new SourceDocumentFacts(d.Id, p.PeriodKind, v.WorkflowMode))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Рядок архівного джерела.</summary>
    private sealed record ArchivedSourceRow(long DocumentId, int TableDefId);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<int>> SourceYearsAsync(int templateId, CancellationToken ct)
    {
        var tableIds = await SourceLinks.TableIdsAsync(db, templateId, ct).ConfigureAwait(false);
        if (tableIds.Count == 0)
        {
            return [];
        }

        var periods = await (
                from i in db.TableInstances.AsNoTracking()
                where tableIds.Contains(i.TableDefId) && i.SheetCopyId == null
                join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where !p.ExcludeFromSources
                select i.PeriodKeyValue)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

        return [.. periods.Select(p => p / 100).Distinct().Order()];
    }

    /// <inheritdoc/>
    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
