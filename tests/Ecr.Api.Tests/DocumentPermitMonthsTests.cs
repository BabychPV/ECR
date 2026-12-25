// tests/Ecr.Api.Tests/DocumentPermitMonthsTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Rule (h), human 08.11: a permit (entry of a published permit type header) must cover the months with data —
/// h1 (Contract tab header field) and h4 (existing violations in «Validate» / Issues), through the real HTTP pipeline,
/// middleware localization and the SQL reader of months.
/// </summary>
/// <remarks>
/// Fixture: document of period 202601 (TestDocumentBuilder), numeric data in January (C2). Permits: «March» valid
/// 01.03–30.11.2026 (does not cover January), «Year» valid all 2026.
/// Red proof: without <c>EnsureHeaderPermitCoversDataAsync</c> the header test gets 200; without
/// <c>PermitCoverageIssues</c> in <c>ValidateDocumentHandler</c> the Issues tests find nothing.
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentPermitMonthsTests(SqlServerFixture sql)
{
    private const string Password = "Api-Doc-PermitM-2026!";
    private const string PermitCode = "PERMIT";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h1")]
    public async Task Header_permit_that_misses_a_month_with_data_is_refused_with_the_explanation()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await PatchPermitAsync(client, app, s, s.MarchPermitId).ConfigureAwait(true);

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal("ECR-HDR-4223", problem.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-HDR-4223.permitNotCoveringMonths", problem.GetProperty("messageKey").GetString());

        // The localized detail names the permit, its validity, the uncovered month and the way out.
        var detail = problem.GetProperty("detail").GetString() ?? string.Empty;
        Assert.Contains("KZ-MARCH", detail, StringComparison.Ordinal);
        Assert.Contains("01.03.2026 – 30.11.2026", detail, StringComparison.Ordinal);
        Assert.Contains("Jan 2026", detail, StringComparison.Ordinal);
        Assert.Contains("Pick a permit valid in those months", detail, StringComparison.Ordinal);
        Assert.Null(await StoredPermitAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// A person who cannot open a table of the document is refused as well: the permit has to cover the data whoever saves it, as it
    /// is for a permit in a row. The answer does not tell in which month the closed table has data.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-hidden-months")]
    [InlineData(false)]
    [InlineData(true)] // closed in January only, by a second role
    public async Task Header_permit_that_misses_a_month_of_a_closed_table_is_refused_without_naming_it(bool onlyInJanuary)
    {
        var s = await ArrangeAsync(closedTable: !onlyInJanuary, closedInJanuary: onlyInJanuary).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await PatchPermitAsync(client, app, s, s.MarchPermitId).ConfigureAwait(true);

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal("ECR-HDR-4223", problem.GetProperty("errorCode").GetString());
        Assert.DoesNotContain("Jan 2026", body, StringComparison.Ordinal);
        var detail = problem.GetProperty("detail").GetString() ?? string.Empty;
        Assert.Contains("does not cover …, where", detail, StringComparison.Ordinal);
        Assert.Contains("ask the document owner or an administrator", detail, StringComparison.Ordinal);
        Assert.Null(await StoredPermitAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h1")]
    public async Task Header_permit_covering_every_month_with_data_is_saved()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await PatchPermitAsync(client, app, s, s.YearPermitId).ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}\n{app.ErrorsText}");
        Assert.Equal(s.YearPermitId, await StoredPermitAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h4")]
    public async Task Existing_header_violation_is_listed_in_validation_with_reason_and_fix()
    {
        var s = await ArrangeAsync(headerPermit: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var finding = await FindingAsync(client, app, s, f => f.GetProperty("tableDefId").GetInt32() == 0
            && f.GetProperty("ruleCode").GetString() == "ECR-HDR-0422").ConfigureAwait(true);

        Assert.Equal("Error", finding.GetProperty("severity").GetString());
        var message = finding.GetProperty("message").GetString() ?? string.Empty;
        Assert.Contains("KZ-MARCH", message, StringComparison.Ordinal);
        Assert.Contains("01.2026", message, StringComparison.Ordinal);
        Assert.Contains("extend the permit's validity", message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h4")]
    public async Task Existing_row_violation_is_listed_in_validation_at_the_permit_cell()
    {
        var s = await ArrangeAsync(rowPermit: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var finding = await FindingAsync(client, app, s, f => f.GetProperty("ruleCode").GetString() == "PERMIT-VALIDITY")
            .ConfigureAwait(true);

        Assert.Equal("Error", finding.GetProperty("severity").GetString());
        Assert.Equal(s.RowKey, finding.GetProperty("rowKey").GetString());
        Assert.Equal(s.PermitColumnCode, finding.GetProperty("columnCode").GetString());
        Assert.Contains("01.2026", finding.GetProperty("message").GetString() ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// Coordinator 08.11: Submit re-checks the rule server-side and refuses with the same explanation as «Validate».
    /// Red without the PermitCoverageIssues step in SubmitSheetHandler: 204, the sheet is submitted.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h4")]
    public async Task Submit_of_a_sheet_with_a_row_permit_violation_is_refused_with_the_explanation()
    {
        var s = await ArrangeAsync(rowPermit: true, submittable: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/submit", UriKind.Relative),
            new { sheetDefId = s.SheetDefId, periodKey = 202601 }).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("ECR-SUB-4221", JsonDocument.Parse(body).RootElement.GetProperty("errorCode").GetString());
        Assert.Contains("KZ-MARCH", body, StringComparison.Ordinal);
        Assert.Contains("01.2026", body, StringComparison.Ordinal);
        Assert.Contains("extend the permit", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// Human 08.11: a permit valid from 15 January still covers January (no Error), and Issues names the partial days in a
    /// non-blocking Warning. Red before: no Warning finding.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h4")]
    public async Task A_permit_starting_mid_month_is_a_warning_naming_the_days_not_an_error()
    {
        var s = await ArrangeAsync(rowPermit: true, rowEntry: "midJan").ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var finding = await FindingAsync(client, app, s, f => f.GetProperty("ruleCode").GetString() == "PERMIT-VALIDITY")
            .ConfigureAwait(true);

        Assert.Equal("Warning", finding.GetProperty("severity").GetString());
        Assert.Equal(s.RowKey, finding.GetProperty("rowKey").GetString());
        var message = finding.GetProperty("message").GetString() ?? string.Empty;
        Assert.Contains("KZ-MIDJAN", message, StringComparison.Ordinal);
        Assert.Contains("15.01–31.01.2026", message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Human 08.11 («Попередження», F13-p210): a row whose only January value is CALCULATED and whose permit starts in
    /// March is listed in Issues as a Warning at the permit cell — permit, validity, the month, the permit-only fix
    /// («that month», no «clear the values»). Red before: the row was not listed at all.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h4")]
    public async Task A_calculated_only_month_outside_the_permit_is_a_warning_naming_the_permit_fix()
    {
        var s = await ArrangeAsync(rowPermit: true, calculatedData: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var finding = await FindingAsync(client, app, s, f => f.GetProperty("ruleCode").GetString() == "PERMIT-VALIDITY")
            .ConfigureAwait(true);

        Assert.Equal("Warning", finding.GetProperty("severity").GetString());
        Assert.Equal(s.RowKey, finding.GetProperty("rowKey").GetString());
        Assert.Equal(s.PermitColumnCode, finding.GetProperty("columnCode").GetString());
        var message = finding.GetProperty("message").GetString() ?? string.Empty;
        Assert.Contains("KZ-MARCH", message, StringComparison.Ordinal);
        Assert.Contains("01.03.2026 – 30.11.2026", message, StringComparison.Ordinal);
        Assert.Contains("01.2026", message, StringComparison.Ordinal);
        Assert.Contains("valid in that month", message, StringComparison.Ordinal);
        Assert.DoesNotContain("clear", message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Human 08.11 («Попередження»): calculated months outside the permit never block Submit (nor ask to confirm). Red if
    /// the calculated-months finding were an Error: 422 ECR-SUB-4221.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h4")]
    public async Task Submit_is_not_blocked_by_calculated_only_months_outside_the_permit()
    {
        var s = await ArrangeAsync(rowPermit: true, submittable: true, calculatedData: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/submit", UriKind.Relative),
            new { sheetDefId = s.SheetDefId, periodKey = 202601 }).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
    }

    /// <summary>
    /// Human 08.11 («Попередження», header): the document's only January value is CALCULATED and the header permit starts
    /// in March — Issues lists one Warning at the header field naming the permit, validity, the month and the permit-only
    /// fix. Red before: no header finding at all (the reader counted entered values only).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h4")]
    public async Task Header_calculated_only_month_outside_the_permit_is_a_warning_at_the_header_field()
    {
        var s = await ArrangeAsync(headerPermit: true, calculatedData: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var finding = await FindingAsync(client, app, s, f => f.GetProperty("tableDefId").GetInt32() == 0
            && f.GetProperty("ruleCode").GetString() == "ECR-HDR-0422").ConfigureAwait(true);

        Assert.Equal("Warning", finding.GetProperty("severity").GetString());
        var message = finding.GetProperty("message").GetString() ?? string.Empty;
        Assert.Contains("\"Permit\"", message, StringComparison.Ordinal);
        Assert.Contains("KZ-MARCH", message, StringComparison.Ordinal);
        Assert.Contains("01.03.2026 – 30.11.2026", message, StringComparison.Ordinal);
        Assert.Contains("01.2026", message, StringComparison.Ordinal);
        Assert.Contains("valid in that month or extend", message, StringComparison.Ordinal);
        Assert.DoesNotContain("clear", message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A month holding both an entered and a calculated value is a month with data: one Error at the header field (blocking,
    /// unchanged), no Warning repeating it. Red if calculated-only months were not reduced by entered months: two findings.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h4")]
    public async Task Header_month_with_entered_and_calculated_values_stays_an_error()
    {
        var s = await ArrangeAsync(headerPermit: true, calculatedData: true, enteredToo: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var finding = await FindingAsync(client, app, s, f => f.GetProperty("tableDefId").GetInt32() == 0
            && f.GetProperty("ruleCode").GetString() == "ECR-HDR-0422").ConfigureAwait(true);

        Assert.Equal("Error", finding.GetProperty("severity").GetString());
        Assert.Contains("clear the values", finding.GetProperty("message").GetString() ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>Calculated-only months never refuse the header save (ECR-HDR-4223 is for entered/imported months).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h1")]
    public async Task Header_permit_missing_only_calculated_months_is_saved()
    {
        var s = await ArrangeAsync(calculatedData: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await PatchPermitAsync(client, app, s, s.MarchPermitId).ConfigureAwait(true);

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal(s.MarchPermitId, await StoredPermitAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// Calculated-only months outside the HEADER permit never block Submit. Red if the header Warning were an Error: 422.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "ACC-1108-h4")]
    public async Task Submit_is_not_blocked_by_calculated_only_months_outside_the_header_permit()
    {
        var s = await ArrangeAsync(headerPermit: true, submittable: true, calculatedData: true).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/submit", UriKind.Relative),
            new { sheetDefId = s.SheetDefId, periodKey = 202601 }).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
    }

    private static Uri HeaderUri(long documentId)
        => new($"/api/v1/documents/{documentId.ToString(CultureInfo.InvariantCulture)}/header", UriKind.Relative);

    private static async Task<JsonElement> FindingAsync(
        HttpClient client, EcrApiFactory app, Scenario s, Func<JsonElement, bool> match)
    {
        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/validate", UriKind.Relative),
            new { periodKey = 202601 }).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"validate: {response.StatusCode}: {body}\n{app.ErrorsText}");

        var findings = JsonDocument.Parse(body).RootElement.GetProperty("messages").EnumerateArray().Select(f => f.Clone()).ToList();
        var found = findings.Where(match).ToList();
        Assert.True(found.Count == 1, $"очікувалась одна знахідка, є {found.Count}: {body}");
        return found[0];
    }

    private static async Task<HttpResponseMessage> PatchPermitAsync(HttpClient client, EcrApiFactory app, Scenario s, long entryId)
    {
        var get = await client.GetAsync(HeaderUri(s.DocumentId)).ConfigureAwait(false);
        var getBody = await get.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(get.StatusCode == HttpStatusCode.OK, $"GET header: {get.StatusCode}: {getBody}\n{app.ErrorsText}");
        var baseVersion = JsonDocument.Parse(getBody).RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;

        return await client.PatchAsJsonAsync(
            HeaderUri(s.DocumentId),
            new
            {
                fields = new[] { new { code = PermitCode, value = (object?)entryId.ToString(CultureInfo.InvariantCulture), isEmpty = false } },
                baseVersion,
            }).ConfigureAwait(false);
    }

    private async Task<long?> StoredPermitAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.DocumentHeaderValues.AsNoTracking()
            .Where(v => v.DocumentId == s.DocumentId && v.HeaderFieldDefId == s.PermitFieldId)
            .Select(v => v.ValueRegistryEntryId)
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>
    /// Document 202601 with numeric data in January; a published permit type whose header registry holds «March» and
    /// «Year»; header field PERMIT targets that header. <paramref name="headerPermit"/> stores «March» in the header;
    /// <paramref name="rowPermit"/> adds a permit Lookup column to the table and stores «March» in the row with data.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(
        bool headerPermit = false, bool rowPermit = false, bool submittable = false, bool calculatedData = false,
        string rowEntry = "march", bool enteredToo = false, bool closedTable = false, bool closedInJanuary = false)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(columnCount: enteredToo ? 3 : 2, rowCount: 1).ConfigureAwait(false);
        if (submittable)
        {
            // D-441: a Scheduled period cannot be submitted — open it; the sheet is part of the document.
            await builder.OpenPeriodAsync(document).ConfigureAwait(false);
        }

        await using var db = builder.CreateContext();
        if (submittable)
        {
            db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
        }

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create($"PRM_PM{tag}"), Text("Permit header"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var type = new PermitTypeDef(EcrCode.Create($"PM{tag}"), Text("Water permit"), PermitCategory.Water, registry.Id);
        type.Publish(null, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        db.PermitTypeDefs.Add(type);

        var march = new RegistryEntry(registry.Id, EcrCode.Create("MAR"), Text("KZ-MARCH"));
        march.SetValidity(new DateOnly(2026, 3, 1), new DateOnly(2026, 12, 1));
        var year = new RegistryEntry(registry.Id, EcrCode.Create("YEAR"), Text("KZ-YEAR"));
        year.SetValidity(new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1));
        var midJan = new RegistryEntry(registry.Id, EcrCode.Create("MIDJAN"), Text("KZ-MIDJAN"));
        midJan.SetValidity(new DateOnly(2026, 1, 15), new DateOnly(2027, 1, 1));
        db.RegistryEntries.AddRange(march, year, midJan);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var permit = new HeaderFieldDef(document.TemplateVersionId, EcrCode.Create(PermitCode), Text("Permit"), 0, CellDataType.Lookup);
        permit.SetLookup(registry.Id);
        db.HeaderFieldDefs.Add(permit);
        await db.SaveChangesAsync().ConfigureAwait(false);

        // January data: C2 (Decimal) of the only row.
        db.CellValues.Add(new CellValue(
            new CellAddress(document.PeriodKey, document.RowIds[0], document.ColumnDefIds[1]),
            document.TableDefId, new CellValueData { ValueNumeric = 12m, IsCalculated = calculatedData }));
        if (enteredToo)
        {
            // Mixed January: an entered value in C3 beside the calculated C2.
            db.CellValues.Add(new CellValue(
                new CellAddress(document.PeriodKey, document.RowIds[0], document.ColumnDefIds[2]),
                document.TableDefId, new CellValueData { ValueNumeric = 5m }));
        }

        var permitColumnCode = string.Empty;
        if (rowPermit)
        {
            permitColumnCode = $"PRM{tag}";
            var column = new ColumnDef(document.TableDefId, EcrCode.Create(permitColumnCode), Text("Permit number"), 9, CellDataType.Lookup);
            column.SetLookup(registry.Id);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.CellValues.Add(new CellValue(
                new CellAddress(document.PeriodKey, document.RowIds[0], column.Id),
                document.TableDefId, new CellValueData { ValueRegistryEntryId = rowEntry == "midJan" ? midJan.Id : march.Id }));
        }

        if (headerPermit)
        {
            db.DocumentHeaderValues.Add(new DocumentHeaderValue(
                document.DocumentId, permit.Id, new DocumentHeaderValueData { ValueRegistryEntryId = march.Id }));
        }

        var userName = $"prmm_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);

        var role = new Role(EcrCode.Create($"PRMM_{Guid.NewGuid():N}"), Text("Permit months"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, "Registry.View"));
        if (submittable)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, "Document.Submit"));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Write));
        if (closedTable)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Table, document.TableDefId, GrantLevel.None, isDeny: true));
        }

        if (closedInJanuary)
        {
            var closing = new Role(EcrCode.Create($"PRMC_{Guid.NewGuid():N}"), Text("Closed in January"));
            db.Roles.Add(closing);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.RolePermissions.Add(new RolePermission(closing.Id, "Document.View"));
            db.ResourceGrants.Add(new ResourceGrant(closing.Id, ResourceKind.Table, document.TableDefId, GrantLevel.None, isDeny: true));
            var assignment = new RoleAssignment(closing.Id, user.Id, null);
            assignment.SetScope(RoleAssignmentScope.Create(
                [document.ProjectId], periodFrom: new PeriodKey(202601), periodTo: new PeriodKey(202601)));
            db.RoleAssignments.Add(assignment);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        var rowKey = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == document.PeriodKey.Value && r.Id == document.RowIds[0])
            .Select(r => r.RowKeyValue)
            .SingleAsync().ConfigureAwait(false);

        return new Scenario(document.DocumentId, permit.Id, userName, march.Id, year.Id, rowKey, permitColumnCode, document.SheetDefId);
    }

    private sealed record Scenario(
        long DocumentId, int PermitFieldId, string UserName, long MarchPermitId, long YearPermitId, string RowKey, string PermitColumnCode,
        int SheetDefId);
}
