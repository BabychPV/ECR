using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F405: the version of a record has to move with every change. The start of a transaction does not: a clock set back, one millisecond, or simply a
/// transaction that began earlier and was committed later all leave it where it was.
/// </summary>
/// <remarks>Mutation: compare the moments instead of the numbers in <c>RegistryRowStamp</c> - the first test is red.</remarks>
public sealed partial class RegistryBatchHttpTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_change_with_an_older_start_than_the_opened_version_refuses_the_save()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeModeManual);
        var id = await CreateAsync(client, fixture, "E1", "10");
        Assert.Equal(HttpStatusCode.OK, (await SaveFormAsync(client, fixture, id, null, "5")).Status);
        await Task.Delay(20);

        // Another writer begins, and is committed only after the form was saved and opened again.
        await using var other = new SqlConnection(sql.ConnectionString);
        await other.OpenAsync();
        await using var transaction = (SqlTransaction)await other.BeginTransactionAsync();
        await ExecuteAsync(other, transaction, "SELECT COUNT(*) FROM dic.RegistryValue WHERE RegistryEntryId = @id;", id);
        await Task.Delay(20);
        var (saved, savedBody) = await SaveFormAsync(client, fixture, id, null, new() { ["en"] = "Entry" }, new() { ["STREAM"] = "11" });
        Assert.True(saved == HttpStatusCode.OK, $"{saved}: {savedBody}\n{app.ErrorsText}");
        var opened = await FormVersionAsync(client, fixture, id);
        await ExecuteAsync(other, transaction, "UPDATE dic.RegistryValue SET ValueNumeric = 7 WHERE RegistryEntryId = @id AND ValueNumeric IS NOT NULL;", id);
        await transaction.CommitAsync();

        var (status, body) = await SaveFormAsync(client, fixture, id, opened, "8");

        Assert.True(status == HttpStatusCode.Conflict, $"{status}: {body}\n{app.ErrorsText}");
        Assert.Equal("ECR-REG-4093", body.GetProperty("errorCode").GetString());
        Assert.Equal(7m, await TemperatureAsync(id));
    }

    /// <summary>A page that stayed open during the update sends a version of the old kind: the clear refusal, in the form and in the grid.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_version_given_out_before_the_update_is_refused_in_words()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeModeManual);
        var id = await CreateAsync(client, fixture, "E1", "10");
        var old = await OldVersionAsync(id);

        var (form, formBody) = await SaveFormAsync(client, fixture, id, old, "8");
        Assert.True(form == HttpStatusCode.Conflict, $"{form}: {formBody}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-REG-4093.entryChanged", formBody.GetProperty("messageKey").GetString());

        var (dates, datesBody) = await SaveValidityAsync(client, fixture, id, old, "2026-02-01", null);
        Assert.True(dates == HttpStatusCode.Conflict, $"{dates}: {datesBody}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-REG-4093.entryChanged", datesBody.GetProperty("messageKey").GetString());

        var (grid, gridBody) = await BatchAsync(client, fixture, dryRun: false, Upsert("r1", id, old, ("T_C", "8")));
        Assert.True(grid == HttpStatusCode.OK, $"{grid}: {gridBody}\n{app.ErrorsText}");
        Assert.False(gridBody.GetProperty("applied").GetBoolean());
        Assert.Equal("err.ECR-REG-4093.entryChanged", Rows(gridBody)[0].GetProperty("errors")[0].GetProperty("messageKey").GetString());
    }

    private const Ecr.Domain.Enums.RegistryCodeMode RegistryCodeModeManual = Ecr.Domain.Enums.RegistryCodeMode.Manual;

    /// <summary>What the server gave out before: eight bytes of the newest start of the record and its values.</summary>
    private async Task<string> OldVersionAsync(long id)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var start = (DateTime)(await ExecuteAsync(connection, null, """
            SELECT MAX(s) FROM (SELECT PeriodStart AS s FROM dic.RegistryEntry WHERE Id = @id
                                UNION ALL SELECT PeriodStart FROM dic.RegistryValue WHERE RegistryEntryId = @id) AS x;
            """, id))!;
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, start.Ticks);
        return Convert.ToBase64String(bytes);
    }

    private static async Task<object?> ExecuteAsync(SqlConnection connection, SqlTransaction? transaction, string text, long id)
    {
        await using var command = new SqlCommand(text, connection, transaction);
        command.Parameters.AddWithValue("@id", checked((int)id));
        return await command.ExecuteScalarAsync();
    }
}
