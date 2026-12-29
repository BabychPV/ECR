// src/Ecr.Application/Ports/IDocumentCalcStatusStore.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-577 (L3): document calculation state facts — stale months, recalculation jobs queued and running, the latest
/// current run and the latest failure. Read only; the rules (which months can be recalculated, visibility) are in
/// <c>GetDocumentCalcStatusHandler</c>.
/// </summary>
public interface IDocumentCalcStatusStore
{
    /// <summary>Застарілі місяці документа — той самий предикат, що картка (<c>StaleResultsByIdsQuery</c>), по місяцю.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="periodKey">Період запиту.</param>
    /// <param name="year">Рік річної розкладки: усі місяці року з актуальним прогоном проєкту; <c>null</c> — лише <paramref name="periodKey"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Застарілі місяці за зростанням (UTC); порожньо — застарілих немає.</returns>
    public Task<IReadOnlyList<StaleMonthFact>> StaleMonthsAsync(
        long documentId, int projectId, int periodKey, int? year, CancellationToken ct);

    /// <summary>
    /// fx-approved-month-mark: months with an approved sheet whose methodologies or formulas read data of another month that was changed after the
    /// approval. The approved numbers stay.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Every such month once, with the first change (UTC).</returns>
    public Task<IReadOnlyList<StaleMonthFact>> ApprovedReadsChangedAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// The queued and running jobs that calculate the document: its recalculations, the formulas of an edit, the jobs of its project that name
    /// it. What is owed without such a job is known by <see cref="ISourceCascadePendingGate"/> alone.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="year">Year on the screen: a job of formulas is listed only when it touches this year, as the gate holds it.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>The jobs, and the moment before anything of them was read.</returns>
    public Task<ActiveRecalculations> ActiveAsync(long documentId, int year, CancellationToken ct);

    /// <summary>Кінець останнього актуального прогону документа (власного чи проєктного) за періоди.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="periodKeys">Періоди.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<DateTime?> CalculatedAtAsync(
        long documentId, int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    /// <summary>
    /// The failed recalculations of the document after <paramref name="sinceUtc"/>, newest first: the last one of each month and author. A
    /// reader limited to months is shown the newest one he may see.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sinceUtc">Lower bound (exclusive), UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<RecalculationFailureFact>> LastFailuresAsync(long documentId, DateTime sinceUtc, CancellationToken ct);

    /// <summary>
    /// The same for a year layout: only failures of months of the year that have no successful calculation after them. A calculation of another
    /// month of the year does not count; only for a failure of an unknown month any month of the year does.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="projectId">Its project.</param>
    /// <param name="year">Year.</param>
    /// <param name="sinceUtc">Lower bound (exclusive), UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<RecalculationFailureFact>> LastFailuresOfYearAsync(
        long documentId, int projectId, int year, DateTime sinceUtc, CancellationToken ct);
}

/// <summary>Застарілий місяць.</summary>
/// <param name="PeriodKey">Місяць.</param>
/// <param name="Since">Відколи, UTC.</param>
/// <param name="Cause">What has changed since the approval (<see cref="IDocumentCalcStatusStore.ApprovedReadsChangedAsync"/>); <c>null</c> - not told.</param>
public sealed record StaleMonthFact(int PeriodKey, DateTime? Since, ApprovedReadsCause? Cause = null)
{
    /// <summary>The job of its formulas was lost: a run takes this mark away, also from a first month that is approved and keeps rows of open months.</summary>
    public bool FormulasLost { get; init; }
}

/// <summary>F12: what has changed since the approval of a month.</summary>
/// <param name="DataChanged">A value or a row that the sheet reads.</param>
/// <param name="Versions">Methodologies and libraries another version of which is valid for the month now, by code, at most <see cref="MaxVersions"/>.</param>
/// <param name="VersionCount">How many changes of version there are in all: a methodology counts twice when two sheets were approved with different versions.</param>
public sealed record ApprovedReadsCause(bool DataChanged, IReadOnlyList<ApprovedVersionChange> Versions, int VersionCount)
{
    /// <summary>So many are named: more do not fit in a hint, and the answer is kept in memory for each document.</summary>
    public const int MaxVersions = 5;
}

/// <summary>A methodology that would calculate an approved month with another version today.</summary>
/// <param name="MethodologyId">Methodology or library.</param>
/// <param name="Code">Its code.</param>
/// <param name="NameL10n">Its name.</param>
/// <param name="ApprovedVersion">The version valid for the month at the approval; <c>null</c> - none was.</param>
/// <param name="Version">The version valid for the month now.</param>
/// <param name="PublishedAt">When it was published, UTC.</param>
public sealed record ApprovedVersionChange(
    int MethodologyId, string Code, LocalizedText NameL10n, string? ApprovedVersion, string Version, DateTime PublishedAt);

/// <summary>What <see cref="IDocumentCalcStatusStore.ActiveAsync"/> has read.</summary>
/// <param name="ReadAt">When the reading began (UTC), by the clock of the database: the one clock that all web servers share.</param>
/// <param name="Jobs">The jobs.</param>
public sealed record ActiveRecalculations(DateTime ReadAt, IReadOnlyList<ActiveRecalculationFact> Jobs);

/// <summary>Задача перерахунку документа в черзі чи в роботі.</summary>
/// <param name="JobId">Задача.</param>
/// <param name="State"><c>Queued</c>/<c>Running</c>.</param>
/// <param name="Percent">Прогрес.</param>
/// <param name="TargetKey">Ключ цілі черги в базі; <c>null</c> — Quartz (ціль — у <paramref name="JobId"/>).</param>
/// <param name="CreatedByUserId">Автор; <c>null</c> — системна.</param>
/// <param name="CreatedByDisplayName">Ім'я автора.</param>
/// <param name="QueuedAt">Перша постановка.</param>
/// <param name="StartedAt">Старт виконання; <c>null</c> — у черзі.</param>
/// <param name="StepDone">Ланцюжок року: зроблені місяці до цього кроку.</param>
/// <param name="StepTotal">Ланцюжок року: місяців разом.</param>
/// <param name="CurrentPeriodKey">Місяць кроку (чи період задачі).</param>
public sealed record ActiveRecalculationFact(
    string JobId,
    string State,
    int Percent,
    string? TargetKey,
    int? CreatedByUserId,
    string? CreatedByDisplayName,
    DateTime? QueuedAt,
    DateTime? StartedAt,
    int? StepDone,
    int? StepTotal,
    int? CurrentPeriodKey);

/// <summary>Провалений перерахунок.</summary>
/// <param name="JobId">Задача.</param>
/// <param name="FailedAt">Коли.</param>
/// <param name="ErrorCode">Код каталогу.</param>
/// <param name="CorrelationId">Кореляція.</param>
/// <param name="TargetKey">Ключ цілі; <c>null</c> — Quartz.</param>
/// <param name="CreatedByUserId">Автор; <c>null</c> — системна.</param>
/// <param name="PeriodKey">✎ b30: місяць кроку (чи період задачі) з payload; <c>null</c> — невідомий (Quartz).</param>
public sealed record RecalculationFailureFact(
    string JobId, DateTime FailedAt, string? ErrorCode, string? CorrelationId, string? TargetKey, int? CreatedByUserId,
    int? PeriodKey = null);
