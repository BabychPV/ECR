// src/Ecr.Application/Ports/ISourceMonthApprovalGate.cs
namespace Ecr.Application.Ports;

/// <summary>Місяць документа-джерела, якого ще не затверджено (оригінал аркуша).</summary>
/// <param name="SourceDocumentId">Документ-джерело, який обрав би завантажувач за рік (найбільший id).</param>
/// <param name="SourcePeriodKey">Period of the source document that is not approved: its month, quarter or year.</param>
/// <param name="SourceProjectCode">Код проєкту документа-джерела.</param>
/// <param name="SourceDocumentKey">Бізнес-ключ документа-джерела.</param>
/// <param name="SourceProjectMissing">
/// ✎ hse400-direct-ref P1 (P-1130-HSE400-NOSRC, AC-4): формули документа читають <c>DOCVALUE</c>, а в ПРОЄКТІ документа
/// за рік немає документа шаблону-джерела — «немає даних», подання й затвердження заблоковано. Тоді
/// <paramref name="SourceDocumentId"/> = 0, <paramref name="SourceProjectCode"/> — код проєкту СПОЖИВАЧА,
/// <paramref name="SourceDocumentKey"/> — код шаблону-джерела.
/// </param>
/// <param name="SourcePeriodKind">Kind of the periods of the source project; <c>null</c> - not known, a month.</param>
public sealed record UnapprovedSourceMonth(
    long SourceDocumentId, int SourcePeriodKey, string SourceProjectCode, string SourceDocumentKey,
    bool SourceProjectMissing = false, Ecr.Domain.Enums.PeriodKind? SourcePeriodKind = null);

/// <summary>
/// B80 (N2b, R3.1 A3): подання і затвердження аркуша документа-споживача за місяць <c>yyyyMM</c> неможливі, поки
/// місяць документа-джерела не затверджено — коли шаблон документа є споживачем зв'язки в стані <c>ApprovedOnly</c>
/// (і читання з документа діє), а документ-джерело за рік є.
/// </summary>
/// <remarks>
/// ⛔ За <c>Any</c>, без зв'язки, без документа-джерела за рік (A5) — <c>null</c>: поведінка як до B80. Один запит
/// зв'язки на виклик; решта — лише за <c>ApprovedOnly</c>.
/// </remarks>
public interface ISourceMonthApprovalGate
{
    /// <summary>Перший незатверджений місяць джерела, якого потребує документ за період; <c>null</c> — перешкоди немає.</summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKey">Період аркуша, що подають чи затверджують.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<UnapprovedSourceMonth?> FindUnapprovedSourceMonthAsync(long documentId, int periodKey, CancellationToken ct);
}
