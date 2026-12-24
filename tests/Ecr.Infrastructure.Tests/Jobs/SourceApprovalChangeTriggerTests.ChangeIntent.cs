using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>integ-recalc-self-heal: what a deletion needs to know about its consumers is read before it, or it does not happen.</summary>
public sealed partial class SourceApprovalChangeTriggerTests
{
    /// <summary>
    /// The links of the source cannot be read. "Nobody reads this document" would let <c>DeleteDocumentHandler</c> delete it with no
    /// recalculation and no hold, and nobody could tell afterwards whose numbers are old - so the failure reaches the person.
    /// </summary>
    [Fact]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Failed_read_of_the_consumers_is_not_reported_as_no_consumers()
    {
        var world = await ArrangeAsync(DocumentSourceState.ApprovedOnly);
        var services = new ServiceCollection();
        services.AddScoped(_ => new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(Sql.ConnectionString).AddInterceptors(new FailingReads()).Options));
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        services.AddScoped(_ => Substitute.For<IDependencyGraphProvider>());
        services.AddScoped(_ => Substitute.For<IRegistryImpactStore>());
        services.AddScoped(_ => Substitute.For<IRecalcOutbox>());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ActivatorUtilities
            .CreateInstance<SourceApprovalChangeTrigger>(scope.ServiceProvider)
            .PrepareDocumentDeletionAsync(world.Source.DocumentId, CancellationToken.None));

        Assert.Contains("injected", error.Message, StringComparison.Ordinal);
    }

    private sealed class FailingReads : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("injected: the read failed");
    }
}
