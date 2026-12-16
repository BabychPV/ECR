// src/Ecr.Application/Ports/ICalcSubjectStore.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Сховище суб'єктів розрахунку — розрахунків без документа (DESIGN-pi-composition-methodology §4, людина 09.12 Q4).
/// </summary>
/// <remarks>
/// ⛔ Погоджений період незмінний (B69, AC-3): <see cref="CompleteRunAsync"/> перевіряє стан під блокуванням рядка періоду в
/// транзакції запису і не пише нічого, якщо період погоджено, — навіть коли перевірка до прогону його ще бачила відкритим.
/// </remarks>
public interface ICalcSubjectStore
{
    /// <summary>Усі суб'єкти (активні й вимкнені) з кодом методології і транспортом джерела.</summary>
    /// <param name="ct">Скасування.</param>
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

    /// <summary>Періоди суб'єкта, що вже рахувались чи погоджені, від нових до старих.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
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
    /// Однією транзакцією: блокує рядок періоду, перевіряє, що він не погоджений, пише результати прогону (без документа),
    /// знімає актуальність із попереднього прогону суб'єкта × періоду і робить актуальним цей, фіксує стан періоду.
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
    /// ✎ fx-calc-subject-recalc-triggers: поточні штампи ВХОДІВ суб'єкта за періодами (<see cref="Calculations.Subjects.CalcSubjectInputStamp"/>)
    /// — записи довідників, чинні в місяці (ребра <c>cfg.RegistryUse</c> версій методологій суб'єкта й правил потоку та
    /// <c>REG*</c> їхніх скриптів), і значення документів-джерел <c>DOCVALUE</c> проєкту суб'єкта за місяць. Штамп іншого місяця від
    /// правки поза ним не змінюється (AC-2, AC-3).
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKeys">Періоди РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Період → штамп (64 символи, префікс <c>s2</c>); суб'єкта немає — порожньо.</returns>
    public Task<IReadOnlyDictionary<int, string>> CompositionStampsAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// ✎ PERF-5 (аудит calc-perf): прохід штампів по ВСІХ суб'єктах — токени довідників (агрегати по всьому <c>dic.RegistryEntry</c>
    /// і <c>dic.RegistryValue</c>) читаються раз на прохід, а не раз на суб'єкт. Лише для проходу (<c>CalcSubjectCompositionSweep</c>):
    /// прогін і погодження рахують штамп зі свіжими токенами. Повертає область — до її закриття токени спільні.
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
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="registryIds">Довідники.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — читає хоч один.</returns>
    public Task<bool> ReadsAnyRegistryAsync(int subjectId, IReadOnlyCollection<int> registryIds, CancellationToken ct)
        => Task.FromResult(true);

