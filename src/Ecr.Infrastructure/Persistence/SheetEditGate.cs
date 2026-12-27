using System.Data;
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// <see cref="ISheetEditGate"/> на <c>sp_getapplock</c> з власником
/// <c>Transaction</c>.
/// </summary>
/// <remarks>
/// ⚠ Чому applock, а не <c>UPDLOCK, HOLDLOCK</c> на <c>wf.ApprovalState</c>.
/// Рядка стану може ще НЕ БУТИ — він з'являється при першій дії над аркушем
/// (<c>WorkflowStore.GetOrCreateAsync</c>), а перше подання якраз і є такою дією.
/// Блокування неіснуючого рядка — це діапазонне блокування ключа на індексі,
/// і його ширина залежить від сусідніх ключів, тобто від чужих аркушів. Applock
/// блокує рівно один рядковий ключ «документ × аркуш × період» і нічого поруч.
///
/// ⚠ Порядок блокувань. Обидві сторони беруть applock ПЕРШОЮ дією своєї
/// транзакції запису (правка — до <c>MERGE doc.CellValue</c>, подання — до
/// будь-якого читання). Подання далі пише <c>calc.SubmissionSnapshot</c>,
/// <c>wf.ApprovalState</c>, <c>wf.ApprovalEvent</c>, <c>rpt.*</c> і — перераховуючи
/// свій аркуш (<c>ISubmitRecalculation</c>) — <c>doc.CellValue</c>/<c>aud.CellChange</c>
/// лише СВОГО аркуша. Рядки свого аркуша пише тільки той, хто тримає його
/// блокування, а кожен писар бере applock ДО першого запису й до будь-якого
/// рядкового блокування, — тож, тримаючи виняткове, подання не чекає на жоден
/// ресурс, який хтось тримав би, чекаючи на подання, і цикл скластися не може.
///
/// ⚠ Перерахунок (<c>RecalculationService</c>) та імпорт Excel
/// (<c>ExcelImporter.ApplyAsync</c>, заздалегідь, першою дією транзакції книги)
/// беруть кілька спільних — і беруть їх у стабільному порядку ключа (у межах прогону — <c>SheetDefId</c> за
/// зростанням): черга блокувань FIFO, спільний запит стає за винятковим, що вже
/// чекає, і два багатоаркушеві власники в різному порядку разом із двома
/// поданнями в черзі склали б цикл.
/// </remarks>
public sealed class SheetEditGate(EcrDbContext db, SheetEditGatePolicy? policy = null) : ISheetEditGate
{
    /// <summary>Режим <c>sp_getapplock</c> для правки й перерахунку.</summary>
    private const string SharedMode = "Shared";

    /// <summary>Режим <c>sp_getapplock</c> для подання.</summary>
    private const string ExclusiveMode = "Exclusive";

    /// <summary><c>sp_getapplock</c>: очікування вичерпано.</summary>
    internal const int LockTimedOut = -1;

    /// <summary><c>sp_getapplock</c>: запит обрано жертвою дедлоку.</summary>
    internal const int LockDeadlockVictim = -3;

    private readonly TimeSpan _lockTimeout = (policy ?? SheetEditGatePolicy.Default).LockTimeout;
    private readonly TimeSpan _otherMonthsTimeout = (policy ?? SheetEditGatePolicy.Default).OtherMonthsTimeout;

    /// <summary>
    /// Документи, яких під блокуванням структури вже не було (<see cref="EnterStructureAsync"/>
    /// повернув <c>null</c>): їх видалено, поки писар готував запит (X8-05).
    /// </summary>
    private readonly HashSet<long> _goneDocuments = [];

    /// <summary>✎ B75: (документ, період) → чи бачило спільне блокування аркуша блокування рядків (див. <see cref="RowLocksSeen"/>).</summary>
    private readonly Dictionary<(long DocumentId, int PeriodKey), bool> _rowLocksSeen = [];

    /// <summary>Ім'я ресурсу <c>sp_getapplock</c> аркуша «документ × аркуш × період».</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <remarks>
    /// ⛔ Одне ім'я на всіх, хто пише аркуш повз <c>PatchCellsHandler</c> (видалення рядків подій —
    /// <c>SourceEventSyncJob</c>, L3-04): інший рядок ресурсу був би іншим блокуванням, і подання
    /// його не чекало б.
    /// </remarks>
    /// <param name="sheetCopyId">
    /// Копія аркуша (RS); <c>null</c> — оригінал. ⛔ Ім'я оригіналу НЕ змінюється (його беруть і писарі повз
    /// цей клас, <c>SourceEventSyncJob</c>); копія — суфікс <c>:c{copyId}</c>: її правки й подання не чекають
    /// на оригінал і навпаки.
    /// </param>
    /// <returns>Рядок ресурсу.</returns>
    public static string ResourceOf(long documentId, int sheetDefId, int periodKey, long? sheetCopyId = null)
        => sheetCopyId is { } copy
            ? string.Create(CultureInfo.InvariantCulture, $"ecr:sheet-edit:{documentId}:{sheetDefId}:{periodKey}:c{copy}")
            : string.Create(CultureInfo.InvariantCulture, $"ecr:sheet-edit:{documentId}:{sheetDefId}:{periodKey}");

