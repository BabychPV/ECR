// tests/Ecr.Api.Tests/RemovedFormulaMoveTests.Openings.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Periods;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>Point 61: the real ways a month opens again. The number that stayed goes with the months such an opening queues, and with nothing else.</content>
public sealed partial class RemovedFormulaMoveTests
{
    public enum Opening
    {
        /// <summary>The approved sheet is returned to work.</summary>
        Returned,

        /// <summary>The closed month is opened for this one document.</summary>
        OneDocument,

        /// <summary>The closed month is opened for the project.</summary>
        WholeMonth,
    }

    /// <summary>
    /// A number of the year stands in January. It stayed because of February, so whatever opens February again has to queue January.
    /// </summary>
    /// <param name="opening">How the month opens again.</param>
    /// <param name="yearLayout">The number is one of the year and another month holds it; otherwise the month holds its own.</param>
    /// <param name="dataType">Kind of the computed column.</param>
    [Theory]
    [InlineData(Opening.Returned, true, CellDataType.Formula)]
    [InlineData(Opening.Returned, true, CellDataType.Calculated)]
    [InlineData(Opening.OneDocument, true, CellDataType.Formula)]
    [InlineData(Opening.OneDocument, false, CellDataType.Formula)]
    [InlineData(Opening.WholeMonth, true, CellDataType.Calculated)]
    [InlineData(Opening.WholeMonth, false, CellDataType.Formula)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task The_opening_queues_the_month_that_keeps_the_number(Opening opening, bool yearLayout, CellDataType dataType)
    {
        var returned = opening == Opening.Returned;
        var s = await _moves.ArrangeAsync(
            DocumentVersionMigrationTests.Target.OnlyLabels, submitted: returned, publishTarget: false, approved: returned,
            extraPermission: returned ? "Document.Reopen" : ReopenPeriodHandler.Permission).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var version = await DocumentVersionMigrationTests.ResultVersionAsync(db).ConfigureAwait(true);
        var held = s.Doc.PeriodKey.Value + (yearLayout ? 1 : 0);
        try
        {
            await HoldAsync(db, s, returned ? Month.OtherApproved : yearLayout ? Month.OtherClosed : Month.Closed).ConfigureAwait(true);
            await _moves.ProjectWindowAsync(s, open: true).ConfigureAwait(true);
            await OpenMonthsAsync(s, except: returned ? null : held).ConfigureAwait(true);
            await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout, dataType).ConfigureAwait(true);
            Assert.Equal(("1 01.2026", 42m, 0), await MoveAsync(s, kind: KeptKind).ConfigureAwait(true));
            await CalculateAsync(s).ConfigureAwait(true);
            Assert.Equal((42m, ""), await NumberAsync(db, s).ConfigureAwait(true));

            // The calculation the move had queued is recorded, so the opening does not ask for the month because of the move itself.
            await DocumentVersionMigrationTests.ResultRunAsync(db, s, version, DateTime.UtcNow.AddMinutes(1)).ConfigureAwait(true);

            var queued = await OpenAgainAsync(db, s, opening, held).ConfigureAwait(true);

            Assert.Contains(s.Doc.PeriodKey.Value, queued);
            await CalculateAsync(s, [.. queued]).ConfigureAwait(true);
            Assert.Equal((null, "No formula"), await NumberAsync(db, s).ConfigureAwait(true));
        }
        finally
        {
            await DocumentVersionMigrationTests.SupersedeRunsAsync(db, s).ConfigureAwait(true);
            await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId, s.TargetVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// An ordinary opening queues nothing: a formula fills the column, or nothing fills it and no number is left there, or the number is one a person typed.
    /// </summary>
    [Theory]
    [InlineData(Opening.OneDocument, true, false)]
    [InlineData(Opening.OneDocument, false, false)]
    [InlineData(Opening.WholeMonth, true, false)]
    [InlineData(Opening.WholeMonth, false, false)]
    [InlineData(Opening.WholeMonth, false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task An_opening_queues_nothing_when_no_such_number_is_held(Opening opening, bool hasFormula, bool typed)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (s, version) = await KeptInClosedMonthAsync(db, hasFormula, typed).ConfigureAwait(true);
        try
        {
            if (!hasFormula && !typed)
            {
                await db.Database.ExecuteSqlAsync(
                    $"DELETE FROM doc.CellValue WHERE TableRowId = {s.Doc.RowIds[0]} AND ColumnDefId = {s.TargetColumns["C2"]}").ConfigureAwait(true);
            }

            await DocumentVersionMigrationTests.ResultRunAsync(db, s, version, DateTime.UtcNow.AddMinutes(1)).ConfigureAwait(true);

            Assert.Empty(await OpenAgainAsync(db, s, opening, s.Doc.PeriodKey.Value).ConfigureAwait(true));
        }
        finally
        {
            await DocumentVersionMigrationTests.SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Opened again and submitted at once, before the queued calculation has run: the submission is refused, so the number that nothing gives does not go in
    /// with it. After the calculation the same submission goes through.
    /// </summary>
    [Theory]
    [InlineData(Opening.OneDocument)]
    [InlineData(Opening.WholeMonth)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task A_month_opened_again_cannot_be_submitted_before_the_number_is_gone(Opening opening)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (s, version) = await KeptInClosedMonthAsync(db, hasFormula: false, typed: false).ConfigureAwait(true);
        try
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO sec.RolePermission (RoleId, PermissionCode)
                 SELECT a.RoleId, p.Code FROM sec.RoleAssignment AS a CROSS JOIN (VALUES (N'Document.View'), (N'Document.Submit')) AS p (Code)
                  WHERE a.UserId = {s.UserId}
                 """).ConfigureAwait(true);
            await DocumentVersionMigrationTests.ResultRunAsync(db, s, version, DateTime.UtcNow.AddMinutes(1)).ConfigureAwait(true);
            var before = await db.RecalcOutbox.AsNoTracking().MaxAsync(i => (long?)i.Id).ConfigureAwait(true) ?? 0;
            Assert.Equal([s.Doc.PeriodKey.Value], await OpenAgainAsync(db, s, opening, s.Doc.PeriodKey.Value).ConfigureAwait(true));

            // The queue of the opening only wrote the job down, so the work waits as it does when the queue is busy. No attempt has failed: that has a text of
            // its own.
            await db.Database.ExecuteSqlAsync(
                $"UPDATE itg.RecalcOutbox SET DispatchedAt = NULL, ClaimedUntil = NULL, Attempts = 0, AvailableAt = {DateTime.UtcNow.AddHours(1)} WHERE Id > {before}")
                .ConfigureAwait(true);
            using var app = new EcrApiFactory(sql);
            using var client = await DocumentVersionMigrationTests.SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var (status, body) = await SubmitAsync(client, s).ConfigureAwait(true);
            await db.Database.ExecuteSqlAsync($"UPDATE itg.RecalcOutbox SET DispatchedAt = SYSUTCDATETIME() WHERE Id > {before} AND DispatchedAt IS NULL")
                .ConfigureAwait(true);

            Assert.True(
                status == HttpStatusCode.UnprocessableEntity && body.Contains("ownRecalculationPending", StringComparison.Ordinal), $"{status}: {body}");
            Assert.False(await db.ApprovalStates.AsNoTracking()
                .AnyAsync(a => a.DocumentId == s.Doc.DocumentId && a.Status != DocumentStatus.Draft).ConfigureAwait(true));

            await CalculateAsync(s).ConfigureAwait(true);
            Assert.Equal((null, "No formula"), await NumberAsync(db, s).ConfigureAwait(true));
            (status, body) = await SubmitAsync(client, s).ConfigureAwait(true);
            Assert.True(status == HttpStatusCode.NoContent, $"{status}: {body}");
        }
        finally
        {
            await DocumentVersionMigrationTests.SupersedeRunsAsync(db, s).ConfigureAwait(true);
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> SubmitAsync(HttpClient client, DocumentVersionMigrationTests.Scenario s)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri(FormattableString.Invariant($"/api/v1/documents/{s.Doc.DocumentId}/submit"), UriKind.Relative),
            new { sheetDefId = s.TargetSheetDefId, periodKey = s.Doc.PeriodKey.Value, acknowledgeWarnings = true }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>The project has moved while the month with the number was closed, the only closed month of the open project window.</summary>
    private async Task<(DocumentVersionMigrationTests.Scenario Scenario, int MethodologyVersion)> KeptInClosedMonthAsync(EcrDbContext db, bool hasFormula, bool typed)
    {
        var s = await _moves.ArrangeAsync(
            DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false, extraPermission: ReopenPeriodHandler.Permission).ConfigureAwait(false);
        var version = await DocumentVersionMigrationTests.ResultVersionAsync(db).ConfigureAwait(false);
        await HoldAsync(db, s, Month.Closed).ConfigureAwait(false);
        await _moves.ProjectWindowAsync(s, open: true).ConfigureAwait(false);
        await OpenMonthsAsync(s, except: s.Doc.PeriodKey.Value).ConfigureAwait(false);
        if (hasFormula)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO cfg.FormulaDef (TableDefId, ColumnDefId, RowDefId, Scope, Dialect, Expression)
                 VALUES ({s.TargetTableDefId}, {s.TargetColumns["C2"]}, NULL, {(byte)FormulaScope.Column}, 0, N'6 * 7')
                 """).ConfigureAwait(false);
        }

        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false, CellDataType.Formula).ConfigureAwait(false);
        if (typed)
        {
            await TypeOverFormulaAsync(db, s).ConfigureAwait(false);
        }

        Assert.Equal((hasFormula || typed ? null : "1 01.2026", typed ? 20m : 42m, 0), await MoveAsync(s, kind: KeptKind).ConfigureAwait(false));
        return (s, version);
    }

    /// <summary>The parts by permit that divided a number go with it, whether the move or a later calculation takes the number.</summary>
    [Theory]
    [InlineData(Month.Open)]
    [InlineData(Month.Closed)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task The_parts_of_a_number_go_with_it(Month month)
    {
        var s = await _moves.ArrangeAsync(DocumentVersionMigrationTests.Target.OnlyLabels, publishTarget: false).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await HoldAsync(db, s, month).ConfigureAwait(true);
        await PublishAsync(db, s, FormulaScope.Column, stays: false, yearLayout: false).ConfigureAwait(true);
        await DivideAsync(db, s).ConfigureAwait(true);

        await MoveAsync(s, kind: month == Month.Open ? Kind : KeptKind).ConfigureAwait(true);
        Assert.Equal(month == Month.Open ? 1 : 3, await PartsAsync(db, s).ConfigureAwait(true));

        await db.Database.ExecuteSqlAsync($"UPDATE doc.Period SET State = {(byte)PeriodState.Open} WHERE ProjectId = {s.Doc.ProjectId}").ConfigureAwait(true);
        await CalculateAsync(s).ConfigureAwait(true);

        Assert.Equal((null, "No formula"), await NumberAsync(db, s).ConfigureAwait(true));
        Assert.Equal(1, await PartsAsync(db, s).ConfigureAwait(true));
    }

    /// <summary>Two parts of the number, and one of the second row, which has no number and is nobody's to take.</summary>
    private static async Task DivideAsync(EcrDbContext db, DocumentVersionMigrationTests.Scenario s)
    {
        var registry = new RegistryDef(EcrCode.Create($"PRT_{Guid.NewGuid():N}"[..20]), Text("Permits"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var permit = new RegistryEntry(registry.Id, EcrCode.Create("P1"), Text("Permit"));
        db.RegistryEntries.Add(permit);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var keys = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == s.Doc.PeriodKey.Value && r.TableInstanceId == s.Doc.TableInstanceId).OrderBy(r => r.Ordinal)
            .Select(r => new { r.Id, r.RowKeyValue }).ToListAsync().ConfigureAwait(false);
        var divided = keys.Single(k => k.Id == s.Doc.RowIds[0]).RowKeyValue;
        var other = keys.Single(k => k.Id == s.Doc.RowIds[1]).RowKeyValue;
        CellPermitPart Part(string row, byte number, int from, int to, decimal value) => new(
            s.Doc.PeriodKey.Value, s.Doc.DocumentId, s.Doc.TableDefId, null, row, s.Doc.ColumnDefIds[1], number, permit.Id, new DateOnly(2026, 1, from),
            new DateOnly(2026, 1, to), value);
        db.CellPermitParts.AddRange(Part(divided, 1, 1, 10, 40m), Part(divided, 2, 11, 31, 2m), Part(other, 1, 1, 31, 5m));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static Task<int> PartsAsync(EcrDbContext db, DocumentVersionMigrationTests.Scenario s)
        => db.CellPermitParts.AsNoTracking().CountAsync(p => p.DocumentId == s.Doc.DocumentId);

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Every closed month of the project but one is opened until tomorrow.</summary>
    private async Task OpenMonthsAsync(DocumentVersionMigrationTests.Scenario s, int? except)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var now = DateTime.UtcNow;
        foreach (var period in await db.Periods.Where(p => p.ProjectId == s.Doc.ProjectId).ToListAsync().ConfigureAwait(false))
        {
            if (period.PeriodKeyValue != except)
            {
                period.Reopen(now.AddDays(1), "correction", now);
            }
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Opens the month as a person does; nothing is calculated.</summary>
    /// <returns>The months of the document that the opening has stored to be calculated.</returns>
    private async Task<IReadOnlyList<int>> OpenAgainAsync(EcrDbContext db, DocumentVersionMigrationTests.Scenario s, Opening opening, int period)
    {
        var before = await db.RecalcOutbox.AsNoTracking().MaxAsync(i => (long?)i.Id).ConfigureAwait(false) ?? 0;
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.IsValidCron(Arg.Any<string>(), out _).ReturnsForAnyArgs(true);
        using (var app = new EcrApiFactory(sql) { ExtraServices = services => RecordedQueue.Install(services, jobs) })
        using (var client = await DocumentVersionMigrationTests.SignedInAsync(app, s.UserName).ConfigureAwait(false))
        {
            var periodId = await db.Periods.AsNoTracking()
                .Where(p => p.ProjectId == s.Doc.ProjectId && p.PeriodKeyValue == period).Select(p => p.Id).SingleAsync().ConfigureAwait(false);
            var until = DateTime.UtcNow.AddHours(5);
            (string Path, object Body) request = opening switch
            {
                Opening.Returned => (FormattableString.Invariant($"/api/v1/documents/{s.Doc.DocumentId}/reopen"),
                    new { sheetDefId = s.TargetSheetDefId, periodKey = period, reason = "correction" }),
                Opening.OneDocument => (FormattableString.Invariant($"/api/v1/documents/{s.Doc.DocumentId}/period-reopen"),
                    new { periodKey = period, reason = "correction", openUntil = until }),
                _ => (FormattableString.Invariant($"/api/v1/periods/{periodId}/reopen"), new { reason = "correction", until }),
            };
            using var response = await client.PostAsJsonAsync(new Uri(request.Path, UriKind.Relative), request.Body).ConfigureAwait(false);
            Assert.True(
                response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent,
                $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(false)} {app.ErrorsText}");
        }

        var stored = await db.RecalcOutbox.AsNoTracking()
            .Where(i => i.Id > before && i.Kind == RecalcIntents.DocumentPeriods).Select(i => i.PayloadJson).ToListAsync().ConfigureAwait(false);
        return
        [
            .. stored.Select(p => JsonSerializer.Deserialize<RecalcIntents.DocumentPeriodsPayload>(p, JsonSerializerOptions.Web)!)
                .SelectMany(p => p.Documents).Where(d => d.DocumentId == s.Doc.DocumentId).SelectMany(d => d.PeriodKeys).Distinct().Order(),
        ];
    }
}
