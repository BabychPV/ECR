// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.MonthsJobCost.cs
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The opening of months holds the lock of the project: its cost must not grow with the number of documents. On a copy with 52
/// documents it took 23 s, because the trigger was asked for each document inside the transaction.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>Same number of SQL commands in the transaction for 1 and for 10 documents.</summary>
    /// <param name="way">The change that opens the months.</param>
    [Theory(Skip = "evidence: one test only")]
    [InlineData("window")]
    [InlineData("activation")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Opening_months_costs_the_same_commands_for_one_and_for_ten_documents(string way)
    {
        var one = await MeasureOpeningAsync(way, documents: 1).ConfigureAwait(true);
        var ten = await MeasureOpeningAsync(way, documents: 10).ConfigureAwait(true);

        Console.WriteLine(FormattableString.Invariant($"OPENING {way}: 1 document {one.Count} commands, 10 documents {ten.Count}"));
        Assert.Contains(one, c => c.Contains("aud.RowChange", StringComparison.Ordinal));
        Assert.True(
            one.Count == ten.Count,
            $"{way}: 1 document - {one.Count} commands, 10 documents - {ten.Count}:\n"
            + string.Join('\n', ten.GroupBy(Head).OrderByDescending(g => g.Count()).Take(12).Select(g => $"{g.Count()} x {g.Key}")));

        static string Head(string text) => text.ReplaceLineEndings(" ")[..Math.Min(110, text.ReplaceLineEndings(" ").Length)];
    }

    /// <summary>The commands of the transaction that opened the months.</summary>
    private async Task<IReadOnlyList<string>> MeasureOpeningAsync(string way, int documents)
    {
        var (s, _) = await ArrangeMigratedDocumentsAsync(way, documents).ConfigureAwait(false);
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(false);
        using var log = new TransactionCommands();
        var watch = Stopwatch.StartNew();
        await OpenMonthsAsync(client, s, way).ConfigureAwait(false);
        Console.WriteLine(FormattableString.Invariant($"OPENING {way}: {documents} documents, {watch.ElapsedMilliseconds} ms"));
        return log.OfTheOpening();
    }

    private Task OpenMonthsAsync(HttpClient client, Scenario s, string way)
        => way == "activation" ? ActivateAsync(client, s) : OpenAsync(client, s, sheet: false);

    /// <summary>A project whose documents were all migrated while their two months could not be recalculated.</summary>
    /// <returns>The scenario (its document is the first one) and every document of the project.</returns>
    private async Task<(Scenario S, IReadOnlyList<long> Documents)> ArrangeMigratedDocumentsAsync(string way, int documents)
    {
        var s = way == "activation"
            ? await ArrangeDraftAsync().ConfigureAwait(false)
            : await ArrangeLockedMonthAsync(approved: false).ConfigureAwait(false);
        var second = new PeriodKey(s.Doc.PeriodKey.Value + 1);
        await new TestDocumentBuilder(sql.ConnectionString).AddPeriodInstanceAsync(s.Doc, second).ConfigureAwait(false);

        var created = new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var more = Enumerable.Range(2, documents - 1)
            .Select(i => new Document(s.Doc.ProjectId, $"{s.Tag}-{i}", s.UserId, created)).ToList();
        db.Documents.AddRange(more);
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (more.Count > 0)
        {
            var id = await new BulkCellLoader(sql.ConnectionString, 1000)
                .ReserveIdsAsync("doc.TableInstanceSeq", more.Count * 2, CancellationToken.None).ConfigureAwait(false);
            foreach (var document in more)
            {
                db.TableInstances.Add(new TableInstance(s.Doc.PeriodKey, id++, document.Id, s.Doc.TableDefId, created));
                db.TableInstances.Add(new TableInstance(second, id++, document.Id, s.Doc.TableDefId, created));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        // A new month is scheduled until the job of the period states runs, at any time after the start of a host: an opening before it
        // would name one month and the next opening two.
        foreach (var period in await db.Periods.Where(p => p.ProjectId == s.Doc.ProjectId).ToListAsync().ConfigureAwait(false))
        {
            period.AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        // Only a version migration moves ModifiedAt of an instance.
        long[] all = [s.Doc.DocumentId, .. more.Select(d => d.Id)];
        await db.TableInstances.Where(i => all.Contains(i.DocumentId))
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.ModifiedAt, created.AddDays(1))).ConfigureAwait(false);
        return (s, all);
    }

    /// <summary>Every command SqlClient sends in a transaction, also those of the queue, which EF interceptors do not see.</summary>
    private sealed class TransactionCommands : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly ConcurrentQueue<(DbTransaction Transaction, string Text)> _seen = new();
        private readonly ConcurrentBag<IDisposable> _subscriptions = [];

        public TransactionCommands() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

        /// <summary>The transaction that looked for rows added to the opened months.</summary>
        public IReadOnlyList<string> OfTheOpening()
        {
            var all = _seen.ToList();
            var opening = Assert.Single(all.Where(c => c.Text.Contains("INSERT aud.RowChange", StringComparison.Ordinal)).Select(c => c.Transaction).Distinct());
            return [.. all.Where(c => ReferenceEquals(c.Transaction, opening)).Select(c => c.Text)];
        }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal)
                && value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is SqlCommand { Transaction: { } transaction } command)
            {
                _seen.Enqueue((transaction, command.CommandText));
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
    }
}
