// src/Ecr.Application/Documents/Waiting/WaitingRefusal.cs
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.Waiting;

/// <summary>
/// A write that was refused because a month was approved after it had been planned: the value is neither written nor kept as
/// waiting, so the write is planned again, and then the value waits.
/// </summary>
public static class WaitingRefusal
{
    /// <summary>Whether the refusal names an approved month that the plan did not know about.</summary>
    /// <remarks>A conflict (<c>ECR-CELL-0409</c>) is planned again anyway; every other refusal would only repeat itself.</remarks>
    /// <param name="refusal">Refusal of the write.</param>
    public static bool NeedsNewPlan(Exception refusal)
        => refusal is AccessDeniedException denied
           && denied.Details?.GetValueOrDefault("reason") is string text
           && Enum.TryParse<EditDenyReason>(text, out var reason)
           && reason switch
           {
               EditDenyReason.DocumentApproved => SourceMonthRule.Keeps(DocumentStatus.Approved),
               EditDenyReason.DocumentSubmitted => SourceMonthRule.Keeps(DocumentStatus.Submitted),
               EditDenyReason.DependentMonthsLocked => true,
               _ => false,
           };

    /// <summary>Whether it is the sheet of the cells itself that is approved, and not a month that only reads the value.</summary>
    /// <param name="refusal">Refusal of the write.</param>
    public static bool IsOwnMonth(Exception refusal)
        => NeedsNewPlan(refusal)
           && ((AccessDeniedException)refusal).Details?.GetValueOrDefault("reason") is not nameof(EditDenyReason.DependentMonthsLocked);
}
