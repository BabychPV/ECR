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
                where p.Code != Hse400CompositionMapping.GoldProjectCode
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

    /// <summary>Обраний документ-джерело року (найбільший Id, без проєкту золотих тестів).</summary>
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

        var documentId = await (
                from i in db.TableInstances.AsNoTracking()
                where tableIds.Contains(i.TableDefId) && i.SheetCopyId == null
                      && i.PeriodKeyValue >= yearStart && i.PeriodKeyValue < yearEnd
                join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                where projectId == null || d.ProjectId == projectId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where p.Code != Hse400CompositionMapping.GoldProjectCode
                select (long?)i.DocumentId)
            .MaxAsync(ct).ConfigureAwait(false);
        if (documentId is not { } chosen)
        {
            // ✎ project-window (етап 7, §10.6 п. 4): рік, перенесений в архів, — гарячих екземплярів немає; джерело
            // шукається в `arc.TableInstance` (лише читання), інакше перевірка казала б «проєкту-джерела немає».
            return await ArchivedSourceDocumentAsync(tableIds, yearStart, yearEnd, projectId, ct).ConfigureAwait(false);
        }

        // Версія шаблону — та, на якій стоять екземпляри таблиць зв'язки цього року (найновіша, якщо їх кілька).
        return await (
                from i in db.TableInstances.AsNoTracking()
                where i.DocumentId == chosen && tableIds.Contains(i.TableDefId) && i.SheetCopyId == null
                      && i.PeriodKeyValue >= yearStart && i.PeriodKeyValue < yearEnd
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                orderby v.Id descending
                select new SourceDocumentFacts(d.Id, p.PeriodKind, v.WorkflowMode))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Обраний документ-джерело року, перенесеного в архів (✎ project-window, етап 7, §10.6 п. 4): те саме правило, що й
    /// для гарячих екземплярів (найбільший Id, без проєкту золотих тестів), але над <c>arc.TableInstance</c>.
    /// </summary>
    private async Task<SourceDocumentFacts?> ArchivedSourceDocumentAsync(
        IReadOnlyCollection<int> tableIds, int yearStart, int yearEnd, int? projectId, CancellationToken ct)
    {
        var tables = System.Text.Json.JsonSerializer.Serialize(tableIds);
        var gold = Hse400CompositionMapping.GoldProjectCode;
        var rows = await db.Database
            .SqlQuery<ArchivedSourceRow>($"""
                SELECT TOP (1) a.DocumentId, a.TableDefId
                FROM arc.TableInstance a
                JOIN doc.Document d ON d.Id = a.DocumentId
                JOIN doc.Project p ON p.Id = d.ProjectId
                WHERE a.SheetCopyId IS NULL AND a.PeriodKey >= {yearStart} AND a.PeriodKey < {yearEnd}
                  AND a.TableDefId IN (SELECT CAST(j.value AS int) FROM OPENJSON({tables}) j)
                  AND ({projectId} IS NULL OR d.ProjectId = {projectId})
                  AND p.Code <> {gold}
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
                where p.Code != Hse400CompositionMapping.GoldProjectCode
                select i.PeriodKeyValue)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

        return [.. periods.Select(p => p / 100).Distinct().Order()];
    }

    /// <inheritdoc/>
    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
