using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F404: a synchronisation plans with what it has read. A record that was changed since is left as it is and named; the others are written.</summary>
/// <remarks>Mutation: leave out the comparison in <c>RegistrySyncJob.AttemptAsync</c> - red.</remarks>
public sealed partial class RegistrySyncApplyTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_record_changed_after_the_sync_has_read_it_is_named_and_the_others_are_written()
    {
        var stand = await ArrangeAsync(RegistrySourceKind.External, e1Author: Author.Svc);
        await using var provider = BuildProvider();

        try
        {
            var scopes = new BeforeFirstScope(provider.GetRequiredService<IServiceScopeFactory>(), () => SetCapAsync(stand.E1, 77m));

            await RunAsync(provider, stand, scopes);

            var values = await CapValuesAsync(stand);
            Assert.Equal(77m, values[stand.E1].Value);
            Assert.Equal(30m, values[stand.E2].Value);
            var refused = Assert.Single(await EventsAsync(stand.EntityId), e => e.Status == CollectionCoverage.RegistryValueRejected);
            Assert.Contains($"entry={stand.E1};", refused.Details, StringComparison.Ordinal);
            Assert.Contains("messageKey=err.ECR-REG-4093.syncEntryChanged", refused.Details, StringComparison.Ordinal);

            // The next run reads the record anew and brings the value of the source.
            await RunAsync(provider, stand);
            Assert.Equal(12.5m, (await CapValuesAsync(stand))[stand.E1].Value);
        }
        finally
        {
            await DeactivateAsync(stand);
        }
    }

    private async Task SetCapAsync(long entryId, decimal cap)
    {
        await using var db = Context();
        var value = await db.RegistryValues.SingleAsync(v => v.RegistryEntryId == entryId && v.ValueNumeric != null);
        value.Set(CellDataType.Decimal, cap, value.ValueUnitId);
        await db.SaveChangesAsync();
    }

    /// <summary>The first scope of the job is the one it writes in: everything it plans with is read by then.</summary>
    private sealed class BeforeFirstScope(IServiceScopeFactory inner, Func<Task> change) : IServiceScopeFactory
    {
        private Func<Task>? _change = change;

        public IServiceScope CreateScope()
        {
            if (Interlocked.Exchange(ref _change, null) is { } once)
            {
                Task.Run(once).GetAwaiter().GetResult();
            }

            return inner.CreateScope();
        }
    }
}
