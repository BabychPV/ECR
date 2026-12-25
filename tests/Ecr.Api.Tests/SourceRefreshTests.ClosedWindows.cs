using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text;
using Ecr.Adapters.PiAf;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Rows whose time window is closed and has a number: a person who asks for the newest values gets what the source says now. The cost of it does not
/// follow the number of rows, neither at the source nor in the database.
/// </summary>
public sealed partial class SourceRefreshTests
{
    /// <summary>
    /// The row has the number of a closed window, and the source was corrected since: a person who asks for the newest values gets the new number.
    /// A row is asked for once in a refresh, not at all when it was read a moment ago (the time of the setting), and never when a person has typed
    /// the number. A source that had refused a window long ago is asked again too, instead of being named as failed without a question.
    /// </summary>
    [Theory]
    [InlineData(RowWindowValueStatus.Fetched, null, 60, 8, 1)]
    [InlineData(RowWindowValueStatus.SourceError, ErrorCodes.SourceUnavailable, 60, 8, 1)]
    [InlineData(RowWindowValueStatus.Fetched, null, 1, 5, 0)]
    [InlineData(RowWindowValueStatus.KeptManual, null, 60, 5, 0)]
    [Trait("AC", "AC-U")]
    [Trait("Card", "D43")]
    public async Task Closed_window_is_read_again_when_a_person_asks(RowWindowValueStatus before, string? code, int minutesAgo, int number, int reads)
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        var asked = DateTime.UtcNow;
        await RecordedAsync(db, w, before, code, asked.AddMinutes(-minutesAgo));
        await NumberOfFirstRowAsync(db, w);
        var source = new RowsSource(w.SourceName, refuses: false);
        using var app = StoppedHost(source);
        try
        {
            for (var step = 0; step < 2; step++)
            {
                var end = await StepAsync(app, w, asked);
                Assert.True(end is null, $"The refresh is not done: {end?.GetType().Name} {end?.Message}, windows read: {source.Windows}");
            }

            Assert.Equal([(decimal)number], await NumbersAsync(db, w));
            Assert.Equal(reads, source.Windows);
        }
        finally
        {
            await ForgetJobsAsync(db, w);
        }
    }

    /// <summary>
    /// The same table has a row with a closed window in another month of the document and in another document: a press reads neither of them.
    /// </summary>
    [Fact]
    [Trait("AC", "AC-2")]
    [Trait("Card", "D43")]
    public async Task Only_the_windows_of_the_document_and_the_month_of_the_press_are_read_again()
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        var old = DateTime.UtcNow.AddHours(-1);
        var february = await new TestDocumentBuilder(sql.ConnectionString).AddPeriodInstanceAsync(w.Doc, PeriodKey.Parse(202602));
        var neighbour = await AnotherRowsDocumentAsync(db, w);
        foreach (var period in await db.Periods.Where(p => p.ProjectId == w.Doc.ProjectId && p.State == PeriodState.Scheduled).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
        }

        await RecordedAsync(db, w, RowWindowValueStatus.Fetched, null, old);
        await NumberOfFirstRowAsync(db, w);
        await WindowRowAsync(db, w, new Place(february.PeriodKey, february.TableInstanceId, february.RowIds[0], "W1"), new DateTime(2026, 2, 10, 14, 0, 0), old);
        await WindowRowAsync(db, w, neighbour, new DateTime(2026, 1, 12, 14, 0, 0), old);
        var server = new PiServer();
        using var app = PiHost(server);
        try
        {
            Assert.Null(await StepAsync(app, w, DateTime.UtcNow));

            Assert.Equal([8m], await NumbersAsync(db, w));
            var question = Assert.Single(server.Recorded);
            Assert.InRange(question.From, new DateTime(2026, 1, 19, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc));
            Assert.InRange(question.To, new DateTime(2026, 1, 20, 9, 30, 0, DateTimeKind.Utc), new DateTime(2026, 1, 21, 9, 30, 0, DateTimeKind.Utc));
            long[] others = [february.TableInstanceId, neighbour.Instance];
            var untouched = await db.RowWindowValues.AsNoTracking().Where(v => others.Contains(v.TableInstanceId)).ToListAsync();
            Assert.Equal(2, untouched.Count);
            Assert.All(untouched, v => Assert.True(v.IsCurrent && v.RetrievedAt < old.AddMinutes(1)));
        }
        finally
        {
            await ForgetJobsAsync(db, w);
        }
    }

    /// <summary>
    /// The sheet with the row is approved, another one of the document is not: the source is asked, the approved number stays, and the new one is kept
    /// as a value that waits for the return of the sheet.
    /// </summary>
    [Fact]
    [Trait("AC", "AC-2")]
    [Trait("Card", "D43")]
    public async Task Number_of_an_approved_month_stays_and_gets_its_mark()
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        await RecordedAsync(db, w, RowWindowValueStatus.Fetched, null, DateTime.UtcNow.AddHours(-1));
        await NumberOfFirstRowAsync(db, w);
        var state = new ApprovalState(w.Doc.DocumentId, w.Doc.SheetDefId, PeriodKeyValue);
        state.Submit(1, DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        var source = new RowsSource(w.SourceName, refuses: false);
        using var app = StoppedHost(source);
        try
        {
            Assert.Null(await StepAsync(app, w, DateTime.UtcNow));

            Assert.Equal([5m], await NumbersAsync(db, w));
            Assert.Equal(1, source.Windows);
            var mark = Assert.Single(await db.WaitingCellValues.AsNoTracking().Where(v => v.TableInstanceId == w.Doc.TableInstanceId).ToListAsync());
            Assert.Equal((WaitingValueOrigin.RowWindow, "W1", w.ColumnId), (mark.Origin, mark.RowKey, mark.ColumnDefId));
            Assert.Equal(DocumentStatus.Approved, await db.ApprovalStates.AsNoTracking().Where(a => a.DocumentId == w.Doc.DocumentId).Select(a => a.Status).SingleAsync());
        }
        finally
        {
            await db.WaitingCellValues.Where(v => v.TableInstanceId == w.Doc.TableInstanceId).ExecuteDeleteAsync();
            await ForgetJobsAsync(db, w);
        }
    }

    /// <summary>
    /// One row or two hundred with windows all over the month: the same number of questions to the source and of commands to the database, whether
    /// the rows have a number of a closed window or were never read.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-P")]
    [Trait("Card", "D43")]
    public async Task Questions_and_commands_do_not_grow_with_the_rows(bool closed)
    {
        const int many = 200;
        var one = await MeasuredAsync(1, closed);
        var all = await MeasuredAsync(many, closed);
        output.WriteLine($"1 row: {one.Questions} questions, {one.Commands.Count} commands; {many} rows: {all.Questions} questions, {all.Commands.Count} commands");
        foreach (var more in all.Commands.CountBy(c => c).Where(c => c.Value > one.Commands.Count(o => o == c.Key)))
        {
            output.WriteLine($"{one.Commands.Count(o => o == more.Key)} -> {more.Value}: {more.Key}");
        }

        Assert.Equal((1, 1), (one.Questions, all.Questions));
        Assert.True(
            all.Commands.Count <= one.Commands.Count, $"Commands to the database: {one.Commands.Count} for 1 row, {all.Commands.Count} for {many} rows");
    }

    /// <summary>
    /// Many tags in one table: the source gets no more questions at once than the setting says, four when nothing is configured.
    /// </summary>
    [Theory]
    [InlineData(null, 4)]
    [InlineData("2", 2)]
    [InlineData("1", 1)]
    [Trait("AC", "AC-P")]
    [Trait("Card", "D43")]
    public async Task No_more_questions_at_once_than_the_setting_says(string? setting, int atOnce)
    {
        const int tags = 9;
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        await TagsAsync(db, w, tags);
        var server = new PiServer { Delay = TimeSpan.FromMilliseconds(300) };
        using var app = PiHost(server, setting);
        try
        {
            Assert.Null(await StepAsync(app, w, DateTime.UtcNow));

            Assert.Equal(tags, server.Recorded.Count);
            Assert.Equal(Enumerable.Repeat(8m, tags), await NumbersAsync(db, w));
            Assert.Equal(atOnce, server.MostAtOnce);
        }
        finally
        {
            await ForgetJobsAsync(db, w);
        }
    }

    /// <summary>
    /// Ten people press while the source is being asked for the closed window: all of them follow one refresh, and the source is asked once. A press a
    /// moment after the end uses the same answer.
    /// </summary>
    [Fact]
    [Trait("AC", "AC-P")]
    [Trait("Card", "D43")]
    public async Task Presses_for_one_document_and_month_join_into_one_reading_of_the_windows()
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        await RecordedAsync(db, w, RowWindowValueStatus.Fetched, null, DateTime.UtcNow.AddHours(-1));
        await NumberOfFirstRowAsync(db, w);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new RowsSource(w.SourceName, refuses: false) { BeforeWindow = _ => answer.Task };
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" },
            ExtraServices = services =>
            {
                services.RemoveAll<IExternalDataSource>();
                services.AddSingleton<IExternalDataSource>(source);
            },
        };
        using var editor = await SignInAsync(app, w.Approver);
        var first = await PostAsync(editor, w, HttpStatusCode.Accepted);
        await UntilAsync(async () => source.Windows > 0
            || !await db.JobProgresses.AsNoTracking().AnyAsync(j => j.DocumentId == w.Doc.DocumentId && (j.State == "Queued" || j.State == "Running")));
        Assert.True(source.Windows == 1, $"The refresh ended and has asked the source for {source.Windows} windows.");

        var presses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => PostAsync(editor, w, HttpStatusCode.Accepted)));
        Assert.All(presses, p => Assert.True(p.GetProperty("joined").GetBoolean()));
        Assert.All(presses, p => Assert.Equal(first.GetProperty("jobId").GetString(), p.GetProperty("jobId").GetString()));
        answer.SetResult();
        await EndedAsync(db, w);
        Assert.Equal([8m], await NumbersAsync(db, w));

        await PostAsync(editor, w, HttpStatusCode.Accepted);
        await EndedAsync(db, w);
        Assert.Equal(1, source.Windows);
    }

    // -- rows with closed windows -----------------------------------------

    /// <summary>Where a row is.</summary>
    private sealed record Place(PeriodKey Period, long Instance, long Row, string Key);

    private sealed record Cost(int Questions, List<string> Commands);

    private async Task<Cost> MeasuredAsync(int rows, bool closed)
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        var old = DateTime.UtcNow.AddHours(-1);
        if (closed)
        {
            await RecordedAsync(db, w, RowWindowValueStatus.Fetched, null, old);
            await NumberOfFirstRowAsync(db, w);
        }

        if (rows > 1)
        {
            var firstId = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", rows - 1, CancellationToken.None);
            for (var n = 1; n < rows; n++)
            {
                var place = new Place(w.Doc.PeriodKey, w.Doc.TableInstanceId, firstId + n - 1, string.Create(CultureInfo.InvariantCulture, $"R{n:000}"));
                db.TableRows.Add(new TableRow(place.Period, place.Row, place.Instance, RowKey.Create(place.Key), n + 1, DateTime.UtcNow));
                await WindowRowAsync(db, w, place, new DateTime(2026, 1, 2, 0, 0, 0).AddHours(3 * n), closed ? old : null, save: n == rows - 1);
            }
        }

        var server = new PiServer();
        var commands = new Commands();
        using var app = PiHost(server, commands: commands);
        try
        {
            // The first step of an application reads what it keeps afterwards; that has nothing to do with the rows.
            Assert.Null(await StepAsync(app, await WarmWorldAsync(), DateTime.UtcNow));
            server.Recorded.Clear();
            commands.Counts = true;

            Assert.Null(await StepAsync(app, w, DateTime.UtcNow));

            commands.Counts = false;
            var cost = new Cost(server.Recorded.Count, [.. commands.Texts]);
            Assert.Equal(Enumerable.Repeat(8m, rows), await NumbersAsync(db, w));
            Assert.Equal(rows, await db.RowWindowValues.CountAsync(v => v.TableInstanceId == w.Doc.TableInstanceId && v.IsCurrent && v.RetrievedAt > old.AddMinutes(1)));
            return cost;
        }
        finally
        {
            await ForgetJobsAsync(db, w);
        }
    }

    private async Task<World> WarmWorldAsync()
    {
        var w = await RowsWorldAsync(events: false);
        await using var db = Context();
        await RecordedAsync(db, w, RowWindowValueStatus.Fetched, null, DateTime.UtcNow.AddHours(-1));
        return w;
    }

    /// <summary>The cells of the window of half an hour, and when it was read the number 5 with its record.</summary>
    private static async Task WindowRowAsync(EcrDbContext db, World w, Place place, DateTime startLocal, DateTime? readAt, bool save = true)
    {
        var table = db.ColumnDefs.Local.Any(c => c.TableDefId == w.Doc.TableDefId)
            ? [.. db.ColumnDefs.Local.Where(c => c.TableDefId == w.Doc.TableDefId)]
            : await db.ColumnDefs.Where(c => c.TableDefId == w.Doc.TableDefId).ToListAsync();
        Cell("D_START", startLocal);
        Cell("D_END", startLocal.AddMinutes(30));
        if (readAt is { } at)
        {
            db.CellValues.Add(new CellValue(new CellAddress(place.Period, place.Row, w.ColumnId), w.Doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
            var map = db.RowWindowMaps.Local.SingleOrDefault(m => m.TargetColumnDefId == w.ColumnId)
                      ?? await db.RowWindowMaps.Include(m => m.Sources).SingleAsync(m => m.TargetColumnDefId == w.ColumnId);
            var from = DateTime.SpecifyKind(startLocal.AddHours(-5), DateTimeKind.Utc);
            var value = new RowWindowValue(
                place.Period.Value, place.Instance, place.Key, w.ColumnId, map.Id, w.SourceId, map.Sources.Single().SourceField, from, from.AddMinutes(30),
                map.Summary, map.TargetUnitId, at);
            value.Record(RowWindowValueStatus.Fetched, RowWindowComputedBy.Local, 18_000m, null, 5m, null, 1, 100m, null);
            db.RowWindowValues.Add(value);
        }

        if (save)
        {
            await db.SaveChangesAsync();
        }

        void Cell(string code, DateTime value) => db.CellValues.Add(new CellValue(
            new CellAddress(place.Period, place.Row, table.Single(c => c.Code == code).Id), w.Doc.TableDefId, new CellValueData { ValueDate = value }));
    }

    private static async Task NumberOfFirstRowAsync(EcrDbContext db, World w)
    {
        var row = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == PeriodKeyValue && r.TableInstanceId == w.Doc.TableInstanceId).Select(r => r.Id).SingleAsync();
        db.CellValues.Add(new CellValue(new CellAddress(w.Doc.PeriodKey, row, w.ColumnId), w.Doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
        await db.SaveChangesAsync();
    }

    /// <summary>Another document of the project with a row of its own in the same table.</summary>
    private async Task<Place> AnotherRowsDocumentAsync(EcrDbContext db, World w)
    {
        var template = await db.Documents.Where(d => d.Id == w.Doc.DocumentId).Select(d => d.TemplateId).SingleAsync();
        var document = new Document(w.Doc.ProjectId, $"DOC{Guid.NewGuid():N}"[..20], 1, DateTime.UtcNow, template);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(w.Doc.PeriodKey, instance, document.Id, w.Doc.TableDefId, DateTime.UtcNow));
        db.DocumentSheets.Add(new DocumentSheet(document.Id, w.Doc.SheetDefId));
        db.TableRows.Add(new TableRow(w.Doc.PeriodKey, row, instance, RowKey.Create("W1"), 1, DateTime.UtcNow));
        await db.SaveChangesAsync();
        return new Place(w.Doc.PeriodKey, instance, row, "W1");
    }

    /// <summary>Rows that were never read, each with a tag of its own, by the selector of the row.</summary>
    private async Task TagsAsync(EcrDbContext db, World w, int tags)
    {
        var selector = w.Doc.ColumnDefIds[0];
        await db.RowWindowMaps.Where(m => m.TargetColumnDefId == w.ColumnId).ExecuteUpdateAsync(m => m.SetProperty(x => x.SelectorColumnDefId, (int?)selector));
        var map = await db.RowWindowMaps.Include(m => m.Sources).SingleAsync(m => m.TargetColumnDefId == w.ColumnId);
        var unit = map.Sources.Single().SourceUnitId;
        var firstId = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", tags - 1, CancellationToken.None);
        for (var n = 1; n < tags; n++)
        {
            map.AddSource($"T{n}", w.SourceId, $"tag.{n}", unit);
            var place = new Place(w.Doc.PeriodKey, w.Doc.TableInstanceId, firstId + n - 1, $"R{n}");
            db.TableRows.Add(new TableRow(place.Period, place.Row, place.Instance, RowKey.Create(place.Key), n + 1, DateTime.UtcNow));
            db.CellValues.Add(new CellValue(new CellAddress(place.Period, place.Row, selector), w.Doc.TableDefId, new CellValueData { ValueString = $"T{n}" }));
            await WindowRowAsync(db, w, place, new DateTime(2026, 1, 20, 14, 0, 0), readAt: null);
        }
    }

    /// <summary>An application with the real reader of the PI Web API over a server of the test; nobody works on the queue.</summary>
    private EcrApiFactory PiHost(PiServer server, string? atOnce = null, Commands? commands = null)
    {
        var settings = new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" };
        if (atOnce is not null)
        {
            settings["Integration:SourceRefresh:MaxQuestionsAtOnce"] = atOnce;
        }

        return new EcrApiFactory(sql)
        {
            Settings = settings,
            ExtraServices = services =>
            {
                foreach (var loop in services.Where(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                             && (d.ImplementationType == typeof(JobWorker) || d.ImplementationType == typeof(RecalcOutboxService))).ToList())
                {
                    services.Remove(loop);
                }

                if (commands is not null)
                {
                    services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(commands));
                }

                var secrets = Substitute.For<ISecretProvider>();
                secrets.Find(Arg.Any<string>()).Returns(string.Empty);
                services.RemoveAll<IExternalDataSource>();
                services.AddScoped<IExternalDataSource>(sp => new PiWebApiDataSource(
                    new HttpClient(server, disposeHandler: false), sp.GetRequiredService<ICollectionStore>(), secrets));
            },
        };
    }

    /// <summary>The commands of one step: other services of the application are not in the flow of the test and do not count.</summary>
    private sealed class Commands : DbCommandInterceptor
    {
        private readonly AsyncLocal<bool> _counts = new();

        public bool Counts
        {
            get => _counts.Value;
            set => _counts.Value = value;
        }

        public System.Collections.Concurrent.ConcurrentQueue<string> Texts { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Add(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Add(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Add(command);
            return ValueTask.FromResult(result);
        }

        private void Add(DbCommand command)
        {
            if (!Counts)
            {
                return;
            }

            var text = command.CommandText.ReplaceLineEndings(" ");
            Texts.Enqueue(text[..Math.Min(text.Length, 160)]);
        }
    }

    /// <summary>A PI Web API with a point every hour, always 16: half an hour of it is 8.</summary>
    private sealed class PiServer : HttpMessageHandler
    {
        private int _now;
        private int _most;

        public TimeSpan Delay { get; init; }

        /// <summary>Questions for recorded points: the tag and the time range.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<(string Tag, DateTime From, DateTime To)> Recorded { get; } = new();

        public int MostAtOnce => Volatile.Read(ref _most);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _now);
            for (var most = Volatile.Read(ref _most); now > most && Interlocked.CompareExchange(ref _most, now, most) != most;)
            {
                most = Volatile.Read(ref _most);
            }

            try
            {
                await Task.Delay(Delay, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer(request.RequestUri!), Encoding.UTF8, "application/json") };
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }

        private string Answer(Uri uri)
        {
            var query = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            if (uri.AbsolutePath.EndsWith("/attributes", StringComparison.Ordinal))
            {
                return $$"""{"WebId":"{{query["path"]}}"}""";
            }

            var (from, to, most) = (Time("startTime"), Time("endTime"), int.Parse(query["maxCount"], CultureInfo.InvariantCulture));
            Recorded.Enqueue((uri.Segments[^2].TrimEnd('/'), from, to));
            var points = new List<string>();
            var first = new DateTime(from.Year, from.Month, from.Day, from.Hour, 0, 0, DateTimeKind.Utc);
            for (var at = first < from ? first.AddHours(1) : first; at < to && points.Count < most; at = at.AddHours(1))
            {
                points.Add($$"""{"Timestamp":"{{at:yyyy-MM-ddTHH:mm:ssZ}}","Value":16,"Good":true}""");
            }

            return $$"""{"Items":[{{string.Join(',', points)}}]}""";

            DateTime Time(string name) => DateTime.Parse(query[name], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        }
    }
}
