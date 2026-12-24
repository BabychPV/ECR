using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>integ-recalc-self-heal: who reads a source document of state <c>Any</c>, asked before it is deleted.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "integ-recalc-self-heal")]
public sealed class SourceDeletionReadersTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output)
{
    private const int Month = 3;

    /// <summary>Every reader of the project is named, and ten of them cost as many commands as one.</summary>
    [Fact]
    [Trait("AC", "AC-P")]
    public async Task Ten_readers_cost_as_many_commands_as_one()
    {
        var world = new SourceDependencyWorld(sql);
        var (linkId, code) = world.Link();
        var source = await world.DocumentAsync([Month]);
        await world.BindingAsync(source.TemplateId, linkId);
        var reader = await world.DocumentAsync([Month], code);
        Assert.Equal(source.ProjectId, reader.ProjectId);

        var one = await ReadAsync();
        Assert.Equal([reader.DocumentId], one.Documents);

        var documents = new List<long> { reader.DocumentId };
        for (var n = 0; n < 9; n++)
        {
            documents.Add(await AddReaderAsync(reader));
        }

        var ten = await ReadAsync();
        output.WriteLine($"commands: 1 reader {one.Cost.Commands}, 10 readers {ten.Cost.Commands}");
        Assert.Equal(documents.Order(), ten.Documents);
        Assert.Equal(one.Cost.Commands, ten.Cost.Commands);

        // Under ApprovedOnly nobody has read a document that may still be deleted.
        await using (var db = sql.CreateContext())
        {
            await db.Templates.Where(t => t.Id == source.TemplateId)
                .ExecuteUpdateAsync(t => t.SetProperty(x => x.SourceState, DocumentSourceState.ApprovedOnly));
        }

        Assert.Empty((await ReadAsync()).Documents);

        async Task<(List<long> Documents, StatementCost Cost)> ReadAsync()
        {
            // The graph is a cache of the application: it is not part of the cost.
            await using var other = sql.CreateContext();
            var snapshot = await SourceDependencyWorld.Graph(other).GetAsync(CancellationToken.None);
            var graph = Substitute.For<IDependencyGraphProvider>();
            graph.GetAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
            var cost = new StatementCost();
            await using var db = cost.Context(sql.ConnectionString);
            var trigger = new SourceApprovalChangeTrigger(
                db, Substitute.For<IBackgroundJobScheduler>(), graph: graph, impact: new RegistryImpactStore(db));
            var readers = await trigger.ListReadersInAnyStateAsync(source.DocumentId, source.ProjectId, CancellationToken.None);
            Assert.All(readers, r => Assert.Equal((source.ProjectId, SourceDependencyWorld.Period(Month)), (r.ProjectId, r.Target.PeriodKey.Value)));
            return ([.. readers.Select(r => r.Target.DocumentId).Order()], cost);
        }
    }

    /// <summary>Another document of the same template and project, with the same month.</summary>
    private async Task<long> AddReaderAsync(TestDocument reader)
    {
        await using var db = sql.CreateContext();
        var template = await db.Documents.Where(d => d.Id == reader.DocumentId).Select(d => d.TemplateId).SingleAsync();
        var document = new Document(reader.ProjectId, $"DOC{Guid.NewGuid():N}"[..20], 1, DateTime.UtcNow, template);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(
            new PeriodKey(SourceDependencyWorld.Period(Month)), instance, document.Id, reader.TableDefId, DateTime.UtcNow));
        await db.SaveChangesAsync();
        return document.Id;
    }
}
