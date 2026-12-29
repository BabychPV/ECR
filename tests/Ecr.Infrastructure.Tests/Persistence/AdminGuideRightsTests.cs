using System.Text.RegularExpressions;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The two tables of <c>docs/admin/admin-guide.md</c> 1.1 and 1.2, built-in roles and the catalogue of rights, say what the seed gives.
/// </summary>
/// <remarks>
/// The rows are read by their form: a row of the catalogue names one right or several with the same roles, its last cell only lists roles;
/// a row of a role starts with its rights, an explanation goes in brackets or after a full stop.
/// Its own database: other tests add rights of their own to the shared one.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class AdminGuideRightsTests
{
    private const string All = "SystemAdministrator";

    private static readonly Dictionary<string, string> ShortNames = new(StringComparer.Ordinal)
    {
        ["TemplateAdm"] = "TemplateAdministrator",
        ["PeriodAdm"] = "PeriodAdministrator",
        ["SysAdm"] = All,
        ["Bootstrap"] = "BootstrapAdministrator",
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Roles_and_rights_of_the_guide_are_those_of_the_seed()
    {
        var database = SqlServerFixture.WithOwnDatabase("_guiderights");
        await database.InitializeAsync();
        try
        {
            var dangerous = (await RowsAsync(database.ConnectionString, "SELECT Code, CONVERT(nvarchar(1), IsDangerous) FROM sec.Permission"))
                .ToDictionary(r => r.First, r => r.Second == "1", StringComparer.Ordinal);
            var grants = (await RowsAsync(database.ConnectionString, """
                    SELECT r.Code, rp.PermissionCode FROM sec.[Role] AS r
                      JOIN sec.RolePermission AS rp ON rp.RoleId = r.Id
                     WHERE r.IsBuiltIn = 1
                    """))
                .ToLookup(g => g.First, g => g.Second, StringComparer.Ordinal);
            Assert.NotEmpty(grants);

            var guide = await File.ReadAllLinesAsync(Path.Combine(RepoRoot(), "docs", "admin", "admin-guide.md"));
            var seed = dangerous.Select(p => Line(p.Key, p.Value, grants.Where(g => g.Contains(p.Key)).Select(g => g.Key)));
            Assert.Equal(seed.Order(StringComparer.Ordinal), Catalogue(guide).Order(StringComparer.Ordinal));

            var seedRoles = grants.Select(g => $"{g.Key}: {Join(g.Where(p => g.Key != All || dangerous[p]))}");
            Assert.Equal(seedRoles.Order(StringComparer.Ordinal), Roles(guide, dangerous).Order(StringComparer.Ordinal));
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    private static IEnumerable<string> Catalogue(string[] guide)
        => from cells in Table(guide, "| Право | Небезп. |")
           let roles = cells[^1].Split(',', StringSplitOptions.TrimEntries).Where(r => r != "—").Select(r => ShortNames.GetValueOrDefault(r, r)).ToList()
           from code in Codes(cells[0].Replace("` / `", "/", StringComparison.Ordinal))
           select Line(code, cells[1].Trim() == "так", roles);

    /// <summary>The administrator's row names only the dangerous rights: it has every safe one.</summary>
    private static IEnumerable<string> Roles(string[] guide, Dictionary<string, bool> dangerous)
        => from cells in Table(guide, "| Роль | Що має")
           let named = Codes(FullStop().Split(Brackets().Replace(cells[1], string.Empty))[0])
           let rights = named.SelectMany(c => c.EndsWith(".*", StringComparison.Ordinal)
               ? dangerous.Where(p => !p.Value && p.Key.StartsWith(c[..^1], StringComparison.Ordinal)).Select(p => p.Key)
               : [c])
           select $"{cells[0].Trim().Trim('`')}: {Join(rights)}";

    /// <summary><c>`Group.One/Two`</c> is <c>Group.One</c> and <c>Group.Two</c>; a repeated group is dropped.</summary>
    private static IEnumerable<string> Codes(string text)
        => from Match m in Code().Matches(text)
           let @group = m.Value[..(m.Value.IndexOf('.', StringComparison.Ordinal) + 1)]
           from name in m.Value.Replace(@group, string.Empty, StringComparison.Ordinal).Split('/')
           select @group + name;

    private static IEnumerable<string[]> Table(string[] lines, string header)
        => lines.SkipWhile(l => !l.StartsWith(header, StringComparison.Ordinal)).Skip(2)
            .TakeWhile(l => l.StartsWith('|')).Select(l => l.Trim().Trim('|').Split('|'));

    private static string Line(string code, bool dangerous, IEnumerable<string> roles) => $"{code}{(dangerous ? " (dangerous)" : string.Empty)}: {Join(roles)}";

    private static string Join(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.Ordinal));

    private static async Task<List<(string First, string Second)>> RowsAsync(string connectionString, string query)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // texts of the test itself
        command.CommandText = query;
#pragma warning restore CA2100
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<(string, string)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        return rows;
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("No Ecr.sln above the build folder.");
    }

    [GeneratedRegex(@"(?<=`)[A-Za-z]+\.[A-Za-z*][A-Za-z./]*(?=`)")]
    private static partial Regex Code();

    [GeneratedRegex(@"\([^()]*\)")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"\.(?=\s|\*\*\s|$)")]
    private static partial Regex FullStop();
}
