// tests/Ecr.TestKit/DependencyGraphTestKit.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.TestKit;

/// <summary>
/// B179 L6: помічники тестів, яким потрібен граф залежностей документів замість ручного
/// переліку споживачів: справжній постачальник графа без мемоїзації ревізії й споживач — шаблон із
/// формулою, що читає довідник.
/// </summary>
public static class DependencyGraphTestKit
{
    private static readonly DateTime Now = new(2099, 10, 1, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Справжній постачальник графа над <paramref name="db"/>; ревізія читається щоразу (тест не чекає вікна).</summary>
    /// <param name="db">Контекст.</param>
    public static IDependencyGraphProvider Provider(EcrDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        return new DependencyGraphProvider(
            db,
            new MemoryCache(new MemoryCacheOptions()),
            new RealFormulaEngine(),
            new MethodologyRegistryEdges(db),
            new CacheLifetimes(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30), TimeSpan.Zero));
    }

    /// <summary>
    /// ✎ fx-source-tables-month-rule: робить таблицю таблицею джерела для <c>DOCVALUE</c> (<c>SourceLinks.ReadableTableIds</c>) —
    /// додає місячну колонку, якщо її немає.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task MakeSourceTableAsync(EcrDbContext db, int tableDefId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (await db.ColumnDefs.AnyAsync(c => c.TableDefId == tableDefId && !c.IsDeleted && c.IsMonthColumn && c.MonthNumber != null, ct)
                .ConfigureAwait(false))
        {
            return;
        }

        var month = new ColumnDef(
            tableDefId, Ecr.Domain.ValueObjects.EcrCode.Create("SRC_M01"),
            new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "M01" }), 90, CellDataType.Decimal);
        month.SetMonth(true, 1);
        db.ColumnDefs.Add(month);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Робить шаблон документа споживачем джерела: формула колонки читає документ шаблону-джерела (<c>DOCVALUE</c>), версія
    /// опублікована — граф бачить ребро «джерело → шаблон» за AST.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="document">Документ-споживач.</param>
    /// <param name="sourceTemplateCode">Код шаблону-джерела.</param>
    public static async Task MakeConsumerAsync(EcrDbContext db, TestDocument document, string sourceTemplateCode)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(document);

        var formula = new FormulaDef(
            document.TableDefId, FormulaScope.Column, $"DOCVALUE('{sourceTemplateCode}', 'FG_Internal', 'Density20')", ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        var version = await db.TemplateVersions.FindAsync(document.TemplateVersionId).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("Версії шаблону споживача немає.");
        if (version.Status == TemplateVersionStatus.Draft)
        {
            version.Publish(1, Now);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Переносить документ (разом з періодами, яких у проєкті ще немає) у проєкт як документ приєднаного шаблону: пряме
    /// посилання (<c>DOCVALUE</c>) зв'язує документи лише одного проєкту.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="projectId">Проєкт.</param>
    public static async Task MoveDocumentAsync(EcrDbContext db, long documentId, int projectId)
    {
        ArgumentNullException.ThrowIfNull(db);
        var old = await db.Documents.Where(d => d.Id == documentId).Select(d => d.ProjectId).SingleAsync().ConfigureAwait(false);
        if (old == projectId)
        {
            return;
        }

        // Документ у чужому проєкті — документ приєднаного шаблону (doc.ProjectTemplate), інакше шаблон періоду взято б із проєкту-цілі.
        var own = await (
                from i in db.TableInstances
                where i.DocumentId == documentId
                join d in db.TableDefs on i.TableDefId equals d.Id
                join s in db.SheetDefs on d.SheetDefId equals s.Id
                join v in db.TemplateVersions on s.TemplateVersionId equals v.Id
                select new { v.TemplateId, VersionId = v.Id })
            .FirstAsync().ConfigureAwait(false);
        // Проєкт із парами шаблонів: кожен його документ — документ свого шаблону (і той, що жив на версії проєкту).
        await db.Database.ExecuteSqlAsync(
            $"INSERT doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId, RuleKind) SELECT p.Id, v.TemplateId, v.Id, CASE WHEN t.YearEditWindow = 1 AND p.PeriodKind = 0 THEN 2 ELSE 0 END FROM doc.Project AS p JOIN cfg.TemplateVersion AS v ON v.Id = p.TemplateVersionId JOIN cfg.Template AS t ON t.Id = v.TemplateId WHERE p.Id = {projectId} AND NOT EXISTS (SELECT 1 FROM doc.ProjectTemplate AS x WHERE x.ProjectId = p.Id AND x.TemplateId = v.TemplateId); UPDATE d SET TemplateId = v.TemplateId FROM doc.Document AS d JOIN doc.Project AS p ON p.Id = d.ProjectId JOIN cfg.TemplateVersion AS v ON v.Id = p.TemplateVersionId WHERE d.ProjectId = {projectId} AND d.TemplateId IS NULL;").ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"INSERT doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId, RuleKind) SELECT {projectId}, {own.TemplateId}, {own.VersionId}, CASE WHEN t.YearEditWindow = 1 AND p.PeriodKind = 0 THEN 2 ELSE 0 END FROM doc.Project AS p CROSS JOIN cfg.Template AS t WHERE p.Id = {projectId} AND t.Id = {own.TemplateId} AND NOT EXISTS (SELECT 1 FROM doc.ProjectTemplate WHERE ProjectId = {projectId} AND TemplateId = {own.TemplateId})").ConfigureAwait(false);
        await db.Documents.Where(d => d.Id == documentId).ExecuteUpdateAsync(x => x
            .SetProperty(d => d.ProjectId, projectId)
            .SetProperty(d => d.TemplateId, (int?)own.TemplateId)).ConfigureAwait(false);
        await db.Periods.Where(p => p.ProjectId == old && !db.Periods.Any(o => o.ProjectId == projectId && o.PeriodKeyValue == p.PeriodKeyValue))
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.ProjectId, projectId)).ConfigureAwait(false);
    }
}
