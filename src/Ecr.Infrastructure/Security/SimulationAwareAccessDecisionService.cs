// src/Ecr.Infrastructure/Security/SimulationAwareAccessDecisionService.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Infrastructure.Security;

/// <summary>
/// Профіль доступу з урахуванням сеансу симуляції «очима користувача»
/// (<c>ФВ-6.16a</c>, <c>D-96</c>).
/// </summary>
/// <remarks>
/// ⛔ V-06 (UX-прохід, третій раунд). Сеанс відкривався й писався в
/// <c>aud.SimulationSession</c>, але профіль суб'єкта будувався РІВНО ОДИН раз —
/// у <c>StartSimulationHandler</c> — і нікуди не потрапляв: кожен наступний
/// запит, зокрема <c>/me</c>, будував профіль за <c>userId</c> із cookie, тобто
/// адміністратора з усіма правами. «Симуляція» нічого не симулювала.
///
/// ⚠ Одна точка замість сотні: кожен обробник питає профіль через
/// <see cref="IAccessDecisionService.BuildProfileAsync"/> із
/// <c>currentUser.UserId</c>. Тут, і лише для ПОТОЧНОГО користувача з
/// відкритим сеансом (<see cref="ICurrentUser.SimulationSessionId"/>),
/// повертається профіль суб'єкта з <c>IsSimulation</c> — і його бачать усі
/// обробники однаково, включно з <c>EditRules</c> (<c>SimulationReadOnly</c>).
/// Решта методів — прозоре делегування.
///
/// ⚠ Сеанс, який уже закрито (або якого немає), — не аварія: запит іде зі
/// звичайним профілем. Cookie з ідентифікатором сеансу переживає його
/// закриття лише доти, доки клієнт не отримає нову (завершення, вихід).
/// </remarks>
public sealed class SimulationAwareAccessDecisionService(
    IAccessDecisionService inner, ISimulationService simulation, ICurrentUser currentUser)
    : IAccessDecisionService
{
    /// <inheritdoc />
    public async Task<AccessProfile> BuildProfileAsync(int userId, CancellationToken ct)
    {
        if (currentUser.SimulationSessionId is { } sessionId && currentUser.UserId == userId)
        {
            try
            {
                var simulated = await simulation.BuildProfileAsync(sessionId, ct).ConfigureAwait(false);

                // ⛔ Сеанс мусить належати САМЕ цьому користувачеві: cookie
                // підписана сервером, але правило не спирається на те, що
                // ідентифікатор у ній не міг опинитися від іншого сеансу.
                if (simulated.SimulationActorUserId == userId)
                {
                    return simulated;
                }
            }
            catch (NotFoundException)
            {
                // Сеанс закрито — звичайний профіль.
            }
        }

        return await inner.BuildProfileAsync(userId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<AccessProfile?> BuildProfileByOwnRolesAsync(int userId, CancellationToken ct)
        => inner.BuildProfileByOwnRolesAsync(userId, ct);

    /// <inheritdoc />
    /// <remarks>⚠ Пакет — лише поза симуляцією; під симуляцією кожен профіль будується поштучно (суб'єкт симуляції — свій).</remarks>
    public async Task<IReadOnlyDictionary<int, AccessProfile>> BuildProfilesAsync(
        IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        if (currentUser.SimulationSessionId is null)
        {
            return await inner.BuildProfilesAsync(userIds, ct).ConfigureAwait(false);
        }

        var result = new Dictionary<int, AccessProfile>();
        foreach (var id in userIds.Distinct())
        {
            try
            {
                result[id] = await BuildProfileAsync(id, ct).ConfigureAwait(false);
            }
            catch (AccessDeniedException)
            {
                // Вимкнений обліковий запис профілю не має.
            }
        }

        return result;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<EditDecision>> CanApproveManyAsync(
        IReadOnlyList<AccessProfile> profiles, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId,
        KnownStepRole? knownStep, CancellationToken ct)
        => inner.CanApproveManyAsync(profiles, documentId, sheetDefId, periodKey, sheetCopyId, knownStep, ct);

    /// <inheritdoc />
    public Task<SheetPeriodRights> SheetPeriodRightsAsync(
        AccessProfile profile,
        long documentId,
        int sheetDefId,
        long? sheetCopyId,
        IReadOnlyCollection<PeriodKey> approve,
        IReadOnlyCollection<PeriodKey> submitGrant,
        IReadOnlyCollection<PeriodKey> reopen,
        CancellationToken ct)
        => inner.SheetPeriodRightsAsync(profile, documentId, sheetDefId, sheetCopyId, approve, submitGrant, reopen, ct);

    /// <inheritdoc />
    public Task InvalidateProfileAsync(int userId, CancellationToken ct)
        => inner.InvalidateProfileAsync(userId, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanReadDocumentAsync(AccessProfile profile, long documentId, CancellationToken ct)
        => inner.CanReadDocumentAsync(profile, documentId, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanReadDocumentAsync(AccessProfile profile, long documentId, int? periodKey, CancellationToken ct)
        => inner.CanReadDocumentAsync(profile, documentId, periodKey, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, EditDecision>> CanReadDocumentsAsync(
        AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => inner.CanReadDocumentsAsync(profile, documentIds, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<EditDecision>> CanReadDocumentOfManyAsync(
        IReadOnlyList<AccessProfile> profiles, long documentId, CancellationToken ct)
        => inner.CanReadDocumentOfManyAsync(profiles, documentId, ct);

    /// <inheritdoc />
    public IDisposable ReuseSliceContexts(bool rowsStayAsTheyAre = false) => inner.ReuseSliceContexts(rowsStayAsTheyAre);

    /// <inheritdoc />
    public Task<int?> DocumentProjectIdAsync(long documentId, CancellationToken ct)
        => inner.DocumentProjectIdAsync(documentId, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, int>> DocumentProjectIdsAsync(IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => inner.DocumentProjectIdsAsync(documentIds, ct);

    /// <inheritdoc />
    public Task<DocumentReadScope> ReadScopeAsync(AccessProfile profile, long documentId, CancellationToken ct)
        => inner.ReadScopeAsync(profile, documentId, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<DocumentReadScope>> ReadScopeOfManyAsync(
        IReadOnlyList<AccessProfile> profiles, long documentId, CancellationToken ct)
        => inner.ReadScopeOfManyAsync(profiles, documentId, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, DocumentReadScope>> ReadScopesAsync(
        AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => inner.ReadScopesAsync(profile, documentIds, ct);

    /// <inheritdoc />
    public Task<bool> StandsInAsync(AccessProfile profile, long documentId, CancellationToken ct)
        => inner.StandsInAsync(profile, documentId, ct);

    /// <inheritdoc />
    public Task HoldStandInsAsync(AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => inner.HoldStandInsAsync(profile, documentIds, ct);

    /// <inheritdoc />
    public void NoteDocumentOwner(AccessProfile profile, long documentId, int projectId, int? ownerUserId)
        => inner.NoteDocumentOwner(profile, documentId, projectId, ownerUserId);

    /// <inheritdoc />
    public StandInRight? StandInIn(AccessProfile profile, long documentId) => inner.StandInIn(profile, documentId);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, StandInRight>> StandInDocumentsAsync(AccessProfile profile, CancellationToken ct)
        => inner.StandInDocumentsAsync(profile, ct);

    /// <inheritdoc />
    public Task<bool> ParticipatesAsync(AccessProfile profile, long documentId, CancellationToken ct)
        => inner.ParticipatesAsync(profile, documentId, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<long>> ParticipatingAsync(AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => inner.ParticipatingAsync(profile, documentIds, ct);

    /// <inheritdoc />
    public Task<IReadOnlySet<long>> ParticipatedDocumentsAsync(
        AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => inner.ParticipatedDocumentsAsync(profile, documentIds, ct);

    /// <inheritdoc />
    public Task<IReadOnlySet<long>> DocumentsWithinRoleScopeAsync(
        AccessProfile profile, IReadOnlyCollection<long> documentIds, int? periodKey, CancellationToken ct)
        => inner.DocumentsWithinRoleScopeAsync(profile, documentIds, periodKey, ct);

    /// <inheritdoc />
    public Task<bool> ParticipatesInProjectAsync(AccessProfile profile, int projectId, CancellationToken ct)
        => inner.ParticipatesInProjectAsync(profile, projectId, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, IReadOnlyList<ParticipationGrant>>> ActiveParticipationsAsync(
        AccessProfile profile, CancellationToken ct)
        => inner.ActiveParticipationsAsync(profile, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanEditCellAsync(
        AccessProfile profile, long documentId, CellAddress address, CancellationToken ct)
        => inner.CanEditCellAsync(profile, documentId, address, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<CellAddress, EditDecision>> CanEditSliceAsync(
        AccessProfile profile, long tableInstanceId, CancellationToken ct)
        => inner.CanEditSliceAsync(profile, tableInstanceId, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<CellAddress, EditDecision>> CanStyleSliceAsync(
        AccessProfile profile, long tableInstanceId, CancellationToken ct)
        => inner.CanStyleSliceAsync(profile, tableInstanceId, ct);
    /// <inheritdoc />
    public Task<SliceRowsDecisions> SliceRowsDecisionsAsync(
        AccessProfile profile, long tableInstanceId, IReadOnlySet<long> rowIds, CancellationToken ct)
        => inner.SliceRowsDecisionsAsync(profile, tableInstanceId, rowIds, ct);

    /// <inheritdoc />
    public Task<SliceRowsDecisions> PageDecisionsAsync(
        AccessProfile profile, Application.Ports.TableInstanceRef instance, DocumentReadScope scope,
        IReadOnlyDictionary<long, string> rowKeys, CancellationToken ct)
        => inner.PageDecisionsAsync(profile, instance, scope, rowKeys, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>> CanEditSlicesAsync(
        AccessProfile profile, IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct)
        => inner.CanEditSlicesAsync(profile, tableInstanceIds, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<CellAddress, EditDecision>> CanEditCellsAsync(
        AccessProfile profile, long tableInstanceId, PeriodKey periodKey,
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
        => inner.CanEditCellsAsync(profile, tableInstanceId, periodKey, addresses, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<CellAddress, EditDecision>> CanClearCellsAsync(
        AccessProfile profile, long tableInstanceId, PeriodKey periodKey,
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
        => inner.CanClearCellsAsync(profile, tableInstanceId, periodKey, addresses, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, NewRowAccess>> CanCreateRowsAsync(
        AccessProfile profile, long tableInstanceId, IReadOnlyCollection<string> rowKeys, CancellationToken ct)
        => inner.CanCreateRowsAsync(profile, tableInstanceId, rowKeys, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>> CanEditCellsBatchAsync(
        AccessProfile profile, IReadOnlyCollection<CellsAccessRequest> requests, CancellationToken ct)
        => inner.CanEditCellsBatchAsync(profile, requests, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, NewRowAccess>>> CanCreateRowsBatchAsync(
        AccessProfile profile,
        IReadOnlyDictionary<long, IReadOnlyCollection<string>> rowKeysByInstance,
        CancellationToken ct)
        => inner.CanCreateRowsBatchAsync(profile, rowKeysByInstance, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanSubmitAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => inner.CanSubmitAsync(profile, documentId, sheetDefId, periodKey, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanApproveAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => inner.CanApproveAsync(profile, documentId, sheetDefId, periodKey, ct);

    /// <inheritdoc />
    public Task<bool> HasSubmitGrantAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
        => inner.HasSubmitGrantAsync(profile, documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <inheritdoc />
    public Task<bool> TakesPartInSheetAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
        => inner.TakesPartInSheetAsync(profile, documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanReopenAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => inner.CanReopenAsync(profile, documentId, sheetDefId, periodKey, ct);

    /// <inheritdoc />
    public Task<ApprovalStepView?> CurrentApprovalStepAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => inner.CurrentApprovalStepAsync(documentId, sheetDefId, periodKey, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanSubmitCopyAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => inner.CanSubmitCopyAsync(profile, documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanApproveCopyAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => inner.CanApproveCopyAsync(profile, documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <inheritdoc />
    public Task<EditDecision> CanReopenCopyAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => inner.CanReopenCopyAsync(profile, documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <inheritdoc />
    public Task<ApprovalStepView?> CurrentCopyApprovalStepAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => inner.CurrentCopyApprovalStepAsync(documentId, sheetDefId, periodKey, sheetCopyId, ct);
}