    /// <summary>
    /// ✎ project-window (етап 4d, §7.5): які з місяців суб'єкта — «без проєкту» під новими правилами потоків
    /// (<see cref="Calculations.Subjects.CalcSubjectSync.StreamOwner.WithoutProject"/>): місяць без проєкту-власника, коли всі
    /// проєкти потоку мають <c>StreamEnforcement = 1</c>, або місяць, чий власник під новими правилами — ще чернетка.
    /// Такі місяці не рахуються й не погоджуються. Типово — жодного (старі правила).
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKeys">Місяці РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Місяці без проєкту серед <paramref name="periodKeys"/>.</returns>
    public Task<IReadOnlySet<int>> PeriodsWithoutProjectAsync(int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<int>>(new HashSet<int>());

    /// <summary>
    /// ✎ огляд #1111 №1: остання зміна входів, які читає прогін кожного періоду (записи довідників, чинні в місяці, — момент
    /// системної історії; документи-джерела року — момент останньої правки), UTC. Для періодів зі штампом старого формату: зміна
    /// пізніша за прогін — період застарів, а не «вихідна точка».
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKeys">Періоди РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Період → момент; періоду без відомого моменту в словнику немає.</returns>
    public Task<IReadOnlyDictionary<int, DateTime>> LastInputChangesAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// ✎ fx-flert-fg-new-version (AC-2): періоди, чиї актуальні результати пораховано ЗАМІЩЕНОЮ версією методології — виведеною з
    /// обігу (<c>Deprecated</c>), коли від тієї самої дати вже опубліковано нову (нова версія замість старої тексту). Такий
    /// період застарів, хоч входи (штамп) не змінилися.
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKeys">Періоди РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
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
    /// ✎ integ-flert-ui (огляд #1100 №2): запам'ятовує в прогоні штамп складу, на якому його запущено
    /// (<c>CalculationRun.SourceStateJson</c>; у прогонів суб'єктів це поле інакше порожнє).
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
    /// ✎ integ-flert-ui: рядки експорту результатів розрахунків-суб'єктів за період з <c>rpt.v_FlaringResults</c> (той самий
    /// вид, що читають звіти), упорядковані за суб'єктом, рядком і виходом.
    /// </summary>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="subjectId">Суб'єкт; <c>null</c> — усі.</param>
    /// <param name="maxRows">Стеля рядків.</param>
    /// <param name="ct">Скасування.</param>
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

    /// <summary>Стеля рядків <c>calc.CalculationIssue</c> одного прогону суб'єкта (решта — лише лічильник у підсумку).</summary>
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
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectOwnerProject>> OwnerProjectsAsync(int subjectId, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 4, §7.6): повертає погоджений період у роботу (Approved → Open) під блокуванням рядка періоду.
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
    /// ✎ project-window (екран «рік → проєкт-джерело»): записи <c>calc.CalcSubjectSourceProject</c> суб'єкта з проєктом і
    /// кількістю погоджених місяців року, від старих років до нових.
    /// </summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectSourceYear>> ListSourceYearsAsync(int subjectId, CancellationToken ct);

    /// <summary>✎ project-window: проєкт — кандидат у джерело документів (дати, рік, стан); <c>null</c> — проєкту немає.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectSourceCandidate?> FindSourceCandidateAsync(int projectId, CancellationToken ct);

    /// <summary>✎ project-window: проєкти не в архіві — кандидати в джерело документів, за кодом.</summary>
    /// <param name="ct">Скасування.</param>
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
    /// 409 <c>calcSubjectSourceYearConcurrent</c> — запис на рік щойно створив інший запит (програш гонки на первинному ключі).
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
    /// Чи відповідає проєкт рокові запису: рік потрапляє в дати проєкту (<c>PeriodStart…PeriodEnd</c>) або дорівнює рокові
    /// проєкту (<c>doc.Project.[Year]</c> — підпис, не ідентичність, тому він лише розширює правило дат).
    /// </summary>
    /// <remarks>
    /// Міграція <c>PW02StreamWindow</c> і провізія пишуть запис на <c>COALESCE([Year], YEAR(PeriodStart))</c> — такий запис
    /// це правило приймає завжди.
    /// </remarks>
    /// <param name="year">Рік запису.</param>
    public bool Covers(int year) => Year == year || (year >= PeriodStart.Year && year <= PeriodEnd.Year);
}

/// <summary>✎ project-window (§7.7): стан проєкту-джерела документів суб'єкта на рік.</summary>
public enum CalcSubjectSourceState
{
    /// <summary>Методології суб'єкта документів-джерел не читають і запису на рік немає — проєкт не потрібен.</summary>
    NotNeeded = 0,

    /// <summary>Запис на рік є, проєкт чинний.</summary>
    Found = 1,

    /// <summary>Методології читають документи-джерела (<c>DOCVALUE</c>), а запису на рік немає.</summary>
    Missing = 2,

    /// <summary>Запис на рік є, але проєкт в архіві (або архівується) — його документи для запуску не читаються.</summary>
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

