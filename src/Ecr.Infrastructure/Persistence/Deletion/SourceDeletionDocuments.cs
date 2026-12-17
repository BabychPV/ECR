// src/Ecr.Infrastructure/Persistence/Deletion/SourceDeletionDocuments.cs
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Ecr.Infrastructure.Persistence.Deletion;

/// <summary>Документ, якого торкається видалення: аркуш і період, якщо відомі (<c>null</c> — будь-який).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="SheetDefId">Аркуш (версії шаблону, якою записано рядок); <c>null</c> — рядок рівня документа.</param>
/// <param name="PeriodKey">Період; <c>null</c> — мапа пише в усі періоди.</param>
public sealed record SourceDeletionDocumentTouch(long DocumentId, int? SheetDefId, int? PeriodKey);

/// <summary>
/// ✎ L-рев'ю #1300 MED-3: документи видалення — ОДИН набір для переліку, блоків, замків і стирання. Два джерела:
/// (1) мапи обсягу (поле, подія, вікно рядків) — куди писатиметься; (2) рядки, які стирання ПРИБЕРЕ (кроки плану
/// <see cref="SourceDeletionPlan"/> з колонкою екземпляра таблиці чи документа) — за всі періоди й усі версії шаблону, звідки
/// б не прийшли (поточні мапи цього не бачать: мапу могли змінити, а рядки старої лишились).
/// </summary>
/// <remarks>⛔ Без імен таблиць у правилах: колонки й таблиці — з моделі EF, кроки — з плану.</remarks>
public static class SourceDeletionDocuments
{
    /// <summary>Усі дотики обсягу.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="scope">Обсяг.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<IReadOnlyList<SourceDeletionDocumentTouch>> TouchesAsync(
        EcrDbContext db, SourceDeletionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(scope);
        var touches = new HashSet<SourceDeletionDocumentTouch>();

        var entityIds = scope.EntityIds.ToList();
        if (entityIds.Count > 0)
        {
            var fieldTables = db.EntityFieldMaps.AsNoTracking()
                .Where(m => entityIds.Contains(m.SourceEntityId) && m.TargetColumnDefId != null)
                .Join(db.ColumnDefs.AsNoTracking(), m => m.TargetColumnDefId, c => c.Id, (m, c) => c.TableDefId);
            var windowTables = db.Set<Domain.Entities.External.RowWindowSource>().AsNoTracking()
                .Where(s => entityIds.Contains(s.SourceEntityId))
                .Join(db.RowWindowMaps.AsNoTracking(), s => s.RowWindowMapId, m => m.Id, (s, m) => m.TableDefId);
            var tableIds = await fieldTables.Union(windowTables).Distinct().ToListAsync(ct).ConfigureAwait(false);
            if (tableIds.Count > 0)
            {
                var sheets = await db.TableDefs.AsNoTracking().Where(t => tableIds.Contains(t.Id)).Select(t => t.SheetDefId).Distinct()
                    .ToListAsync(ct).ConfigureAwait(false);
                var mapped = await db.DocumentSheets.AsNoTracking().Where(s => sheets.Contains(s.SheetDefId))
                    .Select(s => new { s.DocumentId, s.SheetDefId }).Distinct().ToListAsync(ct).ConfigureAwait(false);
                touches.UnionWith(mapped.Select(m => new SourceDeletionDocumentTouch(m.DocumentId, m.SheetDefId, null)));
            }

            // Мапа подій прив'язана до документа прямо.
            var events = await db.SourceEventMaps.AsNoTracking().Where(m => entityIds.Contains(m.SourceEntityId))
                .Join(db.TableDefs.AsNoTracking(), m => m.TableDefId, t => t.Id, (m, t) => new { m.DocumentId, t.SheetDefId })
                .Distinct().ToListAsync(ct).ConfigureAwait(false);
            touches.UnionWith(events.Select(e => new SourceDeletionDocumentTouch(e.DocumentId, e.SheetDefId, null)));
        }

        var parameters = SourceDeletionStore.ParametersOf(scope);
        var instance = db.Model.FindEntityType(typeof(TableInstance))!;
        var tableDef = db.Model.FindEntityType(typeof(TableDef))!;
        // Умова, що не може збігтися (усі згадані масиви порожні), — без запиту (див. PurgeParameters.CanMatch).
        foreach (var step in SourceDeletionStore.PlanFor(db).Deletes.Where(s => parameters.CanMatch(s.Predicate)))
        {
            var columns = SourceDeletionPlan.ColumnsOf(db.Model, step.Table);
            string? sql = null;
            if (columns.Contains("TableInstanceId"))
            {
                sql = $"SELECT DISTINCT CAST(ti.[{Column(instance, nameof(TableInstance.DocumentId))}] AS bigint) AS DocumentId, "
                      + $"CAST(td.[{Column(tableDef, nameof(TableDef.SheetDefId))}] AS int) AS SheetDefId, "
                      + $"CAST(ti.[{Column(instance, nameof(TableInstance.PeriodKeyValue))}] AS int) AS PeriodKey "
                      + $"FROM {Table(instance)} ti JOIN {Table(tableDef)} td ON td.[Id] = ti.[{Column(instance, nameof(TableInstance.TableDefId))}] "
                      + $"WHERE ti.[Id] IN (SELECT [TableInstanceId] FROM {step.Quoted} WHERE {step.Predicate})";
            }
            else if (columns.Contains("DocumentId"))
            {
                var period = columns.Contains("PeriodKey") ? "CAST([PeriodKey] AS int)" : "CAST(NULL AS int)";
                sql = $"SELECT DISTINCT CAST([DocumentId] AS bigint) AS DocumentId, CAST(NULL AS int) AS SheetDefId, {period} AS PeriodKey "
                      + $"FROM {step.Quoted} WHERE [DocumentId] IS NOT NULL AND {step.Predicate}";
            }

            if (sql is not null)
            {
                touches.UnionWith(await db.Database.SqlQueryRaw<SourceDeletionDocumentTouch>(sql, parameters.ToSql(0))
                    .ToListAsync(ct).ConfigureAwait(false));
            }
        }

        return [.. touches.OrderBy(t => t.DocumentId).ThenBy(t => t.SheetDefId).ThenBy(t => t.PeriodKey)];
    }

    /// <summary>Чи стан аркуша відповідає дотику (<c>null</c> у дотику — будь-який).</summary>
    /// <param name="touch">Дотик.</param>
    /// <param name="documentId">Документ стану.</param>
    /// <param name="sheetDefId">Аркуш стану.</param>
    /// <param name="periodKey">Період стану.</param>
    public static bool Matches(SourceDeletionDocumentTouch touch, long documentId, int sheetDefId, int periodKey)
    {
        ArgumentNullException.ThrowIfNull(touch);
        return touch.DocumentId == documentId
               && (touch.SheetDefId is null || touch.SheetDefId == sheetDefId)
               && (touch.PeriodKey is null || touch.PeriodKey == periodKey);
    }

    /// <summary>Таблиця сутності в лапках SQL.</summary>
    /// <typeparam name="T">Сутність.</typeparam>
    /// <param name="db">Контекст.</param>
    public static string Table<T>(EcrDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        return Table(db.Model.FindEntityType(typeof(T))!);
    }

    private static string Table(IEntityType type) => SourceDeletionPlan.Quote($"{type.GetSchema() ?? "dbo"}.{type.GetTableName()}");

    private static string Column(IEntityType type, string property)
        => type.FindProperty(property)!.GetColumnName(StoreObjectIdentifier.Table(type.GetTableName()!, type.GetSchema()))!;
}
