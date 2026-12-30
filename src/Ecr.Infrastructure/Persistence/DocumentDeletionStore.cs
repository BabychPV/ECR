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
        if (await db.RowWindowValues.AnyAsync(v => v.PeriodKey == key && instances.Any(i => i.Id == v.TableInstanceId), ct)
                .ConfigureAwait(false))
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
                || await db.RowWindowValues.AnyAsync(
                    v => v.PeriodKey == key && instances.Any(i => i.Id == v.TableInstanceId),
                    ct).ConfigureAwait(false);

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

    /// <summary>The instances and the rows of the document, each by its key.</summary>
    /// <remarks>
    /// ⛔ The deletion touches only its own keys. The row ids of all projects alternate, and one statement over the tables let the server scan
    /// every cell of the period with locks of update to delete the few of a small document: it waited for anybody who edited another
    /// project and held what it had read. So the own keys are listed first (an ordinary read of row versions, no locks), and each statement
    /// seeks by them. No own row comes in between: the caller holds the structure of the document exclusively.
    /// </remarks>
    private const string OwnKeysSql = """
        DECLARE @instances TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, PRIMARY KEY (PeriodKey, Id));
        INSERT @instances (PeriodKey, Id) SELECT i.PeriodKey, i.Id FROM doc.TableInstance i WHERE i.DocumentId = @documentId;

        DECLARE @own TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, PRIMARY KEY (PeriodKey, Id));
        INSERT @own (PeriodKey, Id)
        SELECT r.PeriodKey, r.Id
        FROM   @instances i
        JOIN   doc.TableRow r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId))) ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);

        """;

    private const string DeleteCellsSql = OwnKeysSql + """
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
        FROM   @instances i
        JOIN   doc.CellFormulaOverride f WITH (ROWLOCK, FORCESEEK (IX_CellFormulaOverride_Instance (PeriodKey, TableInstanceId)))
               ON f.PeriodKey = i.PeriodKey AND f.TableInstanceId = i.Id
        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
        """;

    private const string DeleteRowsSql = OwnKeysSql + """
        DELETE r
        FROM   @own o
        JOIN   doc.TableRow r WITH (ROWLOCK, FORCESEEK (PK_TableRow (PeriodKey, Id))) ON r.PeriodKey = o.PeriodKey AND r.Id = o.Id
        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
        """;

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
        var cells = new SqlParameter("@cells", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
        await db.Database.ExecuteSqlRawAsync(DeleteCellsSql, [new SqlParameter("@documentId", documentId), cells], ct).ConfigureAwait(false);

        // ⛔ L10-06: значення PI за вікном рядка ключуються екземпляром таблиці
        // без зовнішнього ключа — після видалення екземплярів їх уже не знайти.
        await db.RowWindowValues
            .Where(v => instances.Any(i => i.Id == v.TableInstanceId && i.PeriodKeyValue == v.PeriodKey))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // ✎ D-603: значення PI комірок за прив'язкою — так само ключуються екземпляром без зовнішнього ключа.
        await db.CellSourceValues
            .Where(v => instances.Any(i => i.Id == v.TableInstanceId && i.PeriodKeyValue == v.PeriodKey))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // Values that wait for the return of an approved month: no foreign key either.
        await db.WaitingCellValues
            .Where(v => instances.Any(i => i.Id == v.TableInstanceId && i.PeriodKeyValue == v.PeriodKey))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        await db.Database.ExecuteSqlRawAsync(DeleteRowsSql, [new SqlParameter("@documentId", documentId)], ct).ConfigureAwait(false);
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

        // ✎ project-window (етап 7, §10.2): зняття з очікування («не подається») — FK без каскаду; журнал лишається в аудиті.
        await db.SheetPeriodWaivers.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // ✎ B75: блокування рядків — FK без каскаду; журнал лишається в аудиті.
        await db.RowLocks.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // Feature (j): permit history and month parts — FK to the document without cascade; the audit keeps the history.
        await db.CellPermitParts.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.PermitSegments.Where(x => x.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.DocumentSheets.Where(s => s.DocumentId == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.Documents.Where(d => d.Id == documentId).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        return (int)cells.Value;
    }

    private Task<List<long>> LockDocumentRowAsync(long documentId, CancellationToken ct)
        => db.Documents
            .FromSql($"SELECT * FROM doc.Document WITH (UPDLOCK, ROWLOCK) WHERE Id = {documentId}")
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .Take(1)
            .ToListAsync(ct);
}
