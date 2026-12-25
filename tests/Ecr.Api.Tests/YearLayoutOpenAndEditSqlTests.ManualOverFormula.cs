// tests/Ecr.Api.Tests/YearLayoutOpenAndEditSqlTests.ManualOverFormula.cs
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A manual value over a formula stays, whatever month it was typed from. The value of a year layout is kept in the month that
/// owns the column; its mark was left at the opened month, the formula job of the owner did not find it and wrote the computed
/// number over the manual one.
/// </summary>
/// <remarks>⛔ Every test waits for the jobs of the save. Without that the outcome depends on who is quicker, and it was green.</remarks>
public sealed partial class YearLayoutOpenAndEditSqlTests
{
    private const decimal Computed = 77m;

    private static readonly string[] ReportColumns =
        ["RowKey", "ColumnCode", "OwnerPeriod", "OpenedPeriod", "LostValue", "Reason", "TypedBy"];

    /// <summary>Which formula the manual value replaces.</summary>
    public enum Replaced
    {
        /// <summary>A formula of a month column (kept in November).</summary>
        MonthColumn,

        /// <summary>A formula of one row in that column.</summary>
        MonthCell,

        /// <summary>A formula of a column without a month (kept in the first month of the year).</summary>
        YearColumn,
    }

    [Theory]
    [InlineData(Shape.Year, Replaced.MonthColumn, Jan, Dec)]
    [InlineData(Shape.Year, Replaced.MonthColumn, Nov, Jan)]
    [InlineData(Shape.Year, Replaced.MonthColumn, Jan, Nov)]
    [InlineData(Shape.Year, Replaced.MonthCell, Jan, Dec)]
    [InlineData(Shape.Year, Replaced.YearColumn, Nov, Dec)]
    [InlineData(Shape.Year, Replaced.YearColumn, Jan, Nov)]
    [InlineData(Shape.YearOneInstance, Replaced.YearColumn, Nov, Dec)]
    public async Task A_manual_value_over_a_formula_outlives_the_recalculation(Shape shape, Replaced formula, int typedIn, int laterIn)
    {
        var (s, column) = await ArrangeFormulaAsync(shape, formula).ConfigureAwait(true);
        try
        {
            using var app = Boot(shape);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            var opened = (await OpenAsync(client, s, typedIn).ConfigureAwait(true))[s.RowKey];
            var old = (await OpenAsync(client, s, laterIn).ConfigureAwait(true))[s.RowKey];

            await ExpectOkAsync(TypeOverAsync(client, s, typedIn, opened, column, "50")).ConfigureAwait(true);
            await JobsDoneAsync(s).ConfigureAwait(true);

            Assert.Equal((50m, false), await CellAsync(s, column).ConfigureAwait(true));
            Assert.Equal([OwnerOf(formula)], await MarkedMonthsAsync(s, column).ConfigureAwait(true));
            foreach (var month in new[] { Jan, Nov, Dec })
            {
                Assert.Equal("measured", await ShownReasonAsync(client, s, month, column).ConfigureAwait(true));
            }

            // The other person still sees the cell as it was before.
            var second = await TypeOverAsync(client, s, laterIn, old, column, "60").ConfigureAwait(true);
            Assert.True(second.Status == HttpStatusCode.Conflict, $"{second.Status}\n{second.Body}");
            await JobsDoneAsync(s).ConfigureAwait(true);
            Assert.Equal((50m, false), await CellAsync(s, column).ConfigureAwait(true));

            // An input of the formula changes: the manual value stays.
            await SaveFromAsync(client, s, Dec, "M11", "12").ConfigureAwait(true);
            await JobsDoneAsync(s).ConfigureAwait(true);
            Assert.Equal((50m, false), await CellAsync(s, column).ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Clearing the manual value brings the formula back, from any month, also when the formula does not allow manual values
    /// any more (then only the mark says that the cell may be cleared).
    /// </summary>
    [Theory]
    [InlineData(Replaced.MonthColumn, Jan, Dec, false)]
    [InlineData(Replaced.MonthColumn, Jan, Nov, false)]
    [InlineData(Replaced.MonthColumn, Nov, Jan, false)]
    [InlineData(Replaced.YearColumn, Nov, Dec, false)]
    [InlineData(Replaced.MonthColumn, Jan, Dec, true)]
    [InlineData(Replaced.YearColumn, Nov, Dec, true)]
    public async Task Clearing_a_manual_value_from_any_month_restores_the_formula(
        Replaced formula, int typedIn, int clearedIn, bool noLongerAllowed)
    {
        var (s, column) = await ArrangeFormulaAsync(Shape.Year, formula).ConfigureAwait(true);
        try
        {
            using (var app = Boot(Shape.Year))
            using (var client = await SignInAsync(app, s).ConfigureAwait(true))
            {
                var opened = (await OpenAsync(client, s, typedIn).ConfigureAwait(true))[s.RowKey];
                await ExpectOkAsync(TypeOverAsync(client, s, typedIn, opened, column, "50")).ConfigureAwait(true);
                await JobsDoneAsync(s).ConfigureAwait(true);
            }

            if (noLongerAllowed)
            {
                await using var db = s.Builder.CreateContext();
                await db.FormulaDefs.Where(f => f.TableDefId == s.Doc.TableDefId)
                    .ExecuteUpdateAsync(f => f.SetProperty(x => x.AllowManualOverride, false)).ConfigureAwait(true);
            }

            // A host of its own: the template is read again.
            using var later = Boot(Shape.Year);
            using var other = await SignInAsync(later, s).ConfigureAwait(true);
            var row = (await OpenAsync(other, s, clearedIn).ConfigureAwait(true))[s.RowKey];
            await ExpectOkAsync(SaveAsync(other, s, clearedIn, (row, column, null))).ConfigureAwait(true);
            await JobsDoneAsync(s).ConfigureAwait(true);

            Assert.Equal((Computed, true), await CellAsync(s, column).ConfigureAwait(true));
            Assert.Empty(await MarkedMonthsAsync(s, column).ConfigureAwait(true));
            Assert.Null(await ShownReasonAsync(other, s, typedIn, column).ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The import writes by its own path; its value over a formula of another month stays as well.</summary>
    [Theory]
    [InlineData(Replaced.MonthColumn, Jan)]
    [InlineData(Replaced.YearColumn, Nov)]
    public async Task An_imported_value_over_a_formula_of_another_month_outlives_the_recalculation(Replaced formula, int bookView)
    {
        var (s, column) = await ArrangeFormulaAsync(Shape.Year, formula, import: true).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            using var book = await ExportAsync(app, s, bookView).ConfigureAwait(true);
            BookCell(book, s, column).Value = 60;

            var preview = await PreviewAsync(client, app, s, book).ConfigureAwait(true);
            var applied = await ApplyAsync(client, s, preview).ConfigureAwait(true);
            Assert.True(applied.Status == HttpStatusCode.OK, $"{applied.Status}\n{applied.Body}\n{preview}\n{app.ErrorsText}");
            await JobsDoneAsync(s).ConfigureAwait(true);

            Assert.Equal((60m, false), await CellAsync(s, column).ConfigureAwait(true));
            Assert.Equal([OwnerOf(formula)], await MarkedMonthsAsync(s, column).ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A block pasted in December: cells of November, of January (no month) and of December itself, in two rows of one request.
    /// Every manual value stays, each mark lies with its value.
    /// </summary>
    [Fact]
    public async Task A_pasted_block_of_several_months_keeps_every_manual_value()
    {
        var (s, month) = await ArrangeFormulaAsync(Shape.Year, Replaced.MonthColumn).ConfigureAwait(true);
        var year = await AddYearFormulaAsync(s).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            var opened = await OpenAsync(client, s, Dec).ConfigureAwait(true);
            Assert.Equal(2, opened.Count);

            object Over(JsonElement row, string column, string value) => new
            {
                columnCode = s.Codes[column], value, overrideReason = "measured", expected = new { value = Seen(row, s.Codes[column]) },
            };

            using var response = await client.PatchAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
                new
                {
                    tableInstanceId = await InstanceAsync(s, Dec).ConfigureAwait(true),
                    periodKey = Dec,
                    origin = "UserEdit",
                    rows = opened.Values.Select(row => new
                    {
                        rowKey = row.GetProperty("rowKey").GetString(),
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        cells = new[] { Over(row, month, "50"), Over(row, year, "51"), new { columnCode = s.Codes["M12"], value = "12" } },
                    }).ToArray(),
                }).ConfigureAwait(true);
            Assert.True(
                response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync().ConfigureAwait(true));
            await JobsDoneAsync(s).ConfigureAwait(true);

            foreach (var rowKey in opened.Keys)
            {
                Assert.Equal(50m, await StoredInRowAsync(s, rowKey, month).ConfigureAwait(true));
                Assert.Equal(51m, await StoredInRowAsync(s, rowKey, year).ConfigureAwait(true));
                Assert.Equal(12m, await StoredInRowAsync(s, rowKey, "M12").ConfigureAwait(true));
            }

            Assert.Equal([Nov, Nov], await MarkedMonthsAsync(s, month).ConfigureAwait(true));
            Assert.Equal([Jan, Jan], await MarkedMonthsAsync(s, year).ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The numbers the answer of a save carries, before any recalculation. A manual value of another month is not shown as
    /// computed, and a formula that reads another month is not guessed without it; one that reads only the opened month is shown.
    /// </summary>
    [Theory]
    [InlineData("manual", false)]
    [InlineData("reads another month", false)]
    [InlineData("reads the opened month", true)]
    public async Task The_answer_of_a_save_never_shows_a_wrong_number_for_a_column_of_another_month(string about, bool shown)
    {
        var s = await ArrangeAsync(Shape.Year, calculated: false, MethodologyEngine.Script).ConfigureAwait(true);
        var column = await AddYearFormulaAsync(
            s, about == "reads another month" ? $"[{s.Codes["M11"]}] + [{s.Codes["M12"]}]" : null).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            await SaveFromAsync(client, s, Dec, "M12", "1").ConfigureAwait(true);
            if (about == "manual")
            {
                var december = (await OpenAsync(client, s, Dec).ConfigureAwait(true))[s.RowKey];
                await ExpectOkAsync(TypeOverAsync(client, s, Dec, december, column, "50")).ConfigureAwait(true);
            }

            await JobsDoneAsync(s).ConfigureAwait(true);
            var row = (await OpenAsync(client, s, Nov).ConfigureAwait(true))[s.RowKey];
            var (status, body) = await SaveAsync(client, s, Nov, (row, "M11", "12")).ConfigureAwait(true);
            Assert.True(status == HttpStatusCode.OK, body);

            var computed = JsonDocument.Parse(body).RootElement.GetProperty("computedCells");
            var numbers = computed.ValueKind == JsonValueKind.Array
                ? computed.EnumerateArray().Where(c => c.GetProperty("columnCode").GetString() == s.Codes[column])
                    .Select(c => decimal.Parse(c.GetProperty("value").ToString(), System.Globalization.CultureInfo.InvariantCulture))
                    .ToList()
                : [];
            List<decimal> expected = shown ? [84m] : [];
            Assert.Equal(expected, numbers);
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The project has moved to a version without the year layout, from December on. The months before are still on the old one:
    /// their marks are looked for by the version of the opened month, not by the current one.
    /// </summary>
    [Fact]
    public async Task A_month_on_an_older_template_version_still_finds_the_mark_of_its_owner()
    {
        var (s, column) = await ArrangeFormulaAsync(Shape.Year, Replaced.YearColumn).ConfigureAwait(true);
        try
        {
            using (var app = Boot(Shape.Year))
            using (var client = await SignInAsync(app, s).ConfigureAwait(true))
            {
                var opened = (await OpenAsync(client, s, Nov).ConfigureAwait(true))[s.RowKey];
                await ExpectOkAsync(TypeOverAsync(client, s, Nov, opened, column, "50")).ConfigureAwait(true);
                await JobsDoneAsync(s).ConfigureAwait(true);
            }

            await MoveToNewVersionFromAsync(s, Dec).ConfigureAwait(true);

            using var later = Boot(Shape.Year);
            using var other = await SignInAsync(later, s).ConfigureAwait(true);
            Assert.Equal("measured", await ShownReasonAsync(other, s, Nov, column).ConfigureAwait(true));

            var row = (await OpenAsync(other, s, Nov).ConfigureAwait(true))[s.RowKey];
            var (status, body) = await SaveAsync(other, s, Nov, (row, "M11", "12")).ConfigureAwait(true);
            Assert.True(status == HttpStatusCode.OK, $"{status}\n{body}");
            Assert.DoesNotContain(s.Codes[column], body, StringComparison.Ordinal);
            await JobsDoneAsync(s).ConfigureAwait(true);
            Assert.Equal((50m, false), await CellAsync(s, column).ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>A copy of a sheet keeps all its values in its own month, and so its marks.</summary>
    [Fact]
    public async Task A_manual_value_in_a_copy_of_a_sheet_keeps_its_mark_in_the_copy()
    {
        var (s, column) = await ArrangeFormulaAsync(Shape.Year, Replaced.MonthColumn).ConfigureAwait(true);
        try
        {
            var (instance, rowId) = await AddCopyAsync(s).ConfigureAwait(true);
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            var row = await RowAsync(client, app, s, instance).ConfigureAwait(true);

            using var response = await client.PatchAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
                new
                {
                    tableInstanceId = instance,
                    periodKey = Jan,
                    origin = "UserEdit",
                    rows = new[]
                    {
                        new
                        {
                            rowKey = s.RowKey,
                            baseVersion = row.GetProperty("rowVersion").GetString(),
                            cells = new[] { new { columnCode = s.Codes[column], value = "50", overrideReason = "measured" } },
                        },
                    },
                }).ConfigureAwait(true);
            Assert.True(
                response.StatusCode == HttpStatusCode.OK,
                await response.Content.ReadAsStringAsync().ConfigureAwait(true));
            await JobsDoneAsync(s).ConfigureAwait(true);

            await using var db = s.Builder.CreateContext();
            var columnId = s.Ids[column];
            var mark = await db.CellFormulaOverrides.AsNoTracking().SingleAsync(o => o.ColumnDefId == columnId).ConfigureAwait(true);
            Assert.Equal((Jan, instance, rowId), (mark.PeriodKeyValue, mark.TableInstanceId, mark.TableRowId));
            Assert.Equal(50m, await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == Jan && c.TableRowId == rowId && c.ColumnDefId == columnId)
                .Select(c => c.ValueNumeric).SingleAsync().ConfigureAwait(true));

            // The original has a row with the same key: neither shows the manual value of the other, and the repair at the start
            // does not take the mark of the copy for a misplaced one.
            Assert.Null(await OriginalReasonAsync(client, s, column).ConfigureAwait(true));
            Assert.Equal("measured", await ReasonOfInstanceAsync(client, s, instance, column).ConfigureAwait(true));
            await new OverrideMarkOwnerRepair(db).MoveAsync(CancellationToken.None).ConfigureAwait(true);
            Assert.Equal([Jan], await MarkedMonthsAsync(s, column).ConfigureAwait(true));

            var december = (await RowAsync(client, app, s, await OriginalInstanceAsync(s, Dec).ConfigureAwait(true)).ConfigureAwait(true));
            using (var saved = await client.PatchAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
                new
                {
                    tableInstanceId = await OriginalInstanceAsync(s, Dec).ConfigureAwait(true),
                    periodKey = Dec,
                    origin = "UserEdit",
                    rows = new[]
                    {
                        new
                        {
                            rowKey = s.RowKey,
                            baseVersion = december.GetProperty("rowVersion").GetString(),
                            cells = new[]
                            {
                                new
                                {
                                    columnCode = s.Codes[column], value = "60", overrideReason = "original",
                                    expected = new { value = Seen(december, s.Codes[column]) },
                                },
                            },
                        },
                    },
                }).ConfigureAwait(true))
            {
                Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync().ConfigureAwait(true));
            }

            await JobsDoneAsync(s).ConfigureAwait(true);
            Assert.Equal("original", await OriginalReasonAsync(client, s, column).ConfigureAwait(true));
            Assert.Equal("measured", await ReasonOfInstanceAsync(client, s, instance, column).ConfigureAwait(true));
            Assert.Equal([Jan, Nov], await MarkedMonthsAsync(s, column).ConfigureAwait(true));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Marks left at the opened month by the versions before: moved where the value is still manual, left alone and listed for a
    /// person where it has been overwritten. The second start moves nothing.
    /// </summary>
    [Fact]
    public async Task Marks_left_at_the_opened_month_are_moved_only_where_the_value_is_still_manual()
    {
        var (s, kept) = await ArrangeFormulaAsync(Shape.Year, Replaced.MonthColumn).ConfigureAwait(true);
        var lost = await AddYearFormulaAsync(s).ConfigureAwait(true);
        try
        {
            using (var app = Boot(Shape.Year))
            using (var client = await SignInAsync(app, s).ConfigureAwait(true))
            {
                foreach (var column in new[] { kept, lost })
                {
                    var row = (await OpenAsync(client, s, Dec).ConfigureAwait(true))[s.RowKey];
                    await ExpectOkAsync(TypeOverAsync(client, s, Dec, row, column, "50")).ConfigureAwait(true);
                    await JobsDoneAsync(s).ConfigureAwait(true);
                }
            }

            await using var db = s.Builder.CreateContext();
            await LeaveMarksAtAsync(db, s, Dec).ConfigureAwait(true);
            var lostId = s.Ids[lost];
            await db.CellValues.Where(c => c.ColumnDefId == lostId)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.ValueNumeric, Computed).SetProperty(x => x.IsCalculated, true))
                .ConfigureAwait(true);

            var before = await ReportAsync(s).ConfigureAwait(true);
            var (moved, left) = await new OverrideMarkOwnerRepair(db).MoveAsync(CancellationToken.None).ConfigureAwait(true);
            var after = await ReportAsync(s).ConfigureAwait(true);
            var again = await new OverrideMarkOwnerRepair(db).MoveAsync(CancellationToken.None).ConfigureAwait(true);

            Assert.Equal(before.ToMove, moved);
            Assert.True(left >= before.Overwritten, $"{left} left, {before.Overwritten} listed");
            Assert.Equal((0, left), again);
            Assert.Equal([Nov], await MarkedMonthsAsync(s, kept).ConfigureAwait(true));
            Assert.Equal([Dec], await MarkedMonthsAsync(s, lost).ConfigureAwait(true));
            Assert.Equal((Computed, true), await CellAsync(s, lost).ConfigureAwait(true));

            // The person reads: which cell, which month, what it was, whose it was.
            Assert.Equal([$"{s.RowKey}|{s.Codes[lost]}|{Jan}|{Dec}|50|measured|{s.UserName}"], before.Lines);
            Assert.Equal(before.Lines, after.Lines);

            // A person restores the formula in the month of the value: nothing is lost, nothing to list.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, ChangedByUserId, Origin)
                SELECT DATEADD(MINUTE, 1, a.ChangedAt), a.PeriodKey, a.DocumentId, a.TableRowId, a.RowKey, a.ColumnDefId, a.NewValue, 1, N'FormulaRestored'
                  FROM aud.CellChange AS a WHERE a.DocumentId = {s.Doc.DocumentId} AND a.ColumnDefId = {lostId} AND a.Origin = N'FormulaOverride'
                """).ConfigureAwait(true);
            Assert.Empty((await ReportAsync(s).ConfigureAwait(true)).Lines);
        }
        finally
        {
            await DeleteMarksAsync(s, kept, lost).ConfigureAwait(true);
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A recalculation writes its number between the reading of the marks and their move: the mark is not put next to it, or
    /// the computed number would stay for good as if a person had typed it.
    /// </summary>
    [Fact]
    public async Task A_mark_is_not_moved_to_a_number_computed_in_the_meantime()
    {
        var (s, column) = await ArrangeMisplacedAsync().ConfigureAwait(true);
        try
        {
            var columnId = s.Ids[column];
            await using var db = s.Builder.CreateContext();
            await new OverrideMarkOwnerRepair(db)
            {
                BeforeLocks = $"UPDATE doc.CellValue SET ValueNumeric = 77, IsCalculated = 1 WHERE PeriodKey = {Nov} AND ColumnDefId = {columnId};",
            }.MoveAsync(CancellationToken.None).ConfigureAwait(true);

            Assert.Equal([Dec], await MarkedMonthsAsync(s, column).ConfigureAwait(true));
            Assert.Equal((Computed, true), await CellAsync(s, column).ConfigureAwait(true));
        }
        finally
        {
            await DeleteMarksAsync(s, column).ConfigureAwait(true);
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A recalculation that has the cell locked commits first: the move waits for it and sees its number. The other way round
    /// is the lock the recalculation itself takes on the marks (<c>FormulaOverrideRecalculationRaceTests</c>).
    /// </summary>
    [Fact]
    public async Task The_move_waits_for_a_recalculation_that_is_writing_the_cell()
    {
        var (s, column) = await ArrangeMisplacedAsync().ConfigureAwait(true);
        try
        {
            var columnId = s.Ids[column];
            await using var writer = s.Builder.CreateContext();
            await using var transaction = await writer.Database.BeginTransactionAsync().ConfigureAwait(true);
            await writer.CellValues.Where(c => c.PeriodKeyValue == Nov && c.ColumnDefId == columnId)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.ValueNumeric, Computed).SetProperty(x => x.IsCalculated, true))
                .ConfigureAwait(true);

            await using var db = s.Builder.CreateContext();
            var move = new OverrideMarkOwnerRepair(db).MoveAsync(CancellationToken.None);
            await Task.Delay(1_000).ConfigureAwait(true);
            Assert.False(move.IsCompleted);
            await transaction.CommitAsync().ConfigureAwait(true);
            await move.ConfigureAwait(true);

            Assert.Equal([Dec], await MarkedMonthsAsync(s, column).ConfigureAwait(true));
        }
        finally
        {
            await DeleteMarksAsync(s, column).ConfigureAwait(true);
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The start of the application moves the mark before its first job: a change of the input leaves the value alone.</summary>
    [Fact]
    public async Task The_start_protects_a_manual_value_whose_mark_lies_in_another_month()
    {
        var (s, column) = await ArrangeMisplacedAsync().ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            Assert.Equal([Nov], await MarkedMonthsAsync(s, column).ConfigureAwait(true));
            await SaveFromAsync(client, s, Dec, "M11", "12").ConfigureAwait(true);
            await JobsDoneAsync(s).ConfigureAwait(true);
            Assert.Equal((50m, false), await CellAsync(s, column).ConfigureAwait(true));
        }
        finally
        {
            await DeleteMarksAsync(s, column).ConfigureAwait(true);
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>One error passes unnoticed; a lasting one is logged with the cells and shown on the health page until it is over.</summary>
    [Fact]
    public async Task A_failed_move_is_repeated_and_then_shown_on_the_health_page()
    {
        var (s, column) = await ArrangeMisplacedAsync().ConfigureAwait(true);
        try
        {
            var status = new OverrideMarkRepairStatus();
            var log = new ListLogger();
            await using (var broken = sql.CreateContext(new FailingMove(int.MaxValue)))
            {
                var repair = new OverrideMarkOwnerRepair(broken, log) { AttemptPauses = [TimeSpan.Zero, TimeSpan.Zero] };
                status.Set(await repair.TryMoveAsync(CancellationToken.None).ConfigureAwait(true));
            }

            Assert.True(status.Failed);
            Assert.Contains(
                $"document {s.Doc.DocumentId}, row {s.RowKey}, column {s.Ids[column]}, month {Nov} (typed in {Dec})",
                Assert.Single(log.Lines), StringComparison.Ordinal);

            await using var db = sql.CreateContext();
            Assert.Equal(HealthStatus.Degraded, (await HealthAsync(status, db).ConfigureAwait(true)).Status);

            await using (var shaky = sql.CreateContext(new FailingMove(times: 1)))
            {
                await new OverrideMarkOwnerRepair(shaky) { AttemptPauses = [TimeSpan.Zero] }
                    .MoveAsync(CancellationToken.None).ConfigureAwait(true);
            }

            Assert.Equal([Nov], await MarkedMonthsAsync(s, column).ConfigureAwait(true));
            Assert.Equal(HealthStatus.Healthy, (await HealthAsync(status, db).ConfigureAwait(true)).Status);
        }
        finally
        {
            await DeleteMarksAsync(s, column).ConfigureAwait(true);
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The start could not move the marks: the first recalculation does it before it computes anything, or stops when it still
    /// cannot. The person's number stays in both cases.
    /// </summary>
    [Fact]
    public async Task After_a_failed_start_a_recalculation_moves_the_marks_first()
    {
        var (s, column) = await ArrangeFormulaAsync(Shape.Year, Replaced.MonthColumn).ConfigureAwait(true);
        try
        {
            using var app = Boot(Shape.Year);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            var row = (await OpenAsync(client, s, Dec).ConfigureAwait(true))[s.RowKey];
            await ExpectOkAsync(TypeOverAsync(client, s, Dec, row, column, "50")).ConfigureAwait(true);
            await JobsDoneAsync(s).ConfigureAwait(true);
            await using (var db = s.Builder.CreateContext())
            {
                await LeaveMarksAtAsync(db, s, Dec).ConfigureAwait(true);
            }

            app.Services.GetRequiredService<OverrideMarkRepairStatus>().Set("busy");
            await SaveFromAsync(client, s, Dec, "M11", "12").ConfigureAwait(true);
            await JobsDoneAsync(s).ConfigureAwait(true);

            Assert.Equal((50m, false), await CellAsync(s, column).ConfigureAwait(true));
            Assert.Equal([Nov], await MarkedMonthsAsync(s, column).ConfigureAwait(true));
            Assert.False(app.Services.GetRequiredService<OverrideMarkRepairStatus>().Failed);
        }
        finally
        {
            await DeleteMarksAsync(s, column).ConfigureAwait(true);
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// While the marks cannot be moved, a recalculation is refused in the way a job waits for a busy document (deferred, with
    /// the reason), and the database is not asked again by every job of the queue.
    /// </summary>
    [Fact]
    public async Task A_recalculation_waits_while_the_marks_cannot_be_moved()
    {
        var failing = new FailingMove(int.MaxValue);
        var services = new ServiceCollection();
        services.AddScoped(_ => sql.CreateContext(failing));
        await using var provider = services.BuildServiceProvider();
        var status = new OverrideMarkRepairStatus();
        using var protection = new ManualMarkProtection(
            provider.GetRequiredService<IServiceScopeFactory>(), status, NullLogger<ManualMarkProtection>.Instance);

        await protection.EnsureAsync(CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(0, failing.Commands);

        status.Set("busy");
        var refused = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => protection.EnsureAsync(CancellationToken.None)).ConfigureAwait(true);
        Assert.True(RecalculationDocumentLock.IsLockWaitTimeout(refused));
        Assert.Contains("not protected yet", RecalculationDocumentLock.LockWaitDeferral(refused, 1).Message, StringComparison.Ordinal);

        var asked = failing.Commands;
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => protection.EnsureAsync(CancellationToken.None)).ConfigureAwait(true);
        Assert.Equal(asked, failing.Commands);

        // The return of a year from the archive always asks, whatever the start said.
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => protection.MoveAsync(CancellationToken.None)).ConfigureAwait(true);
        Assert.True(failing.Commands > asked);
    }

    /// <summary>The log names the first cells and says how many there are.</summary>
    [Fact]
    public async Task The_log_says_how_many_marks_wait()
    {
        var (s, column) = await ArrangeMisplacedAsync().ConfigureAwait(true);
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetAt, SetByUserId)
                    SELECT r.PeriodKey, r.Id, o.ColumnDefId, r.TableInstanceId, o.Reason, o.SetAt, o.SetByUserId
                      FROM doc.CellFormulaOverride AS o
                      JOIN doc.TableRow AS r ON r.PeriodKey = {Jan} AND r.TableInstanceId = {s.Doc.TableInstanceId} AND r.RowKey = {s.RowKey}
                     WHERE o.PeriodKey = {Dec} AND o.ColumnDefId = {s.Ids[column]}
                    """).ConfigureAwait(true);
            }

            var log = new ListLogger();
            await using var broken = sql.CreateContext(new FailingMove(int.MaxValue));
            var total = await new OverrideMarkOwnerRepair(broken).CountWaitingAsync(CancellationToken.None).ConfigureAwait(true);
            Assert.True(total >= 2);
            await new OverrideMarkOwnerRepair(broken, log) { AttemptPauses = [], ShownMarks = 1 }
                .TryMoveAsync(CancellationToken.None).ConfigureAwait(true);
            Assert.Contains($"; 1 of {total} shown", Assert.Single(log.Lines), StringComparison.Ordinal);
        }
        finally
        {
            await DeleteMarksAsync(s, column).ConfigureAwait(true);
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A formula in the table, manual values allowed: the marks of other months cost a save nothing. The numbers are the ones
    /// measured before the marks were looked for there (main 5ab4e3f1c); each counts the test's own look-up of the instance.
    /// </summary>
    [Theory]
    [InlineData("M11", Nov, false, 37)]
    [InlineData("M11", Dec, false, 40)]
    [InlineData("F11", Jan, true, 41)]
    [InlineData("F11", Nov, true, 37)]
    public async Task Looking_for_marks_in_other_months_adds_no_command_to_a_save(string column, int view, bool manual, int ceiling)
    {
        var (s, _) = await ArrangeFormulaAsync(Shape.Year, Replaced.MonthColumn).ConfigureAwait(true);
        try
        {
            // The template revision is asked for again once per window: a clock effect, not a cost of the save.
            using var app = Boot(Shape.Year, TimeSpan.FromMinutes(30), databaseQueue: true);
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            List<Command> commands = [];
            for (var round = 1; round <= 3; round++)
            {
                var row = (await OpenAsync(client, s, view).ConfigureAwait(true))[s.RowKey];
                commands = await RecordAsync(async () => await ExpectOkAsync(
                    manual
                        ? TypeOverAsync(client, s, view, row, column, $"6{round}")
                        : SaveAsync(client, s, view, (row, column, $"6{round}"))).ConfigureAwait(false)).ConfigureAwait(true);
                await JobsDoneAsync(s).ConfigureAwait(true);
            }

            output.WriteLine(string.Join("\n", commands.Select((c, i) => $"{i + 1}. {c.Text.ReplaceLineEndings(" ")[..Math.Min(200, c.Text.ReplaceLineEndings(" ").Length)]}")));
            Assert.InRange(commands.Count, 1, ceiling);
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task Nothing_to_move_costs_one_command()
    {
        var counter = new FailingMove(times: 0);
        await using var db = sql.CreateContext(counter);
        await new OverrideMarkOwnerRepair(db).MoveAsync(CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(1, counter.Commands);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>A manual 50 in November whose mark lies in December, as the versions before left it.</summary>
    private async Task<(Scenario Scenario, string Column)> ArrangeMisplacedAsync()
    {
        var (s, column) = await ArrangeFormulaAsync(Shape.Year, Replaced.MonthColumn).ConfigureAwait(false);
        using (var app = Boot(Shape.Year))
        using (var client = await SignInAsync(app, s).ConfigureAwait(false))
        {
            var row = (await OpenAsync(client, s, Dec).ConfigureAwait(false))[s.RowKey];
            await ExpectOkAsync(TypeOverAsync(client, s, Dec, row, column, "50")).ConfigureAwait(false);
            await JobsDoneAsync(s).ConfigureAwait(false);
        }

        await using var db = s.Builder.CreateContext();
        await LeaveMarksAtAsync(db, s, Dec).ConfigureAwait(false);
        Assert.Equal([Dec], await MarkedMonthsAsync(s, column).ConfigureAwait(false));
        return (s, column);
    }

    private static async Task DeleteMarksAsync(Scenario s, params string[] columns)
    {
        await using var db = s.Builder.CreateContext();
        var columnIds = columns.Select(c => s.Ids[c]).ToList();
        await db.CellFormulaOverrides.Where(o => columnIds.Contains(o.ColumnDefId)).ExecuteDeleteAsync().ConfigureAwait(false);
    }

    private static Task<HealthCheckResult> HealthAsync(OverrideMarkRepairStatus status, EcrDbContext db)
    {
        var catalog = Substitute.For<IUiStringCatalog>();
        return new ManualMarksHealthCheck(status, db, catalog, Substitute.For<ICurrentUser>())
            .CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);
    }

    /// <summary>Fails the first commands that write (the reads of the health page pass), counts all of them.</summary>
    private sealed class FailingMove(int times) : DbCommandInterceptor
    {
        private int _failed;

        public int Commands { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands++;
            return _failed++ < times
                ? throw new BusyException()
                : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class BusyException() : DbException("busy");

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    private static int OwnerOf(Replaced formula) => formula == Replaced.YearColumn ? Jan : Nov;

    private async Task<(Scenario Scenario, string Column)> ArrangeFormulaAsync(Shape shape, Replaced formula, bool import = false)
    {
        var s = import
            ? await ArrangeImportAsync(shape).ConfigureAwait(false)
            : await ArrangeAsync(shape, calculated: false, MethodologyEngine.Script).ConfigureAwait(false);
        if (formula == Replaced.YearColumn)
        {
            return (s, await AddYearFormulaAsync(s).ConfigureAwait(false));
        }

        await using var db = s.Builder.CreateContext();
        var def = formula == Replaced.MonthCell
            ? new FormulaDef(s.Doc.TableDefId, FormulaScope.Cell, $"[{s.Codes["M11"]}] * 7", ExpressionDialect.Template)
            : new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, $"[{s.Codes["M11"]}] * 7", ExpressionDialect.Template);
        if (formula == Replaced.MonthCell)
        {
            def.AssignCell(s.Doc.RowDefIds[0], s.Ids["F11"]);
        }
        else
        {
            def.AssignColumn(s.Ids["F11"]);
        }

        def.SetAllowManualOverride(true);
        db.FormulaDefs.Add(def);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (s, "F11");
    }

    /// <summary>A formula column without a month: its cells are kept in January, the formula reads November.</summary>
    private static async Task<string> AddYearFormulaAsync(Scenario s, string? expression = null)
    {
        await using var db = s.Builder.CreateContext();
        var column = new ColumnDef(
            s.Doc.TableDefId, EcrCode.Create($"FY_{s.Doc.TableDefId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "FY" }), 200, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        s.Ids["FY"] = column.Id;
        s.Codes["FY"] = column.Code;

        var def = new FormulaDef(
            s.Doc.TableDefId, FormulaScope.Column, expression ?? $"[{s.Codes["M11"]}] * 7", ExpressionDialect.Template);
        def.AssignColumn(column.Id);
        def.SetAllowManualOverride(true);
        db.FormulaDefs.Add(def);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return "FY";
    }

    private static Task<(HttpStatusCode Status, string Body)> TypeOverAsync(
        HttpClient client, Scenario s, int view, JsonElement row, string column, string value)
        => SendAsync(client, s, view, [(row, column, new
        {
            columnCode = s.Codes[column], value, overrideReason = "measured", expected = new { value = Seen(row, s.Codes[column]) },
        })]);

    private static async Task ExpectOkAsync(Task<(HttpStatusCode Status, string Body)> save)
    {
        var (status, body) = await save.ConfigureAwait(false);
        Assert.True(status == HttpStatusCode.OK, $"{status}\n{body}");
    }

    /// <summary>The jobs of the document have ended, and the ones they queued too.</summary>
    private static async Task JobsDoneAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        long? documentId = s.Doc.DocumentId;
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var states = await db.JobProgresses.AsNoTracking()
                .Where(j => j.DocumentId == documentId).Select(j => j.State).ToListAsync().ConfigureAwait(false);

            // No job at all would make the tests say nothing.
            if (states.Count > 0 && !states.Exists(x => x is "Queued" or "Running"))
            {
                Assert.DoesNotContain("Failed", states);
                return;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        Assert.Fail("The jobs of the document did not end in 30 s.");
    }

    /// <summary>The cell of the row, in whichever month it is kept.</summary>
    private static async Task<(decimal? Value, bool IsCalculated)> CellAsync(Scenario s, string column)
    {
        await using var db = s.Builder.CreateContext();
        var columnId = s.Ids[column];
        var cell = await (
                from value in db.CellValues.AsNoTracking()
                where value.ColumnDefId == columnId
                join row in db.TableRows.AsNoTracking()
                    on new { P = value.PeriodKeyValue, R = value.TableRowId } equals new { P = row.PeriodKeyValue, R = row.Id }
                where row.RowKeyValue == s.RowKey
                select new { value.ValueNumeric, value.IsCalculated })
            .SingleAsync().ConfigureAwait(false);
        return (cell.ValueNumeric, cell.IsCalculated);
    }

    private static async Task<List<int>> MarkedMonthsAsync(Scenario s, string column)
    {
        await using var db = s.Builder.CreateContext();
        var columnId = s.Ids[column];
        return await db.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.ColumnDefId == columnId).Select(o => o.PeriodKeyValue).Order().ToListAsync().ConfigureAwait(false);
    }

    /// <summary>The reason the page of the month shows at the cell; <c>null</c> - it shows no manual value.</summary>
    private static async Task<string?> ShownReasonAsync(HttpClient client, Scenario s, int view, string column)
        => await ReasonOfInstanceAsync(client, s, await InstanceAsync(s, view).ConfigureAwait(false), column).ConfigureAwait(false);

    /// <summary>What January of the original shows, when the sheet has a copy.</summary>
    private static async Task<string?> OriginalReasonAsync(HttpClient client, Scenario s, string column)
        => await ReasonOfInstanceAsync(
            client, s, await OriginalInstanceAsync(s, Jan).ConfigureAwait(false), column).ConfigureAwait(false);

    private static async Task<long> OriginalInstanceAsync(Scenario s, int view)
    {
        await using var db = s.Builder.CreateContext();
        return await db.TableInstances.AsNoTracking()
            .Where(i => i.PeriodKeyValue == view && i.DocumentId == s.Doc.DocumentId && i.SheetCopyId == null)
            .Select(i => i.Id).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>From the given month on the project is on a new version, without the year layout.</summary>
    private static async Task MoveToNewVersionFromAsync(Scenario s, int month)
    {
        await using var db = s.Builder.CreateContext();
        var next = new TemplateVersion(s.Doc.TemplateId, "9.0.0", 1, Now);
        db.TemplateVersions.Add(next);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(s.Doc.ProjectId, s.Doc.TemplateId, 200001, s.Doc.TemplateVersionId));
        db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(s.Doc.ProjectId, s.Doc.TemplateId, month, next.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE doc.Project SET TemplateVersionId = {next.Id} WHERE Id = {s.Doc.ProjectId};
            UPDATE doc.ProjectTemplate SET CurrentTemplateVersionId = {next.Id} WHERE ProjectId = {s.Doc.ProjectId};
            """).ConfigureAwait(false);
    }

    private static async Task<string?> ReasonOfInstanceAsync(HttpClient client, Scenario s, long instance, string column)
    {
        var text = await client.GetStringAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/tables/{instance}", UriKind.Relative)).ConfigureAwait(false);
        return JsonDocument.Parse(text).RootElement.GetProperty("formulaOverride").GetProperty("manualCells")
            .TryGetProperty($"{s.RowKey}:{s.Codes[column]}", out var mark)
            ? mark.GetProperty("reason").GetString()
            : null;
    }

    private async Task<(long Instance, long Row)> AddCopyAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var original = await db.DocumentSheets
            .SingleAsync(d => d.DocumentId == s.Doc.DocumentId && d.SheetDefId == s.Doc.SheetDefId).ConfigureAwait(false);
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(new PeriodKey(Jan), instance, s.Doc.DocumentId, s.Doc.TableDefId, Now, copy.Id));
        db.TableRows.Add(new TableRow(new PeriodKey(Jan), row, instance, RowKey.Create(s.RowKey), 1, Now));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (instance, row);
    }

    /// <summary>What the versions before left behind: the marks of the document lie at the month it was opened in.</summary>
    private static async Task LeaveMarksAtAsync(EcrDbContext db, Scenario s, int month)
    {
        var instance = await InstanceAsync(s, month).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE o SET PeriodKey = {month}, TableInstanceId = {instance}, TableRowId = r.Id
              FROM doc.CellFormulaOverride AS o
              JOIN doc.TableInstance AS i ON i.PeriodKey = o.PeriodKey AND i.Id = o.TableInstanceId
              JOIN doc.TableRow AS r ON r.PeriodKey = {month} AND r.TableInstanceId = {instance} AND r.RowKey = {s.RowKey}
             WHERE i.DocumentId = {s.Doc.DocumentId}
            """).ConfigureAwait(false);
    }

    /// <summary>The script for the administrator, run as it is; the lines of this document only.</summary>
    private async Task<(int ToMove, int Overwritten, List<string> Lines)> ReportAsync(Scenario s)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Ecr.sln")))
        {
            root = root.Parent ?? throw new InvalidOperationException("Ecr.sln was not found above the tests.");
        }

        var script = await File.ReadAllTextAsync(
            Path.Combine(root.FullName, "tools", "diagnostics", "override-marks-lost-values.sql")).ConfigureAwait(false);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // A file of the repository.
        command.CommandText = script;
#pragma warning restore CA2100
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        Assert.True(await reader.ReadAsync().ConfigureAwait(false));
        Assert.Equal("doc", reader["Place"]);
        var counts = ((int)reader["ToMove"], (int)reader["Overwritten"]);
        Assert.True(await reader.NextResultAsync().ConfigureAwait(false));
        var lines = new List<string>();
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            if (reader.GetInt64(reader.GetOrdinal("DocumentId")) == s.Doc.DocumentId)
            {
                lines.Add(string.Join('|', ReportColumns
                    .Select(name => Convert.ToString(reader[name], System.Globalization.CultureInfo.InvariantCulture))));
            }
        }

        return (counts.Item1, counts.Item2, lines);
    }
}
