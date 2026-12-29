using Ecr.Application.Calculations;
using Ecr.Application.Ports;

namespace Ecr.Application.Templates;

/// <summary>
/// G06: after the commit of a template version that has connected new result columns, marks the months that were being calculated in its last moment
/// (<see cref="TemplateOutputConnector.MarkGoingAsync"/>). A failure or a stopped process leaves the intent waiting, and with it the mark.
/// </summary>
public sealed class TemplateConnectedIntentHandler(TemplateOutputConnector connector) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.TemplateConnected;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        await connector.MarkGoingAsync(RecalcIntents.Read<RecalcIntents.TemplateConnectedPayload>(payloadJson), ct).ConfigureAwait(false);
        return new RecalcIntentOutcome(true);
    }
}