    /// <summary>
    /// ✎ integ-calc-streams-live (огляд #1118 MED): тіньовий потік <c>X_PI</c> поруч із суб'єктом <c>X</c>
    /// (<see cref="Domain.Entities.Calculations.CalcSubject.ShadowSuffix"/>) — не погоджується й не йде у звіти.
    /// </summary>
    public bool IsShadow { get; init; }
}

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §3): сховище синку потоку — конфігурація потоку, стан, голови рядків і
/// атомарний запис (рядки + стан + водяний знак однією транзакцією).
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
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct);

    /// <summary>Активні потоки з розкладом (для <c>RecurringScheduleService</c>).</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledAsync(CancellationToken ct);

    /// <summary>
    /// Потоки з розкладом, що читають сутність джерела <paramref name="sourceEntityId"/> (будь-якого її стану): їх знімають з
    /// планувальника при вимкненні сутності й повертають при ввімкненні (fx-source-entity-active-toggle).
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Потік і його cron.</returns>
    public Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledBySourceEntityAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>Стан синку; <c>null</c> — ще не синкався.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CalcSubjectSyncStateInfo?> FindSyncStateAsync(int subjectId, CancellationToken ct);

    /// <summary>Голови всіх рядків потоку (ключ, ID події, час, період, хеш).</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectRowHead>> ListRowHeadsAsync(int subjectId, CancellationToken ct);

    /// <summary>Погоджені періоди потоку.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlySet<int>> ApprovedPeriodsAsync(int subjectId, CancellationToken ct);

    /// <summary>
    /// Upsert і видалення рядків, проблеми B69 (зміни в погоджених періодах), стан синку з НОВИМ водяним знаком, «брудні» й
    /// відкладені періоди. ✎ PERF-4: короткими транзакціями — намір (змінені періоди брудні ДО рядків), пакети рядків, фінал зі
    /// станом і водяним знаком; перерваний запис наступний синк доводить до того самого стану. ⛔ Водяний знак пишеться лише
    /// фіналом — після невдалого запису він не рухається. ⛔ review LOW-2: погоджені періоди читаються в КОЖНІЙ транзакції —
    /// рядок періоду, погодженого після планування, не змінюється й не видаляється (лише проблема й відкладений період).
    /// </summary>
    /// <param name="write">Що записати.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Брудні періоди (прогін ще не поставлено) і відкладені.</returns>
    public Task<CalcSubjectSyncCommit> CommitSyncAsync(CalcSubjectSyncWrite write, CancellationToken ct);

    /// <summary>review MED-1: знімає з брудних періоди, для яких прогін поставлено.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="enqueued">Поставлені періоди.</param>
    /// <param name="ct">Скасування.</param>
    public Task ClearDirtyPeriodsAsync(int subjectId, IReadOnlyList<int> enqueued, CancellationToken ct);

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
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Місяці з прогонами або <c>null</c>.</returns>
    public Task<IReadOnlySet<int>?> PeriodsWithRunsAsync(int subjectId, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<int>?>(null);

    /// <summary>
    /// ✎ project-window (етап 4d): скільки відкритих розбіжностей заморожених місяців потоку (<c>calc.CalcSubjectIssue</c>,
    /// <c>ResolvedAt IS NULL</c>) — «відкладені зміни» стану потоку. Типово 0.
    /// </summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Кількість.</returns>
    public Task<int> OpenStreamIssueCountAsync(int subjectId, CancellationToken ct) => Task.FromResult(0);
}

/// <summary>Конфігурація потоку для синку.</summary>
/// <param name="Subject">Суб'єкт.</param>
/// <param name="ViewName">Ім'я вʼюхи (код сутності джерела).</param>
/// <param name="Stream">Налаштування потоку.</param>
/// <param name="Slots">Слоти розпакування.</param>
/// <param name="Projects">Привʼязані проєкти з періодами й фільтрами.</param>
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
/// Чинне зміщення вікна проєкту, днів (після кінця): ✎ project-window — власне або системне типове (COALESCE у запиті).
/// </param>
/// <param name="OffsetBeforeDays">Зміщення звʼязку до початку.</param>
/// <param name="OffsetAfterDays">Зміщення звʼязку після кінця.</param>
/// <param name="Filter">Фільтр обʼєкта; порожньо — усі рядки.</param>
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
    /// ✎ project-window (етап 4b): проєкт під новими правилами потоків (<c>doc.Project.StreamEnforcement = 1</c>). Типово
    /// <c>false</c> — старі правила, жодної зміни поведінки.
    /// </summary>
    public bool Enforced { get; init; }

    /// <summary>✎ project-window (етап 4c): проєкт архівний або архівується (<c>Status = Archived</c> чи <c>IsArchiving</c>).</summary>
    public bool Archived { get; init; }

    /// <summary>
    /// ✎ project-window (етап 4d, рішення 23-A): проєкт — чернетка (<c>Status = Draft</c>). Під новими правилами його місяці
    /// «без проєкту», доки проєкт не активовано: рядки читаються й зберігаються, але не рахуються.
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
    /// <summary>review MED-1: змінені відкриті періоди, прогін яких ще не поставлено.</summary>
    public IReadOnlyList<int> DirtyPeriods { get; init; } = [];

    /// <summary>review MED-4: погоджені періоди зі змінами джерела, що чекають повторного відкриття.</summary>
    public IReadOnlyList<int> DeferredPeriods { get; init; } = [];
}

/// <summary>Порожня область (сховище без спільних токенів).</summary>
internal sealed class NoScope : IDisposable
{
    /// <summary>Єдиний екземпляр.</summary>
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
    /// ✎ project-window (етап 4c, §7.4): вид запису розбіжності потоку (<c>calc.CalcSubjectIssue.Kind</c>) — місяць
    /// заморожено під новими правилами проєкту; <c>null</c> — старі правила, лише проблема прогону (B69), як доти.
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
    /// ✎ project-window (етап 4c, §7.4): місяці, заморожені проєктами потоку (вікно закрите, архів), — сховище додає їх
    /// до погоджених у кожній своїй перевірці запису. <c>null</c> — лише погоджені, як доти.
    /// </summary>
    public Calculations.Subjects.CalcSubjectSync.StreamFreeze? Freeze { get; init; }
}

