using System.Globalization;
using System.Xml.Linq;
using Ecr.Application.Calculations;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Every queued job that will recalculate documents holds them, and only them: a job after a change of a registry and a recalculation of a
/// whole project too, whatever their keys look like.
/// </summary>
public sealed partial class SourceCascadePendingGateUpstreamTests
{
    /// <summary>"Recalculate affected": the documents named in the payload and their consumers.</summary>
    [Theory]
    [InlineData("Queued")]
    [InlineData("Running")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    public async Task Registry_job_holds_the_documents_it_names_and_their_consumers(string state)
    {
        var w = await ArrangeAsync();
        Assert.Equal((CascadePendingReason.OwnRecalculation, CascadePendingReason.SourceCascade, CascadePendingReason.None), await HeldAsync(w.Source.DocumentId));
        Assert.Equal(NobodyHeld, await HeldAsync(w.Source.DocumentId + 5_000_000));

        async Task<(CascadePendingReason, CascadePendingReason, CascadePendingReason)> HeldAsync(long named)
            => await WhileAsync(
                w, RegistryImpactRecalculationTarget.Of(900_001, [named]), state,
                new RegistryImpactRecalculationRequest(900_001, [named, named + 9_000_000], "changed"));
    }

    /// <summary>
    /// A change for a year names no documents (gas composition): held are the documents the job itself will find, in that year only.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    public async Task Registry_job_of_a_year_holds_the_documents_that_read_the_registry()
    {
        var w = await ArrangeAsync();
        var registry = await ReadRegistryAsync(w.Source);
        var (read, unread) = ((await RegistryAsync()).Id, 900_002);
        var held = (CascadePendingReason.OwnRecalculation, CascadePendingReason.SourceCascade, CascadePendingReason.None);

        Assert.Equal(held, await HeldAsync([registry], w.Year));
        Assert.Equal(held, await HeldAsync([unread, registry], w.Year));
        Assert.Equal(NobodyHeld, await HeldAsync([registry], w.Year + 1));
        Assert.Equal(NobodyHeld, await HeldAsync([read], w.Year));

        // A damaged payload: the target still names the registry.
        Assert.Equal(held, await WhileAsync(w, RegistryImpactRecalculationTarget.ForYear([registry], w.Year), "Queued", payload: null, raw: "not json"));

        async Task<(CascadePendingReason, CascadePendingReason, CascadePendingReason)> HeldAsync(int[] registries, int year)
            => await WhileAsync(
                w, RegistryImpactRecalculationTarget.ForYear(registries, year), "Queued",
                new RegistryImpactRecalculationRequest(registries[0], [], "changed", year, AlsoRegistryDefIds: registries.Length > 1 ? registries[1..] : null));
    }

    /// <summary>Every recalculation of a whole project, of a month or of the year, and not the one of a project with a common number prefix.</summary>
    [Theory]
    [InlineData("month")]
    [InlineData("year")]
    [InlineData("migration")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    public async Task Recalculation_of_a_project_holds_its_documents_and_their_consumers(string what)
    {
        var w = await ArrangeAsync();
        var month = w.Source.PeriodKey.Value;
        var held = (CascadePendingReason.OwnRecalculation, CascadePendingReason.SourceCascade, CascadePendingReason.None);

        Assert.Equal(held, await HeldAsync(w.Source.ProjectId, month));
        Assert.Equal(NobodyHeld, await HeldAsync((w.Source.ProjectId * 10) + 2, month));
        if (what == "month")
        {
            Assert.Equal(NobodyHeld, await HeldAsync(w.Source.ProjectId, month + 100));
        }

        // Nobody can read it, and it never runs: it holds its project for five minutes.
        Assert.Equal(held, await WhileAsync(w, TargetOf(w.Source.ProjectId, month), "Queued", payload: null, raw: "not json"));
        Assert.Equal(NobodyHeld, await WhileAsync(w, TargetOf(w.Source.ProjectId, month), "Queued", payload: null, raw: "not json", minutesAgo: 6));

        string TargetOf(int project, int period) => what switch
        {
            "month" => RunCalculationHandler.ProjectTargetOf(project, period),
            "year" => RunCalculationHandler.ProjectTargetOf(project, null),
            _ => MigrationRecalculation.TargetOf(project),
        };

        async Task<(CascadePendingReason, CascadePendingReason, CascadePendingReason)> HeldAsync(int project, int period)
            => await WhileAsync(
                w, TargetOf(project, period), "Queued", new { projectId = project, periodKey = what == "month" ? period : (int?)null },
                job: typeof(IRecalculationJob));
    }

    /// <summary>
    /// The price of the question does not depend on the live jobs of other documents: same number of commands, and pages that grow only with
    /// the depth of the indexes.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    [Trait("AC", "AC-P")]
    public async Task Price_does_not_grow_with_the_live_jobs_of_others()
    {
        var w = await ArrangeAsync();
        var mark = $"allj-{Guid.NewGuid():N}"[..20];
        try
        {
            await PriceAsync(w.Consumer);
            var few = await PriceAsync(w.Consumer);
            await using (var db = Context())
            {
                await db.Database.ExecuteSqlAsync($$"""
                    INSERT INTO itg.JobProgress
                        (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, DocumentId, Lane, AvailableAt, TargetKey, Payload)
                    SELECT CONCAT({{mark}}, n.N), {{JobListKinds.RecalculationJobCode}}, 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(),
                           SYSUTCDATETIME(), 8000000000 + n.N, 'default', '2099-01-01',
                           CONCAT(N'IRecalculationJob~doc', 8000000000 + n.N, N'-p202603-auto'), N'{"periodKey":202603}'
                      FROM (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n;
                    UPDATE STATISTICS itg.JobProgress;
                    """);
            }

            var many = await PriceAsync(w.Consumer);

            Assert.True(few.Commands == many.Commands && many.Pages <= few.Pages + 60, $"alone {few}, with 3,000 live jobs of others {many}");
        }
        finally
        {
            await using var db = Context();
            await db.JobProgresses.Where(j => j.JobId.StartsWith(mark)).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// A project of 200 documents: the job of the project holds them all; once every document has a job of its own, each is held by that one
    /// alone and is free when it ends, however many of the others still wait. The question costs the same with them and without them.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    [Trait("AC", "AC-5")]
    public async Task Two_hundred_documents_of_a_project_are_released_one_by_one()
    {
        const int documents = 200;
        var w = await ArrangeAsync();
        var (project, month) = (w.Source.ProjectId, w.Source.PeriodKey);
        await using var db = Context();
        db.Documents.AddRange(Enumerable.Range(1, documents - 1).Select(i => new Document(project, $"GATE{project}_{i}", 1, DateTime.UtcNow)));
        await db.SaveChangesAsync();
        var ids = await db.Documents.Where(d => d.ProjectId == project).Select(d => d.Id).Order().ToListAsync();
        Assert.Equal(documents, ids.Count);
        Assert.Equal(documents, await FreeAsync(ids));
        await PriceAsync(w.Source);
        var plans = new List<string>();
        var alone = await PriceAsync(w.Source, plans);

        var shared = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(RunCalculationHandler.ProjectTargetOf(project, null));
        var own = ids.ToDictionary(id => id, id => DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(CalculationTrigger.AutoTargetOf(id, month)));
        try
        {
            await InsertAsync(shared, "Running", documentId: null, "{}");
            Assert.Equal(0, await FreeAsync(ids));

            foreach (var id in ids)
            {
                await InsertAsync(own[id], "Queued", id, $$"""{"projectId":{{project}},"documentId":{{id}},"periodKey":{{month.Value}}}""");
            }

            await SetStateAsync(shared, "Succeeded");
            Assert.Equal(0, await FreeAsync(ids));

            // The first document is free at once, and so is every next one: none waits for the last.
            var done = 0;
            foreach (var portion in new[] { 1, 99, 99, 1 })
            {
                foreach (var id in ids.Skip(done).Take(portion))
                {
                    await SetStateAsync(own[id], "Succeeded");
                }

                done += portion;
                Assert.Equal(done, await FreeAsync(ids.Take(done)));
                Assert.Equal(0, await FreeAsync(ids.Skip(done)));
                if (done == 1)
                {
                    var among = await PriceAsync(w.Source with { DocumentId = ids[0] }, plans);
                    await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS itg.JobProgress WITH FULLSCAN; UPDATE STATISTICS doc.Document;");
                    var fresh = await PriceAsync(w.Source with { DocumentId = ids[0] }, plans);
                    foreach (var id in ids)
                    {
                        await SetStateAsync(own[id], "Succeeded");
                    }

                    await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS itg.JobProgress WITH FULLSCAN; UPDATE STATISTICS doc.Document;");
                    var aloneFresh = await PriceAsync(w.Source with { DocumentId = ids[0] }, plans);
                    Assert.Fail($"alone {alone}, among {among}, with fresh statistics {fresh}, alone with fresh statistics {aloneFresh}\n{string.Join("\n---\n", plans)}");
                    Assert.True(
                        alone.Commands == among.Commands && among.Pages <= alone.Pages + 60,
                        $"nobody waits {alone}, 199 documents of the project wait {among}");
                }
            }
        }
        finally
        {
            await db.JobProgresses.Where(j => j.TargetKey == shared).ExecuteDeleteAsync();
            await db.JobProgresses.Where(j => j.DocumentId != null && ids.Contains(j.DocumentId.Value)).ExecuteDeleteAsync();
        }

        async Task<int> FreeAsync(IEnumerable<long> asked)
        {
            var free = 0;
            foreach (var id in asked)
            {
                free += await ReasonAsync(w, w.Source with { DocumentId = id }) == CascadePendingReason.None ? 1 : 0;
            }

            return free;
        }
    }

    /// <summary>
    /// The refusal says which job of many documents holds the month and how far it is; once the document has a job of its own, that one is
    /// shown on its page and not repeated here.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    public async Task Shared_job_is_named_with_its_place_in_the_queue()
    {
        var w = await ArrangeAsync();
        var lane = $"l{Guid.NewGuid():N}"[..12];
        var target = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(RunCalculationHandler.ProjectTargetOf(w.Source.ProjectId, null));
        await InsertAsync(target, "Queued", documentId: null, "{}");
        await using var db = Context();
        var document = w.Source.DocumentId;
        try
        {
            await db.Database.ExecuteSqlAsync($$"""
                UPDATE itg.JobProgress SET Lane = {{lane}}, AvailableAt = SYSUTCDATETIME(), CreatedAt = DATEADD(second, -190, SYSUTCDATETIME()), [Percent] = 0
                 WHERE TargetKey = {{target}} AND [State] = 'Queued';
                INSERT INTO itg.JobProgress
                    (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, Lane, AvailableAt)
                SELECT CONCAT({{lane}}, n.N), N'Ecr.Test.Ahead', 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), {{lane}},
                       DATEADD(minute, -5, SYSUTCDATETIME())
                  FROM (VALUES (1), (2)) AS n(N);
                """);
            Assert.Equal(new SharedJobHold(false, 0, 2, 3), await SharedAsync());

            var own = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(CalculationTrigger.AutoTargetOf(document, w.Source.PeriodKey));
            await InsertAsync(own, "Queued", document, "{}");
            Assert.Null(await SharedAsync());
            await SetStateAsync(own, "Succeeded");
        }
        finally
        {
            await SetStateAsync(target, "Succeeded");
            await db.JobProgresses.Where(j => j.JobId.StartsWith(lane)).ExecuteDeleteAsync();
        }

        async Task<SharedJobHold?> SharedAsync()
        {
            await using var context = Context();
            var gate = new SourceCascadePendingGate(context);
            Assert.Equal(CascadePendingReason.OwnRecalculation, await gate.GetPendingReasonAsync(document, w.Source.PeriodKey.Value, CancellationToken.None));
            return await gate.GetSharedJobAsync(document, w.Source.PeriodKey.Value, CancellationToken.None);
        }
    }

    private static (CascadePendingReason, CascadePendingReason, CascadePendingReason) NobodyHeld
        => (CascadePendingReason.None, CascadePendingReason.None, CascadePendingReason.None);

    /// <summary>What holds the source, its consumer and a document that reads no source while the job lives.</summary>
    private async Task<(CascadePendingReason Source, CascadePendingReason Consumer, CascadePendingReason Other)> WhileAsync(
        World w, string target, string state, object? payload, string? raw = null, int minutesAgo = 0, Type? job = null,
        Ecr.Domain.Abstractions.IClock? clock = null)
    {
        var project = target.StartsWith("project", StringComparison.Ordinal) || job == typeof(IRecalculationJob);
        var key = project
            ? DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(target)
            : DbBackgroundJobScheduler.TargetKeyOf<IRegistryImpactRecalculationJob>(target);
        await InsertAsync(key, state, documentId: null, raw ?? System.Text.Json.JsonSerializer.Serialize(payload, System.Text.Json.JsonSerializerOptions.Web));
        await using var db = Context();
        try
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE itg.JobProgress SET CreatedAt = DATEADD(minute, -{minutesAgo}, SYSUTCDATETIME()) WHERE TargetKey = {key} AND [State] = {state}");
            return (await ReasonAsync(w, w.Source, clock: clock), await ReasonAsync(w, w.Consumer, clock: clock), await ReasonAsync(w, w.Other, clock: clock));
        }
        finally
        {
            await SetStateAsync(key, "Succeeded");
        }
    }

    /// <summary>Pages and commands of the question with the queue in the database.</summary>
    private async Task<(int Commands, long Pages)> PriceAsync(TestDocument document, List<string>? plans = null)
    {
        var counter = new CommandCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await db.Database.OpenConnectionAsync();
        var graph = Substitute.For<IDependencyGraphProvider>();
        graph.GetAsync(Arg.Any<CancellationToken>()).Returns(new Ecr.Application.DocumentDependencies.DependencyGraphSnapshot(
            "price", [], [],
            [new Ecr.Application.DocumentDependencies.TemplateDependency(document.TemplateId + 7_000_000, document.TemplateId, new Ecr.Expressions.Binding.PeriodScope(Ecr.Expressions.Binding.PeriodScopeKind.Year, 0), true, false)],
            [], [], []));
        var scheduler = Substitute.For<IBackgroundJobScheduler>();
        scheduler.EnlistsInCallerTransaction.Returns(true);
        var gate = new SourceCascadePendingGate(db, gateCache: null, graph, scheduler: scheduler)
        {
            AutoBindingsProbe = _ => Task.FromResult<IReadOnlyCollection<int>>([-(document.TemplateId + 7_000_000)]),
        };
        var (pages, commands) = (long.MaxValue, 0);
        for (var i = 0; i < 3; i++)
        {
            // The least of three: a compilation that falls into one of them reads pages of its own.
            var before = await SessionAsync();
            counter.Count = 0;
            counter.Seen.Clear();
            Assert.Equal(CascadePendingReason.None, await gate.GetPendingReasonAsync(document.DocumentId, document.PeriodKey.Value, CancellationToken.None));
            commands = counter.Count;
            pages = Math.Min(pages, await SessionAsync() - before);
        }

        if (plans is not null)
        {
            plans.Add(await ReadsByPlaceAsync([.. counter.Seen.Take(commands)]));
        }

        return (commands, pages);

        Task<long> SessionAsync() => db.Database
            .SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }

    /// <summary>Pages by command and by index, from the actual plans of the same statements with the same parameters.</summary>
    private async Task<string> ReadsByPlaceAsync(IReadOnlyList<(string Text, SqlParameter[] Parameters)> commands)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using (var on = new SqlCommand("SET STATISTICS XML ON", connection))
        {
            await on.ExecuteNonQueryAsync();
        }

        var lines = new List<string>();
        foreach (var (text, parameters) in commands)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = text;
            command.Parameters.AddRange(parameters);
            await using var reader = await command.ExecuteReaderAsync();
            do
            {
                var plan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal);
                while (await reader.ReadAsync())
                {
                    if (plan)
                    {
                        lines.Add($"command {text.Length} characters: {text.Trim()[..Math.Min(60, text.Trim().Length)].ReplaceLineEndings(" ")}");
                        lines.AddRange(PlacesOf(XDocument.Parse(reader.GetString(0))));
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        return string.Join("\n", lines);
    }

    private static IEnumerable<string> PlacesOf(XDocument plan)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        return plan.Descendants(ns + "RelOp")
            .Select(op => (
                Op: op,
                Object: op.Elements().Elements(ns + "Object").FirstOrDefault(),
                Threads: op.Elements(ns + "RunTimeInformation").Elements().ToList()))
            .Where(x => x.Object is not null)
            .Select(x => (
                Reads: SumOf(x.Threads, "ActualLogicalReads"),
                Text: $"{(string?)x.Op.Attribute("PhysicalOp")} {(string?)x.Object!.Attribute("Table")}{(string?)x.Object.Attribute("Index")} "
                      + $"as {(string?)x.Object.Attribute("Alias")}: executions {SumOf(x.Threads, "ActualExecutions")}, rows {SumOf(x.Threads, "ActualRows")}, "
                      + $"read {SumOf(x.Threads, "ActualRowsRead")}, expected {(string?)x.Op.Attribute("EstimateRows")}"))
            .Where(x => x.Reads > 5)
            .OrderByDescending(x => x.Reads)
            .Select(x => $"  {x.Reads} pages, {x.Text}");
    }

    private static long SumOf(IEnumerable<XElement> threads, string name) => threads.Sum(t => (long?)t.Attribute(name) ?? 0);

    private sealed class CommandCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count { get; set; }

        public List<(string Text, SqlParameter[] Parameters)> Seen { get; } = [];

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            Seen.Add((command.CommandText, [.. command.Parameters.Cast<ICloneable>().Select(p => (SqlParameter)p.Clone())]));
            return ValueTask.FromResult(result);
        }
    }

    private EcrDbContext Context() => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private async Task<RegistryDef> RegistryAsync()
    {
        await using var db = Context();
        var registry = new RegistryDef(
            EcrCode.Create($"GAJ_{Guid.NewGuid():N}"[..14].ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "registry" }), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        return registry;
    }

    /// <summary>A registry that a methodology with a current result of the document reads; the month of the document is open.</summary>
    private async Task<int> ReadRegistryAsync(TestDocument document)
    {
        var registry = await RegistryAsync();
        await using var db = Context();
        var now = DateTime.UtcNow;
        var methodology = new Methodology(
            EcrCode.Create($"GAM_{Guid.NewGuid():N}"[..14].ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "reader" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, now);
        db.MethodologyVersions.Add(version);
        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, now, document.DocumentId);
        run.Complete("Succeeded", now.AddSeconds(1), null, null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "F1", registry.Id, "X"));
        await db.SaveChangesAsync();
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await new CalculationResultStore(db, new TestClock(now)).WriteResultsAsync(
            run.Id,
            [new CalculationOutput(document.DocumentId, "ROW", [new CalculationOutputValue(version.Id, null, "t", 5m, unit)], [])],
            CancellationToken.None);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Period SET State = {(byte)PeriodState.Open} WHERE ProjectId = {document.ProjectId} AND PeriodKey = {document.PeriodKey.Value}");
        return registry.Id;
    }
}
