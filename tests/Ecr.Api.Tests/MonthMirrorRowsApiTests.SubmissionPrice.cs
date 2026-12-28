// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SubmissionPrice.cs
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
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
    /// <summary>
    /// The most a first submission has asked in a whole run of this class; others had 91 and 92, short runs 57 and 78. What the process keeps of the
    /// versions and rights is read again now and then, so the number of one run says little: that nothing is asked about the year is asserted itself.
    /// </summary>
    private const int CommandsOfMonthLayout = 109;

    /// <summary>
    /// A template without months in columns has no number of the year: its submission asks nothing of January, which keeps those numbers. The same
    /// sheet with months in columns does ask, so the test sees such a question.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F22-4a")]
    public async Task The_submission_in_a_template_without_months_in_columns_asks_nothing_about_the_year()
    {
        var months = await PriceOfOctoberAsync(yearLayout: false, old: false).ConfigureAwait(true);
        var year = await PriceOfOctoberAsync(yearLayout: true, old: false).ConfigureAwait(true);

        Assert.True(year.OfJanuary.Count > 0, "With months in columns the submission asks for the number January keeps, and the test does not see it.");
        Assert.True(months.OfJanuary.Count == 0, $"Without months in columns {months.OfJanuary.Count} commands ask of January:\n{string.Join("\n--\n", months.OfJanuary)}");
        Assert.True(months.Commands <= CommandsOfMonthLayout, $"The submission has {months.Commands} commands.\n{months.Text}");
    }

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
    private async Task<SubmissionPrice> PriceOfOctoberAsync(bool yearLayout, bool old)
    {
        await SubmitOctoberAsync(yearLayout, old).ConfigureAwait(false);
        var price = await SubmitOctoberAsync(yearLayout, old).ConfigureAwait(false);
        output.WriteLine($"year layout: {yearLayout}, old number: {old}, submission: {price.Commands} commands, {price.Pages} pages, {price.Jobs} jobs, "
            + $"{price.OfJanuary.Count} commands of January\n{price.Text}");
        Assert.True(price.Pages > 0, "the pages were not seen");
        return price;
    }

    private async Task<SubmissionPrice> SubmitOctoberAsync(bool yearLayout, bool old)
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
            var (app, client) = await BootAsync(s, flag: false, measured: true, databaseQueue: true, cachesStay: true).ConfigureAwait(false);
            using var _ = app;
            using var __ = client;
            if (!yearLayout)
            {
                // What the process keeps of the version and the rights is read by the submission before.
                using var before = await SubmitMonthAsync(client, s, 202611).ConfigureAwait(false);
                Assert.True((int)before.StatusCode < 500, app.ErrorsText);
                output.WriteLine($"November before it: {(int)before.StatusCode}");
            }

            using var pages = new SessionPages(Measuring, sql.ConnectionString);
            var january = new ConcurrentQueue<string>();
            using var ofJanuary = new SqlClientCommandCounter(new CommandTally(), command =>
            {
                if (Measuring.Value is { Value: true } && NamesJanuary(command))
                {
                    january.Enqueue(command.CommandText);
                }

                return false;
            });
            var seen = await MeasureAsync(
                () => ExpectAsync(app, HttpStatusCode.NoContent, SubmitMonthAsync(client, s, Oct))).ConfigureAwait(false);
            return new SubmissionPrice(seen.Total, pages.Read, await FormulaJobsAsync(s).ConfigureAwait(false), [.. january], seen.Format());
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]).ConfigureAwait(false);
        }
    }

    /// <summary>Whether a command asks for January, in its text or in a parameter.</summary>
    private static bool NamesJanuary(DbCommand command)
    {
        var january = Jan.ToString(CultureInfo.InvariantCulture);
        return command.CommandText.Contains(january, StringComparison.Ordinal)
               || command.Parameters.Cast<DbParameter>()
                   .Any(p => Convert.ToString(p.Value, CultureInfo.InvariantCulture)?.Contains(january, StringComparison.Ordinal) == true);
    }

    /// <param name="Commands">Commands of the submission alone; jobs run in their own flow and are not counted.</param>
    /// <param name="Pages">Logical pages of its sessions.</param>
    /// <param name="Jobs">Jobs of formulas it has left in the queue.</param>
    /// <param name="OfJanuary">Its commands that ask for January.</param>
    /// <param name="Text">All its commands by kind.</param>
    private sealed record SubmissionPrice(int Commands, long Pages, int Jobs, List<string> OfJanuary, string Text);
}

public abstract partial class MonthMirrorTestsBase
{
    /// <summary>
    /// Logical pages of the sessions of the measured request. The count of a session starts again with the first command after its connection
    /// comes from the pool, so it is read before the connection goes back, from another connection.
    /// </summary>
    private protected sealed class SessionPages : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly ConcurrentDictionary<SqlConnection, (string Text, long Before)> _used = new();
        private readonly ConcurrentQueue<(string Text, long Pages)> _commands = new();
        private readonly ConcurrentBag<IDisposable> _subscriptions = [];
        private readonly AsyncLocal<StrongBox<bool>?> _measuring;
        private readonly SqlConnection _asking;
        private long _read;

        public SessionPages(AsyncLocal<StrongBox<bool>?> measuring, string connectionString)
        {
            _measuring = measuring;
            _asking = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
            _asking.Open();
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public long Read => Interlocked.Read(ref _read);

        /// <summary>The commands in the order they ended, a line with its pages for each: a price over its limit names what it is made of.</summary>
        public string Table => string.Join('\n', _commands.Select(c =>
        {
            var line = string.Join(' ', c.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return string.Create(CultureInfo.InvariantCulture, $"{c.Pages,7}  {(line.Length > 400 ? line[..400] : line)}");
        }));

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (_measuring.Value is not { Value: true } measuring)
            {
                return;
            }

            if (value.Key == "Microsoft.Data.SqlClient.WriteCommandBefore")
            {
                if (Of(value.Value, "Command") is SqlCommand { Connection: { } used } command)
                {
                    // The first command after the connection comes from the pool begins at zero; at every other one the command before it has ended.
                    var before = 0L;
                    if (_used.TryGetValue(used, out var last))
                    {
                        before = PagesOf(used, measuring);
                        _commands.Enqueue((last.Text, before - last.Before));
                    }

                    _used[used] = (command.CommandText, before);
                }
            }
            else if (value.Key == "Microsoft.Data.SqlClient.WriteConnectionCloseBefore"
                && Of(value.Value, "Connection") is SqlConnection connection && _used.TryRemove(connection, out var ended))
            {
                var pages = PagesOf(connection, measuring);
                Interlocked.Add(ref _read, pages);
                _commands.Enqueue((ended.Text, pages - ended.Before));
            }
        }

        private long PagesOf(SqlConnection session, StrongBox<bool> measuring)
        {
            measuring.Value = false; // The question of the test itself is not a command of the submission.
            try
            {
                lock (_asking)
                {
                    using var command = _asking.CreateCommand();
                    command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @id";
                    command.Parameters.AddWithValue("@id", session.ServerProcessId);
                    return (long)command.ExecuteScalar()!;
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

            _asking.Dispose();
        }

        private static object? Of(object? payload, string name) => payload?.GetType().GetProperty(name)?.GetValue(payload);
    }
}
