using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Domain.Errors;

namespace Ecr.Application.Workflow;

/// <summary>
/// A submission or an approval waited in vain for another month of its sheet. The gate names that month and does not know who asks; here the
/// name is taken off for a person whose role does not reach the month.
/// </summary>
public static class OtherMonthBusy
{
    /// <summary>Catalog key: another month of the sheet is being submitted, approved or changed.</summary>
    public const string MessageKey = "err.ECR-DOC-4091.otherMonthBusy";

    /// <summary>The same for a person who may not see that month: it is not named.</summary>
    public const string HiddenMessageKey = "err.ECR-DOC-4091.otherMonthBusyHidden";

    /// <summary>Carries out the step; the rights are asked only after its transaction has ended with this refusal.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="seesMonth">Whether the person sees a month of a document (<see cref="Documents.NamedMonths.For"/>).</param>
    /// <param name="step">The transaction.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task ByRightAsync(
        long documentId, Func<long, int, CancellationToken, Task<bool>> seesMonth, Func<Task> step, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(seesMonth);
        ArgumentNullException.ThrowIfNull(step);
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException busy) when (MonthOf(busy) is not null)
        {
            if (await seesMonth(documentId, MonthOf(busy)!.Value, ct).ConfigureAwait(false))
            {
                throw;
            }

            throw new ConcurrencyConflictException(
                ErrorCodes.SheetBusy,
                string.Create(CultureInfo.InvariantCulture, $"Another month of the sheet of document {documentId} is busy."),
                new Dictionary<string, object?> { ["messageKey"] = HiddenMessageKey });
        }
    }

    private static int? MonthOf(ConcurrencyConflictException busy)
        => busy.Details is { } details
           && details.TryGetValue("messageKey", out var key) && key is MessageKey
           && details.TryGetValue("periodKey", out var month)
           && int.TryParse(month as string, NumberStyles.None, CultureInfo.InvariantCulture, out var periodKey)
            ? periodKey
            : null;
}
