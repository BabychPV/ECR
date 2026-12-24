using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>How many of fifty documents one change wakes, and what the question costs.</summary>
public sealed partial class NightlyDependentDocumentsTests
{
    private const int Documents = 50;

    /// <summary>
    /// One document reads the registry through its methodology; the other forty-nine have a methodology of their own that reads another
    /// registry. A saved entry leaves both traces the product leaves: the mark of the registry and a record of the journal. The forty-nine
    /// have a template each, or one together, as in a real project.
    /// </summary>
    [Theory]
    [InlineData("nothing", 0, false)]
    [InlineData("registry entry", 1, false)]
    [InlineData("methodology version", 1, false)]
    [InlineData("nothing", 0, true)]
    [InlineData("registry entry", 1, true)]
    [InlineData("methodology version", 1, true)]
    public async Task One_change_wakes_one_document_of_fifty(string change, int expected, bool oneTemplate)
    {
        var counter = new DbCommandCounter();
        await using var w = await WorldAsync(counter);
        var registry = await w.RegistryAsync("OWN");
        var bound = await w.BoundAsync();
        await w.UseAsync(bound, registry, "F1");
        var others = new List<TestDocument>();
        for (var i = 1; i < (oneTemplate ? 2 : Documents); i++)
        {
            others.Add(await new TestDocumentBuilder(sql.ConnectionString).BuildAsync());
        }

        await w.OthersReadAsync(others, await w.RegistryAsync("OTHER"));
        if (oneTemplate)
        {
            others.AddRange(await w.MoreDocumentsAsync(others[0], Documents - 2));
        }

        switch (change)
        {
            case "registry entry":
                await w.ChangeAsync(registry, "data");
                await w.ChangeAsync(registry, "entry");
                break;
            case "methodology version":
                await w.PublicationAsync("calc.MethodologyVersion", bound);
                break;
        }

        // The first pass compiles the statements.
        await w.ReasonsAsync(others);
        counter.Tally.Reset();
        var before = await w.LogicalReadsAsync();
        var reasons = await w.ReasonsAsync(others);
        var reads = await w.LogicalReadsAsync() - before;
        var woken = reasons.Count(r => r is not null);
        output.WriteLine(
            $"{change}, {(oneTemplate ? "2 templates" : "50 templates")}: woken {woken} of {Documents}, commands {counter.Tally.Snapshot().Total - 2}, logical reads {reads}");

        Assert.Equal(expected, woken);
        Assert.Equal(expected == 1, reasons[0] is not null);
    }

    private sealed partial class World
    {
        /// <summary>Every document gets a published methodology of its own that reads the registry.</summary>
        public async Task OthersReadAsync(IReadOnlyList<TestDocument> documents, RegistryDef registry)
        {
            foreach (var other in documents)
            {
                var version = await MethodologyAsync("O");
                db.CalculationBindings.Add(new CalculationBinding(
                    other.TableDefId, other.ColumnDefIds[0], await MethodologyOfAsync(version), $"OUT{_next}", "{}"));
                await UseAsync(version, registry, "F1");
                (await db.TemplateVersions.SingleAsync(v => v.Id == other.TemplateVersionId)).Publish(1, DateTime.UtcNow);
            }

            foreach (var id in new[] { document.TemplateVersionId, source.TemplateVersionId })
            {
                (await db.TemplateVersions.SingleAsync(v => v.Id == id)).Publish(1, DateTime.UtcNow);
            }

            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        /// <summary>Documents of the same project and template.</summary>
        public async Task<List<TestDocument>> MoreDocumentsAsync(TestDocument like, int count)
        {
            var more = Enumerable.Range(0, count)
                .Select(i => new Domain.Entities.Documents.Document(like.ProjectId, $"MORE{i}", 1, DateTime.UtcNow)).ToList();
            db.Documents.AddRange(more);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            return [.. more.Select(d => like with { DocumentId = d.Id })];
        }

        /// <summary>The decision for the document of the world, then for the others, with one memory as in one night.</summary>
        public async Task<List<NightlyReason?>> ReasonsAsync(IReadOnlyList<TestDocument> others)
        {
            var reasons = new List<NightlyReason?>();
            var memory = new NightlyDependenceMemory();
            foreach (var one in others.Prepend(document))
            {
                reasons.Add(await NightlyInputChangeQuery.FirstChangeAsync(
                    db, new NightlyInputProbe(one.ProjectId, one.DocumentId, Since, [one.TemplateVersionId], []), CancellationToken.None, memory));
            }

            return reasons;
        }

        /// <summary>Pages read by this session so far.</summary>
        public async Task<long> LogicalReadsAsync()
            => (await db.Database
                .SqlQueryRaw<long>("SELECT s.logical_reads AS Value FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID")
                .ToListAsync()).Single();
    }
}
