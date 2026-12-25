using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// pi-binding-year: what one job of the collection costs that writes bound cells a year table keeps in its first month: "year" - numbers of
/// the whole year, "month" - rows with a month. ECR_YEARCELL = numbers of documents, "1,100,1000"; without it the test does nothing.
/// The answers go to the file ECR_YEARCELL_LOG.
/// </summary>
/// <remarks>
/// Five bound cells a document; all documents get the same number of a tag, so "1 %" is one document in a hundred whose cells are not right yet.
/// Every change is run twice: alone, and while three people save the number of another row of the same table (first, middle and last document).
/// Not in the "SqlServer" collection on purpose: its shared fixture sweeps databases of other runs.
/// </remarks>
[Trait(TestCategories.Category, "Bench")]
[Trait("Requirement", "pi-binding-year")]
public sealed class YearCellCollectionBenchTests
{
    private const string Password = "Year-Cell-Bench-1!";
    private const int Year = 2026;
    private const int Rows = 20;
    private const int Bound = 5;
    private const int DocumentsInPortion = 50_000 / (12 * Rows);
    private static readonly DateTime Now = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>Midnight of the first of January at the site (+05:00).</summary>
    private static readonly DateTime YearStart = new(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc);

    private static readonly AsyncLocal<bool> Measured = new();
    private static readonly string LogPath = Environment.GetEnvironmentVariable("ECR_YEARCELL_LOG") ?? "yearcell-log.txt";

    private sealed record Scenario(
        string Name, string ConnectionString, TestDocument Doc, int Documents, List<long> Ids, List<long> January, long March,
        int Entity, string Field, string Column, string PersonsRow, string User);

    [Fact]
    public async Task Collection_writes_cells_of_the_year()
    {
        var sizes = Environment.GetEnvironmentVariable("ECR_YEARCELL");
        if (string.IsNullOrWhiteSpace(sizes))
        {
            return;
        }

        var database = SqlServerFixture.WithOwnDatabase("_yearcell");
        await database.InitializeAsync();
        Log($"database {database.DatabaseName}");
        try
        {
            foreach (var documents in sizes.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(n => int.Parse(n, CultureInfo.InvariantCulture)))
            {
                foreach (var ofMonth in new[] { false, true })
                {
                    await MeasureAsync(database, await ArrangeAsync(database, documents, ofMonth));
                }
            }
        }
        finally
        {
            await DropAsync(database);
            Log($"dropped {database.DatabaseName}");
        }
    }

