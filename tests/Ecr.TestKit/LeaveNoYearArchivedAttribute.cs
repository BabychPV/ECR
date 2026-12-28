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

    /// <summary>The completed runs into the archive whose months no later run has brought back.</summary>
    /// <param name="connectionString">Connection to a test database.</param>
    /// <returns>The id of the run and its months.</returns>
    public static IReadOnlyList<(long Run, int From, int To)> FindLeft(string connectionString)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CAST(r.Id AS bigint), r.FromPeriodKey, r.ToPeriodKey
            FROM itg.ArchiveRun AS r
            WHERE r.Status = 'Completed' AND r.Direction = 'ToArchive'
              AND NOT EXISTS (SELECT 1 FROM itg.ArchiveRun AS back
                              WHERE back.Status = 'Completed' AND back.Direction <> 'ToArchive' AND back.Id > r.Id
                                AND back.FromPeriodKey <= r.FromPeriodKey AND back.ToPeriodKey >= r.ToPeriodKey);
            """;
        using var reader = command.ExecuteReader();
        var left = new List<(long Run, int From, int To)>();
        while (reader.Read())
        {
            left.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2)));
        }

        return left;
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
