// tests/Ecr.Api.Tests/RegistryBatchHttpTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// <c>POST /api/v1/registries/{code}/entries/batch</c> — пакетний запис рядків довідника з
/// <c>dryRun</c>, наскрізь через HTTP і SQL Server (RT-14, FEATURE-REGISTRY-TABLES §4.3, §7.1, <c>D-166</c>).
/// </summary>
/// <remarks>
/// Мутаційні докази (§9.2):
/// <list type="bullet">
/// <item>без <c>RetireMovedRowsAsync</c> у службі ключів → <see cref="Обмін_ключами_в_пакеті"/> отримує
/// 409 <c>keyTakenConcurrently</c> від <c>UX_RegistryEntryKey_Live</c>;</item>
/// <item><c>dryRun</c> без відкату → <see cref="DryRun_не_змінює_ревізію"/> червоний (записи й ревізія);
/// <c>PlaceholderAutoCodes = false</c> → той самий тест червоний на послідовності;</item>
/// <item>без звірки <c>baseVersion</c> → <see cref="Застарілий_baseVersion_дає_entryChanged_і_нічого_не_пише"/> червоний.</item>
/// </list>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class RegistryBatchHttpTests(SqlServerFixture sql)
{
    private const string Password = "Api-Registry-Batch-2026!";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-8.15")]
    public async Task Обмін_ключами_в_пакеті()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);

        var e1 = await CreateAsync(client, fixture, "E1", "10");
        var e2 = await CreateAsync(client, fixture, "E2", "20");
        var versions = await VersionsAsync(client, fixture);

        // E1: 10 → 20, E2: 20 → 10. Кінцевий стан унікальний, але перший же UPDATE одним проходом
        // порушив би UX_RegistryEntryKey_Live — звідси дві фази (§4.3).
        var (status, body) = await BatchAsync(client, fixture, dryRun: false,
            Upsert("r1", e1, versions[e1], ("STREAM", "20")),
            Upsert("r2", e2, versions[e2], ("STREAM", "10")));

        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
        Assert.True(body.GetProperty("applied").GetBoolean(), body.ToString());
        Assert.Equal(["updated", "updated"], Statuses(body));
        Assert.All(Rows(body), r => Assert.False(string.IsNullOrEmpty(r.GetProperty("version").GetString())));

        await using var db = new EcrDbContext(Options());
        var live = await db.RegistryEntryKeys.AsNoTracking()
            .Where(k => k.RegistryKeyDefId == fixture.KeyDefId && k.IsLive).ToListAsync();
        Assert.Equal(2, live.Count);
        Assert.Equal(Hash("20"), live.Single(k => k.RegistryEntryId == e1).KeyHash);
        Assert.Equal(Hash("10"), live.Single(k => k.RegistryEntryId == e2).KeyHash);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-8.15")]
    public async Task Видалення_звільняє_ключ_для_нового_запису_того_самого_пакета()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);

        var old = await CreateAsync(client, fixture, "OLD", "30");
        await CreateAsync(client, fixture, "OTHER", "40");

        var (status, body) = await BatchAsync(client, fixture, dryRun: false,
            new { clientRowId = "d", op = "delete", id = old },
            new { clientRowId = "n", op = "upsert", code = $"NEW{fixture.Tag}", values = new Dictionary<string, object?> { ["STREAM"] = "30" } },

            // Ключ запису поза пакетом — помилка рядка, а не 409 на весь пакет.
            new { clientRowId = "x", op = "upsert", code = $"X{fixture.Tag}", values = new Dictionary<string, object?> { ["STREAM"] = "40" } });

        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
        Assert.False(body.GetProperty("applied").GetBoolean());
        Assert.Equal(["deleted", "added", "error"], Statuses(body));
        var error = Rows(body)[2].GetProperty("errors")[0];
        Assert.Equal("ECR-REG-4092", error.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-REG-4092.keyTaken", error.GetProperty("messageKey").GetString());
        Assert.Equal($"OTHER{fixture.Tag}", error.GetProperty("params").GetProperty("entryCode").GetString());

        // Без рядка-порушника той самий пакет записується: ключ видаленого вільний уже в цій транзакції.
        var (again, applied) = await BatchAsync(client, fixture, dryRun: false,
            new { clientRowId = "d", op = "delete", id = old },
            new { clientRowId = "n", op = "upsert", code = $"NEW{fixture.Tag}", values = new Dictionary<string, object?> { ["STREAM"] = "30" } });

        Assert.True(again == HttpStatusCode.OK && applied.GetProperty("applied").GetBoolean(), $"{again}: {applied}\n{app.ErrorsText}");
        Assert.True(Rows(applied)[1].GetProperty("entryId").GetInt64() > 0);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task DryRun_не_змінює_ревізію()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Auto);

        // Перший запис — справжнім пакетом: авто-код і Id нового запису доходять до звіту.
        var (created, first) = await BatchAsync(client, fixture, dryRun: false,
            new { clientRowId = "a", op = "upsert", values = new Dictionary<string, object?> { ["STREAM"] = "1" } });
        Assert.True(created == HttpStatusCode.OK && first.GetProperty("applied").GetBoolean(), $"{created}: {first}\n{app.ErrorsText}");
        var id = Rows(first)[0].GetProperty("entryId").GetInt64();

        var before = await SnapshotAsync(fixture);

        var (status, body) = await BatchAsync(client, fixture, dryRun: true,
            Upsert("u", id, baseVersion: null, ("STREAM", "2"), ("T_C", "1.5")),
            new { clientRowId = "n", op = "upsert", values = new Dictionary<string, object?> { ["STREAM"] = "3" } });

        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
        Assert.False(body.GetProperty("applied").GetBoolean());
        Assert.True(body.GetProperty("dryRun").GetBoolean());
        Assert.Equal(["updated", "added"], Statuses(body));

        // Id нового запису після відкату вигаданий — його немає у звіті.
        Assert.Equal(JsonValueKind.Null, Rows(body)[1].GetProperty("entryId").ValueKind);

        Assert.Equal(before, await SnapshotAsync(fixture));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Застарілий_baseVersion_дає_entryChanged_і_нічого_не_пише()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);

        var e1 = await CreateAsync(client, fixture, "E1", "10");
        var e2 = await CreateAsync(client, fixture, "E2", "20");
        var opened = await VersionsAsync(client, fixture);

        // Хтось інший змінив E1 після того, як сітка його прочитала (PeriodStart — datetime2(3)).
        await Task.Delay(20);
        var (changed, _) = await BatchAsync(client, fixture, dryRun: false, Upsert("other", e1, null, ("T_C", "7")));
        Assert.Equal(HttpStatusCode.OK, changed);

        var before = await SnapshotAsync(fixture);
        var (status, body) = await BatchAsync(client, fixture, dryRun: false,
            Upsert("r1", e1, opened[e1], ("T_C", "8")),
            Upsert("r2", e2, opened[e2], ("T_C", "9")));

        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
        Assert.False(body.GetProperty("applied").GetBoolean());
        Assert.Equal(["error", "updated"], Statuses(body));
        var error = Rows(body)[0].GetProperty("errors")[0];
        Assert.Equal("ECR-REG-4093", error.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-REG-4093.entryChanged", error.GetProperty("messageKey").GetString());
        Assert.Equal($"E1{fixture.Tag}", error.GetProperty("params").GetProperty("entryCode").GetString());

        // Помилка одного рядка — не записано й другого.
        Assert.Equal(before, await SnapshotAsync(fixture));
    }

    /// <summary>D01: two people open the form of one record; the second save does not replace what the first one saved.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_second_of_two_forms_of_one_record_is_refused_and_the_first_change_stays()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var id = await CreateAsync(client, fixture, "E1", "10");

        // Both forms are opened before either is saved.
        var opened = await FormVersionAsync(client, fixture, id);
        await Task.Delay(20);

        var (first, firstBody) = await SaveFormAsync(client, fixture, id, opened, "7");
        Assert.True(first == HttpStatusCode.OK, $"{first}: {firstBody}\n{app.ErrorsText}");

        var (second, secondBody) = await SaveFormAsync(client, fixture, id, opened, "8");
        Assert.True(second == HttpStatusCode.Conflict, $"{second}: {secondBody}\n{app.ErrorsText}");
        Assert.Equal("ECR-REG-4093", secondBody.GetProperty("errorCode").GetString());
        // The refusal names the field both have changed.
        Assert.Equal("err.ECR-REG-4093.entryFieldsChanged", secondBody.GetProperty("messageKey").GetString());
        Assert.Equal("T", secondBody.GetProperty("fieldNames").GetString());
        Assert.Equal(7m, await TemperatureAsync(id));

        // Opened again, the same change is saved.
        var (again, againBody) = await SaveFormAsync(client, fixture, id, await FormVersionAsync(client, fixture, id), "8");
        Assert.True(again == HttpStatusCode.OK, $"{again}: {againBody}\n{app.ErrorsText}");
        Assert.Equal(8m, await TemperatureAsync(id));
    }

    /// <summary>
    /// D01: two people open the form of one record and change different fields. Both changes stay, the untouched name in the second form
    /// does not go back over the new one, and no one is asked to type again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Two_forms_of_one_record_with_different_fields_are_both_saved()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var id = await CreateAsync(client, fixture, "E1", "10");
        await SaveFormAsync(client, fixture, id, await FormVersionAsync(client, fixture, id), "5");

        var opened = await FormVersionAsync(client, fixture, id);
        await Task.Delay(20);

        var (first, firstBody) = await SaveFormAsync(
            client, fixture, id, opened, new() { ["en"] = "Renamed", ["ru"] = "Second name" }, new() { ["T_C"] = "7" });
        Assert.True(first == HttpStatusCode.OK, $"{first}: {firstBody}\n{app.ErrorsText}");

        var (second, secondBody) = await SaveFormAsync(
            client, fixture, id, opened, new() { ["en"] = "Entry" }, new() { ["STREAM"] = "11" });
        Assert.True(second == HttpStatusCode.OK, $"{second}: {secondBody}\n{app.ErrorsText}");

        await using var db = new EcrDbContext(Options());
        var saved = await db.RegistryEntries.AsNoTracking().SingleAsync(e => e.Id == id);
        Assert.Equal("Renamed", saved.DisplayL10n.Get("en"));
        Assert.Equal("Second name", saved.DisplayL10n.Get("ru"));
        Assert.Equal(7m, await TemperatureAsync(id));
        Assert.Equal("11", await db.RegistryValues.AsNoTracking()
            .Where(v => v.RegistryEntryId == id && v.ValueString != null).Select(v => v.ValueString).SingleAsync());

        // The name is a field like the others: a third form of that time cannot replace the new one. The stream it carries is the one that is
        // there already, so nobody loses anything by it.
        var (third, thirdBody) = await SaveFormAsync(client, fixture, id, opened, new() { ["en"] = "Another" }, new() { ["STREAM"] = "11" });
        Assert.True(third == HttpStatusCode.Conflict, $"{third}: {thirdBody}\n{app.ErrorsText}");
        Assert.Equal("Name", thirdBody.GetProperty("fieldNames").GetString());

        // Two people correct the same number to the same value: there is nothing to choose between.
        var (same, sameBody) = await SaveFormAsync(client, fixture, id, opened, new(), new() { ["T_C"] = "7.0" });
        Assert.True(same == HttpStatusCode.OK, $"{same}: {sameBody}\n{app.ErrorsText}");
        Assert.Equal(7m, await TemperatureAsync(id));
    }

    /// <summary>D01: different fields of one record, both saves on their way at the same moment - both changes stay.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Two_saves_of_different_fields_at_the_same_moment_are_both_kept()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var id = await CreateAsync(client, fixture, "E1", "10");
        await SaveFormAsync(client, fixture, id, await FormVersionAsync(client, fixture, id), "5");
        var opened = await FormVersionAsync(client, fixture, id);
        await Task.Delay(20);

        var saves = await Task.WhenAll(
            SaveFormAsync(client, fixture, id, opened, "7"),
            SaveFormAsync(client, fixture, id, opened, new() { ["en"] = "Entry" }, new() { ["STREAM"] = "11" }));

        Assert.All(saves, s => Assert.True(s.Status == HttpStatusCode.OK, $"{s.Status}: {s.Body}\n{app.ErrorsText}"));
        Assert.Equal(7m, await TemperatureAsync(id));
        await using var db = new EcrDbContext(Options());
        Assert.Equal("11", await db.RegistryValues.AsNoTracking()
            .Where(v => v.RegistryEntryId == id && v.ValueString != null).Select(v => v.ValueString).SingleAsync());
    }

    /// <summary>
    /// D01: two people open the validity of one record. Who changes the end after somebody else has changed it is refused and told so; the
    /// first day, changed by another person meanwhile, is a field of its own.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_second_change_of_the_validity_of_one_record_does_not_replace_the_first()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var id = await CreateAsync(client, fixture, "E1", "10");
        var opened = await FormVersionAsync(client, fixture, id);
        await Task.Delay(20);

        var (first, firstBody) = await SaveValidityAsync(client, fixture, id, opened, null, "2027-01-01");
        Assert.True(first == HttpStatusCode.OK, $"{first}: {firstBody}\n{app.ErrorsText}");

        var (second, secondBody) = await SaveValidityAsync(client, fixture, id, opened, null, "2028-01-01");
        Assert.True(second == HttpStatusCode.Conflict, $"{second}: {secondBody}\n{app.ErrorsText}");
        Assert.Equal("err.ECR-REG-4093.entryFieldsChanged", secondBody.GetProperty("messageKey").GetString());
        Assert.Equal("Valid to", secondBody.GetProperty("fieldNames").GetString());
        Assert.Equal((null, new DateOnly(2027, 1, 1)), await ValidityAsync(id));

        var (other, otherBody) = await SaveValidityAsync(client, fixture, id, opened, "2026-02-01", null);
        Assert.True(other == HttpStatusCode.OK, $"{other}: {otherBody}\n{app.ErrorsText}");
        Assert.Equal((new DateOnly(2026, 2, 1), new DateOnly(2027, 1, 1)), await ValidityAsync(id));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SaveValidityAsync(
        HttpClient client, Fixture fixture, long id, string? baseVersion, string? from, string? to)
    {
        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{fixture.Code}/entries/{id}/validity", UriKind.Relative), new { from, to, baseVersion });
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private async Task<(DateOnly? From, DateOnly? To)> ValidityAsync(long id)
    {
        await using var db = new EcrDbContext(Options());
        var entry = await db.RegistryEntries.AsNoTracking().SingleAsync(e => e.Id == id);
        return (entry.ValidFrom, entry.ValidTo);
    }

    /// <summary>D01: both saves on their way at the same moment - one is written, the other is refused.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Of_two_saves_at_the_same_moment_one_is_refused()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var id = await CreateAsync(client, fixture, "E1", "10");
        var opened = await FormVersionAsync(client, fixture, id);
        await Task.Delay(20);

        var saves = await Task.WhenAll(
            SaveFormAsync(client, fixture, id, opened, "7"),
            SaveFormAsync(client, fixture, id, opened, "8"));

        Assert.Single(saves, s => s.Status == HttpStatusCode.OK);
        Assert.Single(saves, s => s.Status == HttpStatusCode.Conflict);
        Assert.Equal(saves[0].Status == HttpStatusCode.OK ? 7m : 8m, await TemperatureAsync(id));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Межі_пакета_і_права()
    {
        using var app = new EcrApiFactory(sql);
        var fixture = await SeedAsync(RegistryCodeMode.Manual);

        using (var editor = await SignedInAsync(app, "Registry.View", "Registry.EditData"))
        {
            var tooMany = Enumerable.Range(0, 2001)
                .Select(i => (object)new { clientRowId = $"r{i}", op = "upsert", code = $"C{i}", values = new Dictionary<string, object?>() })
                .ToArray();
            var (large, largeBody) = await BatchAsync(editor, fixture, dryRun: true, tooMany);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, large);
            Assert.Equal("err.ECR-REQ-0422.batchTooLarge", largeBody.GetProperty("messageKey").GetString());

            var (invalid, invalidBody) = await BatchAsync(editor, fixture, dryRun: true, new { clientRowId = "d", op = "delete" });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid);
            Assert.Equal("err.ECR-REQ-0422.batchItemInvalid", invalidBody.GetProperty("messageKey").GetString());
        }

        using var reader = await SignedInAsync(app, "Registry.View");
        var (denied, _) = await BatchAsync(reader, fixture, dryRun: true, new { clientRowId = "n", op = "upsert", code = "N", values = new Dictionary<string, object?>() });
        Assert.Equal(HttpStatusCode.Forbidden, denied);
    }

    /// <summary>
    /// Аудит 2026-10-03, L5-01: код видаленого запису зайнятий назавжди (<c>UQ_RegistryEntry</c>). Новий
    /// рядок із ним — помилка рядка <c>entryCodeTaken</c> з Id, а не «оновлено» видалений запис.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-8.6")]
    public async Task Новий_рядок_з_кодом_видаленого_запису_це_помилка_entryCodeTaken()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);

        var gone = await CreateAsync(client, fixture, "GONE", "10");
        var (deleted, deletedBody) = await BatchAsync(client, fixture, dryRun: false, new { clientRowId = "d", op = "delete", id = gone });
        Assert.True(deleted == HttpStatusCode.OK && deletedBody.GetProperty("applied").GetBoolean(), $"{deleted}: {deletedBody}");

        var before = await SnapshotAsync(fixture);
        var (status, body) = await BatchAsync(client, fixture, dryRun: false,
            new { clientRowId = "n", op = "upsert", code = $"GONE{fixture.Tag}", values = new Dictionary<string, object?> { ["STREAM"] = "11" } });

        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
        Assert.False(body.GetProperty("applied").GetBoolean(), body.ToString());
        Assert.Equal(["error"], Statuses(body));
        var error = Rows(body)[0].GetProperty("errors")[0];
        Assert.Equal("err.ECR-REG-0409.entryCodeTaken", error.GetProperty("messageKey").GetString());
        Assert.Equal(gone.ToString(System.Globalization.CultureInfo.InvariantCulture), error.GetProperty("params").GetProperty("id").GetString());
        Assert.Equal(before, await SnapshotAsync(fixture));
    }

    /// <summary>
    /// Аудит 2026-10-03, L4-06 = L5-03: обов'язкове поле наявного запису не очищується ні <c>null</c>, ні
    /// рядком із пробілів — помилка рядка <c>requiredFieldsMissing</c>, значення лишається.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-8.4")]
    public async Task Очищення_обов_язкового_поля_це_помилка_рядка_requiredFieldsMissing()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);

        var e1 = await CreateAsync(client, fixture, "E1", "10");
        var before = await SnapshotAsync(fixture);

        foreach (var blank in new object?[] { null, "   " })
        {
            var (status, body) = await BatchAsync(client, fixture, dryRun: false,
                new { clientRowId = "c", op = "upsert", id = e1, values = new Dictionary<string, object?> { ["STREAM"] = blank } });

            Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
            Assert.False(body.GetProperty("applied").GetBoolean(), body.ToString());
            Assert.Equal(["error"], Statuses(body));
            Assert.Equal(
                "err.ECR-REG-0422.requiredFieldsMissing",
                Rows(body)[0].GetProperty("errors")[0].GetProperty("messageKey").GetString());
            Assert.Equal(before, await SnapshotAsync(fixture));
        }
    }

    /// <summary>
    /// Аудит 2026-10-03, L4-03 = L5-10: рядок, довший за колонку <c>ValueString</c>, — помилка рядка
    /// <c>valueTooLong</c> зі звітом 200, а не 500 від обрізання в SQL Server.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Рядок_довший_за_1000_символів_це_помилка_рядка_а_не_500()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var before = await SnapshotAsync(fixture);

        var (status, body) = await BatchAsync(client, fixture, dryRun: false,
            new { clientRowId = "l", op = "upsert", code = $"LONG{fixture.Tag}", values = new Dictionary<string, object?> { ["STREAM"] = new string('x', 1001) } });

        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
        Assert.False(body.GetProperty("applied").GetBoolean(), body.ToString());
        Assert.Equal(["error"], Statuses(body));
        var error = Rows(body)[0].GetProperty("errors")[0];
        Assert.Equal("err.ECR-REG-0422.valueTooLong", error.GetProperty("messageKey").GetString());
        Assert.Equal(before, await SnapshotAsync(fixture));
    }

    /// <summary>
    /// Аудит 2026-10-03, L4-03 = L5-10: ручна правка запису (<c>POST …/entries</c>) — 1000 символів
    /// проходять, 1001 — 422 <c>ECR-REG-0422</c> (а не 500 від обрізання в SQL Server), запис лишається.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Ручна_правка_межа_1000_проходить_1001_це_422()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);
        var id = await CreateAsync(client, fixture, "E1", "10");

        async Task<HttpResponseMessage> EditAsync(string stream)
            => await client.PostAsJsonAsync(
                new Uri($"/api/v1/registries/{fixture.Code}/entries", UriKind.Relative),
                new
                {
                    id,
                    registryDefId = fixture.DefinitionId,
                    code = $"E1{fixture.Tag}",
                    display = new { en = "E1" },
                    parentEntryId = (long?)null,
                    values = new Dictionary<string, object?> { ["STREAM"] = stream },
                });

        var atLimit = await EditAsync(new string('x', 1000));
        Assert.True(atLimit.StatusCode == HttpStatusCode.OK, $"{atLimit.StatusCode}: {await atLimit.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        var before = await SnapshotAsync(fixture);

        var over = await EditAsync(new string('x', 1001));
        var text = await over.Content.ReadAsStringAsync();
        Assert.True(over.StatusCode == HttpStatusCode.UnprocessableEntity, $"{over.StatusCode}: {text}\n{app.ErrorsText}");
        Assert.Equal("ECR-REG-0422", JsonDocument.Parse(text).RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(before, await SnapshotAsync(fixture));
    }

    /// <summary>
    /// B150 (вставка/пакетний імпорт рядків): <c>dryRun</c>-пакет нових рядків, чиї бізнес-ключі ВЖЕ мають записи
    /// довідника, — помилка <c>4092 keyTaken</c> на КОЖНОМУ такому рядку (з кодом запису-власника), вільний рядок —
    /// <c>added</c>; і не записано нічого: записи, значення, ключі, ревізія, послідовність — звірено з базою.
    /// </summary>
    /// <remarks>
    /// Мутація: у <c>RegistryBatchHandler.CheckKeysAsync</c> умова <c>conflict is not null</c> →
    /// <c>conflict is not null &amp;&amp; key.Id &lt; 0</c> — тест червоний (звіт без помилок рядків або відмова пакета).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task DryRun_рядки_з_наявними_бізнес_ключами_дають_помилку_кожного_рядка_і_нічого_не_пишуть()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Registry.View", "Registry.EditData");
        var fixture = await SeedAsync(RegistryCodeMode.Manual);

        try
        {
            await CreateAsync(client, fixture, "E1", "10");
            await CreateAsync(client, fixture, "E2", "20");
            var before = await SnapshotAsync(fixture);

            // Ключ без урахування регістру (`ignoreCase`) — «20» і «20» тотожні; третій рядок вільний.
            var (status, body) = await BatchAsync(client, fixture, dryRun: true,
                new { clientRowId = "p1", op = "upsert", code = $"P1{fixture.Tag}", values = new Dictionary<string, object?> { ["STREAM"] = "10" } },
                new { clientRowId = "p2", op = "upsert", code = $"P2{fixture.Tag}", values = new Dictionary<string, object?> { ["STREAM"] = "20" } },
                new { clientRowId = "p3", op = "upsert", code = $"P3{fixture.Tag}", values = new Dictionary<string, object?> { ["STREAM"] = "30" } });

            Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
            Assert.True(body.GetProperty("dryRun").GetBoolean(), body.ToString());
            Assert.False(body.GetProperty("applied").GetBoolean(), body.ToString());
            Assert.Equal(["error", "error", "added"], Statuses(body));

            foreach (var (row, owner) in new[] { (0, "E1"), (1, "E2") })
            {
                var errors = Rows(body)[row].GetProperty("errors");
                Assert.Equal(1, errors.GetArrayLength());
                Assert.Equal("ECR-REG-4092", errors[0].GetProperty("errorCode").GetString());
                Assert.Equal("err.ECR-REG-4092.keyTaken", errors[0].GetProperty("messageKey").GetString());
                Assert.Equal($"{owner}{fixture.Tag}", errors[0].GetProperty("params").GetProperty("entryCode").GetString());
            }

            Assert.Equal(0, Rows(body)[2].GetProperty("errors").GetArrayLength());
            Assert.Equal(before, await SnapshotAsync(fixture));
        }
        finally
        {
            await CleanupAsync(fixture);
        }
    }

    /// <summary>Прибирає власний довідник тесту (записи, значення, ключі, поля, опис).</summary>
    private async Task CleanupAsync(Fixture fixture)
    {
        await using var db = new EcrDbContext(Options());
        var ids = await db.RegistryEntries.Where(e => e.RegistryDefId == fixture.DefinitionId).Select(e => e.Id).ToListAsync();
        await db.RegistryEntryKeys.Where(k => ids.Contains(k.RegistryEntryId)).ExecuteDeleteAsync();
        await db.RegistryValues.Where(v => ids.Contains(v.RegistryEntryId)).ExecuteDeleteAsync();
        await db.RegistryEntries.Where(e => e.RegistryDefId == fixture.DefinitionId).ExecuteDeleteAsync();
        await db.RegistryKeyFields.Where(f => f.RegistryKeyDefId == fixture.KeyDefId).ExecuteDeleteAsync();
        await db.RegistryKeyDefs.Where(k => k.RegistryDefId == fixture.DefinitionId).ExecuteDeleteAsync();
        await db.RegistryFieldDefs.Where(f => f.RegistryDefId == fixture.DefinitionId).ExecuteDeleteAsync();
        await db.RegistryDefs.Where(r => r.Id == fixture.DefinitionId).ExecuteDeleteAsync();
    }

    private static object Upsert(string clientRowId, long id, string? baseVersion, params (string Field, string Value)[] values)
        => new { clientRowId, op = "upsert", id, baseVersion, values = values.ToDictionary(v => v.Field, v => (object?)v.Value) };

    private static JsonElement[] Rows(JsonElement body) => [.. body.GetProperty("rows").EnumerateArray()];

    private static string[] Statuses(JsonElement body) => [.. Rows(body).Select(r => r.GetProperty("status").GetString()!)];

    private static byte[] Hash(string stream)
        => RegistryKeyNormalizer.Hash(RegistryKeyNormalizer.Canonical([new RegistryKeyPart(CellDataType.String, stream)])!);

    private static async Task<(HttpStatusCode Status, JsonElement Body)> BatchAsync(
        HttpClient client, Fixture fixture, bool dryRun, params object[] items)
    {
        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{fixture.Code}/entries/batch?dryRun={(dryRun ? "true" : "false")}", UriKind.Relative),
            new { items });
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<long> CreateAsync(HttpClient client, Fixture fixture, string code, string stream)
    {
        var (status, body) = await BatchAsync(client, fixture, dryRun: false,
            new { clientRowId = code, op = "upsert", code = $"{code}{fixture.Tag}", values = new Dictionary<string, object?> { ["STREAM"] = stream } });
        Assert.True(status == HttpStatusCode.OK && body.GetProperty("applied").GetBoolean(), $"{status}: {body}");
        return Rows(body)[0].GetProperty("entryId").GetInt64();
    }

    /// <summary>What the form of the record is opened with; <c>null</c> - the server gives no version.</summary>
    private static async Task<string?> FormVersionAsync(HttpClient client, Fixture fixture, long id)
    {
        var detail = await client.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/registries/{fixture.Code}/entries/{id}", UriKind.Relative));
        return detail.TryGetProperty("version", out var version) ? version.GetString() : null;
    }

    /// <summary>The save of the form of one record: only the changed field, and the version the form was opened with.</summary>
    private static Task<(HttpStatusCode Status, JsonElement Body)> SaveFormAsync(
        HttpClient client, Fixture fixture, long id, string? baseVersion, string temperature)
        => SaveFormAsync(client, fixture, id, baseVersion, new() { ["en"] = "Entry" }, new() { ["T_C"] = temperature });

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SaveFormAsync(
        HttpClient client, Fixture fixture, long id, string? baseVersion, Dictionary<string, string> names, Dictionary<string, object?> values)
    {
        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{fixture.Code}/entries", UriKind.Relative),
            new
            {
                id,
                registryDefId = fixture.DefinitionId,
                code = $"E1{fixture.Tag}",
                display = new { values = names },
                parentEntryId = (long?)null,
                values,
                baseVersion,
            });
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private async Task<decimal?> TemperatureAsync(long id)
    {
        await using var db = new EcrDbContext(Options());
        return await db.RegistryValues.AsNoTracking()
            .Where(v => v.RegistryEntryId == id && v.ValueNumeric != null)
            .Select(v => v.ValueNumeric)
            .SingleAsync();
    }

    private static async Task<Dictionary<long, string>> VersionsAsync(HttpClient client, Fixture fixture)
    {
        var page = await client.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/registries/{fixture.Code}/rows?limit=50", UriKind.Relative));
        return page.GetProperty("items").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetInt64(), r => r.GetProperty("version").GetString()!);
    }

    /// <summary>Усе, що пакет міг би змінити: записи, значення, рядки ключів, ревізія, послідовність авто-коду.</summary>
    private async Task<string> SnapshotAsync(Fixture fixture)
    {
        await using var db = new EcrDbContext(Options());
        var entries = await db.RegistryEntries.CountAsync(e => e.RegistryDefId == fixture.DefinitionId);
        var ids = await db.RegistryEntries.Where(e => e.RegistryDefId == fixture.DefinitionId).Select(e => e.Id).ToListAsync();
        var values = (await db.RegistryValues.AsNoTracking().Where(v => ids.Contains(v.RegistryEntryId)).ToListAsync())
            .Select(v => $"{v.RegistryEntryId}:{v.ValueString}|{v.ValueNumeric}").ToList();
        var keys = await db.RegistryEntryKeys.CountAsync(k => k.RegistryKeyDefId == fixture.KeyDefId && k.IsLive);
        var revision = (await db.RegistryDefs.AsNoTracking().SingleAsync(r => r.Id == fixture.DefinitionId)).DataRevision;

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CONVERT(bigint, current_value) FROM sys.sequences WHERE object_id = OBJECT_ID(N'dic.RegistryEntryCodeSeq');";
        var sequence = (long)(await command.ExecuteScalarAsync())!;

        return $"entries={entries}; values={string.Join(",", values.Order(StringComparer.Ordinal))}; keys={keys}; revision={revision}; seq={sequence}";
    }

    /// <summary>Довідник: STREAM (обов'язковий, первинний ключ) і T_C.</summary>
    private async Task<Fixture> SeedAsync(RegistryCodeMode codeMode)
    {
        var tag = $"{Guid.NewGuid():N}"[..8].ToUpperInvariant();
        await using var db = new EcrDbContext(Options());

        var registry = new RegistryDef(EcrCode.Create($"RB{tag}"), Name($"Batch {tag}"), isTemporal: false);
        registry.UseCodeMode(codeMode);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();

        var stream = new RegistryFieldDef(registry.Id, EcrCode.Create("STREAM"), Name("Stream"), CellDataType.String, 1);
        var temperature = new RegistryFieldDef(registry.Id, EcrCode.Create("T_C"), Name("T"), CellDataType.Decimal, 2);
        stream.Update(Name("Stream"), 1, isRequired: true);
        db.RegistryFieldDefs.AddRange(stream, temperature);
        await db.SaveChangesAsync();

        var key = new RegistryKeyDef(
            registry.Id, EcrCode.Create("PK"), Name("Primary"), [stream],
            isPrimary: true, ignoreCase: true, createdByUserId: 0, DateTime.UtcNow);
        db.RegistryKeyDefs.Add(key);
        await db.SaveChangesAsync();

        return new Fixture(registry.Id, registry.Code, tag, key.Id);
    }

    private DbContextOptions<EcrDbContext> Options()
        => new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options;

    private static LocalizedText Name(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, params string[] permissions)
    {
        var name = $"regb_{Guid.NewGuid():N}"[..20];

        await using (var db = new EcrDbContext(Options()))
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync();

            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), Name("Registry batch test"));
            db.Roles.Add(role);
            await db.SaveChangesAsync();

            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync();
        }

        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName = name, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private sealed record Fixture(int DefinitionId, string Code, string Tag, int KeyDefId);
}
