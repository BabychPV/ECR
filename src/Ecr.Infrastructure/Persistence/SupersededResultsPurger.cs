// src/Ecr.Infrastructure/Persistence/SupersededResultsPurger.cs
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Спільне ядро прибирання прогонів, що перестали бути актуальними (Q-17; <c>D-560</c> / PSS-01): швидкий шлях після
/// перемикання (<see cref="CalculationResultStore.PurgeSupersededRunsAsync"/>) і нічна задача
/// (<c>SupersededResultsSweepJob</c>).
/// </summary>
/// <remarks>
/// ⛔ Інваріант (<c>D-560</c>): для «документ × період» лишається лише ОСТАННІЙ ланцюг — актуальний (<c>Current</c>)
/// прогін зі своїми результатами, кроками й входами, і прогони, що ще рахуються (<c>Running</c>). Прогін, що
/// підлягає прибиранню (<see cref="EligibleSql"/>), зникає ПОВНІСТЮ: рядки <c>calc.CalculationResult</c>,
/// <c>calc.CalculationStep</c>, <c>calc.CalculationInput</c> і сам рядок <c>calc.CalculationRun</c>.
/// <para>
/// ⛔ <c>Current</c> і <c>Running</c> не чіпаються НІКОЛИ: умова <see cref="EligibleSql"/> стоїть у КОЖНОМУ операторі
/// <c>DELETE</c> (атомарно з ним), а не лише у виборі кандидатів, тож прогін, що став актуальним між вибором і
/// видаленням, уціліє. Новий прогін стає актуальним лише на успіху (одна транзакція перемикання), тож період ніколи
/// не лишається без результату — і під час перерахунку теж.
/// </para>
/// <para>
/// ⚠ Дві форми пакета. (1) Основна — ЗА ПРОГОНОМ: <c>DELETE TOP (@batch) … WHERE CalculationRunId = @run</c> по
/// індексу з провідним <c>CalculationRunId</c> (<c>IX_CalculationResult_Run</c>, <c>IX_CalculationStep_Run</c>,
/// <c>IX_CalculationInput_Run</c>, <c>07-partition-tables.sql</c>), далі рядок прогону. Ті самі індекси роблять
/// дешевою перевірку FK при видаленні рядка прогону: без них SQL Server сканував би всю
/// <c>calc.CalculationStep</c> на кожен прогін блокувальним читанням. (2) Запасна — keyset по кластерному ключу
/// <c>(PeriodKey, Id)</c>, лише рядки (рядок прогону лишається), коли індексів немає (база без повторного
/// <c>07-partition-tables.sql</c>). Кожен пакет — окрема коротка транзакція (autocommit); <c>DEADLOCK_PRIORITY LOW</c>,
/// <c>LOCK_TIMEOUT</c> 5 с, жертва взаємного блокування або таймауту повторюється 3 рази.
/// </para>
/// </remarks>
internal sealed partial class SupersededResultsPurger(
    EcrDbContext db, SupersededPurgeOptions options, IClock clock, ILogger logger)
{
    /// <summary>Таблиці під правилом, у порядку видалення; перша — результати.</summary>
    internal const string ResultTable = "calc.CalculationResult";

    internal const string StepTable = "calc.CalculationStep";

    internal const string InputTable = "calc.CalculationInput";

    /// <summary>✎ R3 F2: row statuses of the run — purged with its results whatever <c>IncludeTrace</c> says (no PK by Id: run form only).</summary>
    internal const string RowStatusTable = "calc.CalculationRowStatus";

    /// <summary>Рядки самих прогонів (ключ підсумку видалень).</summary>
    internal const string RunTable = "calc.CalculationRun";

    private const int DeadlockVictimError = 1205;

    private const int LockTimeoutError = 1222;

    private const int ForeignKeyViolationError = 547;

    private const int Attempts = 3;

    /// <summary>How long a purge waits for a submission of the same sheet: at each sheet; a submission in the queue behind it waits as long.</summary>
    private static readonly TimeSpan SubmissionWait = TimeSpan.FromSeconds(2);

    /// <summary>Статуси, чиї рядки не чіпає ніколи: актуальний і той, що ще рахується.</summary>
    internal const string KeepStatusesSql = "N'Current', N'Running'";

    /// <summary>Параметр умови <see cref="EligibleSql"/>: старт <c>Failed</c>-прогону раніше за цю мить.</summary>
    internal const string FailedBeforeParameter = "@failedBefore";

    /// <summary>
    /// Умова «прогін <paramref name="alias"/> підлягає прибиранню» (<c>D-560</c>). Параметр
    /// <see cref="FailedBeforeParameter"/>.
    /// </summary>
    /// <param name="alias">Псевдонім <c>calc.CalculationRun</c> у запиті.</param>
    /// <remarks>
    /// <list type="bullet">
    /// <item>✎ 24.12 (owner): the run of a submission that waits for its decision stays (<see cref="OfSubmissionSql(string)"/>).</item>
    /// <item><c>Superseded</c> — завжди: стан кінцевий (назад у <c>Current</c> не повертається) і за побудовою старіший
    /// за актуальний — його витіснив новіший прогін або новіший уже був актуальним (відмова «старіший за актуальний»).</item>
    /// <item><c>Failed</c> — лише коли (а) для того самого «документ × період» є НОВІШИЙ <c>Current</c> за будь-якою
    /// віссю: того самого документа (рівно, з <c>NULL</c>) або прогін усього проєкту (<c>DocumentId IS NULL</c>), що
    /// покриває документ; і (б) прогін стартував раніше за <see cref="SupersededPurgeOptions.FailedRunGrace"/>.
    /// Актуальним такий прогін уже не стане: <c>SwitchCurrentRunAsync</c> перечитує статус під <c>UPDLOCK</c> і відмовляє
    /// всьому, що не <c>Running</c>. (б) — додаткова страховка. <c>Failed</c> без новішого <c>Current</c> (остання
    /// спроба; або актуального немає зовсім) лишається — це єдина діагностика ланцюга.
    /// ✎ fx-calc-issues-purge AC-1: прогін суб'єкта розрахунку (<c>ProjectId</c> NULL) — та сама умова за віссю
    /// «суб'єкт × період» (<c>CalcSubjectId</c>, <c>IX_CalculationRun_CalcSubject</c>): без неї <c>Failed</c>-прогони суб'єктів
    /// (і їхні рядки <c>calc.CalculationIssue</c> відхилених рядків) не прибиралися ніколи.</item>
    /// <item><c>Current</c>, <c>Running</c> і будь-який інший статус — ніколи.</item>
    /// </list>
    /// </remarks>
    internal static string EligibleSql(string alias) => $"""
        (({alias}.Status = N'Superseded' AND NOT {OfSubmissionSql(alias)}) OR {FailedSql(alias)})
        """;

    private static string FailedSql(string alias) => $"""
        ({alias}.Status = N'Failed'
             AND {alias}.StartedAt < {FailedBeforeParameter}
             AND (EXISTS (SELECT 1 FROM calc.CalculationRun AS cu
                           WHERE cu.Status = N'Current'
                             AND cu.ProjectId = {alias}.ProjectId
                             AND cu.Id > {alias}.Id
                             AND (cu.PeriodKey = {alias}.PeriodKey OR (cu.PeriodKey IS NULL AND {alias}.PeriodKey IS NULL))
                             AND (cu.DocumentId = {alias}.DocumentId OR cu.DocumentId IS NULL))
                  OR EXISTS (SELECT 1 FROM calc.CalculationRun AS cs
                              WHERE cs.Status = N'Current'
                                AND cs.CalcSubjectId = {alias}.CalcSubjectId
                                AND cs.PeriodKey = {alias}.PeriodKey
                                AND cs.Id > {alias}.Id)))
        """;

    /// <summary>
    /// The run <paramref name="alias"/> was the current one when a sheet was submitted that still waits for its decision: the person who
    /// approves compares the present results with it (the owner, 24.12: an exception to <c>D-560</c>).
    /// </summary>
    /// <param name="alias">Alias of <c>calc.CalculationRun</c> in the query.</param>
    /// <remarks>
    /// One run per submitted sheet and month: of those finished by the submission, of the document or of the whole project, the one with the
    /// greatest number, since only a newer run takes over (a run that was refused as an older one may finish later and was never current).
    /// Nothing is written: an approval, a return, a recall or a new submission changes the state of the sheet, and the run is cleaned up by
    /// the next pass. A run of the whole project stays whole while any sheet submitted on it waits; recalculation makes no such runs any
    /// more (a project is handed out to its documents), only old ones can be met.
    /// </remarks>
    internal static string OfSubmissionSql(string alias)
        => $"({OfSubmissionSql(alias, $"sa.DocumentId = {alias}.DocumentId")} OR {OfSubmissionSql(alias, $"{alias}.DocumentId IS NULL")})";

    /// <summary>One axis at a time, or a run of a document has no seek for its sheets; newer runs are the end of the key.</summary>
    private static string OfSubmissionSql(string alias, string axis) => $"""
        EXISTS (SELECT 1 FROM wf.ApprovalState AS sa
                  JOIN doc.Document AS sd ON sd.Id = sa.DocumentId AND sd.ProjectId = {alias}.ProjectId
                 WHERE {axis} AND sa.PeriodKey = {alias}.PeriodKey
                   AND sa.Status = {(int)Domain.Enums.DocumentStatus.Submitted} AND {alias}.FinishedAt <= sa.SubmittedAt
                   AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS nx WITH (FORCESEEK (PK_CalculationRun (Id)))
                                    WHERE nx.ProjectId = {alias}.ProjectId AND (nx.DocumentId = sa.DocumentId OR nx.DocumentId IS NULL)
                                      AND nx.PeriodKey = {alias}.PeriodKey AND nx.Id > {alias}.Id
                                      AND nx.Status IN (N'Current', N'Superseded') AND nx.FinishedAt <= sa.SubmittedAt))
        """;

    /// <summary>
    /// All the runs <see cref="OfSubmissionSql(string)"/> keeps, as one set (column <c>Value</c>): the newest one finished by each
    /// submission that waits. For a question about all runs: asked run by run it grew with runs x submissions.
    /// </summary>
    internal static readonly string KeptRunsSql = $"""
        SELECT MAX(k.RunId) AS [Value]
          FROM ({RunsBySubmissionSql("r.DocumentId = sa.DocumentId")}
                UNION ALL
                {RunsBySubmissionSql("r.DocumentId IS NULL")}) AS k
         GROUP BY k.StateId
        """;

    private static string RunsBySubmissionSql(string axis) => $"""
        SELECT sa.Id AS StateId, r.Id AS RunId
          FROM wf.ApprovalState AS sa
          JOIN doc.Document AS sd ON sd.Id = sa.DocumentId
          JOIN calc.CalculationRun AS r ON r.ProjectId = sd.ProjectId AND r.PeriodKey = sa.PeriodKey AND {axis}
         WHERE sa.Status = {(int)Domain.Enums.DocumentStatus.Submitted} AND r.Status IN (N'Current', N'Superseded')
           AND r.FinishedAt <= sa.SubmittedAt
        """;

    /// <summary><see cref="EligibleSql"/> for a question about all runs (alias <c>ru</c>). A failed run is never among the kept ones.</summary>
    private static string EligibleOfAllSql => $"""
        (ru.Status = N'Superseded' OR {FailedSql("ru")})
         AND NOT EXISTS (SELECT 1 FROM ({KeptRunsSql}) AS kept WHERE kept.[Value] = ru.Id)
        """;

    /// <summary>Таблиці, які зачіпає правило, з урахуванням <see cref="SupersededPurgeOptions.IncludeTrace"/>.</summary>
    internal IReadOnlyList<string> Tables
        => options.IncludeTrace ? [ResultTable, StepTable, InputTable] : [ResultTable];

    /// <summary>Чи видаляється й рядок прогону: лише разом із кроками й входами (на нього посилаються FK).</summary>
    internal bool DeletesRunRows => options.IncludeTrace;

    /// <summary>Лічильник пакетів, що спільно витрачається кількома таблицями й прогонами одного проходу.</summary>
    internal sealed class Budget(int batches)
    {
        /// <summary>Скільки пакетів лишилося.</summary>
        public int Remaining { get; set; } = batches;

        /// <summary>Скільки пакетів виконано.</summary>
        public int Done { get; set; }

        /// <summary>Чи проходу вказано зупинитися (журнал, скасування користувачем тощо).</summary>
        public bool Stopped { get; set; }

        /// <summary>Причина зупинки.</summary>
        public string? StopReason { get; set; }

        /// <summary>Чи можна виконати ще один пакет.</summary>
        public bool CanContinue => Remaining > 0 && !Stopped;
    }

    /// <summary>Прогін-кандидат нічного проходу.</summary>
    /// <param name="RunId">Прогін.</param>
    /// <param name="PeriodKey">Період; <c>0</c> — прогін без періоду.</param>
    /// <param name="Status">Статус на момент вибору.</param>
    internal sealed record EligibleRun(long RunId, int PeriodKey, string Status);

    /// <summary>Що прибрано в одного прогону.</summary>
    internal sealed class RunPurge
    {
        /// <summary>Видалено рядків за таблицями.</summary>
        public Dictionary<string, long> Deleted { get; } = new(StringComparer.Ordinal);

        /// <summary>Чи видалено сам рядок <c>calc.CalculationRun</c>.</summary>
        public bool RunDeleted { get; set; }

        /// <summary>Чи прогін доїдено (інакше бюджет/стоп обірвав посередині; наступний прохід продовжить).</summary>
        public bool Complete { get; set; }

        /// <summary>A submission is going on that may need this run: nothing of it was touched, the next pass asks again.</summary>
        public bool Postponed { get; set; }

        /// <summary>Скільки рядків видалено всього (без рядка прогону).</summary>
        public long Rows => Deleted.Values.Sum();
    }

    /// <summary>
    /// Чи є індекси з провідним <c>CalculationRunId</c> на всіх трьох таблицях (<c>07-partition-tables.sql</c>).
    /// </summary>
    internal async Task<bool> RunIndexesPresentAsync(CancellationToken ct)
    {
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);
        await using var command = CreateCommand(
            """
            SELECT COUNT(DISTINCT i.object_id)
              FROM sys.indexes AS i
              JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1
              JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
             WHERE i.object_id IN (OBJECT_ID(N'calc.CalculationResult'), OBJECT_ID(N'calc.CalculationStep'),
                                   OBJECT_ID(N'calc.CalculationInput'))
               AND c.name = N'CalculationRunId' AND i.is_disabled = 0 AND i.has_filter = 0;
            """,
            []);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) == 3;
    }

    /// <summary>Прогони, що підлягають прибиранню, від найстаршого.</summary>
    internal async Task<List<EligibleRun>> ListEligibleRunsAsync(CancellationToken ct)
    {
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);
        await using var command = CreateCommand(
            $"SELECT ru.Id, ISNULL(ru.PeriodKey, 0), ru.Status FROM calc.CalculationRun AS ru WHERE {EligibleOfAllSql} ORDER BY ru.Id;",
            [FailedBefore()]);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var runs = new List<EligibleRun>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            runs.Add(new EligibleRun(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2)));
        }

        return runs;
    }

    /// <summary>Скільки рядків таблиці належить прогонам, що підлягають прибиранню (dry-run, по індексу прогону).</summary>
    internal async Task<long> CountEligibleRowsAsync(string table, CancellationToken ct)
    {
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);
        await using var command = CreateCommand(
            $"""
            SELECT COUNT_BIG(*) FROM {table} AS t WITH (FORCESEEK)
             WHERE t.CalculationRunId IN (SELECT ru.Id FROM calc.CalculationRun AS ru WHERE {EligibleOfAllSql});
            """,
            [FailedBefore()]);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Прибирає ОДИН прогін: рядки таблиць пакетами за індексом прогону, далі (з <see cref="DeletesRunRows"/>) сам рядок
    /// прогону. Кожен оператор перевіряє <see cref="EligibleSql"/> заново.
    /// </summary>
    /// <param name="runId">Прогін.</param>
    /// <param name="budget">Спільний бюджет пакетів.</param>
    /// <param name="betweenBatches">Перевірка між пакетами (журнал, CHECKPOINT); <c>false</c> — зупинитися.</param>
    /// <param name="ct">Скасування.</param>
    internal async Task<RunPurge> PurgeRunAsync(
        long runId, Budget budget, Func<CancellationToken, Task<bool>>? betweenBatches, CancellationToken ct)
    {
        var purge = new RunPurge();
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);

        if (!await NoSubmissionPendingAsync(runId, ct).ConfigureAwait(false))
        {
            purge.Postponed = true;
            return purge;
        }

        foreach (var table in Tables.Append(RowStatusTable))
        {
            var sql = $"""
                SET DEADLOCK_PRIORITY LOW;
                SET LOCK_TIMEOUT 5000;
                DELETE TOP (@batch) t FROM {table} AS t WITH (FORCESEEK)
                 WHERE t.CalculationRunId = @run
                   AND EXISTS (SELECT 1 FROM calc.CalculationRun AS ru WHERE ru.Id = @run AND {EligibleSql("ru")});
                SELECT @@ROWCOUNT;
                """;

            while (true)
            {
                if (!budget.CanContinue)
                {
                    return purge;
                }

                var deleted = await ExecuteCountAsync(
                        sql,
                        () =>
                        [
                            new SqlParameter("@batch", SqlDbType.Int) { Value = options.BatchSize },
                            new SqlParameter("@run", SqlDbType.BigInt) { Value = runId },
                            FailedBefore(),
                        ],
                        ct)
                    .ConfigureAwait(false);

                if (deleted > 0)
                {
                    purge.Deleted[table] = purge.Deleted.GetValueOrDefault(table) + deleted;
                    budget.Remaining--;
                    budget.Done++;
                    LogBatch(logger, table, runId, deleted);

                    // A portion that is not full was the last one of the table: there is nothing to let others in between.
                    if (!await AfterBatchAsync(budget, betweenBatches, ct, pause: deleted >= options.BatchSize).ConfigureAwait(false))
                    {
                        return purge;
                    }
                }

                // Неповний пакет — рядків прогону в таблиці більше немає (нових не з'явиться: прогін кінцевий).
                if (deleted < options.BatchSize)
                {
                    break;
                }
            }
        }

        if (DeletesRunRows)
        {
            if (!budget.CanContinue)
            {
                return purge;
            }

            // Рядок прогону — теж пакет бюджету: прохід лишається обмеженим і на базі, де рядків уже немає, а
            // прогонів-«оболонок» тисячі (прибирання до D-560 лишало рядки calc.CalculationRun).
            purge.RunDeleted = await DeleteRunRowAsync(runId, ct).ConfigureAwait(false);
            budget.Remaining--;
            budget.Done++;
        }

        purge.Complete = true;
        return purge;
    }

    /// <summary>
    /// Before the first delete of a run: waits for the submissions of its sheets that are going on. <c>false</c>: one of them still holds its
    /// sheet, the run is left whole for the next pass.
    /// </summary>
    /// <remarks>
    /// ⛔ A submission takes its moment and commits later. Until then nobody sees it (<see cref="OfSubmissionSql(string)"/>), and the run it was made
    /// on could lose its first batches; the condition of the next batch would then keep the rest as if it were whole. The submission holds
    /// the lock of its sheet from before that moment to its commit (<see cref="SheetEditGate.ResourceOf"/>); here the same locks are taken
    /// shared, as an edit does, one after the other, each released at once: every statement after that sees what was committed. A submission that begins later has
    /// a later moment than the end of the run that took over, so it is made on that one and not on this.
    /// <para>
    /// Sheets of the month of the run that have a table there: only on them can a result of the run be shown. The deletes go on in batches
    /// after it: one transaction for all rows of a run would hold thousands of locks on the table that everybody reads.
    /// </para>
    /// </remarks>
    private async Task<bool> NoSubmissionPendingAsync(long runId, CancellationToken ct)
    {
        var refused = await ExecuteCountAsync(
                $"""
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                SET DEADLOCK_PRIORITY LOW;
                SET LOCK_TIMEOUT 5000;
                DECLARE @sheet TABLE (N int IDENTITY NOT NULL PRIMARY KEY, Resource nvarchar(255) NOT NULL);
                INSERT INTO @sheet (Resource)
                SELECT s.Resource
                  FROM (SELECT DISTINCT {SheetEditGate.ResourceSql("ti.DocumentId", "td.SheetDefId", "ti.PeriodKey", "ti.SheetCopyId")} AS Resource
                          FROM calc.CalculationRun AS ru
                          JOIN doc.Document AS d ON d.ProjectId = ru.ProjectId AND (d.Id = ru.DocumentId OR ru.DocumentId IS NULL)
                          JOIN doc.TableInstance AS ti ON ti.PeriodKey = ru.PeriodKey AND ti.DocumentId = d.Id
                          JOIN cfg.TableDef AS td ON td.Id = ti.TableDefId
                         WHERE ru.Id = @run AND ru.Status = N'Superseded') AS s
                 ORDER BY s.Resource;
                DECLARE @n int = 1, @code int = 0, @resource nvarchar(255) = (SELECT Resource FROM @sheet WHERE N = 1);
                WHILE @code >= 0 AND @resource IS NOT NULL
                BEGIN
                    BEGIN TRANSACTION;
                    EXEC @code = sp_getapplock @Resource = @resource, @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = @wait;
                    COMMIT TRANSACTION;
                    SET @n += 1;
                    SET @resource = (SELECT Resource FROM @sheet WHERE N = @n);
                END;
                SELECT CASE WHEN @code < 0 THEN 1 ELSE 0 END;
                """,
                () =>
                [
                    new SqlParameter("@run", SqlDbType.BigInt) { Value = runId },
                    new SqlParameter("@wait", SqlDbType.Int) { Value = (int)SubmissionWait.TotalMilliseconds },
                ],
                ct)
            .ConfigureAwait(false);
        if (refused == 0)
        {
            return true;
        }

        LogRunPostponed(logger, runId);
        return false;
    }

    /// <summary>
    /// Рядок <c>calc.CalculationRun</c> — лише якщо прогін досі підлягає прибиранню. FK (кроки, входи, результати)
    /// перевіряється по індексах прогону; лишився рядок — <c>547</c>, прогін лишається до наступного проходу.
    /// ✎ P-1124: проблеми розрахунку прогону (<c>FK_CIssue_Run</c>) — тим самим пакетом перед ним і за тією самою умовою.
    /// </summary>
    private async Task<bool> DeleteRunRowAsync(long runId, CancellationToken ct)
    {
        try
        {
            var deleted = await ExecuteCountAsync(
                    $"""
                    SET DEADLOCK_PRIORITY LOW;
                    SET LOCK_TIMEOUT 5000;
                    {CalculationIssueRunCleanup.DeleteForRunSql(EligibleSql("ru"))}
                    DELETE ru FROM calc.CalculationRun AS ru WHERE ru.Id = @run AND {EligibleSql("ru")};
                    SELECT @@ROWCOUNT;
                    """,
                    () => [new SqlParameter("@run", SqlDbType.BigInt) { Value = runId }, FailedBefore()],
                    ct)
                .ConfigureAwait(false);
            return deleted > 0;
        }
        catch (SqlException ex) when (ex.Number == ForeignKeyViolationError)
        {
            LogRunRowKept(logger, runId);
            return false;
        }
    }

    /// <summary>
    /// Швидкий шлях: прибирає прогони, які щойно замінило перемикання. Повертає скільки рядків видалено (без рядків
    /// самих прогонів).
    /// </summary>
    /// <param name="runs">Прогони з перемикання.</param>
    /// <param name="ct">Скасування.</param>
    internal async Task<int> PurgeRunsAsync(IReadOnlyList<SupersededRun> runs, CancellationToken ct)
    {
        // ✎ D-560: власна мала стеля швидкого шляху; накопиченого він не чіпає (лише передані прогони).
        var budget = new Budget(SupersededPurgeOptions.FastPathMaxBatches);
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);

        if (await RunIndexesPresentAsync(ct).ConfigureAwait(false))
        {
            long rows = 0;
            foreach (var runId in runs.Select(r => r.RunId).Distinct().Order())
            {
                var purge = await PurgeRunAsync(runId, budget, betweenBatches: null, ct).ConfigureAwait(false);
                rows += purge.Rows;
                if (purge.Complete)
                {
                    LogRunPurged(logger, runId, purge.Rows, purge.RunDeleted);
                }

                if (!budget.CanContinue)
                {
                    break;
                }
            }

            return (int)Math.Min(int.MaxValue, rows);
        }

        LogRunIndexesMissing(logger);
        return await PurgeRunsKeysetAsync(runs, budget, ct).ConfigureAwait(false);
    }

    /// <summary>Запасна форма швидкого шляху (індексів прогону немає): лише рядки, keyset по кластерному ключу.</summary>
    private async Task<int> PurgeRunsKeysetAsync(IReadOnlyList<SupersededRun> runs, Budget budget, CancellationToken ct)
    {
        var total = 0;
        foreach (var group in runs.GroupBy(r => (r.PeriodKey, r.DocumentId)))
        {
            var runIds = await WithoutSubmissionPendingAsync(group.Select(r => r.RunId).Distinct().Order(), ct).ConfigureAwait(false);
            if (runIds.Count == 0)
            {
                continue;
            }

            foreach (var table in Tables)
            {
                if (budget.Remaining <= 0)
                {
                    return total;
                }

                var parameters = new List<SqlParameter>(runIds.Count + 1);
                var ids = new StringBuilder();
                for (var i = 0; i < runIds.Count; i++)
                {
                    ids.Append(i == 0 ? "@r" : ",@r").Append(i.ToString(CultureInfo.InvariantCulture));
                    parameters.Add(new SqlParameter("@r" + i.ToString(CultureInfo.InvariantCulture), SqlDbType.BigInt)
                    {
                        Value = runIds[i],
                    });
                }

                // ⚠ Для результатів документного прогону - ще DocumentId: seek по IX_CalculationResult_DocRun
                // (PeriodKey, DocumentId, CalculationRunId). Кроки й входи цього індексу не мають - кластерне вікно.
                var where = new StringBuilder($"t.CalculationRunId IN ({ids})");
                if (group.Key.DocumentId is { } documentId && table == ResultTable)
                {
                    where.Append(" AND t.DocumentId = @doc");
                    parameters.Add(new SqlParameter("@doc", SqlDbType.BigInt) { Value = documentId });
                }

                // Страховка: навіть якщо виклик помилково передав актуальний прогін, його рядки не видаляються.
                where.Append(" AND ").Append(EligibleRowWhere);

                total += (int)await DeleteKeysetAsync(
                        table, group.Key.PeriodKey, where.ToString(), parameters, budget, betweenBatches: null, ct)
                    .ConfigureAwait(false);
            }
        }

        return total;
    }

    /// <summary>
    /// Крок нічного проходу в запасній формі (індексів прогону немає) для однієї таблиці й партиції: рядки прогонів, що
    /// підлягають прибиранню (<see cref="EligibleSql"/>).
    /// </summary>
    /// <param name="table">Table.</param>
    /// <param name="periodKey">Partition.</param>
    /// <param name="runIds">Runs that no submission going on may need (<see cref="WithoutSubmissionPendingAsync"/>); no other one is touched.</param>
    /// <param name="budget">Budget of batches.</param>
    /// <param name="betweenBatches">Check between the batches.</param>
    /// <param name="ct">Cancellation token.</param>
    internal Task<long> DeleteNonCurrentAsync(
        string table, int periodKey, IReadOnlyList<long> runIds, Budget budget, Func<CancellationToken, Task<bool>>? betweenBatches,
        CancellationToken ct)
        => DeleteKeysetAsync(
            table, periodKey, $"t.CalculationRunId IN (SELECT CAST(a.[value] AS bigint) FROM OPENJSON(@runs) AS a) AND {EligibleRowWhere}",
            [new SqlParameter("@runs", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(runIds) }], budget, betweenBatches, ct);

    /// <summary>Those of the runs that no submission going on may need (<see cref="NoSubmissionPendingAsync"/>).</summary>
    internal async Task<List<long>> WithoutSubmissionPendingAsync(IEnumerable<long> runIds, CancellationToken ct)
    {
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);
        var free = new List<long>();
        foreach (var runId in runIds)
        {
            if (await NoSubmissionPendingAsync(runId, ct).ConfigureAwait(false))
            {
                free.Add(runId);
            }
        }

        return free;
    }

    /// <summary>
    /// I24: results of present runs whose table is no more (alias <c>cr</c>): the copy of a sheet was deleted before its deletion took them along,
    /// so the reports go on adding them up. A result that says no table stays.
    /// </summary>
    /// <param name="held">Locks on the states of the sheets: empty for a question, held to the end of the statement for the deletion.</param>
    /// <remarks>
    /// ⛔ Never in a month of the document with an approved sheet, nor in one the archive holds (of a project that is archived or of which tables of
    /// the document are in the archive): their numbers do not change by themselves. The next calculation of an open month leaves them out anyway.
    /// </remarks>
    private static string OfDeletedTablesSql(string held) => $"{OfDeletedTablesNotArchivedSql} AND NOT {ApprovedMonthSql(held)}";

    /// <summary>The month of the result (<c>cr</c>) has an approved sheet of its document.</summary>
    private static string ApprovedMonthSql(string held) => $"""
        EXISTS (SELECT 1 FROM wf.ApprovalState AS sa{held}
                 WHERE sa.DocumentId = cr.DocumentId AND sa.PeriodKey = cr.PeriodKey AND sa.Status = {(int)Domain.Enums.DocumentStatus.Approved})
        """;

    /// <summary><see cref="OfDeletedTablesSql"/> without the question about approved sheets.</summary>
    private static string OfDeletedTablesNotArchivedSql => $"""
        cr.TableInstanceId IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS ti WHERE ti.PeriodKey = cr.PeriodKey AND ti.Id = cr.TableInstanceId)
        AND EXISTS (SELECT 1 FROM calc.CalculationRun AS ru WHERE ru.Id = cr.CalculationRunId AND ru.Status = N'Current')
        AND EXISTS (SELECT 1 FROM doc.Document AS d JOIN doc.Project AS p ON p.Id = d.ProjectId
                     WHERE d.Id = cr.DocumentId AND p.Status <> {(int)Domain.Enums.ProjectStatus.Archived})
        AND NOT EXISTS (SELECT 1 FROM arc.TableInstance AS ta WHERE ta.PeriodKey = cr.PeriodKey AND ta.DocumentId = cr.DocumentId)
        """;

    /// <summary>For a question about all results: each table is looked for once and not once per number (256,000 results: 6 instead of 500 thousand pages).</summary>
    private const string ResultsByTableSql = $"""
        (SELECT PeriodKey, DocumentId, CalculationRunId, TableInstanceId, COUNT(*) AS Numbers
           FROM {ResultTable} WHERE TableInstanceId IS NOT NULL
          GROUP BY PeriodKey, DocumentId, CalculationRunId, TableInstanceId)
        """;

    /// <summary>
    /// How many results <see cref="PurgeOfDeletedTablesAsync"/> would remove, and how many of the same kind it leaves because a sheet of their month
    /// is approved.
    /// </summary>
    internal async Task<(int Removable, int Kept)> CountOfDeletedTablesAsync(CancellationToken ct)
    {
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);
        await using var command = CreateCommand(
            $"""
            SELECT ISNULL(SUM(CASE WHEN x.Approved = 0 THEN x.Numbers ELSE 0 END), 0), ISNULL(SUM(CASE WHEN x.Approved = 1 THEN x.Numbers ELSE 0 END), 0)
              FROM (SELECT cr.Numbers, CASE WHEN {ApprovedMonthSql(string.Empty)} THEN 1 ELSE 0 END AS Approved
                      FROM {ResultsByTableSql} AS cr WHERE {OfDeletedTablesNotArchivedSql}) AS x;
            """,
            []);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    /// <summary>Where the results are that stay because a sheet of their month is approved: the first <paramref name="limit"/> months of documents.</summary>
    internal async Task<List<SupersededSweepKept>> KeptOfDeletedTablesAsync(int limit, CancellationToken ct)
    {
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);
        await using var command = CreateCommand(
            $"""
            SELECT TOP (@limit) cr.DocumentId, cr.PeriodKey, SUM(cr.Numbers)
              FROM {ResultsByTableSql} AS cr
             WHERE {OfDeletedTablesNotArchivedSql} AND {ApprovedMonthSql(string.Empty)}
             GROUP BY cr.DocumentId, cr.PeriodKey
             ORDER BY cr.PeriodKey, cr.DocumentId;
            """,
            [new SqlParameter("@limit", SqlDbType.Int) { Value = limit }]);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var kept = new List<SupersededSweepKept>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            kept.Add(new SupersededSweepKept(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2)));
        }

        return kept;
    }

    /// <summary>I24: removes the results of tables that are no more (<see cref="OfDeletedTablesSql"/>) in portions.</summary>
    /// <remarks>
    /// Every portion asks again whether the month may be touched, in the statement that deletes: the states of the sheets are read with locks to its
    /// end, so an approval that is going on is waited for and one that comes later waits.
    /// </remarks>
    /// <param name="budget">Budget of batches.</param>
    /// <param name="betweenBatches">Check before the first batch and between the batches.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many were removed.</returns>
    internal async Task<int> PurgeOfDeletedTablesAsync(
        Budget budget, Func<CancellationToken, Task<bool>> betweenBatches, CancellationToken ct)
    {
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);
        var removed = 0;
        for (var again = true; again;)
        {
            var runs = await RunsWithDeletedTablesAsync(ct).ConfigureAwait(false);
            if (runs.Count > 0 && removed == 0 && !await betweenBatches(ct).ConfigureAwait(false))
            {
                budget.Stopped = true;
                return 0;
            }

            var before = removed;
            foreach (var (periodKey, documentId, runId) in runs)
            {
                for (var deleted = options.BatchSize; deleted >= options.BatchSize;)
                {
                    if (!budget.CanContinue)
                    {
                        return removed;
                    }

                    deleted = await ExecuteCountAsync(
                            $"""
                            SET DEADLOCK_PRIORITY LOW;
                            SET LOCK_TIMEOUT 5000;
                            DELETE TOP (@batch) cr FROM {ResultTable} AS cr
                             WHERE cr.PeriodKey = @p AND cr.DocumentId = @doc AND cr.CalculationRunId = @run
                               AND {OfDeletedTablesSql(" WITH (HOLDLOCK, FORCESEEK (IX_ApprovalState_Document (DocumentId, PeriodKey)))")};
                            SELECT @@ROWCOUNT;
                            """,
                            () =>
                            [
                                new SqlParameter("@batch", SqlDbType.Int) { Value = options.BatchSize },
                                new SqlParameter("@p", SqlDbType.Int) { Value = periodKey },
                                new SqlParameter("@doc", SqlDbType.BigInt) { Value = documentId },
                                new SqlParameter("@run", SqlDbType.BigInt) { Value = runId },
                            ],
                            ct)
                        .ConfigureAwait(false);
                    if (deleted == 0)
                    {
                        break;
                    }

                    removed += deleted;
                    budget.Remaining--;
                    budget.Done++;
                    LogBatch(logger, ResultTable, runId, deleted);
                    if (!await AfterBatchAsync(budget, betweenBatches, ct, pause: deleted >= options.BatchSize).ConfigureAwait(false))
                    {
                        return removed;
                    }
                }
            }

            // A full list may not be all of them; a round that could remove nothing isn't asked again tonight.
            again = runs.Count == options.BatchSize && removed > before;
        }

        return removed;
    }

    /// <summary>The runs <see cref="PurgeOfDeletedTablesAsync"/> has work in, at most as many as a batch has rows.</summary>
    private async Task<List<(int PeriodKey, long DocumentId, long RunId)>> RunsWithDeletedTablesAsync(CancellationToken ct)
    {
        await using var command = CreateCommand(
            $"""
            SELECT DISTINCT TOP (@batch) cr.PeriodKey, cr.DocumentId, cr.CalculationRunId
              FROM {ResultsByTableSql} AS cr
             WHERE {OfDeletedTablesSql(string.Empty)}
             ORDER BY cr.PeriodKey, cr.DocumentId, cr.CalculationRunId;
            """,
            [new SqlParameter("@batch", SqlDbType.Int) { Value = options.BatchSize }]);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var runs = new List<(int PeriodKey, long DocumentId, long RunId)>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            runs.Add((reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        return runs;
    }

    /// <summary>Умова на рядок таблиці (<c>t</c>): його прогін підлягає прибиранню.</summary>
    internal static string EligibleRowWhere =>
        $"EXISTS (SELECT 1 FROM calc.CalculationRun AS ru WHERE ru.Id = t.CalculationRunId AND {EligibleSql("ru")})";

    /// <summary>Скільки рядків таблиці в партиції належить прогонам, що підлягають прибиранню (запасний dry-run).</summary>
    internal async Task<long> CountNonCurrentAsync(string table, int periodKey, CancellationToken ct)
    {
        await using var scope = await ConnectionScope.OpenAsync(db, ct).ConfigureAwait(false);
        await using var command = CreateCommand(
            $"SELECT COUNT_BIG(*) FROM {table} AS t WHERE t.PeriodKey = @p AND {EligibleRowWhere};",
            [new SqlParameter("@p", SqlDbType.Int) { Value = periodKey }, FailedBefore()]);
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private async Task<long> DeleteKeysetAsync(
        string table, int periodKey, string where, List<SqlParameter> parameters, Budget budget,
        Func<CancellationToken, Task<bool>>? betweenBatches, CancellationToken ct)
    {
        long deleted = 0;
        long last = 0;
        var sql = $"""
            SET DEADLOCK_PRIORITY LOW;
            SET LOCK_TIMEOUT 5000;
            DECLARE @hi bigint = (SELECT MAX(x.Id)
                                    FROM (SELECT TOP (@batch) t.Id FROM {table} AS t
                                           WHERE t.PeriodKey = @p AND t.Id > @last AND {where}
                                           ORDER BY t.Id) AS x);
            DECLARE @n int = 0;
            IF @hi IS NOT NULL
            BEGIN
                DELETE t FROM {table} AS t
                 WHERE t.PeriodKey = @p AND t.Id > @last AND t.Id <= @hi AND {where};
                SET @n = @@ROWCOUNT;
            END
            SELECT @hi AS Hi, @n AS Deleted;
            """;

        while (budget.CanContinue)
        {
            long? hi;
            int batchDeleted;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var all = new List<SqlParameter>(parameters.Count + 4)
                    {
                        new("@batch", SqlDbType.Int) { Value = options.BatchSize },
                        new("@p", SqlDbType.Int) { Value = periodKey },
                        new("@last", SqlDbType.BigInt) { Value = last },
                        FailedBefore(),
                    };
                    all.AddRange(parameters.Select(Clone));

                    await using var command = CreateCommand(sql, all);
                    await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    await reader.ReadAsync(ct).ConfigureAwait(false);
                    hi = await reader.IsDBNullAsync(0, ct).ConfigureAwait(false) ? null : reader.GetInt64(0);
                    batchDeleted = reader.GetInt32(1);
                    break;
                }
                catch (SqlException ex)
                    when ((ex.Number is DeadlockVictimError or LockTimeoutError) && attempt < Attempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct).ConfigureAwait(false);
                }
                finally
                {
                    await ResetSessionAsync().ConfigureAwait(false);
                }
            }

            if (hi is null)
            {
                return deleted;
            }

            deleted += batchDeleted;
            last = hi.Value;
            budget.Remaining--;
            budget.Done++;
            LogKeysetBatch(logger, table, periodKey, batchDeleted);

            if (!await AfterBatchAsync(budget, betweenBatches, ct).ConfigureAwait(false))
            {
                return deleted;
            }
        }

        return deleted;
    }

    /// <summary>Після пакета: перевірка викликача (журнал, CHECKPOINT) і пауза. <c>false</c> — зупинитися.</summary>
    private async Task<bool> AfterBatchAsync(
        Budget budget, Func<CancellationToken, Task<bool>>? betweenBatches, CancellationToken ct, bool pause = true)
    {
        if (betweenBatches is not null && !await betweenBatches(ct).ConfigureAwait(false))
        {
            budget.Stopped = true;
            return false;
        }

        if (pause && options.PauseBetweenBatches > TimeSpan.Zero)
        {
            await Task.Delay(options.PauseBetweenBatches, ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Оператор, що повертає одне число (<c>SELECT @@ROWCOUNT</c>), з повтором жертви блокування/таймауту.</summary>
    private async Task<int> ExecuteCountAsync(string sql, Func<List<SqlParameter>> parameters, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var reset = false;
            try
            {
                // The settings of the session go back with the statement itself; only one that failed needs a command more (ResetSessionAsync).
                await using var command = CreateCommand($"{sql}\n{SessionDefaultsSql}", parameters());
                var count = Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                reset = true;
                return count;
            }
            catch (SqlException ex)
                when ((ex.Number is DeadlockVictimError or LockTimeoutError) && attempt < Attempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct).ConfigureAwait(false);
            }
            finally
            {
                if (!reset)
                {
                    await ResetSessionAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Значення <see cref="FailedBeforeParameter"/>: зараз мінус <see cref="SupersededPurgeOptions.FailedRunGrace"/>.</summary>
    private SqlParameter FailedBefore()
        => new(FailedBeforeParameter, SqlDbType.DateTime2)
        {
            Value = clock.UtcNow - SupersededPurgeOptions.FailedRunGrace,
        };

    private static SqlParameter Clone(SqlParameter p)
        => new(p.ParameterName, p.SqlDbType) { Value = p.Value };

    /// <summary>What the statements of the cleaning change for their session, as it was.</summary>
    private const string SessionDefaultsSql = "SET DEADLOCK_PRIORITY NORMAL; SET LOCK_TIMEOUT -1; SET XACT_ABORT OFF;";

    private async Task ResetSessionAsync()
    {
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = SessionDefaultsSql;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (DbException)
        {
            // З'єднання зламане - пул скине його сам; маскувати початкову помилку не можна.
        }
    }

    /// <summary>Команда на з'єднанні контексту, у його поточній транзакції (якщо є).</summary>
    internal DbCommand CreateCommand(string sql, List<SqlParameter> parameters)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 600;
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        return command;
    }

    /// <summary>Відкриває з'єднання контексту на час проходу, лише якщо воно ще закрите.</summary>
    internal sealed class ConnectionScope : IAsyncDisposable
    {
        private readonly EcrDbContext db;
        private readonly bool opened;

        private ConnectionScope(EcrDbContext db, bool opened)
        {
            this.db = db;
            this.opened = opened;
        }

        public static async Task<ConnectionScope> OpenAsync(EcrDbContext db, CancellationToken ct)
        {
            var connection = db.Database.GetDbConnection();
            if (connection.State == ConnectionState.Open)
            {
                return new ConnectionScope(db, opened: false);
            }

            await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
            return new ConnectionScope(db, opened: true);
        }

        public async ValueTask DisposeAsync()
        {
            if (opened)
            {
                await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Прибирання неактуальних прогонів: {Table}, прогін {RunId} - пакет видалив {Deleted}.")]
    private static partial void LogBatch(ILogger logger, string table, long runId, int deleted);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Прибирання неактуальних прогонів (запасна форма): {Table}, період {PeriodKey} - пакет видалив {Deleted}.")]
    private static partial void LogKeysetBatch(ILogger logger, string table, int periodKey, int deleted);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Прибирання неактуальних прогонів: прогін {RunId} прибрано - рядків {Rows}, рядок прогону видалено: {RunDeleted}.")]
    internal static partial void LogRunPurged(ILogger logger, long runId, long rows, bool runDeleted);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Clean-up of superseded runs: run {RunId} is left for now, a sheet that may need it is being submitted; the next pass asks again.")]
    private static partial void LogRunPostponed(ILogger logger, long runId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Прибирання неактуальних прогонів: рядок прогону {RunId} лишився - на нього ще посилаються рядки (FK); наступний прохід повторить.")]
    private static partial void LogRunRowKept(ILogger logger, long runId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Прибирання неактуальних прогонів: індексів за CalculationRunId (07-partition-tables.sql) немає - прибираються лише рядки (keyset), рядки calc.CalculationRun лишаються. Повторіть 07-partition-tables.sql.")]
    internal static partial void LogRunIndexesMissing(ILogger logger);
}
