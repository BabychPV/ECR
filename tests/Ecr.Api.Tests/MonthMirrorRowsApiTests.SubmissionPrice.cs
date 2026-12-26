// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SubmissionPrice.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What the question about the number of the year costs a submission.</summary>
public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>Commands of the submission before the question was there (measured by this test on the version before it).</summary>
    private const int CommandsOfMonthLayout = 0;

    /// <summary>A template without months in columns has no number of the year: its submission has the commands it had.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F22-4a")]
    public async Task The_submission_in_a_template_without_months_in_columns_asks_nothing_about_the_year()
        => Assert.Equal(CommandsOfMonthLayout, (await PriceOfOctoberAsync(yearLayout: false, old: false).ConfigureAwait(true)).Commands);

    /// <summary>With months in columns: the price is in the output, a job is there only for an old number.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F22-4a")]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task The_submission_in_a_template_with_months_in_columns_asks_once_about_the_year(bool old, int jobs)
        => Assert.Equal(jobs, (await PriceOfOctoberAsync(yearLayout: true, old).ConfigureAwait(true)).Jobs);

    /// <summary>The second of two like documents: the first one pays for the plans, and that reads pages too.</summary>
    private async Task<(int Commands, long Pages, int Jobs)> PriceOfOctoberAsync(bool yearLayout, bool old)
    {
        await SubmitOctoberAsync(yearLayout, old).ConfigureAwait(false);
        var price = await SubmitOctoberAsync(yearLayout, old).ConfigureAwait(false);
        output.WriteLine($"year layout: {yearLayout}, old number: {old}, submission: {price.Commands} commands, {price.Pages} pages, {price.Jobs} jobs");
        Assert.True(price.Pages > 0, "the pages were not seen");
        return price;
    }

    private async Task<(int Commands, long Pages, int Jobs)> SubmitOctoberAsync(bool yearLayout, bool old)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(false);
        try
        {
            if (yearLayout)
            {
                await using var db = s.Builder.CreateContext();
                await db.TemplateVersions.Where(v => v.Id == s.Doc.TemplateVersionId)
                    .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns)).ConfigureAwait(false);
            }

            await OldNumberOfOctoberAsync(s, monthFormula: false, readsRegistry: false).ConfigureAwait(false);
            if (!old)
            {
                await SetOctoberAsync(s, 4m).ConfigureAwait(false);
            }

            await MayReopenAsync(s).ConfigureAwait(false);
            await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(false);
            var (app, client) = await BootAsync(s, flag: false, measured: true, databaseQueue: true).ConfigureAwait(false);
            using var _ = app;
            using var __ = client;
            using var pages = new SessionPages(Measuring);
            var seen = await MeasureAsync(
                () => ExpectAsync(app, HttpStatusCode.NoContent, SubmitMonthAsync(client, s, Oct))).ConfigureAwait(false);
            output.WriteLine($"MEASURED year layout: {yearLayout}\n{seen.Format()}");
            return (seen.Total, pages.Read, await FormulaJobsAsync(s).ConfigureAwait(false));
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]).ConfigureAwait(false);
        }
    }

    /// <summary>Logical pages of the sessions of the measured request: each connection is asked when it is opened and before it is closed.</summary>
    private sealed class SessionPages : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly ConcurrentDictionary<SqlConnection, long> _open = new();
        private readonly ConcurrentBag<IDisposable> _subscriptions = [];
        private readonly AsyncLocal<StrongBox<bool>?> _measuring;
        private long _read;

        public SessionPages(AsyncLocal<StrongBox<bool>?> measuring)
        {
            _measuring = measuring;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public long Read => Interlocked.Read(ref _read);

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            var opened = value.Key == "Microsoft.Data.SqlClient.WriteConnectionOpenAfter";
            if ((!opened && value.Key != "Microsoft.Data.SqlClient.WriteConnectionCloseBefore")
                || _measuring.Value is not { Value: true } measuring
                || value.Value?.GetType().GetProperty("Connection")?.GetValue(value.Value) is not SqlConnection connection)
            {
                return;
            }

            measuring.Value = false; // The question of the test itself is not a command of the submission.
            try
            {
                if (opened)
                {
                    _open[connection] = PagesOf(connection);
                }
                else if (_open.TryRemove(connection, out var before))
                {
                    Interlocked.Add(ref _read, PagesOf(connection) - before);
                }
            }
            finally
            {
                measuring.Value = true;
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }
        }

        private static long PagesOf(SqlConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
            return (long)command.ExecuteScalar()!;
        }
    }
}
