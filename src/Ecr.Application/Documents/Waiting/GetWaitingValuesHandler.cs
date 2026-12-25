// src/Ecr.Application/Documents/Waiting/GetWaitingValuesHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.Waiting;

/// <summary>The values of one issue, a hundred at a time: the issue itself carries only the first ones.</summary>
/// <remarks>The rights and the order are those of the issues of the document (<see cref="GetCalculationIssuesHandler"/>).</remarks>
public sealed class GetWaitingValuesHandler(WaitingIssues issues, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>The values after those the reader already has.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period on the screen; of a yearly document any of its year.</param>
    /// <param name="stamp">Stamp of the issue the reader has seen.</param>
    /// <param name="left">The issue is left as approved, or still open.</param>
    /// <param name="skip">How many values the reader has already.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<WaitingValuesPageDto> HandleAsync(
        long documentId, int periodKey, string? stamp, bool left, int skip, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, GetCalculationIssuesHandler.Permission, ct).ConfigureAwait(false);
        var period = PeriodKey.Parse(periodKey);
        await DocumentVisibility
            .RequireVisibleInPeriodAsync(access, profile, documentId, period.Value, GetCalculationIssuesHandler.Permission, ct).ConfigureAwait(false);
        return await issues.PageAsync(profile, documentId, period.Value, stamp ?? string.Empty, left, Math.Max(0, skip), ct).ConfigureAwait(false)
               ?? throw new ConcurrencyConflictException(
                   ErrorCodes.DocumentSubmitted,
                   "The values that wait are others than those the person has seen.",
                   new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-0409.waitingListChanged" });
    }
}