    private static async Task MeasureAsync(SqlServerFixture database, Scenario s)
    {
        using var app = new EcrApiFactory(database, stampCacheSeconds: 300)
        {
            LayoutRegistry = new OneYearVersion(s.Doc.TemplateVersionId, s.Doc.SheetDefId),
            ExtraServices = services => services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>()),
        };
        using var client = app.CreateClient();
        using (var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = s.User, password = Password }))
        {
            Assert.True(login.IsSuccessStatusCode, app.ErrorsText);
        }

        var hours = 0;
        await PointsAsync(s, YearStart, 90 * 24);
        await RunJobAsync(app, s);
        await ExecAsync(s, "CHECKPOINT; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS ext.CellSourceValue;");
        await AssertNumbersAsync(s, hours);

        // Saves with nobody else at work, the first ones not counted.
        await SaveAsync(client, s, 0, app);
        var alone = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            alone.Add(await SaveAsync(client, s, i % s.Documents, app));
        }

        Log(Inv($"=== {s.Name}, {s.Documents} documents, {Bound} cells each; a save alone: median {Middle(alone):0} ms, longest {alone.Max():0} ms"));
        foreach (var withPeople in new[] { false, true })
        {
            await PointsAsync(s, YearStart.AddDays(60).AddMinutes(++hours), 1);
            await PassAsync(app, client, s, "all changed", s.Documents, withPeople);
            await AssertNumbersAsync(s, hours);
            if (s.Documents >= 100)
            {
                var few = s.Documents / 100;
                await SpoilAsync(s, few);
                await PassAsync(app, client, s, "1 % changed", few, withPeople);
                await AssertNumbersAsync(s, hours);
            }
        }

        Log("errors: " + app.ErrorsText);
    }

    private static async Task PassAsync(EcrApiFactory app, HttpClient client, Scenario s, string what, int changed, bool withPeople)
    {
        var before = await StatementsAsync(s);
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measured.Value);
        using var locks = new LockClock();
        using var stop = new CancellationTokenSource();
        var saves = new ConcurrentBag<double>();
        var people = withPeople
            ? new[] { 0, s.Documents / 2, s.Documents - 1 }.Distinct().Select(d => PersonAsync(client, s, d, app, saves, stop.Token)).ToArray()
            : [];
        if (withPeople)
        {
            await Task.Delay(500);
            saves.Clear();
        }

        var clock = Stopwatch.StartNew();
        Measured.Value = true;
        await RunJobAsync(app, s);
        Measured.Value = false;
        var ms = clock.Elapsed.TotalMilliseconds;

        // A save that began during the job is let go to its end.
        await stop.CancelAsync();
        await Task.WhenAll(people);
        counter.AssertObserved();
        var tally = counter.Tally.Snapshot();
        var text = new StringBuilder(Inv($"--- {s.Name} {s.Documents}, {what} ({changed}), {(withPeople ? "people save" : "alone")}: {ms:0} ms, {tally.Total} commands, {(double)tally.Total / changed:0.0} per changed document\n"));
        text.Append(locks.Report());
        if (withPeople)
        {
            var waited = saves.ToList();
            text.AppendLine(waited.Count == 0
                ? "saves: none came to an end"
                : Inv($"saves during the job: {waited.Count}, median {Middle(waited):0} ms, longest {waited.Max():0} ms"));
        }
        else
        {
            var grown = (await StatementsAsync(s))
                .Select(a => (Text: a.Value.Text, Runs: a.Value.Runs - before.GetValueOrDefault(a.Key).Runs, Reads: a.Value.Reads - before.GetValueOrDefault(a.Key).Reads))
                .Where(a => a.Runs > 0)
                .ToList();
            text.AppendLine(Inv($"logical reads {grown.Sum(g => g.Reads)}; runs | reads | statement"));
            foreach (var g in grown.OrderByDescending(g => g.Reads).Take(12).Union(grown.Where(g => g.Runs >= changed && changed > 1).OrderByDescending(g => g.Runs).Take(15)))
            {
                text.AppendLine(Inv($"  {g.Runs} | {g.Reads} | {g.Text}"));
            }

            text.AppendLine(tally.Format());
        }

        Log(text.ToString());
    }

    private static async Task RunJobAsync(EcrApiFactory app, Scenario s)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
            new MaterializeTask(s.Entity, s.Doc.ProjectId, s.Doc.DocumentId, s.March, Period(3), YearStart.AddMonths(2), YearStart.AddMonths(3)),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }

    private static async Task PersonAsync(
        HttpClient client, Scenario s, int document, EcrApiFactory app, ConcurrentBag<double> saves, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            saves.Add(await SaveAsync(client, s, document, app));
            await Task.Delay(50, CancellationToken.None);
        }
    }

    /// <summary>A person saves the number of the year in a row nothing is bound to. The time of the save alone, without the page.</summary>
    private static async Task<double> SaveAsync(HttpClient client, Scenario s, int document, EcrApiFactory app)
    {
        var root = Inv($"/api/v1/documents/{s.Ids[document]}/");
        using var page = await client.GetAsync(new Uri(Inv($"{root}tables/{s.January[document]}"), UriKind.Relative));
        var shown = await page.Content.ReadAsStringAsync();
        Assert.True(page.IsSuccessStatusCode, $"{page.StatusCode}: {shown}\n{app.ErrorsText}");
        using var json = JsonDocument.Parse(shown);
        var version = json.RootElement.GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == s.PersonsRow).GetProperty("rowVersion").GetString();
        var clock = Stopwatch.StartNew();
        using var response = await client.PatchAsJsonAsync(new Uri(root + "cells", UriKind.Relative), new
        {
            tableInstanceId = s.January[document],
            periodKey = Period(1),
            origin = "UserEdit",
            rows = new[]
            {
                new
                {
                    rowKey = s.PersonsRow,
                    baseVersion = version,
                    cells = new[] { new { columnCode = s.Column, value = (Stopwatch.GetTimestamp() % 1_000_000).ToString(CultureInfo.InvariantCulture) } },
                },
            },
        });
        var ms = clock.Elapsed.TotalMilliseconds;
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        return ms;
    }

    /// <summary>The bound cells of the last documents hold a wrong number, so the job has only them to write.</summary>
    private static Task SpoilAsync(Scenario s, int documents)
        => ExecAsync(s, $"""
            UPDATE c SET ValueNumeric = 1
              FROM doc.TableInstance i
              JOIN doc.TableRow r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.Ordinal <= {Bound}
              JOIN doc.CellValue c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.ColumnDefId = {s.Doc.ColumnDefIds[1]}
             WHERE i.PeriodKey = {Period(1)} AND i.Id IN ({string.Join(',', s.January.TakeLast(documents))})
            """);

    /// <summary>March has 31 days of points by the hour and the points added since; every bound cell holds their sum.</summary>
    private static async Task AssertNumbersAsync(Scenario s, int added)
        => Assert.Equal(
            s.Documents * Bound,
            (await NumbersAsync(s, $"""
                SELECT COUNT_BIG(*)
                  FROM doc.TableInstance i
                  JOIN doc.TableRow r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.Ordinal <= {Bound}
                  JOIN doc.CellValue c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.ColumnDefId = {s.Doc.ColumnDefIds[1]}
                 WHERE i.PeriodKey = {Period(1)} AND i.TableDefId = {s.Doc.TableDefId} AND c.ValueNumeric = {(31 * 24) + added}
                """))[0]);

    private static async Task PointsAsync(Scenario s, DateTime from, int hours)
    {
        await using var db = new TestDocumentBuilder(s.ConnectionString).CreateContext();
        var store = new CollectionStore(db, new TestClock(Now));
        var run = await store.StartRunAsync(s.Entity, from, from.AddHours(hours), false, null, CancellationToken.None);
        await store.UpsertRawPointsAsync(
            run, s.Entity, [.. Enumerable.Range(0, hours).Select(h => new SourceDataPoint(s.Field, from.AddHours(h), 1m, null, null, "Good"))],
            CancellationToken.None);
    }

    private static async Task<Scenario> ArrangeAsync(SqlServerFixture database, int documents, bool ofMonth)
    {
        var watch = Stopwatch.StartNew();
        var builder = new TestDocumentBuilder(database.ConnectionString);
        var doc = await builder.BuildAsync(Period(1), columnCount: 2, rowCount: Rows, monthColumns: 12);
        long march = 0;
        for (var month = 2; month <= 12; month++)
        {
            var instance = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Period(month)));
            march = month == 3 ? instance.TableInstanceId : march;
        }

        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
            .ExecuteUpdateAsync(v => v.SetProperty(x => x.Layout, TemplateLayout.YearWithMonthColumns));
        if (ofMonth)
        {
            var bound = doc.RowDefIds.Take(Bound).ToList();
            await db.RowDefs.Where(r => bound.Contains(r.Id)).ExecuteUpdateAsync(r => r.SetProperty(x => x.MonthNumber, (byte?)3));
        }

        var keys = await db.TableRows.Where(r => r.TableInstanceId == doc.TableInstanceId).OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync();
        var (entity, field) = await BindAsync(db, doc, keys);
        var column = await db.ColumnDefs.Where(c => c.Id == doc.ColumnDefIds[1]).Select(c => c.Code).SingleAsync();
        var user = await AddUserAsync(db, doc.ProjectId);
        var s = new Scenario(
            ofMonth ? "month" : "year", database.ConnectionString, doc, documents, [], [], march, entity, field, column, keys[^1], user);
        await FillAsync(s);
        s.Ids.AddRange(await NumbersAsync(s, $"SELECT Id FROM doc.Document WHERE ProjectId = {doc.ProjectId} ORDER BY Id"));
        s.January.AddRange(await NumbersAsync(s, $"""
            SELECT i.Id FROM doc.TableInstance i JOIN doc.Document d ON d.Id = i.DocumentId
             WHERE d.ProjectId = {doc.ProjectId} AND i.PeriodKey = {Period(1)} ORDER BY d.Id
            """));
        Assert.Equal((documents, documents), (s.Ids.Count, s.January.Count));
        Log(Inv($"{s.Name}: {documents} documents in {watch.Elapsed.TotalSeconds:0} s"));
        return s;
    }

    /// <summary>The other documents with the twelve months of the first one, and an entered number per row and month; 50,000 rows at a time.</summary>
    private static async Task FillAsync(Scenario s)
    {
        var doc = s.Doc;
        await FillCellsAsync(s, $"= {doc.DocumentId}");
        for (var done = 1; done < s.Documents; done += DocumentsInPortion)
        {
            var count = Math.Min(DocumentsInPortion, s.Documents - done);
            var last = (await NumbersAsync(s, "SELECT MAX(Id) FROM doc.Document"))[0];
            await ExecAsync(s, $"""
                INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                SELECT d.ProjectId, CONCAT(d.BusinessKey, N'_', {done} + n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
                  FROM doc.Document AS d CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects) AS n
                 WHERE d.Id = {doc.DocumentId};
                INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal)
                SELECT n.Id, x.SheetDefId, x.IsIncluded, x.CopyOrdinal FROM doc.Document n CROSS JOIN doc.DocumentSheet x
                 WHERE n.Id > {last} AND n.ProjectId = {doc.ProjectId} AND x.DocumentId = {doc.DocumentId};
                INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                SELECT t.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, t.TableDefId, SYSUTCDATETIME(), SYSUTCDATETIME()
                  FROM doc.Document d CROSS JOIN doc.TableInstance t
                 WHERE d.Id > {last} AND d.ProjectId = {doc.ProjectId} AND t.DocumentId = {doc.DocumentId};
                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
                SELECT t.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, t.Id, r.RowKey, r.RowDefId, r.Ordinal, SYSUTCDATETIME()
                  FROM doc.TableInstance t JOIN doc.TableInstance f ON f.PeriodKey = t.PeriodKey AND f.DocumentId = {doc.DocumentId}
                  JOIN doc.TableRow r ON r.PeriodKey = f.PeriodKey AND r.TableInstanceId = f.Id
                 WHERE t.DocumentId > {last} AND t.TableDefId = {doc.TableDefId};
                CHECKPOINT;
                """);
            await FillCellsAsync(s, $"> {last}");
        }
    }

    private static Task FillCellsAsync(Scenario s, string documents)
        => ExecAsync(s, $"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, c.Id, t.TableDefId, 10 + r.Ordinal, 0, 0
              FROM doc.TableInstance t JOIN doc.TableRow r ON r.PeriodKey = t.PeriodKey AND r.TableInstanceId = t.Id
              JOIN cfg.ColumnDef c ON c.TableDefId = t.TableDefId AND c.MonthNumber = t.PeriodKey % 100
             WHERE t.DocumentId {documents} AND t.TableDefId = {s.Doc.TableDefId};
            CHECKPOINT;
            """);

    private static async Task<(int Entity, string Field)> BindAsync(EcrDbContext db, TestDocument doc, List<string> keys)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var source = new DataSource(EcrCode.Create($"YCB{tag}"), Name("Bench"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"YcbEnt{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        var map = EntityFieldMap.ToColumn(entity.Id, $"Meter_{tag}", doc.ColumnDefIds[1]);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync();
        var author = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        foreach (var key in keys.Take(Bound))
        {
            db.CellSourceBindings.Add(CellSourceBinding.Create(
                map.Id, doc.TableDefId, doc.ColumnDefIds[1], key, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth,
                allowManualOverride: true, author, Now));
        }

        await db.SaveChangesAsync();
        return (entity.Id, map.SourceField);
    }

    private static async Task<string> AddUserAsync(EcrDbContext db, int projectId)
    {
        var name = $"ycb_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        var role = new Role(EcrCode.Create($"YCB{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("Bench"));
        db.Users.Add(user);
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.AddRange(new RolePermission(role.Id, "Document.View"), new RolePermission(role.Id, EditRules.OverrideFormulaPermission));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Write));
        await db.SaveChangesAsync();
        return name;
    }

    /// <summary>Runs and logical reads by statement so far. Only the plans of this database: the text of another one's plan opens that database.</summary>
    private static async Task<Dictionary<string, (string Text, long Runs, long Reads)>> StatementsAsync(Scenario s)
    {
        var found = new Dictionary<string, (string, long, long)>(StringComparer.Ordinal);
        await using var connection = new SqlConnection(s.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @own TABLE (sql_handle varbinary(64), statement_start_offset int, query_hash binary(8), runs bigint, reads bigint);
            INSERT @own
            SELECT q.sql_handle, q.statement_start_offset, q.query_hash, q.execution_count, q.total_logical_reads
              FROM sys.dm_exec_query_stats q CROSS APPLY sys.dm_exec_plan_attributes(q.plan_handle) a
             WHERE a.attribute = 'dbid' AND CAST(a.value AS int) = DB_ID();
            SELECT CONVERT(varchar(20), q.query_hash, 1), SUM(q.runs), SUM(q.reads),
                   LEFT(REPLACE(REPLACE(MIN(SUBSTRING(t.text, q.statement_start_offset/2+1, 160)), CHAR(13), ' '), CHAR(10), ' '), 160)
              FROM @own AS q CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) t GROUP BY q.query_hash
            """;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            found[reader.GetString(0)] = (reader.GetString(3), reader.GetInt64(1), reader.GetInt64(2));
        }

        return found;
    }

    private static async Task ExecAsync(Scenario s, string sql)
    {
        await using var connection = new SqlConnection(s.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 900;
        command.CommandText = "SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;\n" + sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<long>> NumbersAsync(Scenario s, string sql)
    {
        var numbers = new List<long>();
        await using var connection = new SqlConnection(s.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            numbers.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
        }

        return numbers;
    }

    private static async Task DropAsync(SqlServerFixture database)
    {
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(database.ConnectionString) { InitialCatalog = "master", Pooling = false };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"IF DB_ID(N'{database.DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{database.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database.DatabaseName}]; END";
        await command.ExecuteNonQueryAsync();
    }

    private static void Log(string text) => File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss}] {text}\n");

    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static double Middle(List<double> values) => values.Order().ElementAt(values.Count / 2);

    private static int Period(int month) => (Year * 100) + month;

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>
    /// How long the job holds its locks of sheets: from the answer to the first command of a transaction that takes one to the end of that
    /// transaction, seen by the client.
    /// </summary>
    private sealed class LockClock : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private const string Prefix = "Microsoft.Data.SqlClient.Write";
        private readonly ConcurrentBag<IDisposable> _subscriptions = [];
        private readonly ConcurrentDictionary<DbConnection, (long From, int Commands)> _held = new();
        private readonly ConcurrentBag<(double Ms, int Commands)> _ended = [];

        public LockClock() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (!Measured.Value || value.Value is null)
            {
                return;
            }

            if (value.Key == Prefix + "CommandAfter")
            {
                if (Get(value.Value, "Command") is DbCommand { Transaction: not null, Connection: { } connection } command
                    && command.CommandText.Contains("sp_getapplock", StringComparison.Ordinal))
                {
                    _held.AddOrUpdate(connection, _ => (Stopwatch.GetTimestamp(), 1), (_, h) => (h.From, h.Commands + 1));
                }
            }
            else if (value.Key is Prefix + "TransactionCommitAfter" or Prefix + "TransactionRollbackAfter"
                     && Get(value.Value, "Connection") is DbConnection ended && _held.TryRemove(ended, out var held))
            {
                _ended.Add((Stopwatch.GetElapsedTime(held.From).TotalMilliseconds, held.Commands));
            }
        }

        public string Report()
        {
            var all = _ended.ToList();
            return all.Count == 0 && _held.IsEmpty
                ? "locks: no transaction of the job took any\n"
                : Inv($"locks held: {all.Count} transactions, longest {all.Select(e => e.Ms).DefaultIfEmpty().Max():0} ms, together {all.Sum(e => e.Ms):0} ms; {all.Sum(e => e.Commands)} commands that take locks; {_held.Count} without an end\n");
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

        private static object? Get(object payload, string name) => payload.GetType().GetProperty(name)?.GetValue(payload);
    }

    private sealed class OneYearVersion(int versionId, int sheetId) : ITemplateLayoutRegistry
    {
        public bool HasAny => true;

        public bool IsYearVersion(int templateVersionId) => templateVersionId == versionId;

        public bool IsYearSheet(int sheetDefId) => sheetDefId == sheetId;

        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
