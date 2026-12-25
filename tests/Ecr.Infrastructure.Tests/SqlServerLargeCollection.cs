using Xunit;

namespace Ecr.Infrastructure.Tests;

/// <summary>
/// Collection for the classes that fill a large amount of data: each gets a database of its own, so what one of them fills stays out of the
/// shared database.
/// </summary>
/// <remarks>
/// <para>
/// A file of a database grows with the peak of its data and stays that large, although the test deletes its rows. In the shared database the
/// peaks of all classes add up, so each new measuring test moved the day on which a file passed the ceiling of the collection
/// (<see cref="Ecr.TestKit.SqlServerFixture.MaxFileMbAtCollectionEnd"/>), and xUnit then marked every test of the collection as failed.
/// </para>
/// <para>
/// How to use it: <c>[Collection(SqlServerLargeCollection.Name)]</c> and <c>IClassFixture&lt;SqlServerFixture&gt;</c>. The collection has no
/// fixture; the one of the class restores a fresh database from the backup of the process (about a second). It takes the name of the shared
/// database: the collections without parallelization run one after another, and whoever comes next drops the database of the one before.
/// So there is never more than one of them on the disk.
/// </para>
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlServerLargeCollection
{
    /// <summary>The name of the collection; <c>TrackDatabaseGrowthAttribute</c> knows it as well.</summary>
    public const string Name = Ecr.TestKit.TrackDatabaseGrowthAttribute.LargeCollection;
}
