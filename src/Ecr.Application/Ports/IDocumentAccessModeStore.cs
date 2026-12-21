using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>✎ P-1129-ACCESS (batch 4): switching the project's document access mode. Everything — in the caller's transaction.</summary>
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
    /// What prevents enabling the owner mode: submitted sheets, submitted (not approved) assignments, active assignments from a non-owner.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="utcNow">Момент: передачі, чий строк минув, не рахуються.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<AccessModeBusyItem>> ListBusyAsync(int projectId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ access-med AC-6: FULL counts of reasons by kind (<see cref="AccessModeBusyItem.Submitted"/> etc.) — the list of
    /// <see cref="ListBusyAsync"/> is truncated, counts in the refusal must not be truncated.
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
    /// <summary>The sheet is submitted and not yet approved.</summary>
    public const string Submitted = "SubmittedSheet";

    /// <summary>The assignee sent it to the owner, the owner has not approved it yet.</summary>
    public const string Filled = "FilledAssignment";

    /// <summary>The assignment was issued by someone other than the document owner (B3): in owner mode it has no effect.</summary>
    public const string Foreign = "ForeignAssignment";
}
