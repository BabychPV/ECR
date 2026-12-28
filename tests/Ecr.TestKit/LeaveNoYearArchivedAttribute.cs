using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Xunit.Sdk;

namespace Ecr.TestKit;

/// <summary>
/// After every test of the shared database: no year may stay in the archive. An archived year refuses every new project of that year, so a
/// test that leaves one behind turns others red, in whatever order they come.
/// </summary>
/// <remarks>
/// Assembly level: <c>[assembly: LeaveNoYearArchived]</c>. It looks before <c>DisposeAsync</c> of the class, so the year is put back in a
/// <c>finally</c> of the test, or the class has a database of its own. A run is told once: only the test that left it fails.
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class LeaveNoYearArchivedAttribute : BeforeAfterTestAttribute
{
    private static readonly ConcurrentDictionary<(string Database, long Run), byte> Told = new();

    /// <summary>
    /// The completed runs into the archive with a month that no later run has brought back - month by month, the last run decides, as the
    /// product asks it (<c>ArchiveReadinessStore.ArchivedPeriodKeysAsync</c>).
    /// </summary>
    /// <param name="connectionString">Connection to a test database.</param>
    /// <returns>The id of the run and its months.</returns>
    public static IReadOnlyList<(long Run, int From, int To)> FindLeft(string connectionString)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CAST(Id AS bigint), FromPeriodKey, ToPeriodKey, Direction FROM itg.ArchiveRun
            WHERE Status = 'Completed' ORDER BY StartedAt, Id;
            """;
        using var reader = command.ExecuteReader();
        var last = new Dictionary<int, (long Run, int From, int To)?>();
        while (reader.Read())
        {
            var run = (Run: reader.GetInt64(0), From: reader.GetInt32(1), To: reader.GetInt32(2));
            var archived = reader.GetString(3) == "ToArchive";
            for (var month = run.From; month <= run.To; month = month % 100 >= 12 ? (((month / 100) + 1) * 100) + 1 : month + 1)
            {
                last[month] = archived ? run : null;
            }
        }

        return [.. last.Values.OfType<(long Run, int From, int To)>().Distinct()];
    }

    /// <inheritdoc />
    public override void After(MethodInfo methodUnderTest)
    {
        ArgumentNullException.ThrowIfNull(methodUnderTest);

        var type = methodUnderTest.ReflectedType ?? methodUnderTest.DeclaringType;
        if (type is null || TrackDatabaseGrowthAttribute.CollectionOf(type) != TrackDatabaseGrowthAttribute.SharedCollection
            || SqlServerFixture.Shared is not { ConnectionString.Length: > 0 } fixture)
        {
            return;
        }

        var left = FindLeft(fixture.ConnectionString).Where(r => Told.TryAdd((fixture.DatabaseName, r.Run), 0)).ToList();
        if (left.Count > 0)
        {
            var months = string.Join(", ", left.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.From}-{r.To}")));
            throw new InvalidOperationException(
                $"{type.Name}.{methodUnderTest.Name} left months in the archive of the shared database: {months}. "
                + "Every later test that creates a project of such a year is refused. Put them back in a finally, or give the class a database of its own.");
        }
    }
}
