// src/Ecr.Application/Ports/ISourceApprovalChangeTrigger.cs
namespace Ecr.Application.Ports;

/// <summary>Який перехід аркуша-джерела змінив те, що бачать залежні документи.</summary>
public enum SourceApprovalChange
{
    /// <summary>Остаточне затвердження (останній крок маршруту): аркуш × період став <c>Approved</c>.</summary>
    Approved,

    /// <summary>Повернення в роботу ЗІ стану <c>Approved</c>.</summary>
    Reopened,

    /// <summary>
    /// B80 N5: правка комірки джерела (не перехід стану; лише оцінка впливу для діалогу: за <c>any</c> залежні
    /// перераховуються самі, затверджені — пропускаються).
    /// </summary>
    Edited,
}

/// <summary>Видалення документа-джерела: що перерахувати після нього.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="Years">Роки документа.</param>
/// <param name="ProjectId">Проєкт документа.</param>
/// <param name="SourceTemplateIds">Шаблони-джерела документа.</param>
public sealed record SourceDocumentDeletion(
    long DocumentId, IReadOnlyList<int> Years, int? ProjectId, IReadOnlyList<int> SourceTemplateIds);

/// <summary>
/// B80 (N2a, RW.2 T-A/T-B/T-C): за зв'язкою джерела в стані <c>ApprovedOnly</c> залежні бачать лише затверджені
/// місяці джерела, тож перерахунок залежних ставлять три дії: остаточне затвердження аркуша джерела, повернення
/// в роботу із затвердженого і видалення документа-джерела.
/// </summary>
/// <remarks>
/// ⛔ Викликати лише ПІСЛЯ коміту дії. Реалізація не кидає (крім скасування): збій постановки — у журнал, дію
/// користувача він не валить. За стану <c>Any</c> і за вимкненим бітом <c>RecalculateDependents</c> — нічого.
/// </remarks>
public interface ISourceApprovalChangeTrigger
{
    /// <summary>Аркуш (оригінал) документа × період остаточно затверджено або повернуто із затвердженого.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період аркуша.</param>
    /// <param name="change">Перехід.</param>
    /// <param name="userId">Хто діяв.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task OnSourceSheetApprovalChangedAsync(
        long documentId, int sheetDefId, int periodKey, SourceApprovalChange change, int? userId, CancellationToken ct);

    /// <summary>
    /// B80 N5 (D-554): те саме, але з ЯВНИМ перекриттям адміністратора — залежні перераховуються і ЗАТВЕРДЖЕНІ
    /// (право перевірено викликачем: <c>Calculation.RecalculateApprovedDependents</c>); хто й чому — в журнал записів аркушів.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період аркуша.</param>
    /// <param name="change">Перехід.</param>
    /// <param name="userId">Хто діяв.</param>
    /// <param name="approvedOverride">Перекриття; <c>null</c> — як без нього.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Типова реалізація перекриття відкидає (фейки тестів); справжня — <c>SourceApprovalChangeTrigger</c>.</remarks>
    public Task OnSourceSheetApprovalChangedAsync(
        long documentId, int sheetDefId, int periodKey, SourceApprovalChange change, int? userId,
        ApprovedRecalculationOverride? approvedOverride, CancellationToken ct)
        => OnSourceSheetApprovalChangedAsync(documentId, sheetDefId, periodKey, change, userId, ct);

    /// <summary>
    /// B80 N5 (D-554, рішення людини 19.11): адміністратор явно просить перерахувати ЗАТВЕРДЖЕНІ залежні документа-джерела
    /// (після правки комірок). Зв'язки — будь-якого стану (<c>any</c> і <c>approvedOnly</c>), чий шаблон-джерело — шаблон
    /// документа, з читанням з документа; ставиться та сама злита задача з перекриттям. Право й причину перевіряє
    /// ендпоінт; збій постановки НЕ ковтається (дія явна).
    /// </summary>
    /// <param name="documentId">Документ-джерело.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період аркуша.</param>
    /// <param name="approvedOverride">Хто й чому.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки задач поставлено (по зв'язці × року × місяцю).</returns>
    public Task<int> RequestApprovedDependentsRecalculationAsync(
        long documentId, int sheetDefId, int periodKey, ApprovedRecalculationOverride approvedOverride, CancellationToken ct)
        => Task.FromResult(0);

    /// <summary>
    /// The same with the months the assessment has shown (<see cref="SourceImpact.CascadeMonths"/>): a page of a monthly source is asked for with
    /// them, its own month and the months it holds (F217); a yearly or quarterly source always with the whole year (D-581).
    /// </summary>
    /// <param name="documentId">Документ-джерело.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період аркуша.</param>
    /// <param name="cascadeMonths">Months 1-12; <c>null</c> - not known.</param>
    /// <param name="approvedOverride">Хто й чому.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки задач поставлено.</returns>
    public Task<int> RequestApprovedDependentsRecalculationAsync(
        long documentId, int sheetDefId, int periodKey, IReadOnlyList<int>? cascadeMonths,
        ApprovedRecalculationOverride approvedOverride, CancellationToken ct)
        => RequestApprovedDependentsRecalculationAsync(documentId, sheetDefId, periodKey, approvedOverride, ct);

    /// <summary>ДО видалення: чи документ — джерело зв'язки <c>ApprovedOnly</c>, і які його роки; інакше <c>null</c>.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<SourceDocumentDeletion?> PrepareDocumentDeletionAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Before the deletion, in its transaction: the documents with their open months that read this one through a source of state
    /// <c>Any</c>, whose numbers count without approval. Under <c>ApprovedOnly</c> nobody has read a document that may still be deleted.
    /// </summary>
    /// <remarks>Unlike the rest of the port it throws: "not read" must not look like "nobody reads it".</remarks>
    /// <param name="documentId">The document to be deleted.</param>
    /// <param name="projectId">Its project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<(int ProjectId, CalculationTarget Target)>> ListReadersInAnyStateAsync(
        long documentId, int projectId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<(int ProjectId, CalculationTarget Target)>>([]);

    /// <summary>ПІСЛЯ коміту видалення: ставить перерахунок залежних за роками документа.</summary>
    /// <param name="deletion">Результат <see cref="PrepareDocumentDeletionAsync"/>.</param>
    /// <param name="userId">Хто видалив.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task OnSourceDocumentDeletedAsync(SourceDocumentDeletion deletion, int? userId, CancellationToken ct);
}
