// tests/Ecr.Infrastructure.Tests/Reporting/PermitReportFieldRoleTests.Cost.cs
using System.Globalization;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>integ-permit-field-roles, AC-P: pages read by the permit views for 1, 250 and 1,000 permits, one command each.</summary>
public sealed partial class PermitReportFieldRoleTests
{
    /// <remarks>
    /// Everything is rolled back: the shared database keeps no permits. One permit asked of an emission view isn't checked here: these
    /// views read the rows of all permits for it, with codes as well as with roles.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-permit-field-roles")]
    public async Task Views_read_pages_in_proportion_to_the_permits_asked_for()
    {
        var permit = await PermitAsync("K", otherCodes: true);
        var queries = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["header"] = $"SELECT * FROM rpt.v_Permit WHERE TypeCode = N'{permit.TypeCode}'",
            ["windows"] = $"SELECT * FROM rpt.fn_PermitWindows(N'{permit.TypeCode}', N'{Other("Form_300")}')",
            ["sources"] = "SELECT * FROM rpt.v_PermitAirSource",
            ["substances"] = "SELECT * FROM rpt.v_PermitAirSourceSubstance",
            ["header of one"] = string.Create(CultureInfo.InvariantCulture, $"SELECT * FROM rpt.v_Permit WHERE PermitId = {permit.PermitId}"),
        };

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var one = await PagesAsync();
        await PermitClones.AddAsync(connection, transaction, permit.PermitId, 249, "A" + _tag);
        var quarter = await PagesAsync();
        await PermitClones.AddAsync(connection, transaction, permit.PermitId, 750, "B" + _tag);
        var thousand = await PagesAsync();
        await transaction.RollbackAsync();

        foreach (var name in queries.Keys)
        {
            output.WriteLine($"{name}: pages {one[name].Pages}/{quarter[name].Pages}/{thousand[name].Pages}, rows {one[name].Rows}/{thousand[name].Rows}");
        }

        foreach (var name in queries.Keys.Where(n => n != "header of one"))
        {
            Assert.True(thousand[name].Rows >= one[name].Rows + 999, $"{name}: {one[name].Rows} and {thousand[name].Rows} rows");
            Assert.True(
                PermitClones.InProportion(one[name].Pages, quarter[name].Pages, thousand[name].Pages),
                $"{name}: {one[name].Pages}, {quarter[name].Pages}, {thousand[name].Pages} pages");
        }

        var (alone, among) = (one["header of one"], thousand["header of one"]);
        Assert.Equal((1, 1), (alone.Rows, among.Rows));
        Assert.True(among.Pages <= alone.Pages + 100, $"one permit: {alone.Pages} pages alone, {among.Pages} among 1000");

        async Task<Dictionary<string, (long Pages, int Rows)>> PagesAsync()
        {
            var result = new Dictionary<string, (long Pages, int Rows)>(StringComparer.Ordinal);
            foreach (var (name, text) in queries)
            {
                // The first run also reads the pages of the compilation: the least of three counts.
                var least = (Pages: long.MaxValue, Rows: 0);
                for (var i = 0; i < 3; i++)
                {
                    var before = await PermitClones.PagesAsync(connection, transaction);
                    var rows = 0;
                    await using (var command = new SqlCommand(text, connection, transaction) { CommandTimeout = 120 })
                    await using (var reader = await command.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            rows++;
                        }
                    }

                    least = (Math.Min(least.Pages, await PermitClones.PagesAsync(connection, transaction) - before), rows);
                }

                Assert.True(least.Pages > 0, $"{name}: no pages were reported");
                result[name] = least;
            }

            return result;
        }
    }
}
