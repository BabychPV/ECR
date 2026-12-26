using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The sheet of a month is approved with a methodology result. Then the registry value the methodology reads is changed, or a new version of
/// the methodology is published for that month: the approved result stays, and the month is marked, before and after the next recalculation.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    [Theory(Skip = "TEMP")]
    [InlineData("registry", true)]
    [InlineData("registry", false)]
    [InlineData("version", true)]
    [InlineData("version", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-registry-or-version-changed")]
    public async Task An_approved_result_whose_registry_or_version_changed_stays_and_the_month_is_marked(string changed, bool recalculated)
    {
        var s = await ArrangeAsync(209909, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);
        var (registry, entryId) = await AddFactorAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        // Value 4, factor 2: the approved number is 8. With factor 3, or with the new version, it would be 12.
        var factor = $"REGFIELD(REGFIND(\"{registry}\", \"C1\"), \"FACTOR\")";
        var m = await CreateScriptVersionAsync(u.Author, "NR").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {b.TableCode};\nvar factor = {factor};\noutput OUT_B : t = row.{b.ValueColumn} * factor;")
            .ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":8}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(8m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        // The other sheet stays a draft, so the month is still calculated.
        await ApproveSecondSheetAsync(s, b).ConfigureAwait(true);
        var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);
        Assert.Empty(await StaleMonthsAsync(admin, s).ConfigureAwait(true));

        if (changed == "registry")
        {
            using var keeper = await SignInAsync(app, ["Registry.View", "Registry.EditData"], s, grant: null).ConfigureAwait(true);
            await ChangeFactorAsync(keeper, registry, entryId, "3").ConfigureAwait(true);
        }
        else
        {
            var next = await NewVersionAsync(u.Author, m).ConfigureAwait(true);
            await SaveTextAsync(
                u.Author, next, $"rows from {b.TableCode};\nvar factor = {factor};\noutput OUT_B : t = row.{b.ValueColumn} * (factor + 1);")
                .ConfigureAwait(true);
            await AddGoldenAsync(u.Author, next, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":12}""").ConfigureAwait(true);
            var published = await PublishVersionRawAsync(u.Publisher, next, "2099-02-01").ConfigureAwait(true);
            Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        }

        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        if (recalculated)
        {
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        }

        // The answer of the calculation status is kept for a few seconds.
        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true);
        var stale = await StaleMonthsAsync(admin, s).ConfigureAwait(true);
        Assert.Equal(8m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        // What the number would be: the same month returned to draft and calculated.
        using var approver = await SignInAsync(app, ["Document.View", "Document.Reopen"], s, GrantLevel.Approve).ConfigureAwait(true);
        using var returned = await approver.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/reopen", UriKind.Relative),
            new { sheetDefId = b.Document.SheetDefId, periodKey = s.PeriodKey, reason = "correction" }).ConfigureAwait(true);
        Assert.True(returned.IsSuccessStatusCode, await returned.Content.ReadAsStringAsync().ConfigureAwait(true));
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(12m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        var what = changed == "registry" ? "The registry value was changed from 2 to 3" : "A new version of the methodology was published";
        Assert.True(
            stale.Exists(month => month.StartsWith($"{s.PeriodKey}:", StringComparison.Ordinal)),
            $"{what} after the approval{(recalculated ? ", and the document was recalculated" : string.Empty)}. The approved month shows 8, today "
            + $"it would be 12, and nothing says so: marked months: [{string.Join(", ", stale)}]. {app.ErrorsText}");
    }

    /// <summary>A registry with one entry C1 whose FACTOR is 2.</summary>
    private static async Task<(string Code, long EntryId)> AddFactorAsync(Stand s)
    {
        var code = "ANR_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = s.Builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create(code), Name("factors"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var field = new RegistryFieldDef(registry.Id, EcrCode.Create("FACTOR"), Name("factor"), CellDataType.Decimal, 1);
        var entry = new RegistryEntry(registry.Id, EcrCode.Create("C1"), Name("c1"), 1, DateTime.UtcNow);
        entry.SetOrdinal(1);
        db.AddRange(field, entry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var value = new RegistryValue(entry.Id, field.Id);
        value.Set(CellDataType.Decimal, 2m, null);
        db.RegistryValues.Add(value);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (code, entry.Id);
    }

    private static async Task ChangeFactorAsync(HttpClient client, string code, long entryId, string value)
    {
        var page = await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/registries/{code}/rows?limit=50", UriKind.Relative)).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        var changed = await JsonAsync(
            await client.PostAsJsonAsync(new Uri($"/api/v1/registries/{code}/entries/batch?dryRun=false", UriKind.Relative), new
            {
                items = new object[]
                {
                    new
                    {
                        clientRowId = "r1", op = "upsert", id = entryId,
                        baseVersion = page.GetProperty("items")[0].GetProperty("version").GetString(),
                        values = new Dictionary<string, object?> { ["FACTOR"] = value },
                    },
                },
            }).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        Assert.True(changed.GetProperty("applied").GetBoolean(), changed.ToString());
    }
}
