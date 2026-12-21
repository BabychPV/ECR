using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Audit writes. Batched **on purpose**: a separate <c>INSERT</c> per cell
/// does not fit the range save budget (300 ms per 100 cells).
/// </summary>
/// <remarks>
/// ⛔ C4. Two kinds of events, and the difference between them is not style but the truth of the journal:
/// <list type="bullet">
/// <item><b>Результатна</b> подія («роль перейменовано», «версію
/// опубліковано») описує зміну і мусить жити РІВНО стільки, скільки вона:
/// усі методи, крім <see cref="WriteIndependentSecurityEventAsync"/>,
/// приєднуються до поточної транзакції. Тож викликач пише подію і зберігає
/// зміну всередині <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>:
/// поза транзакцією <c>INSERT</c> автокомітиться одразу, і відкат зміни лишає
/// в журналі подію, якої не сталося (а запис аудиту ПІСЛЯ коміту — зміну без
/// сліду, якщо впав аудит).</item>
/// <item><b>Спроба</b> (доступ до даних, відмова в доступі) — факт незалежно
/// від того, чим скінчився запит: лише
/// <see cref="WriteIndependentSecurityEventAsync"/>.</item>
/// </list>
/// </remarks>
public interface IAuditWriter
{
    /// <summary>Writes cell changes in one operation, in the same transaction.</summary>
    public Task WriteCellChangesAsync(IReadOnlyList<CellChangeRecord> changes, CancellationToken ct);

    /// <summary>Writes a structural change.</summary>
    public Task WriteStructureChangeAsync(StructureChangeRecord change, CancellationToken ct);

    /// <summary>
    /// Writes a group of structural changes — one record per change, like <see cref="WriteStructureChangeAsync"/>, but with the
    /// minimum of server round trips. By default — one by one; the store overrides it with a batch <c>INSERT</c>.
    /// </summary>
    public async Task WriteStructureChangesAsync(IReadOnlyList<StructureChangeRecord> changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        foreach (var change in changes)
        {
            await WriteStructureChangeAsync(change, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Writes a security event.</summary>
    public Task WriteSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct);

    /// <summary>
    /// Writes a group of security events with the minimum of server round trips, in the same
    /// transaction. For a single event <see cref="WriteSecurityEventAsync"/> remains
    /// — this method does not replace it but is added alongside for callers that
    /// already collect a list (for example the per-row trace of a registry CSV import).
    /// </summary>
    public Task WriteSecurityEventsAsync(IReadOnlyList<SecurityEventRecord> events, CancellationToken ct);

    /// <summary>
    /// Записує подію-СПРОБУ безпеки, яка лишається в журналі навіть тоді, коли
    /// транзакцію навколо відкочено (C4).
    /// </summary>
    /// <remarks>
    /// ⚠ Не для результатних подій: подія зміни, записана так, переживе
    /// відкат самої зміни — рівно той дефект, від якого цей метод відділено.
    /// </remarks>
    public Task WriteIndependentSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct);

    /// <summary>Writes a publication event with a diff of <b>results</b>, not of code (FR-9.6).</summary>
    public Task WritePublicationEventAsync(PublicationEventRecord evt, CancellationToken ct);
}

/// <summary>Зміна комірки для аудиту.</summary>
/// <param name="ChangedAt">Момент зміни в UTC — партиційний ключ аудиту.</param>
/// <param name="Address">Адреса комірки.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="RowKey">Ключ рядка — щоб аудит читався без join.</param>
/// <param name="OldValue">Старе значення в текстовому вигляді.</param>
/// <param name="NewValue">Нове значення.</param>
/// <param name="ChangedByUserId">Автор (<b>не SID</b>, R-A2).</param>
/// <param name="Origin">UserEdit | Import | Recalculation | Migration.</param>
/// <param name="IsLateEdit">Зміна в <c>Grace</c> або після <c>Reopen</c> (D-70).</param>
/// <param name="CorrelationId">Наскрізний ідентифікатор запиту.</param>
/// <param name="IsOutOfWindow">
/// Правка дозволена політикою <c>Warn</c> («дозволити з позначкою») поза вікном
/// доступу до періоду (<c>ФВ-2.16</c>, <c>D-239</c>). Не плутати з
/// <paramref name="IsLateEdit"/>.
/// </param>
/// <param name="IsOverwrite">
/// ✎ D-447: the edit deliberately overwrote a row changed by someone else after the workbook export
/// (AN-114/D-338, <c>overwrittenRowKeys</c>). Separate from <paramref name="Origin"/>: on a submitted
/// approver sheet <c>Origin = ApproverEdit</c>, and without this flag the overwrite mark would be lost.
/// </param>
/// <param name="Reason">
/// ✎ D-461: reason for a manual value instead of a formula (<c>Origin = FormulaOverride</c>, <c>aud.CellChange.Reason</c>);
/// <c>null</c> for other origins.
/// </param>
public sealed record CellChangeRecord(
    DateTime ChangedAt,
    CellAddress Address,
    long DocumentId,
    string RowKey,
    string? OldValue,
    string? NewValue,
    int ChangedByUserId,
    string Origin,
    bool IsLateEdit,
    string? CorrelationId,
    bool IsOutOfWindow = false,
    bool IsOverwrite = false,
    string? Reason = null);

/// <summary>Structural metadata change.</summary>
public sealed record StructureChangeRecord(
    DateTime ChangedAt, int TemplateVersionId, string EntityType, int EntityId,
    Domain.Enums.ChangeClass ChangeClass, string Operation,
    string? OldJson, string? NewJson, string? ChangeReason, int ChangedByUserId, string? CorrelationId);

/// <summary>Подія безпеки.</summary>
public sealed record SecurityEventRecord(
    DateTime ChangedAt, string EventType, int? TargetUserId, int? TargetRoleId,
    string? DetailsJson, int ChangedByUserId, string? CorrelationId);

/// <summary>Publication of a template or methodology version.</summary>
public sealed record PublicationEventRecord(
    DateTime ChangedAt, string EntityType, int EntityId,
    string? ResultDiffJson, string ChangeReason, int ChangedByUserId);