    /// <summary>The name of <see cref="ResourceOf"/> as an expression of SQL, for a command that finds the sheets itself.</summary>
    /// <param name="documentId">Column with the document.</param>
    /// <param name="sheetDefId">Column with the sheet.</param>
    /// <param name="periodKey">Column with the month.</param>
    /// <param name="sheetCopyId">Column with the copy; <c>NULL</c> in it — the original.</param>
    internal static string ResourceSql(string documentId, string sheetDefId, string periodKey, string sheetCopyId)
        => $"CONCAT(N'ecr:sheet-edit:', {documentId}, N':', {sheetDefId}, N':', {periodKey}, N':c' + CAST({sheetCopyId} AS nvarchar(20)))";

    /// <summary>Ім'я ресурсу <c>sp_getapplock</c> СТРУКТУРИ документа (L6-02).</summary>
    /// <param name="documentId">Документ.</param>
    /// <remarks>
    /// ⛔ Одне ім'я на всіх писарів структури: видалення рядків подій (<c>SourceEventSyncJob</c>) бере його
    /// напряму на власному з'єднанні, повз <see cref="EnterStructureAsync"/> (там потрібна транзакція контексту).
    /// </remarks>
    /// <returns>Рядок ресурсу.</returns>
    public static string StructureResourceOf(long documentId)
        => string.Create(CultureInfo.InvariantCulture, $"ecr:doc-structure:{documentId}");

    /// <inheritdoc />
    public Task<DocumentStatus> EnterEditAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => EnterSharedAsync(documentId, sheetDefId, periodKey, null, _lockTimeout, ct);

    /// <inheritdoc />
    public Task<DocumentStatus> EnterCopyEditAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => EnterSharedAsync(documentId, sheetDefId, periodKey, sheetCopyId, _lockTimeout, ct);

    /// <inheritdoc />
    public Task<DocumentStatus> EnterCopyEditNoWaitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => EnterSharedAsync(documentId, sheetDefId, periodKey, sheetCopyId, TimeSpan.Zero, ct);

    /// <inheritdoc />
    public Task EnterCopySubmitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
    {
        ThrowIfGone(documentId);
        return AcquireAsync(documentId, sheetDefId, periodKey, sheetCopyId, ExclusiveMode, _lockTimeout, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ <c>@LockTimeout = 0</c>: <c>sp_getapplock</c> відмовляє (<c>-1</c>) і тоді, коли
    /// спільне сумісне з наданими, але в черзі вже стоїть виняткове (подання), — саме
    /// так, як потрібно: не ставати за поданням, тримаючи інші аркуші (X6-02).
    /// </remarks>
    public Task<DocumentStatus> EnterEditNoWaitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => EnterSharedAsync(documentId, sheetDefId, periodKey, null, TimeSpan.Zero, ct);

    private async Task<DocumentStatus> EnterSharedAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, TimeSpan lockTimeout, CancellationToken ct)
    {
        ThrowIfGone(documentId);
        await AcquireAsync(documentId, sheetDefId, periodKey, sheetCopyId, SharedMode, lockTimeout, ct).ConfigureAwait(false);

        // ⛔ Стан читається ПІСЛЯ блокування і окремим запитом: під RCSI знімок
        // береться на початку ОПЕРАТОРА, тож цей оператор бачить подання, яке
        // зафіксувалося, поки ми чекали на блокування.
        // ✎ B75: тим самим оператором — чи є в документа за період незняті блокування рядків (EXISTS, 0 нових звернень):
        // записувач перечитує їх під цим замком лише тоді, коли вони є (`RowLocksSeen`).
        var period = periodKey.Value;
        var found = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new
            {
                Status = db.ApprovalStates
                    .Where(a => a.DocumentId == documentId
                                && a.SheetDefId == sheetDefId
                                && a.PeriodKey == period
                                // RS: стан КОПІЇ окремий — затвердження оригіналу копію не замикає (і навпаки).
                                && a.SheetCopyId == sheetCopyId)
                    .Select(a => (DocumentStatus?)a.Status)
                    .FirstOrDefault(),
                // ⚠ Без умови часу (fail-closed): годинник служби тут не потрібен, а прострочене незняте блокування
                // коштує лише одного точного перечитування нижче, яке рахує строк за годинником записувача.
                RowLocks = db.RowLocks.Any(x => x.DocumentId == documentId
                                                && x.PeriodKeyValue == period
                                                && x.ReleasedAt == null),

                // ✎ B75 (F13 D1): версія документа за період — без погодження. Перенос версії переносить
                // wf.ApprovalState, тож старий Submitted/Approved не мусить замикати аркуш (Q4): стан для записувачів,
                // перерахунку й оновлення з дозволу — Draft. Той самий оператор, 0 нових звернень.
                WorkflowNone = db.TemplateVersions.Any(v =>
                    v.WorkflowMode == WorkflowMode.None
                    && v.Id == (d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, period)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, period))),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        _rowLocksSeen[(documentId, period)] = found?.RowLocks ?? false;
        return found is { WorkflowNone: true } ? DocumentStatus.Draft : found?.Status ?? DocumentStatus.Draft;
    }

