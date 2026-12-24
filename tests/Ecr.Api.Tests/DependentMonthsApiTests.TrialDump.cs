using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Trial only, never to be merged: names the commands of one opening of the table; it always ends red to print them.</summary>
public sealed partial class DependentMonthsApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Trial_dump_of_the_commands_of_one_opening()
    {
        var s = await YearSheetAsync().ConfigureAwait(true);
        await PutAsync(s, November, s.RowKeys[0], 5m, calculated: true).ConfigureAwait(true);
        Environment.SetEnvironmentVariable(FlagVariable, "true");
        EcrApiFactory app;
        HttpClient client;
        try
        {
            app = new EcrApiFactory(sql, revisionWindow: RequestCommands.TemplateWindow);
            client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }

        using var _ = app;
        using var __ = client;
        var text = new StringBuilder();
        await DumpAsync(client, s, "PLAIN", text).ConfigureAwait(true);
        await AddCopiesAsync(s).ConfigureAwait(true);
        await DumpAsync(client, s, "COPIES", text).ConfigureAwait(true);
        await SetStatusAsync(s, 11, DocumentStatus.Approved).ConfigureAwait(true);
        await DumpAsync(client, s, "APPROVED", text).ConfigureAwait(true);
        await DumpAsync(client, s, "APPROVED-AGAIN", text).ConfigureAwait(true);
        Assert.Fail(text.ToString());
    }

    private static async Task DumpAsync(HttpClient client, Scenario s, string name, StringBuilder text)
    {
        await SliceAsync(client, s).ConfigureAwait(false);
        var trace = ActivityTraceId.CreateRandom();
        var seen = new List<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Activity.Current?.TraceId != trace)
            {
                return false;
            }

            var frames = new StackTrace().GetFrames().Select(f => f.GetMethod()?.DeclaringType?.FullName ?? string.Empty)
                .Where(t => t.StartsWith("Ecr.", StringComparison.Ordinal) && !t.StartsWith("Ecr.TestKit", StringComparison.Ordinal) && !t.StartsWith("Ecr.Api.Tests", StringComparison.Ordinal))
                .Distinct().Take(3);
            var statement = Regex.Replace(command.CommandText, @"\s+", " ");
            var from = statement.IndexOf(" FROM ", StringComparison.OrdinalIgnoreCase);
            var line = $"{string.Join(" < ", frames)} ## {statement[..Math.Min(110, statement.Length)]} .. {(from < 0 ? string.Empty : statement.Substring(from, Math.Min(260, statement.Length - from)))}";
            lock (seen)
            {
                seen.Add(line);
            }

            return true;
        });
        using var request = new HttpRequestMessage(
            HttpMethod.Get, new Uri(FormattableString.Invariant($"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}"), UriKind.Relative));
        request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        text.AppendLine(CultureInfo.InvariantCulture, $"DUMP {name} total {counter.Tally.Snapshot().Total}");
        foreach (var (line, i) in seen.Select((l, i) => (l, i)))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"DUMP {name} {i + 1:00} {line}");
        }
    }
}
