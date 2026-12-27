// src/Ecr.Application/Ports/ICalculationResultStore.cs

using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Writing the results of a calculation run.
/// </summary>
/// <remarks>
/// ⚠ <b>The port was introduced by decision Q-018 (option B).</b> Before that,
/// <c>Ecr.Calculations.CalculationOutputWriter</c> was typed directly against
/// <c>EcrDbContext</c> and <c>BulkCellLoader</c>.
///
/// Writes <b>only</b> to <c>calc.CalculationResult</c> and <c>calc.CalculationStep</c>.
/// Methodology results never get into <c>doc.CellValue</c> (D-69):
/// otherwise the nightly recalculation would write tens of millions of rows into the document
/// partitions and bloat <c>aud.CellChange</c>.
/// </remarks>
public interface ICalculationResultStore
{
    /// <summary>
    /// B85 (tail of B13): above this many results per <see cref="WriteResultsAsync"/> call the implementation writes them with
    /// <c>SqlBulkCopy</c> in the caller's transaction; up to the limit — a regular <c>SaveChanges</c>. The writer opens
    /// a transaction for such a chunk itself, so that results and trace land atomically, as with a single <c>SaveChanges</c>.
    /// </summary>
    public const int BulkWriteThreshold = 300;

    /// <summary>
    /// Writes results in batches (<c>SqlBulkCopy</c>). <c>SaveChanges</c> in a loop is
    /// forbidden: the annual recalculation budget is 10 minutes (PRD-13).
    /// </summary>
    public Task WriteResultsAsync(long calculationRunId, IReadOnlyList<CalculationOutput> outputs, CancellationToken ct);

    /// <summary>
    /// Пише трейс — лише те, що передбачає <paramref name="traceLevel"/>.
    /// Керуємо тим, <b>що</b> пишемо, а не скільки зберігаємо (ЗБР-3).
    /// </summary>
    public Task WriteTraceAsync(
        long calculationRunId, IReadOnlyList<CalculationOutput> outputs,
        TraceLevel traceLevel, CancellationToken ct);

    /// <summary>
    /// Makes the run current: the previous one stops being current **in the same
    /// transaction** (FR-9.11).
    /// </summary>
    /// <param name="calculationRunId">Run that becomes current.</param>
    /// <param name="modulesProfileJson">Per-module profile; always written.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The flag lives on the RUN, not on each result: the
    /// <c>calc.CalculationResult</c> schema has no <c>IsCurrent</c> column, and that is
    /// correct — otherwise "switching the current run" would mean
    /// updating tens of millions of rows, and the "one transaction" requirement would become
    /// a partition lock for minutes. A result is current when
    /// its run is current.
    /// <para>
    /// Дві половини — зняти зі старого і поставити новому — мусять бути
    /// нероздільні: між ними існує стан, у якому актуальних прогонів нуль або
    /// два, і звіт, побудований у цю мить, не має правильної відповіді.
    /// Викликач відкриває транзакцію; реалізація спершу знімає актуальність
    /// зі старіших, потім ставить новому.
    /// </para>
    /// <para>
    /// ⛔ Прогін, СТАРІШИЙ за вже актуальний прогін тієї ж області (менший Id),
    /// актуальним не стає: завершується станом <c>Superseded</c> із причиною
    /// <c>jobs.calculationRunSupersededByNewer</c>, без винятку.
    /// </para>
    /// </remarks>
    /// <returns>
    /// Прогони, що цим викликом стали НЕактуальними (Q-17, рішення людини 28.10: у базі лишаються результати лише
    /// актуального прогону). Для прогону, відмовленого як старішого за актуальний, — він сам. Порожньо — нікого.
    /// Викликач після коміту передає їх у <see cref="PurgeSupersededRunsAsync"/>.
    /// </returns>
    public Task<IReadOnlyList<SupersededRun>> SwitchCurrentRunAsync(
        long calculationRunId, string modulesProfileJson, CancellationToken ct);

