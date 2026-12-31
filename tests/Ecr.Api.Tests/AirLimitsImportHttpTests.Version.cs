// tests/Ecr.Api.Tests/AirLimitsImportHttpTests.Version.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Permits.AirLimits;
using Ecr.Application.RegistryImport;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F418: an import of limits does not write over what someone else changed after the file was checked.</summary>
public sealed partial class AirLimitsImportHttpTests
{
    /// <summary>A limit or a source is changed by hand between the check of the file and the import: the source is named, the change stays.</summary>
    /// <remarks>Mutation: leave out the comparison with <c>baseVersion</c> in <c>RegistryImportService.CommitAsync</c>.</remarks>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task A_value_changed_after_the_check_is_named_and_kept(bool otherType, bool ofSource)
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var file = Small(Synthetic.Bytes, 5);
        var (permit, region) = await ImportedAsync(app, client, file, otherType);
        var options = await CheckedAsync(app, client, permit, region, file);

        var source = (await CardAsync(app, client, permit)).GetProperty("sources").EnumerateArray().First(s => s.GetProperty("substances").GetArrayLength() > 0);
        await ChangeAsync(app, client, permit, source, ofSource, otherType);
        var changed = await CardAsync(app, client, permit);

        using (var refused = await PostFileAsync(client, Apply(permit), file, options))
        {
            var text = await refused.Content.ReadAsStringAsync();
            Assert.True(refused.StatusCode == HttpStatusCode.Conflict, $"{refused.StatusCode}: {text}");
            using var error = JsonDocument.Parse(text);
            Assert.Equal(RegistryImportKeys.RowsChanged, error.RootElement.GetProperty("messageKey").GetString());
            Assert.Equal(source.GetProperty("naeCode").GetString(), error.RootElement.GetProperty("keys").GetString());
            Assert.Equal("1", error.RootElement.GetProperty("count").GetString());
        }

        Assert.Equal(changed.GetRawText(), (await CardAsync(app, client, permit)).GetRawText());

