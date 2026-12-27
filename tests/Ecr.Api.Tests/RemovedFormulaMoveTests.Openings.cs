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
    /// <summary>
    /// A number of the year stands in January. It stayed because of March, so the return of March, or March opened for this one document, has to queue January.
    /// </summary>
    /// <param name="returned">The approved sheet is returned; otherwise the closed month is opened for the document.</param>
    /// <param name="yearLayout">The number is one of the year and another month holds it; otherwise the month holds its own.</param>
    /// <param name="dataType">Kind of the computed column.</param>
    [Theory]
    [InlineData(true, true, CellDataType.Formula)]
    [InlineData(true, true, CellDataType.Calculated)]
    [InlineData(false, true, CellDataType.Formula)]
    [InlineData(false, false, CellDataType.Formula)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "P61")]
    public async Task The_opening_queues_the_month_that_keeps_the_number(bool returned, bool yearLayout, CellDataType dataType)
    {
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

            var queued = await OpenAgainAsync(db, s, returned, held).ConfigureAwait(true);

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
    private async Task<IReadOnlyList<int>> OpenAgainAsync(EcrDbContext db, DocumentVersionMigrationTests.Scenario s, bool returned, int period)
    {
        var before = await db.RecalcOutbox.AsNoTracking().MaxAsync(i => (long?)i.Id).ConfigureAwait(false) ?? 0;
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.IsValidCron(Arg.Any<string>(), out _).ReturnsForAnyArgs(true);
        using (var app = new EcrApiFactory(sql) { ExtraServices = services => RecordedQueue.Install(services, jobs) })
        using (var client = await DocumentVersionMigrationTests.SignedInAsync(app, s.UserName).ConfigureAwait(false))
        {
            var sheetDefId = s.TargetSheetDefId;
            using var response = returned
                ? await client.PostAsJsonAsync(
                    new Uri(FormattableString.Invariant($"/api/v1/documents/{s.Doc.DocumentId}/reopen"), UriKind.Relative),
                    new { sheetDefId, periodKey = period, reason = "correction" }).ConfigureAwait(false)
                : await client.PostAsJsonAsync(
                    new Uri(FormattableString.Invariant($"/api/v1/documents/{s.Doc.DocumentId}/period-reopen"), UriKind.Relative),
                    new { periodKey = period, reason = "correction", openUntil = DateTime.UtcNow.AddHours(5) }).ConfigureAwait(false);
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