/// <summary>Підсумок запису синку.</summary>
/// <param name="DirtyPeriods">Брудні періоди — поставити прогін і зняти (<see cref="ICalcSubjectSyncStore.ClearDirtyPeriodsAsync"/>).</param>
/// <param name="Conflicts">Змін у погоджених періодах (після перевірки в транзакції).</param>
/// <param name="DeferredPeriods">Відкладені періоди.</param>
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
    string MethodologyVersion);

/// <summary>✎ fx-calc-subject-followups: чим закінчився запис прогону суб'єкта.</summary>
public enum CalcSubjectCompleteOutcome
{
    /// <summary>Результати записано, прогін актуальний.</summary>
    Written,

    /// <summary>Період погоджено: нічого не записано, прогін <c>Failed</c>.</summary>
    PeriodApproved,

    /// <summary>
    /// AC-3: актуальним уже є прогін, що стартував пізніше (більший Id): старіший не перезаписує новіших чисел, прогін
    /// <c>Failed</c>.
    /// </summary>
    NewerRunCurrent,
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

/// <summary>Результат погодження періоду.</summary>
public enum CalcSubjectApproveOutcome
{
    /// <summary>Погоджено.</summary>
    Approved,

    /// <summary>Період ще не рахувався.</summary>
    NotCalculated,

    /// <summary>Уже погоджено.</summary>
    AlreadyApproved,

    /// <summary>
    /// ✎ AZ-9: склад (входи штампа) змінився після прогону — перевірено в транзакції погодження, під блокуванням рядка
    /// періоду; нічого не погоджено.
    /// </summary>
    CompositionStale,
}

/// <summary>
/// Обчислення рядків суб'єкта розрахунку методологією без документа (реалізація — <c>Ecr.Calculations</c>).
/// </summary>
public interface ICalcSubjectEvaluator
{
    /// <summary>Рахує рядки: версія — чинна на дату рядка; модуль — скрипт.</summary>
    /// <param name="request">Що рахувати.</param>
    /// <param name="ct">Скасування.</param>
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

/// <summary>Підсумок обчислення.</summary>
/// <param name="Outputs">Результати рядків (DocumentId = 0: власник — суб'єкт).</param>
/// <param name="RowsWithoutVersion">Рядків, для дати яких немає опублікованої версії.</param>
/// <param name="RowsWithErrors">Рядків, де хоч один вихід не порахувався.</param>
public sealed record CalcSubjectEvaluation(
    IReadOnlyList<CalculationOutput> Outputs, int RowsWithoutVersion, int RowsWithErrors)
{
    /// <summary>
    /// ✎ integ-flert-methodologies: рядки, відхилені скриптом (<c>reject when</c>, дата <c>registry as of</c> порожня чи поза
    /// періодом) — без результату, як рядок документа з проблемою <c>CategoryRuleRejected</c>; прогін не зупиняється.
    /// </summary>
    public IReadOnlyList<CalcSubjectRejection> Rejections { get; init; } = [];

    /// <summary>Рядків, відхилених скриптом.</summary>
    public int RowsRejected => Rejections.Count;
}

/// <summary>✎ integ-flert-methodologies: відхилений рядок суб'єкта (проблема виду <c>CategoryRuleRejected</c>).</summary>
/// <param name="RowKey">Ключ рядка джерела.</param>
/// <param name="Reason">Причина: умова <c>reject when</c> або причина <c>registry as of</c>.</param>
/// <param name="RowNumber">✎ AC-7: номер рядка в результаті запиту джерела, з 1; 0 — невідомо.</param>
public sealed record CalcSubjectRejection(string RowKey, string Reason, int RowNumber = 0);

/// <summary>✎ fx-flert-fg-new-version (AC-2, MED-1): періоди на заміщених версіях і позначка набору версій суб'єкта.</summary>
/// <param name="Periods">Відкриті й погоджені періоди, чиї актуальні результати — на заміщеній версії.</param>
/// <param name="VersionMark">Найбільший Id опублікованої версії методологій суб'єкта: нова версія — нова позначка.</param>
public sealed record CalcSubjectSupersededPeriods(IReadOnlySet<int> Periods, int VersionMark)
{
    /// <summary>Немає заміщених версій.</summary>
    public static CalcSubjectSupersededPeriods None { get; } = new(new HashSet<int>(), 0);
}
