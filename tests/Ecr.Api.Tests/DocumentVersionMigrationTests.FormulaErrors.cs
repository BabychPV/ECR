// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FormulaErrors.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ R3 F2 AC-18: a version migration WITHOUT recalculation carries the current formula errors (<c>calc.FormulaError</c>) to
/// the target version — the slice, Issues and the approval refusal stay, and the next full run neither closes them with a
/// false «resolved» event nor restarts <c>Since</c>.
/// </summary>
/// <remarks>
/// Mutation (build OK): drop the <c>calc.FormulaError</c> UPDATE in <c>DocumentVersionMigrationStore.InstancesSql</c> — both
/// tests red; drop its DELETE — the second test red.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    [Trait("Task", "R3-F2-AC18")]
    public async Task Помилки_формул_переїжджають_з_переносом_і_наступний_прогін_їх_не_усуває()
    {
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: true, publishTarget: false).ConfigureAwait(true);
        var period = s.Doc.PeriodKey.Value;
        await GiveAsync(s, "Document.View", "Document.ApproveAny", "Calculation.View").ConfigureAwait(true);
        await FormulaAsync(s.Doc.TableDefId, s.Doc.ColumnDefIds[2]).ConfigureAwait(true);
        await FormulaAsync(s.TargetTableDefId, s.TargetColumns["C3"]).ConfigureAwait(true);
        await using (var publish = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            // A published version is frozen (trigger): the formula first, then the publication.
            (await publish.TemplateVersions.SingleAsync(v => v.Id == s.TargetVersionId).ConfigureAwait(true))
                .Publish(1, new DateTime(2026, 1, 16, 9, 0, 0, DateTimeKind.Utc));
            await publish.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await FullRunAsync(app, s).ConfigureAwait(true);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var since = new DateTime(2026, 1, 5, 6, 0, 0, DateTimeKind.Utc);
        var before = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == s.Doc.DocumentId).OrderBy(e => e.TableRowId)
            .ToListAsync().ConfigureAwait(true);
        Assert.Equal(2, before.Count);
        Assert.All(before, e => Assert.Equal(FormulaError.ErrorKind, e.Kind));

        // Row 2 — «not updated because of an error elsewhere»: its source is the cell of row 1; both states are old.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE calc.FormulaError SET Since = {since} WHERE DocumentId = {s.Doc.DocumentId};
            UPDATE calc.FormulaError
            SET Kind = N'Blocked', InputsJson = NULL, SourcePeriodKey = PeriodKey, SourceTableDefId = TableDefId,
                SourceRowKey = {before[0].RowKey}, SourceColumnDefId = ColumnDefId
            WHERE Id = {before[1].Id};
            """).ConfigureAwait(true);
        var sliceBefore = await CalcErrorsAsync(client, s).ConfigureAwait(true);
        var issuesBefore = await IssuesAsync(client, s).ConfigureAwait(true);
        var refusedBefore = await ApproveAsync(client, s, s.Doc.SheetDefId).ConfigureAwait(true);

        var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");

        var moved = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == s.Doc.DocumentId).OrderBy(e => e.TableRowId)
            .ToListAsync().ConfigureAwait(true);
        Assert.Equal(before.Select(e => e.Id), moved.Select(e => e.Id));
        var targetFormula = await db.FormulaDefs.AsNoTracking().SingleAsync(f => f.TableDefId == s.TargetTableDefId).ConfigureAwait(true);
        Assert.All(moved, e => Assert.Equal(
            (s.TargetTableDefId, s.TargetColumns["C3"], targetFormula.Id), (e.TableDefId, e.ColumnDefId, e.FormulaDefId)));
        Assert.Equal(
            ((int?)s.TargetTableDefId, (int?)s.TargetColumns["C3"]), (moved[1].SourceTableDefId, moved[1].SourceColumnDefId));

        // The readers: same cells with errors, an Issues entry per cell, the same refusal.
        Assert.Equal(2, sliceBefore);
        Assert.Equal(2, await CalcErrorsAsync(client, s).ConfigureAwait(true));
        Assert.NotEqual("[]", issuesBefore);
        Assert.Equal(issuesBefore, await IssuesAsync(client, s).ConfigureAwait(true));
        var refusedAfter = await ApproveAsync(client, s, s.TargetSheetDefId).ConfigureAwait(true);
        Assert.Contains("FORMULA-ERROR", refusedBefore, StringComparison.Ordinal);
        Assert.Contains("FORMULA-ERROR", refusedAfter, StringComparison.Ordinal);

        await FullRunAsync(app, s).ConfigureAwait(true);
        var resolved = await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.CellChange WHERE DocumentId = {s.Doc.DocumentId} AND Origin = {CellChangeOrigins.CalcErrorResolved}")
            .SingleAsync().ConfigureAwait(true);
        Assert.Equal(0, resolved);
        var after = await db.FormulaErrors.AsNoTracking().SingleAsync(e => e.Id == before[0].Id || (e.DocumentId == s.Doc.DocumentId && e.TableRowId == before[0].TableRowId))
            .ConfigureAwait(true);
        Assert.Equal(since, after.Since);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    [Trait("Task", "R3-F2-AC18")]
    public async Task Помилка_комірки_яку_нова_версія_не_рахує_зникає()
    {
        // The target keeps the column but has no formula on it: the cell is not calculated any more — a kept error would
        // refuse the approval for ever.
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        await FormulaAsync(s.Doc.TableDefId, s.Doc.ColumnDefIds[2]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await FullRunAsync(app, s).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        Assert.Equal(2, await db.FormulaErrors.CountAsync(e => e.DocumentId == s.Doc.DocumentId).ConfigureAwait(true));

        var response = await PostAsync(client, s, "Overwrite", dryRun: false).ConfigureAwait(true);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        }

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");
        Assert.Equal(0, await db.FormulaErrors.CountAsync(e => e.DocumentId == s.Doc.DocumentId).ConfigureAwait(true));
    }

    /// <summary>
    /// A sum that a relation writes has no formula. The mark that the sum of an approved month would be another number today moves with its cell.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    [Trait("Task", "B23-MARKS")]
    public async Task The_mark_of_an_approved_sum_moves_to_the_new_version()
    {
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: true, approved: true).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var row = await db.TableRows.AsNoTracking().SingleAsync(r => r.Id == s.Doc.RowIds[0]).ConfigureAwait(true);
        db.FormulaErrors.Add(new FormulaError(
            s.Doc.DocumentId, s.Doc.PeriodKey.Value, row.TableInstanceId, s.Doc.TableDefId, sheetCopyId: null, row.Id, row.RowKeyValue,
            s.Doc.ColumnDefIds[1], formulaDefId: 0, FormulaError.BlockedKind, FormulaError.ApprovedCode, inputsJson: null, sourcePeriodKey: null,
            sourceTableDefId: null, sourceRowKey: null, sourceColumnDefId: null, new DateTime(2026, 1, 17, 9, 0, 0, DateTimeKind.Utc)));
        await db.SaveChangesAsync().ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");

        var mark = Assert.Single(
            await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == s.Doc.DocumentId).ToListAsync().ConfigureAwait(true));
        Assert.Equal(
            (s.TargetTableDefId, s.TargetColumns["C2"], 0, FormulaError.ApprovedCode),
            (mark.TableDefId, mark.ColumnDefId, mark.FormulaDefId, mark.ErrorCode));
    }

    /// <summary>
    /// The inputs of an error (<c>InputsJson</c>) carry table/column ids of the version that recorded it. The migration
    /// rewrites them with the same maps as the row itself — otherwise the Issues reader takes every input for a closed
    /// column and hides the formula and the inputs until the next run (found 2026-12-03 on a stand copy).
    /// </summary>
    /// <remarks>
    /// Mutation (build OK): drop the <c>InputsJson</c> UPDATE in <c>DocumentVersionMigrationStore.InstancesSql</c> — red
    /// (ids stay on the source version; the reader with access gets <c>formula: null</c>, <c>inputs: []</c>).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-7.5")]
    [Trait("Task", "R3-F2-AC18")]
    public async Task Входи_помилки_формули_переїжджають_з_переносом_і_формулу_бачить_лише_той_хто_бачить_вхід()
    {
        var s = await ArrangeAsync(Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await GiveAsync(s, "Document.View", "Calculation.View").ConfigureAwait(true);
        await FormulaAsync(s.Doc.TableDefId, s.Doc.ColumnDefIds[2]).ConfigureAwait(true);
        await FormulaAsync(s.TargetTableDefId, s.TargetColumns["C3"]).ConfigureAwait(true);
        await using (var publish = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            (await publish.TemplateVersions.SingleAsync(v => v.Id == s.TargetVersionId).ConfigureAwait(true))
                .Publish(1, new DateTime(2026, 1, 16, 9, 0, 0, DateTimeKind.Utc));
            await publish.SaveChangesAsync().ConfigureAwait(true);
        }

        // The reader without the input column: closed in both versions (a column grant is keyed by the version's column).
        var sourceInput = s.Doc.ColumnDefIds[1];
        var targetInput = s.TargetColumns["C2"];
        var blind = await InputBlindReaderAsync(s, sourceInput, targetInput).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var blindClient = await SignedInAsync(app, blind).ConfigureAwait(true);
        await FullRunAsync(app, s).ConfigureAwait(true);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var errors = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == s.Doc.DocumentId).ToListAsync().ConfigureAwait(true);
        Assert.Equal(2, errors.Count);
        var sourceColumnCode = (await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == sourceInput).ConfigureAwait(true)).Code.ToString();
        var targetColumnCode = (await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == targetInput).ConfigureAwait(true)).Code.ToString();
        foreach (var error in errors)
        {
            // As the run records them: ids and codes of the version of the run. «/» — FOR JSON escapes it, the reader copes.
            var inputs = JsonSerializer.Serialize(new[]
            {
                new
                {
                    tableDefId = s.Doc.TableDefId, tableCode = s.SourceTableCode, rowKey = error.RowKey, columnDefId = sourceInput,
                    columnCode = sourceColumnCode, periodOffset = 0, value = "4/2",
                },
            });
            await db.Database.ExecuteSqlAsync($"UPDATE calc.FormulaError SET InputsJson = {inputs} WHERE Id = {error.Id}").ConfigureAwait(true);
        }

        var seenBefore = await FormulaIssuesAsync(client, s).ConfigureAwait(true);
        var blindBefore = await FormulaIssuesAsync(blindClient, s).ConfigureAwait(true);

        var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");
        await CalcErrorsAsync(client, s).ConfigureAwait(true);

        var moved = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == s.Doc.DocumentId).ToListAsync().ConfigureAwait(true);
        Assert.Equal(2, moved.Count);
        Assert.All(moved, e =>
        {
            var input = Assert.Single(JsonDocument.Parse(e.InputsJson!).RootElement.EnumerateArray());
            Assert.Equal(s.TargetTableDefId, input.GetProperty("tableDefId").GetInt32());
            Assert.Equal(targetInput, input.GetProperty("columnDefId").GetInt32());
            Assert.Equal(s.TargetTableCode, input.GetProperty("tableCode").GetString());
            Assert.Equal(targetColumnCode, input.GetProperty("columnCode").GetString());
            Assert.Equal(e.RowKey, input.GetProperty("rowKey").GetString());
            Assert.Equal(0, input.GetProperty("periodOffset").GetInt32());
            Assert.Equal("4/2", input.GetProperty("value").GetString());
        });

        // The reader who sees the input: formula and inputs before and after; the one who does not — neither, in both states.
        var seenAfter = await FormulaIssuesAsync(client, s).ConfigureAwait(true);
        var blindAfter = await FormulaIssuesAsync(blindClient, s).ConfigureAwait(true);
        Assert.Equal(2, seenBefore.Count);
        Assert.All(seenBefore, e => Assert.Equal(("1 / 0", $"{sourceColumnCode}=4/2"), e));
        Assert.Equal(2, seenAfter.Count);
        Assert.All(seenAfter, e => Assert.Equal(("1 / 0", $"{targetColumnCode}=4/2"), e));
        Assert.Equal(2, blindBefore.Count);
        Assert.All(blindBefore, e => Assert.Equal(((string?)null, string.Empty), e));
        Assert.Equal(2, blindAfter.Count);
        Assert.All(blindAfter, e => Assert.Equal(((string?)null, string.Empty), e));
    }

    /// <summary>A reader of the project (Issues included) with a deny on the given columns.</summary>
    private async Task<string> InputBlindReaderAsync(Scenario s, params int[] deniedColumns)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var userName = $"blind_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"BLIND_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Input-blind reader" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, "Calculation.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Read));
        foreach (var column in deniedColumns)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Column, column, GrantLevel.Read, isDeny: true));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return userName;
    }

    /// <summary>Formula errors of the Issues panel: the formula text and the inputs («column=value») of each entry.</summary>
    private static async Task<IReadOnlyList<(string? Formula, string Inputs)>> FormulaIssuesAsync(HttpClient client, Scenario s)
    {
        var body = JsonDocument.Parse(await client.GetStringAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={s.Doc.PeriodKey.Value}", UriKind.Relative)).ConfigureAwait(false));
        return body.RootElement.TryGetProperty("formulaErrors", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(e => (
                e.TryGetProperty("formula", out var formula) && formula.ValueKind == JsonValueKind.String ? formula.GetString() : null,
                e.TryGetProperty("inputs", out var inputs) && inputs.ValueKind == JsonValueKind.Array
                    ? string.Join(';', inputs.EnumerateArray().Select(i => $"{i.GetProperty("columnCode").GetString()}={i.GetProperty("value").GetString()}"))
                    : string.Empty))]
            : [];
    }

    private async Task FormulaAsync(int tableDefId, int columnDefId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET DataType = {(int)CellDataType.Formula} WHERE Id = {columnDefId}").ConfigureAwait(false);
        var formula = new FormulaDef(tableDefId, FormulaScope.Column, "1 / 0", ExpressionDialect.Template);
        formula.AssignColumn(columnDefId);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task FullRunAsync(EcrApiFactory app, Scenario s)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Ecr.Application.Recalculation.RecalculationService>()
            .RecalculateAllAsync(s.Doc.DocumentId, s.Doc.PeriodKey, CancellationToken.None, writeSubmitted: true).ConfigureAwait(false);
    }

    private async Task GiveAsync(Scenario s, params string[] permissions)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var role = await db.RoleAssignments.AsNoTracking().Where(a => a.UserId == s.UserId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role, p)));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<int> CalcErrorsAsync(HttpClient client, Scenario s)
    {
        // The structure window of the migration may still be closing (409 structureChanging) — wait it out, as the client does.
        var uri = new Uri($"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}", UriKind.Relative);
        var response = await client.GetAsync(uri).ConfigureAwait(false);
        for (var i = 0; i < 120 && response.StatusCode == HttpStatusCode.Conflict; i++)
        {
            await Task.Delay(500).ConfigureAwait(false);
            response = await client.GetAsync(uri).ConfigureAwait(false);
        }

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);        Assert.True(response.IsSuccessStatusCode, $"slice: {response.StatusCode} {body}");
        var slice = JsonDocument.Parse(body);        return slice.RootElement.TryGetProperty("calcErrors", out var errors) && errors.ValueKind == JsonValueKind.Object
            ? errors.EnumerateObject().Count()
            : 0;
    }

    /// <summary>Formula errors of the Issues panel: row and error code of each entry (column codes differ by version labels only).</summary>
    private static async Task<string> IssuesAsync(HttpClient client, Scenario s)
    {
        var body = JsonDocument.Parse(await client.GetStringAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={s.Doc.PeriodKey.Value}", UriKind.Relative)).ConfigureAwait(false));
        return body.RootElement.TryGetProperty("formulaErrors", out var list) && list.ValueKind == JsonValueKind.Array
            ? "[" + string.Join(';', list.EnumerateArray().Select(e => $"{e.GetProperty("rowKey").GetString()}|{e.GetProperty("columnCode").GetString()}|{e.GetProperty("errorCode").GetString()}")) + "]"
            : "[]";
    }

    private static async Task<string> ApproveAsync(HttpClient client, Scenario s, int sheetDefId)
    {
        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/approve", UriKind.Relative),
            new { sheetDefId, periodKey = s.Doc.PeriodKey.Value, approved = true, reason = (string?)null }).ConfigureAwait(false);
        return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}";
    }
}
