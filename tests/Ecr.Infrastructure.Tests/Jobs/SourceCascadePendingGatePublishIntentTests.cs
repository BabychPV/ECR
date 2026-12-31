using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Calculations;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-recalc-self-heal: a methodology publish leaves its recalculation in <c>itg.RecalcOutbox</c>, and the dispatcher makes the jobs
/// later. <see cref="SourceCascadePendingGate"/> holds the document-year from the commit of the publish on, not only from the job on.
/// </summary>
/// <remarks>
/// The outbox is shared by the collection: every test starts with an empty one and leaves an empty one.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class SourceCascadePendingGatePublishIntentTests(SqlServerFixture sql, ITestOutputHelper output) : IAsyncLifetime
{
    private const int Year = 2026;

    private const int March = 202603;

    /// <summary>Pages of the outbox one statement of the gate may read, whatever waits there and however long the history is.</summary>
    private const int OutboxReadsCeiling = 60;

    private static long _doc = 9_300_000_000L + (Environment.ProcessId % 100_000 * 1000L);

    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    private enum Intent
    {
        Waiting,
        Claimed,
        LeaseExpired,
        Dispatched,
    }

    public Task InitializeAsync() => ClearAsync();

    public Task DisposeAsync() => ClearAsync();

    /// <summary>The part of the document holds its whole year until it is dispatched, in both forms of the statement.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Part_of_the_document_holds_its_year_until_dispatched(bool graphWithEdges)
    {
        var doc = NextDocument();
        Task<CascadePendingReason> ReasonAsync(int period) => PlainReasonAsync(doc, period, graphWithEdges);
        Assert.Equal(CascadePendingReason.None, await ReasonAsync(March));

        var id = await InsertAsync(Part(doc, Year, March), Intent.Waiting);
        foreach (var state in new[] { Intent.Waiting, Intent.Claimed, Intent.LeaseExpired })
        {
            await SetAsync(id, state);
            foreach (var period in new[] { 202601, March, 202612 })
            {
                Assert.True(CascadePendingReason.SourceCascade == await ReasonAsync(period), $"{state}, {period}: not held");
            }

            Assert.True(CascadePendingReason.None == await ReasonAsync(202703), $"{state}: another year is held");
        }

        await SetAsync(id, Intent.Dispatched);
        Assert.Equal(CascadePendingReason.None, await ReasonAsync(March));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Parts_of_other_years_and_documents_do_not_hold(bool claimed)
    {
        var state = claimed ? Intent.Claimed : Intent.Waiting;
        var doc = NextDocument();
        await InsertAsync(Part(doc, Year + 1, 202703), state);
        await InsertAsync(Part(NextDocument(), Year, March), state);

        // Its number starts with the number of the document.
        await InsertAsync(Part((doc * 10) + 5, Year, March), state);
        Assert.Equal(CascadePendingReason.None, await PlainReasonAsync(doc, March, graphWithEdges: false));
        Assert.Equal(CascadePendingReason.None, await PlainReasonAsync(doc, March, graphWithEdges: true));

        await InsertAsync(Part(doc, Year, March), state);
        Assert.Equal(CascadePendingReason.SourceCascade, await PlainReasonAsync(doc, March, graphWithEdges: false));
        Assert.Equal(CascadePendingReason.SourceCascade, await PlainReasonAsync(doc, March, graphWithEdges: true));
    }

    /// <summary>A publish that is not split into parts yet holds exactly what its plan contains.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Publish_not_split_yet_holds_the_documents_of_its_plan()
    {
        var calculated = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        var never = await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March);
        await AddRunAsync(calculated);
        var fromJanuary = await PublishedAsync(new DateOnly(Year, 1, 1), calculated, never);
        var fromApril = await PublishedAsync(new DateOnly(Year, 4, 1), calculated);
        var unbound = await PublishedAsync(new DateOnly(Year, 1, 1));
        Task<CascadePendingReason> ReasonAsync(TestDocument doc, int period = March)
            => PlainReasonAsync(doc.DocumentId, period, graphWithEdges: false);

        // Not bound, or valid only after the calculated month: nothing of the document changes.
        await InsertAsync(unbound, Intent.Waiting);
        await InsertAsync(fromApril, Intent.Waiting);
        Assert.Equal(CascadePendingReason.None, await ReasonAsync(calculated));

        var id = await InsertAsync(fromJanuary, Intent.Waiting);
        foreach (var state in new[] { Intent.Waiting, Intent.Claimed, Intent.LeaseExpired })
        {
            await SetAsync(id, state);
            Assert.True(CascadePendingReason.PublishedMethodology == await ReasonAsync(calculated), $"{state}: not held");
            Assert.True(CascadePendingReason.PublishedMethodology == await ReasonAsync(calculated, 202601), $"{state}: the year is not held");
            Assert.True(CascadePendingReason.None == await ReasonAsync(calculated, 202703), $"{state}: another year is held");
            Assert.True(CascadePendingReason.None == await ReasonAsync(never), $"{state}: a never calculated document is held");
        }

        await SetAsync(id, Intent.Dispatched);
        Assert.Equal(CascadePendingReason.None, await ReasonAsync(calculated));
    }

    /// <summary>A consumer waits for the publish that is going to change its real source document, as it waits for the job of that document.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Consumer_waits_for_the_publish_of_its_source_document()
    {
        var w = await ArrangeConsumerAsync();
        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Consumer));

        // Another year of the source and another document: nothing to wait for.
        await InsertAsync(Part(w.Source.DocumentId, Year + 1, 202703), Intent.Waiting);
        await InsertAsync(Part(NextDocument(), Year, March), Intent.Claimed);
        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Consumer));

        var id = await InsertAsync(Part(w.Source.DocumentId, Year, March), Intent.Waiting);
        foreach (var state in new[] { Intent.Waiting, Intent.Claimed, Intent.LeaseExpired })
        {
            await SetAsync(id, state);
            Assert.True(CascadePendingReason.SourceCascade == await ConsumerReasonAsync(w, w.Consumer), $"{state}: not held");
            Assert.True(CascadePendingReason.None == await ConsumerReasonAsync(w, w.Other), $"{state}: a document that reads no source is held");
        }

        await SetAsync(id, Intent.Dispatched);
        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Consumer));

        // The same for a publish that is not split yet.
        await AddRunAsync(w.Source);
        await InsertAsync(await PublishedAsync(new DateOnly(Year, 1, 1)), Intent.Waiting);
        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Consumer));
        await InsertAsync(await PublishedAsync(new DateOnly(Year, 1, 1), w.Source), Intent.Waiting);
        Assert.Equal(CascadePendingReason.PublishedMethodology, await ConsumerReasonAsync(w, w.Consumer));
        Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, w.Other));
    }

    /// <summary>One command while nothing waits; the parts of others cost a second one only for a document that has sources.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Gate_is_one_command_unless_a_source_may_be_waiting()
    {
        var w = await ArrangeConsumerAsync();
        async Task<int> CommandsAsync(TestDocument document)
        {
            var recorder = new Recorder();
            Assert.Equal(CascadePendingReason.None, await ConsumerReasonAsync(w, document, recorder));
            return recorder.Commands.Count;
        }

        Assert.Equal((1, 1), (await CommandsAsync(w.Consumer), await CommandsAsync(w.Other)));

        await InsertAsync(Part(NextDocument(), Year, March), Intent.Waiting);
        Assert.Equal((2, 1), (await CommandsAsync(w.Consumer), await CommandsAsync(w.Other)));
    }

    /// <summary>The cost depends neither on the waiting parts of other documents nor on the history of the dispatched ones.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-P")]
    public async Task Reads_do_not_grow_with_the_parts_of_other_documents()
    {
        var w = await ArrangeConsumerAsync();
        async Task<IReadOnlyList<int>> ReadsAsync(CascadePendingReason expected)
        {
            var recorder = new Recorder();
            Assert.Equal(expected, await ConsumerReasonAsync(w, w.Consumer, recorder));
            var reads = new List<int>();
            foreach (var command in recorder.Commands)
            {
                reads.Add(await OutboxReadsAsync(command));
            }

            return reads;
        }

        // The indexes keep the depth an earlier test gave them, one page more for each of the seeks: the limit is for what this test puts in.
        await ExecuteAsync(sql.ConnectionString, "ALTER INDEX ALL ON itg.RecalcOutbox REBUILD;");
        await InsertManyAsync(10, dispatched: false);
        var few = await ReadsAsync(CascadePendingReason.None);
        await ClearAsync();
        await InsertManyAsync(2_000, dispatched: false);
        await InsertManyAsync(5_000, dispatched: true);
        var many = await ReadsAsync(CascadePendingReason.None);

        var text = $"10 parts: {string.Join('+', few)} pages, 2,000 parts and 5,000 dispatched: {string.Join('+', many)}";
        output.WriteLine(text);
        Assert.True(few.Count == 2 && many.Count == 2, text);
        Assert.True(few.All(r => r > 0), text);
        Assert.True(many.All(r => r <= OutboxReadsCeiling), text);

        // Control: among the thousands the part of the source is found.
        await InsertAsync(Part(w.Source.DocumentId, Year, March), Intent.Waiting);
        var held = await ReadsAsync(CascadePendingReason.SourceCascade);
        output.WriteLine($"held by the part of its source: {string.Join('+', held)} pages");
        Assert.All(held, r => Assert.True(r <= OutboxReadsCeiling, $"{r} pages"));
    }

    /// <summary>
    /// The installations have a SQL collation: there an <c>nvarchar</c> kind converts the column, and a forced seek is refused (error 8622).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Part_holds_on_a_database_with_a_sql_collation()
    {
        var target = new SqlConnectionStringBuilder(sql.ConnectionString) { Pooling = false };
        var master = new SqlConnectionStringBuilder(target.ConnectionString) { InitialCatalog = "master" }.ConnectionString;
        var name = $"EcrGateCollation_{Guid.NewGuid():N}"[..40];
        target.InitialCatalog = name;
        await ExecuteAsync(master, $"CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE SQL_Latin1_General_CP1_CI_AS;");
        try
        {
            await using var db = Context(target.ConnectionString);

            // The tables of the statement with their indexes (and the sequence of the queue) as the model has them; of the document
            // the statement reads only its project, of a run only what says whether the whole month was calculated.
            await ExecuteAsync(target.ConnectionString, "CREATE SCHEMA itg;");
            await ExecuteAsync(target.ConnectionString, "CREATE SCHEMA doc;");
            await ExecuteAsync(target.ConnectionString, "CREATE TABLE doc.Document (Id bigint NOT NULL PRIMARY KEY, ProjectId int NOT NULL);");
            await ExecuteAsync(target.ConnectionString, "CREATE SCHEMA calc;");
            await ExecuteAsync(target.ConnectionString, """
                CREATE TABLE calc.CalculationRun (
                    ProjectId int NOT NULL, PeriodKey int NOT NULL, DocumentId bigint NULL, Status nvarchar(32) NOT NULL,
                    StartedAt datetime2(3) NOT NULL, FullAsOfUtc datetime2(3) NULL, ModulesProfileJson nvarchar(max) NULL);
                """);
            foreach (var batch in SqlBatches.Split(db.Database.GenerateCreateScript())
                         .Where(b => b.Contains("[itg].[RecalcOutbox]", StringComparison.Ordinal)
                                     || b.Contains("[itg].[PendingDelayedJob]", StringComparison.Ordinal)
                                     || b.Contains("[itg].[JobProgress", StringComparison.Ordinal)))
            {
                await ExecuteAsync(target.ConnectionString, batch);
            }

            var doc = NextDocument();
            var gate = new SourceCascadePendingGate(db);
            Assert.Equal(CascadePendingReason.None, await gate.GetPendingReasonAsync(doc, March, CancellationToken.None));

            var id = await InsertAsync(Part(doc, Year, March), Intent.Waiting, target.ConnectionString);
            Assert.Equal(CascadePendingReason.SourceCascade, await gate.GetPendingReasonAsync(doc, March, CancellationToken.None));
            await SetAsync(id, Intent.Claimed, target.ConnectionString);
            Assert.Equal(CascadePendingReason.SourceCascade, await gate.GetPendingReasonAsync(doc, March, CancellationToken.None));

            await ExecuteAsync(target.ConnectionString, "DELETE FROM itg.RecalcOutbox; INSERT INTO doc.Document (Id, ProjectId) VALUES (7, 70);");
            Assert.Equal(CascadePendingReason.None, await gate.GetPendingReasonAsync(7, March, CancellationToken.None));
            await InsertAsync(ProjectIntent("rows", 70, 7, March), Intent.Waiting, target.ConnectionString);
            Assert.Equal(CascadePendingReason.OwnRecalculation, await gate.GetPendingReasonAsync(7, March, CancellationToken.None));

            await ExecuteAsync(target.ConnectionString, "DELETE FROM itg.RecalcOutbox;");
            await InsertAsync(ProjectIntent("opened", 70, 7, March), Intent.Waiting, target.ConnectionString);
            Assert.Equal(CascadePendingReason.OwnRecalculation, await gate.GetPendingReasonAsync(7, March, CancellationToken.None));
            await ExecuteAsync(target.ConnectionString, FormattableString.Invariant($"""
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FullAsOfUtc)
                SELECT 70, m.PeriodKey, 7, N'Current', stored.Later, stored.Later
                  FROM (VALUES ({March}), ({March + 1})) AS m (PeriodKey)
                 CROSS JOIN (SELECT DATEADD(MINUTE, 1, CreatedAt) AS Later FROM itg.RecalcOutbox) AS stored;
                """));
            Assert.Equal(CascadePendingReason.None, await gate.GetPendingReasonAsync(7, March, CancellationToken.None));
        }
        finally
        {
            await ExecuteAsync(master, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];");
        }
    }

    private static long NextDocument() => Interlocked.Increment(ref _doc);

    private static RecalcIntent Part(long documentId, int year, params int[] periodKeys)
        => RecalcIntents.ForMethodologyDocument(new PublishRecalculationPart(documentId, year, periodKeys));

    private static EcrDbContext Context(string connectionString, params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).AddInterceptors(interceptors).Options);

    /// <summary>A document without sources; with edges in the graph the gate sends the longer form of its statement.</summary>
    private async Task<CascadePendingReason> PlainReasonAsync(long documentId, int periodKey, bool graphWithEdges)
    {
        await using var db = Context(sql.ConnectionString);
        var gate = graphWithEdges
            ? new SourceCascadePendingGate(db, gateCache: null, Graph(-1, -2)) { AutoBindingsProbe = _ => Edges(1) }
            : new SourceCascadePendingGate(db);
        return await gate.GetPendingReasonAsync(documentId, periodKey, CancellationToken.None);
    }

    private static IDependencyGraphProvider Graph(int sourceTemplateId, int consumerTemplateId)
    {
        var graph = Substitute.For<IDependencyGraphProvider>();
        graph.GetAsync(Arg.Any<CancellationToken>()).Returns(new DependencyGraphSnapshot(
            "publish-intents", [], [],
            [new TemplateDependency(sourceTemplateId, consumerTemplateId, new PeriodScope(PeriodScopeKind.Year, 0), true, false)],
            [], [], []));
        return graph;
    }

    private static Task<IReadOnlyCollection<int>> Edges(int edgeKey) => Task.FromResult<IReadOnlyCollection<int>>([edgeKey]);

    private sealed record ConsumerWorld(TestDocument Consumer, TestDocument Other, TestDocument Source);

    private async Task<ConsumerWorld> ArrangeConsumerAsync()
        => new(
            await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March),
            await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March),
            await _builder.BuildAsync(columnCount: 2, rowCount: 1, periodKey: March));

    /// <summary>The gate in a graph where the template of <c>Consumer</c> reads the template of <c>Source</c>.</summary>
    private async Task<CascadePendingReason> ConsumerReasonAsync(ConsumerWorld w, TestDocument document, params IInterceptor[] interceptors)
    {
        await using var db = Context(sql.ConnectionString, interceptors);
        var edge = -w.Source.TemplateId;
        var gate = new SourceCascadePendingGate(db, gateCache: null, Graph(w.Source.TemplateId, w.Consumer.TemplateId))
        {
            AutoBindingsProbe = _ => Edges(edge),
            ChosenSourcesProbe = (_, _) => Task.FromResult<IReadOnlyDictionary<(int Edge, int Year), long>>(
                new Dictionary<(int Edge, int Year), long> { [(edge, Year)] = w.Source.DocumentId }),
        };
        return await gate.GetPendingReasonAsync(document.DocumentId, March, CancellationToken.None);
    }

    private async Task AddRunAsync(TestDocument document)
    {
        await using var db = _builder.CreateContext();
        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, DateTime.UtcNow, document.DocumentId);
        run.Complete("Succeeded", run.StartedAt.AddSeconds(5), null, null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
    }

    /// <summary>A new methodology with one published version, bound to the documents; returns the intent of its publish.</summary>
    private async Task<RecalcIntent> PublishedAsync(DateOnly effectiveFrom, params TestDocument[] bound)
    {
        await using var db = _builder.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create($"PI_{Guid.NewGuid():N}"[..12]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Publish intents" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, DateTime.UtcNow);
        version.Publish(1, "synthetic", effectiveFrom, testsPassed: true, DateTime.UtcNow);
        db.MethodologyVersions.Add(version);
        db.CalculationBindings.AddRange(
            bound.Select(d => new CalculationBinding(d.TableDefId, d.ColumnDefIds[1], methodology.Id, "Y", "{}")));
        await db.SaveChangesAsync();
        return RecalcIntents.ForMethodologyPublish(methodology.Id, version.Id);
    }

    private async Task<long> InsertAsync(RecalcIntent intent, Intent state, string? connectionString = null)
    {
        await using var db = Context(connectionString ?? sql.ConnectionString);
        var ids = await db.Database.SqlQuery<long>($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
            OUTPUT inserted.Id AS Value
            VALUES ({intent.Kind}, {intent.DedupKey}, {intent.PayloadJson}, SYSUTCDATETIME(), SYSUTCDATETIME(), 0)
            """).ToListAsync();
        await SetAsync(ids.Single(), state, connectionString);
        return ids.Single();
    }

    private async Task SetAsync(long id, Intent state, string? connectionString = null)
    {
        DateTime? claimedUntil = state switch
        {
            Intent.Claimed => DateTime.UtcNow.AddMinutes(2),
            Intent.LeaseExpired => DateTime.UtcNow.AddMinutes(-2),
            _ => null,
        };
        DateTime? dispatchedAt = state == Intent.Dispatched ? DateTime.UtcNow : null;
        await using var db = Context(connectionString ?? sql.ConnectionString);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE itg.RecalcOutbox SET ClaimedUntil = {claimedUntil}, DispatchedAt = {dispatchedAt} WHERE Id = {id}"));
    }

    /// <summary>Parts of documents nobody asks about.</summary>
    private async Task InsertManyAsync(int count, bool dispatched)
    {
        var first = Interlocked.Add(ref _doc, count) - count;
        DateTime? dispatchedAt = dispatched ? DateTime.UtcNow : null;
        await using var db = Context(sql.ConnectionString);
        Assert.Equal(count, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, DispatchedAt)
            SELECT {RecalcIntents.MethodologyDocument}, CONCAT(N'doc', {first} + n.N, N':202601,202602,202603'), REPLICATE(N'x', 150),
                   SYSUTCDATETIME(), SYSUTCDATETIME(), 0, {dispatchedAt}
            FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N
                  FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
            """));
    }

    /// <summary>The bindings of <see cref="PublishedAsync"/> go too: how many are left changes the plan of the statement a later test measures.</summary>
    private async Task ClearAsync() => await ExecuteAsync(
        sql.ConnectionString,
        """
        DELETE FROM itg.RecalcOutbox;
        DELETE b FROM cfg.CalculationBinding AS b JOIN calc.Methodology AS m ON m.Id = b.MethodologyId WHERE m.Code LIKE N'PI[_]%';
        """);

    private static async Task ExecuteAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Sends a recorded command again and returns the pages it read from the outbox.</summary>
    private async Task<int> OutboxReadsAsync(Recorded recorded)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SET STATISTICS IO ON;\n{recorded.Text};\nSET STATISTICS IO OFF;";
        foreach (var (name, type, size, value) in recorded.Parameters)
        {
            command.Parameters.Add(name, type, size).Value = value;
        }

        // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
        await command.ExecuteNonQueryAsync();
        return messages
            .SelectMany(m => OutboxReads().Matches(m))
            .Sum(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
    }

    [GeneratedRegex(@"Table 'RecalcOutbox'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OutboxReads();

    private sealed record Recorded(string Text, IReadOnlyList<(string Name, SqlDbType Type, int Size, object Value)> Parameters);

    /// <summary>Records the statements the gate sends.</summary>
    private sealed class Recorder : DbCommandInterceptor
    {
        public List<Recorded> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(new Recorded(
                command.CommandText,
                [.. command.Parameters.Cast<SqlParameter>().Select(p => (p.ParameterName, p.SqlDbType, p.Size, p.Value ?? DBNull.Value))]));
            return ValueTask.FromResult(result);
        }
    }
}
