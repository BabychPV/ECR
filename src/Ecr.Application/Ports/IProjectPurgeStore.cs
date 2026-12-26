using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ 25.11 (людина: видалити АКТИВНІ проєкти HSE401_2026, TEST_COORD_2026, HSE400_GOLD через інтерфейс): повне
/// видалення проєкту з усіма даними — факти для попереднього перегляду й саме видалення.
/// </summary>
/// <remarks>
/// Окремий порт, а не методи <see cref="IProjectStore"/>: у того десяток тестових підробок, і кожна мусила б
/// реалізувати видалення, якого не торкається (той самий аргумент, що в <see cref="IDocumentDeletionStore"/>).
/// </remarks>
public interface IProjectPurgeStore
{
    /// <summary>
    /// Що буде видалено і що цьому заважає. <c>null</c> — проєкту немає.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="lockForDelete">
    /// <c>true</c> — у транзакції видалення: рядок проєкту під <c>UPDLOCK</c>, щоб паралельна активація/архівація не
    /// проскочила між перевіркою і видаленням.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ProjectPurgeFacts?> ReadFactsAsync(int projectId, bool lockForDelete, CancellationToken ct);

    /// <summary>
    /// Видаляє всі дані проєкту: кожен документ (робочі дані — тим самим <see cref="IDocumentDeletionStore.DeleteAsync"/>,
    /// що й видалення чернетки, плюс історія погодження, якої в чернетки немає), прогони проєкту, похідні рядки — і
    /// сам проєкт (<see cref="IProjectStore.DeleteAsync"/>). Кличеться всередині транзакції викликача.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="documentIds">Документи проєкту (з <see cref="ReadFactsAsync"/> тієї самої транзакції).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки комірок видалено і скільки задач документів скасовано — для сліду в журналі безпеки.</returns>
    /// <exception cref="Errors.ConcurrencyConflictException">
    /// 409 <c>purgeConcurrentChange</c>: паралельно в проєкті з'явився документ чи інший рядок, якого немає у фактах
    /// (FK 547), — транзакція відкочується, нічого не видалено.
    /// </exception>
    public Task<ProjectPurgeResult> PurgeAsync(int projectId, IReadOnlyList<long> documentIds, CancellationToken ct);

    /// <summary>Locks the project (<c>UPDLOCK</c>) to the end of the transaction: the first lock of a portion, before the structure of its documents.</summary>
    /// <param name="projectId">Project; one that is gone locks nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The order of a move of the project to another version. The portion writes its progress into this row at its end.</remarks>
    public Task LockProjectAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// ✎ b29 (project-delete-large): лише документи порції — перша половина <see cref="PurgeAsync"/> (задачі, історія
    /// погодження, <see cref="IDocumentDeletionStore.DeleteAsync"/>), БЕЗ прогонів проєкту й рядка проєкту. Кличеться у
    /// СВОЇЙ транзакції порції: проєкт із ~200 Land-документами не тримає блокувань усіх документів одночасно.
    /// </summary>
    /// <param name="projectId">Проєкт (для відмови 409 <c>purgeConcurrentChange</c>).</param>
    /// <param name="documentIds">Документи порції.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки комірок видалено і скільки задач скасовано — у слід порції.</returns>
    public Task<ProjectPurgeResult> PurgeDocumentsAsync(int projectId, IReadOnlyList<long> documentIds, CancellationToken ct);

    /// <summary>
    /// ✎ b29: друга половина <see cref="PurgeAsync"/> — прогони рівня проєкту, похідні рядки й сам проєкт; документів у
    /// проєкті вже немає (інакше FK 547 → 409 <c>purgeConcurrentChange</c>, як у <see cref="PurgeAsync"/>).
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task PurgeProjectRowsAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// ✎ b29 AC-5 (P-1202-PURGE-PORTIONS): маркер «видалення не завершено» — у вже наявній колонці проєкту
    /// (<c>ExternalSettingsJson.purgePending</c>, без DDL; той самий прийом, що й <c>migratingTo</c>). Пишеться в транзакції
    /// порції разом із видаленням, тож збій порції не лишає лічильник попереду даних; зникає разом із рядком проєкту.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="progress">Скільки документів видалено з скількох.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task MarkPurgeIncompleteAsync(int projectId, ProjectPurgeProgress progress, CancellationToken ct);
}

