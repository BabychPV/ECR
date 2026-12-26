using Ecr.Application.Calculations;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Позначка «перераховано після подання»: ОДНЕ правило на картку документа (<c>sheets[].recalculatedAfterSubmission</c>)
/// і на чергу «До погодження» (✎ B79, Q13).
/// </summary>
/// <remarks>
/// <para>
/// Правило: рядок стану аркуша (аркуш × копія × період) ПОДАНИЙ, і в журналі змін є запис
/// <c>SheetRecalc / RecalculatedAfterSubmission</c> з кореляцією саме цього аркуша, копії й періоду
/// (<see cref="RecalculationSkips.AuditCorrelation"/>), ПІЗНІШИЙ за останнє подання (<c>SubmittedAt</c>). Окремого
/// стовпця немає навмисно: повторне подання зсуває <c>SubmittedAt</c> (позначка зникає сама), затвердження знімає стан
/// <c>Submitted</c>.
/// </para>
/// <para>
/// ⚠ Умова — один фрагмент SQL (<see cref="Rule"/>) на обидва запити: картка питає за документом і періодом, черга —
/// за набором Id станів сторінки (один запит на сторінку, не на рядок). Копія аркуша — свій рядок стану й своя
/// кореляція (<c>…:{аркуш}#{копія}:{період}</c>).
/// </para>
/// </remarks>
internal static class RecalculatedAfterSubmissionMark
{
    /// <summary>Умова позначки над рядком <c>wf.ApprovalState a</c>; параметри — <see cref="Parameters"/>.</summary>
    private const string Rule = """
        a.Status = 1 AND a.SubmittedAt IS NOT NULL
        AND EXISTS (SELECT 1
                      FROM aud.StructureChange c
                     WHERE c.EntityType = @entityType AND c.Operation = @operation
                       AND c.ChangedAt > a.SubmittedAt
                       AND c.CorrelationId = CONCAT(@prefix, CAST(a.DocumentId AS nvarchar(20)), N':',
                           CAST(a.SheetDefId AS nvarchar(12)),
                           CASE WHEN a.SheetCopyId IS NULL THEN N''
                                ELSE CONCAT(@separator, CAST(a.SheetCopyId AS nvarchar(20))) END,
                           N':', CAST(a.PeriodKey AS nvarchar(12))))
        """;

