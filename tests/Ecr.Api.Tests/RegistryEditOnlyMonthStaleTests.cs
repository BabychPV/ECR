// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Card fx-registry-change-month-without-run: a template formula reads a registry; the person types a value, the edit calculates the
/// formula cell, and nobody ever recalculates the month, so it has no row in <c>calc.CalculationRun</c>. The registry changes: the
/// calculated number is old, and the month must be marked out of date.
/// </summary>
/// <remarks>
/// The registry read of the formula is the edge <c>cfg.RegistryUse</c> of the template formula (<see cref="RegistryUse.ForTemplateFormula"/>):
/// the formula names the registry (<c>REGCOUNT</c> inside a factor that is 1 whatever the registry holds), and the real publish writes
/// the edge (RU01, <c>TemplateRegistryUses</c>); the test only checks that it is there. The value is typed through the real
/// <c>PATCH …/cells</c>, and the mark is read through the real <c>GET …/calc-status</c> and the single freshness source.
/// <para>
/// Mutation (by reading; not run): drop <c>RunlessRegistriesJson</c> in <c>MethodologyStore</c> - this test and
/// <c>One_filled_row_among_empty_ones_marks_the_month</c> are red; drop <c>cv.IsCalculated = 1</c> in <c>StaleFormulaRegistries.EditOnly</c> -
/// the empty rows test is red; replace the check of the run by a journal of the calculation - the one-row test is green only if the mark stays.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class RegistryEditOnlyMonthStaleTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Password = "Registry-Edit-Only-1!";

    private static readonly TimeZoneInfo SiteZone = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();

    private static readonly TimeSpan RecalcDeadline = TimeSpan.FromSeconds(60);

    private static readonly string[] Permissions = ["Document.View", "Template.View", "Template.Edit", "Template.Publish"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task Registry_entry_change_marks_a_month_calculated_only_by_edits()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

        // The author saves FX = [C2] * 2 * (a factor that reads the registry, always 1) and publishes the version: the publish writes
        // the formula graph the edit recalculates by, and the edge "the formula reads the registry" (cfg.RegistryUse).
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);

        // The person types C2 = 21; the edit calculates FX = [C2] * 2.
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);
        Assert.True(await CalculatedCellsAsync(s).ConfigureAwait(true) > 0, "precondition: the edit stored the calculated value of FX");

        var before = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.False(Stale(before, s.PeriodKey), $"precondition: nothing changed yet, the month is not out of date.\n{before}");

        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await Task.Delay(GetCacheDelay()).ConfigureAwait(true);

        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        var after = await StatusAsync(app, client, s).ConfigureAwait(true);
        Assert.True(
            Stale(after, s.PeriodKey) && freshness.Stale && freshness.Registries.Contains(s.RegistryCode, StringComparison.Ordinal),
            $"expected: month {s.PeriodKey} out of date after the change of registry {s.RegistryCode} (FX = 42 was calculated from it); "
            + Describe(after, freshness));
    }

    private sealed record CalculationFreshnessText(bool Stale, DateTime? CalculatedAt, DateTime? InputsChangedAt, string Registries);

    /// <param name="Builder">Builder of the document.</param>
    /// <param name="Document">Document.</param>
    /// <param name="PeriodKey">Month.</param>
    /// <param name="InputCode">The input column that a formula reads.</param>
    /// <param name="FormulaCode">The formula column.</param>
    /// <param name="FormulaColumnId">Id of the formula column.</param>
    /// <param name="IndirectCode">Code of the column that reads the formula cell; null - none.</param>
    /// <param name="RegistryId">Registry.</param>
    /// <param name="RegistryCode">Code of the registry.</param>
    /// <param name="UserName">User of the edits.</param>
    /// <param name="OtherInputCode">The input column that no formula reads (C1).</param>
    /// <param name="IndirectColumnId">FY = [FX] * 3 - a formula that reads the formula cell; <c>null</c> - no such column.</param>
    private sealed record Scenario(
        TestDocumentBuilder Builder, TestDocument Document, int PeriodKey, string InputCode, string OtherInputCode, string FormulaCode,
        int FormulaColumnId, int? IndirectColumnId, string? IndirectCode, int RegistryId, string RegistryCode, string UserName);

    /// <summary>The short cache of the calc status (four seconds) is outlived, so that the second answer is not the first one.</summary>
    private static TimeSpan GetCacheDelay()
        => Ecr.Application.Documents.CalcStatus.GetDocumentCalcStatusHandler.CacheLifetime + TimeSpan.FromSeconds(1);

    private static bool Stale(JsonElement status, int periodKey)
        => status.GetProperty("resultsStale").ValueKind == JsonValueKind.True
           && status.GetProperty("staleMonths").EnumerateArray().Any(m => m.GetProperty("periodKey").GetInt32() == periodKey);

    private static string Show(JsonElement status, string name)
        => status.TryGetProperty(name, out var value) ? value.GetRawText() : "absent";

    private static string Describe(JsonElement status, CalculationFreshnessText freshness)
        => $"shown: calc-status resultsStale={Show(status, "resultsStale")}, staleMonths={Show(status, "staleMonths")}; "
           + $"freshness stale={freshness.Stale}, calculatedAt={freshness.CalculatedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "null"}, "
           + $"inputsChangedAt={freshness.InputsChangedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "null"}, "
           + $"registries=[{freshness.Registries}]";

    /// <summary>
    /// Saves FX (and FY, if the scenario has it) and publishes the version; then checks that the publish recorded the edge of FX to the
    /// registry, so that nothing in these tests stands in for it.
    /// </summary>
    private static async Task PublishFormulasAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        await SaveFormulaAsync(
                app, client, s, s.FormulaColumnId,
                $"[{s.InputCode}] * 2 * IFERROR(REGCOUNT('{s.RegistryCode}', 1 = 1) * 0 + 1, 1)")
            .ConfigureAwait(false);
        if (s.IndirectColumnId is { } indirect)
        {
            await SaveFormulaAsync(app, client, s, indirect, $"[{s.FormulaCode}] * 3").ConfigureAwait(false);
        }

        _ = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PostAsJsonAsync(
                    new Uri(
                        string.Create(CultureInfo.InvariantCulture, $"/api/v1/template-versions/{s.Document.TemplateVersionId}/publish"),
                        UriKind.Relative),
                    new { reason = "formula that reads a registry" }))
            .ConfigureAwait(false);

        await using var db = s.Builder.CreateContext();
        var formulaId = await db.FormulaDefs.AsNoTracking()
            .Where(f => f.ColumnDefId == s.FormulaColumnId && !f.IsDeleted)
            .OrderByDescending(f => f.Id)
            .Select(f => f.Id)
            .FirstAsync()
            .ConfigureAwait(false);
        var uses = await db.RegistryUses.AsNoTracking()
            .Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource && u.SourceId == formulaId)
            .Select(u => u.RegistryDefId)
            .ToListAsync()
            .ConfigureAwait(false);
        Assert.True(
            uses.Exists(id => id == s.RegistryId),
            $"precondition: the publish records that formula {formulaId} (FX) reads registry {s.RegistryCode} (cfg.RegistryUse, kind 0); "
            + $"recorded: [{string.Join(",", uses)}]");
        if (s.IndirectColumnId is { } fy)
        {
            var indirectUses = await db.RegistryUses.AsNoTracking()
                .CountAsync(u => u.SourceKind == RegistryUse.TemplateFormulaSource
                                 && db.FormulaDefs.Any(f => f.Id == u.SourceId && f.ColumnDefId == fy && !f.IsDeleted))
                .ConfigureAwait(false);
            Assert.True(indirectUses == 0, $"precondition: FY reads only the cell FX, it has no edge of its own; found {indirectUses}");
        }
    }

    private static async Task SaveFormulaAsync(EcrApiFactory app, HttpClient client, Scenario s, int columnId, string expression)
        => _ = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PutAsJsonAsync(
                    new Uri(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"/api/v1/template-versions/{s.Document.TemplateVersionId}/tables/{s.Document.TableDefId}/formulas/column/{columnId}"),
                        UriKind.Relative),
                    new { dialect = "Template", expression }))
            .ConfigureAwait(false);

    /// <summary>A registry entry changes: the revision rises, the unit of work stamps <c>DataChangedAt</c>.</summary>
    private static async Task ChangeRegistryAsync(Scenario s)
    {
        await BumpRegistryAsync(s).ConfigureAwait(false);
        await MarkRegistryMonthsAsync(s).ConfigureAwait(false);
    }

    private static async Task BumpRegistryAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        (await db.RegistryDefs.SingleAsync(r => r.Id == s.RegistryId).ConfigureAwait(false)).BumpDataRevision();
        _ = await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task MarkRegistryMonthsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();

        // The answer is stored when the registry changes: the intent is written with the change, the job (here called by hand, so the
        // test does not wait for the dispatcher) writes the marks, and the readers only look them up.
        var waiting = await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM itg.RecalcOutbox WHERE Kind = {RecalcIntents.RegistryMonthMark} AND DedupKey = {"registry" + s.RegistryId.ToString(CultureInfo.InvariantCulture)}")
            .SingleAsync().ConfigureAwait(false);
        Assert.True(waiting + await DispatchedAsync(db, s.RegistryId).ConfigureAwait(false) >= 1, "the change of the registry writes the intent to mark the months");
        var handler = new RegistryMonthMarkIntentHandler(db, new SystemClock());
        _ = await handler.DispatchAsync(JsonSerializer.Serialize(new RecalcIntents.RegistryMonthMarkPayload(s.RegistryId), JsonSerializerOptions.Web), CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static Task<int> DispatchedAsync(EcrDbContext db, int registryId)
        => db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM itg.RecalcOutbox WHERE Kind = {RecalcIntents.RegistryMonthMark} AND DedupKey = {"registry" + registryId.ToString(CultureInfo.InvariantCulture)} AND DispatchedAt IS NOT NULL")
            .SingleAsync();

    private static async Task ExpectNoRunAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var runs = await db.CalculationRuns.AsNoTracking()
            .CountAsync(r => r.ProjectId == s.Document.ProjectId && r.PeriodKey == s.PeriodKey).ConfigureAwait(false);
        Assert.True(runs == 0, $"precondition: the month {s.PeriodKey} has no calculation run, found {runs}");
    }

    /// <summary>Stored calculated cells of the month in FX (<c>doc.CellValue.IsCalculated = 1</c>).</summary>
    private static async Task<int> CalculatedCellsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.CellValues.AsNoTracking()
            .CountAsync(c => c.PeriodKeyValue == s.PeriodKey && c.ColumnDefId == s.FormulaColumnId && c.IsCalculated)
            .ConfigureAwait(false);
    }

    /// <summary>The freshness of the month, read by the month (results panel) and by the year (one batch): both must agree.</summary>
    private static async Task<CalculationFreshnessText> FreshnessAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var store = new MethodologyStore(db);
        var f = await store.GetCalculationFreshnessAsync(
            s.Document.DocumentId, s.PeriodKey, null, CancellationToken.None).ConfigureAwait(false);
        var many = (await store.GetCalculationFreshnessManyAsync(
            s.Document.DocumentId, [s.PeriodKey], null, CancellationToken.None).ConfigureAwait(false))[s.PeriodKey];
        var month = string.Join(",", f.ChangedRegistryCodes);
        var year = string.Join(",", many.ChangedRegistryCodes);
        Assert.True(
            f.IsStale == many.IsStale && f.CalculatedAt == many.CalculatedAt && string.Equals(month, year, StringComparison.Ordinal),
            $"the month and the year answer alike: month stale={f.IsStale} [{month}], year stale={many.IsStale} [{year}]");
        return new CalculationFreshnessText(f.IsStale, f.CalculatedAt, f.InputsChangedAt, month);
    }

    private static async Task<JsonElement> StatusAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        var body = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"/api/v1/documents/{s.Document.DocumentId}/calc-status?periodKey={s.PeriodKey}"),
                    UriKind.Relative)))
            .ConfigureAwait(false);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>Types <paramref name="value"/> into column <paramref name="code"/> of the row number <paramref name="row"/> (by key).</summary>
    private static async Task PatchAsync(EcrApiFactory app, HttpClient client, Scenario s, int row, string code, decimal value)
    {
        var rows = (await SliceAsync(app, client, s).ConfigureAwait(false)).GetProperty("rows").EnumerateArray()
            .Select(r => (Key: r.GetProperty("rowKey").GetString()!, Version: r.GetProperty("rowVersion").GetString()!))
            .OrderBy(r => r.Key, StringComparer.Ordinal)
            .ToList();
        var target = rows[row];

        _ = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PatchAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Document.DocumentId}/cells", UriKind.Relative),
                    new
                    {
                        tableInstanceId = s.Document.TableInstanceId,
                        periodKey = s.PeriodKey,
                        origin = "UserEdit",
                        rows = new object[]
                        {
                            new
                            {
                                rowKey = target.Key,
                                baseVersion = target.Version,
                                cells = new object[] { new { columnCode = code, value = value.ToString(CultureInfo.InvariantCulture) } },
                            },
                        },
                    }))
            .ConfigureAwait(false);
    }

    /// <summary>Waits until column <paramref name="code"/> of the row number <paramref name="row"/> shows <paramref name="expected"/>.</summary>
    private static async Task ExpectFormulaAsync(EcrApiFactory app, HttpClient client, Scenario s, int row, string code, decimal expected)
    {
        var deadline = DateTime.UtcNow + RecalcDeadline;
        decimal? seen = null;
        var last = string.Empty;
        while (true)
        {
            var slice = await SliceAsync(app, client, s).ConfigureAwait(false);
            last = slice.GetRawText();
            var shown = slice.GetProperty("rows").EnumerateArray()
                .OrderBy(r => r.GetProperty("rowKey").GetString(), StringComparer.Ordinal)
                .ElementAt(row);
            seen = Number(shown.GetProperty("cells"), code);
            if (seen == expected)
            {
                return;
            }

            if (DateTime.UtcNow > deadline)
            {
                break;
            }

            await Task.Delay(200).ConfigureAwait(false);
        }

        Assert.Fail(
            $"precondition: the edit calculates {code} = {expected.ToString(CultureInfo.InvariantCulture)} in row {row}; "
            + $"shown {seen?.ToString(CultureInfo.InvariantCulture) ?? "null"}.\n{last}\n{app.ErrorsText}");
    }

    private static decimal? Number(JsonElement cells, string code)
    {
        if (!cells.TryGetProperty(code, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDecimal(),
            JsonValueKind.String => decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null,
            _ => null,
        };
    }

    private static async Task<JsonElement> SliceAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        var body = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Document.DocumentId}/tables/{s.Document.TableInstanceId}", UriKind.Relative)))
            .ConfigureAwait(false);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<string> ExpectAsync(EcrApiFactory app, HttpStatusCode expected, Task<HttpResponseMessage> call)
    {
        using var response = await call.ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(
            response.StatusCode == expected,
            $"{(int)response.StatusCode} instead of {(int)expected}\n{body}\n{app.ErrorsText}");
        return body;
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Sign-in {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>
    /// A table of <paramref name="rowCount"/> rows: C1, C2 input, FX - a formula column (its formula is saved and published by the test),
    /// FY when <paramref name="indirect"/>, and a registry; the month is open, the project active; the user may view, write and author
    /// the template, and has the permissions <paramref name="extra"/>. The month is the present one, or <paramref name="month"/> with a project of its year.
    /// The grant on the project is <paramref name="level"/>; it is given here, as the running application keeps the rights of a user who has signed in.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(int rowCount = 2, bool indirect = false, IReadOnlyList<string>? extra = null, int? month = null,
        GrantLevel level = GrantLevel.Write)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var siteToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SiteZone));
        var periodKey = month ?? ((siteToday.Year * 100) + siteToday.Month);
        var document = await builder.BuildAsync(periodKey, columnCount: 2, rowCount: rowCount, rowMode: TableRowMode.Fixed)
            .ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

        await using var db = builder.CreateContext();
        var other = await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == document.ColumnDefIds[0]).ConfigureAwait(false);
        var input = await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == document.ColumnDefIds[1]).ConfigureAwait(false);
        var fx = new ColumnDef(document.TableDefId, EcrCode.Create("FX"), Name("FX"), 3, CellDataType.Formula);
        db.ColumnDefs.Add(fx);
        ColumnDef? fy = null;
        if (indirect)
        {
            fy = new ColumnDef(document.TableDefId, EcrCode.Create("FY"), Name("FY"), 4, CellDataType.Formula);
            db.ColumnDefs.Add(fy);
        }

        var registry = new RegistryDef(EcrCode.Create($"RE{tag}"), Name("Registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var name = $"rgeo_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Registry edit only" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var permission in Permissions.Concat(extra ?? []))
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, level));

        var project = await db.Projects.FirstAsync(p => p.Id == document.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        if (month is not null)
        {
            var (first, last) = (new DateOnly(periodKey / 100, 1, 1), new DateOnly(periodKey / 100, 12, 31));
            _ = await db.Projects.Where(p => p.Id == project.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodStart, first).SetProperty(p => p.PeriodEnd, last)).ConfigureAwait(false);
        }

        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods.FirstAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey)
            .ConfigureAwait(false);
        period.RecomputeBoundaries(policy, SiteZone);
        period.AdvanceTo(PeriodState.Open, now);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Scenario(
            builder, document, periodKey, input.Code, other.Code, fx.Code, fx.Id, fy?.Id, fy?.Code, registry.Id, registry.Code, name);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
