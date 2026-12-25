using Ecr.Application.Common;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-health-findings-reader: the search box of the findings page looks at what a reader can see, never into the parameters that hold
/// the number of a document (otherwise a hidden number could be confirmed by guessing).
/// </summary>
[Collection("SqlServer")]
public sealed class ConsistencyIssueSearchTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Search_does_not_look_into_document_number_parameters()
    {
        var marker = Guid.NewGuid().ToString("N")[..12];
        var number = (DateTime.UtcNow.Ticks % 900_000_000_000L + 100_000_000_000L).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sourceNumber = (long.Parse(number, System.Globalization.CultureInfo.InvariantCulture) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var envelope = $"{{\"k\":\"consistency.finding.STALE_APPROVED_DEPENDENT\",\"p\":{{\"documentId\":\"{number}\",\"sourceDocumentId\":\"{sourceNumber}\",\"periodKey\":\"{marker}\"}}}}";
        await InsertAsync("STALE_APPROVED_DEPENDENT", envelope).ConfigureAwait(true);
        await InsertAsync("OLD_PLAIN_ROW", $"{marker}-plain old text").ConfigureAwait(true);

        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var reader = new ConsistencyIssueReader(db);

        async Task<int> Found(string text)
            => (await reader.ReadIssuesAsync(null, false, null, text, new CursorRequest(50), CancellationToken.None).ConfigureAwait(true)).Items.Count;

        Assert.Equal(0, await Found(number).ConfigureAwait(true));
        Assert.Equal(0, await Found(sourceNumber).ConfigureAwait(true));
        Assert.Equal(1, await Found(marker + "-plain").ConfigureAwait(true));
        Assert.Equal(2, await Found(marker).ConfigureAwait(true));
        Assert.Single((await reader.ReadIssuesAsync(
            "STALE_APPROVED_DEPENDENT", false, null, marker, new CursorRequest(50), CancellationToken.None).ConfigureAwait(true)).Items);
    }

    /// <summary>The same for the key of a stored recalculation and for the plain text that names a document; other keys and texts are searched.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Search_does_not_look_into_keys_and_texts_that_name_a_document()
    {
        var marker = Guid.NewGuid().ToString("N")[..12];
        var number = (DateTime.UtcNow.Ticks % 900_000_000_000L + 100_000_000_000L).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await InsertAsync(
            "RECALCULATION_UNREADABLE",
            $"{{\"k\":\"consistency.finding.RECALCULATION_UNREADABLE\",\"p\":{{\"intentId\":\"{marker}\",\"key\":\"doc{number}:202603\"}}}}").ConfigureAwait(true);
        await InsertAsync("PERMIT_HISTORY_STALE_VERSION", $"History of document {number} was left on another version.").ConfigureAwait(true);
        await InsertAsync("BROKEN_FK", $"{{\"k\":\"consistency.finding.BROKEN_FK\",\"p\":{{\"key\":\"FK_{marker}\"}}}}").ConfigureAwait(true);

        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var reader = new ConsistencyIssueReader(db);

        async Task<int> Found(string text)
            => (await reader.ReadIssuesAsync(null, false, null, text, new CursorRequest(50), CancellationToken.None).ConfigureAwait(true)).Items.Count;

        Assert.Equal(0, await Found(number).ConfigureAwait(true));
        Assert.Equal(1, await Found("FK_" + marker).ConfigureAwait(true));
        Assert.Equal(2, await Found(marker).ConfigureAwait(true));
        Assert.NotEqual(0, await Found("PERMIT_HISTORY_STALE").ConfigureAwait(true));
    }

    // Record 0: no real record has this number, so a test that looks for its own record by number does not find these.
    private async Task InsertAsync(string rule, string message)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT aud.ConsistencyIssue (DetectedAt, Severity, RuleCode, EntityType, EntityId, Message, PeriodKey)
            VALUES (SYSUTCDATETIME(), 2, @rule, N'aud.Probe', 0, @message, NULL);
            """;
        command.Parameters.AddWithValue("@rule", rule);
        command.Parameters.AddWithValue("@message", message);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