    /// <summary>
    /// Purges the runs that stopped being current (Q-17; <c>D-560</c>): results, steps, inputs and the <c>calc.CalculationRun</c>
    /// row itself (it stays when steps and inputs are not purged — <c>IncludeTrace=false</c>).
    /// </summary>
    /// <param name="runs">Runs from <see cref="SwitchCurrentRunAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many rows of results, steps and inputs were deleted (0 if purging is disabled).</returns>
    /// <remarks>
    /// ⛔ Викликати ЛИШЕ ПІСЛЯ коміту перемикання: до коміту прогони ще актуальні для читачів. Помилка прибирання
    /// прогін не валить (реалізація пише в журнал і повертає 0): решту доїдає нічна задача
    /// <c>SupersededResultsSweepJob</c>. Інваріант: прогони <c>Current</c>/<c>Running</c> не прибираються ніколи;
    /// <c>Superseded</c> — одразу, <c>Failed</c> — лише старіший за актуальний того самого ланцюга й старший за добу.
    /// </remarks>
    public Task<int> PurgeSupersededRunsAsync(IReadOnlyList<SupersededRun> runs, CancellationToken ct);

    /// <summary>
    /// Переносить у прогін <paramref name="calculationRunId"/> результати методологій, яких цей прогін
    /// НЕ перераховував (RC14, приймальна №10, P2-4): прогін області одного аркуша стає актуальним для
    /// ВСЬОГО документа й періоду, тож без переносу результати інших аркушів зникли б із
    /// <see cref="ReadCurrentAsync"/>.
    /// </summary>
    /// <param name="calculationRunId">Новий прогін (ще не актуальний).</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="methodologyIds">Методології (не версії), чиї результати переносяться.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки результатів перенесено.</returns>
    /// <remarks>
    /// ⚠ Джерело — ті самі рядки, що віддасть <see cref="ReadCurrentAsync"/> ДО перемикання актуальності,
    /// тож викликати треба до <see cref="SwitchCurrentRunAsync"/> у тій самій транзакції. Рядки лише
    /// додаються в контекст — зберігає викликач. Трейс (кроки, входи) не переноситься: він лишається за
    /// прогоном, що його порахував.
    /// <para>
    /// ⛔ N2-04: above the implementation ceiling — <c>BusinessRuleException</c> <c>ECR-CALC-0422</c>
    /// <c>err.ECR-CALC-0422.carryOverTooLarge</c>, not a silent truncation: the run becomes <c>Failed</c>, the previous one
    /// stays current.
    /// </para>
    /// </remarks>
    /// <param name="tableInstanceIds">
    /// ✎ D-557: only the results of these table instances (a methodology SHARED with an approved sheet, recalculated on
    /// other tables, while the approved ones keep the old numbers); <c>null</c> — all methodology instances. A result without an instance
    /// goes to each of these instances that has its row and no number of its own for it: this is what the page shows there.
    /// </param>
    public Task<int> CarryOverResultsAsync(
        long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct,
        IReadOnlyCollection<long>? tableInstanceIds = null);

    /// <summary>
    /// ✎ B79: де числа нового прогону ВІДРІЗНЯЮТЬСЯ від актуальних — єдина підстава позначки «перераховано після
    /// подання» для результатів методологій (<see cref="Recalculation.SubmittedSheetChanges"/>).
    /// </summary>
    /// <param name="calculationRunId">Новий прогін (ще не актуальний).</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="methodologyIds">
    /// Methodologies (not versions) that the run RECALCULATED for this document. Carried-over ones (<see cref="CarryOverResultsAsync"/>)
    /// are not included: they are not in the new run yet, and the comparison would show them as "disappeared".
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Трійки «методологія × екземпляр таблиці × вихід», де хоч одне число додалося, зникло або змінилося; порожньо — прогін
    /// нічого не змінив.
    /// </returns>
    /// <remarks>
    /// ⚠ Викликати ДО <see cref="SwitchCurrentRunAsync"/> і до переносу, у тій самій транзакції: «актуальне» — та сама
    /// вибірка прогонів, що й у <see cref="ReadCurrentAsync"/> (без самого нового прогону), а після перемикання й
    /// прибирання порівнювати вже нема з чим. Порівнюється число як його бачить читач: екземпляр таблиці, рядок, код
    /// виходу, вид, речовина, одиниця, значення. ВЕРСІЯ методології в порівняння не входить — нова редакція з тими самими
    /// числами нічого не змінила. Перший прогін документа (актуального ще немає) — зміна: числа з'явилися.
    /// </remarks>
    public Task<IReadOnlyList<ChangedResultScope>> ChangedResultsAsync(
        long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct);