    /// <summary>Запит картки документа: ключі стану позначених аркушів документа за період.</summary>
    private const string StateKeysSql = """
        SELECT CASE WHEN a.SheetCopyId IS NULL THEN sd.Code
                    ELSE CONCAT(sd.Code, @separator, CAST(a.SheetCopyId AS nvarchar(20))) END AS Value
          FROM wf.ApprovalState a
          JOIN cfg.SheetDef sd ON sd.Id = a.SheetDefId
         WHERE a.DocumentId = @documentId AND a.PeriodKey = @periodKey
           AND
        """ + " " + Rule;

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 4): ключі стану аркушів документа за період із
    /// позначкою «перераховано після закриття вводу» — запис журналу <c>SheetRecalc / RecalculatedAfterInputClosed</c>
    /// цього аркуша (копії) й періоду, а аркуш НЕ поданий і НЕ затверджений (у поданого своя позначка, затверджений не
    /// перераховується); якщо аркуш колись подавали — запис пізніший за останнє подання (повторне подання знімає позначку:
    /// той, хто подав, числа бачив).
    /// </summary>
    /// <remarks>
    /// Чернетка може не мати рядка <c>wf.ApprovalState</c>, тож запит іде від журналу: пошук за індексом
    /// <c>IX_StructureChange_Recalc</c> (<c>EntityType, Operation, CorrelationId</c>-префікс документа). Аркуш і копія — з
    /// кореляції <c>sheet-recalc:{документ}:{аркуш}[#{копія}]:{період}</c> (<c>RecalculationSkips.AuditCorrelation</c>).
    /// </remarks>
    // Of all months of the year of the card, one row a sheet (copy) and month. Several entries after the last submission: a changed number of the
    // month itself outweighs a changed total of the year; the cause is named only when it is the same in all of them.
    // First which sheets and months may carry a mark, from the index of the journal and the states alone, and only then the text of their entries: kept
    // in a table, because as one statement the server looks up the text of every entry before it asks for the state of the sheet. The newest entry is read
    // first, a number of the month there ends the question. The moments bound the second look: without them each mark is sought in every month of the journal.
    // Grouped by the code of the sheet at the end: after a move to another template version the older entries name another sheet of the same code.
    private const string InputClosedMarksSql = """
        DECLARE @marked TABLE (CorrelationId nvarchar(64) NOT NULL PRIMARY KEY, Sheet int NOT NULL, Copy nvarchar(20) NULL, PeriodKey int NOT NULL,
                               FirstAt datetime2(3) NOT NULL, LastAt datetime2(3) NOT NULL, SubmittedAt datetime2(3) NULL);
        INSERT INTO @marked (CorrelationId, Sheet, Copy, PeriodKey, FirstAt, LastAt, SubmittedAt)
        SELECT g.CorrelationId, k.Sheet, x.Copy, p.PeriodKey, g.FirstAt, g.LastAt, s.SubmittedAt
          FROM (SELECT c.CorrelationId, MIN(c.ChangedAt) AS FirstAt, MAX(c.ChangedAt) AS LastAt
                  FROM aud.StructureChange c
                 WHERE c.EntityType = @entityType AND c.Operation = @operation
                   AND c.CorrelationId LIKE @head + N'%' AND c.CorrelationId LIKE N'%:' + @year + N'[01][0-9]'
                 GROUP BY c.CorrelationId) g
         CROSS APPLY (SELECT TRY_CAST(RIGHT(g.CorrelationId, 6) AS int) AS PeriodKey,
                             SUBSTRING(g.CorrelationId, LEN(@head) + 1, CASE WHEN LEN(g.CorrelationId) > LEN(@head) + 7 THEN LEN(g.CorrelationId) - LEN(@head) - 7 ELSE 0 END) AS Mid) p
         CROSS APPLY (SELECT CASE WHEN CHARINDEX(@separator, p.Mid) > 0 THEN SUBSTRING(p.Mid, CHARINDEX(@separator, p.Mid) + 1, 20) END AS Copy) x
         CROSS APPLY (SELECT TRY_CAST(LEFT(p.Mid, CHARINDEX(@separator, p.Mid + @separator) - 1) AS int) AS Sheet) k
          LEFT HASH JOIN wf.ApprovalState a
                 ON a.DocumentId = @documentId AND a.PeriodKey = p.PeriodKey AND a.SheetDefId = k.Sheet
                AND ((a.SheetCopyId IS NULL AND x.Copy IS NULL) OR CAST(a.SheetCopyId AS nvarchar(20)) = x.Copy)
         OUTER APPLY (SELECT TOP (1) t.SubmittedAt FROM wf.ApprovalState t WHERE t.Id = a.Id AND a.Status NOT IN (1, 2)) s
         WHERE k.Sheet IS NOT NULL
           AND (a.Id IS NULL OR (a.Status NOT IN (1, 2) AND (s.SubmittedAt IS NULL OR g.LastAt > s.SubmittedAt)));

        SELECT g.Code, g.PeriodKey,
               CASE g.Weight WHEN 3 THEN N'month' WHEN 1 THEN N'yearTotal' END AS Kind,
               CASE WHEN g.Weight = 1 AND g.Causes = g.Entries AND g.FirstCause = g.LastCause THEN g.FirstCause END AS CausePeriodKey
          FROM (SELECT v.Code, m.PeriodKey, MAX(CASE WHEN n.OfMonth = 1 THEN 3 ELSE r.Weight END) AS Weight, SUM(r.Entries) AS Entries, SUM(r.Causes) AS Causes,
                       MIN(r.FirstCause) AS FirstCause, MAX(r.LastCause) AS LastCause
                  FROM @marked m
                  JOIN cfg.SheetDef sd ON sd.Id = m.Sheet
                 CROSS APPLY (SELECT CASE WHEN m.Copy IS NULL THEN sd.Code ELSE CONCAT(sd.Code, @separator, m.Copy) END AS Code) v
                 OUTER APPLY (SELECT TOP (1) 1 AS OfMonth
                                FROM aud.StructureChange c
                               WHERE c.EntityType = @entityType AND c.Operation = @operation AND c.CorrelationId = m.CorrelationId AND c.ChangedAt = m.LastAt
                                 AND JSON_VALUE(c.NewJson, '$.kind') = N'month') n
                 OUTER APPLY (SELECT MAX(e.Weight) AS Weight, COUNT(*) AS Entries, COUNT(e.Cause) AS Causes, MIN(e.Cause) AS FirstCause, MAX(e.Cause) AS LastCause
                                FROM (SELECT CASE JSON_VALUE(c.NewJson, '$.kind') WHEN N'month' THEN 3 WHEN N'yearTotal' THEN 1 ELSE 2 END AS Weight,
                                             TRY_CAST(JSON_VALUE(c.NewJson, '$.causePeriodKey') AS int) AS Cause
                                        FROM aud.StructureChange c
                                       WHERE n.OfMonth IS NULL
                                         AND c.EntityType = @entityType AND c.Operation = @operation AND c.CorrelationId = m.CorrelationId
                                         AND c.ChangedAt BETWEEN m.FirstAt AND m.LastAt AND (m.SubmittedAt IS NULL OR c.ChangedAt > m.SubmittedAt)) e) r
                 GROUP BY v.Code, m.PeriodKey) g
        """;

    /// <summary>Запит черги: позначені рядки стану серед наведених Id (JSON-масив у <c>@ids</c>).</summary>
    private const string StateIdsSql = """
        SELECT a.Id AS Value
          FROM wf.ApprovalState a
         WHERE a.Id IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON(@ids) j)
           AND
        """ + " " + Rule;

    /// <summary>
    /// Ключі стану («КОД» оригіналу, «КОД#sheetCopyId» копії) поданих аркушів документа за період, що мають позначку.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<List<string>> SheetStateKeysAsync(
        EcrDbContext db, long documentId, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        return await db.Database
            .SqlQueryRaw<string>(
                StateKeysSql,
                [.. Parameters(), new SqlParameter("@documentId", documentId), new SqlParameter("@periodKey", periodKey)])
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ recalc-window: marks "recalculated after input closed" of the sheets of a document in all months of a year
    /// (<see cref="InputClosedMarksSql"/>): state key (<c>CODE</c> or <c>CODE#sheetCopyId</c>), month, what changed.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year of the card.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<List<InputClosedMarkRow>> InputClosedMarksAsync(
        EcrDbContext db, long documentId, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var invariant = System.Globalization.CultureInfo.InvariantCulture;

        var rows = await db.Database
            .SqlQueryRaw<InputClosedMarkRow>(
                InputClosedMarksSql,
                new SqlParameter("@entityType", RecalculationSkips.AuditEntityType),
                new SqlParameter("@operation", RecalculationSkips.AuditRecalculatedAfterInputClosed),
                new SqlParameter("@separator", SheetCopyNaming.StateKeySeparator.ToString()),
                new SqlParameter("@head", string.Create(invariant, $"{RecalculationSkips.AuditCorrelationPrefix}{documentId}:")),
                new SqlParameter("@year", year.ToString(invariant)),
                new SqlParameter("@documentId", documentId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.OrderBy(r => r.Code, StringComparer.Ordinal).ThenBy(r => r.PeriodKey)];
    }

    /// <summary>One mark of <see cref="InputClosedMarksAsync"/>.</summary>
    /// <param name="Code">State key of the sheet.</param>
    /// <param name="PeriodKey">Closed month.</param>
    /// <param name="Kind">What changed; <c>null</c>: an entry without the kind.</param>
    /// <param name="CausePeriodKey">The month that moved the total of the year.</param>
    public sealed record InputClosedMarkRow(string Code, int PeriodKey, string? Kind, int? CausePeriodKey);

    /// <summary>Які з наведених рядків стану (<c>wf.ApprovalState.Id</c>) мають позначку — одним запитом на набір.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="stateIds">Id станів (сторінка черги «До погодження»).</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<HashSet<long>> StateIdsAsync(
        EcrDbContext db, IReadOnlyCollection<long> stateIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(stateIds);

        // Порожній набір сюди не доходить (обробник черги для порожньої сторінки не питає); якщо дійде — запит
        // просто нічого не поверне (`OPENJSON('[]')`).
        var marked = await db.Database
            .SqlQueryRaw<long>(
                StateIdsSql,
                [.. Parameters(), new SqlParameter("@ids", System.Text.Json.JsonSerializer.Serialize(stateIds))])
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. marked];
    }

    /// <summary>Параметри <see cref="Rule"/> — щоразу нові (параметр не можна вжити у двох командах).</summary>
    private static object[] Parameters() =>
    [
        new SqlParameter("@entityType", RecalculationSkips.AuditEntityType),
        new SqlParameter("@operation", RecalculationSkips.AuditRecalculatedAfterSubmission),
        new SqlParameter("@prefix", RecalculationSkips.AuditCorrelationPrefix),
        new SqlParameter("@separator", SheetCopyNaming.StateKeySeparator.ToString()),
    ];
}