/// <summary>
/// ✎ b29 AC-5: прогрес незавершеного видалення проєкту порціями — видалено <paramref name="Deleted"/> з
/// <paramref name="Total"/> документів.
/// </summary>
/// <param name="Deleted">Видалено документів.</param>
/// <param name="Total">Документів було на початку видалення.</param>
public sealed record ProjectPurgeProgress(int Deleted, int Total)
{
    /// <summary>Назва властивості-маркера в <c>ExternalSettingsJson</c>.</summary>
    public const string MarkerProperty = "purgePending";

    /// <summary>Читає маркер з <c>ExternalSettingsJson</c> проєкту; немає маркера чи JSON зіпсований — <c>null</c>.</summary>
    /// <param name="json">Вміст колонки.</param>
    public static ProjectPurgeProgress? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !json.Contains(MarkerProperty, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty(MarkerProperty, out var marker)
                && marker.TryGetProperty("deleted", out var deleted) && deleted.TryGetInt32(out var d)
                && marker.TryGetProperty("total", out var total) && total.TryGetInt32(out var t))
            {
                return new ProjectPurgeProgress(d, t);
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Не наш JSON — маркера немає.
        }

        return null;
    }
}

/// <summary>Підсумок видалення.</summary>
/// <param name="Cells">Видалено комірок.</param>
/// <param name="CancelledJobs">Скасовано задач (черга — одразу, виконувані — запит скасування) документів проєкту.</param>
public sealed record ProjectPurgeResult(long Cells, int CancelledJobs);

/// <summary>Попередження, що НЕ блокує видалення (рішення — за людиною).</summary>
public static class ProjectPurgeWarnings
{
    /// <summary>✎ 25.11 (R3 C2-g): проєкт золотих тестів HSE400 потрібен інструментам шаблону (<c>tools/hse400</c>).</summary>
    public const string Hse400Tools = "hse400Tools";

    /// <summary>Попередження для проєкту (порожньо — немає).</summary>
    /// <param name="excludeFromSources">
    /// ✎ no-hardcode-templates PR6: проєкт «не є джерелом даних» (золоті тести інструментів шаблону) — замість коду проєкту.
    /// </param>
    public static IReadOnlyList<string> For(bool excludeFromSources)
        => excludeFromSources ? [Hse400Tools] : [];
}

/// <summary>Документ, що буде видалений.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="BusinessKey">Ключ документа.</param>
/// <param name="TemplateCode">Код шаблону (може бути <c>null</c> для документів до B74).</param>
/// <param name="Cells">Скільки комірок зі значеннями.</param>
public sealed record ProjectPurgeDocument(long DocumentId, string BusinessKey, string? TemplateCode, long Cells);

/// <summary>Документ ІНШОГО проєкту, що читає дані цього (B80/P4: джерело прямого посилання).</summary>
/// <param name="DocumentId">Документ-споживач.</param>
/// <param name="BusinessKey">Його ключ.</param>
/// <param name="ProjectCode">Його проєкт.</param>
/// <param name="Reason">Чим залежить: <c>Source:&lt;код шаблону-джерела&gt;:&lt;рік&gt;</c> або <c>SourceEventMap</c>.</param>
public sealed record ProjectPurgeDependant(long DocumentId, string BusinessKey, string ProjectCode, string Reason);

/// <summary>Кількості рядків, що зникнуть разом із проєктом.</summary>
/// <param name="Cells">Комірки.</param>
/// <param name="CalculationResults">Результати розрахунків.</param>
/// <param name="CalculationRuns">Прогони розрахунків.</param>
/// <param name="CalculationIssues">Проблеми розрахунків.</param>
/// <param name="ApprovalEvents">Події погодження.</param>
/// <param name="ApprovalStates">Стани аркуш × період.</param>
/// <param name="SubmissionSnapshots">Зрізи подання.</param>
/// <param name="Periods">Періоди проєкту.</param>
public sealed record ProjectPurgeCounts(
    long Cells,
    long CalculationResults,
    long CalculationRuns,
    long CalculationIssues,
    long ApprovalEvents,
    long ApprovalStates,
    long SubmissionSnapshots,
    long Periods);

