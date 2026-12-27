using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F172: every unit the seed creates has its symbol and name in all three languages. The seed fills an empty text only: what an administrator wrote stays.
/// </summary>
/// <remarks>Its own database: other tests create units of their own in the shared one.</remarks>
[Collection("SqlServer")]
public sealed class SeedUnitNamesTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F172")]
    public async Task Units_have_three_languages_and_a_text_of_an_administrator_stays()
    {
        var database = SqlServerFixture.WithOwnDatabase("_unitnames");
        await database.InitializeAsync();
        try
        {
            var connection = database.ConnectionString;
            Assert.Equal(
                string.Empty,
                await TextAsync(connection, """
                    SELECT ISNULL(STUFF((
                        SELECT N', ' + u.Code + N'.' + l.Code FROM uom.Unit AS u CROSS JOIN sys_ecr.Language AS l
                         WHERE NOT EXISTS (SELECT 1 FROM OPENJSON(u.SymbolL10n) AS j WHERE j.[key] = l.Code COLLATE Latin1_General_BIN2 AND j.value <> N'')
                            OR NOT EXISTS (SELECT 1 FROM OPENJSON(u.NameL10n) AS j WHERE j.[key] = l.Code COLLATE Latin1_General_BIN2 AND j.value <> N'')
                         ORDER BY u.Code, l.Code FOR XML PATH(N'')), 1, 2, N''), N'')
                    """));

            await TextAsync(connection, """
                UPDATE uom.Unit SET NameL10n = N'{"en":"Kilo","ru":"My kilo"}' WHERE Code = N'kg';
                UPDATE uom.Unit SET SymbolL10n = N'{"en":"t","ru":"","kz":"tt"}' WHERE Code = N't';
                """);
            await SeedAsync(connection);

            Assert.Equal("Kilo|My kilo|Килограмм", await TextAsync(connection, Languages("NameL10n", "kg")));
            Assert.Equal("t|т|tt", await TextAsync(connection, Languages("SymbolL10n", "t")));

            const string All = "SELECT CONVERT(varchar(70), HASHBYTES('SHA2_256', (SELECT Code, SymbolL10n, NameL10n FROM uom.Unit ORDER BY Id FOR XML RAW)), 2)";
            var before = await TextAsync(connection, All);
            await SeedAsync(connection);
            Assert.Equal(before, await TextAsync(connection, All));
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    private static string Languages(string column, string code)
        => $"SELECT CONCAT(JSON_VALUE({column}, '$.en'), N'|', JSON_VALUE({column}, '$.ru'), N'|', JSON_VALUE({column}, '$.kz')) FROM uom.Unit WHERE Code = N'{code}'";

    private static async Task SeedAsync(string connectionString)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).Options);
        await new SeedRunner(db).RunAsync(CancellationToken.None);
    }

    private static async Task<string?> TextAsync(string connectionString, string query)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // texts of the test itself
        command.CommandText = query;
#pragma warning restore CA2100
        return await command.ExecuteScalarAsync() as string;
    }
}
