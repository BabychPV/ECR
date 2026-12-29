// tests/Ecr.Api.Tests/CalcSubjectShadowMarkApiTests.cs
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F198: the mark "Shadow of" of a stream takes its numbers out of the reports and brings them back. Whatever would be lost or counted twice
/// by that is refused with a reason; a page that does not know the field changes nothing.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "CALC-PI-AC-4")]
public sealed class CalcSubjectShadowMarkApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Shadow-Mark-2026!";

    /// <summary>A page opened before the update sends no field: the mark stays. The field sent empty takes it off.</summary>
    [Fact]
    public async Task A_save_without_the_field_keeps_the_mark()
    {
        await using var kit = await StartAsync();
        var first = await CreateAsync(kit, "BASE", null);
        var shadow = await CreateAsync(kit, "CHECK", first);

        var old = await BodyAsync(kit, shadow);
        Assert.True(old.Remove("shadowOfId"));
        Assert.True(old.Remove("shadowOfCode"));
        old["name"] = "Saved by an old page";
        await SavedAsync(kit, shadow, old);
        var stored = await BodyAsync(kit, shadow);
        Assert.Equal(("Saved by an old page", (int?)first), (stored["name"]!.GetValue<string>(), stored["shadowOfId"]?.GetValue<int>()));

        await SavedAsync(kit, shadow, Marked(stored, null));
        Assert.Null((await BodyAsync(kit, shadow))["shadowOfId"]);
    }

    /// <summary>Its view goes away with the mark, and the view of the whole dataset would break. A draft and a dataset switched off read nothing.</summary>
    [Fact]
    public async Task A_stream_that_a_published_dataset_reads_is_not_marked()
    {
        await using var kit = await StartAsync();
        var first = await CreateAsync(kit, "BASE", null);
        var second = await CreateAsync(kit, "READ", null);
        var code = $"READ_{kit.Tag}";
        var datasets = new List<int>();
        for (var i = 0; i < 7; i++)
        {
            datasets.Add(await DatasetAsync(kit, $"Emissions{i}_{kit.Tag}", code, publish: true));
        }

        await DatasetAsync(kit, $"Draft_{kit.Tag}", code, publish: false);
        var body = Marked(await BodyAsync(kit, second), first);
        var refused = await RefusedAsync(kit, second, body, "err.ECR-CALC-0422.calcSubjectShadowInDataset");
        Assert.Contains($"Emissions0_{kit.Tag}, ", refused, StringComparison.Ordinal);
        Assert.Contains("(7)", refused, StringComparison.Ordinal);
        Assert.DoesNotContain($"Emissions6_{kit.Tag}", refused, StringComparison.Ordinal);
        Assert.DoesNotContain($"Draft_{kit.Tag}", refused, StringComparison.Ordinal);

        // Another code does not lead around the readers: it is refused by itself.
        var renamed = Marked(body, first);
        renamed["code"] = $"READ2_{kit.Tag}";
        using (var other = await kit.Client.PutAsJsonAsync(Stream(second), renamed))
        {
            var text = await other.Content.ReadAsStringAsync();
            Assert.True(other.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)other.StatusCode}: {text}\n{kit.App.ErrorsText}");
            Assert.Contains("err.ECR-CALC-0422.calcSubjectCodeFixed", text, StringComparison.Ordinal);
        }

        Assert.Null((await BodyAsync(kit, second))["shadowOfId"]);

        await using (var db = Context())
        {
            await db.ReportDatasets.Where(d => datasets.Contains(d.Id)).ExecuteUpdateAsync(s => s.SetProperty(d => d.IsActive, false));
        }

        await SavedAsync(kit, second, body);
        Assert.Equal(first, (await BodyAsync(kit, second))["shadowOfId"]!.GetValue<int>());
    }

    /// <summary>H11: a dataset is being published at the moment of the mark. The mark waits for it and is refused, or the dataset would lose its source.</summary>
    [Fact]
    public async Task A_stream_whose_dataset_is_being_published_is_not_marked()
    {
        await using var kit = await StartAsync();
        var first = await CreateAsync(kit, "BASE", null);
        var second = await CreateAsync(kit, "READ", null);
        var datasetId = await DatasetAsync(kit, $"Meanwhile_{kit.Tag}", $"READ_{kit.Tag}", publish: false);
        var body = Marked(await BodyAsync(kit, second), first);

        var gate = new CommitGate();
        await using var publishing = sql.CreateContext(gate);
        var rowVersion = await publishing.ReportDatasetRevisions.Where(r => r.DatasetId == datasetId).Select(r => r.RowVersion).SingleAsync();
        var publication = new ReportDatasetStore(publishing)
            .PublishDraftAsync(datasetId, rowVersion, kit.UserId, "test", DateTime.UtcNow, CancellationToken.None);
        Task<HttpResponseMessage> mark;
        try
        {
            await gate.Reached.WaitAsync(TimeSpan.FromMinutes(1));
            mark = kit.Client.PutAsJsonAsync(Stream(second), body);
            await Task.WhenAny(mark, Task.Delay(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            gate.Release();
        }

        Assert.NotNull(await publication);
        using var response = await mark;
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)response.StatusCode}: {text}\n{kit.App.ErrorsText}");
        Assert.Contains("err.ECR-CALC-0422.calcSubjectShadowInDataset", text, StringComparison.Ordinal);
        Assert.Contains($"Meanwhile_{kit.Tag}", text, StringComparison.Ordinal);
        Assert.Null((await BodyAsync(kit, second))["shadowOfId"]);
    }

    /// <summary>Approved months do not leave the reports without a word; those of an earlier year count too.</summary>
    [Fact]
    public async Task A_stream_with_approved_months_is_not_marked()
    {
        await using var kit = await StartAsync();
        var first = await CreateAsync(kit, "BASE", null);
        var second = await CreateAsync(kit, "OWN", null);
        await MonthsAsync(second, approved: true, 202311, 202601, 202602, 202603, 202604, 202605, 202606);
        await MonthsAsync(second, approved: false, 202607);
        var body = Marked(await BodyAsync(kit, second), first);

        var refused = await RefusedAsync(kit, second, body, "err.ECR-CALC-0422.calcSubjectShadowHasApproved");
        Assert.Contains("202311", refused, StringComparison.Ordinal);
        Assert.Contains("(7)", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("202607", refused, StringComparison.Ordinal);

        // A save that does not change the mark asks nothing.
        await SavedAsync(kit, second, Marked(body, null));

        await using (var db = Context())
        {
            await db.CalcSubjectPeriods.Where(p => p.CalcSubjectId == second)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, CalcSubjectPeriodStatus.Open));
        }

        await SavedAsync(kit, second, Marked(body, first));
        Assert.Equal(first, (await BodyAsync(kit, second))["shadowOfId"]!.GetValue<int>());
    }

    /// <summary>Without the mark the same approved month would be in the reports twice; a month that only one of the two has is no obstacle.</summary>
    [Fact]
    public async Task The_mark_is_not_cleared_while_both_have_the_same_approved_month()
    {
        await using var kit = await StartAsync();
        var first = await CreateAsync(kit, "BASE", null);
        var shadow = await CreateAsync(kit, "CHECK", first);

        // A mark filled by the update stands on a stream with approved months.
        await MonthsAsync(first, approved: true, 202601, 202602);
        await MonthsAsync(shadow, approved: true, 202602, 202603);
        var body = Marked(await BodyAsync(kit, shadow), null);

        var refused = await RefusedAsync(kit, shadow, body, "err.ECR-CALC-0422.calcSubjectShadowSameApproved");
        Assert.Contains("202602", refused, StringComparison.Ordinal);
        Assert.Contains($"BASE_{kit.Tag}", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("202601", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("202603", refused, StringComparison.Ordinal);
        Assert.Equal(first, (await BodyAsync(kit, shadow))["shadowOfId"]!.GetValue<int>());

        await using (var db = Context())
        {
            await db.CalcSubjectPeriods.Where(p => p.CalcSubjectId == first && p.PeriodKey == 202602)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, CalcSubjectPeriodStatus.Open));
        }

        await SavedAsync(kit, shadow, body);
        Assert.Null((await BodyAsync(kit, shadow))["shadowOfId"]);
    }

    /// <summary>Who changed the mark, from what and to what; a save that leaves it as it is writes nothing.</summary>
    [Fact]
    public async Task Each_change_of_the_mark_is_in_the_audit()
    {
        await using var kit = await StartAsync();
        var first = await CreateAsync(kit, "BASE", null);
        var stream = await CreateAsync(kit, "CHECK", null);

        await SavedAsync(kit, stream, Marked(await BodyAsync(kit, stream), first));
        await SavedAsync(kit, stream, await BodyAsync(kit, stream));
        await SavedAsync(kit, stream, Marked(await BodyAsync(kit, stream), null));

        await using var db = Context();
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(ChangedByUserId, '|', ISNULL(JSON_VALUE(OldJson, '$.shadowOfCode'), '-'), '|', ISNULL(JSON_VALUE(NewJson, '$.shadowOfCode'), '-')) AS Value
              FROM aud.StructureChange
             WHERE EntityType = 'CalcSubject' AND EntityId = {stream} AND Operation = 'ShadowOf'
            """).ToListAsync();
        Assert.Equal(
            new[] { $"{kit.UserId}|-|BASE_{kit.Tag}", $"{kit.UserId}|BASE_{kit.Tag}|-" }.Order(StringComparer.Ordinal),
            rows.Order(StringComparer.Ordinal));
    }

    /// <summary>The refusal names the calculation that is gone.</summary>
    [Fact]
    public async Task A_calculation_in_the_trash_is_refused_by_its_name()
    {
        await using var kit = await StartAsync();
        var first = await CreateAsync(kit, "BASE", null);
        var stream = await CreateAsync(kit, "CHECK", null);
        await using (var db = Context())
        {
            await db.CalcSubjects.Where(s => s.Id == first).ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, DateTime.UtcNow));
        }

        var body = Marked(await BodyAsync(kit, stream), first);
        Assert.Contains($"BASE_{kit.Tag}", await RefusedAsync(kit, stream, body, "err.ECR-CALC-0422.calcSubjectShadowBaseMissing"), StringComparison.Ordinal);
        body = Marked(body, int.MaxValue);
        Assert.Contains(
            $"#{int.MaxValue}", await RefusedAsync(kit, stream, body, "err.ECR-CALC-0422.calcSubjectShadowBaseMissing"), StringComparison.Ordinal);
    }

    private static JsonObject Marked(JsonObject body, int? shadowOf)
    {
        var copy = body.DeepClone().AsObject();
        copy["shadowOfId"] = shadowOf;
        return copy;
    }

    private async Task<Kit> StartAsync()
    {
        var s = await ArrangeAsync();
        var (sourceId, entityId, methodologyId) = await SourceAsync(s.Tag, "A");
        var view = new FakeView { Columns = { [sourceId] = ["EventId", "StartTime", "Modified", "Volume"] } };
        var app = new EcrApiFactory(sql)
        {
            ExtraServices = services =>
            {
                services.RemoveAll<IExternalTableSource>();
                services.RemoveAll<IExternalEventIdSource>();
                services.AddSingleton<IExternalTableSource>(view);
                services.AddSingleton<IExternalEventIdSource>(view);
            },
        };
        return new Kit(app, await SignInAsync(app, s.UserName), s.Tag, s.UserId, sourceId, entityId, methodologyId);
    }

    private static async Task<int> CreateAsync(Kit kit, string name, int? shadowOf)
    {
        var config = new CalcSubjectStreamDto(
            null, $"{name}_{kit.Tag}", "Mark " + name, kit.SourceId, kit.EntityId, ["EventId"], "StartTime", kit.MethodologyId, "Event", false,
            "EventId", "Modified", "StartTime", null, null, null, "None", null, null, false, null,
            [], [], [], [new CalcSubjectViewColumnDto("Input", "Volume", "Volume", "Number", true)], []) with { ShadowOfId = shadowOf };
        using var response = await kit.Client.PostAsJsonAsync(new Uri("/api/v1/calc-subjects/streams", UriKind.Relative), config);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{(int)response.StatusCode}: {text}\n{kit.App.ErrorsText}");
        return JsonNode.Parse(text)!["id"]!.GetValue<int>();
    }

    private static async Task<JsonObject> BodyAsync(Kit kit, int id)
        => JsonNode.Parse(await kit.Client.GetStringAsync(Stream(id)))!.AsObject();

    private static async Task SavedAsync(Kit kit, int id, JsonObject body)
    {
        using var response = await kit.Client.PutAsJsonAsync(Stream(id), body);
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}\n{kit.App.ErrorsText}");
    }

    private static async Task<string> RefusedAsync(Kit kit, int id, JsonObject body, string messageKey)
    {
        using var response = await kit.Client.PutAsJsonAsync(Stream(id), body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)response.StatusCode}: {text}\n{kit.App.ErrorsText}");
        Assert.Contains(messageKey, text, StringComparison.Ordinal);
        Assert.Contains("shadowOfId", text, StringComparison.Ordinal);
        return text;
    }

    private async Task MonthsAsync(int subjectId, bool approved, params int[] months)
    {
        await using var db = Context();
        foreach (var month in months)
        {
            var period = new CalcSubjectPeriod(subjectId, month);
            period.RecordRun(1, 1, 1, null, DateTime.UtcNow);
            if (approved)
            {
                period.Approve(1, DateTime.UtcNow);
            }

            db.CalcSubjectPeriods.Add(period);
        }

        await db.SaveChangesAsync();
    }

    private async Task<int> DatasetAsync(Kit kit, string code, string streamCode, bool publish)
    {
        await using var db = Context();
        var dataset = new ReportDataset(code, Name(code));
        db.ReportDatasets.Add(dataset);
        await db.SaveChangesAsync();
        var revision = new ReportDatasetRevision(dataset.Id, 1);
        db.ReportDatasetRevisions.Add(revision);
        await db.SaveChangesAsync();
        db.ReportDatasetSources.Add(ReportDatasetSource.ForCalcSubject(revision.Id, 1, streamCode, null, null));
        await db.SaveChangesAsync();
        if (publish)
        {
            revision.Publish(kit.UserId, "test", DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        return dataset.Id;
    }

    private sealed record Kit(
        EcrApiFactory App, HttpClient Client, string Tag, int UserId, int SourceId, int EntityId, int MethodologyId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }

    private static Uri Stream(int id) => new($"/api/v1/calc-subjects/{id}/stream", UriKind.Relative);

    private async Task<(int SourceId, int EntityId, int MethodologyId)> SourceAsync(string tag, string prefix)
    {
        await using var db = Context();
        var source = new DataSource(
            EcrCode.Create($"CMS{prefix}_{tag}"), Name("mark source"), ExternalTransport.PiSqlClient, "pi://test", "secret-" + tag);
        var methodology = new Methodology(EcrCode.Create($"CMM{prefix}_{tag}"), Name("mark"));
        db.AddRange(source, methodology);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"VIEW_{prefix}_{tag}", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        return (source.Id, entity.Id, methodology.Id);
    }

    private async Task<Scenario> ArrangeAsync()
    {
        await using var db = Context();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var userName = $"cm_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"CM_{Guid.NewGuid():N}"[..24]), Name("Shadow mark"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in new[] { "Integration.Manage", "Calculation.View", "Calculation.ManageSourceBinding" })
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        await db.SaveChangesAsync();
        return new Scenario(user.Id, userName, tag);
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Sign-in: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Scenario(int UserId, string UserName, string Tag);

    /// <summary>Holds the first commit until it is released.</summary>
    private sealed class CommitGate : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            _reached.TrySetResult();
            await _released.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
            return result;
        }
    }

    /// <summary>PI view stand-in: the first rows of every source are just its column names (no rows).</summary>
    private sealed class FakeView : IExternalTableSource, IExternalEventIdSource
    {
        public Dictionary<int, string[]> Columns { get; } = [];

        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public string DefaultRangeColumn => "StartTime";

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
            => Task.FromResult(new ExternalTable([.. Columns[dataSourceId]], [], false));

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => "SELECT * FROM " + view;
    }
}