        // Checked again, the person has seen the change: the import goes through.
        _ = await ApplyBytesAsync(app, client, permit, file, await CheckedAsync(app, client, permit, region, file));
        Assert.NotEqual(changed.GetRawText(), (await CardAsync(app, client, permit)).GetRawText());
    }

    /// <summary>A change of the limits of one permit does not stand in the way of the import into another one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task A_change_of_another_permit_does_not_refuse()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var file = Small(Synthetic.Bytes, 3);
        var (permit, region) = await ImportedAsync(app, client, file, otherType: false);
        var (other, _) = await ImportedAsync(app, client, file, otherType: false);
        var options = await CheckedAsync(app, client, permit, region, file);

        await ChangeAsync(app, client, other, (await CardAsync(app, client, other)).GetProperty("sources")[0], ofSource: true, otherType: false);

        _ = await ApplyBytesAsync(app, client, permit, file, options);
    }

    /// <summary>
    /// The change is committed after the import has read and compared, right before it writes: it waits at the definition of the table and looks again.
    /// Also without a version from the client.
    /// </summary>
    /// <remarks>Mutation: leave out <c>plan.RequireSame</c> in <c>AirLimitsImportTarget</c>.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task A_value_changed_while_the_import_waits_is_named_too(bool withVersion)
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        var file = Small(Synthetic.Bytes, 3);
        var (permit, region) = await ImportedAsync(app, client, file, otherType: false);
        object options = withVersion ? await CheckedAsync(app, client, permit, region, file) : new { region, area = "OFFSHORE" };
        var before = await CardAsync(app, client, permit);
        var source = before.GetProperty("sources")[0];

        await using var db = new EcrDbContext(Options());
        await db.Database.OpenConnectionAsync();
        var session = await db.Database.SqlQueryRaw<int>("SELECT CAST(@@SPID AS int) AS Value").SingleAsync();
        await using var change = await db.Database.BeginTransactionAsync();
        // By the number, as a save does: a search by the code would be answered, and locked, by the index of the codes alone.
        var code = before.GetProperty("sourcesRegistryCode").GetString();
        var table = await db.RegistryDefs.Where(d => d.Code == code).Select(d => d.Id).SingleAsync();
        await db.Database.ExecuteSqlAsync($"DECLARE @v int; SELECT @v = DefinitionVersion FROM cfg.RegistryDef WITH (UPDLOCK, HOLDLOCK) WHERE Id = {table}");
        var import = PostFileAsync(client, Apply(permit), file, options);
        await WaitsForAsync(session, import);

        // Any write of the record gives it a new version.
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"UPDATE dic.RegistryEntry SET IsDeleted = IsDeleted WHERE Id = {source.GetProperty("id").GetInt64()}"));
        await change.CommitAsync();

        await AssertErrorAsync(app, await import, HttpStatusCode.Conflict, RegistryImportKeys.RowsChanged);
        Assert.Equal(
            before.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("id").GetInt64()).Order(),
            (await CardAsync(app, client, permit)).GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("id").GetInt64()).Order());
    }

    /// <summary>The comparison reads nothing of its own for each source: only the rows that are written add commands, in portions.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F418")]
    public async Task A_refused_import_costs_the_same_for_one_source_and_for_a_hundred()
    {
        await PrepareAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, Admin);
        using var counter = new SqlClientCommandCounter();
        _ = await RefusedAsync(1);
        var one = await RefusedAsync(1);
        var many = await RefusedAsync(100);

        counter.AssertObserved();
        Assert.True(one == many, $"1 source: {one} commands, 100: {many}");

        async Task<int> RefusedAsync(int sources)
        {
            var file = Small(Synthetic.Bytes, sources);
            var (permit, region) = await ImportedAsync(app, client, file, otherType: false);
            var options = await CheckedAsync(app, client, permit, region, file);
            await ChangeAsync(app, client, permit, (await CardAsync(app, client, permit)).GetProperty("sources")[0], ofSource: true, otherType: false);
            counter.Tally.Reset();
            await AssertErrorAsync(app, await PostFileAsync(client, Apply(permit), file, options), HttpStatusCode.Conflict, RegistryImportKeys.RowsChanged);
            return counter.Tally.Snapshot().Total;
        }
    }

    private static async Task<(long Permit, string Region)> ImportedAsync(EcrApiFactory app, HttpClient client, byte[] file, bool otherType)
    {
        var region = NewRegion();
        var permit = await NewPermitAsync(client, app);
        if (otherType)
        {
            var type = await CopyOfAirAsync(app, client);
            permit = (await ReadAsync(app, await client.PostAsJsonAsync(
                new Uri("/api/v1/permits", UriKind.Relative),
                new { typeCode = type, number = $"OT-{type}", validFrom = "2026-01-01", validTo = "2031-01-01" }))).GetProperty("id").GetInt64();
        }

        var resolutions = await ResolveAsync(app, client, permit, region, "OFFSHORE", file);
        _ = await ApplyBytesAsync(app, client, permit, file, new { region, area = "OFFSHORE", resolutions });
        return (permit, region);
    }

    /// <summary>The check of the file, and the import made from it.</summary>
    private static async Task<object> CheckedAsync(EcrApiFactory app, HttpClient client, long permit, string region, byte[] file)
    {
        var preview = (await ReadAsync(app, await PostFileAsync(client, Preview(permit), file, new { region, area = "OFFSHORE" }))).GetProperty("preview");
        var version = preview.GetProperty("baseVersion").GetString();
        Assert.False(string.IsNullOrEmpty(version));
        return new { region, area = "OFFSHORE", expectedFingerprint = preview.GetProperty("fingerprint").GetString(), baseVersion = version };
    }

    /// <summary>Someone edits a source, or its first substance, in the table of the card.</summary>
    private static async Task ChangeAsync(EcrApiFactory app, HttpClient client, long permit, JsonElement source, bool ofSource, bool otherType)
    {
        var card = await CardAsync(app, client, permit);
        var registry = card.GetProperty(ofSource ? "sourcesRegistryCode" : "substancesRegistryCode").GetString();
        var column = ofSource ? AirLimitsSchema.SourceName : AirLimitsSchema.TonsPerYear;
        var values = new Dictionary<string, object?>
        {
            [otherType ? "Z" + column.Replace("_", string.Empty, StringComparison.Ordinal) : column] = ofSource ? "Changed by hand" : 1.25m,
        };
        var id = (ofSource ? source : source.GetProperty("substances")[0]).GetProperty("id").GetInt64();
        var saved = await ReadAsync(app, await client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{registry}/entries/batch?dryRun=false", UriKind.Relative),
            new { items = new[] { new { clientRowId = "r1", op = "upsert", id, code = (string?)null, baseVersion = (string?)null, values } } },
            Web));
        Assert.True(saved.GetProperty("applied").GetBoolean(), saved.GetRawText());
    }

    /// <summary>Until a session of the server waits for the lock of this one.</summary>
    private async Task WaitsForAsync(int session, Task<HttpResponseMessage> import)
    {
        await using var db = new EcrDbContext(Options());
        for (var i = 0; i < 600; i++)
        {
            Assert.False(import.IsCompleted, "the import did not wait");
            if (await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = {session}").SingleAsync() > 0)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail(string.Create(CultureInfo.InvariantCulture, $"nobody waited for session {session}"));
    }
}
