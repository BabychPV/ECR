using System.Net;
using System.Text;
using System.Text.Json;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F404: a file is applied to the records its check has shown. One that was changed in between is left as it is and named; the other rows go in.
/// </summary>
/// <remarks>Mutation: leave out the comparison in <c>ImportRegistryEntriesHandler</c> - all red.</remarks>
public sealed partial class RegistryBatchHttpTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_record_changed_after_the_check_of_the_file_is_named_and_the_others_are_written()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeModeManual);
        var ids = new Dictionary<string, long>();
        foreach (var (code, stream) in new[] { ("CHANGED", "1"), ("FREE", "2"), ("SAME", "3"), ("EQUAL", "4"), ("GONE", "5") })
        {
            ids[code] = await CreateAsync(client, fixture, code, stream);
            await SetTemperatureAsync(client, fixture, ids[code], "1");
        }

        // SAME brings what is stored already: the check of the file has nothing to show for it.
        var file = File(fixture, ("CHANGED", "1", "20"), ("FREE", "2", "20"), ("SAME", "3", "1"), ("EQUAL", "4", "20"), ("GONE", "5", "20"), ("NEW", "6", "20"));
        var check = await ImportAsync(client, fixture, file, dryRun: true, null);
        Assert.Equal(0, check.GetProperty("errors").GetArrayLength());

        // Meanwhile somebody else changes two records, types the value of the file into the third, deletes one and creates the new one.
        await SetTemperatureAsync(client, fixture, ids["CHANGED"], "7");
        await SetTemperatureAsync(client, fixture, ids["SAME"], "7");
        await SetTemperatureAsync(client, fixture, ids["EQUAL"], "20");
        var (deleted, _) = await BatchAsync(client, fixture, dryRun: false, new { clientRowId = "d", op = "delete", id = ids["GONE"] });
        Assert.Equal(HttpStatusCode.OK, deleted);
        ids["NEW"] = await CreateAsync(client, fixture, "NEW", "6");
        await SetTemperatureAsync(client, fixture, ids["NEW"], "7");

        var report = await ImportAsync(client, fixture, file, dryRun: false, BaseVersions(check));

        Assert.Equal(7m, await TemperatureAsync(ids["CHANGED"]));
        Assert.Equal(20m, await TemperatureAsync(ids["FREE"]));
        Assert.Equal(7m, await TemperatureAsync(ids["SAME"]));
        Assert.Equal(20m, await TemperatureAsync(ids["EQUAL"]));
        Assert.Equal(7m, await TemperatureAsync(ids["NEW"]));
        Assert.True(report.GetProperty("applied").GetBoolean(), report.ToString());
        Assert.Equal(1, report.GetProperty("updated").GetInt32());
        Assert.Equal(0, report.GetProperty("errors").GetArrayLength());
        Assert.Equal(["2:CHANGED", "4:SAME", "6:GONE", "7:NEW"], Conflicts(report, fixture));

        // The file is checked again: the person has seen the values of the others, and it is written.
        var again = await ImportAsync(client, fixture, File(fixture, ("CHANGED", "1", "20")), dryRun: true, null);
        var applied = await ImportAsync(client, fixture, File(fixture, ("CHANGED", "1", "20")), dryRun: false, BaseVersions(again));
        Assert.True(applied.GetProperty("applied").GetBoolean(), applied.ToString());
        Assert.Equal(20m, await TemperatureAsync(ids["CHANGED"]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_file_with_nothing_but_changed_records_writes_nothing_and_names_them()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeModeManual);
        var id = await CreateAsync(client, fixture, "E1", "1");
        await SetTemperatureAsync(client, fixture, id, "1");
        var file = File(fixture, ("E1", "1", "20"));
        var check = await ImportAsync(client, fixture, file, dryRun: true, null);
        await SetTemperatureAsync(client, fixture, id, "7");
        var before = await SnapshotAsync(fixture);

        var report = await ImportAsync(client, fixture, file, dryRun: false, BaseVersions(check));

        Assert.Equal(before, await SnapshotAsync(fixture));
        Assert.False(report.GetProperty("applied").GetBoolean(), report.ToString());
        Assert.Equal(["2:E1"], Conflicts(report, fixture));
        Assert.Equal(0, report.GetProperty("changes").GetArrayLength());

        // A record deleted before the check is not "changed since": applying the file gives the reason the check gave.
        Assert.Equal(HttpStatusCode.OK, (await BatchAsync(client, fixture, dryRun: false, new { clientRowId = "d", op = "delete", id })).Status);
        var refused = await ImportAsync(client, fixture, file, dryRun: true, null);
        var applied = await ImportAsync(client, fixture, file, dryRun: false, BaseVersions(refused));
        Assert.Equal("err.ECR-REG-0409.entryCodeTaken", refused.GetProperty("errors")[0].GetProperty("messageKey").GetString());
        Assert.Equal("err.ECR-REG-0409.entryCodeTaken", applied.GetProperty("errors")[0].GetProperty("messageKey").GetString());
        Assert.Empty(Conflicts(applied, fixture));
    }

    /// <summary>The record is deleted in every gap between two questions of the import, one after another: no value gets into it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_record_deleted_while_the_file_is_read_gets_no_value()
    {
        var between = new BetweenRegistryReads();
        using var app = Watched(between);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeModeManual);
        var written = new List<string>();
        var question = 1;
        for (; question < 20; question++)
        {
            var code = $"D{question}";
            var stream = $"{question}";
            var id = await CreateAsync(client, fixture, code, stream);
            await SetTemperatureAsync(client, fixture, id, "1");
            var file = File(fixture, (code, stream, "20"));
            var check = await ImportAsync(client, fixture, file, dryRun: true, null);
            between.Before(question, async () =>
                Assert.Equal(HttpStatusCode.OK, (await BatchAsync(client, fixture, dryRun: false, new { clientRowId = "d", op = "delete", id })).Status));

            var report = await ImportAsync(client, fixture, file, dryRun: false, BaseVersions(check));
            if (!between.Saved())
            {
                break;
            }

            if (await TemperatureAsync(id) != 1m || Conflicts(report, fixture) is not [var one] || one != $"2:{code}")
            {
                written.Add($"question {question}: {await TemperatureAsync(id)}, {report}");
            }
        }

        Assert.True(question > 3, $"only {question - 1} gaps");
        Assert.True(written.Count == 0, string.Join('\n', written));
    }

    /// <summary>The same for a row without a code, applied without a check: only the key leads to the record.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_record_found_by_its_key_and_deleted_while_the_file_is_read_gets_no_value()
    {
        var between = new BetweenRegistryReads();
        using var app = Watched(between);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(Ecr.Domain.Enums.RegistryCodeMode.Auto);
        var written = new List<string>();
        var question = 1;
        for (; question < 20; question++)
        {
            var (status, body) = await BatchAsync(client, fixture, dryRun: false,
                new { clientRowId = "k", op = "upsert", values = new Dictionary<string, object?> { ["STREAM"] = $"{question}", ["T_C"] = "1" } });
            Assert.True(status == HttpStatusCode.OK && body.GetProperty("applied").GetBoolean(), $"{status}: {body}");
            var id = Rows(body)[0].GetProperty("entryId").GetInt64();
            between.Before(question, async () =>
                Assert.Equal(HttpStatusCode.OK, (await BatchAsync(client, fixture, dryRun: false, new { clientRowId = "d", op = "delete", id })).Status));

            var report = await ImportAsync(client, fixture, $"code,STREAM,T_C\n,{question},20\n", dryRun: false, null);
            if (!between.Saved())
            {
                Assert.Equal(20m, await TemperatureAsync(id));
                break;
            }

            if (await TemperatureAsync(id) != 1m || report.GetProperty("updated").GetInt32() != 0)
            {
                written.Add($"question {question}: {await TemperatureAsync(id)}, {report}");
            }
        }

        Assert.True(question > 2, $"only {question - 1} gaps");
        Assert.True(written.Count == 0, string.Join('\n', written));
    }

    private static string File(Fixture fixture, params (string Code, string Stream, string Temperature)[] rows)
        => "code,STREAM,T_C\n" + string.Concat(rows.Select(r => $"{r.Code}{fixture.Tag},{r.Stream},{r.Temperature}\n"));

    private static string BaseVersions(JsonElement check)
        => check.TryGetProperty("baseVersions", out var versions) ? versions.GetString() ?? string.Empty : string.Empty;

    /// <summary>Row and code of every record that was left as it is; each with the text that says why.</summary>
    private static string[] Conflicts(JsonElement report, Fixture fixture)
    {
        Assert.True(report.TryGetProperty("conflicts", out var conflicts), report.ToString());
        return
        [
            .. conflicts.EnumerateArray().Select(c =>
            {
                Assert.Equal("err.ECR-REG-4093.importRowChanged", c.GetProperty("messageKey").GetString());
                return $"{c.GetProperty("row").GetInt32()}:{c.GetProperty("key").GetString()!.Replace(fixture.Tag, string.Empty, StringComparison.Ordinal)}";
            }),
        ];
    }

    private static async Task SetTemperatureAsync(HttpClient client, Fixture fixture, long id, string temperature)
    {
        var (status, body) = await BatchAsync(client, fixture, dryRun: false, Upsert("t", id, null, ("T_C", temperature)));
        Assert.True(status == HttpStatusCode.OK && body.GetProperty("applied").GetBoolean(), $"{status}: {body}");
    }

    private static async Task<JsonElement> ImportAsync(HttpClient client, Fixture fixture, string csv, bool dryRun, string? baseVersions)
    {
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        form.Add(file, "file", "rows.csv");
        using var versions = new StringContent(baseVersions ?? string.Empty);
        if (baseVersions is not null)
        {
            form.Add(versions, "baseVersions");
        }

        var response = await client.PostAsync(
            new Uri($"/api/v1/registries/{fixture.Code}/entries/import?dryRun={(dryRun ? "true" : "false")}", UriKind.Relative), form);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
