using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class SourceCascadePendingGateUpstreamTests
{
    /// <summary>
    /// The price of the question does not depend on the documents of other projects, whether they have the template of a source or none of
    /// their own; a waiting document of the project that may be a source is still seen among them, one of another project is not.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    [Trait("AC", "AC-P")]
    public async Task Price_does_not_grow_with_the_documents_of_other_projects()
    {
        const int projects = 20;
        const int documentsEach = 500;
        var w = await ArrangeAsync();
        var (template, period) = (w.Consumer.TemplateId, w.Source.PeriodKey);
        var tag = Guid.NewGuid().ToString("N")[..12];
        await using var db = Context();
        var templated = new Document(w.Source.ProjectId, $"RNG{tag}_T", 1, DateTime.UtcNow, template);
        var plain = new Document(w.Source.ProjectId, $"RNG{tag}_P", 1, DateTime.UtcNow);

        // One after the other: the document without a template is the later one, after the range of those that have one.
        db.Documents.Add(templated);
        await db.SaveChangesAsync();
        db.Documents.Add(plain);
        await db.SaveChangesAsync();
        long? waiting = null;
        try
        {
            var ofTemplate = (template, w.Source.DocumentId);
            var ofProject = (w.Source.TemplateId, w.Source.DocumentId);
            await StatisticsAsync();
            var alone = (await PriceAsync(w.Source, ofTemplate), await PriceAsync(w.Source, ofProject));
            var aloneReads = await ReadsOfLastAsync();
            long foreign = 0;
            for (var i = 0; i < projects; i++)
            {
                var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(period.Value);
                await using var add = Context();
                add.Documents.AddRange(Enumerable.Range(1, documentsEach).Select(
                    n => new Document(other.ProjectId, $"RNG{tag}_{n}", 1, DateTime.UtcNow, n % 2 == 0 ? template : null)));
                await add.SaveChangesAsync();
                foreign = other.DocumentId;
            }

            await StatisticsAsync();
            var among = (await PriceAsync(w.Source, ofTemplate), await PriceAsync(w.Source, ofProject));
            var amongReads = await ReadsOfLastAsync();
            var text = $"alone {alone}, with {projects * documentsEach} documents of {projects} other projects {among}; reads alone: {aloneReads}; among them: {amongReads}";
            Assert.True(aloneReads.DocumentRows == amongReads.DocumentRows, text);
            Assert.True(alone.Item1.Commands == 1 && among.Item1.Commands == 1 && among.Item1.Pages <= alone.Item1.Pages + 10, text);
            Assert.True(alone.Item2.Commands == 1 && among.Item2.Commands == 1 && among.Item2.Pages <= alone.Item2.Pages + 10, text);

            // The templated one stands between the source and the plain one, so in the range of both questions: a second reading, not an answer.
            Assert.Equal((2, 2), await CommandsWhileAsync(templated.Id));
            Assert.Equal((1, 2), await CommandsWhileAsync(plain.Id));
            Assert.Equal((1, 1), await CommandsWhileAsync(foreign));

            async Task<(int OfTemplate, int OfProject)> CommandsWhileAsync(long document)
            {
                waiting = document;
                var target = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>(CalculationTrigger.AutoTargetOf(document, period));
                await InsertAsync(target, "Queued", document, "{}");
                var commands = ((await PriceAsync(w.Source, ofTemplate)).Commands, (await PriceAsync(w.Source, ofProject)).Commands);
                await db.JobProgresses.Where(j => j.DocumentId == document).ExecuteDeleteAsync();
                return commands;
            }
        }
        finally
        {
            await db.JobProgresses.Where(j => j.DocumentId == waiting).ExecuteDeleteAsync();
            await db.Documents.Where(d => d.BusinessKey.StartsWith($"RNG{tag}")).ExecuteDeleteAsync();
        }

        Task StatisticsAsync() => db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS itg.JobProgress WITH FULLSCAN; UPDATE STATISTICS doc.Document;");
    }

    /// <summary>
    /// The price of the question for one document does not depend on how many other documents of its project wait, whatever the server
    /// knows about the queue: with statistics from before the jobs were queued and with fresh ones. When the waiting documents have the
    /// template of a source, but the chosen source is another document and has no job, the first of them costs a second reading, the rest nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    [Trait("AC", "AC-1")]
    public async Task Price_does_not_grow_with_the_waiting_documents_of_the_project(bool waitingAreSources)
    {
        var w = await ArrangeAsync();
        var (project, period) = (w.Source.ProjectId, w.Source.PeriodKey.Value);
        var chosen = waitingAreSources ? (w.Source.TemplateId, w.Consumer.DocumentId) : ((int, long)?)null;
        await using var db = Context();
        db.Documents.AddRange(Enumerable.Range(1, 1000).Select(i => new Document(project, $"WAIT{project}_{i}", 1, DateTime.UtcNow)));
        await db.SaveChangesAsync();
        var mark = $"wait-{Guid.NewGuid():N}"[..20];
        var measured = new List<(int Waiting, bool Fresh, int Commands, long Pages)>();
        var dear = string.Empty;
        try
        {
            foreach (var waiting in new[] { 0, 1, 50, 200, 1000 })
            {
                await StatisticsAsync();
                await db.Database.ExecuteSqlAsync($$"""
                    INSERT INTO itg.JobProgress
                        (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt, DocumentId, Lane, AvailableAt, TargetKey, Payload)
                    SELECT TOP ({{waiting}}) CONCAT({{mark}}, d.Id), {{JobListKinds.RecalculationJobCode}}, 'Queued', 0, SYSUTCDATETIME(), SYSUTCDATETIME(),
                           SYSUTCDATETIME(), SYSUTCDATETIME(), d.Id, 'default', '2099-01-01',
                           CONCAT(N'IRecalculationJob~doc', d.Id, N'-p', {{period}}, N'-auto'), CONCAT(N'{"periodKey":', {{period}}, N'}')
                      FROM doc.Document AS d
                     WHERE d.ProjectId = {{project}} AND d.Id <> {{w.Source.DocumentId}}
                     ORDER BY d.Id;
                    """);
                await MeasureAsync(waiting, fresh: false);
                await StatisticsAsync();
                await MeasureAsync(waiting, fresh: true);
                await db.JobProgresses.Where(j => j.JobId.StartsWith(mark)).ExecuteDeleteAsync();
            }

            var numbers = string.Join("; ", measured.Select(m => $"{m.Waiting} wait, {(m.Fresh ? "fresh" : "old")}: {m.Commands} commands, {m.Pages} pages"));
            var one = measured.First(m => m.Waiting == 1);
            numbers += dear;
            Assert.All(measured.Where(m => m.Waiting > 0), m => Assert.True(m.Commands == one.Commands && m.Pages <= one.Pages + 60, numbers));
            Assert.True(waitingAreSources || measured.All(m => m.Commands == 1 && m.Pages <= measured[0].Pages + 60), numbers);
        }
        finally
        {
            await db.JobProgresses.Where(j => j.JobId.StartsWith(mark)).ExecuteDeleteAsync();
        }

        async Task MeasureAsync(int waiting, bool fresh)
        {
            var (commands, pages) = await PriceAsync(w.Source, chosen);
            measured.Add((waiting, fresh, commands, pages));

            // Which step of which statement is the dear one, while the server knows about the queue what it knew when it was measured.
            if (waiting > 1 && pages > measured.First(m => m.Waiting == 1).Pages + 60)
            {
                dear += $" | dear with {waiting}, {(fresh ? "fresh" : "old")}: {_lastTables}: {(await ReadsOfLastAsync()).Text}";
            }
        }

        Task StatisticsAsync() => db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS itg.JobProgress WITH FULLSCAN; UPDATE STATISTICS doc.Document;");
    }

    /// <summary>
    /// A write of the integration into another project stores an intent that waits for its dispatcher. A document reads the sources of its own
    /// project only, so the question about it costs the same. An intent that a dispatcher holds is looked up once in the table, whosever it is,
    /// because its kind is only there. A dispatcher holds one at a time, and a request the one it has just stored.
    /// </summary>
    /// <param name="claimed">A dispatcher holds the intents.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    [Trait("AC", "AC-1")]
    public async Task Price_does_not_grow_with_the_waiting_intents_of_other_projects(bool claimed)
    {
        var w = await ArrangeAsync();
        await using var db = Context();
        var foreign = 1_500_000_000 + w.Source.ProjectId;
        var alone = await PriceAsync(w.Source);
        var aloneTables = _lastTables;
        DateTime? claimedUntil = claimed ? DateTime.UtcNow.AddMinutes(5) : null;
        try
        {
            await db.Database.ExecuteSqlAsync($$"""
                INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, ClaimedUntil)
                SELECT {{RecalcIntents.DocumentPeriods}}, CONCAT(N'project', {{foreign}}, N':', n.[value], N'=202601'),
                       CONCAT(N'{"projectId":', {{foreign}}, N',"documents":[{"documentId":', n.[value], N',"periodKeys":[202601]}]}'),
                       SYSUTCDATETIME(), '2099-01-01', 1, {{claimedUntil}}
                  FROM (SELECT TOP (20) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS [value] FROM sys.all_objects) AS n
                """);
            var busy = await PriceAsync(w.Source);
            var busyTables = _lastTables;

            // The price of a look-up is the depth of the table, and that never goes back after a test that filled it: 2 pages in a small table,
            // 3 in one that has been large. A second look-up of each is above the limit whatever the depth.
            var lookUp = Math.Max(2, await db.Database.SqlQueryRaw<int>(
                "SELECT CAST(INDEXPROPERTY(OBJECT_ID('itg.RecalcOutbox'), 'PK_RecalcOutbox', 'IndexDepth') AS int) AS Value").SingleAsync());
            var limit = claimed ? (20 * lookUp) + 10 : 60;
            Assert.True(
                alone.Commands == 1 && busy.Commands == 1 && busy.Pages <= alone.Pages + limit,
                $"alone {alone}, with 20 intents of another project {busy}, a look-up is {lookUp} pages, limit +{limit}: {aloneTables} -> {busyTables}");
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox WHERE DedupKey LIKE CONCAT(N'project', {foreign}, N':%')");
        }
    }

    /// <summary>
    /// The search for the chosen source, while an intent of the project waits: documents of another project with the template of the source,
    /// created between the documents of this one, are not looked up. The newest own document has no table in the year, so the search goes past them.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    [Trait("AC", "AC-P")]
    public async Task Price_of_the_search_does_not_grow_with_foreign_documents_between_the_own_ones()
    {
        var w = await ArrangeAsync();
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(w.Source.PeriodKey.Value);
        var (project, template, missing) = (w.Source.ProjectId, w.Consumer.TemplateId, w.Source.DocumentId + 1_000_000_000);
        var tag = Guid.NewGuid().ToString("N")[..12];
        var key = $"project{project}:{missing}={w.Source.PeriodKey.Value}";
        var payload = $$"""{"projectId":{{project}},"documents":[{"documentId":{{missing}},"periodKeys":[{{w.Source.PeriodKey.Value}}]}]}""";
        await using var db = Context();
        await DependencyGraphTestKit.MakeSourceTableAsync(db, w.Consumer.TableDefId, CancellationToken.None);
        await EndJobsWithoutDocumentAsync(db);
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
                VALUES ({RecalcIntents.DocumentPeriods}, {key}, {payload}, SYSUTCDATETIME(), '2099-01-01', 1)
                """);
            var source = await AddAsync(project, 1, "S");
            var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(w.Source.PeriodKey, id, source, w.Consumer.TableDefId, DateTime.UtcNow));
            await db.SaveChangesAsync();
            await AddAsync(other.ProjectId, 10, "F");
            await AddAsync(project, 1, "A");
            await StatisticsAsync();
            var few = await PriceAsync(w.Source, template: template);
            var fewReads = await ReadsOfLastAsync();
            await AddAsync(other.ProjectId, 1000, "G");
            await AddAsync(project, 1, "B", other.TemplateId);   // the newest own document has another template: only the range grows
            await StatisticsAsync();
            var many = await PriceAsync(w.Source, template: template);
            var text = $"10 foreign documents {few}, 1,010 {many}; reads of 10: {fewReads}; of 1,010: {await ReadsOfLastAsync()}";

            // Narrow ranges of the index of the templates hold them (7 pages for 1,000, read twice); a look-up of each would be 2,000 and more.
            Assert.True(few.Commands == 4 && many.Commands == 4 && many.Pages <= few.Pages + 40, text);
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox WHERE DedupKey = {key}");
        }

        async Task<long> AddAsync(int owner, int count, string kind, int? of = null)
        {
            await using var add = Context();
            var documents = Enumerable.Range(1, count).Select(n => new Document(owner, $"BTW{tag}_{kind}{n}", 1, DateTime.UtcNow, of ?? template)).ToList();
            add.Documents.AddRange(documents);
            await add.SaveChangesAsync();
            return documents[0].Id;
        }

        Task StatisticsAsync() => db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.Document;");
    }

    /// <summary>
    /// While an intent of the project waits, the chosen sources are found by the real query: neither more source documents nor their
    /// other years make it dearer. An intent of another project costs nothing at all.
    /// </summary>
    /// <param name="ownProject">The intent is of the project of the document (and names some other document of it).</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    [Trait("AC", "AC-1")]
    public async Task Price_of_a_waiting_intent_does_not_grow_with_the_source_documents(bool ownProject)
    {
        var w = await ArrangeAsync();
        var (project, template, year) = (w.Source.ProjectId, w.Consumer.TemplateId, w.Source.PeriodKey.Value / 100);
        await using var db = Context();
        await DependencyGraphTestKit.MakeSourceTableAsync(db, w.Consumer.TableDefId, CancellationToken.None);
        await EndJobsWithoutDocumentAsync(db);
        var key = $"project{(ownProject ? project : 1_500_000_000 + project)}:{w.Source.DocumentId + 1_000_000_000}={w.Source.PeriodKey.Value}";
        var payload = $$"""{"projectId":{{project}},"documents":[{"documentId":{{w.Source.DocumentId + 1_000_000_000}},"periodKeys":[{{w.Source.PeriodKey.Value}}]}]}""";
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
                VALUES ({RecalcIntents.DocumentPeriods}, {key}, {payload}, SYSUTCDATETIME(), '2099-01-01', 1)
                """);
            await AddSourcesAsync(10);
            var few = await PriceAsync(w.Source, template: template);
            var fewReads = await ReadsOfLastAsync();
            await AddSourcesAsync(990);
            var many = await PriceAsync(w.Source, template: template);
            var manyReads = await ReadsOfLastAsync();
            await AddYearsAsync();
            var years = await PriceAsync(w.Source, template: template);
            var text = $"10 source documents {few}, 1,000 source documents {many}, with two more years {years}; reads of 10: {fewReads}; of 1,000: {manyReads}";
            Assert.True(few.Commands == (ownProject ? 4 : 1) && many.Commands == few.Commands && years.Commands == few.Commands, text);

            // A tenth of a page a document: narrow ranges of the index of the own documents (18 pages for 1,000, read three times) and of their
            // template (6). A look-up for each document would be 2,000 and more; a work table of their tables was 333.
            Assert.True(many.Pages <= few.Pages + 100, text);
            Assert.True(years.Pages <= many.Pages + 60, text);
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox WHERE DedupKey = {key}");
        }

        async Task AddSourcesAsync(int count)
        {
            await using var add = Context();
            var tag = Guid.NewGuid().ToString("N")[..12];
            var documents = Enumerable.Range(1, count).Select(n => new Document(project, $"SRC{tag}_{n}", 1, DateTime.UtcNow, template)).ToList();
            add.Documents.AddRange(documents);
            await add.SaveChangesAsync();
            await AddInstancesAsync(add, [.. documents.Select(d => d.Id)], [year]);
        }

        async Task AddYearsAsync()
        {
            await using var add = Context();
            await AddInstancesAsync(add, await add.Documents.Where(d => d.ProjectId == project && d.TemplateId == template).Select(d => d.Id).ToListAsync(), [year - 1, year + 1]);
        }

        async Task AddInstancesAsync(EcrDbContext add, List<long> documents, int[] of)
        {
            var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", documents.Count * of.Length, CancellationToken.None);
            add.TableInstances.AddRange(
                from document in documents
                from y in of
                select new TableInstance(new Ecr.Domain.ValueObjects.PeriodKey((y * 100) + 1), id++, document, w.Consumer.TableDefId, DateTime.UtcNow));
            await add.SaveChangesAsync();
            await add.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.Document;");
        }
    }

    /// <summary>
    /// Other tests leave waiting jobs of invented documents (4242). As soon as the documents added here reach such a number, the gate finds a live
    /// job between the possible sources and reads twice, as it should; the price measured here would be that of the leftover.
    /// </summary>
    private static Task<int> EndJobsWithoutDocumentAsync(EcrDbContext db) => db.Database.ExecuteSqlRawAsync("""
        UPDATE q SET q.[State] = 'Failed'
          FROM itg.JobProgress AS q
         WHERE q.[State] IN ('Queued', 'Running') AND q.DocumentId IS NOT NULL
           AND NOT EXISTS (SELECT 1 FROM doc.Document AS d WHERE d.Id = q.DocumentId)
        """);
}
