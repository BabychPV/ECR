// src/Ecr.Application/Ports/ITemplateVersionDiscardStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>
/// Відкидання (видалення) версії-чернетки шаблону разом з її структурою.
/// </summary>
/// <remarks>
/// Окремий порт за зразком <see cref="IMethodologyVersionDeletionStore"/>. Усі три методи
/// викликаються в ОДНІЙ транзакції: версія читається під блокуванням, тож паралельна
/// публікація чи клон не проскочать між перевіркою й видаленням.
/// </remarks>
public interface ITemplateVersionDiscardStore
{
    /// <summary>Версія під <c>UPDLOCK, HOLDLOCK</c> (без структури).</summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>null</c>, якщо версії немає.</returns>
    public Task<TemplateVersion?> LockAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Що поза конфігурацією версії на неї посилається (проєкти, документи, мапінги, клони…).
    /// </summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Вид використання → кількість; порожньо — версію можна відкинути.</returns>
    public Task<IReadOnlyDictionary<string, int>> FindUsagesAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ integ-pi-binding-next: the "raw" mappings that <see cref="DeleteAsync"/> deletes together with the version's bindings
    /// (the collection anchor of its bindings only), under <c>XLOCK, HOLDLOCK</c> until commit: a new binding of another version
    /// cannot slip in between the collected-data check and the delete, and the audit log records exactly what was removed.
    /// </summary>
    /// <param name="templateVersionId">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Mappings (not tracked).</returns>
    public Task<IReadOnlyList<EntityFieldMap>> LockOwnedFieldMapsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ integ-pi-binding-next (human decision: "do what is best and logical"): the mappings <paramref name="fieldMapIds"/>
    /// that already have collected PI points are moved to the column of the clone's source version that has the same code
    /// (sheet, table, column) and the same unit. One query for all mappings; tag, units and points do not change. If any mapping
    /// does not have exactly one such column, NOTHING changes and the result names those mappings.
    /// </summary>
    /// <param name="templateVersionId">The draft being discarded.</param>
    /// <param name="sourceVersionId">The version it was cloned from; <c>null</c> means there is nowhere to move to.</param>
    /// <param name="fieldMapIds">The draft's mappings with collected points (already under XLOCK).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Moved mappings (only if none is unmatched) and unmatched mappings.</returns>
    public Task<FieldMapRepointResult> RepointFieldMapsToSourceAsync(
        int templateVersionId, int? sourceVersionId, IReadOnlyCollection<int> fieldMapIds, CancellationToken ct);

    /// <summary>Видаляє версію і всю її структуру (<c>cfg.*</c>, ресурсні гранти).</summary>
    /// <param name="templateVersionId">Версія, яку дозволив домен.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Таблиця → скільки рядків видалено.</returns>
    public Task<IReadOnlyDictionary<string, int>> DeleteAsync(int templateVersionId, CancellationToken ct);
}

/// <summary>A mapping moved to a column of the source version.</summary>
/// <param name="FieldMapId">Mapping.</param>
/// <param name="OldColumnDefId">The draft's column.</param>
/// <param name="NewColumnDefId">The source version's column with the same code and unit.</param>
public sealed record RepointedFieldMap(int FieldMapId, int OldColumnDefId, int NewColumnDefId);

/// <summary>Result of <see cref="ITemplateVersionDiscardStore.RepointFieldMapsToSourceAsync"/>.</summary>
/// <param name="Repointed">Moved mappings (empty if any is unmatched).</param>
/// <param name="Unmatched">Mapping → code of the draft column that has no single counterpart in the source version.</param>
public sealed record FieldMapRepointResult(
    IReadOnlyList<RepointedFieldMap> Repointed, IReadOnlyList<(int FieldMapId, string ColumnCode)> Unmatched);
