// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.ApprovedReads.cs
using System.Net;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>
    /// January and November are approved, and their methodology reads a value of the year and the value of October. A row is added on the page of the
    /// year: both months stay as they were approved, and nothing calls them out of date, nor does a value typed for October into that row: a month
    /// neither shows nor counts a row added after its approval (<see cref="Ecr.Application.Security.LateRowRule"/>), so its number would be the same
    /// today. A value typed for October into a row it was approved with does call November out of date, as November reads October.
    /// </summary>
    /// <param name="withValue">The row comes with a value of the year, as a pasted row or one of a source event does.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-month-late-row")]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_row_added_on_the_page_of_the_year_does_not_call_the_approved_months_out_of_date(bool withValue)
        => OnYearlyPageAsync(
            [1, 11],
            async (s, app, client, page) =>
            {
                await ExpectAsync(
                        app, withValue ? HttpStatusCode.OK : HttpStatusCode.Created,
                        withValue ? page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4")) : page.PostRowAsync(client, "LATER"))
                    .ConfigureAwait(true);
                Assert.Equal((1, 0), (await JournalAsync(s, Jan, "LATER").ConfigureAwait(true), await JournalAsync(s, 202611, "LATER").ConfigureAwait(true)));
                Assert.Empty(await ApprovedMarksAsync(s).ConfigureAwait(true));

                var added = await RowOnPageAsync(client, page, "LATER").ConfigureAwait(true);
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, added, ("M10", "5"))).ConfigureAwait(true);
                Assert.Empty(await ApprovedMarksAsync(s).ConfigureAwait(true));

                var approved = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, approved, ("M10", "5"))).ConfigureAwait(true);
                Assert.Contains(202611, await ApprovedMarksAsync(s).ConfigureAwait(true));
            },
            beforeStart: s => AddReaderAsync(s, "PLAIN", "M10"));

    private static async Task<List<int>> ApprovedMarksAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var marked = await new DocumentCalcStatusStore(db).ApprovedReadsChangedAsync(s.Doc.DocumentId, CancellationToken.None).ConfigureAwait(false);
        return [.. marked.Select(m => m.PeriodKey)];
    }

    /// <summary>A column of the year with the sum of what the script reads, and the reads as the publication records them.</summary>
    private static async Task AddReaderAsync(Scenario s, string ofYear, string ofMonth)
    {
        static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

        await using var db = s.Builder.CreateContext();
        var table = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var text = $"rows from {table};\noutput Q: kg = row.{s.ColumnCodes[ofYear]} + row.{s.ColumnCodes[ofMonth]};";
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false, null));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));

        var column = new ColumnDef(s.Doc.TableDefId, EcrCode.Create("QREAD"), Name("Q"), 91, CellDataType.Calculated);
        var methodology = new Methodology(EcrCode.Create($"LR{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("late rows"));
        db.AddRange(column, methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "late rows", new DateOnly(2026, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var output = new MethodologyOutput(
            version.Id, EcrCode.Create("Q"), await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false), 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);
        db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, column.Id, methodology.Id, "Q", "{}"));
        db.MethodologyReadFields.AddRange(
            new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false),
            new MethodologyReadField(version.Id, s.ColumnCodes[ofYear], otherMonths: false),
            new MethodologyReadField(version.Id, s.ColumnCodes[ofMonth], otherMonths: true));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
