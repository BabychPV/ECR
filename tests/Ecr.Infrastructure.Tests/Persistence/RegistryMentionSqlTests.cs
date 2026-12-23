using System.Text.RegularExpressions;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The binary search of registry uses (<see cref="RegistryMentionSql"/>) lets through every character the application takes as equal to a
/// character of the code: one it drops is a use nobody sees, and the registry can be deleted.
/// </summary>
/// <remarks>Mutation: <c>K</c> alone instead of <c>[K&#x212A;]</c>, or no <c>UPPER</c> — red.</remarks>
[Collection("SqlServer")]
public sealed class RegistryMentionSqlTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "registry-use-reads")]
    public async Task Filter_lets_through_every_character_the_application_takes_as_equal()
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var plane = Enumerable.Range(1, 0xFFFF).Where(c => !char.IsSurrogate((char)c)).Select(c => (char)c).ToList();

        var lost = new List<string>();
        for (var c = ' '; c <= '~'; c++)
        {
            var found = await FoundAsync(db, c);
            Assert.True(found.Count < 10, $"'{c}' finds {found.Count} characters: the filter does not filter.");

            var word = new Regex("^" + Regex.Escape(c.ToString()) + "\\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            lost.AddRange(plane
                .Where(d => word.IsMatch(d.ToString()) || string.Equals(d.ToString(), c.ToString(), StringComparison.OrdinalIgnoreCase))
                .Where(d => !found.Contains(d))
                .Select(d => $"'{c}' = U+{(int)d:X4}"));
        }

        Assert.Empty(lost);

        // Outside ASCII any character passes, and the application judges.
        Assert.Equal(plane.Count, (await FoundAsync(db, '\u049B')).Count);
    }

    private static async Task<HashSet<char>> FoundAsync(EcrDbContext db, char c)
    {
        // The id 1234567 is in no text of one character.
#pragma warning disable EF1002 // Only a constant fragment is interpolated; the values are parameters.
        var found = await db.Database.SqlQueryRaw<int>(
            $"""
            SELECT x.d AS Value
              FROM (SELECT TOP (65535) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS d
                      FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS x
             WHERE x.d NOT BETWEEN 55296 AND 57343 AND {RegistryMentionSql.Names("NCHAR(x.d)")}
            """,
            RegistryMentionSql.Parameters(1234567, RegistryMentionSql.CodePattern(c.ToString()))).ToListAsync();
#pragma warning restore EF1002
        return [.. found.Select(d => (char)d)];
    }
}
