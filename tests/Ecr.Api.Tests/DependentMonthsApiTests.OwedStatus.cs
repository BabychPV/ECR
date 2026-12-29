using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>The state of the calculation on the screen, while the calculation of a saved change is owed.</summary>
[Collection("SqlServer")]
public sealed partial class DependentMonthsOwedStatusTests(SqlServerFixture sql) : DependentMonthsTestsBase(sql)
{
    /// <summary>A screen that says "nothing old, nothing running" while the calculation is owed lets a person read the old number as the new one.</summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-owed-calculation")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task State_of_the_calculation_tells_of_a_calculation_that_is_owed(bool databaseQueue, bool afterRestart)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        await ShowInReaderAsync(s).ConfigureAwait(true);
        await SettleFiftyAsync(s, databaseQueue, keepSubmitted: false).ConfigureAwait(true);
        if (afterRestart)
        {
            await KillWhileCalculatingAsync(s, databaseQueue).ConfigureAwait(true);
        }

        var work = new OwedWork(s);
        using var app = Boot(work.Register, databaseQueue);
        var silent = new List<string>();
        var seen = new List<string>();
        try
        {
            using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
            if (!afterRestart)
            {
                _ = await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 77m))).ConfigureAwait(true);
            }

            // Ten seconds with the calculation held, then until the new number is there.
            var watch = Stopwatch.StartNew();
            while (await ShownAsync(s, otherSheet: true).ConfigureAwait(true) is [(March, 50m)] && watch.Elapsed < TimeSpan.FromMinutes(4))
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(10))
                {
                    work.Release.TrySetResult();
                }

                var status = await ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/calc-status?periodKey={March}",
                    UriKind.Relative))).ConfigureAwait(true);
                using var json = JsonDocument.Parse(status);
                var facts = json.RootElement;
                var told = facts.GetProperty("resultsStale").ValueKind == JsonValueKind.True
                    || facts.GetProperty("staleMonths").GetArrayLength() > 0 || facts.GetProperty("activeJobs").GetArrayLength() > 0;

                // The number may have come between the two answers.
                if (!told && await ShownAsync(s, otherSheet: true).ConfigureAwait(true) is [(March, 50m)])
                {
                    silent.Add($"{watch.Elapsed.TotalSeconds:0.0}");
                }

                if (seen.Count == 0 || !seen[^1].EndsWith(status, StringComparison.Ordinal))
                {
                    seen.Add($"{watch.Elapsed.TotalSeconds:0.0} s: {status}");
                }

                await Task.Delay(500).ConfigureAwait(true);
            }

            var text = $"database {databaseQueue}, after a restart {afterRestart}: the new number after {watch.Elapsed.TotalSeconds:0.0} s, "
                + $"nothing said at {string.Join(" ", silent)} s\n{string.Join('\n', seen)}\n{await OpenWorkAsync(s).ConfigureAwait(true)}\n{app.ErrorsText}";
            Assert.True(await ShownAsync(s, otherSheet: true).ConfigureAwait(true) is [(March, 77m)], $"The change was not calculated. {text}");
            Assert.True(silent.Count == 0, $"The old number looked current. {text}");
        }
        finally
        {
            work.Release.TrySetResult();
        }
    }
}