    /// <inheritdoc />
    public bool RowLocksSeen(long documentId, int periodKey)
        => !_rowLocksSeen.TryGetValue((documentId, periodKey), out var seen) || seen;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// ✎ D-603/D-118: усі блокування цілей — ОДНИМ пакетом команд (той самий <c>sp_getapplock</c>, той самий власник
    /// <c>Transaction</c>, той самий таймаут на кожне блокування, той самий порядок: структура цілі → її аркуш → наступна
    /// ціль), версія структури — окремим оператором після свого блокування (RCSI: бачить перенос, що зафіксувався, поки
    /// чекали), стани аркушів — ПІСЛЯ всіх блокувань (оператор, що починається під уже взятими блокуваннями, бачить усе,
    /// що зафіксувалося до них, — як і поштучне читання одразу після свого).
    /// </para>
    /// <para>
    /// ⛔ Наслідки розбираються в порядку цілей тими самими правилами, що й <see cref="EnterStructureForPeriodAsync"/> та
    /// <see cref="EnterEditAsync"/>: зайнято / жертва дедлоку / перенос / документ видалено (X8-05) — та сама відмова тієї
    /// самої цілі; інший від'ємний код — той самий збій.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<SheetEditEntry>> EnterEditsAsync(
        IReadOnlyList<SheetEditTarget> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            return [];
        }

        var transaction = db.Database.CurrentTransaction
                          ?? throw new InvalidOperationException(
                              "The sheet or document lock is taken only inside a transaction: " +
                              "outside one it would be released immediately and protect nothing.");

        var input = System.Text.Json.JsonSerializer.Serialize(targets.Select((t, i) => new
        {
            o = i + 1,
            d = t.DocumentId,
            p = t.PeriodKey,
            s = StructureResourceOf(t.DocumentId),
            r = ResourceOf(t.DocumentId, t.SheetDefId, t.PeriodKey, t.SheetCopyId),
            e = t.ExpectedVersion,
            g = _goneDocuments.Contains(t.DocumentId),
        }));

        var connection = db.Database.GetDbConnection();
        var locks = new List<(int StructureCode, int? Version, bool Migrating, int? SheetCode)>(targets.Count);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction.GetDbTransaction();
            command.CommandType = CommandType.Text;
            command.CommandText = """
                SET NOCOUNT ON;
                DECLARE @t TABLE (Ord int PRIMARY KEY, DocumentId bigint NOT NULL, PeriodKey int NOT NULL,
                                  StructureResource nvarchar(255) NOT NULL, SheetResource nvarchar(255) NOT NULL,
                                  Expected int NOT NULL, Gone bit NOT NULL);
                INSERT INTO @t (Ord, DocumentId, PeriodKey, StructureResource, SheetResource, Expected, Gone)
                SELECT j.o, j.d, j.p, j.s, j.r, j.e, j.g
                FROM OPENJSON(@Targets) WITH (o int, d bigint, p int, s nvarchar(255), r nvarchar(255), e int, g bit) AS j;

                DECLARE @r TABLE (Ord int PRIMARY KEY, StructureCode int NOT NULL, Version int NULL, Migrating bit NOT NULL,
                                  SheetCode int NULL);
                DECLARE @ord int = 0, @count int = (SELECT COUNT(*) FROM @t), @doc bigint, @period int,
                        @structure nvarchar(255), @sheet nvarchar(255), @expected int, @gone bit,
                        @code int, @version int, @migrating bit, @sheetCode int;

                -- ⚠ Цілі — у порядку викликача; на кожну: структура, версія під нею, аркуш (лише коли структура взята, проєкт
                -- не переноситься, документ є, версія та сама) — рівно кроки EnterStructureForPeriodAsync → EnterEditAsync.
                WHILE @ord < @count
                BEGIN
                    SET @ord += 1;
                    SELECT @doc = DocumentId, @period = PeriodKey, @structure = StructureResource, @sheet = SheetResource,
                           @expected = Expected, @gone = Gone
                    FROM @t WHERE Ord = @ord;

                    SET @version = NULL; SET @migrating = 0; SET @sheetCode = NULL;
                    EXEC @code = sp_getapplock @Resource = @structure, @LockMode = 'Shared',
                                               @LockOwner = 'Transaction', @LockTimeout = @LockTimeout;
                    IF @code >= 0
                        SELECT @version = CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, @period)
                                               ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, @period) END,
                               @migrating = CASE WHEN p.ExternalSettingsJson LIKE '%"migratingTo"%' THEN 1 ELSE 0 END
                        FROM   doc.Document d
                        JOIN   doc.Project  p ON p.Id = d.ProjectId
                        WHERE  d.Id = @doc;

                    IF @code >= 0 AND @migrating = 0 AND @gone = 0 AND @version IS NOT NULL AND @version = @expected
                        EXEC @sheetCode = sp_getapplock @Resource = @sheet, @LockMode = 'Shared',
                                                        @LockOwner = 'Transaction', @LockTimeout = @LockTimeout;

                    INSERT INTO @r (Ord, StructureCode, Version, Migrating, SheetCode)
                    VALUES (@ord, @code, @version, @migrating, @sheetCode);
                END;

                SELECT Ord, StructureCode, Version, Migrating, SheetCode FROM @r ORDER BY Ord;
                """;
            command.Parameters.Add(new SqlParameter("@Targets", SqlDbType.NVarChar, -1) { Value = input });
            command.Parameters.Add(new SqlParameter("@LockTimeout", SqlDbType.Int)
            {
                Value = (int)Math.Min(int.MaxValue, _lockTimeout.TotalMilliseconds),
            });

            // ⚠ Таймаут команди — більший за сумарне очікування всіх блокувань пакета (див. GetAppLockAsync).
            command.CommandTimeout = (int)Math.Min(
                int.MaxValue / 2, (Math.Ceiling(_lockTimeout.TotalSeconds) * 2 * targets.Count) + 15);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                locks.Add((
                    reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.GetBoolean(3),
                    reader.IsDBNull(4) ? null : reader.GetInt32(4)));
            }
        }

        // Наслідки — у порядку цілей, правилами поштучних методів.
        var entries = new SheetEditEntry?[targets.Count];
        var entered = new List<int>();
        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            var (code, version, migrating, sheetCode) = locks[i];

            try
            {
                var resource = StructureResourceOf(target.DocumentId);
                ThrowIfRefused(code, resource, SharedMode, () => DocumentBusy(
                    target.DocumentId, SharedMode, code, "err.ECR-DOC-4091.structureChanging"));
                if (migrating)
                {
                    throw new ConcurrencyConflictException(
                        ErrorCodes.SheetBusy,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Документ {target.DocumentId} належить проєкту, що переноситься на іншу версію шаблону: нічого не записано, повторіть після завершення."),
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-DOC-4091.structureChanging",
                            ["documentId"] = target.DocumentId.ToString(CultureInfo.InvariantCulture),
                        });
                }
            }
            catch (EcrException refusal)
            {
                entries[i] = new SheetEditEntry(null, refusal, null, null);
                continue;
            }

            if (version is null)
            {
                _goneDocuments.Add(target.DocumentId);
            }
            else if (version != target.ExpectedVersion)
            {
                entries[i] = new SheetEditEntry(version, null, null, null);
                continue;
            }

            try
            {
                ThrowIfGone(target.DocumentId);
                ThrowIfRefused(
                    sheetCode ?? throw new InvalidOperationException(
                        $"Lock batch: the sheet of target {i + 1} was not taken although the structure is."),
                    ResourceOf(target.DocumentId, target.SheetDefId, target.PeriodKey, target.SheetCopyId),
                    SharedMode,
                    () => Busy(target.DocumentId, target.SheetDefId, new PeriodKey(target.PeriodKey), SharedMode, sheetCode.Value));
            }
            catch (EcrException refusal)
            {
                entries[i] = new SheetEditEntry(version, null, refusal, null);
                continue;
            }

            entered.Add(i);
            entries[i] = new SheetEditEntry(version, null, null, null);
        }

        // Стани аркушів (і ознаки блокувань рядків, версії без погодження) — ПІСЛЯ всіх блокувань, на період.
        foreach (var byPeriod in entered.GroupBy(i => targets[i].PeriodKey))
        {
            var period = byPeriod.Key;
            var documentIds = byPeriod.Select(i => targets[i].DocumentId).Distinct().ToList();
            var documents = await db.Documents
                .AsNoTracking()
                .Where(d => documentIds.Contains(d.Id))
                .Select(d => new
                {
                    d.Id,
                    RowLocks = db.RowLocks.Any(x => x.DocumentId == d.Id
                                                    && x.PeriodKeyValue == period
                                                    && x.ReleasedAt == null),
                    WorkflowNone = db.TemplateVersions.Any(v =>
                        v.WorkflowMode == WorkflowMode.None
                        && v.Id == (d.TemplateId == null
                            ? EcrDbContext.VersionOf(d.ProjectId, period)
                            : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, period))),
                })
                .ToDictionaryAsync(d => d.Id, ct)
                .ConfigureAwait(false);

            var states = await db.ApprovalStates
                .AsNoTracking()
                .Where(a => documentIds.Contains(a.DocumentId) && a.PeriodKey == period)
                .Select(a => new { a.DocumentId, a.SheetDefId, a.SheetCopyId, a.Status })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var statusOf = new Dictionary<(long, int, long?), DocumentStatus>();
            foreach (var state in states)
            {
                statusOf.TryAdd((state.DocumentId, state.SheetDefId, state.SheetCopyId), state.Status);
            }

            foreach (var i in byPeriod)
            {
                var target = targets[i];
                var found = documents.GetValueOrDefault(target.DocumentId);
                _rowLocksSeen[(target.DocumentId, period)] = found?.RowLocks ?? false;
                var status = found is { WorkflowNone: true }
                    ? DocumentStatus.Draft
                    : statusOf.TryGetValue((target.DocumentId, target.SheetDefId, target.SheetCopyId), out var known)
                        ? known
                        : DocumentStatus.Draft;
                entries[i] = entries[i]! with { Status = status };
            }
        }

        return [.. entries.Select(e => e!)];
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DocumentStatus>> EnterSheetsAsync(
        long documentId, IReadOnlyList<SheetPeriod> sheets, CancellationToken ct)
        => EnterSheetsAsync(documentId, sheets, System.Collections.Frozen.FrozenSet<SheetPeriod>.Empty, _lockTimeout, _lockTimeout, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<DocumentStatus>> EnterSheetsWaitingForFirstAsync(
        long documentId, IReadOnlyList<SheetPeriod> sheets, bool holdsAny, CancellationToken ct)
        => EnterSheetsAsync(documentId, sheets, System.Collections.Frozen.FrozenSet<SheetPeriod>.Empty,
            holdsAny ? TimeSpan.Zero : _lockTimeout, TimeSpan.Zero, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<DocumentStatus>> EnterSheetsWithRowsAsync(
        long documentId, IReadOnlyList<SheetPeriod> sheets, IReadOnlySet<SheetPeriod> exclusive, CancellationToken ct)
        => EnterSheetsAsync(documentId, sheets, exclusive, _lockTimeout, _lockTimeout, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<DocumentStatus>> EnterOtherMonthsAsync(
        long documentId, IReadOnlyList<SheetPeriod> sheets, CancellationToken ct)
        => EnterSheetsAsync(documentId, sheets, System.Collections.Frozen.FrozenSet<SheetPeriod>.Empty,
            _otherMonthsTimeout, _otherMonthsTimeout, ct, together: true);

    /// <summary>The state of a sheet in a month; without a sheet - a month with row locks that are not released.</summary>
    private sealed record SheetStateOrRowLock(int? SheetDefId, long? SheetCopyId, int PeriodKey, byte? Status);

    /// <param name="documentId">Document.</param>
    /// <param name="sheets">Sheets in the order of locking.</param>
    /// <param name="exclusive">Those to lock exclusively.</param>
    /// <param name="first">How long to wait for the first.</param>
    /// <param name="others">How long to wait for each of the others.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="together"><paramref name="first"/> is the limit for all of them together, and the refusal is one of <see cref="OtherMonthBusy"/>.</param>
    private async Task<IReadOnlyList<DocumentStatus>> EnterSheetsAsync(
        long documentId, IReadOnlyList<SheetPeriod> sheets, IReadOnlySet<SheetPeriod> exclusive, TimeSpan first, TimeSpan others,
        CancellationToken ct, bool together = false)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        ArgumentNullException.ThrowIfNull(exclusive);
        if (sheets.Count == 0)
        {
            return [];
        }

        ThrowIfGone(documentId);
        var transaction = db.Database.CurrentTransaction
                          ?? throw new InvalidOperationException(
                              "The sheet or document lock is taken only inside a transaction: " +
                              "outside one it would be released immediately and protect nothing.");

        // The first refused lock ends the batch: the caller fails on it, so the later ones would only be held for nothing.
        var last = 0;
        var code = 0;
        await using (var command = db.Database.GetDbConnection().CreateCommand())
        {
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = """
                SET NOCOUNT ON;
                DECLARE @t TABLE (Ord int PRIMARY KEY, Resource nvarchar(255) NOT NULL, Mode varchar(9) NOT NULL);
                INSERT INTO @t (Ord, Resource, Mode)
                SELECT CONVERT(int, j.[key]) + 1, j.value, CASE WHEN x.[key] IS NULL THEN 'Shared' ELSE 'Exclusive' END
                  FROM OPENJSON(@Resources) AS j
                  LEFT JOIN OPENJSON(@Exclusive) AS x ON x.value = j.value;
                DECLARE @ord int = 0, @count int = (SELECT COUNT(*) FROM @t), @resource nvarchar(255), @mode varchar(9), @code int = 0;
                DECLARE @until datetime2 = DATEADD(MILLISECOND, @LockTimeout, SYSUTCDATETIME());
                WHILE @ord < @count AND @code >= 0
                BEGIN
                    SET @ord += 1;
                    SELECT @resource = Resource, @mode = Mode FROM @t WHERE Ord = @ord;
                    EXEC @code = sp_getapplock @Resource = @resource, @LockMode = @mode,
                                               @LockOwner = 'Transaction', @LockTimeout = @LockTimeout;
                    SET @LockTimeout = CASE WHEN @Together = 0 THEN @OtherTimeout
                                            WHEN SYSUTCDATETIME() >= @until THEN 0
                                            ELSE DATEDIFF(MILLISECOND, SYSUTCDATETIME(), @until) END;
                END;
                SELECT @ord, @code;
                """;
            command.Parameters.Add(new SqlParameter("@Resources", SqlDbType.NVarChar, -1)
            {
                Value = System.Text.Json.JsonSerializer.Serialize(
                    sheets.Select(s => ResourceOf(documentId, s.SheetDefId, s.PeriodKey, s.SheetCopyId))),
            });
            command.Parameters.Add(new SqlParameter("@Exclusive", SqlDbType.NVarChar, -1)
            {
                Value = System.Text.Json.JsonSerializer.Serialize(
                    exclusive.Select(s => ResourceOf(documentId, s.SheetDefId, s.PeriodKey, s.SheetCopyId))),
            });
            command.Parameters.Add(new SqlParameter("@LockTimeout", SqlDbType.Int)
            {
                Value = (int)Math.Min(int.MaxValue, first.TotalMilliseconds),
            });
            command.Parameters.Add(new SqlParameter("@OtherTimeout", SqlDbType.Int)
            {
                Value = (int)Math.Min(int.MaxValue, others.TotalMilliseconds),
            });
            command.Parameters.Add(new SqlParameter("@Together", SqlDbType.Bit) { Value = together });
            command.CommandTimeout = (int)Math.Min(
                int.MaxValue / 2, Math.Ceiling(first.TotalSeconds) + (Math.Ceiling(others.TotalSeconds) * sheets.Count) + 15);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                (last, code) = (reader.GetInt32(0) - 1, reader.GetInt32(1));
            }
        }

        var sheet = sheets[last];
        var mode = exclusive.Contains(sheet) ? ExclusiveMode : SharedMode;
        ThrowIfRefused(
            code, ResourceOf(documentId, sheet.SheetDefId, sheet.PeriodKey, sheet.SheetCopyId), mode,
            () => together
                ? OtherMonthBusy(documentId, sheet, code)
                : Busy(documentId, sheet.SheetDefId, new PeriodKey(sheet.PeriodKey), mode, code));

        // Read by a statement that begins after the last lock (see EnterSharedAsync); the months with row locks come with it. A state of a
        // version without approval means nothing (WorkflowNoneQueries). ⛔ The hints: with a plan made for small tables the server worked out the version
        // of the month for the approvals of ALL documents, 267,875 pages for 13 states beside 1,300 others; with them it reads 258, whatever the
        // statistics say.
        var periods = sheets.Select(s => s.PeriodKey).Distinct().ToList();
        var asked = System.Text.Json.JsonSerializer.Serialize(periods);
        var found = await db.Database
            .SqlQuery<SheetStateOrRowLock>(
                $"""
                SELECT a.SheetDefId, a.SheetCopyId, a.PeriodKey, a.Status
                  FROM wf.ApprovalState AS a WITH (FORCESEEK (IX_ApprovalState_Document (DocumentId, PeriodKey)))
                 WHERE a.DocumentId = {documentId}
                   AND a.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({asked}) AS j)
                   AND NOT EXISTS (SELECT 1
                                     FROM doc.Document AS d
                                     JOIN cfg.TemplateVersion AS v WITH (FORCESEEK (PK_TemplateVersion (Id)))
                                       ON v.Id = CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, a.PeriodKey)
                                                      ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, a.PeriodKey) END
                                    WHERE d.Id = a.DocumentId AND v.WorkflowMode = {(byte)WorkflowMode.None})
                UNION ALL
                SELECT DISTINCT CAST(NULL AS int), CAST(NULL AS bigint), x.PeriodKey, CAST(NULL AS tinyint)
                  FROM doc.RowLock AS x
                 WHERE x.DocumentId = {documentId} AND x.ReleasedAt IS NULL
                   AND x.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({asked}) AS j)
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var states = new Dictionary<SheetPeriod, DocumentStatus>();
        foreach (var state in found)
        {
            if (state is { SheetDefId: { } sheetDefId, Status: { } status })
            {
                states.TryAdd(new SheetPeriod(sheetDefId, state.SheetCopyId, state.PeriodKey), (DocumentStatus)status);
            }
        }

        foreach (var period in periods)
        {
            _rowLocksSeen[(documentId, period)] = found.Exists(f => f.SheetDefId is null && f.PeriodKey == period);
        }

        return [.. sheets.Select(s => states.GetValueOrDefault(s, DocumentStatus.Draft))];
    }

    /// <inheritdoc />
    public Task EnterSubmitAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
    {
        ThrowIfGone(documentId);
        return AcquireAsync(documentId, sheetDefId, periodKey, null, ExclusiveMode, _lockTimeout, ct);
    }

    /// <inheritdoc />
    public Task<int?> EnterStructureAsync(long documentId, bool exclusive, CancellationToken ct)
        => EnterStructureForPeriodAsync(documentId, exclusive, periodKey: null, ct);

    /// <inheritdoc />
    public async Task<int?> EnterStructureForPeriodAsync(long documentId, bool exclusive, int? periodKey, CancellationToken ct)
    {
        var mode = exclusive ? ExclusiveMode : SharedMode;
        var resource = StructureResourceOf(documentId);
        var (code, version, migrating) = await GetAppLockAsync(resource, mode, documentId, _lockTimeout, ct, periodKey)
            .ConfigureAwait(false);

        // ⚠ Хто чекав, той і читає відмову: перенос — на записи документа, запис — на перенос.
        ThrowIfRefused(code, resource, mode, () => DocumentBusy(
            documentId, mode, code,
            exclusive ? "err.ECR-DOC-4091.documentBeingEdited" : "err.ECR-DOC-4091.structureChanging"));

        // ⛔ Б1 (P1-2): проєкт під незавершеним (або виконуваним) переносом версії — діапазони комірок уже частково на
        // колонках цільової версії, а версія проєкту ще стара. Писар (спільне блокування) відмовляє 409 ECR-DOC-4091.
        // Виняткове (сам перенос, видалення документа) не відмовляє: перенос мусить мати змогу довести справу до кінця.
        // Маркер приходить тим самим запитом, що й версія, — зайвого звернення до бази немає.
        if (migrating && !exclusive)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.SheetBusy,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Документ {documentId} належить проєкту, що переноситься на іншу версію шаблону: нічого не записано, повторіть після завершення."),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-4091.structureChanging",
                    ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                });
        }

        // ⛔ X8-05 (R6): документа під блокуванням уже немає — видалення (бере структуру
        // ВИНЯТКОВО, `DeleteDocumentHandler`) зафіксувалося, поки писар готував запит поза
        // транзакцією. Доти запис ішов далі (`EnsureUnchanged` пропускає `null`, стан аркуша
        // без рядка — `Draft`) і падав на FK 547 посеред транзакції — тобто 500, який клієнт
        // ще й повторював як минущий. Тепер наступне блокування аркуша чи шапки цього
        // документа відмовляє `404 ECR-DOC-0404`.
        // ⚠ Відмова — на НАСТУПНОМУ блокуванні, а не тут: `RowStore.EnsureTableInstancesAsync`
        // (матеріалізація, фонові прогони) бере лише структуру й для зниклого документа
        // законно нічого не створює.
        if (version is null)
        {
            _goneDocuments.Add(documentId);
        }

        return version;
    }

    /// <inheritdoc />
    public async Task EnterHeaderAsync(long documentId, bool exclusive, CancellationToken ct)
    {
        ThrowIfGone(documentId);
        var mode = exclusive ? ExclusiveMode : SharedMode;
        var resource = string.Create(CultureInfo.InvariantCulture, $"ecr:doc-header:{documentId}");
        var (code, _, _) = await GetAppLockAsync(resource, mode, versionOfDocument: null, _lockTimeout, ct).ConfigureAwait(false);

        // ⚠ Хто чекав, той і читає відмову: правка шапки — на подання, подання — на правку шапки.
        ThrowIfRefused(code, resource, mode, () => DocumentBusy(
            documentId, mode, code,
            exclusive ? "err.ECR-DOC-4091.sheetBeingSubmitted" : "err.ECR-DOC-4091.headerBeingEdited"));
    }

    private async Task AcquireAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, string mode, TimeSpan lockTimeout,
        CancellationToken ct)
    {
        var resource = ResourceOf(documentId, sheetDefId, periodKey.Value, sheetCopyId);
        var (code, _, _) = await GetAppLockAsync(resource, mode, versionOfDocument: null, lockTimeout, ct).ConfigureAwait(false);
        ThrowIfRefused(code, resource, mode, () => Busy(documentId, sheetDefId, periodKey, mode, code));
    }

    /// <summary><c>404 ECR-DOC-0404</c>, якщо під блокуванням структури документа вже не було (X8-05).</summary>
    private void ThrowIfGone(long documentId)
    {
        if (!_goneDocuments.Contains(documentId))
        {
            return;
        }

        throw new NotFoundException(
            ErrorCodes.DocumentNotFound,
            string.Create(CultureInfo.InvariantCulture, $"Документ {documentId} видалено: нічого не записано."),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-DOC-0404.document",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>
    /// A submission waited for another month of its sheet in vain. The sheet of the refusal is the person's own; what is busy is the month, so it
    /// is named; <see cref="Ecr.Application.Workflow.OtherMonthBusy"/> takes the name off for a person who may not see that month.
    /// </summary>
    private static ConcurrencyConflictException OtherMonthBusy(long documentId, SheetPeriod sheet, int code)
        => new(
            ErrorCodes.SheetBusy,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Month {sheet.PeriodKey} of sheet {sheet.SheetDefId} of document {documentId} is busy (sp_getapplock = {code})."),
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-4091.otherMonthBusy",
                ["month"] = string.Create(CultureInfo.InvariantCulture, $"{sheet.PeriodKey % 100:00}.{sheet.PeriodKey / 100}"),
                ["sheetDefId"] = sheet.SheetDefId.ToString(CultureInfo.InvariantCulture),
                ["periodKey"] = sheet.PeriodKey.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Від'ємний код <c>sp_getapplock</c> — виняток; 0 і 1 — блокування взято.</summary>
    private static void ThrowIfRefused(int code, string resource, string mode, Func<Exception> busy)
    {
        if (code is LockTimedOut or LockDeadlockVictim)
        {
            throw busy();
        }

        if (code < 0)
        {
            // ⚠ Решта від'ємних кодів (-2 — запит скасовано, -999 — помилка
            // параметрів) — не «зайнято», а збій, і вдавати його
            // зрозумілою відмовою означало б сховати дефект.
            throw new InvalidOperationException(
                $"Could not take lock '{resource}' ({mode}): sp_getapplock returned {code}.");
        }
    }

    /// <summary>
    /// <c>sp_getapplock</c> з власником <c>Transaction</c>; повертає його код і — якщо задано
    /// <paramref name="versionOfDocument"/> і блокування взято — <c>Project.TemplateVersionId</c>
    /// цього документа.
    /// </summary>
    /// <remarks>
    /// ⚠ Одним пакетом, тобто одним зверненням: версія читається ОКРЕМИМ оператором
    /// після <c>EXEC</c>, а під RCSI знімок береться на початку оператора — тож він
    /// бачить перенос, що зафіксувався, поки ми чекали на блокування.
    /// </remarks>
    private async Task<(int Code, int? Version, bool Migrating)> GetAppLockAsync(
        string resource, string mode, long? versionOfDocument, TimeSpan lockTimeout, CancellationToken ct, int? periodKey = null)
    {
        var transaction = db.Database.CurrentTransaction
                          ?? throw new InvalidOperationException(
                              "The sheet or document lock is taken only inside a transaction: " +
                              "outside one it would be released immediately and protect nothing.");

        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandType = CommandType.Text;
        command.CommandText = """
            DECLARE @code int;
            EXEC @code = sp_getapplock @Resource = @Resource, @LockMode = @LockMode,
                                       @LockOwner = 'Transaction', @LockTimeout = @LockTimeout;
            SET @Result = @code;
            IF @code >= 0 AND @DocumentId IS NOT NULL
                -- ✎ B74 P3 (D-576): без періоду — чинна версія ПАРИ проєкт × шаблон документа; без пари — проєкту.
                SELECT @Version = CASE WHEN @PeriodKey IS NULL
                                       THEN COALESCE((SELECT pt.CurrentTemplateVersionId FROM doc.ProjectTemplate pt
                                                      WHERE pt.ProjectId = d.ProjectId AND pt.TemplateId = d.TemplateId),
                                                     p.TemplateVersionId)
                                       WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, @PeriodKey)
                                       ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, @PeriodKey) END,
                       @Migrating = CASE WHEN p.ExternalSettingsJson LIKE '%"migratingTo"%' THEN 1 ELSE 0 END
                FROM   doc.Document d
                JOIN   doc.Project  p ON p.Id = d.ProjectId
                WHERE  d.Id = @DocumentId;
            """;

        command.Parameters.Add(new SqlParameter("@Resource", SqlDbType.NVarChar, 255) { Value = resource });
        command.Parameters.Add(new SqlParameter("@LockMode", SqlDbType.VarChar, 32) { Value = mode });
        command.Parameters.Add(new SqlParameter("@LockTimeout", SqlDbType.Int)
        {
            Value = (int)Math.Min(int.MaxValue, lockTimeout.TotalMilliseconds),
        });
        command.Parameters.Add(new SqlParameter("@DocumentId", SqlDbType.BigInt)
        {
            Value = versionOfDocument is { } id ? id : DBNull.Value,
        });
        command.Parameters.Add(new SqlParameter("@PeriodKey", SqlDbType.Int)
        {
            Value = periodKey is { } period ? period : DBNull.Value,
        });
        var result = new SqlParameter("@Result", SqlDbType.Int) { Direction = ParameterDirection.Output };
        var version = new SqlParameter("@Version", SqlDbType.Int) { Direction = ParameterDirection.Output };
        var migrating = new SqlParameter("@Migrating", SqlDbType.Int) { Direction = ParameterDirection.Output };
        command.Parameters.Add(result);
        command.Parameters.Add(version);
        command.Parameters.Add(migrating);

        // ⚠ Таймаут команди — більший за таймаут блокування: інакше клієнт
        // обірвав би очікування раніше, ніж сервер відповів би кодом відмови.
        command.CommandTimeout = (int)Math.Ceiling(lockTimeout.TotalSeconds) + 15;

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        // 0 — узято одразу, 1 — узято після очікування; від'ємне — відмова.
        return ((int)result.Value!, version.Value is int v ? v : null, migrating.Value is 1);
    }

    /// <summary>Відмова «документ зайнятий» для блокувань рівня документа — <c>409 ECR-DOC-4091</c>.</summary>
    private static ConcurrencyConflictException DocumentBusy(long documentId, string mode, int code, string messageKey)
        => new(
            ErrorCodes.SheetBusy,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Документ {documentId} зайнятий ({mode}, sp_getapplock = {code}): повторіть дію за мить."),
            new Dictionary<string, object?>
            {
                ["messageKey"] = messageKey,
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Відмова «аркуш зайнятий» — <c>409 ECR-DOC-4091</c>.</summary>
    /// <remarks>
    /// ⛔ Що було. Тайм-аут очікування віддавався голим
    /// <c>InvalidOperationException</c>, тобто <c>500 ECR-SYS-0500</c> «зверніться
    /// до адміністратора» — на стан, який за секунду минає сам: подання ЦЬОГО
    /// аркуша ще не закінчилось (<c>SheetEditGateTimeoutTests</c>).
    ///
    /// ⚠ 409, а не 423 чи 503. <c>423</c> у цьому API вже означає заблокований
    /// обліковий запис (<c>ECR-AUTH-0423</c>), <c>503</c> — несправний сервіс; а тут
    /// запит розминувся з чужою дією над ТИМ САМИМ ресурсом — те саме сімейство, що
    /// <c>ECR-CELL-0409</c>, і повтор за мить його знімає.
    ///
    /// ⚠ <see cref="ConcurrencyConflictException"/>, а не <c>TimeoutException</c>:
    /// останній стратегія повторів EF вважає транзієнтним і повторила б усе тіло
    /// транзакції, тобто очікування помножилося б на число повторів.
    ///
    /// ⚠ Жертва дедлоку (-3) — та сама відмова: для людини це той самий стан
    /// «зайнято, повторіть», а транзакція однаково відкочується.
    /// </remarks>
    private static ConcurrencyConflictException Busy(
        long documentId, int sheetDefId, PeriodKey periodKey, string mode, int code)
    {
        // ⚠ Хто ЧЕКАВ, той і читає відмову: правка чи перерахунок (спільне)
        // чекали на подання, а подання (виняткове) — на правку чи перерахунок.
        var messageKey = mode == ExclusiveMode
            ? "err.ECR-DOC-4091.sheetBeingEdited"
            : "err.ECR-DOC-4091.sheetBeingSubmitted";

        return new ConcurrencyConflictException(
            ErrorCodes.SheetBusy,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Аркуш {sheetDefId} документа {documentId} за період {periodKey.Value} зайнятий " +
                $"({mode}, sp_getapplock = {code}): повторіть дію за мить."),
            new Dictionary<string, object?>
            {
                ["messageKey"] = messageKey,
                ["sheetDefId"] = sheetDefId.ToString(CultureInfo.InvariantCulture),
                ["periodKey"] = periodKey.Value.ToString(CultureInfo.InvariantCulture),
            });
    }
}

/// <summary>Налаштування <see cref="SheetEditGate"/>.</summary>
/// <param name="LockTimeout">Скільки чекати на блокування аркуша.</param>
/// <remarks>
/// ⚠ Подання триває секунди (валідація + зріз). Тридцять секунд — з великим
/// запасом; довше — це вже не черга, а щось зависле, і тоді чесніше відмовити,
/// ніж тримати запит нескінченно. Задається <c>Database:SheetLockTimeoutSeconds</c>;
/// тест підміняє запис у контейнері, щоб не чекати пів хвилини.
/// </remarks>
public sealed record SheetEditGatePolicy(TimeSpan LockTimeout)
{
    /// <summary>Типове очікування, секунд.</summary>
    public const int DefaultLockTimeoutSeconds = 30;

    /// <summary>Default of <see cref="OtherMonthsTimeout"/>, seconds.</summary>
    public const int DefaultOtherMonthsTimeoutSeconds = 3;

    /// <summary>
    /// How long a submission that holds its month waits for the other months of the sheet, all together
    /// (<c>Database:SheetOtherMonthsTimeoutSeconds</c>). Short: edits of the held month wait for it meanwhile.
    /// </summary>
    public TimeSpan OtherMonthsTimeout { get; init; } = TimeSpan.FromSeconds(DefaultOtherMonthsTimeoutSeconds);

    /// <summary>Типові налаштування.</summary>
    public static SheetEditGatePolicy Default { get; } = new(TimeSpan.FromSeconds(DefaultLockTimeoutSeconds));
}