    /// <summary>
    /// Числа <b>актуального</b> прогону для документа й періоду.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Результати в порядку рядка й коду виходу; порожньо — прогону немає.</returns>
    /// <remarks>
    /// ⛔ The read lives in the same port as the write, because the subject is the same:
    /// <c>calc.CalculationResult</c> is partitioned by period, and "currency"
    /// lives on the RUN (<c>CalculationRun.CurrentStatus</c>), not on the row. A second
    /// port would have to repeat both pieces of knowledge — and that is exactly where they would diverge.
    ///
    /// ⛔ The current run is taken, not the latest by time. A run that
    /// failed leaves some rows behind; returning them would mean showing in the
    /// report numbers half of which were calculated by an old methodology version.
    ///
    /// ⚠ Without this method a methodology result was not visible ANYWHERE (<c>D-69</c>:
    /// it does not get into <c>doc.CellValue</c>). The recalculation finished
    /// successfully, the number landed in the database — and the only way to see it was
    /// <c>SELECT</c>.
    /// </remarks>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(
        long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// Профіль <b>актуального</b> прогону документа за період (D14): з нього читається діагностика «рядок без правила».
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період; <c>0</c> — прогін без періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>null</c> — актуального прогону за цей період немає.</returns>
    /// <remarks>
    /// ⚠ Та сама вибірка прогонів, що й у <see cref="ReadCurrentAsync"/> (власний документний прогін має перевагу
    /// над проєктним), звужена до прогону саме цього періоду: числа читаються з партиції періоду, а прогони
    /// проєкту живуть по одному на період.
    /// </remarks>
    public Task<CurrentRunProfile?> ReadCurrentRunProfileAsync(long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// ⚡ b31 issues-sql: profiles of the current runs of several periods — two queries for all periods (previously three per period).
    /// For each period — the same run as <see cref="ReadCurrentRunProfileAsync"/>; no run — no key.
    /// </summary>
    /// <remarks>The default implementation issues one query per period (test doubles).</remarks>
    public async Task<IReadOnlyDictionary<int, CurrentRunProfile>> ReadCurrentRunProfilesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var result = new Dictionary<int, CurrentRunProfile>();
        foreach (var periodKey in periodKeys.Distinct())
        {
            if (await ReadCurrentRunProfileAsync(documentId, periodKey, ct).ConfigureAwait(false) is { } profile)
            {
                result[periodKey] = profile;
            }
        }

        return result;
    }

