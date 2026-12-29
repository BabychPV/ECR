// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.OtherSheet.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A submission calculates the formulas of its own sheet and reads the other sheets as they are stored. Sheet B has only a template formula,
/// OUT = [A].[FX] * 3, and no methodology; FX = [C2] * (entries of the registry) is a formula of sheet A. While FX is old or not calculated yet,
/// B must not be submitted with a number made from it: either the submission is refused, or the number is the one of a full recalculation.
/// </summary>
/// <remarks>
/// Cards fx-registry-indirect-month-without-run and fx-opened-period-intent-not-proven. One entry: FX = 21, OUT = 63; two entries: FX = 42,
/// OUT = 126.
/// </remarks>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    private const decimal Input = 21m;

    private const decimal OutWithOneEntry = 63m;

    private const decimal OutWithTwoEntries = 126m;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-indirect-month-without-run")]
    public async Task A_sheet_that_reads_an_old_registry_number_of_another_sheet_is_not_submitted_with_it()
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);

        await AddEntryAsync(s, "E2").ConfigureAwait(true);
        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.True((await FreshnessAsync(s).ConfigureAwait(true)).Stale, "precondition: the month is marked after the change of the registry");

        await ExpectRefusedOrRightAsync(app, submitter, s, b).ConfigureAwait(true);

        // What the refusal asks for is enough: after the recalculation the sheet goes through with the new number.
        await RecalculateAsync(app, author, s).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithTwoEntries).ConfigureAwait(true);
        if (await StatusOfAsync(s, b).ConfigureAwait(true) != DocumentStatus.Submitted)
        {
            _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, b.SheetDefId)).ConfigureAwait(true);
        }

        Assert.Equal(OutWithTwoEntries, await OutAsync(s, b).ConfigureAwait(true));
    }

    /// <summary>The sheet that reads the registry itself is calculated by its own submission: it needs no refusal.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-indirect-month-without-run")]
    public async Task A_sheet_that_reads_the_registry_itself_is_submitted_with_the_new_number()
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);

        await AddEntryAsync(s, "E2").ConfigureAwait(true);
        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, s.Document.SheetDefId)).ConfigureAwait(true);
        await ExpectFormulaAsync(app, author, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
    }

    /// <summary>
    /// The month has just been opened and its recalculation could not be queued (the intent waits for the next attempt): sheet A holds a
    /// value and no calculated number. Nobody submits or approves B until the month is calculated. The refusal says that a month was opened, and
    /// what it asks for is enough: after "Recalculate whole document" the stored recalculation still waits for the queue, but not for this document.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-opened-period-intent-not-proven")]
    public async Task A_sheet_of_a_month_whose_opening_recalculation_waits_is_held_until_a_person_recalculates_it(bool alreadySubmitted)
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        await AddEntryAsync(s, "E2").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        var submitterName = await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, submitterName).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await StoreInputWithoutCalculationAsync(s).ConfigureAwait(true);
        await WaitingOpenedPeriodAsync(s).ConfigureAwait(true);
        if (alreadySubmitted)
        {
            await using var db = s.Builder.CreateContext();
            var userId = await db.Users.Where(u => u.UserName == submitterName).Select(u => u.Id).SingleAsync().ConfigureAwait(true);
            var state = new ApprovalState(s.Document.DocumentId, b.SheetDefId, s.PeriodKey);
            state.Submit(userId, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            _ = await db.SaveChangesAsync().ConfigureAwait(true);
        }

        Task<HttpResponseMessage> ActAsync() => alreadySubmitted ? ApproveAsync(approver, s, b) : SubmitAsync(submitter, s, b.SheetDefId);

        var refusal = await ExpectAsync(app, HttpStatusCode.UnprocessableEntity, ActAsync()).ConfigureAwait(true);
        Assert.Contains("err.ECR-SUB-4221.openedMonthFailingNoRight", refusal, StringComparison.Ordinal);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"{s.PeriodKey / 100}-{s.PeriodKey % 100:D2}"), refusal, StringComparison.Ordinal);

        await RecalculateAsync(app, author, s).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithTwoEntries).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var key = RecalcIntents.ForOpenedPeriods(s.Document.ProjectId, [s.PeriodKey]).DedupKey;
            Assert.Equal(1, await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM itg.RecalcOutbox WHERE DedupKey = {key} AND DispatchedAt IS NULL")
                .SingleAsync().ConfigureAwait(true));
        }

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, ActAsync()).ConfigureAwait(true);
        Assert.Equal(OutWithTwoEntries, await OutAsync(s, b).ConfigureAwait(true));
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, Scenario s, Reader b)
        => client.PostAsJsonAsync(
            new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.Document.DocumentId}/approve"), UriKind.Relative),
            new { sheetDefId = b.SheetDefId, periodKey = s.PeriodKey, approved = true, reason = (string?)null });

    private sealed record Reader(int SheetDefId, int TableDefId, int OutColumnId, long RowId);

    /// <summary>Submits B: refused with 422, or accepted with the number of a full recalculation. Anything else is the defect.</summary>
    private static async Task ExpectRefusedOrRightAsync(EcrApiFactory app, HttpClient client, Scenario s, Reader b)
    {
        using var response = await SubmitAsync(client, s, b.SheetDefId).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        var number = await OutAsync(s, b).ConfigureAwait(false);
        Assert.True(
            response.StatusCode == HttpStatusCode.UnprocessableEntity
            || (response.StatusCode == HttpStatusCode.NoContent && number == OutWithTwoEntries),
            $"submit: {(int)response.StatusCode}, OUT = {ShowNumber(number)}, a full recalculation gives {OutWithTwoEntries}\n{body}\n{app.ErrorsText}");
    }

    private static string ShowNumber(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "null";

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient client, Scenario s, int sheetDefId)
        => client.PostAsJsonAsync(
            new Uri(string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{s.Document.DocumentId}/submit"), UriKind.Relative),
            new { sheetDefId, periodKey = s.PeriodKey });

    private static async Task<DocumentStatus?> StatusOfAsync(Scenario s, Reader b)
    {
        await using var db = s.Builder.CreateContext();
        return await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Document.DocumentId && a.SheetDefId == b.SheetDefId && a.PeriodKey == s.PeriodKey)
            .Select(a => (DocumentStatus?)a.Status)
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }

    private static async Task<decimal?> OutAsync(Scenario s, Reader b)
    {
        await using var db = s.Builder.CreateContext();
        return await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == s.PeriodKey && c.TableRowId == b.RowId && c.ColumnDefId == b.OutColumnId)
            .Select(c => c.ValueNumeric)
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }

    private static async Task ExpectOutAsync(EcrApiFactory app, Scenario s, Reader b, decimal expected)
    {
        var deadline = DateTime.UtcNow + RecalcDeadline;
        decimal? seen;
        while ((seen = await OutAsync(s, b).ConfigureAwait(false)) != expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200).ConfigureAwait(false);
        }

        Assert.True(seen == expected, $"precondition: OUT = {expected}, stored {ShowNumber(seen)}\n{app.ErrorsText}");
    }

    /// <summary>
    /// Waits for the jobs of the edit and the intent of the registry: while they live, every submission is refused, whatever the numbers are.
    /// </summary>
    private static async Task QueueIsEmptyAsync(EcrApiFactory app, Scenario s)
    {
        var deadline = DateTime.UtcNow + RecalcDeadline;
        var key = "registry" + s.RegistryId.ToString(CultureInfo.InvariantCulture);
        int alive;
        do
        {
            await Task.Delay(200).ConfigureAwait(false);
            await using var db = s.Builder.CreateContext();
            alive = await db.Database.SqlQuery<int>($"""
                SELECT (SELECT COUNT(*) FROM itg.JobProgress
                         WHERE (DocumentId = {s.Document.DocumentId} OR JobId LIKE CONCAT('%doc', {s.Document.DocumentId}, '-%')
                                OR TargetKey LIKE CONCAT('%doc', {s.Document.DocumentId}, '-%')) AND [State] IN ('Queued', 'Running'))
                     + (SELECT COUNT(*) FROM itg.RecalcOutbox WHERE DedupKey = {key} AND DispatchedAt IS NULL) AS Value
                """).SingleAsync().ConfigureAwait(false);
        }
        while (alive > 0 && DateTime.UtcNow < deadline);

        Assert.True(alive == 0, $"precondition: nothing is queued for the document, found {alive}\n{app.ErrorsText}");
    }

    private static async Task PublishReaderAsync(
        EcrApiFactory app, HttpClient client, Scenario s, Reader b, string month = "", string? reads = null)
    {
        string tableCode;
        string rowKey;
        await using (var db = s.Builder.CreateContext())
        {
            tableCode = await db.TableDefs.Where(t => t.Id == s.Document.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
            rowKey = await db.RowDefs.Where(r => r.TableDefId == s.Document.TableDefId).Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        }

        await SaveFormulaAsync(
            app, client, s, s.FormulaColumnId, $"[{s.InputCode}] * REGCOUNT('{s.RegistryCode}', 1 = 1)").ConfigureAwait(false);
        _ = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PutAsJsonAsync(
                    new Uri(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"/api/v1/template-versions/{s.Document.TemplateVersionId}/tables/{b.TableDefId}/formulas/column/{b.OutColumnId}"),
                        UriKind.Relative),
                    new { dialect = "Template", expression = $"{month}{reads ?? $"[{s.Document.SheetCode}].[{tableCode}].[{rowKey}].[{s.FormulaCode}]"} * 3" }))
            .ConfigureAwait(false);
        _ = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PostAsJsonAsync(
                    new Uri(
                        string.Create(CultureInfo.InvariantCulture, $"/api/v1/template-versions/{s.Document.TemplateVersionId}/publish"),
                        UriKind.Relative),
                    new { reason = "a sheet that reads another sheet" }))
            .ConfigureAwait(false);
    }

    /// <summary>Sheet B: one table, one row, one formula column; both sheets belong to the document. The registry gets its first entry.</summary>
    private async Task<Reader> AddReaderSheetAsync(Scenario s)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = s.Builder.CreateContext();
        var sheet = new SheetDef(s.Document.TemplateVersionId, EcrCode.Create($"XB{tag}"), Name("Sheet B"), 2);
        db.SheetDefs.Add(sheet);
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        var table = new TableDef(
            sheet.Id, EcrCode.Create($"TB{tag}"), Name("Table B"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        var column = new ColumnDef(table.Id, EcrCode.Create("OUT"), Name("OUT"), 1, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("B1"), 1, Name("B1"), RowKind.Item));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var key = new PeriodKey(s.PeriodKey);
        db.TableInstances.Add(new TableInstance(key, instanceId, s.Document.DocumentId, table.Id, now));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create("B1"), 1, now));
        db.DocumentSheets.Add(new DocumentSheet(s.Document.DocumentId, s.Document.SheetDefId));
        db.DocumentSheets.Add(new DocumentSheet(s.Document.DocumentId, sheet.Id));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        await AddEntryAsync(s, "E1").ConfigureAwait(false);
        return new Reader(sheet.Id, table.Id, column.Id, rowId);
    }

    private static async Task AddEntryAsync(Scenario s, string code)
    {
        await using var db = s.Builder.CreateContext();
        db.RegistryEntries.Add(new RegistryEntry(s.RegistryId, EcrCode.Create(code), Name(code), 1, DateTime.UtcNow));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>A value that came while the month was not open yet: stored, and nothing calculated from it.</summary>
    private static async Task StoreInputWithoutCalculationAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var columnId = s.Document.ColumnDefIds[1];
        await db.CellValues.Where(c => c.PeriodKeyValue == s.PeriodKey && c.TableRowId == s.Document.RowIds[0] && c.ColumnDefId == columnId)
            .ExecuteDeleteAsync().ConfigureAwait(false);
        db.CellValues.Add(new CellValue(
            new CellAddress(new PeriodKey(s.PeriodKey), s.Document.RowIds[0], columnId), s.Document.TableDefId,
            new CellValueData { ValueNumeric = Input }));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The intent of the opened month after a failed attempt: the next one is an hour away.</summary>
    private static async Task WaitingOpenedPeriodAsync(Scenario s)
    {
        var intent = RecalcIntents.ForOpenedPeriods(s.Document.ProjectId, [s.PeriodKey]);
        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
            VALUES ({intent.Kind}, {intent.DedupKey}, {intent.PayloadJson}, SYSUTCDATETIME(), DATEADD(hour, 1, SYSUTCDATETIME()), 3)
            """).ConfigureAwait(false));
    }

    private static async Task<string> PersonAsync(Scenario s, GrantLevel level, int? onlyMonth = null)
    {
        var name = $"rgos_{Guid.NewGuid():N}"[..20];
        await using var db = s.Builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Other sheet"));
        db.Roles.Add(role);
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        if (onlyMonth is { } month)
        {
            assignment.SetScope(RoleAssignmentScope.Create([s.Document.ProjectId], periodFrom: new PeriodKey(month), periodTo: new PeriodKey(month)));
        }

        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Document.ProjectId, level));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }
}
