using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IDocumentDeletionStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⛔ Жоден зовнішній ключ на <c>doc.Document</c> не має <c>ON DELETE CASCADE</c>
/// (усі <c>NO_ACTION</c>), тож видалення — явне, від листя до кореня. <c>aud.CellChange</c>
/// НЕ чіпається: це журнал, і сам факт видалення лягає поруч у <c>aud.SecurityEvent</c>.
/// </remarks>
public sealed class DocumentDeletionStore(EcrDbContext db, IDependencyGraphProvider? dependencyGraph = null) : IDocumentDeletionStore
{
    /// <inheritdoc />
    public async Task<DocumentWorkflowFacts> LockWorkflowFactsAsync(long documentId, CancellationToken ct)
    {
        // HOLDLOCK — блокування діапазону: паралельний Submit не вставить новий стан
        // цього документа, доки транзакція видалення не завершиться.
        var states = await db.ApprovalStates
            .FromSql($"SELECT * FROM wf.ApprovalState WITH (UPDLOCK, HOLDLOCK) WHERE DocumentId = {documentId}")
            .AsNoTracking()
            .Where(s => s.DocumentId == documentId)
            .OrderBy(s => s.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var hasHistory =
            await db.ApprovalEvents.AnyAsync(e => e.DocumentId == documentId, ct).ConfigureAwait(false)
            || await db.SubmissionSnapshots.AnyAsync(s => s.DocumentId == documentId, ct).ConfigureAwait(false);

        return new DocumentWorkflowFacts(states, hasHistory);
    }

    /// <inheritdoc />
    public Task<DocumentFreezeFacts> LockFreezeFactsAsync(long documentId, CancellationToken ct)
        => LockFreezeFactsCoreAsync(documentId, humanOnly: false, ct);

    /// <inheritdoc />
    public Task<DocumentFreezeFacts> LockHumanFreezeFactsAsync(long documentId, CancellationToken ct)
        => LockFreezeFactsCoreAsync(documentId, humanOnly: true, ct);

    /// <summary>
    /// Походження «людських» правок (той самий перелік, що <see cref="CellChangeOrigins.HumanOriginsSql"/>) і перенесене міграцією
    /// року: теж дані людей. Параметр запиту (JSON), не текст SQL.
    /// </summary>
    private static readonly string HumanDataOriginsJson = System.Text.Json.JsonSerializer.Serialize(
        CellChangeOrigins.HumanOriginsSql
            .Replace("N'", string.Empty, StringComparison.Ordinal)
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Append("Migration"));

    /// <inheritdoc />
    /// <remarks>Журнал правок документа: чинний ∪ обидва архіви (архівна правка — теж дані).</remarks>
    public async Task<DocumentLostData> FindLostDataAsync(long documentId, int exceptUserId, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<LostRow>($"""
                SELECT x.ChangedByUserId AS UserId, MAX(u.DisplayName) AS DisplayName, sd.Code AS SheetCode, td.Code AS TableCode,
                       x.PeriodKey, COUNT_BIG(*) AS Edits
                FROM (SELECT c.PeriodKey, c.TableRowId, c.ChangedByUserId, c.Origin FROM aud.CellChange c WHERE c.DocumentId = {documentId}
                      UNION ALL
                      SELECT c.PeriodKey, c.TableRowId, c.ChangedByUserId, c.Origin FROM arc.CellChange c WHERE c.DocumentId = {documentId}
                      UNION ALL
                      SELECT c.PeriodKey, c.TableRowId, c.ChangedByUserId, c.Origin FROM arc.AuditCellChange c WHERE c.DocumentId = {documentId}) x
                LEFT JOIN sec.[User] u ON u.Id = x.ChangedByUserId
                LEFT JOIN doc.TableRow r ON r.PeriodKey = x.PeriodKey AND r.Id = x.TableRowId
                LEFT JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                LEFT JOIN cfg.TableDef td ON td.Id = i.TableDefId
                LEFT JOIN cfg.SheetDef sd ON sd.Id = td.SheetDefId
                WHERE x.ChangedByUserId <> {exceptUserId}
                  AND x.Origin IN (SELECT o.value COLLATE DATABASE_DEFAULT FROM OPENJSON({HumanDataOriginsJson}) o)
                GROUP BY x.ChangedByUserId, sd.Code, td.Code, x.PeriodKey
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return DocumentLostData.None;
        }

        var ordered = rows
            .OrderBy(r => r.UserId).ThenBy(r => r.PeriodKey)
            .ThenBy(r => r.SheetCode, StringComparer.Ordinal).ThenBy(r => r.TableCode, StringComparer.Ordinal)
            .Select(r => new DocumentLostDataRow(r.UserId, r.DisplayName, r.SheetCode, r.TableCode, r.PeriodKey, r.Edits))
            .ToList();
        return new DocumentLostData(rows.Sum(r => r.Edits), ordered, Truncated: false);
    }

    private sealed record LostRow(
        int UserId, string? DisplayName, string? SheetCode, string? TableCode, int PeriodKey, long Edits);

    /// <summary>Походження, що пише система без рішення людини при створенні/перерахунку документа.</summary>
    private static readonly string[] AutomaticOrigins =
        [CellChangeOrigins.Recalculation, CellChangeOrigins.CalcError, CellChangeOrigins.CalcErrorResolved, CellChangeOrigins.Permit];

    /// <summary>Є коментарі чи передачі редагування — введене людьми, окрім комірок.</summary>
    private async Task<bool> HasCollaborationAsync(long documentId, CancellationToken ct)
    {
        // «Крім власника»: його власні коментарі й передачі самому собі не рахуються. Власника немає (NULL) — рахується все.
        var owner = await db.Documents.AsNoTracking().Where(d => d.Id == documentId)
            .Select(d => (int?)d.CreatedByUserId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return await db.TableDiscussionMessages.AnyAsync(
                   m => m.DocumentId == documentId && (owner == null || m.AuthorUserId != owner), ct).ConfigureAwait(false)
               || await db.EditAssignmentRecipients.AnyAsync(
                   r => (owner == null || r.UserId != owner)
                        && db.EditAssignments.Any(a => a.Id == r.AssignmentId && a.DocumentId == documentId),
                   ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Період Legacy містить ЛИШЕ автоматичні значення: журнал не порожній і складається тільки з
    /// <see cref="AutomaticOrigins"/>, немає значень PI за вікном рядка й немає неперерахункових непорожніх комірок.
    /// Немає журналу чи є інше походження — невідомо, тож «дані» (fail closed).
    /// </summary>
    private async Task<bool> IsAutomaticOnlyAsync(
        long documentId, int key, IQueryable<Ecr.Domain.Entities.Documents.TableInstance> instances, CancellationToken ct)
    {
        if (await HasWindowValuesAsync(documentId, key, ct).ConfigureAwait(false))
        {
            return false;
        }

        var manualCell = await db.CellValues.AnyAsync(
            c => c.PeriodKeyValue == key && !c.IsCalculated && !c.IsEmpty && db.TableRows.Any(
                r => r.PeriodKeyValue == key && r.Id == c.TableRowId && instances.Any(i => i.Id == r.TableInstanceId)),
            ct).ConfigureAwait(false);
        if (manualCell)
        {
            return false;
        }

        var automaticJson = System.Text.Json.JsonSerializer.Serialize(AutomaticOrigins);
        var stats = await db.Database.SqlQuery<JournalStats>($"""
            SELECT COUNT_BIG(*) AS Total,
                   COUNT_BIG(CASE WHEN a.value IS NULL THEN 1 END) AS Other
            FROM (SELECT c.Origin FROM aud.CellChange c WHERE c.DocumentId = {documentId} AND c.PeriodKey = {key}
                  UNION ALL
                  SELECT c.Origin FROM arc.CellChange c WHERE c.DocumentId = {documentId} AND c.PeriodKey = {key}
                  UNION ALL
                  SELECT c.Origin FROM arc.AuditCellChange c WHERE c.DocumentId = {documentId} AND c.PeriodKey = {key}) x
            LEFT JOIN OPENJSON({automaticJson}) a ON a.value = x.Origin COLLATE DATABASE_DEFAULT
            """).ToListAsync(ct).ConfigureAwait(false);
        var s = stats.Single();
        return s.Total > 0 && s.Other == 0;
    }

    private sealed record JournalStats(long Total, long Other);

    /// <summary>Whether a table of the document has values of row windows in the month, those that are no longer current too.</summary>
    /// <remarks>
    /// Each table is asked for its first value: IX_RowWindowValue_Instance answers with one seek. "Any value whose table is one of the document"
    /// lets the server walk the values of all documents until it meets one, and there may be none.
    /// </remarks>
    private async Task<bool> HasWindowValuesAsync(long documentId, int key, CancellationToken ct)
        => (await db.Database.SqlQuery<int>($"""
            SELECT TOP (1) 1 AS Value
            FROM   doc.TableInstance i
            WHERE  i.PeriodKey = {key} AND i.DocumentId = {documentId}
              AND  (SELECT TOP (1) v.Id FROM ext.RowWindowValue v WHERE v.PeriodKey = i.PeriodKey AND v.TableInstanceId = i.Id) IS NOT NULL
            """).ToListAsync(ct).ConfigureAwait(false)).Count > 0;

    private async Task<DocumentFreezeFacts> LockFreezeFactsCoreAsync(long documentId, bool humanOnly, CancellationToken ct)
    {
        if (!await db.Documents.AnyAsync(d => d.Id == documentId, ct).ConfigureAwait(false))
        {
            // Документа вже немає: видалення далі все одно нічого не знайде.
            return new DocumentFreezeFacts(Domain.Enums.ProjectStatus.Draft, false, []);
        }

        // ⚠ «Дані» — комірки й значення PI за вікном рядка, а не сам екземпляр таблиці: екземпляр
        // із фіксованими рядками з'являється вже від перегляду періоду (`RowStore`), і порожня
        // структура закритого періоду видалення не блокує. По одному ключу — рівність за
        // `PeriodKey` дає відсічку партицій (той самий прийом, що в `DeleteAsync`).
        // ✎ P-1129-ACCESS (3c, AC-5): режим власника — лише людські дані; Legacy — рівно попередні запити.
        var keysWithData = new HashSet<int>();
        if (humanOnly)
        {
            keysWithData.UnionWith(await db.Database
                .SqlQuery<int>($"""
                    SELECT x.PeriodKey AS Value FROM aud.CellChange x WHERE x.DocumentId = {documentId}
                       AND x.Origin IN (SELECT o.value COLLATE DATABASE_DEFAULT FROM OPENJSON({HumanDataOriginsJson}) o)
                    UNION
                    SELECT x.PeriodKey FROM arc.CellChange x WHERE x.DocumentId = {documentId}
                       AND x.Origin IN (SELECT o.value COLLATE DATABASE_DEFAULT FROM OPENJSON({HumanDataOriginsJson}) o)
                    UNION
                    SELECT x.PeriodKey FROM arc.AuditCellChange x WHERE x.DocumentId = {documentId}
                       AND x.Origin IN (SELECT o.value COLLATE DATABASE_DEFAULT FROM OPENJSON({HumanDataOriginsJson}) o)
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        var allInstanceKeys = await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == documentId)
            .Select(i => i.PeriodKeyValue)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ✎ AC-5 (access-delete-empty): коментарі й передачі (будь-яка, окрім самого документа) — теж введене; вони не
        // прив'язані до одного періоду, тож за їх наявності дані є в КОЖНОМУ періоді документа (закритий — блокує).
        // Прикріплень у моделі немає. Не певні — блокуємо (fail closed).
        if (await HasCollaborationAsync(documentId, ct).ConfigureAwait(false))
        {
            keysWithData.UnionWith(allInstanceKeys);
        }

        foreach (var key in humanOnly ? Array.Empty<int>() : allInstanceKeys.Order().ToArray())
        {
            var instances = db.TableInstances.Where(i => i.PeriodKeyValue == key && i.DocumentId == documentId);

            var hasData =
                await db.CellValues.AnyAsync(
                    c => c.PeriodKeyValue == key && db.TableRows.Any(
                        r => r.PeriodKeyValue == key && r.Id == c.TableRowId
                             && instances.Any(i => i.Id == r.TableInstanceId)),
                    ct).ConfigureAwait(false)
                || await HasWindowValuesAsync(documentId, key, ct).ConfigureAwait(false);

            // ✎ AC-5 (Legacy): значення, створені автоматично (перерахунок/дозвіл), «введеними даними» не є.
            if (hasData && await IsAutomaticOnlyAsync(documentId, key, instances, ct).ConfigureAwait(false))
            {
                hasData = false;
            }

            if (hasData)
            {
                keysWithData.Add(key);
            }
        }

        // ⚠ UPDLOCK — як `WorkflowStore.LockPeriodAsync`: паралельний `PeriodStateJob` не закриє
        // період між перевіркою й видаленням. Блокуються періоди проєкту документа (одиниці-десятки
        // рядків, ROWLOCK); видалення чернетки — рідка дія.
        var periods = await db.Periods
            .FromSql($"""
                SELECT p.* FROM doc.Period AS p WITH (UPDLOCK, ROWLOCK)
                JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                WHERE d.Id = {documentId}
                """)
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // F328: the state of the project is asked last. The archiving holds the periods and then writes the project; in the other order the
        // two would wait for each other, and an answer from before the lock would let the document go from a year archived meanwhile.
        _ = await ArchivedProjectLock.IsArchivedAsync(db, documentId, ct).ConfigureAwait(false);
        var project = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Join(db.Projects, d => d.ProjectId, p => p.Id, (d, p) => new { p.Status, p.IsArchiving })
            .FirstAsync(ct)
            .ConfigureAwait(false);

        return new DocumentFreezeFacts(
            project.Status,
            project.IsArchiving,
            [.. periods.Where(p => keysWithData.Contains(p.PeriodKeyValue)).OrderBy(p => p.PeriodKeyValue)]);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Шаблони документа — за його екземплярами (як у хуку джерела, <c>SourceDocumentChangeHook</c>); не джерело — один
    /// запит шаблонів, один зв'язок і нічого більше. Споживачі — документи з екземплярами версій шаблонів-споживачів; дотик
    /// — у ТІЙ САМІЙ транзакції, що й видалення (відкат видалення відкочує й дотик).
    /// ✎ B179 L7 (D-574): шаблони-споживачі називає граф залежностей (<see cref="IDependencyGraphProvider"/>), а не знята
    /// ручна таблиця споживачів. Без графа (ручна збірка сховища в тесті) — нуль дотиків; контейнер граф дає завжди.
    /// </remarks>
    public async Task<int> TouchSourceConsumersAsync(long documentId, int userId, DateTime utcNow, CancellationToken ct)
    {
        if (dependencyGraph is null)
        {
            return 0;
        }

        var templates = await (
                from i in db.TableInstances.AsNoTracking()
                where i.DocumentId == documentId
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                select v.TemplateId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (templates.Count == 0)
        {
            return 0;
        }

        // ✎ hse400-direct-ref P2: ключ — шаблон-джерело (зв'язка B80 до P4 і пряме посилання DOCVALUE).
        var sources = (await SourceLinks.LoadAsync(db, ct).ConfigureAwait(false))
            .Where(l => templates.Contains(l.SourceTemplateId))
            .Select(l => l.EdgeKey)
            .ToHashSet();
        if (sources.Count == 0)
        {
            return 0;
        }

        var dependencies = (await dependencyGraph.GetAsync(ct).ConfigureAwait(false)).TemplateDependencies
            .Where(d => sources.Contains(d.EdgeKey))
            .ToList();

        // Зв'язка — споживачі всіх проєктів (довідник спільний); лише пряме посилання — лише проєкт документа (P-1130-HSE400-PROJ).
        var everywhere = dependencies.Where(d => !d.ProjectScoped).Select(d => d.ConsumerTemplateId).Distinct().Order().ToList();
        var ownProject = dependencies.Where(d => d.ProjectScoped).Select(d => d.ConsumerTemplateId)
            .Except(everywhere).Distinct().Order().ToList();
        if (everywhere.Count == 0 && ownProject.Count == 0)
        {
            return 0;
        }

        var json = System.Text.Json.JsonSerializer.Serialize(everywhere);
        var own = System.Text.Json.JsonSerializer.Serialize(ownProject);
        return await db.Database.ExecuteSqlAsync($"""
            UPDATE d SET d.ModifiedAt = {utcNow}, d.ModifiedByUserId = {userId}
              FROM doc.Document AS d
             WHERE d.Id <> {documentId}
               AND EXISTS (SELECT 1
                             FROM doc.TableInstance AS i
                             JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                             JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                             JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                            WHERE i.DocumentId = d.Id
                              AND (v.TemplateId IN (SELECT CAST([value] AS int) FROM OPENJSON({json}))
                                   OR (v.TemplateId IN (SELECT CAST([value] AS int) FROM OPENJSON({own}))
                                       AND d.ProjectId = (SELECT src.ProjectId FROM doc.Document AS src WHERE src.Id = {documentId}))))
            """, ct).ConfigureAwait(false);
    }

    /// <summary>The most keys that one statement of the deletion takes.</summary>
    /// <remarks>
    /// The server swaps the row locks of a statement for the lock of the whole table at 5,000, and counts the pages too: rows of the projects
    /// alternate, so each own key may lie on a page of its own. The parts share one transaction: a stop between them brings all of it back.
    /// </remarks>
    internal const int PartKeys = 2_000;

    internal sealed record OwnKey(int PeriodKey, long Id);

    private sealed record OwnRow(int PeriodKey, long Id, int Cells);

    /// <summary>The rows of the document, each with the largest of its numbers of cells, styles and marks (1 for a row without any).</summary>
    /// <remarks>
    /// ⛔ The deletion touches only its own keys. The row ids of all projects alternate, and one statement over the tables let the server scan
    /// every cell of the period with locks of update to delete the few of a small document: it waited for anybody who edited another
    /// project and held what it had read. So the own keys are listed first (an ordinary read of row versions, no locks), and each statement
    /// seeks by them. No own row comes in between: the caller holds the structure of the document exclusively.
    /// </remarks>
    private const string OwnRowsSql = """
        SELECT r.PeriodKey, r.Id, w.Cells
        FROM   doc.TableInstance i
        JOIN   doc.TableRow r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId))) ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
        CROSS APPLY (
            SELECT MAX(n.Cells) AS Cells
            FROM (
                SELECT 1 AS Cells
                UNION ALL
                SELECT COUNT(*) FROM doc.CellValue c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                WHERE  c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                UNION ALL
                SELECT COUNT(*) FROM doc.CellStyle s WITH (FORCESEEK (PK_CellStyle (PeriodKey, TableRowId)))
                WHERE  s.PeriodKey = r.PeriodKey AND s.TableRowId = r.Id
                UNION ALL
                SELECT COUNT(*) FROM doc.CellFormulaOverride f WITH (FORCESEEK (PK_CellFormulaOverride (PeriodKey, TableRowId)))
                WHERE  f.PeriodKey = r.PeriodKey AND f.TableRowId = r.Id
            ) n
        ) w
        WHERE  i.DocumentId = @documentId
        ORDER BY r.PeriodKey, r.Id
        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
        """;

    /// <summary>The values of the row windows, those that are no longer current too.</summary>
    /// <remarks>
    /// Table by table: the TOP, which takes all, keeps the server from joining the values of the whole month, and IX_RowWindowValue_Instance has the
    /// answer. Without that index the list is the same, only slower. It takes no locks; the deletion goes by the ids. None is added after the list:
    /// <c>RowWindowFetchJob</c> records under the shared lock of the structure, which the caller holds exclusively.
    /// </remarks>
    internal const string OwnWindowValuesSql = """
        SELECT i.PeriodKey, v.Id
        FROM   doc.TableInstance i
        CROSS APPLY (SELECT TOP (9223372036854775807) w.Id FROM ext.RowWindowValue w WHERE w.PeriodKey = i.PeriodKey AND w.TableInstanceId = i.Id) v
        WHERE  i.DocumentId = @documentId
        ORDER BY i.PeriodKey, v.Id
        OPTION (MAXDOP 1, RECOMPILE);
        """;

    private const string OwnSql = """
        DECLARE @own TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, PRIMARY KEY (PeriodKey, Id));
        INSERT @own (PeriodKey, Id) SELECT PeriodKey, Id FROM OPENJSON(@keys) WITH (PeriodKey int, Id bigint);

        """;

    private const string DeleteCellsSql = OwnSql + """
        DELETE c
        FROM   @own o
        JOIN   doc.CellValue c WITH (ROWLOCK, FORCESEEK (PK_CellValue (PeriodKey, TableRowId))) ON c.PeriodKey = o.PeriodKey AND c.TableRowId = o.Id
        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
        SET @cells = @@ROWCOUNT;

        DELETE s
        FROM   @own o
        JOIN   doc.CellStyle s WITH (ROWLOCK, FORCESEEK (PK_CellStyle (PeriodKey, TableRowId))) ON s.PeriodKey = o.PeriodKey AND s.TableRowId = o.Id
        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);

        DELETE f
        FROM   @own o
        JOIN   doc.CellFormulaOverride f WITH (ROWLOCK, FORCESEEK (PK_CellFormulaOverride (PeriodKey, TableRowId))) ON f.PeriodKey = o.PeriodKey AND f.TableRowId = o.Id
        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
        """;

    private const string DeleteRowsSql = OwnSql + """
        DELETE r
        FROM   @own o
        JOIN   doc.TableRow r WITH (ROWLOCK, FORCESEEK (PK_TableRow (PeriodKey, Id))) ON r.PeriodKey = o.PeriodKey AND r.Id = o.Id
        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
        """;

    private const string DeleteWindowValuesSql = OwnSql + """
        DELETE v
        FROM   @own o
        JOIN   ext.RowWindowValue v WITH (ROWLOCK, FORCESEEK (PK_RowWindowValue (PeriodKey, Id))) ON v.PeriodKey = o.PeriodKey AND v.Id = o.Id
        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
        """;

    /// <summary>What hangs on the tables of the document without a foreign key; the marks here are those that have lost their row.</summary>
    private static readonly string[] DeleteByInstanceSql =
    [
        ByInstance("doc.CellFormulaOverride", "IX_CellFormulaOverride_Instance (PeriodKey, TableInstanceId)"),
        ByInstance("ext.CellSourceValue", "PK_CellSourceValue (TableInstanceId, PeriodKey)"),
        ByInstance("ext.WaitingCellValue", "PK_WaitingCellValue (PeriodKey, TableInstanceId)"),
    ];

    private static string ByInstance(string table, string key) => $"""
        DECLARE @instances TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, PRIMARY KEY (PeriodKey, Id));
        INSERT @instances (PeriodKey, Id) SELECT i.PeriodKey, i.Id FROM doc.TableInstance i WHERE i.DocumentId = @documentId;
        DECLARE @part int = @most;
        WHILE @part = @most
        BEGIN
            DELETE TOP (@most) x
            FROM   @instances i
            JOIN   {table} x WITH (ROWLOCK, FORCESEEK ({key})) ON x.PeriodKey = i.PeriodKey AND x.TableInstanceId = i.Id
            OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
            SET @part = @@ROWCOUNT;
        END;
        """;

    /// <summary>Rows in parts of at most <see cref="PartKeys"/> cells; a row with more is a part of its own.</summary>
    private static List<List<OwnKey>> InParts(IEnumerable<OwnRow> rows)
    {
        var parts = new List<List<OwnKey>>();
        var cells = 0L;
        foreach (var row in rows)
        {
            if (parts.Count == 0 || cells + row.Cells > PartKeys)
            {
                parts.Add([]);
                cells = 0;
            }

            parts[^1].Add(new OwnKey(row.PeriodKey, row.Id));
            cells += row.Cells;
        }

        return parts;
    }

    private Task<int> DeletePartAsync(string sql, IEnumerable<OwnKey> keys, CancellationToken ct, params SqlParameter[] more)
        => db.Database.ExecuteSqlRawAsync(
            sql,
            [new SqlParameter("@keys", System.Data.SqlDbType.NVarChar, -1) { Value = System.Text.Json.JsonSerializer.Serialize(keys) }, .. more],
            ct);

    /// <inheritdoc />
    public async Task<int> DeleteAsync(long documentId, CancellationToken ct)
    {
        // G2 (integ-data-integrity-invariants): the document row is locked FIRST, before its results are deleted below.
        // A project run's switch (CalculationResultStore.SwitchCurrentRunAsync) takes the same lock before it drops rows of
        // deleted documents; without this lock it could switch between the result delete and the document delete, still
        // see the document and keep rows written after the result delete - orphans once this transaction commits.
        // Lock order: document first (as EditAssignment/RowLock/purge), no calc.CalculationRun lock of a project run here.
        await LockDocumentRowAsync(documentId, ct).ConfigureAwait(false);

        // ⛔ L10-06: мапа подій джерела (`ext.SourceEventMap`) — конфігурація
        // інтеграції, що посилається на документ зовнішнім ключем. Доти
        // видалення падало на FK 547 уже посеред транзакції — і людина бачила
        // 500. Мапу мовчки не видаляємо (це чужа налаштована робота, не дані
        // документа): відмова 409 з причиною, документ лишається цілим.
        //
        // ⛔ L10-06 (аудит 2026-10-09): перевірка — З БЛОКУВАННЯМ (UPDLOCK, HOLDLOCK), а не
        // голий `AnyAsync`. Під RCSI (06-rcsi.sql) звичайне читання бачить лише ЗАКОМІЧЕНІ рядки:
        // мапа, яку паралельна транзакція вже вставила, але ще не завершила, лишалась невидимою,
        // і видалення падало на FK_SEM_Document (547 → 500) посеред транзакції. Блокуюче читання
        // чекає завершення тієї вставки і бачить її (→ 409), а діапазонне блокування не пускає
        // нову мапу, доки транзакція видалення не завершиться (той самий прийом, що в
        // LockWorkflowFactsAsync). ⚠ Індексу з провідним `DocumentId` у ext.SourceEventMap немає
        // (лише UQ_SourceEventMap), тож діапазон — увесь скан таблиці конфігурації мапінгів; вона
        // мала, а видалення чернетки — рідка дія, тож ціна — коротка пауза створення мап.
        var hasEventMap = await db.SourceEventMaps
            .FromSql($"SELECT * FROM ext.SourceEventMap WITH (UPDLOCK, HOLDLOCK) WHERE DocumentId = {documentId}")
            .AsNoTracking()
            .AnyAsync(ct)
            .ConfigureAwait(false);

        if (hasEventMap)
        {
            throw new DomainException(
                ErrorCodes.DocumentSubmitted,
                $"Документ {documentId} використовує мапа подій джерела; спершу приберіть мапу.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0409.deleteHasEventMap",
                    ["reason"] = "SourceEventMap",
                });
        }

        var instances = db.TableInstances.Where(i => i.DocumentId == documentId);

        // The cells, their styles and the marks "typed instead of the formula". The last two have no foreign key to the row (archiving),
        // so they go before the rows: without the row nothing finds them.
        var rows = await db.Database.SqlQueryRaw<OwnRow>(OwnRowsSql, new SqlParameter("@documentId", documentId)).ToListAsync(ct).ConfigureAwait(false);
        var deletedCells = 0;
        foreach (var part in InParts(rows))
        {
            var cells = new SqlParameter("@cells", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
            await DeletePartAsync(DeleteCellsSql, part, ct, cells).ConfigureAwait(false);
            deletedCells += (int)cells.Value;
        }

        // ⛔ L10-06, D-603: the values from PI (row windows, bound cells) and those that wait for the return of an approved month know only
        // their table, without a foreign key: once the tables are gone nothing finds them.
        var windowValues = await db.Database.SqlQueryRaw<OwnKey>(OwnWindowValuesSql, new SqlParameter("@documentId", documentId)).ToListAsync(ct).ConfigureAwait(false);
        foreach (var part in windowValues.Chunk(PartKeys))
        {
            await DeletePartAsync(DeleteWindowValuesSql, part, ct).ConfigureAwait(false);
        }

        foreach (var sql in DeleteByInstanceSql)
        {
            await db.Database.ExecuteSqlRawAsync(
                sql, [new SqlParameter("@documentId", documentId), new SqlParameter("@most", PartKeys)], ct).ConfigureAwait(false);
        }

        foreach (var part in rows.Chunk(PartKeys))
        {
            await DeletePartAsync(DeleteRowsSql, part.Select(r => new OwnKey(r.PeriodKey, r.Id)), ct).ConfigureAwait(false);
        }

        await instances.ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // Похідні дані без зовнішнього ключа: лишити їх — означало б сиріт, що
        // вказують на неіснуючий документ.
        //
        // ⛔ R5-Q1-03: предикат ще й за `PeriodKey`. Голий `DocumentId` — скан УСІХ партицій
        // `calc.CalculationResult` (`IX_CalculationResult_Lookup` веде `PeriodKey`) і
        // `calc.CalculationInput` (лише PK `(PeriodKey, Id)`) з U-блокуваннями всередині цієї
        // транзакції, що вже тримає діапазон `ext.SourceEventMap`. Набір ключів повний за побудовою:
        // результат і вхід пишуться в `run.PeriodKey ?? 0` (`CalculationResultStore`), а кожен
        // рядок тримає FK на свій прогін — тож ключі всіх прогонів проєкту документа покривають
        // усі його рядки; періоди проєкту й 0 — запас на випадок, якщо ця побудова зміниться.
        var projectId = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        var documentKeys = new HashSet<int> { 0 };
        if (projectId is { } project)
        {
            documentKeys.UnionWith(await db.CalculationRuns.AsNoTracking()
                .Where(r => r.ProjectId == project)
                .Select(r => r.PeriodKey ?? 0)
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false));
            documentKeys.UnionWith(await db.Periods.AsNoTracking()
                .Where(p => p.ProjectId == project)
                .Select(p => p.PeriodKeyValue)
                .ToListAsync(ct).ConfigureAwait(false));
        }

        // ⛔ По одному ключу на DELETE, а не `PeriodKey IN (@k1, @k2, …)`. Список параметрів
        // оптимізатор згортає в залишковий OR-предикат і вільний обирати скан вузького
        // `IX_CalculationResult_Version` (провідний `MethodologyVersionId`) — тоді відсічки партицій
        // немає зовсім (план на малій/порожній таблиці: Index Scan, 25 із 25). Рівність за
        // `PeriodKey` дає пошук із відсічкою до однієї партиції за будь-якої статистики.
        // Ключів — стільки, скільки періодів/прогонів у проєкту (одиниці-десятки), тож це дешево.
        foreach (var key in documentKeys.Order())
        {
            await db.CalculationResults
                .Where(r => r.PeriodKey == key && r.DocumentId == documentId)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.CalculationInputs
                .Where(r => r.PeriodKey == key && r.DocumentId == documentId)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        // ⛔ L10-06: прогони перерахунку САМЕ цього документа (`DocumentId`).
        // Прогони проєкту (`DocumentId = NULL`) лишаються — їх рядки цього
        // документа вже прибрано вище. Кроки, входи й результати прогону
        // тримають на ньому зовнішній ключ — спершу вони.
        //
        // ⛔ Рев'ю AN-37 P2-1: індексу з провідним `CalculationRunId` у
        // `calc.CalculationStep/Input/Result` немає, тож голий предикат за
        // прогоном — скан УСІХ партицій трьох найбільших таблиць усередині
        // транзакції видалення (блокує перерахунок). Тому спершу прогони в
        // пам'ять, далі предикат ще й за `PeriodKey` — відсічка партицій.
        // Прогін за період пише лише в свій період; річний (`PeriodKey` NULL) —
        // у періоди свого проєкту, і саме їх беремо.
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == documentId)
            .Select(r => new { r.Id, r.ProjectId, r.PeriodKey })
            .ToListAsync(ct).ConfigureAwait(false);

        if (runs.Count > 0)
        {
            var runIds = runs.Select(r => r.Id).ToList();
            var periodKeys = runs.Where(r => r.PeriodKey is not null).Select(r => r.PeriodKey!.Value).ToHashSet();

            if (runs.Any(r => r.PeriodKey is null))
            {
                var projectIds = runs.Select(r => r.ProjectId).Distinct().ToList();
                periodKeys.UnionWith(await db.Periods.AsNoTracking()
                    .Where(p => projectIds.Contains(p.ProjectId))
                    .Select(p => p.PeriodKeyValue)
                    .ToListAsync(ct).ConfigureAwait(false));
            }

            // ⛔ X1-03 (аудит R11): по одному ключу на DELETE — рівність за `PeriodKey`, а не
            // `PeriodKey IN (…)` (див. коментар до першого циклу): список параметрів оптимізатор
            // згортає в залишковий OR-предикат і вільний обирати скан вузького індексу без відсічки
            // партицій — на `calc.CalculationResult` це скан усіх партицій усередині транзакції видалення.
            foreach (var key in periodKeys.Order())
            {
                await db.CalculationSteps.Where(s => s.PeriodKey == key && runIds.Contains(s.CalculationRunId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.CalculationInputs.Where(i => i.PeriodKey == key && runIds.Contains(i.CalculationRunId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.CalculationResults.Where(r => r.PeriodKey == key && runIds.Contains(r.CalculationRunId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            // ✎ P-1124: проблеми цих прогонів (FK_CIssue_Run) — до рядків прогонів.
            await CalculationIssueRunCleanup.DeleteForRunsAsync(db, runIds, ct).ConfigureAwait(false);
            await db.CalculationRuns.Where(r => runIds.Contains(r.Id)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        await db.CalculationIssues.Where(i => i.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // ✎ R3 F2: row statuses of this document kept by PROJECT runs (its own runs are gone above) — seek by run (PK), not a scan.
        var projectRunIds = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == null && r.ProjectId == projectId)
            .Select(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var chunk in projectRunIds.Chunk(1_000))
        {
            await db.CalculationRowStatuses
                .Where(s => chunk.Contains(s.CalculationRunId) && s.DocumentId == documentId)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        // ✎ C-1: стан помилок формул документа.
        await db.FormulaErrors.Where(e => e.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.DocumentIndexValues.Where(v => v.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.ValidationResults.Where(v => v.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.DocumentHeaderValues.Where(v => v.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        // R4: the hidden rows and the late columns of an approval go before it (foreign keys without cascade), in one command.
        await db.Database.ExecuteSqlAsync(
            $"""
            DELETE h FROM wf.ApprovedHiddenRow AS h JOIN wf.ApprovalState AS s ON s.Id = h.ApprovalStateId WHERE s.DocumentId = {documentId};
            DELETE c FROM wf.ApprovedLateColumn AS c JOIN wf.ApprovalState AS s ON s.Id = c.ApprovalStateId WHERE s.DocumentId = {documentId};
            """,
            ct).ConfigureAwait(false);
        await db.ApprovalStates.Where(s => s.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // EA-C (аудит P2): рядок документа — під UPDLOCK ДО видалення передач. Створення/зміна передачі бере
        // той самий блокування (IEditAssignmentManagementStore.LockDocumentAsync), тож вставка нової передачі
        // не може проскочити між видаленням передач і видаленням документа (FK) — вона або встигла раніше й
        // буде видалена нижче, або чекає й побачить, що документа немає (404).
        // (Already held since the start of DeleteAsync - G2; kept here so this guarantee does not depend on that one.)
        await LockDocumentRowAsync(documentId, ct).ConfigureAwait(false);

        // TC: чат таблиць іде разом з документом (текст видалених повідомлень лишається в журналі аудиту).
        await db.TableDiscussionMentions.Where(m => m.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.TableDiscussionReads.Where(r => r.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.TableDiscussionMessages.Where(m => m.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.TableDiscussions.Where(s => s.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // EA-1: передачі зрізу (виконавці — листя, передача — корінь); FK без каскаду, як усі решта.
        await db.EditAssignmentRecipients
            .Where(r => db.EditAssignments.Any(a => a.Id == r.AssignmentId && a.DocumentId == documentId))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.EditAssignments.Where(a => a.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // Приймальна 08.11 (i): винятки «місяць відкрито для документа» — FK без каскаду; журнал лишається в аудиті.
        await db.DocumentPeriodReopens.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // F384: the document leaves the entries it was chosen in; an entry left without documents gives nothing and ends by its day.
        await db.OwnerStandInDocuments.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // ✎ project-window (етап 7, §10.2): зняття з очікування («не подається») — FK без каскаду; журнал лишається в аудиті.
        await db.SheetPeriodWaivers.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // ✎ B75: блокування рядків — FK без каскаду; журнал лишається в аудиті.
        await db.RowLocks.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // Feature (j): permit history and month parts — FK to the document without cascade; the audit keeps the history.
        await db.CellPermitParts.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.PermitSegments.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.DocumentSheets.Where(s => s.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.Documents.Where(d => d.Id == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        return deletedCells;
    }

    private Task<List<long>> LockDocumentRowAsync(long documentId, CancellationToken ct)
        => db.Documents
            .FromSql($"SELECT * FROM doc.Document WITH (UPDLOCK, ROWLOCK) WHERE Id = {documentId}")
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .Take(1)
            .ToListAsync(ct);
}
