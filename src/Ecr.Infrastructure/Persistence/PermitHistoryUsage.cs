using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ⛔ B56: «живі» записи історії дозволів (j) для лічильників «де використовується» — дозволу (<c>PermitStore</c>) і запису
/// довідника (<c>RegistryStore.FindEntryDocumentsAsync</c>, C-13). Одне правило на всіх споживачів.
/// </summary>
/// <remarks>
/// <para>
/// Логічне видалення рядка (<c>TableRow.SoftDelete</c>) сегменти й частини НЕ прибирає, а видалений рядок — не використання
/// (як <c>where !r.IsDeleted</c> у комірках). Тому ціль-рядок вимагає невидалений рядок того ж документа, таблиці, копії
/// аркуша й ключа: для сегмента (він логічний, без періоду) — у періоді, де сегмент чинний (B128c), для частини — у її місяці. Сегмент поля
/// шапки (<c>HeaderFieldDefId != null</c>) — як є: шапка не видаляється логічно.
/// </para>
/// <para>
/// Корельований <c>EXISTS</c> іде від <c>doc.TableInstance</c> документа (одиниці-десятки на документ) до рядка за ключем —
/// без N+1: усе в тому ж SQL-запиті споживача.
/// </para>
/// </remarks>
internal static class PermitHistoryUsage
{
    /// <summary>
    /// The tables that hold a column in any template version: the same sheet, table and column codes, as <c>ColumnPathMapper</c>.
    /// </summary>
    /// <remarks>
    /// After a move "from a month" the segments have the ids of the current version, while the instances of older months keep the old
    /// one: comparing the table ids lost those months. A column belongs to its own table even when removed; in another version only
    /// what is not removed counts. The callers narrow it to the instances of one document, so other templates do not get in. One
    /// condition for both cases, no OR over subqueries (see <see cref="LiveSegments"/>).
    /// </remarks>
    public static IQueryable<ColumnTable> TablesOfColumn(EcrDbContext db)
        => from source in db.ColumnDefs.AsNoTracking()
           join sourceTable in db.TableDefs.AsNoTracking() on source.TableDefId equals sourceTable.Id
           join sourceSheet in db.SheetDefs.AsNoTracking() on sourceTable.SheetDefId equals sourceSheet.Id
           from column in db.ColumnDefs.AsNoTracking()
           where column.Code == source.Code
           join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
           where table.Code == sourceTable.Code
           join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
           where sheet.Code == sourceSheet.Code
                 && (column.Id == source.Id || (!column.IsDeleted && !table.IsDeleted && !sheet.IsDeleted))
           select new ColumnTable { ColumnDefId = source.Id, TableDefId = table.Id };