    /// <summary>
    /// Результати КОНКРЕТНОГО прогону документа за період — те, що вже записали методології цього прогону
    /// (MS, план §13.9: методологія-читач бачить результат джерела з того самого прогону).
    /// </summary>
    /// <param name="calculationRunId">Прогін.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="filter">Звуження: екземпляри таблиць, коди виходів, версії методологій.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Рядки прогону за фільтром; порожньо — прогін нічого такого не записав.</returns>
    /// <remarks>
    /// ⚠ The default implementation is empty: port doubles in tests that do not know it remain functional.
    /// </remarks>
    public Task<IReadOnlyList<CalculationResultRow>> ReadRunAsync(
        long calculationRunId, long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<CalculationResultRow>>([]);

    /// <summary>
    /// H20: what the run gives is to be compared with the present run of the document's month, so that the same rows are not written again.
    /// Called before the first methodology. Without it, or if the present run may not stay (<see cref="SettleUnchangedAsync"/>), all is written.
    /// </summary>
    /// <param name="calculationRunId">The run that is calculated.</param>
    /// <param name="presentRunId">The present run of the same document and month.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task CompareWithPresentAsync(long calculationRunId, long presentRunId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// H20: whether the present run holds exactly these results and inputs. Then they are not to be written: until the switch they are read from
    /// the present run (<see cref="ReadRunAsync"/>), and <see cref="SettleUnchangedAsync"/> gives them their place.
    /// </summary>
    /// <param name="calculationRunId">The run that is calculated.</param>
    /// <param name="outputs">What one methodology gave.</param>
    /// <param name="traceLevel">What is recorded of it, as in <see cref="WriteTraceAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> - write them, as without the comparison.</returns>
    public Task<bool> KeepUnchangedAsync(
        long calculationRunId, IReadOnlyList<CalculationOutput> outputs, TraceLevel traceLevel, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// H20: in the transaction of the switch, before anything compares the two runs. Everything the same: the present run stays, and
    /// <see cref="SwitchCurrentRunAsync"/> gives it the moments of this one. Otherwise the rows that were not written are copied to this run.
    /// </summary>
    /// <param name="calculationRunId">The run that is calculated.</param>
    /// <param name="mayStay">The last question of the caller, asked only if all rows are the same.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> - the present run stays: this run has no rows, and there is nothing to compare.</returns>
    public Task<bool> SettleUnchangedAsync(long calculationRunId, Func<CancellationToken, Task<bool>> mayStay, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>H20: the run that stayed in place of this one (<see cref="SettleUnchangedAsync"/>); <c>null</c> - this one took over.</summary>
    /// <param name="calculationRunId">The run that was calculated.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<long?> PresentRunOfAsync(long calculationRunId, CancellationToken ct) => Task.FromResult<long?>(null);
}

/// <summary>Прогін, що перестав бути актуальним (Q-17): що саме прибирати з <c>calc.*</c>.</summary>
/// <param name="RunId">Прогін.</param>
/// <param name="PeriodKey">Партиція його рядків (<c>0</c> — прогін без періоду).</param>
/// <param name="DocumentId">Документ прогону документа; <c>null</c> — прогін усього проєкту.</param>
public sealed record SupersededRun(long RunId, int PeriodKey, long? DocumentId);

/// <summary>✎ B79: where the new run changed the methodology numbers compared with the current ones.</summary>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="TableInstanceId">
/// Екземпляр таблиці зміненого числа (D-401); <c>null</c> — результат без екземпляра: викликач відносить зміну до всіх
/// таблиць, до яких методологія прив'язана.
/// </param>
/// <param name="Numbers">How many numbers are different (a number that came or went counts too).</param>
/// <param name="OutputCode">Output of these numbers; <c>null</c> - not told.</param>
public sealed record ChangedResultScope(int MethodologyId, long? TableInstanceId, int Numbers = 1, string? OutputCode = null);

/// <summary>Актуальний прогін документа й збережений профіль (D14).</summary>
/// <param name="RunId">Прогін.</param>
/// <param name="FinishedAt">Коли завершився (UTC); <c>null</c> — немає.</param>
/// <param name="ModulesProfileJson">Профіль; формат — <c>ModuleProfile.ToJson</c> або масив старого формату.</param>
public sealed record CurrentRunProfile(long RunId, DateTime? FinishedAt, string? ModulesProfileJson);

/// <summary>Які результати попереднього актуального прогону перенести в новий (RC14, P2-4).</summary>
/// <param name="DocumentId">Документ прогону.</param>
/// <param name="MethodologyIds">Методології, яких прогін області не перераховував.</param>
/// <param name="TableInstanceIds">
/// ✎ D-557: narrow the carry-over to table instances (approved sheets whose SHARED methodology the run recalculated on
/// other tables); <c>null</c> — all methodology results.
/// </param>
public sealed record ResultCarryOver(
    long DocumentId, IReadOnlyCollection<int> MethodologyIds, IReadOnlyCollection<long>? TableInstanceIds = null);

/// <summary>Один рядок актуального результату розрахунку.</summary>
/// <param name="MethodologyVersionId">Версія, що дала число: без неї його неможливо пояснити.</param>
/// <param name="SourceRowKey">Рядок документа; <c>null</c> — рівень таблиці.</param>
/// <param name="OutputCode">Код виходу методології.</param>
/// <param name="Value">Значення; <c>decimal</c>, ніколи <c>float</c> (<c>D-30</c>).</param>
/// <param name="UnitId">Одиниця результату — обов'язкова (ФВ-16.6).</param>
/// <param name="SubstanceEntryId">Речовина; <c>null</c> — вихід без речовини.</param>
/// <param name="TableInstanceId">Екземпляр таблиці, що дав число (D-401); <c>null</c> — результат до D-401.</param>
public sealed record CalculationResultRow(
    int MethodologyVersionId,
    string? SourceRowKey,
    string OutputCode,
    decimal Value,
    int UnitId,
    long? SubstanceEntryId,
    long? TableInstanceId = null);
