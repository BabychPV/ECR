// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.ApprovedReads.cs
using System.Net;
using Ecr.Application.Calculations.Scripting;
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
    /// year: both months stay as they were approved, and nothing calls them out of date. A value typed for October into a row that November was
    /// approved with does: November reads October.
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

                var approved = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, approved, ("M10", "5"))).ConfigureAwait(true);
                var marked = await ApprovedMarksAsync(s).ConfigureAwait(true);
                Assert.True(
                    marked.Contains(202611),
                    "5 is typed for October into a row that November was approved with, and November reads October; called out of date: "
                    + (marked.Count == 0 ? "none" : string.Join(", ", marked)));
            },
            beforeStart: s => AddReaderAsync(s, "PLAIN", 10));

    private static async Task<List<int>> ApprovedMarksAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var marked = await new DocumentCalcStatusStore(db).ApprovedReadsChangedAsync(s.Doc.DocumentId, CancellationToken.None).ConfigureAwait(false);
        return [.. marked.Select(m => m.PeriodKey)];
    }

    /// <summary>
    /// A column of the year with the sum of a column of the year and the value of a month, <c>row.MV[10]</c>: the template links the name to the
    /// month column. The reads are recorded as the publication does.
    /// </summary>
    private static async Task AddReaderAsync(Scenario s, string ofYear, byte month)
    {
        const string name = "MV";
        static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

        await using var db = s.Builder.CreateContext();
        var table = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var text = $"rows from {table};\noutput Q: kg = row.{s.ColumnCodes[ofYear]} + row.{name}[{month}];";
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false, null));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));

        var column = new ColumnDef(s.Doc.TableDefId, EcrCode.Create("QREAD"), Name("Q"), 91, CellDataType.Calculated);
        var methodology = new Methodology(EcrCode.Create($"LR{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("late rows"));
        db.AddRange(column, methodology, new MonthInputAlias(s.Doc.TableDefId, name, month, s.ColumnIds[$"M{month}"]));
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
        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
        db.MethodologyReadFields.AddRange(
            ScriptReadFields.Of(compiled.Script!).Select(f => new MethodologyReadField(version.Id, f.FieldCode, f.OtherMonths)));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
