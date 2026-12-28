using System.Runtime.CompilerServices;
using System.Text.Json;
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
    /// The pairs "column, table that holds it in some template version" for the columns in the permit history of the entries, as JSON for
    /// <see cref="LiveSegments"/>, <see cref="LiveSegmentsIn"/>, <see cref="LiveParts"/> and <see cref="ArchivedEntryUsage"/>.
    /// </summary>
    /// <remarks>
    /// After a move "from a month" the segments have the ids of the current version, while the instances of older months, live or
    /// archived, keep the old one: comparing the table ids lost those months. The rule is the one of <see cref="ColumnPathMapper"/>: the same
    /// sheet, table and column codes in the versions of the template, and the columns a move renamed (<c>cfg.ColumnRename</c>). A column
    /// belongs to its own table even when removed; in another version only what is not removed counts. A rename is not asked for its
    /// project: the callers compare the pairs with the instances of one document.
    /// <para>
    /// ⛔ One command before the question, not joins inside it: the codes have no index of their own, and inside a question the
    /// server read the whole catalog, or worse, for each segment (30 seconds for one document).
    /// </para>
    /// </remarks>
    public static Task<string> TablesOfEntriesAsync(EcrDbContext db, IReadOnlyCollection<long> entryIds, CancellationToken ct)
        => PairsAsync(
            db,
            """
            SELECT s.ColumnDefId FROM doc.PermitSegment AS s
             WHERE s.ColumnDefId IS NOT NULL AND s.RegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({0}) AS j)
             UNION
            SELECT p.ColumnDefId FROM doc.CellPermitPart AS p
             WHERE p.RegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({0}) AS j)
             UNION
            SELECT a.ColumnDefId FROM arc.CellPermitPart AS a
             WHERE a.RegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({0}) AS j)
            """,
            entryIds, ct);

    /// <summary>The ids of a table in every template version: the tables that hold one of its columns.</summary>
    public static async Task<IReadOnlyList<int>> VersionsOfTableAsync(EcrDbContext db, int tableDefId, CancellationToken ct)
        => [.. JsonSerializer.Deserialize<List<ColumnTable>>(await PairsAsync(
                db, "SELECT c.Id FROM cfg.ColumnDef AS c WHERE c.TableDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({0}) AS j)",
                [tableDefId], ct).ConfigureAwait(false))!
            .Select(p => p.TableDefId).Distinct()];

    private const string LaterNames = """

                         UNION ALL
                        SELECT l.SourceId, rn.ToColumnDefId, 0
                          FROM @linked AS l
                          JOIN cfg.ColumnRename AS rn ON rn.FromColumnDefId = l.Id
                         WHERE l.Step = @step
        """;

    /// <summary>
    /// T-SQL that fills <c>@linked (SourceId, Id, Step, ByCode)</c>: a column (<c>SourceId</c>) and what it is in the versions of its template,
    /// itself included. Removed columns are there too: who asks decides about them. A column found by its code is not asked for the same code again
    /// (<c>ByCode</c>): it came with all of them, and with fifty versions that would be fifty times the same answer.
    /// </summary>
    /// <param name="columns">A question for the ids of the columns.</param>
    /// <param name="renamedLater">
    /// Also what the columns were renamed to later. The history of permits has the ids of the newest version, so older names are enough for it; a
    /// cell of an older month has the older ones.
    /// </param>
    internal static string LinkedColumns(string columns, bool renamedLater = false)
        => $"""
            DECLARE @linked TABLE (SourceId int NOT NULL, Id int NOT NULL, Step int NOT NULL, ByCode bit NOT NULL, PRIMARY KEY (SourceId, Id));
            INSERT @linked (SourceId, Id, Step, ByCode) SELECT c.Id, c.Id, 0, 0 FROM ({columns}) AS c(Id);
            DECLARE @added int = @@ROWCOUNT, @step int = 0;
            WHILE @added > 0
            BEGIN
                INSERT @linked (SourceId, Id, Step, ByCode)
                SELECT x.SourceId, x.Id, @step + 1, MAX(x.ByCode)
                  FROM (SELECT l.SourceId, c2.Id, 1 AS ByCode
                          FROM @linked AS l
                          JOIN cfg.ColumnDef AS c ON c.Id = l.Id
                          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                          JOIN cfg.TemplateVersion AS v2 ON v2.TemplateId = v.TemplateId
                          JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = v2.Id AND s2.Code = s.Code
                          JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
                          JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id AND c2.Code = c.Code
                         WHERE l.Step = @step AND l.ByCode = 0
                         UNION ALL
                        SELECT l.SourceId, rn.FromColumnDefId, 0
                          FROM @linked AS l
                          JOIN cfg.ColumnRename AS rn ON rn.ToColumnDefId = l.Id
                         WHERE l.Step = @step{(renamedLater ? LaterNames : string.Empty)}) AS x
                 WHERE NOT EXISTS (SELECT 1 FROM @linked AS k WHERE k.SourceId = x.SourceId AND k.Id = x.Id)
                 GROUP BY x.SourceId, x.Id;
                SELECT @added = @@ROWCOUNT, @step += 1;
            END;
            """;

    /// <summary>
    /// The columns step by step: the same codes in the other versions, then what they were renamed from, until nothing new is found.
    /// <paramref name="columns"/> is the question for the ids of the columns, {0} in it is <paramref name="ids"/> as JSON.
    /// </summary>
    private static async Task<string> PairsAsync(EcrDbContext db, string columns, IReadOnlyCollection<long> ids, CancellationToken ct)
        => JsonSerializer.Serialize(await db.Database
            .SqlQuery<ColumnTable>(FormattableStringFactory.Create(
                $"""
                {LinkedColumns(columns)}
                SELECT DISTINCT l.SourceId AS ColumnDefId, c.TableDefId
                  FROM @linked AS l
                  JOIN cfg.ColumnDef AS c ON c.Id = l.Id
                  JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                  JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                 WHERE l.Id = l.SourceId OR (c.IsDeleted = 0 AND t.IsDeleted = 0 AND s.IsDeleted = 0);
                """,
                JsonSerializer.Serialize(ids)))
            .ToListAsync(ct).ConfigureAwait(false));

    /// <summary>The pairs of <see cref="TablesOfEntriesAsync"/> as a table.</summary>
    public static IQueryable<ColumnTable> Pairs(EcrDbContext db, string tables)
        => db.Database.SqlQuery<ColumnTable>(
            $"SELECT j.ColumnDefId, j.TableDefId FROM OPENJSON({tables}) WITH (ColumnDefId int, TableDefId int) AS j");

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
    public static IQueryable<PermitSegment> LiveSegments(EcrDbContext db, string tables)
    {
        var pairs = Pairs(db, tables);
        return db.PermitSegments.AsNoTracking().Where(s => s.HeaderFieldDefId != null)
            .Concat(db.PermitSegments.AsNoTracking().Where(s =>
                s.HeaderFieldDefId == null
                && db.TableInstances.Any(ti =>
                    ti.DocumentId == s.DocumentId && ti.SheetCopyId == s.SheetCopyId
                    && pairs.Any(t => t.ColumnDefId == s.ColumnDefId && t.TableDefId == ti.TableDefId)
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
    public static IQueryable<PermitSegment> LiveSegmentsIn(EcrDbContext db, string tables, int periodKey)
    {
        var pairs = Pairs(db, tables);
        return db.PermitSegments.AsNoTracking().Where(s => s.HeaderFieldDefId != null)
            .Concat(db.PermitSegments.AsNoTracking().Where(s =>
                s.HeaderFieldDefId == null
                && db.TableInstances.Any(ti =>
                    ti.PeriodKeyValue == periodKey
                    && ti.DocumentId == s.DocumentId && ti.SheetCopyId == s.SheetCopyId
                    && pairs.Any(t => t.ColumnDefId == s.ColumnDefId && t.TableDefId == ti.TableDefId)
                    && db.TableRows.Any(r =>
                        r.PeriodKeyValue == ti.PeriodKeyValue && r.TableInstanceId == ti.Id
                        && r.RowKeyValue == s.RowKey && !r.IsDeleted))));
    }

    /// <summary>Частини поділених місяців, чий рядок у цьому місяці не видалено.</summary>
    /// <remarks>A split window opened in a later month writes the parts of an older one with the ids of its own version.</remarks>
    public static IQueryable<CellPermitPart> LiveParts(EcrDbContext db, string tables)
    {
        var pairs = Pairs(db, tables);
        return db.CellPermitParts.AsNoTracking().Where(p =>
            db.TableInstances.Any(ti =>
                ti.PeriodKeyValue == p.PeriodKeyValue && ti.DocumentId == p.DocumentId && ti.SheetCopyId == p.SheetCopyId
                && pairs.Any(t => t.ColumnDefId == p.ColumnDefId && t.TableDefId == ti.TableDefId)
                && db.TableRows.Any(r =>
                    r.PeriodKeyValue == ti.PeriodKeyValue && r.TableInstanceId == ti.Id
                    && r.RowKeyValue == p.RowKey && !r.IsDeleted)));
    }

    /// <summary>A column of the permit history and a table that holds it in one of the template versions.</summary>
    internal sealed record ColumnTable(int ColumnDefId, int TableDefId);
}
