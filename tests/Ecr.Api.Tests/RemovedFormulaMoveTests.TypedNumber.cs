// tests/Ecr.Api.Tests/RemovedFormulaMoveTests.TypedNumber.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Point 61: the number a person typed stays in a column that has lost its formula, and people can go on correcting and clearing it.</summary>
public sealed partial class RemovedFormulaMoveTests
{
    /// <summary>
    /// Corrected with a reason and cleared, as before the move and by the same right; the year layout does it from another month. An approved month keeps
    /// the number, and a cell that holds no typed number is not opened.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_typed_number_can_be_corrected_and_cleared_when_its_formula_is_gone(bool yearLayout)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (s, opened) = await MovedWithTypedNumberAsync(db, yearLayout, EditRules.OverrideFormulaPermission).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await DocumentVersionMigrationTests.SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var (first, second) = ($"R1_{s.Tag}", $"R2_{s.Tag}");

        var shown = (await SliceAsync(client, s, opened).ConfigureAwait(true)).GetProperty("formulaOverride");
        Assert.True(shown.GetProperty("canOverride").GetBoolean());
        Assert.Equal([$"{first}:C2_{s.Tag}"], shown.GetProperty("overridableCells").EnumerateArray().Select(c => c.GetString()));
        var manual = Assert.Single(shown.GetProperty("manualCells").EnumerateObject());
        Assert.Equal(($"{first}:C2_{s.Tag}", "measured", "None"),
            (manual.Name, manual.Value.GetProperty("reason").GetString(), manual.Value.GetProperty("source").GetString()));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await TypeAsync(client, s, opened, first, "21", reason: null).ConfigureAwait(true)).Status);
        var other = await TypeAsync(client, s, opened, second, "5", "not typed before").ConfigureAwait(true);
        Assert.True(other.Status == HttpStatusCode.Forbidden && other.Body.Contains("CalculatedCell", StringComparison.Ordinal), other.Body);

        var corrected = await TypeAsync(client, s, opened, first, "21", "read again").ConfigureAwait(true);
        Assert.True(corrected.Status == HttpStatusCode.OK, corrected.Body);
        Assert.Equal((21m, "read again", $"{CellChangeOrigins.FormulaOverride} read again 21"), await StateAsync(db, s).ConfigureAwait(true));

        var state = new ApprovalState(s.Doc.DocumentId, s.TargetSheetDefId, s.Doc.PeriodKey.Value);
        state.Submit(1, DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(true);
        foreach (var value in new[] { "22", null })
        {
            var held = await TypeAsync(client, s, opened, first, value, "after the approval").ConfigureAwait(true);
            Assert.True(held.Status == HttpStatusCode.Forbidden, held.Body);
        }

        Assert.Equal((21m, "read again", $"{CellChangeOrigins.FormulaOverride} read again 21"), await StateAsync(db, s).ConfigureAwait(true));
        await db.Database.ExecuteSqlAsync($"DELETE wf.ApprovalState WHERE DocumentId = {s.Doc.DocumentId}").ConfigureAwait(true);

        // Nothing comes in the place of the number: the journal has an ordinary entry of the person and not "the formula is back".
        var cleared = await TypeAsync(client, s, opened, first, null, reason: null).ConfigureAwait(true);
        Assert.True(cleared.Status == HttpStatusCode.OK, cleared.Body);
        Assert.Equal((null, null, "UserEdit  -"), await StateAsync(db, s).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.Forbidden, (await TypeAsync(client, s, opened, first, "23", "again").ConfigureAwait(true)).Status);
    }

    /// <summary>The right to type over a formula is asked for as before the move.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task Without_the_right_a_typed_number_whose_formula_is_gone_stays_closed()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (s, opened) = await MovedWithTypedNumberAsync(db, yearLayout: false, permission: null).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await DocumentVersionMigrationTests.SignedInAsync(app, s.UserName).ConfigureAwait(true);

        foreach (var value in new[] { "21", null })
        {
            var refused = await TypeAsync(client, s, opened, $"R1_{s.Tag}", value, "read again").ConfigureAwait(true);
            Assert.True(refused.Status == HttpStatusCode.Forbidden && refused.Body.Contains("CalculatedCell", StringComparison.Ordinal), refused.Body);
        }

        Assert.Equal(20m, (await StateAsync(db, s).ConfigureAwait(true)).Value);
    }

    /// <summary>A person typed 20 over the formula of C2 in the first row, then the project moved to the version without that formula. All months are open.</summary>
    /// <returns>The scenario and the table a person opens: in the year layout the one of the next month.</returns>
    private async Task<(DocumentVersionMigrationTests.Scenario Scenario, (int Period, long Instance) Opened)> MovedWithTypedNumberAsync(
        EcrDbContext db, bool yearLayout, string? permission)
    {
        var s = await _moves.ArrangeAsync(
            DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false, extraPermission: permission).ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO sec.RolePermission (RoleId, PermissionCode)
             SELECT RoleId, N'Document.View' FROM sec.RoleAssignment WHERE UserId = {s.UserId}
             """).ConfigureAwait(false);
        var opened = (s.Doc.PeriodKey.Value, s.Doc.TableInstanceId);
        if (yearLayout)
        {
            var next = await new TestDocumentBuilder(sql.ConnectionString)
                .AddPeriodInstanceAsync(s.Doc, new PeriodKey(s.Doc.PeriodKey.Value + 1)).ConfigureAwait(false);
            opened = (next.PeriodKey.Value, next.TableInstanceId);
        }

        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout).ConfigureAwait(false);

        // Only a column of formulas takes a typed number; one of a methodology never does.
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Formula} WHERE Id IN ({s.Doc.ColumnDefIds[1]}, {s.TargetColumns["C2"]})
             """).ConfigureAwait(false);
        await TypeOverFormulaAsync(db, s).ConfigureAwait(false);
        Assert.Equal((null, 20m, 0), await MoveAsync(s).ConfigureAwait(false));
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Period SET State = {(byte)PeriodState.Open} WHERE ProjectId = {s.Doc.ProjectId}").ConfigureAwait(false);
        return (s, opened);
    }

    /// <summary>The number, the reason on its mark and the last entry of the journal, in the month that keeps the cell.</summary>
    private static async Task<(decimal? Value, string? Reason, string Journal)> StateAsync(EcrDbContext db, DocumentVersionMigrationTests.Scenario s)
    {
        var (period, row, column) = (s.Doc.PeriodKey.Value, s.Doc.RowIds[0], s.TargetColumns["C2"]);
        var value = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == period && c.TableRowId == row && c.ColumnDefId == column)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync().ConfigureAwait(false);
        var reason = await db.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.PeriodKeyValue == period && o.TableRowId == row && o.ColumnDefId == column)
            .Select(o => o.Reason).SingleOrDefaultAsync().ConfigureAwait(false);
        var journal = await db.Database.SqlQuery<string>(
            $"""
             SELECT TOP (1) CONCAT(Origin, N' ', Reason, N' ', ISNULL(NewValue, N'-')) AS Value
               FROM aud.CellChange WHERE DocumentId = {s.Doc.DocumentId} AND ColumnDefId = {column} ORDER BY Id DESC
             """).ToListAsync().ConfigureAwait(false);
        return (value, reason, journal.SingleOrDefault() ?? string.Empty);
    }

    private static async Task<JsonElement> SliceAsync(HttpClient client, DocumentVersionMigrationTests.Scenario s, (int Period, long Instance) opened)
    {
        using var response = await client.GetAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/tables/{opened.Instance}", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task<(HttpStatusCode Status, string Body)> TypeAsync(
        HttpClient client, DocumentVersionMigrationTests.Scenario s, (int Period, long Instance) opened, string rowKey, string? value, string? reason)
    {
        var baseVersion = (await SliceAsync(client, s, opened).ConfigureAwait(false)).GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == rowKey).GetProperty("rowVersion").GetString();
        using var response = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = opened.Instance,
                periodKey = opened.Period,
                origin = "UserEdit",
                rows = new[]
                {
                    new { rowKey, baseVersion, cells = new object[] { new { columnCode = $"C2_{s.Tag}", value, overrideReason = reason } } },
                },
            }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }
}
