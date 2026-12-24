// tests/Ecr.Api.Tests/TableOpenedWithoutRepeatedReadsTests.cs
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.TestKit;
using Xunit;
using static Ecr.Api.Tests.PagedOpenLoadKit;

namespace Ecr.Api.Tests;

/// <summary>One request that opens a table asks the database for the same thing once.</summary>
[Collection("SqlServer")]
public sealed class TableOpenedWithoutRepeatedReadsTests(SqlServerFixture sql)
{
    [Theory]
    [InlineData("")]
    [InlineData("?rows=0")]
    [InlineData("?rows=10")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-open-table-once")]
    public async Task No_command_runs_twice_with_the_same_values(string query)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await SeedDocumentAsync(builder, rows: 40, columns: 5).ConfigureAwait(true);
        var user = Assert.Single(await NewUsersAsync(builder, [document], 1).ConfigureAwait(true));
        using var app = NewHost(sql);
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        var url = string.Create(CultureInfo.InvariantCulture,
            $"/api/v1/documents/{document.DocumentId}/tables/{document.TableInstanceId}/compact{query}");
        await GetAsync(app, client, url).ConfigureAwait(true);

        var commands = new List<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(Key(command));
            }

            return true;
        });
        Measuring.Value = new StrongBox<bool>(true);
        try
        {
            await GetAsync(app, client, url).ConfigureAwait(true);
        }
        finally
        {
            Measuring.Value = null;
        }

        counter.AssertObserved();
        var repeated = commands.GroupBy(c => c, StringComparer.Ordinal).Where(g => g.Count() > 1).ToList();
        Assert.True(repeated.Count == 0,
            $"{repeated.Count} of {commands.Count} commands ran again:\n{string.Join("\n---\n", repeated.Select(g => $"{g.Count()} x {g.Key}"))}");
    }

    private static string Key(DbCommand command)
        => string.Join(' ', command.CommandText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
           + " | " + string.Join("; ", command.Parameters.Cast<DbParameter>().Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.ParameterName}={p.Value}")));
}
