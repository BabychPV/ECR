// src/Ecr.Application/Ports/ICalcSubjectStore.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Store of calculation subjects — calculations without a document (DESIGN-pi-composition-methodology §4, human 09.12 Q4).
/// </summary>
/// <remarks>
/// ⛔ An approved period is immutable (B69, AC-3): <see cref="CompleteRunAsync"/> checks the state under a lock on the period row in the
/// write transaction and writes nothing if the period is approved — even if the pre-run check still saw it open.
/// </remarks>
public interface ICalcSubjectStore
{
    /// <summary>All subjects (active and disabled) with the methodology code and the source transport.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectInfo>> ListAsync(CancellationToken ct);

    /// <summary>Суб'єкт; <c>null</c> — немає.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectInfo?> FindAsync(int id, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 4, §7.7; рішення 15-A): проєкт-джерело документів суб'єкта на РІК періоду — запис
    /// <c>calc.CalcSubjectSourceProject</c>. Стара колонка <c>calc.CalcSubject.SourceProjectId</c> для запуску не читається.
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="year">Рік періоду.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Вибір: проєкт року і чи можна з нього читати.</returns>
    public Task<CalcSubjectSourceChoice> SourceProjectAsync(int subjectId, int year, CancellationToken ct);

    /// <summary>Periods of the subject that were already calculated or approved, from newest to oldest.</summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectPeriodInfo>> ListPeriodsAsync(int subjectId, CancellationToken ct);

    /// <summary>Стан періоду; <c>null</c> — ще не рахувався.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectPeriodInfo?> FindPeriodAsync(int subjectId, int periodKey, CancellationToken ct);

