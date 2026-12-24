// tests/Ecr.Api.Tests/DependentMonthsApiTests.MonthRows.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-month-rows-two-numbers: a year sheet may hold a table whose months are ROWS. It is one table of the year: a value is the same in every
/// month (where it is kept), and the month of its row decides whether it may change (who locks it). Such a table was of the layout Static,
/// where every month has a table of its own; <c>RowMonthFill</c> gives the ones that prove their months the layout of a year table.
/// </summary>
public sealed partial class DependentMonthsApiTests
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    [InlineData(TableLayoutKind.MonthsInColumns, false, true)]
    [InlineData(TableLayoutKind.PerPeriodInstance, false, true)]
    [InlineData(TableLayoutKind.PerPeriodInstance, true, true)]
    [InlineData(TableLayoutKind.Static, false, false)]
    public async Task A_value_of_a_year_sheet_is_the_same_in_every_month(TableLayoutKind layout, bool rowMonths, bool same)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var november = await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(November)).ConfigureAwait(true);
        await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(November + 1)).ConfigureAwait(true);   // December works M12 out
        await MakeYearTableAsync(s, layout, rowMonths ? [10, 11] : []).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (Fuel, 3m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        // M12 = FUEL * 2: typed and calculated, as the person sees them in October and in November.
        var october = await RowTextAsync(client, s, s.Doc.TableInstanceId, 0).ConfigureAwait(true);
        Assert.Equal((3m, 6m), (NumberIn(october, s, Fuel), NumberIn(october, s, "M12")));
        var other = await RowTextAsync(client, s, november.TableInstanceId, 0).ConfigureAwait(true);
        decimal?[] expected = same ? [3m, 6m] : [null, null];
        Assert.True(
            expected.SequenceEqual([NumberIn(other, s, Fuel), NumberIn(other, s, "M12")]),
            $"typed 3 in October, opened in November: {other}");
    }

    /// <summary>October is open on the screen; January is approved: its rows are locked, the rows of December are not.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task An_approved_month_locks_its_own_rows_only()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [1, 12]).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 4m))).ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 1, (Free, 8m))).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, row: 0, (Free, 9m))).ConfigureAwait(true);

        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal(4m, NumberIn(await RowTextAsync(client, s, s.Doc.TableInstanceId, 0).ConfigureAwait(true), s, Free));
        Assert.Equal(8m, NumberIn(await RowTextAsync(client, s, s.Doc.TableInstanceId, 1).ConfigureAwait(true), s, Free));
    }

    /// <summary>
    /// Opening stocks: November takes over October, December takes over November. November is approved, then October changes: November keeps
    /// its number, and December calculates with THAT number, not with the one November would have today.
    /// </summary>
    /// <param name="monthColumns">The template also has columns of months; without them nothing else asks for the states of the months.</param>
    /// <param name="approved">The approved month: 1 has no row here, and is the month the table is kept in.</param>
    /// <param name="expected">The numbers of October, November and December afterwards.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    [InlineData(true, 11, "7, 5, 5")]
    [InlineData(false, 11, "7, 5, 5")]
    [InlineData(false, 1, "7, 7, 7")]
    public async Task A_later_row_reads_the_approved_number_of_the_row_before(bool monthColumns, int approved, string expected)
    {
        var s = await ArrangeAsync(rows: 3).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [10, 11, 12]).ConfigureAwait(true);
        await TakeOverAsync(s, monthColumns).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 5m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        var before = await FreeOfRowsAsync(client, s).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var errors = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == s.Doc.DocumentId)
                .Select(e => $"{e.RowKey} {e.Kind} {e.ErrorCode}").ToListAsync().ConfigureAwait(true);
            Assert.True(before.SequenceEqual([5m, 5m, 5m]), $"{string.Join(", ", before)}; {string.Join("; ", errors)}");
        }

        await SetStatusAsync(s, approved, DocumentStatus.Approved).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 7m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        Assert.Equal(expected, string.Join(", ", (await FreeOfRowsAsync(client, s).ConfigureAwait(true)).Select(n => $"{n:0}")));

        // November would have another number today, and only it: December took over what November shows. A month that is written gets no mark.
        string[] marked = approved == 11 ? [s.RowKeys[1]] : [];
        Assert.Equal(marked, (await MarksAsync(s).ConfigureAwait(true)).Select(m => m.RowKey));
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 5m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Empty(await MarksAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// The recalculation of the whole document. The table is kept in January, and January is approved: its row stays as it was approved, and the
    /// rows of the open months are calculated all the same.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task An_approved_first_month_does_not_stop_the_rows_of_the_open_months()
    {
        var s = await ArrangeAsync(rows: 3).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [12, 1, 11]).ConfigureAwait(true);
        await TakeOverAsync(s, monthColumns: false).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 5m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal([5m, 5m, 5m], await FreeOfRowsAsync(client, s).ConfigureAwait(true));

        // Both calculated numbers are wrong. The one of January is approved and stays; the open one is put right from what January holds.
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            foreach (var (row, number) in new[] { (1, 9m), (2, 3m) })
            {
                await db.Database.ExecuteSqlAsync(
                    $"""
                    UPDATE c SET ValueNumeric = {number}
                      FROM doc.CellValue AS c
                      JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                      JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                     WHERE i.DocumentId = {s.Doc.DocumentId} AND c.ColumnDefId = {s.ColumnIds[Free]} AND r.RowKey = {s.RowKeys[row]}
                    """).ConfigureAwait(true);
            }
        }

        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IRecalculationJob>().ExecuteAsync(
                new RecalculationRequest(s.Doc.ProjectId, s.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: null, ForceFull: true),
                new NoProgress(), CancellationToken.None).ConfigureAwait(true);
        }

        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal([5m, 9m, 9m], await FreeOfRowsAsync(client, s).ConfigureAwait(true));

        // The table is kept in January, but only January's own row is approved: the open row that was written has no mark.
        Assert.Equal([s.RowKeys[1]], (await MarksAsync(s).ConfigureAwait(true)).Select(m => m.RowKey));
    }

    /// <summary>
    /// A number typed in place of a formula. While November is open the person may change it; once November is approved he may neither change nor
    /// remove it, the calculation leaves it, and December takes it over.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task A_manual_number_of_an_approved_month_stays()
    {
        var s = await ArrangeAsync(rows: 3).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [10, 11, 12]).ConfigureAwait(true);
        await TakeOverAsync(s, monthColumns: false).ConfigureAwait(true);
        await CalculateFreeAsync(s).ConfigureAwait(true);
        await AllowAsync(s, EditRules.OverrideFormulaPermission).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Fuel, 5m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchManualAsync(client, s, row: 1, "6", "5")).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal([5m, 6m, 6m], await FreeOfRowsAsync(client, s).ConfigureAwait(true));

        await SetStatusAsync(s, 11, DocumentStatus.Approved).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.Forbidden, PatchManualAsync(client, s, row: 1, "8", "6")).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.Forbidden, PatchManualAsync(client, s, row: 1, null, "6")).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Fuel, 7m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal([7m, 6m, 6m], await FreeOfRowsAsync(client, s).ConfigureAwait(true));
    }

    /// <summary>
    /// November waits for its approval. What changed since: the rows of November and the shared ones. A change of December is not listed, not
    /// counted, and does not send the person who approves back to read the list again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task Changes_since_submission_are_those_of_the_month_and_of_the_shared_rows()
    {
        var s = await ArrangeAsync(rows: 3).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [11, 12]).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 5m))).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 2, (Free, 7m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        // The moment of the submission is before these edits: they count as made after it.
        await SetStatusAsync(s, 11, DocumentStatus.Submitted).ConfigureAwait(true);
        var before = await SinceSubmissionAsync(client, s).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 1, (Free, 6m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        var after = await SinceSubmissionAsync(client, s).ConfigureAwait(true);

        string[] expected = [s.RowKeys[0], s.RowKeys[2]];
        Assert.Equal(expected.Order(StringComparer.Ordinal), RowsOf(before));
        Assert.Equal(expected.Order(StringComparer.Ordinal), RowsOf(after));

        // The token: moment of the submission - records of the document - records of the sheet - results. December is in the second one only.
        Assert.Equal(Records(before), Records(after));

        static IEnumerable<string?> RowsOf(JsonElement page) => page.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("rowKey").GetString()).Distinct().Order(StringComparer.Ordinal);
        static string Records(JsonElement page) => page.GetProperty("token").GetString()!.Split('-')[2];
    }

    /// <summary>
    /// The frames in the grid follow the month of the row too, though the whole table is kept in January. November waits for its approval: an edit
    /// of its row is framed, one of December's row is not, and a row shared by the year belongs to January, as a shared column does.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task Frames_of_changed_cells_follow_the_month_of_the_row()
    {
        var s = await ArrangeAsync(rows: 3).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [11, 12]).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        for (var row = 0; row < 3; row++)
        {
            await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row, (Free, 5m + row))).ConfigureAwait(true);
        }

        await SettledAsync(app, s).ConfigureAwait(true);

        // The moment of the submission is before these edits: they count as made after it.
        await SetStatusAsync(s, 11, DocumentStatus.Submitted).ConfigureAwait(true);
        Assert.Equal([s.RowKeys[0]], await FramedRowsAsync(client, s).ConfigureAwait(true));

        await SetStatusAsync(s, 1, DocumentStatus.Submitted).ConfigureAwait(true);
        string[] expected = [s.RowKeys[0], s.RowKeys[2]];
        Assert.Equal(expected.Order(StringComparer.Ordinal), await FramedRowsAsync(client, s).ConfigureAwait(true));
    }

    private static async Task<List<string?>> FramedRowsAsync(HttpClient client, Scenario s)
        => [.. (await client.GetFromJsonAsync<JsonElement>(new Uri(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"/api/v1/documents/{s.Doc.DocumentId}/sheets/{s.Doc.SheetDefId}/cells-changed-since-submission?periodKey={November}"),
                UriKind.Relative)).ConfigureAwait(false))
            .GetProperty("cells").EnumerateArray()
            .Where(c => c.GetProperty("columnCode").GetString() == s.ColumnCodes[Free])
            .Select(c => c.GetProperty("rowKey").GetString()).Order(StringComparer.Ordinal)];

    private static async Task<JsonElement> SinceSubmissionAsync(HttpClient client, Scenario s)
        => await client.GetFromJsonAsync<JsonElement>(new Uri(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"/api/v1/documents/{s.Doc.DocumentId}/sheets/{s.Doc.SheetDefId}/changes-since-submission?periodKey={November}"),
                UriKind.Relative)).ConfigureAwait(false);

    /// <summary>Every row after the first takes over the number of the row before.</summary>
    private static async Task TakeOverAsync(Scenario s, bool monthColumns)
    {
        await using var db = s.Builder.CreateContext();
        if (!monthColumns)
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.ColumnDef SET IsMonthColumn = 0, MonthNumber = NULL WHERE TableDefId = {s.Doc.TableDefId}").ConfigureAwait(false);
        }

        for (var row = 1; row < s.RowKeys.Count; row++)
        {
            var formula = new FormulaDef(
                s.Doc.TableDefId, FormulaScope.Cell,
                $"[{s.TableCode}].[{s.RowKeys[row - 1]}].[{s.ColumnCodes[Free]}]", ExpressionDialect.Template);
            formula.AssignCell(s.Doc.RowDefIds[row], s.ColumnIds[Free]);
            formula.SetAllowManualOverride(true);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, s.Doc.TableDefId, s.RowKeys[row - 1], s.ColumnIds[Free],
                filterJson: null, periodOffset: null, sortOrder: 0));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// FREE becomes a calculated column, and its first row takes FUEL. In a table kept once a year only a calculated column takes a number typed in
    /// place of a formula; a formula of one cell in a column people type into does not.
    /// </summary>
    private static async Task CalculateFreeAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.ColumnDef SET DataType = {(int)CellDataType.Formula} WHERE Id = {s.ColumnIds[Free]}").ConfigureAwait(false);
        var formula = new FormulaDef(
            s.Doc.TableDefId, FormulaScope.Cell, $"[{s.TableCode}].[{s.RowKeys[0]}].[{s.ColumnCodes[Fuel]}]", ExpressionDialect.Template);
        formula.AssignCell(s.Doc.RowDefIds[0], s.ColumnIds[Free]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, s.Doc.TableDefId, s.RowKeys[0], s.ColumnIds[Fuel], filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Types a number in place of the formula of FREE, or removes it (<paramref name="value"/> is <c>null</c>).</summary>
    private static async Task<HttpResponseMessage> PatchManualAsync(HttpClient client, Scenario s, int row, string? value, string seen)
    {
        var shown = JsonDocument.Parse(await RowTextAsync(client, s, s.Doc.TableInstanceId, row).ConfigureAwait(false)).RootElement;
        return await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Doc.TableInstanceId,
                periodKey = View,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKeys[row],
                        baseVersion = shown.GetProperty("rowVersion").GetString(),
                        cells = new[]
                        {
                            new
                            {
                                columnCode = s.ColumnCodes[Free], value, overrideReason = value is null ? null : "measured",
                                expected = new { value = (object)seen },
                            },
                        },
                    },
                },
            }).ConfigureAwait(false);
    }

    /// <summary>
    /// A table of a version made before rows could have a month: a value typed in October is missing in November. The fill leaves it alone while
    /// such a value exists - it would not be seen any more - and then makes one table of the year of it, each row with its month.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task An_old_table_that_names_its_months_becomes_one_table_of_the_year()
    {
        var (s, november) = await OldTableAsync().ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        var key = FillKeyOf(s);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 3m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Null(NumberIn(await RowTextAsync(client, s, november.TableInstanceId, 0).ConfigureAwait(true), s, Free));

        Assert.Equal(0, await FillAsync(app, s, key).ConfigureAwait(true));
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"DELETE FROM doc.CellValue WHERE PeriodKey = {View} AND TableRowId IN (SELECT Id FROM doc.TableRow WHERE PeriodKey = {View} AND TableInstanceId = {s.Doc.TableInstanceId})")
                .ConfigureAwait(true);
            await db.Database.ExecuteSqlAsync($"DELETE FROM calc.FormulaError WHERE TableDefId = {s.Doc.TableDefId}").ConfigureAwait(true);
        }

        Assert.Equal(1, await FillAsync(app, s, key).ConfigureAwait(true));
        Assert.Equal(0, await FillAsync(app, s, key).ConfigureAwait(true));

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 4m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Equal(4m, NumberIn(await RowTextAsync(client, s, november.TableInstanceId, 0).ConfigureAwait(true), s, Free));
        await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.Forbidden, PatchAsync(client, s, row: 0, (Free, 9m))).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 1, (Free, 8m))).ConfigureAwait(true);
    }

    /// <summary>
    /// The fill makes January's numbers those of the whole year. A table stays as it is when any month, open or approved, would then show anything
    /// else than it shows now: a calculated number, a number typed in place of a formula, the results of a methodology. With January approved and an
    /// input changed later, the open month has the newer number; and a month never opened (March here) could get one, so it counts then, and only
    /// then. The same where people could no longer type a number in place of a formula.
    /// </summary>
    /// <param name="approved">November is approved.</param>
    /// <param name="november">Calculated number November shows; every other copy shows 5.</param>
    /// <param name="also">What else is different.</param>
    /// <param name="filled">Tables that became one table of the year.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    [InlineData(true, 6, null, 0)]
    [InlineData(true, null, null, 0)]
    [InlineData(true, 5, null, 1)]
    [InlineData(false, 6, null, 0)]
    [InlineData(false, 5, null, 1)]
    [InlineData(false, 6, "January approved", 0)]
    [InlineData(false, 5, "January approved", 0)]
    [InlineData(true, 5, "manual", 0)]
    [InlineData(false, 5, "methodology", 0)]
    [InlineData(false, 5, "manual allowed", 0)]
    public async Task The_fill_does_not_change_what_any_month_shows(bool approved, int? november, string? also, int filled)
    {
        var (s, other) = await OldTableAsync().ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            // The scenario already has copies of the table in January and in other months.
            var firstKey = s.RowKeys[0];
            var copies = await (
                    from instance in db.TableInstances.AsNoTracking()
                    where instance.PeriodKeyValue != November && instance.DocumentId == s.Doc.DocumentId && instance.TableDefId == s.Doc.TableDefId
                    join kept in db.TableRows.AsNoTracking() on new { Period = instance.PeriodKeyValue, Instance = instance.Id }
                        equals new { Period = kept.PeriodKeyValue, Instance = kept.TableInstanceId }
                    where kept.RowKeyValue == firstKey
                    select new { kept.Id, Period = kept.PeriodKeyValue })
                .ToListAsync().ConfigureAwait(true);
            Assert.Contains(copies, c => c.Period == Anchor);

            void Show(long rowId, int period, decimal number) => db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(period), rowId, s.ColumnIds[Free]), s.Doc.TableDefId,
                new CellValueData { ValueNumeric = number, IsCalculated = true }));

            copies.ForEach(c => Show(c.Id, c.Period, 5m));
            if (november is { } shown)
            {
                Show(other.RowIds[0], November, shown);
            }

            if (also == "manual allowed")
            {
                var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Cell, "0", ExpressionDialect.Template);
                formula.AssignCell(s.Doc.RowDefIds[0], s.ColumnIds[Free]);
                formula.SetAllowManualOverride(true);
                db.FormulaDefs.Add(formula);
            }
            else if (also == "manual")
            {
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.ColumnDef SET DataType = {(int)CellDataType.Formula} WHERE Id = {s.ColumnIds[Free]}").ConfigureAwait(true);
                db.Set<CellFormulaOverride>().Add(new CellFormulaOverride(
                    new CellAddress(new PeriodKey(November), other.RowIds[0], s.ColumnIds[Free]), other.TableInstanceId, "measured", s.WriterId, Now));
            }
            else if (also == "methodology")
            {
                var methodology = new Methodology(
                    EcrCode.Create($"MR{Guid.NewGuid():N}"[..16].ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "Rows" }));
                db.Methodologies.Add(methodology);
                await db.SaveChangesAsync().ConfigureAwait(true);
                db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, s.ColumnIds[Free], methodology.Id, "E", "{}"));
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        if (approved)
        {
            await SetStatusAsync(s, 11, DocumentStatus.Approved).ConfigureAwait(true);
        }
        else if (also == "January approved")
        {
            await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        }

        using var app = Boot();
        Assert.Equal(filled, await FillAsync(app, s, FillKeyOf(s)).ConfigureAwait(true));
        await using var check = s.Builder.CreateContext();
        Assert.Equal(filled == 1, await check.RowDefs.AnyAsync(r => r.TableDefId == s.Doc.TableDefId && r.MonthNumber != null).ConfigureAwait(true));
    }

    /// <summary>A person saves a value in November while the fill decides: the fill waits for the save, sees the value and leaves the table.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task The_fill_waits_for_a_save_that_has_begun()
    {
        var (s, november) = await OldTableAsync().ConfigureAwait(true);
        using var app = Boot();
        await using var db = s.Builder.CreateContext();
        Task<int> fill;
        await using (var save = await db.Database.BeginTransactionAsync().ConfigureAwait(true))
        {
            await new SheetEditGate(db).EnterStructureAsync(s.Doc.DocumentId, exclusive: false, CancellationToken.None).ConfigureAwait(true);
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(November), november.RowIds[0], s.ColumnIds[Free]), s.Doc.TableDefId, new CellValueData { ValueNumeric = 4m }));
            await db.SaveChangesAsync().ConfigureAwait(true);

            fill = FillAsync(app, s, FillKeyOf(s));
            await Task.WhenAny(fill, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(true);
            await save.CommitAsync().ConfigureAwait(true);
        }

        Assert.Equal(0, await fill.ConfigureAwait(true));
        Assert.False(await db.RowDefs.AnyAsync(r => r.TableDefId == s.Doc.TableDefId && r.MonthNumber != null).ConfigureAwait(true));
    }

    /// <summary>
    /// Whoever reads the version again after the cache is cleared has to find the months: cleared before the commit, the cache would be filled
    /// with the old layout by the next reader. Out of time the commit may have come through, so the cache is cleared there as well.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task The_fill_clears_the_cache_when_the_months_can_be_read()
    {
        var (s, _) = await OldTableAsync().ConfigureAwait(true);
        using var app = Boot();
        await using var scope = app.Services.CreateAsyncScope();
        var cache = new CommittedMonthsCache(s.Builder, s.Doc.TableDefId);

        var late = Fill(scope.ServiceProvider, s, FillKeyOf(s), TimeSpan.Zero, cache: cache);
        Assert.Equal(0, await late.RunAsync(CancellationToken.None).ConfigureAwait(true));
        Assert.Equal([0], cache.MonthsSeen);

        var fill = Fill(scope.ServiceProvider, s, FillKeyOf(s), TimeSpan.FromMinutes(1), cache: cache);
        Assert.Equal(1, await fill.RunAsync(CancellationToken.None).ConfigureAwait(true));
        Assert.Equal([0, 12], cache.MonthsSeen);
    }

    /// <summary>Counts, each time it is cleared, the months another connection finds committed.</summary>
    private sealed class CommittedMonthsCache(TestDocumentBuilder builder, int tableDefId) : IMetadataCache
    {
        public List<int> MonthsSeen { get; } = [];

        public async Task InvalidateAsync(int templateVersionId, CancellationToken ct)
        {
            await using var db = builder.CreateContext();
            MonthsSeen.Add(await db.Database
                .SqlQuery<int>(
                    $"""
                     SELECT COUNT(*) AS Value FROM cfg.RowDef WITH (READCOMMITTEDLOCK, READPAST)
                      WHERE TableDefId = {tableDefId} AND MonthNumber IS NOT NULL
                     """)
                .SingleAsync(ct).ConfigureAwait(false));
        }

        public Task<TemplateVersionSnapshot> GetAsync(int templateVersionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<T> GetDerivedAsync<T>(
            int templateVersionId, string kind, Func<CancellationToken, Task<T>> load, CancellationToken ct, Func<T, bool>? shortLived = null)
            where T : class => throw new NotSupportedException();
    }

    /// <summary>
    /// An update stops every process, a later start of one does not. So a build decides once: the first process of it works, the others wait for
    /// it, and a start later leaves the layout alone even when a table still waits. The next build goes on.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task The_fill_has_one_turn_per_build_and_a_limited_time()
    {
        var (s, _) = await OldTableAsync().ConfigureAwait(true);
        using var app = Boot();
        Assert.Equal(0, await FillOnceAsync(app, s, "one", TimeSpan.Zero).ConfigureAwait(true));   // out of time
        Assert.Null(await FillOnceAsync(app, s, "one", TimeSpan.FromMinutes(1)).ConfigureAwait(true));   // one process starts again
        await using var check = s.Builder.CreateContext();
        Assert.False(await check.RowDefs.AnyAsync(r => r.TableDefId == s.Doc.TableDefId && r.MonthNumber != null).ConfigureAwait(true));

        // Two processes of the next build: the second one waits at the lock, then finds the work done.
        await using var scope = app.Services.CreateAsyncScope();
        var held = Fill(scope.ServiceProvider, s, FillKeyOf(s), TimeSpan.FromMinutes(1)).LockName;
        var first = await SqlDistributedLock.TryAcquireAsync(sql.ConnectionString, held, CancellationToken.None).ConfigureAwait(true);
        Assert.NotNull(first);
        var both = new[]
        {
            FillOnceAsync(app, s, "two", TimeSpan.FromMinutes(1)), FillOnceAsync(app, s, "two", TimeSpan.FromMinutes(1)),
        };
        await Task.WhenAny(Task.WhenAny(both), Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(true);
        Assert.DoesNotContain(both, t => t.IsCompleted);
        await first.DisposeAsync().ConfigureAwait(true);

        var filled = await Task.WhenAll(both).ConfigureAwait(true);
        Assert.Equal(1, Assert.Single(filled, f => f is not null));
        Assert.True(await check.RowDefs.AnyAsync(r => r.TableDefId == s.Doc.TableDefId && r.MonthNumber != null).ConfigureAwait(true));
    }

    /// <summary>
    /// The start of the application after an update does it by itself, before the first request. A table whose months all show the same becomes one
    /// table of the year; one whose approved November shows another number stays. In neither does the approved month show anything else afterwards.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task The_start_of_the_application_records_the_months_and_no_approved_month_changes()
    {
        var (same, sameNovember) = await OldTableAsync().ConfigureAwait(true);
        var (other, otherNovember) = await OldTableAsync().ConfigureAwait(true);
        await ShowInEveryCopyAsync(same, 5m, november: 5m).ConfigureAwait(true);
        await ShowInEveryCopyAsync(other, 5m, november: 6m).ConfigureAwait(true);
        await SetStatusAsync(same, 11, DocumentStatus.Approved).ConfigureAwait(true);
        await SetStatusAsync(other, 11, DocumentStatus.Approved).ConfigureAwait(true);

        // This build has had its turn on the shared database, so this start changes nothing.
        using (var before = Boot())
        {
            Assert.Equal((5m, 6m), await NovemberAsync(before).ConfigureAwait(true));
        }

        await using var db = same.Builder.CreateContext();
        Assert.False(await HasMonthsAsync(same).ConfigureAwait(true));
        await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {RowMonthFill.DoneKey}").ConfigureAwait(true);

        using var updated = Boot();
        Assert.True(await HasMonthsAsync(same).ConfigureAwait(true));
        Assert.False(await HasMonthsAsync(other).ConfigureAwait(true));
        Assert.Equal((5m, 6m), await NovemberAsync(updated).ConfigureAwait(true));

        Task<bool> HasMonthsAsync(Scenario s) => db.RowDefs.AsNoTracking().AnyAsync(r => r.TableDefId == s.Doc.TableDefId && r.MonthNumber != null);

        async Task<(decimal? Same, decimal? Other)> NovemberAsync(EcrApiFactory app)
        {
            using var one = await SignInAsync(app, same.Writer).ConfigureAwait(false);
            using var two = await SignInAsync(app, other.Writer).ConfigureAwait(false);
            return (NumberIn(await RowTextAsync(one, same, sameNovember.TableInstanceId, 0).ConfigureAwait(false), same, Free),
                NumberIn(await RowTextAsync(two, other, otherNovember.TableInstanceId, 0).ConfigureAwait(false), other, Free));
        }
    }

    /// <summary>A calculated number in the first row of every copy of the table.</summary>
    private static async Task ShowInEveryCopyAsync(Scenario s, decimal number, decimal november)
    {
        await using var db = s.Builder.CreateContext();
        var firstKey = s.RowKeys[0];
        var rows = await (
                from instance in db.TableInstances.AsNoTracking()
                where instance.DocumentId == s.Doc.DocumentId && instance.TableDefId == s.Doc.TableDefId
                join kept in db.TableRows.AsNoTracking() on new { Period = instance.PeriodKeyValue, Instance = instance.Id }
                    equals new { Period = kept.PeriodKeyValue, Instance = kept.TableInstanceId }
                where kept.RowKeyValue == firstKey
                select new { kept.Id, Period = kept.PeriodKeyValue })
            .ToListAsync().ConfigureAwait(false);
        Assert.Contains(rows, r => r.Period == Anchor);
        Assert.Contains(rows, r => r.Period == November);
        db.CellValues.AddRange(rows.Select(r => new CellValue(
            new CellAddress(new PeriodKey(r.Period), r.Id, s.ColumnIds[Free]), s.Doc.TableDefId,
            new CellValueData { ValueNumeric = r.Period == November ? november : number, IsCalculated = true })));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<int?> FillOnceAsync(EcrApiFactory app, Scenario s, string build, TimeSpan budget)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await Fill(scope.ServiceProvider, s, FillKeyOf(s), budget, build).RunOnceAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>A table of a version made before rows could have a month: twelve rows named by the months, a copy in October and in November.</summary>
    private async Task<(Scenario S, TestPeriodInstance November)> OldTableAsync()
    {
        // The first start on a database fills the versions it finds: it has to be over before this version exists.
        await using (var settings = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            if (await settings.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys_ecr.SystemSetting WHERE [Key] = {RowMonthFill.DoneKey}")
                    .SingleAsync().ConfigureAwait(false) == 0)
            {
                using var first = Boot();
                _ = first.Services;
            }
        }

        var s = await ArrangeAsync(rows: 12).ConfigureAwait(false);
        var november = await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(November)).ConfigureAwait(false);
        await MakeYearTableAsync(s, TableLayoutKind.Static, []).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET RowMode = {(int)TableRowMode.Fixed} WHERE Id = {s.Doc.TableDefId}").ConfigureAwait(false);
        for (var month = 1; month <= 12; month++)
        {
            var label = JsonSerializer.Serialize(new { en = CultureInfo.GetCultureInfo("en-US").DateTimeFormat.GetMonthName(month) });
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET LabelL10n = {label} WHERE Id = {s.Doc.RowDefIds[month - 1]}").ConfigureAwait(false);
        }

        return (s, november);
    }

    private static string FillKeyOf(Scenario s) => $"Test.RowMonths.{s.Doc.TemplateVersionId.ToString(CultureInfo.InvariantCulture)}";

    private static async Task<int> FillAsync(EcrApiFactory app, Scenario s, string key, TimeSpan? budget = null)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await Fill(scope.ServiceProvider, s, key, budget ?? TimeSpan.FromMinutes(1)).RunAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static RowMonthFill Fill(
        IServiceProvider services, Scenario s, string key, TimeSpan budget, string build = "test", IMetadataCache? cache = null) => new(
        services.GetRequiredService<EcrDbContext>(), cache ?? services.GetRequiredService<IMetadataCache>(),
        services.GetRequiredService<IBackgroundJobScheduler>(), NullLogger.Instance)
    {
        Key = key,
        OnlyVersions = [s.Doc.TemplateVersionId],
        Budget = budget,
        Build = build,
    };

    private static async Task<decimal?[]> FreeOfRowsAsync(HttpClient client, Scenario s)
    {
        var numbers = new decimal?[s.RowKeys.Count];
        for (var row = 0; row < numbers.Length; row++)
        {
            numbers[row] = NumberIn(await RowTextAsync(client, s, s.Doc.TableInstanceId, row).ConfigureAwait(false), s, Free);
        }

        return numbers;
    }

    /// <summary>
    /// The return of an approved month, and nothing else, calculates its row again and takes the mark away: the row is kept in the first month of
    /// the year, so that month is calculated too - also when all of the first month is approved, and its own row stays.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task The_return_of_a_month_calculates_its_row(bool monthColumns, bool firstMonthApproved)
    {
        var s = await ArrangeAsync(rows: 3).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, [10, 11, 12]).ConfigureAwait(true);
        await TakeOverAsync(s, monthColumns).ConfigureAwait(true);
        await AllowAsync(s, "Document.Reopen").ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var roleId = await db.RoleAssignments.Where(a => a.UserId == s.WriterId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            await db.ResourceGrants.Where(g => g.RoleId == roleId)
                .ExecuteUpdateAsync(set => set.SetProperty(g => g.Level, GrantLevel.Manage)).ConfigureAwait(true);
        }

        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 5m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        await SetStatusAsync(s, 11, DocumentStatus.Approved).ConfigureAwait(true);
        if (firstMonthApproved)
        {
            await SetStatusAsync(s, 1, DocumentStatus.Approved).ConfigureAwait(true);
        }

        await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, row: 0, (Free, 7m))).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);
        Assert.Single(await MarksAsync(s).ConfigureAwait(true));

        await ExpectAsync(app, HttpStatusCode.NoContent, client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/reopen", UriKind.Relative),
            new { sheetDefId = s.Doc.SheetDefId, periodKey = (Year * 100) + 11, reason = "correction" })).ConfigureAwait(true);
        await SettledAsync(app, s).ConfigureAwait(true);

        var numbers = string.Join(", ", (await FreeOfRowsAsync(client, s).ConfigureAwait(true)).Select(n => $"{n:0}"));
        var marks = string.Join(", ", (await MarksAsync(s).ConfigureAwait(true)).Select(m => $"{m.RowKey}@{m.PeriodKey}"));
        Assert.True(numbers == "7, 7, 7" && marks.Length == 0, $"numbers {numbers}; marks [{marks}]");
    }

    /// <summary>
    /// A year sheet with a table of this layout and the months of its rows. The field of the row does not exist before migration MR02: until then
    /// the rows have no month, and the tests fail by what the person sees, not by a missing column.
    /// </summary>
    private static async Task MakeYearTableAsync(Scenario s, TableLayoutKind layout, int[] months)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {s.Doc.TemplateVersionId}")
            .ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET LayoutKind = {(int)layout} WHERE Id = {s.Doc.TableDefId}")
            .ConfigureAwait(false);
        if (months.Length > 0)   // rows of months are rows of the template: only a fixed table lets a formula name one of them
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET RowMode = {(int)TableRowMode.Fixed} WHERE Id = {s.Doc.TableDefId}")
                .ConfigureAwait(false);
        }

        for (var row = 0; row < months.Length; row++)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET MonthNumber = {months[row]} WHERE Id = {s.Doc.RowDefIds[row]}")
                .ConfigureAwait(false);
        }
    }

    private static async Task<string> RowTextAsync(HttpClient client, Scenario s, long tableInstanceId, int row)
        => (await client.GetFromJsonAsync<JsonElement>(new Uri(
                $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/tables/{tableInstanceId.ToString(CultureInfo.InvariantCulture)}",
                UriKind.Relative)).ConfigureAwait(false))
            .GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == s.RowKeys[row]).GetRawText();
}