    /// <summary>
    /// Сегменти, чия ціль жива: поле шапки або рядок, невидалений у періоді, де сегмент ЧИННИЙ (правило B128:
    /// <c>ValidFrom &lt;= PeriodEnd</c> і немає наступного сегмента тієї ж цілі з <c>ValidFrom &lt;= PeriodStart</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ B128c (рішення координатора, F13): лічильники рахують рівно ті записи, що й перелік — сегмент рядка, живого лише
    /// до початку дії сегмента (чи після його перекриття), не рахується ні в «де використовується» дозволу, ні в
    /// <c>usedInDocumentCount</c>, ні в C-13. Ті самі періоди дає <c>PermitStore</c> для перевірки меж читання.
    /// ⛔ Дві непересічні гілки через <c>UNION ALL</c>, а не <c>HeaderFieldDefId IS NOT NULL OR EXISTS (…)</c>: OR над
    /// корельованим підзапитом оптимізатор не розкладає на seek-и (F13 p227, сторож <c>RegistryEntryUsageTests</c>).
    /// </remarks>
    public static IQueryable<PermitSegment> LiveSegments(EcrDbContext db)
    {
        var tables = TablesOfColumn(db);
        return db.PermitSegments.AsNoTracking().Where(s => s.HeaderFieldDefId != null)
            .Concat(db.PermitSegments.AsNoTracking().Where(s =>
                s.HeaderFieldDefId == null
                && db.TableInstances.Any(ti =>
                    ti.DocumentId == s.DocumentId && ti.SheetCopyId == s.SheetCopyId
                    && tables.Any(t => t.ColumnDefId == s.ColumnDefId && t.TableDefId == ti.TableDefId)
                    && db.TableRows.Any(r =>
                        r.PeriodKeyValue == ti.PeriodKeyValue && r.TableInstanceId == ti.Id
                        && r.RowKeyValue == s.RowKey && !r.IsDeleted)
                    && db.Periods.Any(p =>
                        p.PeriodKeyValue == ti.PeriodKeyValue
                        && db.Documents.Any(d => d.Id == s.DocumentId && d.ProjectId == p.ProjectId)
                        && s.ValidFrom <= p.PeriodEnd
                        && !db.PermitSegments.Any(n =>
                            n.DocumentId == s.DocumentId && n.HeaderFieldDefId == s.HeaderFieldDefId
                            && n.TableDefId == s.TableDefId && n.SheetCopyId == s.SheetCopyId
                            && n.RowKey == s.RowKey && n.ColumnDefId == s.ColumnDefId
                            && n.ValidFrom > s.ValidFrom && n.ValidFrom <= p.PeriodStart)))));
    }

    /// <summary>
    /// Сегменти, чия ціль жива САМЕ в періоді <paramref name="periodKey"/>: поле шапки або рядок, невидалений у цьому
    /// періоді (як комірки під фільтром періоду). Рядок, видалений лише в цьому періоді, але живий в іншому, тут не рахується;
    /// без фільтра періоду — <see cref="LiveSegments"/> («бодай в одному періоді»).
    /// </summary>
    public static IQueryable<PermitSegment> LiveSegmentsIn(EcrDbContext db, int periodKey)
    {
        var tables = TablesOfColumn(db);
        return db.PermitSegments.AsNoTracking().Where(s => s.HeaderFieldDefId != null)
            .Concat(db.PermitSegments.AsNoTracking().Where(s =>
                s.HeaderFieldDefId == null
                && db.TableInstances.Any(ti =>
                    ti.PeriodKeyValue == periodKey
                    && ti.DocumentId == s.DocumentId && ti.SheetCopyId == s.SheetCopyId
                    && tables.Any(t => t.ColumnDefId == s.ColumnDefId && t.TableDefId == ti.TableDefId)
                    && db.TableRows.Any(r =>
                        r.PeriodKeyValue == ti.PeriodKeyValue && r.TableInstanceId == ti.Id
                        && r.RowKeyValue == s.RowKey && !r.IsDeleted))));
    }

    /// <summary>Частини поділених місяців, чий рядок у цьому місяці не видалено.</summary>
    /// <remarks>A split window opened in a later month writes the parts of an older one with the ids of its own version.</remarks>
    public static IQueryable<CellPermitPart> LiveParts(EcrDbContext db)
    {
        var tables = TablesOfColumn(db);
        return db.CellPermitParts.AsNoTracking().Where(p =>
            db.TableInstances.Any(ti =>
                ti.PeriodKeyValue == p.PeriodKeyValue && ti.DocumentId == p.DocumentId && ti.SheetCopyId == p.SheetCopyId
                && tables.Any(t => t.ColumnDefId == p.ColumnDefId && t.TableDefId == ti.TableDefId)
                && db.TableRows.Any(r =>
                    r.PeriodKeyValue == ti.PeriodKeyValue && r.TableInstanceId == ti.Id
                    && r.RowKeyValue == p.RowKey && !r.IsDeleted)));
    }

    /// <summary>A pair of <see cref="TablesOfColumn"/>.</summary>
    internal sealed class ColumnTable
    {
        /// <summary>The column a segment or a part has.</summary>
        public int ColumnDefId { get; init; }

        /// <summary>The table with this column in one of the template versions.</summary>
        public int TableDefId { get; init; }
    }
}
