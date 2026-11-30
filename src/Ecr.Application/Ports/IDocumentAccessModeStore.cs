using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>✎ P-1129-ACCESS (порція 4): перемикання режиму доступу до документів проєкту. Усе — в транзакції викликача.</summary>
public interface IDocumentAccessModeStore
{
    /// <summary>
    /// Проєкт під блоком його рядка (<c>UPDLOCK, HOLDLOCK</c> — той самий, що бере створення документа), відстежуваний;
    /// <c>null</c> — немає.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Project?> FindForUpdateAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// Що заважає ввімкнути режим власника: подані аркуші, подані (не погоджені) передачі, діючі передачі від не-власника.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="utcNow">Момент: передачі, чий строк минув, не рахуються.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<AccessModeBusyItem>> ListBusyAsync(int projectId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ access-med AC-6: ПОВНІ кількості причин за видами (<see cref="AccessModeBusyItem.Submitted"/> тощо) — перелік
    /// <see cref="ListBusyAsync"/> обрізаний, кількості у відмові не мають бути обрізані.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Вид → кількість; <c>null</c> — сховище не вміє (кількості тоді з переліку).</returns>
    public Task<IReadOnlyDictionary<string, int>?> CountBusyAsync(int projectId, DateTime utcNow, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<string, int>?>(null);
}

/// <summary>Одна причина <c>409 accessModeBusy</c>.</summary>
/// <param name="Kind"><see cref="Submitted"/>, <see cref="Filled"/> або <see cref="Foreign"/>.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="DocumentKey">Бізнес-ключ документа.</param>
/// <param name="SheetCode">Аркуш; <c>null</c> — передача на весь документ.</param>
/// <param name="TableCode">Таблиця передачі.</param>
/// <param name="PeriodKey">Період поданого аркуша чи передачі.</param>
/// <param name="MonthNumber">Місяць передачі.</param>
/// <param name="AssignmentId">Передача; <c>null</c> — поданий аркуш.</param>
/// <param name="RecipientCount">Скільки виконавців у передачі.</param>
public sealed record AccessModeBusyItem(
    string Kind,
    long DocumentId,
    string DocumentKey,
    string? SheetCode,
    string? TableCode,
    int? PeriodKey,
    byte? MonthNumber,
    long? AssignmentId,
    int RecipientCount)
{
    /// <summary>Аркуш подано й ще не затверджено.</summary>
    public const string Submitted = "SubmittedSheet";

    /// <summary>Виконавець надіслав власникові, власник ще не погодив.</summary>
    public const string Filled = "FilledAssignment";

    /// <summary>Передачу видав не власник документа (B3): у режимі власника вона не діє.</summary>
    public const string Foreign = "ForeignAssignment";
}