/// <summary>
/// ✎ project-window (етап 4, §7.8; рішення 16-B): дані потоків розрахунку за місяці ЦЬОГО проєкту, які видаляються разом із
/// ним. Місяць проєкту — той, чий власник (<c>StreamOwner</c>: єдина прив'язка, у дати проєкту якої потрапляє перший день
/// місяця) — цей проєкт. Довідкові потоки (без методології й без правил рядка) не рахуються й не чіпаються.
/// </summary>
/// <param name="SourceRows">Збережені рядки потоків (<c>calc.CalcSubjectSourceRow</c>).</param>
/// <param name="Runs">Запуски (<c>calc.CalculationRun</c> потоку).</param>
/// <param name="Results">Результати (<c>calc.CalculationResult</c> потоку).</param>
/// <param name="Issues">Розбіжності місяців без запуску (<c>calc.CalcSubjectIssue</c>).</param>
/// <param name="Periods">Стани місяців потоку (<c>calc.CalcSubjectPeriod</c>: погодження, вказівник на запуск).</param>
/// <param name="SourceProjectYears">Записи «рік → проєкт-джерело документів» на цей проєкт (<c>calc.CalcSubjectSourceProject</c>).</param>
/// <param name="ApprovedPeriods">
/// Скільки з <paramref name="Periods"/> ПОГОДЖЕНІ — видаляються без повернення в роботу (рішення людини 14.12: не блокує,
/// але людина бачить число до підтвердження).
/// </param>
public sealed record ProjectPurgeStreamCounts(
    long SourceRows, long Runs, long Results, long Issues, long Periods, int SourceProjectYears, long ApprovedPeriods = 0);

/// <summary>Усе, з чого обробник вирішує, чи проєкт можна видалити з даними, і що показати людині.</summary>
/// <param name="Code">Код проєкту.</param>
/// <param name="Status">Стан.</param>
/// <param name="IsArchiving">Триває архівація.</param>
/// <param name="TemplateVersionId">Основна версія шаблону (для журналу змін).</param>
/// <param name="Documents">Документи проєкту.</param>
/// <param name="Counts">Кількості.</param>
/// <param name="DataMonths">Ключі періодів (<c>yyyyMM</c>), у яких документи проєкту мають екземпляри таблиць.</param>
/// <param name="ArchivedPeriodKeys">Ключі періодів, дані яких перенесено в архів (<c>arc.*</c>, B69).</param>
/// <param name="Dependants">Документи інших проєктів, що читають цей.</param>
/// <param name="EventMaps">Документи ЦЬОГО проєкту з мапами подій джерела (<c>ext.SourceEventMap</c>) — їх прибирають у Sources.</param>
/// <param name="ApprovedMonths">Ключі періодів, у яких є затверджені аркуші (видаляються без повернення — у журнал).</param>
/// <param name="Warnings">Попередження без блокування (<see cref="ProjectPurgeWarnings"/>).</param>
/// <param name="Incomplete">✎ b29 AC-5: попереднє видалення порціями обірвалось — скільки вже видалено; <c>null</c> — ні.</param>
/// <param name="CalcSubjectStreams">
/// ✎ integ-calc-pi-1 (review MED-3): коди потоків розрахунку, привʼязаних до проєкту (<c>calc.CalcSubjectProject</c>) —
/// звʼязки видаляються разом із проєктом; не блокує видалення. ✎ project-window (§7.8): рядки, запуски, результати й
/// розбіжності місяців цього проєкту в НЕдовідкових потоках видаляються теж — кількості в
/// <see cref="ProjectPurgeFacts.CalcSubjectStreamData"/>.
/// </param>
public sealed record ProjectPurgeFacts(
    string Code,
    ProjectStatus Status,
    bool IsArchiving,
    int TemplateVersionId,
    IReadOnlyList<ProjectPurgeDocument> Documents,
    ProjectPurgeCounts Counts,
    IReadOnlyList<int> DataMonths,
    IReadOnlyList<int> ArchivedPeriodKeys,
    IReadOnlyList<ProjectPurgeDependant> Dependants,
    IReadOnlyList<ProjectPurgeDependant> EventMaps,
    IReadOnlyList<int> ApprovedMonths,
    IReadOnlyList<string> Warnings,
    ProjectPurgeProgress? Incomplete = null,
    IReadOnlyList<string>? CalcSubjectStreams = null)
{
    /// <summary>✎ project-window (§7.8): що з даних потоків розрахунку піде разом із проєктом; <c>null</c> — не рахувалось.</summary>
    public ProjectPurgeStreamCounts? CalcSubjectStreamData { get; init; }
}
