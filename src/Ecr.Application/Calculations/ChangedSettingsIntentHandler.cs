using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;

namespace Ecr.Application.Calculations;

/// <summary>
/// G06: after the commit of a change of a binding or of a row filter, looks for the calculations that ran during it and may have read the settings from
/// before (<see cref="OverlappingRunMark"/>). Their months are marked again and get their recalculation; a failure or a stopped process leaves the intent
/// waiting, and with it the look.
/// </summary>
/// <remarks>
/// Its result is the list of these months; <c>null</c> - there was no such calculation, and whoever made the change queues the months it has found.
/// Two commands then. The parts of the recalculation are one more statement, whatever the number of documents.
/// </remarks>
public sealed class ChangedSettingsIntentHandler(
    IMethodologyDraftStore methodologies, IRecalcOutbox outbox, IBindingMonthStore bindingMonths, IClock clock) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.ChangedSettings;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.ChangedSettingsPayload>(payloadJson);
        if (await methodologies.FindAsync(p.MethodologyId, ct).ConfigureAwait(false) is not { } methodology)
        {
            return RecalcIntentOutcome.Closed(string.Create(CultureInfo.InvariantCulture, $"Methodology {p.MethodologyId} no longer exists"));
        }

        async Task<IReadOnlyList<CalculatedTableMonth>> RelistAsync(CancellationToken token)
            => [.. (await OverlappingRunMark.ListReachedAsync(bindingMonths, p.Tables, p.At, clock.UtcNow, token).ConfigureAwait(false))
                .Where(m => methodology.VersionOn(m.PeriodEnd) is { } version && (!p.FormulasOnly || version.Engine == MethodologyEngine.Formulas))];

        var reached = await OverlappingRunMark
            .WriteAsync(bindingMonths, p.Tables, p.At, p.Marked, RelistAsync, published: false).ConfigureAwait(false);
        if (reached is not null)
        {
            await outbox.AddDueAsync(
                RecalcIntents.MethodologyDocument,
                [
                    .. reached.Where(m => !m.Approved)
                        .GroupBy(m => (m.DocumentId, Year: m.PeriodKey / 100))
                        .OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
                        .Select(g => RecalcIntents.ForMethodologyDocument(new PublishRecalculationPart(
                            g.Key.DocumentId, g.Key.Year, [.. g.Select(m => m.PeriodKey).Order()], methodology.Id))),
                ],
                ct).ConfigureAwait(false);
        }

        return new RecalcIntentOutcome(true, reached);
    }

    /// <summary>Right after the commit: the stored intent now, and not in the cycle of the dispatcher.</summary>
    /// <param name="outbox">Outbox.</param>
    /// <param name="intent">The stored intent.</param>
    /// <returns>There was such a calculation: its months and those of the change are marked, and their recalculation is stored.</returns>
    internal static async Task<bool> DispatchNowAsync(IRecalcOutbox outbox, RecalcIntentRef intent)
        => (await outbox.DispatchNowAsync(intent, CancellationToken.None).ConfigureAwait(false))?.Detail is IReadOnlyList<CalculatedTableMonth>;
}
