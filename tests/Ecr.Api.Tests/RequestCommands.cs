// tests/Ecr.Api.Tests/RequestCommands.cs
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>SQL commands of ONE request of a test application.</summary>
/// <remarks>
/// <see cref="SqlClientCommandCounter"/> sees the whole process, background jobs of the application too. The request carries its own
/// trace, and only the commands sent under that trace are counted: the number does not depend on what else runs.
/// </remarks>
internal static class RequestCommands
{
    /// <summary>Window of the template cache for an application whose commands are counted.</summary>
    /// <remarks>
    /// The structure of a DRAFT template, which the test documents have, is cached for five seconds only. On a slow machine it ran
    /// out between the warm-up and the counted request, and the request read the structure again: commands of the template, not of
    /// the rows or months that the test compares.
    /// </remarks>
    public static readonly TimeSpan TemplateWindow = TimeSpan.FromMinutes(10);

    /// <summary>Sends the request and counts its commands.</summary>
    /// <param name="client">Signed-in client of the application.</param>
    /// <param name="request">The request; a <c>traceparent</c> is added here.</param>
    /// <param name="expected">Status the request has to end with.</param>
    /// <param name="errors">Errors of the application, for the message of a failed request.</param>
    public static async Task<(CommandTallySnapshot Commands, JsonDocument Body)> OfAsync(
        HttpClient client, HttpRequestMessage request, HttpStatusCode expected, Func<string> errors)
    {
        var trace = ActivityTraceId.CreateRandom();
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Activity.Current?.TraceId == trace);
        request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == expected, $"{request.RequestUri}: {response.StatusCode}\n{text}\n{errors()}");
        counter.AssertObserved();
        return (counter.Tally.Snapshot(), JsonDocument.Parse(text.Length == 0 ? "{}" : text));
    }
}
