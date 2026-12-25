// tests/Ecr.Api.Tests/MethodologyRowActivityFilterApiTests.OneRun.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-row-filter-change-marks-months, the numbers: the recalculation that a change of the filter queues gives what a calculation from
/// nothing gives with that filter. A Formulas methodology and the real worker of the host.
/// </summary>
/// <remarks>Mutation: the change does not queue the open months - the results still hold the excluded row.</remarks>
public sealed partial class MethodologyRowActivityFilterApiTests
{
    private const int OpenMonth = 202601;
    private const int ApprovedMonth = 202602;
    private static readonly DateTime Before = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    private sealed record FilteredWorld(TestDocumentBuilder Builder, TestDocument Doc, int MethodologyId, string Filter);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    [Trait("AC", "AC-D")]
    public async Task Numbers_after_a_change_of_the_filter_equal_a_calculation_from_nothing()
    {
        var w = await FilteredWorldAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, PublisherPermissions).ConfigureAwait(true);
        try
        {
            await RecalculateAsync(app, w, OpenMonth).ConfigureAwait(true);
            await RecalculateAsync(app, w, ApprovedMonth).ConfigureAwait(true);
            var approved = await CurrentAsync(w, ApprovedMonth).ConfigureAwait(true);
            Assert.True((await ValuesAsync(w, OpenMonth).ConfigureAwait(true)).SequenceEqual([6m, 10m, 20m]), app.ErrorsText);
            Assert.Equal(3, approved.Count);
            await ApproveAsync(w).ConfigureAwait(true);

            foreach (var (filter, expected) in new[] { (w.Filter, new[] { 6m, 20m }), ((string?)null, [6m, 10m, 20m]) })
            {
                await ReadAsync(await client.PutAsJsonAsync(Url(w.MethodologyId), new { filter }).ConfigureAwait(true), HttpStatusCode.OK)
                    .ConfigureAwait(true);
                await DocumentRecalculationWait.UntilSettledAsync(app, w.Doc.DocumentId, OpenMonth).ConfigureAwait(true);
                var after = await CurrentAsync(w, OpenMonth).ConfigureAwait(true);

                await ForgetAsync(w, OpenMonth).ConfigureAwait(true);
                Assert.Empty(await CurrentAsync(w, OpenMonth).ConfigureAwait(true));
                await RecalculateAsync(app, w, OpenMonth).ConfigureAwait(true);

                Assert.Equal(expected, await ValuesAsync(w, OpenMonth).ConfigureAwait(true));
                Assert.Equal(await CurrentAsync(w, OpenMonth).ConfigureAwait(true), after);
                Assert.Equal(approved, await CurrentAsync(w, ApprovedMonth).ConfigureAwait(true));
            }
        }
        finally
        {
            await using var db = w.Builder.CreateContext();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {w.Doc.ProjectId} AND Status = N'Current'").ConfigureAwait(true);
        }
    }

    private static async Task RecalculateAsync(EcrApiFactory app, FilteredWorld w, int period)
    {
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICalculationTrigger>()
                .RequestAsync(w.Doc.DocumentId, new PeriodKey(period), CancellationToken.None).ConfigureAwait(false);
        }

        await DocumentRecalculationWait.UntilSettledAsync(app, w.Doc.DocumentId, period).ConfigureAwait(false);
    }

    /// <summary>The current results of the month: row, output, number.</summary>
    private static async Task<List<string>> CurrentAsync(FilteredWorld w, int period)
    {
        await using var db = w.Builder.CreateContext();
        return await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(r.SourceRowKey, N'|', r.OutputCode, N'|', r.Value) AS Value
              FROM calc.CalculationResult AS r JOIN calc.CalculationRun AS c ON c.Id = r.CalculationRunId
             WHERE c.Status = N'Current' AND r.PeriodKey = {period} AND r.DocumentId = {w.Doc.DocumentId}
            """).OrderBy(v => v).ToListAsync().ConfigureAwait(false);
    }

    private static async Task<List<decimal>> ValuesAsync(FilteredWorld w, int period)
    {
        await using var db = w.Builder.CreateContext();
        return await db.Database.SqlQuery<decimal>($"""
            SELECT CAST(r.Value AS decimal(18, 4)) AS Value
              FROM calc.CalculationResult AS r JOIN calc.CalculationRun AS c ON c.Id = r.CalculationRunId
             WHERE c.Status = N'Current' AND r.PeriodKey = {period} AND r.DocumentId = {w.Doc.DocumentId}
            """).OrderBy(v => v).ToListAsync().ConfigureAwait(false);
    }

    /// <summary>The month as it was before its first calculation: no results and no current run.</summary>
    private static async Task ForgetAsync(FilteredWorld w, int period)
    {
        await using var db = w.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM calc.CalculationResult WHERE PeriodKey = {period} AND DocumentId = {w.Doc.DocumentId};
            UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE PeriodKey = {period} AND DocumentId = {w.Doc.DocumentId};
            """).ConfigureAwait(false);
    }

    private static async Task ApproveAsync(FilteredWorld w)
    {
        await using var db = w.Builder.CreateContext();
        var state = new ApprovalState(w.Doc.DocumentId, w.Doc.SheetDefId, ApprovedMonth);
        state.Submit(1, Before);
        state.Approve(1, Before);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Two months with the rows 10 (on), 5 (off), 3 (on) and a published Formulas methodology that doubles the number.</summary>
    private async Task<FilteredWorld> FilteredWorldAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(OpenMonth, columnCount: 2, rowCount: 3).ConfigureAwait(false);
        var second = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(ApprovedMonth)).ConfigureAwait(false);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();

        var status = new RegistryDef(EcrCode.Create("ST_" + tag), Text("status"), isTemporal: false);
        db.RegistryDefs.Add(status);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var on = new RegistryEntry(status.Id, EcrCode.Create("Running"), Text("on"), 1, DateTime.UnixEpoch);
        var off = new RegistryEntry(status.Id, EcrCode.Create("Removed"), Text("off"), 2, DateTime.UnixEpoch);
        db.RegistryEntries.AddRange(on, off);
        var state = new ColumnDef(doc.TableDefId, EcrCode.Create("STATE_" + tag), Text("state"), 40, CellDataType.Lookup);
        state.SetLookup(status.Id);
        var result = new ColumnDef(doc.TableDefId, EcrCode.Create("RES_" + tag), Text("result"), 41, CellDataType.Calculated);
        db.ColumnDefs.AddRange(state, result);
        var methodology = new Methodology(EcrCode.Create("RF_" + tag), Text("row filter"));
        db.Methodologies.Add(methodology);
        if (!await db.DocumentSheets.AnyAsync(x => x.DocumentId == doc.DocumentId && x.SheetDefId == doc.SheetDefId).ConfigureAwait(false))
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        foreach (var (period, rows) in new[] { (OpenMonth, doc.RowIds), (ApprovedMonth, second.RowIds) })
        {
            foreach (var (row, number, entry) in new[] { (rows[0], 10m, on.Id), (rows[1], 5m, off.Id), (rows[2], 3m, on.Id) })
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(period), row, doc.ColumnDefIds[1]), doc.TableDefId, new CellValueData { ValueNumeric = number }));
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(period), row, state.Id), doc.TableDefId,
                    new CellValueData { ValueString = entry.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
            }
        }

        var input = await db.ColumnDefs.Where(c => c.Id == doc.ColumnDefIds[1]).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Before, MethodologyEngine.Formulas);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.MethodologyRules.Add(new MethodologyRule(version.Id, EcrCode.Create("ALL"), "{}", 100));
        db.MethodologyFormulas.Add(new MethodologyFormula(version.Id, EcrCode.Create("OUT"), $"@{input} * 2"));
        var unit = await db.Units.Where(u => u.Code == "kg").Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        db.MethodologyOutputs.Add(new MethodologyOutput(version.Id, EcrCode.Create("OUT"), unit, 1));
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, result.Id, methodology.Id, "OUT", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "test", new DateOnly(2026, 1, 1), testsPassed: true, Before);
        (await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false)).Publish(1, Before);

        // Closed months that are open again for a correction, whatever the date of the run is.
        var now = DateTime.UtcNow;
        var project = await db.Projects.Include(p => p.Periods).SingleAsync(p => p.Id == doc.ProjectId).ConfigureAwait(false);
        project.Activate(Before);
        foreach (var period in project.Periods)
        {
            period.AdvanceTo(PeriodState.Closed, Before);
            period.Reopen(now.AddDays(1), "correction", now);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return new FilteredWorld(builder, doc, methodology.Id, $"ST_{tag}:Running");
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
