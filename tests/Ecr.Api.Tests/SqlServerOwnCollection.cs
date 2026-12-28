using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Collection for the classes whose counts depend on what else the database holds: each gets a database of its own.
/// </summary>
/// <remarks>
/// How to use it: <c>[Collection(SqlServerOwnCollection.Name)]</c> and <c>IClassFixture&lt;SqlServerFixture&gt;</c>, as in the collection of the
/// same name of <c>Ecr.Infrastructure.Tests</c>. The database takes the name of the shared one and <see cref="EcrApiFactory"/> hands its address
/// over in a variable of the process, so these classes must not run beside the shared collection: without parallelization they run after it.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlServerOwnCollection
{
    /// <summary>The name of the collection; <see cref="TrackDatabaseGrowthAttribute"/> knows it as well.</summary>
    public const string Name = TrackDatabaseGrowthAttribute.LargeCollection;
}