    /// <summary>Створює прогін суб'єкта в стані <c>Running</c>.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="userId">Хто запустив; <c>null</c> — автоматично.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Id прогону.</returns>
    public Task<long> StartRunAsync(int subjectId, int periodKey, int? userId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// In one transaction: locks the period row, checks that it is not approved, writes the run results (without a document),
    /// clears the current flag of the previous run of the subject × period and makes this one current, records the period state.
    /// </summary>
    /// <param name="runId">Прогін (<see cref="StartRunAsync"/>).</param>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="outputs">Результати рядків.</param>
    /// <param name="sourceRows">Рядків джерела.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>
    /// <see cref="CalcSubjectCompleteOutcome.Written"/> — записано; інакше нічого не записано, прогін позначено <c>Failed</c>.
    /// ✎ fx-calc-subject-followups AC-1: повтор стратегії EF після вже зафіксованої транзакції не пише вдруге — повертає
    /// те, що зафіксовано.
    /// </returns>
    /// <param name="rejections">✎ AC-7: відхилені рядки — рядки <c>calc.CalculationIssue</c> прогону (перші <see cref="MaxIssues"/>).</param>
    /// <param name="summaryJson">✎ integ-flert-methodologies: підсумок прогону (відхилені рядки) — у профіль прогону.</param>
    /// <param name="compositionStamp">
    /// ✎ integ-flert-ui (AC-4): штамп входів періоду (<see cref="CompositionStampsAsync"/>), узятий ДО читання джерела, — у стан періоду.
    /// </param>
    public Task<CalcSubjectCompleteOutcome> CompleteRunAsync(
        long runId, int subjectId, int periodKey, IReadOnlyList<CalculationOutput> outputs, int sourceRows,
        IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, string? compositionStamp, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ fx-calc-subject-recalc-triggers: current stamps of the subject's INPUTS by period (<see cref="Calculations.Subjects.CalcSubjectInputStamp"/>)
    /// — registry records in effect in the month (edges <c>cfg.RegistryUse</c> of the subject's methodology versions and stream rules, and
    /// <c>REG*</c> of their scripts), and the values of the <c>DOCVALUE</c> source documents of the subject's project for the month. The stamp of another month does not change
    /// on an edit outside it (AC-2, AC-3).
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKeys">Periods YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Period → stamp (64 characters, prefix <c>s2</c>); no subject — empty.</returns>
    public Task<IReadOnlyDictionary<int, string>> CompositionStampsAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// ✎ PERF-5 (calc-perf audit): a stamp pass over ALL subjects — registry tokens (aggregates over the whole <c>dic.RegistryEntry</c>
    /// and <c>dic.RegistryValue</c>) are read once per pass, not once per subject. Only for the pass (<c>CalcSubjectCompositionSweep</c>):
    /// a run and approval compute the stamp with fresh tokens. Returns a scope — until it is closed the tokens are shared.
    /// </summary>
    /// <remarks>
    /// Штамп не змінюється: токен — лише ключ кешу записів (самі записи й штамп рахуються так само). Правка довідника посеред
    /// проходу, яку не побачили суб'єкти після першого, — видна наступним проходом (10 хв), як і правка одразу після проходу.
    /// </remarks>
    public IDisposable ShareRegistryTokens() => NoScope.Instance;

    /// <summary>
    /// ✎ fx-low-followups-1312: чи читає суб'єкт (методології й правила потоку, ребра <c>cfg.RegistryUse</c> і <c>REG*</c> скриптів)
    /// хоч один із довідників. Типово — так (невідомо → не пропускати); реалізація в базі міряє справді.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="registryIds">Registries.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>true</c> — reads at least one.</returns>
    public Task<bool> ReadsAnyRegistryAsync(int subjectId, IReadOnlyCollection<int> registryIds, CancellationToken ct)
        => Task.FromResult(true);

    /// <summary>
    /// ✎ project-window (етап 4d, §7.5): які з місяців суб'єкта — «без проєкту» під новими правилами потоків
    /// (<see cref="Calculations.Subjects.CalcSubjectSync.StreamOwner.WithoutProject"/>): місяць без проєкту-власника, коли всі
    /// проєкти потоку мають <c>StreamEnforcement = 1</c>, або місяць, чий власник під новими правилами — ще чернетка.
    /// Такі місяці не рахуються й не погоджуються. Типово — жодного (старі правила).
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKeys">Months YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Months without a project among <paramref name="periodKeys"/>.</returns>
    public Task<IReadOnlySet<int>> PeriodsWithoutProjectAsync(int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<int>>(new HashSet<int>());

    /// <summary>
    /// ✎ огляд #1111 №1: остання зміна входів, які читає прогін кожного періоду (записи довідників, чинні в місяці, — момент
    /// системної історії; документи-джерела року — момент останньої правки), UTC. Для періодів зі штампом старого формату: зміна
    /// пізніша за прогін — період застарів, а не «вихідна точка».
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKeys">Periods YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Period → moment; a period without a known moment is absent from the dictionary.</returns>
    public Task<IReadOnlyDictionary<int, DateTime>> LastInputChangesAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// fx-methodology-substance-registry-use: the same, but only for registries the subject's methodologies use without naming them
    /// (<see cref="Calculations.Subjects.CalcSubjectStampVerdict.ImplicitUsesUnknown"/>): the named inputs are already compared by the stamp.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKeys">Periods (YYYYMM).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Period → moment of the last change (UTC); no key - no such change is known.</returns>
    public Task<IReadOnlyDictionary<int, DateTime>> LastImplicitUseChangesAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// ✎ fx-flert-fg-new-version (AC-2): periods whose current results were computed by a SUPERSEDED methodology version — one
    /// withdrawn from use (<c>Deprecated</c>) when a new one has already been published from the same date (a new version instead of an old text one). Such a
    /// period is stale although the inputs (stamp) did not change.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKeys">Periods YYYYMM.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// Періоди на заміщених версіях і позначка поточного набору версій; немає таких версій у методологій суб'єкта — порожньо без
    /// читання результатів.
    /// </returns>
    public Task<CalcSubjectSupersededPeriods> PeriodsOnSupersededVersionsAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// ✎ integ-flert-ui (огляд #1100 №1): період, пораховано до штампів (<c>CompositionStamp = NULL</c>) чи зі штампом старого
    /// формату, — склад «невідомий»: пише поточний штамп як вихідну точку (лише поки там <paramref name="expected"/>). Результатів
    /// не чіпає; погоджений період теж отримує мітку — це не зміна його чисел.
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="expected">Штамп, який має стояти зараз (<c>null</c> — порожньо).</param>
    /// <param name="stamp">Поточний штамп.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — мітку поставлено.</returns>
    public Task<bool> BackfillCompositionStampAsync(int subjectId, int periodKey, string? expected, string stamp, CancellationToken ct);

    /// <summary>
    /// ✎ integ-flert-ui (review #1100 No. 2): remembers in the run the composition stamp it was started on
    /// (<c>CalculationRun.SourceStateJson</c>; for subject runs this field is otherwise empty).
    /// </summary>
    /// <param name="runId">Прогін.</param>
    /// <param name="stamp">Штамп.</param>
    /// <param name="ct">Скасування.</param>
    public Task RecordAttemptStampAsync(long runId, string stamp, CancellationToken ct);

    /// <summary>
    /// ✎ integ-flert-ui (огляд #1100 №2): штамп складу НАЙНОВІШОГО прогону суб'єкта × періоду, якщо той прогін упав;
    /// інакше <c>null</c>. Прохід не ставить знову період, чий останній прогін уже впав на тому самому складі.
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    public Task<string?> FailedAttemptStampAsync(int subjectId, int periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ fx-flert-fg-new-version (MED-1): позначка версій (<see cref="CalcSubjectSupersededPeriods.VersionMark"/>) НАЙНОВІШОГО
    /// прогону суб'єкта × періоду, якщо той прогін упав; інакше (чи прогін до позначок) <c>null</c>.
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    public Task<int?> FailedAttemptVersionMarkAsync(int subjectId, int periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ integ-flert-ui: export rows of the calculation subjects' results for a period from <c>rpt.v_FlaringResults</c> (the same
    /// view that reports read), ordered by subject, row and output.
    /// </summary>
    /// <param name="periodKey">Period YYYYMM.</param>
    /// <param name="subjectId">Subject; <c>null</c> — all.</param>
    /// <param name="maxRows">Row ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectExportRow>> ReadExportAsync(int periodKey, int? subjectId, int maxRows, CancellationToken ct);

    /// <summary>Позначає прогін невдалим (результатів у нього немає); незавершений — лише раз (повтор нічого не змінює).</summary>
    /// <param name="runId">Прогін.</param>
    /// <param name="message">Причина.</param>
    /// <param name="rejections">✎ AC-7: відхилені рядки — рядки <c>calc.CalculationIssue</c> прогону.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="summaryJson">✎ integ-flert-methodologies: підсумок прогону (відхилені рядки) — у профіль прогону.</param>
    public Task FailRunAsync(
        long runId, string message, IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, DateTime utcNow,
        CancellationToken ct);

    /// <summary>Ceiling of <c>calc.CalculationIssue</c> rows of one subject run (the rest — only a counter in the summary).</summary>
    public const int MaxIssues = 1000;

    /// <summary>
    /// Погоджує період суб'єкта. ✎ AZ-9: у тій самій транзакції, під блокуванням рядка періоду, — перевірка «склад змінився після
    /// прогону» (<see cref="CalcSubjectApproveOutcome.CompositionStale"/>).
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="userId">Хто.</param>
    /// <param name="utcNow">Коли.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Результат дії.</returns>
    public Task<CalcSubjectApproveOutcome> ApproveAsync(int subjectId, int periodKey, int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 4, §7.6): проєкти прив'язок суб'єкта з датами, вікном і станом — з них рахується власник
    /// місяця (<c>StreamOwner.OwnerOf</c>) і перевіряється «власник у вікні й не архівний».
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectOwnerProject>> OwnerProjectsAsync(int subjectId, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (stage 4, §7.6): returns an approved period to work (Approved → Open) under a lock on the period row.
    /// </summary>
    /// <remarks>⛔ Лише всередині <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>: зміну зберігає сам, комітить викликач.</remarks>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="userId">Хто.</param>
    /// <param name="reason">Причина (обрізана, непорожня).</param>
    /// <param name="utcNow">Коли.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Що було до повернення; <c>null</c> — період не погоджено (або його немає), нічого не змінено.</returns>
    public Task<CalcSubjectReopenedPeriod?> ReopenPeriodAsync(
        int subjectId, int periodKey, int userId, string reason, DateTime utcNow, CancellationToken ct);

    /// <summary>Результати актуального прогону суб'єкта за період (для екрана й перевірок).</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="maxRows">Стеля рядків.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectResultRow>> ReadResultsAsync(int subjectId, int periodKey, int maxRows, CancellationToken ct);

    /// <summary>
    /// ✎ sync-months-outside-project (AC-2, AC-D): the last FINISHED run of each period of the subject (also periods whose
    /// runs all failed and that have no <c>calc.CalcSubjectPeriod</c> row) with its rejected-row count. A run refused because the period was
    /// approved or a newer run is current is not a failure of the shown numbers and is skipped. One query in all.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectAttemptInfo>> LastAttemptsAsync(int subjectId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<CalcSubjectAttemptInfo>>([]);

    /// <summary>
    /// ✎ sync-months-outside-project (AC-2): rejected rows of the last finished run of the period, by row number, with the
    /// name of the missing source template (from the template catalog); <c>null</c> — the period has no finished run.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="maxRows">Row cap.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectAttemptRejections?> LastAttemptRejectionsAsync(int subjectId, int periodKey, int maxRows, CancellationToken ct)
        => Task.FromResult<CalcSubjectAttemptRejections?>(null);

    /// <summary>
    /// ✎ project-window (screen "year → source project"): <c>calc.CalcSubjectSourceProject</c> records of the subject with the project and
    /// the number of approved months of the year, from old years to new.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectSourceYear>> ListSourceYearsAsync(int subjectId, CancellationToken ct);

    /// <summary>✎ project-window: проєкт — кандидат у джерело документів (дати, рік, стан); <c>null</c> — проєкту немає.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectSourceCandidate?> FindSourceCandidateAsync(int projectId, CancellationToken ct);

    /// <summary>✎ project-window: projects not in the archive — candidates for the document source, by code.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectSourceCandidate>> ListSourceCandidatesAsync(CancellationToken ct);

    /// <summary>
    /// ✎ project-window: погоджені місяці суб'єкта за рік (YYYYMM, за зростанням) — під блоком діапазону періодів року, тож
    /// погодження місяця цього року чекає кінця транзакції.
    /// </summary>
    /// <remarks>⛔ Лише всередині <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>.</remarks>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> LockApprovedPeriodsOfYearAsync(int subjectId, int year, CancellationToken ct);

    /// <summary>✎ project-window: ставить проєкт-джерело суб'єкта на рік (додає запис або заміняє проєкт).</summary>
    /// <remarks>⛔ Лише всередині <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>: зміну зберігає сам, комітить викликач.</remarks>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="year">Рік.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Проєкт, що стояв до зміни; <c>null</c> — запису на рік не було.</returns>
    /// <exception cref="Errors.BusinessRuleException">
    /// 409 <c>calcSubjectSourceYearConcurrent</c> — the record for the year was just created by another request (lost the race on the primary key).
    /// </exception>
    public Task<int?> SetSourceYearAsync(int subjectId, short year, int projectId, CancellationToken ct);

    /// <summary>✎ project-window: прибирає запис проєкту-джерела суб'єкта на рік.</summary>
    /// <remarks>⛔ Лише всередині <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>.</remarks>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Проєкт прибраного запису; <c>null</c> — запису не було.</returns>
    public Task<int?> RemoveSourceYearAsync(int subjectId, short year, CancellationToken ct);
}

/// <summary>✎ project-window: запис «рік → проєкт-джерело» суб'єкта для екрана.</summary>
/// <param name="Year">Рік періоду.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="Archived">Проєкт в архіві або архівується.</param>
/// <param name="ApprovedMonths">Скільки місяців суб'єкта цього року погоджено.</param>
public sealed record CalcSubjectSourceYear(int Year, int ProjectId, string ProjectCode, bool Archived, int ApprovedMonths);

/// <summary>✎ project-window: проєкт — кандидат у джерело документів суб'єкта.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код.</param>
/// <param name="Year">Рік проєкту; <c>null</c> — не задано (рік — із дат).</param>
/// <param name="PeriodStart">Перший день проєкту.</param>
/// <param name="PeriodEnd">Останній день проєкту.</param>
/// <param name="Archived">В архіві або архівується.</param>
public sealed record CalcSubjectSourceCandidate(
    int ProjectId, string ProjectCode, short? Year, DateOnly PeriodStart, DateOnly PeriodEnd, bool Archived)
{
    /// <summary>
    /// Whether the project matches the record's year: the year falls within the project dates (<c>PeriodStart…PeriodEnd</c>) or equals the project's
    /// year (<c>doc.Project.[Year]</c> — a label, not an identity, so it only widens the date rule).
    /// </summary>
    /// <remarks>
    /// The <c>PW02StreamWindow</c> migration and the provisioning write a record for <c>COALESCE([Year], YEAR(PeriodStart))</c> — this
    /// rule always accepts such a record.
    /// </remarks>
    /// <param name="year">Year of the record.</param>
    public bool Covers(int year) => Year == year || (year >= PeriodStart.Year && year <= PeriodEnd.Year);
}

/// <summary>✎ project-window (§7.7): стан проєкту-джерела документів суб'єкта на рік.</summary>
public enum CalcSubjectSourceState
{
    /// <summary>The subject's methodologies do not read source documents and there is no record for the year — no project is needed.</summary>
    NotNeeded = 0,

    /// <summary>A record for the year exists, the project is valid.</summary>
    Found = 1,

    /// <summary>The methodologies read source documents (<c>DOCVALUE</c>), but there is no record for the year.</summary>
    Missing = 2,

    /// <summary>A record for the year exists, but the project is in the archive (or being archived) — its documents are not read for a run.</summary>
    Archived = 3,
}

/// <summary>✎ project-window (§7.7): проєкт-джерело документів суб'єкта на рік періоду.</summary>
/// <param name="ProjectId">Проєкт року; <c>null</c> — запису немає.</param>
/// <param name="ProjectCode">Код проєкту (для тексту відмови); <c>null</c> — запису немає.</param>
/// <param name="State">Стан.</param>
public readonly record struct CalcSubjectSourceChoice(int? ProjectId, string? ProjectCode, CalcSubjectSourceState State);

/// <summary>Суб'єкт розрахунку для прогону й екрана.</summary>
/// <param name="Id">Суб'єкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Name">Назва.</param>
/// <param name="DataSourceId">Джерело.</param>
/// <param name="DataSourceCode">Код джерела.</param>
/// <param name="Transport">Транспорт джерела.</param>
/// <param name="SourceQuery">Запит рядків періоду.</param>
/// <param name="KeyColumns">Колонки ключа рядка.</param>
/// <param name="DateColumn">Колонка дати рядка; <c>null</c> — кінець періоду.</param>
/// <param name="MethodologyId">Методологія.</param>
/// <param name="MethodologyCode">Код методології.</param>
/// <param name="Grain">Зернистість.</param>
/// <param name="SourceProjectId">Проєкт документів-джерел <c>DOCVALUE</c>.</param>
/// <param name="IsActive">Активний.</param>
public sealed record CalcSubjectInfo(
    int Id,
    string Code,
    string Name,
    int DataSourceId,
    string DataSourceCode,
    ExternalTransport Transport,
    string SourceQuery,
    IReadOnlyList<string> KeyColumns,
    string? DateColumn,
    int? MethodologyId,
    string MethodologyCode,
    CalcSubjectGrain Grain,
    int? SourceProjectId,
    bool IsActive)
{
    /// <summary>✎ integ-calc-pi-1: потік — сутність джерела; <c>null</c> — суб'єкт із запитом на кожен прогін (як раніше).</summary>
    public int? SourceEntityId { get; init; }

    /// <summary>F198: the calculation this one is a shadow of (<see cref="Domain.Entities.Calculations.CalcSubject.ShadowOfId"/>).</summary>
    public int? ShadowOfId { get; init; }

    /// <summary>The code of <see cref="ShadowOfId"/>.</summary>
    public string? ShadowOfCode { get; init; }

    /// <summary>A shadow is not approved and does not go into the reports.</summary>
    public bool IsShadow => ShadowOfId is not null;
}

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §3): stream sync store — stream configuration, state, row heads and
/// atomic write (rows + state + watermark in one transaction).
/// </summary>
public interface ICalcSubjectSyncStore
{
    /// <summary>Конфігурація потоку для синку; <c>null</c> — немає суб'єкта або він не потік.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectStreamConfig?> FindStreamAsync(int subjectId, CancellationToken ct);

    /// <summary>
    /// Прив'язки суб'єкта до проєктів: дати й пояс проєкту, ознака нових правил, архів і кінець вікна. З них рахуються
    /// власник місяця (<c>StreamOwner.OwnerOf</c>) і «вікно закрите» (<c>StreamFreeze</c>) — і для синхронізації, і для
    /// заборони запуску розрахунку та зміни запису «рік → проєкт-джерело». Суб'єкт без прив'язок — порожньо.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct);

    /// <summary>Active streams with a schedule (for <c>RecurringScheduleService</c>).</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledAsync(CancellationToken ct);

    /// <summary>
    /// Потоки з розкладом, що читають сутність джерела <paramref name="sourceEntityId"/> (будь-якого її стану): їх знімають з
    /// планувальника при вимкненні сутності й повертають при ввімкненні (fx-source-entity-active-toggle).
    /// </summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Stream and its cron.</returns>
    public Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledBySourceEntityAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>Стан синку; <c>null</c> — ще не синкався.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectSyncStateInfo?> FindSyncStateAsync(int subjectId, CancellationToken ct);

    /// <summary>Heads of all rows of the stream (key, event ID, time, period, hash).</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectRowHead>> ListRowHeadsAsync(int subjectId, CancellationToken ct);

    /// <summary>Approved periods of the stream.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlySet<int>> ApprovedPeriodsAsync(int subjectId, CancellationToken ct);

    /// <summary>
    /// Upsert і видалення рядків, проблеми B69 (зміни в погоджених періодах), стан синку з НОВИМ водяним знаком, «брудні» й
    /// відкладені періоди. ✎ PERF-4: короткими транзакціями — намір (змінені періоди брудні ДО рядків), пакети рядків, фінал зі
    /// станом і водяним знаком; перерваний запис наступний синк доводить до того самого стану. ⛔ Водяний знак пишеться лише
    /// фіналом — після невдалого запису він не рухається. ⛔ review LOW-2: погоджені періоди читаються в КОЖНІЙ транзакції —
    /// рядок періоду, погодженого після планування, не змінюється й не видаляється (лише проблема й відкладений період).
    /// </summary>
    /// <param name="write">What to write.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Dirty periods (run not enqueued yet) and deferred ones.</returns>
    public Task<CalcSubjectSyncCommit> CommitSyncAsync(CalcSubjectSyncWrite write, CancellationToken ct);

    /// <summary>
    /// review MED-1: removes from the dirty ones the periods whose run has been enqueued. A month that <see cref="MarkDirtyAsync"/> put there
    /// meanwhile (the run was already refused) stays.
    /// </summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="enqueued">Enqueued periods.</param>
    /// <param name="ct">Cancellation.</param>
    public Task ClearDirtyPeriodsAsync(int subjectId, IReadOnlyList<int> enqueued, CancellationToken ct);

    /// <summary>
    /// ✎ sync-months-outside-project: puts a month on the dirty list — its numbers are out of date, but the month is in no linked project,
    /// so nothing recalculates it: a queued run was refused, or the sweep found a changed composition or a superseded version.
    /// integ-recalc-self-heal: also a month whose queued run was refused by a closed project window - the sync queues it when the window is
    /// open again.
    /// </summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation.</param>
    public Task MarkDirtyAsync(int subjectId, int periodKey, CancellationToken ct);

    /// <summary>Невдалий синк: стан <c>Failed</c> з причиною; водяний знак і діапазон не змінюються.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="message">Причина.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="ct">Скасування.</param>
    public Task RecordSyncFailureAsync(int subjectId, string message, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 4d, §7.5): місяці потоку, для яких уже є хоч один прогін (будь-якого стану). Синк ставить до
    /// перерахунку місяці «є власник, вікно відкрите, є рядки, немає прогону» — інакше рядки, збережені до появи власника,
    /// ніколи не порахуються. Типово <c>null</c> — невідомо, правило не застосовується.
    /// </summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Months with runs, or <c>null</c>.</returns>
    public Task<IReadOnlySet<int>?> PeriodsWithRunsAsync(int subjectId, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<int>?>(null);

    /// <summary>
    /// ✎ project-window (етап 4d): скільки відкритих розбіжностей заморожених місяців потоку (<c>calc.CalcSubjectIssue</c>,
    /// <c>ResolvedAt IS NULL</c>) — «відкладені зміни» стану потоку. Типово 0.
    /// </summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Count.</returns>
    public Task<int> OpenStreamIssueCountAsync(int subjectId, CancellationToken ct) => Task.FromResult(0);
}

/// <summary>Stream configuration for a sync.</summary>
/// <param name="Subject">Subject.</param>
/// <param name="ViewName">View name (source entity code).</param>
/// <param name="Stream">Stream settings.</param>
/// <param name="Slots">Unpacking slots.</param>
/// <param name="Projects">Bound projects with periods and filters.</param>
public sealed record CalcSubjectStreamConfig(
    CalcSubjectInfo Subject,
    string ViewName,
    CalcSubjectStreamSettings Stream,
    IReadOnlyList<CalcSubjectSlotInfo> Slots,
    IReadOnlyList<CalcSubjectProjectLink> Projects)
{
    /// <summary>
    /// Сутність джерела потоку ввімкнена (fx-source-entity-active-toggle); <c>false</c> — вимкнена з інтерфейсу: синк нічого не
    /// читає з джерела.
    /// </summary>
    public bool SourceEntityActive { get; init; } = true;
}

/// <summary>Слот розпакування.</summary>
/// <param name="Ordinal">Номер, з 0.</param>
/// <param name="Name">Ім'я.</param>
/// <param name="DataType">Тип.</param>
public sealed record CalcSubjectSlotInfo(short Ordinal, string Name, string DataType);

/// <summary>Звʼязок потоку з проєктом (людина 10.12).</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="PeriodStart">Перший день проєкту.</param>
/// <param name="PeriodEnd">Останній день проєкту.</param>
/// <param name="TimeZoneId">Пояс проєкту.</param>
/// <param name="YearGraceOffsetDays">
/// Effective window offset of the project, days (after the end): ✎ project-window — own or the system default (COALESCE in the query).
/// </param>
/// <param name="OffsetBeforeDays">Link offset before the start.</param>
/// <param name="OffsetAfterDays">Link offset after the end.</param>
/// <param name="Filter">Object filter; empty — all rows.</param>
public sealed record CalcSubjectProjectLink(
    int ProjectId,
    string ProjectCode,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string TimeZoneId,
    int YearGraceOffsetDays,
    short OffsetBeforeDays,
    short OffsetAfterDays,
    IReadOnlyList<CalcSubjectRuleInfo> Filter)
{
    /// <summary>
    /// ✎ project-window (stage 4b): a project under the new stream rules (<c>doc.Project.StreamEnforcement = 1</c>). Default
    /// <c>false</c> — old rules, no change of behavior.
    /// </summary>
    public bool Enforced { get; init; }

    /// <summary>✎ project-window (stage 4c): the project is archived or being archived (<c>Status = Archived</c> or <c>IsArchiving</c>).</summary>
    public bool Archived { get; init; }

    /// <summary>
    /// ✎ project-window (stage 4d, decision 23-A): the project is a draft (<c>Status = Draft</c>). Under the new rules its months are
    /// "without a project" until the project is activated: rows are read and saved, but not calculated.
    /// </summary>
    public bool Draft { get; init; }

    /// <summary>
    /// ✎ project-window (етап 4c): кінець вікна проєкту, UTC, виключно (<c>IProjectWindowResolver</c>); <c>null</c> — не
    /// обчислено (вікно вважається відкритим).
    /// </summary>
    public DateTime? WindowEndsAtUtc { get; init; }
}

/// <summary>Стан синку.</summary>
/// <param name="RangeSignature">Підпис діапазону.</param>
/// <param name="WatermarkModified">Водяний знак.</param>
/// <param name="LastReconcileAt">Остання звірка.</param>
/// <param name="LastSyncAt">Останній синк.</param>
/// <param name="LastStatus">Стан.</param>
/// <param name="SourceRows">Рядків у діапазоні.</param>
/// <param name="DeletedRows">Видалено.</param>
/// <param name="SkippedDeletes">Пропущено видалень (накопичувально).</param>
/// <param name="DroppedSlots">Відкинуто слотів.</param>
/// <param name="ApprovedConflicts">Змін у погоджених періодах.</param>
/// <param name="Message">Повідомлення.</param>
public sealed record CalcSubjectSyncStateInfo(
    string? RangeSignature,
    DateTime? WatermarkModified,
    DateTime? LastReconcileAt,
    DateTime? LastSyncAt,
    string LastStatus,
    int SourceRows,
    int DeletedRows,
    int SkippedDeletes,
    int DroppedSlots,
    int ApprovedConflicts,
    string? Message)
{
    /// <summary>review MED-1: changed open periods whose run has not been enqueued yet.</summary>
    public IReadOnlyList<int> DirtyPeriods { get; init; } = [];

    /// <summary>review MED-4: approved periods with source changes waiting to be reopened.</summary>
    public IReadOnlyList<int> DeferredPeriods { get; init; } = [];
}

/// <summary>Empty scope (a store without shared tokens).</summary>
internal sealed class NoScope : IDisposable
{
    /// <summary>The only instance.</summary>
    public static readonly NoScope Instance = new();

    /// <inheritdoc />
    public void Dispose()
    {
    }
}

/// <summary>Голова збереженого рядка.</summary>
/// <param name="RowKey">Ключ.</param>
/// <param name="EventId">ID події.</param>
/// <param name="SourceTime">Час події (UTC).</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="ValuesHash">Хеш значень.</param>
public sealed record CalcSubjectRowHead(string RowKey, string EventId, DateTime SourceTime, int PeriodKey, string ValuesHash);

/// <summary>Рядок до запису.</summary>
/// <param name="RowKey">Ключ.</param>
/// <param name="EventId">ID події.</param>
/// <param name="SourceTime">Час події (UTC).</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="RowDate">Дата рядка.</param>
/// <param name="ModifiedAt">Час зміни.</param>
/// <param name="ValuesJson">Значення.</param>
/// <param name="ValuesHash">Хеш.</param>
public sealed record CalcSubjectRowWrite(
    string RowKey, string EventId, DateTime SourceTime, int PeriodKey, DateTime? RowDate, DateTime? ModifiedAt, string ValuesJson,
    string ValuesHash)
{
    /// <summary>✎ calc-pi-2b (огляд #1112 №4): місцевий день рядка (дата рядка або день події в поясі проєкту).</summary>
    public DateTime? LocalDate { get; init; }

    /// <summary>
    /// ✎ fx-shadow-stream-binding (огляд #1123 MED2): хеш значень у колишній формі (час PI в UTC). Збіг із записаним хешем —
    /// зміни в джерелі немає, лише форма запису: у погодженому періоді це не «змінено після погодження».
    /// </summary>
    public string? PreviousFormHash { get; init; }

    /// <summary>
    /// ✎ pi-sql-local-time (огляд #1126 HIGH): хеші форм, записаних до переведення часу драйвера PI SQL в UTC (сирий час
    /// клієнта і його «місцева» форма #1123). Збіг — зміни в джерелі немає: у погодженому періоді не «змінено після погодження».
    /// </summary>
    public IReadOnlyList<string> LegacyFormHashes { get; init; } = [];
}

/// <summary>Зміна в погодженому періоді (B69): лише проблема, рядок не змінюється.</summary>
/// <param name="RowKey">Ключ.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Reason">Що сталося.</param>
public sealed record CalcSubjectSyncConflict(string RowKey, int PeriodKey, string Reason)
{
    /// <summary>
    /// ✎ project-window (stage 4c, §7.4): kind of the stream discrepancy record (<c>calc.CalcSubjectIssue.Kind</c>) — the month
    /// is frozen under the project's new rules; <c>null</c> — old rules, only a run issue (B69), as before.
    /// </summary>
    public string? StreamIssueKind { get; init; }
}

/// <summary>Запис синку.</summary>
/// <param name="SubjectId">Потік.</param>
/// <param name="Upserts">Нові й змінені рядки.</param>
/// <param name="DeleteKeys">Ключі рядків, яких більше немає в джерелі.</param>
/// <param name="Conflicts">Зміни в погоджених періодах.</param>
/// <param name="RangeSignature">Підпис діапазону.</param>
/// <param name="Watermark">Новий водяний знак.</param>
/// <param name="Reconciled">ID-звірку виконано.</param>
/// <param name="SourceRows">Рядків у діапазоні після запису.</param>
/// <param name="SkippedDeletes">Пропущено видалень запобіжником.</param>
/// <param name="DroppedSlots">Відкинуто слотів.</param>
/// <param name="Message">Повідомлення.</param>
/// <param name="UtcNow">Момент.</param>
/// <param name="ChangedPeriods">Періоди, які змінює запис (нові й старі періоди змінених рядків, періоди видалених).</param>
/// <param name="ResolvedDeferred">Відкладені періоди, які цей синк перечитав повністю, поки вони відкриті.</param>
public sealed record CalcSubjectSyncWrite(
    int SubjectId,
    IReadOnlyList<CalcSubjectRowWrite> Upserts,
    IReadOnlyList<string> DeleteKeys,
    IReadOnlyList<CalcSubjectSyncConflict> Conflicts,
    string RangeSignature,
    DateTime? Watermark,
    bool Reconciled,
    int SourceRows,
    int SkippedDeletes,
    int DroppedSlots,
    string? Message,
    DateTime UtcNow,
    IReadOnlyList<int>? ChangedPeriods = null,
    IReadOnlyList<int>? ResolvedDeferred = null)
{
    /// <summary>
    /// ✎ project-window (stage 4c, §7.4): months frozen by the stream's projects (window closed, archive) — the store adds them
    /// to the approved ones in each of its write checks. <c>null</c> — approved only, as before.
    /// </summary>
    public Calculations.Subjects.CalcSubjectSync.StreamFreeze? Freeze { get; init; }
}

/// <summary>Sync write summary.</summary>
/// <param name="DirtyPeriods">Dirty periods — enqueue a run and clear them (<see cref="ICalcSubjectSyncStore.ClearDirtyPeriodsAsync"/>).</param>
/// <param name="Conflicts">Changes in approved periods (after the check in the transaction).</param>
/// <param name="DeferredPeriods">Deferred periods.</param>
public sealed record CalcSubjectSyncCommit(IReadOnlyList<int> DirtyPeriods, int Conflicts, IReadOnlyList<int> DeferredPeriods);

/// <summary>Стан суб'єкта за період.</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="Status">Стан.</param>
/// <param name="LastRunId">Останній прогін.</param>
/// <param name="SourceRows">Рядків джерела.</param>
/// <param name="ResultRows">Результатів.</param>
/// <param name="CalculatedAt">Коли пораховано.</param>
/// <param name="ApprovedAt">Коли погоджено.</param>
/// <param name="ApprovedByUserId">Хто погодив.</param>
/// <param name="CompositionStamp">Штамп складу.</param>
public sealed record CalcSubjectPeriodInfo(
    int PeriodKey,
    CalcSubjectPeriodStatus Status,
    long? LastRunId,
    int SourceRows,
    int ResultRows,
    DateTime? CalculatedAt,
    DateTime? ApprovedAt,
    int? ApprovedByUserId,
    string? CompositionStamp);

/// <summary>✎ sync-months-outside-project (AC-D): the last finished run of a period.</summary>
/// <param name="PeriodKey">Period.</param>
/// <param name="RunId">Run.</param>
/// <param name="Failed">The run failed (its results, if any, were not written; the period keeps its previous current run).</param>
/// <param name="FinishedAt">When it finished (UTC).</param>
/// <param name="RowsRejected">All rejected rows of the run (also those beyond <see cref="ICalcSubjectStore.MaxIssues"/> stored ones).</param>
public sealed record CalcSubjectAttemptInfo(int PeriodKey, long RunId, bool Failed, DateTime FinishedAt, int RowsRejected)
{
    /// <summary>Known cause of the failure (<c>CalcSubjectRunFailure</c>); <c>null</c> — not failed or not known.</summary>
    public string? Cause { get; init; }

    /// <summary>The month of a stream lies in no linked project: it is neither queued nor recalculated.</summary>
    public bool OutsideProjects { get; init; }

    /// <summary>Why the current numbers are out of date (<c>CalcSubjectOutdated</c>); <c>null</c> — they are not.</summary>
    public string? OutdatedReason { get; init; }

    /// <summary>The wrong gas compositions of the CURRENT run, whose numbers are shown, also when a later run failed; empty - none.</summary>
    public IReadOnlyList<CalcSubjectComposition> Compositions { get; init; } = [];
}

/// <summary>✎ sync-months-outside-project (AC-2): rejected rows of a run.</summary>
/// <param name="RunId">Run.</param>
/// <param name="Failed">The run failed.</param>
/// <param name="Total">All rejected rows of the run (only the first <see cref="ICalcSubjectStore.MaxIssues"/> are stored).</param>
/// <param name="Rows">The first rows by row number.</param>
public sealed record CalcSubjectAttemptRejections(long RunId, bool Failed, int Total, IReadOnlyList<CalcSubjectRejectionRow> Rows);

/// <summary>✎ sync-months-outside-project (AC-2): one rejected row with its reason.</summary>
/// <param name="RowNumber">Row number in the source, from 1; 0 — unknown.</param>
/// <param name="RowKey">Source row key.</param>
/// <param name="Rule">The script reason (the <c>reject when</c> condition or the <c>registry as of</c> reason).</param>
/// <param name="MissingSourceCode">Source template whose value of the period month was missing; <c>null</c> — none.</param>
/// <param name="MissingSourceName">Its name from the template catalog; <c>null</c> — no such template.</param>
public sealed record CalcSubjectRejectionRow(
    int RowNumber, string RowKey, string? Rule, string? MissingSourceCode, Ecr.Domain.ValueObjects.LocalizedText? MissingSourceName)
{
    /// <summary>No methodology rule of the stream matched the row (<see cref="CalcSubjectRejectionCodes.NoMethodologyRule"/>).</summary>
    public bool NoMethodologyRule { get; init; }
}

/// <summary>Один результат суб'єкта.</summary>
/// <param name="SourceRowKey">Ключ рядка джерела.</param>
/// <param name="OutputCode">Вихід.</param>
/// <param name="Value">Значення.</param>
/// <param name="UnitId">Одиниця.</param>
/// <param name="MethodologyVersionId">Версія.</param>
/// <param name="UnitCode">✎ integ-flert-ui: код одиниці.</param>
public sealed record CalcSubjectResultRow(
    string? SourceRowKey, string OutputCode, decimal Value, int UnitId, int MethodologyVersionId, string UnitCode = "");

/// <summary>✎ integ-flert-ui: рядок експорту результатів суб'єкта (<c>rpt.v_FlaringResults</c>).</summary>
/// <param name="SubjectCode">Код суб'єкта.</param>
/// <param name="SubjectName">Назва суб'єкта.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="PeriodStatus">Open або Approved.</param>
/// <param name="SourceRowKey">Ключ рядка джерела.</param>
/// <param name="OutputCode">Вихід.</param>
/// <param name="Value">Значення.</param>
/// <param name="UnitCode">Одиниця.</param>
/// <param name="MethodologyCode">Методологія.</param>
/// <param name="MethodologyVersion">Версія методології.</param>
public sealed record CalcSubjectExportRow(
    string SubjectCode,
    string SubjectName,
    int PeriodKey,
    string PeriodStatus,
    string? SourceRowKey,
    string OutputCode,
    decimal Value,
    string UnitCode,
    string MethodologyCode,
    string MethodologyVersion)
{
    /// <summary>✎ sync-months-outside-project: why the number is out of date (<c>CalcSubjectOutdated</c>); <c>null</c> — it is not.</summary>
    public string? OutdatedReason { get; init; }
}

/// <summary>✎ fx-calc-subject-followups: how the write of a subject run ended.</summary>
public enum CalcSubjectCompleteOutcome
{
    /// <summary>Результати записано, прогін актуальний.</summary>
    Written,

    /// <summary>Період погоджено: нічого не записано, прогін <c>Failed</c>.</summary>
    PeriodApproved,

    /// <summary>
    /// AC-3: the current one is already a run that started later (larger Id): an older one does not overwrite the newer numbers, the run
    /// <c>Failed</c>.
    /// </summary>
    NewerRunCurrent,

    /// <summary>
    /// ✎ integ-recalc-self-heal: the window of the month's owner project closed while the run was calculating: nothing is written,
    /// the run <c>Failed</c> with <c>CalcSubjectRunFailure.WindowClosed</c>.
    /// </summary>
    WindowClosed,
}

/// <summary>✎ project-window (етап 4, §7.6): проєкт прив'язки суб'єкта для власника місяця.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="PeriodStart">Перший день проєкту.</param>
/// <param name="PeriodEnd">Останній день проєкту.</param>
/// <param name="TimeZoneId">Пояс проєкту.</param>
/// <param name="WindowOffsetDays">Власне зміщення вікна; <c>null</c> — «як у системі».</param>
/// <param name="Status">Стан проєкту.</param>
/// <param name="IsArchiving">Проєкт архівується.</param>
public sealed record CalcSubjectOwnerProject(
    int ProjectId,
    string ProjectCode,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string TimeZoneId,
    int? WindowOffsetDays,
    ProjectStatus Status,
    bool IsArchiving);

/// <summary>✎ project-window (етап 4, §7.6): погодження, яке зняло повернення періоду в роботу, — для журналу.</summary>
/// <param name="ApprovedAt">Коли було погоджено.</param>
/// <param name="ApprovedByUserId">Хто погоджував.</param>
public sealed record CalcSubjectReopenedPeriod(DateTime? ApprovedAt, int? ApprovedByUserId);

/// <summary>Result of approving a period.</summary>
public enum CalcSubjectApproveOutcome
{
    /// <summary>Approved.</summary>
    Approved,

    /// <summary>The period has not been calculated yet.</summary>
    NotCalculated,

    /// <summary>Already approved.</summary>
    AlreadyApproved,

    /// <summary>
    /// ✎ AZ-9: the composition (stamp inputs) changed after the run — checked in the approval transaction, under the lock on the
    /// period row; nothing was approved.
    /// </summary>
    CompositionStale,

    /// <summary>✎ sync-months-outside-project: a run newer than the current one failed; nothing was approved.</summary>
    LastRunFailed,

    /// <summary>integ-recalc-self-heal: the source data changed and the change is not calculated yet; nothing was approved.</summary>
    ChangeNotCalculated,

    /// <summary>✎ sync-months-outside-project: the month is in no linked project and its source changed; nothing was approved.</summary>
    OutsideProjects,

    /// <summary>F198: the stream was marked as a shadow of another calculation in the meantime; nothing was approved.</summary>
    Shadow,
}

/// <summary>
/// Calculation of a calculation subject's rows by a methodology without a document (implementation — <c>Ecr.Calculations</c>).
/// </summary>
public interface ICalcSubjectEvaluator
{
    /// <summary>Calculates rows: the version is the one in effect on the row date; the module is a script.</summary>
    /// <param name="request">What to calculate.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<CalcSubjectEvaluation> EvaluateAsync(CalcSubjectEvaluationRequest request, CancellationToken ct);
}

/// <summary>Запит обчислення рядків суб'єкта.</summary>
/// <param name="MethodologyId">Методологія.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Bounds">Межі періоду (включно).</param>
/// <param name="SourceProjectId">Проєкт документів-джерел <c>DOCVALUE</c>.</param>
/// <param name="Rows">Рядки джерела.</param>
public sealed record CalcSubjectEvaluationRequest(
    int MethodologyId,
    int PeriodKey,
    PeriodBounds Bounds,
    int? SourceProjectId,
    IReadOnlyList<CalcSubjectRow> Rows);

/// <summary>Рядок джерела суб'єкта.</summary>
/// <param name="Key">Ключ рядка.</param>
/// <param name="Date">Дата рядка; <c>null</c> — кінець періоду.</param>
/// <param name="Arguments">Аргументи (колонки джерела).</param>
public sealed record CalcSubjectRow(string Key, DateOnly? Date, IReadOnlyList<CalculationArgument> Arguments);

/// <summary>Calculation summary.</summary>
/// <param name="Outputs">Row results (DocumentId = 0: the owner is the subject).</param>
/// <param name="RowsWithoutVersion">Rows whose date has no published version.</param>
/// <param name="RowsWithErrors">Rows where at least one output was not calculated.</param>
public sealed record CalcSubjectEvaluation(
    IReadOnlyList<CalculationOutput> Outputs, int RowsWithoutVersion, int RowsWithErrors)
{
    /// <summary>
    /// ✎ integ-flert-methodologies: rows rejected by the script (<c>reject when</c>, the <c>registry as of</c> date is empty or outside
    /// the period) — without a result, like a document row with the issue <c>CategoryRuleRejected</c>; the run does not stop.
    /// </summary>
    public IReadOnlyList<CalcSubjectRejection> Rejections { get; init; } = [];

    /// <summary>Rows rejected by the script.</summary>
    public int RowsRejected => Rejections.Count;

    /// <summary>The gas compositions the rows were calculated with although their components do not add up to 100 %, each once.</summary>
    public IReadOnlyList<CalcSubjectComposition> Compositions { get; init; } = [];
}

/// <summary>A gas composition a calculation without a document used although its components do not add up to 100 %.</summary>
/// <param name="CaseEntryId">The composition; <c>null</c> - the entry stands for the ones that are only counted.</param>
/// <param name="Sum">Sum of its components, mol %; 0 - it has none; <c>null</c> - not one composition.</param>
/// <param name="Count">How many compositions the entry stands for.</param>
public sealed record CalcSubjectComposition(long? CaseEntryId, decimal? Sum, int Count = 1);

/// <summary>✎ integ-flert-methodologies: відхилений рядок суб'єкта (проблема виду <c>CategoryRuleRejected</c>).</summary>
/// <param name="RowKey">Ключ рядка джерела.</param>
/// <param name="Reason">Причина: умова <c>reject when</c> або причина <c>registry as of</c>.</param>
/// <param name="RowNumber">✎ AC-7: номер рядка в результаті запиту джерела, з 1; 0 — невідомо.</param>
public sealed record CalcSubjectRejection(string RowKey, string Reason, int RowNumber = 0)
{
    /// <summary>
    /// ✎ sync-months-outside-project (AC-2): the source document template whose value the row read and did not get
    /// (<c>DOCVALUE</c> gave no number) before the script rejected it; <c>null</c> — the row read every source value it asked for.
    /// The month is the run month: a run without a document reads the source document of its own month.
    /// </summary>
    public string? MissingSourceTemplate { get; init; }
}

/// <summary>✎ sync-months-outside-project (AC-2): the stored marker of a rejection caused by a missing source value.</summary>
public static class CalcSubjectRejectionCodes
{
    /// <summary><c>calc.CalculationIssue.ErrorCode</c> of such a rejection; <c>StepCode</c> holds the source template code.</summary>
    public const string MissingSource = "#NOSOURCE";

    /// <summary><c>ErrorCode</c> of a stream row that no methodology rule matched.</summary>
    public const string NoMethodologyRule = "#NORULE";
}

/// <summary>✎ fx-flert-fg-new-version (AC-2, MED-1): періоди на заміщених версіях і позначка набору версій суб'єкта.</summary>
/// <param name="Periods">Відкриті й погоджені періоди, чиї актуальні результати — на заміщеній версії.</param>
/// <param name="VersionMark">Найбільший Id опублікованої версії методологій суб'єкта: нова версія — нова позначка.</param>
public sealed record CalcSubjectSupersededPeriods(IReadOnlySet<int> Periods, int VersionMark)
{
    /// <summary>There are no superseded versions.</summary>
    public static CalcSubjectSupersededPeriods None { get; } = new(new HashSet<int>(), 0);
}
