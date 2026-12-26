// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.MeasureLocks.cs - a measurement, not for main: it fails with its numbers.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>How long the last transaction of the move holds its locks, with and without the marks on typed numbers (12 for each document).</summary>
    [Theory]
    [InlineData(50, false)]
    [InlineData(50, true)]
    [InlineData(500, false)]
    [InlineData(500, true)]
    [InlineData(5000, false)]
    [InlineData(5000, true)]
    public async Task Measure_the_locks_of_a_move(int documents, bool bound)
    {
        var y = await ArrangeYearAsync(targetMonths: 12, EnteredByMonth).ConfigureAwait(true);
        try
        {
            await TypedInMarchAsync(y, y.Row1ByPeriod[209903]).ConfigureAwait(true);
            await using (var db = y.Builder.CreateContext())
            {
                db.Database.SetCommandTimeout(600);
                if (bound)
                {
                    foreach (var column in y.TargetFMonths.Values)
                    {
                        db.CellSourceBindings.Add(CellSourceBinding.Create(
                            await AddMappingAsync(column).ConfigureAwait(true), y.TargetTableDefId, column, y.Row1Key, AggregationKind.Sum, isStep: false,
                            CellWindowSpec.CalendarMonth, allowManualOverride: true, y.UserId, DateTime.UtcNow));
                    }

                    await db.SaveChangesAsync().ConfigureAwait(true);
                }

                await db.Database.ExecuteSqlAsync($"""
                    SET NOCOUNT ON;
                    DECLARE @first bigint;
                    INSERT doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                    SELECT d.ProjectId, CONCAT(LEFT(d.BusinessKey, 40), N'-', n.n), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
                      FROM doc.Document AS d
                     CROSS JOIN (SELECT TOP ({documents - 1}) ROW_NUMBER() OVER (ORDER BY a.object_id, a.column_id) AS n FROM sys.all_columns AS a) AS n
                     WHERE d.Id = {y.Doc.DocumentId};
                    SET @first = (SELECT MIN(Id) FROM doc.Document WHERE ProjectId = {y.Doc.ProjectId} AND Id > {y.Doc.DocumentId});
                    INSERT doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal)
                    SELECT d.Id, s.SheetDefId, s.IsIncluded, s.CopyOrdinal FROM doc.Document AS d CROSS JOIN doc.DocumentSheet AS s
                     WHERE d.ProjectId = {y.Doc.ProjectId} AND d.Id >= @first AND s.DocumentId = {y.Doc.DocumentId};
                    INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                    SELECT i.PeriodKey, 900000000000 + d.Id * 100000 + i.PeriodKey % 100, d.Id, i.TableDefId, i.CreatedAt, i.ModifiedAt
                      FROM doc.Document AS d CROSS JOIN doc.TableInstance AS i
                     WHERE d.ProjectId = {y.Doc.ProjectId} AND d.Id >= @first AND i.DocumentId = {y.Doc.DocumentId};
                    INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowDefId, RowKey, Ordinal, ModifiedAt)
                    SELECT r.PeriodKey, i.Id * 100 + r.Ordinal, i.Id, r.RowDefId, r.RowKey, r.Ordinal, r.ModifiedAt
                      FROM doc.TableInstance AS o
                      JOIN doc.TableRow AS r ON r.PeriodKey = o.PeriodKey AND r.TableInstanceId = o.Id
                      JOIN doc.Document AS d ON d.ProjectId = {y.Doc.ProjectId} AND d.Id >= @first
                      JOIN doc.TableInstance AS i ON i.PeriodKey = o.PeriodKey AND i.DocumentId = d.Id
                     WHERE o.DocumentId = {y.Doc.DocumentId};
                    INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                    SELECT r.PeriodKey, r.Id, {y.SourceF}, i.TableDefId, 9, 0
                      FROM doc.Document AS d
                      JOIN doc.TableInstance AS i ON i.DocumentId = d.Id
                      JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = {y.Row1Key}
                     WHERE d.ProjectId = {y.Doc.ProjectId} AND d.Id >= @first;
                    INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                                ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                    SELECT DATEADD(hour, k.n - 9, SYSUTCDATETIME()), r.PeriodKey, d.Id, r.Id, r.RowKey, {y.SourceF}, NULL, N'9', {y.UserId},
                           CASE WHEN k.n = 5 THEN {Person} ELSE N'Integration' END, 0, 0
                      FROM doc.Document AS d
                      JOIN doc.TableInstance AS i ON i.DocumentId = d.Id
                      JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = {y.Row1Key}
                     CROSS JOIN (VALUES (1), (2), (3), (4), (5)) AS k(n)
                     WHERE d.ProjectId = {y.Doc.ProjectId};
                    """).ConfigureAwait(true);
            }

            using var app = CreateYearApp();
            using var client = app.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(30);
            using var login = await client.PostAsJsonAsync(
                new Uri("/api/v1/login/local", UriKind.Relative), new { userName = y.UserName, password = Password }).ConfigureAwait(true);
            Assert.True(login.IsSuccessStatusCode, app.ErrorsText);

            using var watch = new MoveWatch();
            using var all = DiagnosticListener.AllListeners.Subscribe(watch);
            var clock = Stopwatch.StartNew();
            using var moved = await PostYearAsync(client, y, dryRun: false).ConfigureAwait(true);
            clock.Stop();
            var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {app.ErrorsText}");
            await using var after = y.Builder.CreateContext();
            var columns = y.TargetFMonths.Values.ToList();
            var marks = await after.CellFormulaOverrides.CountAsync(o => columns.Contains(o.ColumnDefId)).ConfigureAwait(true);
            Assert.Fail($"MEASURED documents {documents}, bound {bound}, marks {marks}, the whole move {clock.ElapsedMilliseconds} ms\n{watch.Text()}");
        }
        finally
        {
            await CleanupYearAsync(y).ConfigureAwait(true);
        }
    }

    /// <summary>The transactions and commands of EF Core in this process.</summary>
    private sealed class MoveWatch : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly ConcurrentBag<IDisposable> _held = [];
        private readonly ConcurrentQueue<(DateTimeOffset At, double Ms, string Text)> _commands = new();
        private readonly ConcurrentQueue<(DateTimeOffset Start, double Ms)> _transactions = new();

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.EntityFrameworkCore")
            {
                _held.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is CommandExecutedEventData command)
            {
                _commands.Enqueue((command.StartTime, command.Duration.TotalMilliseconds, command.Command.CommandText));
            }
            else if (value.Value is TransactionEndEventData end && value.Key == RelationalEventId.TransactionCommitted.Name)
            {
                _transactions.Enqueue((end.StartTime, end.Duration.TotalMilliseconds));
            }
        }

        public string Text()
        {
            var lines = new List<string>();
            foreach (var (start, ms) in _transactions.OrderByDescending(t => t.Ms).Take(4))
            {
                var inside = _commands.Where(c => c.At >= start && c.At <= start.AddMilliseconds(ms)).ToList();
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"transaction {start:HH:mm:ss.fff} {ms:F0} ms, commands {inside.Count}, {inside.Sum(c => c.Ms):F0} ms"));
                lines.AddRange(inside.OrderByDescending(c => c.Ms).Take(8).Select(c =>
                    string.Create(CultureInfo.InvariantCulture, $"    {c.Ms:F0} ms  {(c.Text.Contains("@place", StringComparison.Ordinal) ? "[THE MARKS] " : string.Empty)}{Short(c.Text)}")));
            }

            return string.Join('\n', lines);
        }

        private static string Short(string text)
        {
            var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length > 140 ? line[..140] : line;
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            foreach (var held in _held)
            {
                held.Dispose();
            }
        }
    }
}
