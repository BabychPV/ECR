// tests/Ecr.Api.Tests/EditHeldAcrossRunApiTests.cs
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-mark-order N-1: an edit takes its moment at the start of the save and is committed later. A calculation that starts and ends in
/// between has not read the edit, and the edit looks older than the calculation. The month must still be out of date, or have the new number.
/// </summary>
/// <remarks>
/// Everything is real: the save, the queue in the database, the job, the methodology. Only the save stands still right before its
/// transaction, after it has taken its moment, until the test lets it go.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-mark-order")]
public sealed class EditHeldAcrossRunApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Edit-Held-2026!";
    private const int Month = 209911;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private sealed record World(TestDocumentBuilder Builder, TestDocument Document, string Table, string Kind, string Value, string Row);

    /// <summary>The calculation starts and ends while the save stands between its moment and its commit.</summary>
    /// <param name="automatic">
    /// The recalculation after an edit is on, as it is by default. It asks first whether the month is out of date, so it can miss the edit too.
    /// </param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Edit_committed_after_a_run_it_was_not_in_leaves_a_mark_or_the_new_number(bool automatic)
    {
        var (number, marked, older) = await EditAsync(automatic, runInBetween: true).ConfigureAwait(true);

        Assert.True(
            marked || number == 90m,
            $"The person entered 30, the result is still {Text(number)} (of the old 10; right is 90) and nothing says it is out of date: "
            + "the month can be submitted and approved with the old number."
            + (automatic ? " The automatic recalculation took the month for up to date and left it." : string.Empty)
            + $" Edits stamped before the start of the current run: {older}.");
    }

    /// <summary>The control: the same held save, but the calculation has ended before it began.</summary>
    /// <param name="automatic">The recalculation after an edit is on.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Edit_begun_after_the_run_leaves_a_mark_or_the_new_number(bool automatic)
    {
        var (number, marked, _) = await EditAsync(automatic, runInBetween: false).ConfigureAwait(true);

        Assert.True(marked || number == 90m, $"The result is {Text(number)}, and nothing says it is out of date.");
    }

    /// <summary>10 becomes 30 in a save that stands still; the methodology gives three times the value.</summary>
    private async Task<(decimal Number, bool Marked, int Older)> EditAsync(bool automatic, bool runInBetween)
    {
        var w = await ArrangeAsync().ConfigureAwait(false);
        var gate = new SaveGate();
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string>
            {
                ["Jobs:Queue:Mode"] = "Database",
                [EditAutoRecalculation.EnabledKey] = automatic ? "true" : "false",
            },
            ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(gate)),
        };
        using var author = await SignInAsync(
            app, w, ["Document.View", "Calculation.View", "Calculation.EditFormula"], GrantLevel.Write).ConfigureAwait(false);
        using var publisher = await SignInAsync(app, w, ["Calculation.View", "Calculation.Publish"], grant: null).ConfigureAwait(false);
        await PublishTripleAsync(author, publisher, w).ConfigureAwait(false);
        await DocumentRecalculationWait.UntilSettledAsync(app, w.Document.DocumentId, Month).ConfigureAwait(false);

        if (!runInBetween)
        {
            await RecalculateAsync(app, author, w).ConfigureAwait(false);
        }

        var body = await EditBodyAsync(author, w, 30m).ConfigureAwait(false);
        gate.HoldNext();
        var saving = author.PatchAsJsonAsync(new Uri($"/api/v1/documents/{w.Document.DocumentId}/cells", UriKind.Relative), body);
        try
        {
            var first = await Task.WhenAny(gate.Reached, saving, Task.Delay(Patience)).ConfigureAwait(false);
            Assert.True(first == gate.Reached, $"The save never came to its transaction: {saving.Status}\n{app.ErrorsText}");
            if (runInBetween)
            {
                await RecalculateAsync(app, author, w).ConfigureAwait(false);
            }

            Assert.False(saving.IsCompleted, "The save did not wait, so the order is not the one of this test.");
            Assert.Equal((30m, false), await SeenAsync(author, w).ConfigureAwait(false));
        }
        finally
        {
            gate.Release();
        }

        using var saved = await saving.ConfigureAwait(false);
        Assert.True(
            saved.StatusCode == HttpStatusCode.OK,
            $"PATCH {(int)saved.StatusCode}: {await saved.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");

        // All jobs of the edit have ended, also the automatic recalculation: nothing more comes for this month.
        await DocumentRecalculationWait.UntilSettledAsync(app, w.Document.DocumentId, Month).ConfigureAwait(false);
        var (number, marked) = await SeenAsync(author, w).ConfigureAwait(false);
        return (number, marked, await OlderEditsAsync(w).ConfigureAwait(false));
    }

    /// <summary>For the message only: how many edits of the document look older than its current run.</summary>
    private static async Task<int> OlderEditsAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var found = await db.Database
            .SqlQuery<int>($"""
                SELECT COUNT(*) AS Value
                  FROM aud.CellChange AS c
                  JOIN calc.CalculationRun AS r ON r.DocumentId = c.DocumentId AND r.Status = {CalculationRun.CurrentStatus}
                 WHERE c.DocumentId = {w.Document.DocumentId} AND c.ChangedAt <= r.StartedAt
                """)
            .ToListAsync().ConfigureAwait(false);
        return found.Single();
    }

    /// <summary>The number of the row and whether the results or the card of the month say that it is out of date.</summary>
    private static async Task<(decimal Number, bool Marked)> SeenAsync(HttpClient client, World w)
    {
        var id = w.Document.DocumentId;
        var results = await GetAsync(client, $"/api/v1/documents/{id}/calculation-results?periodKey={Month}").ConfigureAwait(false);
        var card = await GetAsync(client, $"/api/v1/documents/{id}?periodKey={Month}").ConfigureAwait(false);
        var result = Assert.Single(results.EnumerateArray());
        return (Number(result.GetProperty("value")),
                result.GetProperty("isStale").GetBoolean() || card.GetProperty("resultsStale").ValueKind == JsonValueKind.True);
    }

    private static async Task RecalculateAsync(EcrApiFactory app, HttpClient client, World w)
    {
        using var accepted = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{w.Document.DocumentId}/recalculate", UriKind.Relative),
            new { periodKey = Text(Month), sheetDefId = (int?)null }).ConfigureAwait(false);
        var jobId = (await JsonAsync(accepted, HttpStatusCode.Accepted).ConfigureAwait(false)).GetProperty("jobId").GetString()!;
        for (var deadline = DateTime.UtcNow + Patience; ; await Task.Delay(100).ConfigureAwait(false))
        {
            var job = await GetAsync(client, $"/api/v1/jobs/{Uri.EscapeDataString(jobId)}").ConfigureAwait(false);
            var state = job.GetProperty("state").GetString();
            if (state is not ("Queued" or "Running"))
            {
                Assert.True(state == "Succeeded", $"The calculation did not succeed: {job}\n{app.ErrorsText}");
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, $"The calculation did not end: {job}\n{app.ErrorsText}");
        }
    }

    private static async Task<object> EditBodyAsync(HttpClient client, World w, decimal value)
    {
        var table = await GetAsync(client, $"/api/v1/documents/{w.Document.DocumentId}/tables/{w.Document.TableInstanceId}").ConfigureAwait(false);
        var version = table.GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == w.Row).GetProperty("rowVersion").GetString();
        return new
        {
            tableInstanceId = w.Document.TableInstanceId,
            periodKey = Month,
            origin = "UserEdit",
            rows = new[]
            {
                new { rowKey = w.Row, baseVersion = version, cells = new[] { new { columnCode = w.Value, value = Text(value) } } },
            },
        };
    }

    /// <summary>A methodology that gives three times the value of the row, published and bound to the calculated column.</summary>
    private static async Task PublishTripleAsync(HttpClient author, HttpClient publisher, World w)
    {
        var code = $"HLD{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        var methodology = await SendAsync(
            author, HttpMethod.Post, "/api/v1/methodologies",
            new { code, nameL10n = new Dictionary<string, string> { ["en"] = "Held edit" }, kind = 0, group = (string?)null },
            HttpStatusCode.Created).ConfigureAwait(false);
        var versions = $"/api/v1/methodologies/{methodology.GetProperty("id").GetInt32()}/versions";
        var version = await SendAsync(
            author, HttpMethod.Post, versions,
            new { versionNumber = "1.0", copyFromVersionId = (int?)null, level = "Configuration", engine = "Script" },
            HttpStatusCode.OK).ConfigureAwait(false);
        var root = $"{versions}/{version.GetProperty("id").GetInt32()}";

        var saved = await SendAsync(
            author, HttpMethod.Put, root + "/script",
            new { text = $"rows from {w.Table};\noutput OUT_A : t = row.{w.Value} * 3;" }, HttpStatusCode.OK).ConfigureAwait(false);
        Assert.True(saved.GetProperty("diagnostics").GetArrayLength() == 0, $"The script is refused: {saved}");

        var input = JsonSerializer.Serialize(new
        {
            periodKey = new { value = Month },
            documentId = w.Document.DocumentId,
            tableInstanceId = w.Document.TableInstanceId,
            sourceRowKey = w.Row,
            arguments = new object[]
            {
                new { argumentCode = w.Kind, value = (decimal?)null, valueString = "gas", unitId = (int?)null },
                new { argumentCode = w.Value, value = (decimal?)10m, valueString = (string?)null, unitId = (int?)null },
            },
        });
        await SendAsync(
            author, HttpMethod.Put, root + "/tests/case1",
            new { inputJson = input, expectedJson = """{"OUT_A":30}""", tolerance = 0m }, HttpStatusCode.OK).ConfigureAwait(false);
        await SendAsync(
            publisher, HttpMethod.Post, root + "/publish",
            new { changeReason = "Held edit", effectiveFrom = "2099-01-01" }, HttpStatusCode.OK).ConfigureAwait(false);
    }

    /// <summary>An open month of one row with the value 10 and a calculated column.</summary>
    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(Month, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Fixed).ConfigureAwait(false);
        var now = DateTime.UtcNow;

        await using var db = builder.CreateContext();
        var table = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == document.TableDefId).ConfigureAwait(false);
        var codes = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == document.TableDefId)
            .ToDictionaryAsync(c => c.Id, c => c.Code).ConfigureAwait(false);
        var row = await db.RowDefs.AsNoTracking().Where(r => r.TableDefId == document.TableDefId)
            .Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        db.ColumnDefs.Add(new ColumnDef(table.Id, EcrCode.Create("OUT_A"), Name("OUT_A"), 20, CellDataType.Calculated));

        var version = await db.TemplateVersions.SingleAsync(v => v.Id == document.TemplateVersionId).ConfigureAwait(false);
        version.Publish(1, now);
        var project = await db.Projects.SingleAsync(p => p.Id == document.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        var policy = await db.PeriodPolicies.SingleAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods
            .SingleAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == Month).ConfigureAwait(false);
        period.RecomputeBoundaries(policy, SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo());
        period.AdvanceTo(PeriodState.Open, now);
        db.CellValues.Add(new CellValue(
            new CellAddress(document.PeriodKey, document.RowIds[0], document.ColumnDefIds[0]),
            document.TableDefId, new CellValueData { ValueString = "gas" }));
        db.CellValues.Add(new CellValue(
            new CellAddress(document.PeriodKey, document.RowIds[0], document.ColumnDefIds[1]),
            document.TableDefId, new CellValueData { ValueNumeric = 10m }));
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new World(builder, document, table.Code, codes[document.ColumnDefIds[0]], codes[document.ColumnDefIds[1]], row);
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, World w, string[] permissions, GrantLevel? grant)
    {
        var name = $"held_{Guid.NewGuid():N}"[..20];
        await using (var db = w.Builder.CreateContext())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(EcrCode.Create($"H{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Held edit"));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role.Id, p)));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
            if (grant is { } level)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, w.Document.ProjectId, level));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Sign-in: {login.StatusCode}\n{app.ErrorsText}");
        return client;
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false);
        return await JsonAsync(response, HttpStatusCode.OK).ConfigureAwait(false);
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string url, object body, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, new Uri(url, UriKind.Relative)) { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        return await JsonAsync(response, expected).ConfigureAwait(false);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    private static decimal Number(JsonElement value)
        => value.ValueKind == JsonValueKind.String
            ? decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture)
            : value.GetDecimal();

    private static string Text(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>
    /// Holds the save of a person right before its transaction. The handler takes the moment of the edit before it, and no lock is held yet.
    /// Only a PATCH request is held: the jobs run in the same process.
    /// </summary>
    private sealed class SaveGate : DbTransactionInterceptor
    {
        private readonly HttpContextAccessor _requests = new();
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Reached => _reached.Task;

        public void HoldNext() => Volatile.Write(ref _armed, 1);

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _armed) == 1
                && _requests.HttpContext is { } request && HttpMethods.IsPatch(request.Request.Method)
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _reached.TrySetResult();
                await _released.Task.WaitAsync(TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }
}
