// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.ApprovedReads.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MonthMirrorLateRowsTests
{
    /// <summary>
    /// January and November are approved, and their methodology reads a value of the year and the value of October. A row is added on the page of the
    /// year: both months stay as they were approved, and nothing calls them out of date. A value typed for October into a row that November was
    /// approved with does: November reads October.
    /// </summary>
    /// <param name="withValue">The row comes with a value of the year, as a pasted row or one of a source event does.</param>
    /// <param name="byIndex">The script names October by the number of the month, <c>row.MV[10]</c>, and not by the code of its column.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "approved-month-late-row")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task A_row_added_on_the_page_of_the_year_does_not_call_the_approved_months_out_of_date(bool withValue, bool byIndex)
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
            beforeStart: s => AddReaderAsync(s, "PLAIN", "M10", byIndex ? "MV" : null));

    /// <summary>
    /// A21: November is approved and calculated. A value of the year typed into a row added after that is no part of November, so nothing writes that November
    /// reads another number now. A value of October, which November reads too, in a row that November was approved with does.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "A21")]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_value_typed_into_a_row_added_later_does_not_mark_the_approved_month_as_reading_it(bool later)
        => OnYearlyPageAsync(
            [11],
            async (s, app, client, page) =>
            {
                await using (var db = s.Builder.CreateContext())
                {
                    var run = new CalculationRun(s.Doc.ProjectId, 202611, triggeredByUserId: null, Now, s.Doc.DocumentId);
                    run.Complete("Succeeded", Now.AddSeconds(1), profileJson: null, errorMessage: null);
                    run.MakeCurrent();
                    db.CalculationRuns.Add(run);
                    await db.SaveChangesAsync().ConfigureAwait(true);
                }

                if (later)
                {
                    await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4"))).ConfigureAwait(true);
                }
                else
                {
                    var approved = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                    await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, approved, ("M10", "4"))).ConfigureAwait(true);
                }

                // The mark for a month column is written by the job of the edit, not by the edit itself.
                Assert.True(await WaitedForJobsAsync(s).ConfigureAwait(true), await StateAsync(s).ConfigureAwait(true));

                await using var read = s.Builder.CreateContext();
                var marks = await read.Database
                    .SqlQuery<int>($"""
                        SELECT COUNT(*) AS Value FROM aud.RowChange
                         WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = 202611 AND Origin = {CellChangeOrigins.ReadByOtherMonth}
                        """)
                    .SingleAsync().ConfigureAwait(true);
                Assert.Equal(!later, marks > 0);
            },
            beforeStart: s => AddReaderAsync(s, "PLAIN", "M10", link: null));

    /// <summary>
    /// One save: the value that November reads in a row added after its approval, and another column, that no script reads, in a row November was approved
    /// with. November has nothing of what it reads from this save.
    /// </summary>
    /// <remarks>A value of an open month: a value of the year in an approved row is refused before anything is written.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "A21")]
    [InlineData("M9", false)]
    [InlineData("M10", true)]
    public Task A_column_nobody_reads_in_an_approved_row_does_not_mark_the_month_for_a_row_added_later(string inApprovedRow, bool marked)
        => OnYearlyPageAsync(
            [11],
            async (s, app, client, page) =>
            {
                await using (var db = s.Builder.CreateContext())
                {
                    var run = new CalculationRun(s.Doc.ProjectId, 202611, triggeredByUserId: null, Now, s.Doc.DocumentId);
                    run.Complete("Succeeded", Now.AddSeconds(1), profileJson: null, errorMessage: null);
                    run.MakeCurrent();
                    db.CalculationRuns.Add(run);
                    await db.SaveChangesAsync().ConfigureAwait(true);
                }

                var approved = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                var code = s.ColumnCodes[inApprovedRow];
                await ExpectAsync(app, HttpStatusCode.OK, client.PatchAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
                    new
                    {
                        tableInstanceId = page.TableInstanceId,
                        periodKey = Jan,
                        origin = "UserEdit",
                        rows = new object[]
                        {
                            new
                            {
                                rowKey = "LATER",
                                baseVersion = (string?)null,
                                cells = new object[] { new { columnCode = s.ColumnCodes["PLAIN"], value = "4" } },
                            },
                            new
                            {
                                rowKey = s.RowKey,
                                baseVersion = approved.GetProperty("rowVersion").GetString(),
                                cells = new object[] { new { columnCode = code, value = "5", expected = SeenCell.Of(approved, code) } },
                            },
                        },
                    })).ConfigureAwait(true);

                // The mark for a month column is written by the job of the edit, not by the edit itself.
                Assert.True(await WaitedForJobsAsync(s).ConfigureAwait(true), await StateAsync(s).ConfigureAwait(true));

                await using var read = s.Builder.CreateContext();
                var marks = await read.Database
                    .SqlQuery<int>($"""
                        SELECT COUNT(*) AS Value FROM aud.RowChange
                         WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = 202611 AND Origin = {CellChangeOrigins.ReadByOtherMonth}
                        """)
                    .SingleAsync().ConfigureAwait(true);
                Assert.Equal(marked, marks > 0);
            },
            beforeStart: s => AddReaderAsync(s, "PLAIN", "M10", link: null));

    /// <summary>
    /// The template got the October column after January and November were approved. A value typed into it is no part of what November was approved
    /// with, so nothing calls November out of date. Without the pair (approval, column) the same value does.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_value_in_a_column_added_after_the_approval_does_not_call_the_month_out_of_date(bool byIndex)
        => OnYearlyPageAsync(
            [1, 11],
            async (s, app, client, page) =>
            {
                await MarkLateAsync(s, "M10", 1, 11).ConfigureAwait(true);
                var approved = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, approved, ("M10", "5"))).ConfigureAwait(true);
                Assert.DoesNotContain(202611, await ApprovedMarksAsync(s).ConfigureAwait(true));

                await using (var db = s.Builder.CreateContext())
                {
                    await db.ApprovedLateColumns.ExecuteDeleteAsync().ConfigureAwait(true);
                }

                Assert.Contains(202611, await ApprovedMarksAsync(s).ConfigureAwait(true));
            },
            beforeStart: s => AddReaderAsync(s, "PLAIN", "M10", byIndex ? "MV" : null));

    /// <summary>
    /// F180: the same with a page per month and the setting on. A row added in the open October is kept in the first month and in October, once for the year,
    /// and the approved November does not get it: its number is the one of today, so it is not out of date.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F180")]
    public async Task A_row_added_in_an_open_month_with_the_setting_on_does_not_call_the_approved_month_out_of_date()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await AddReaderAsync(s, "PLAIN", "M10", link: null).ConfigureAwait(true);
        await ApproveAsync(s, 11, markIsKnown: true).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        Assert.Empty(await MarksAsync().ConfigureAwait(true));

        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, "LATER")).ConfigureAwait(true);

        Assert.Equal([Jan, Oct], (await LiveRowsAsync(s, "LATER").ConfigureAwait(true)).Select(r => r.Period).Order());
        Assert.Empty(await MarksAsync().ConfigureAwait(true));

        // Switched on while the application runs: what was remembered without the setting is not the answer with it.
        using var memory = new MemoryCache(new MemoryCacheOptions());
        await RememberedAsync(routing: false).ConfigureAwait(true);
        Assert.Empty(await RememberedAsync(routing: true).ConfigureAwait(true));

        async Task<IReadOnlyList<StaleMonthFact>> RememberedAsync(bool routing)
        {
            await using var db = s.Builder.CreateContext();
            var settings = new Dictionary<string, string?> { [MonthColumnRouter.EnabledKey] = routing ? "true" : "false" };
            var router = new MonthColumnRouter(db, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            return await new DocumentCalcStatusStore(db, cache: memory, router: router)
                .ApprovedReadsChangedAsync(s.Doc.DocumentId, CancellationToken.None).ConfigureAwait(false);
        }

        // As the application asks: it knows the setting.
        async Task<List<int>> MarksAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            var marked = await scope.ServiceProvider.GetRequiredService<IDocumentCalcStatusStore>()
                .ApprovedReadsChangedAsync(s.Doc.DocumentId, CancellationToken.None).ConfigureAwait(false);
            return [.. marked.Select(m => m.PeriodKey)];
        }
    }

    /// <summary>The jobs of the document have begun and none is left: only then a missing mark says anything.</summary>
    private static async Task<bool> WaitedForJobsAsync(Scenario s)
    {
        await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        var id = s.Doc.DocumentId;
        var done = (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM itg.JobProgress
             WHERE (DocumentId = {id} OR JobId LIKE CONCAT('%doc', {id}, '-%') OR TargetKey LIKE CONCAT('%doc', {id}, '-%'))
               AND State = 'Succeeded'
            """).ToListAsync().ConfigureAwait(false)).Single();
        return done > 0 && await NothingRunsAsync(s).ConfigureAwait(false);
    }

    private static async Task<List<int>> ApprovedMarksAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var marked = await new DocumentCalcStatusStore(db).ApprovedReadsChangedAsync(s.Doc.DocumentId, CancellationToken.None).ConfigureAwait(false);
        return [.. marked.Select(m => m.PeriodKey)];
    }

    /// <summary>A column of the year with the sum of what the script reads, and the reads as the publication records them.</summary>
    /// <param name="s">Scenario.</param>
    /// <param name="ofYear">Column of the year.</param>
    /// <param name="ofMonth">Month column: <c>M10</c>.</param>
    /// <param name="link">The name the template links the month column to; the script then reads it by the number of the month.</param>
    private static async Task AddReaderAsync(Scenario s, string ofYear, string ofMonth, string? link)
    {
        static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

        await using var db = s.Builder.CreateContext();
        var table = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var month = byte.Parse(ofMonth.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture);
        var text = $"rows from {table};\noutput Q: kg = row.{s.ColumnCodes[ofYear]} + row.{(link is null ? s.ColumnCodes[ofMonth] : $"{link}[{month}]")};";
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false, null));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));

        var column = new ColumnDef(s.Doc.TableDefId, EcrCode.Create("QREAD"), Name("Q"), 91, CellDataType.Calculated);
        var methodology = new Methodology(EcrCode.Create($"LR{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("late rows"));
        db.AddRange(column, methodology);
        if (link is not null)
        {
            db.MonthInputAliases.Add(new MonthInputAlias(s.Doc.TableDefId, link, month, s.ColumnIds[ofMonth]));
        }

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
