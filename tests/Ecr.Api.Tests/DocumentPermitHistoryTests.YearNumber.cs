// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.YearNumber.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F05: a year sheet with a table without months in its columns. Its numbers are kept in January and shown in every month, so a permit that changes
/// in the middle of September does not ask September to divide a number of the year.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>A typed and a calculated number; the permit of the row changes on 15 September; September is checked and its history is opened.</summary>
    /// <param name="rowMonth">The month of the row: none, April, or September itself, whose number is one of September and is divided.</param>
    /// <param name="toDivide">Typed cells September has to divide.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F05")]
    [InlineData(null, 0)]
    [InlineData(4, 0)]
    [InlineData(9, 1)]
    public async Task A_number_kept_once_a_year_is_divided_only_in_the_month_of_its_row(int? rowMonth, int toDivide)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            await KeepOnceAYearAsync(s, rowMonth).ConfigureAwait(true);
            using var app = BootWithoutSetting();
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var september = await SliceRowAsync(app, client, s, s.SeptemberInstanceId).ConfigureAwait(true);
            Assert.Equal(12m, Dec(september.GetProperty("cells").GetProperty(s.SepColumnCode)));

            await ChangePermitInSeptemberAsync(client, s).ConfigureAwait(true);

            var id = s.DocumentId.ToString(CultureInfo.InvariantCulture);
            using var check = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{id}/validate", UriKind.Relative), new { periodKey = YearSeptember }).ConfigureAwait(true);
            var checkText = await check.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(check.StatusCode == HttpStatusCode.OK, $"check: {check.StatusCode}: {checkText}\n{app.ErrorsText}");
            var findings = JsonDocument.Parse(checkText).RootElement.GetProperty("messages").EnumerateArray()
                .Count(m => m.GetProperty("ruleCode").GetString() == "PERMIT-SPLIT");

            using var opened = await client.GetAsync(
                new Uri($"{Base(s.DocumentId)}?periodKey={YearSeptember.ToString(CultureInfo.InvariantCulture)}", UriKind.Relative)).ConfigureAwait(true);
            var historyText = await opened.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(opened.StatusCode == HttpStatusCode.OK, $"history: {opened.StatusCode}: {historyText}\n{app.ErrorsText}");
            var history = JsonDocument.Parse(historyText).RootElement;
            var cells = history.GetProperty("rows").EnumerateArray()
                .SelectMany(r => r.GetProperty("splitMonths").EnumerateArray()).Sum(m => m.GetProperty("cells").GetArrayLength());

            Assert.True(
                findings == toDivide && history.GetProperty("cellsNeedingSplit").GetInt32() == toDivide && cells == toDivide * 2,
                $"findings {findings}; history {historyText}");
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// September divides a number: the parts of a number of the year or of April are refused and nothing is written; those of the row of September are saved.
    /// </summary>
    /// <param name="rowMonth">The month of the row.</param>
    /// <param name="saved">Whether September may divide the number.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F05")]
    [InlineData(null, false)]
    [InlineData(4, false)]
    [InlineData(9, true)]
    public async Task The_parts_of_a_number_kept_once_a_year_are_taken_only_in_the_month_of_its_row(int? rowMonth, bool saved)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            await KeepOnceAYearAsync(s, rowMonth).ConfigureAwait(true);
            using var app = BootWithoutSetting();
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await ChangePermitInSeptemberAsync(client, s).ConfigureAwait(true);
            Assert.Equal(
                [$"{(saved ? s.PermitBId : await FirstPermitAsync(s).ConfigureAwait(true))}||12"], await NumbersByPermitAsync(s).ConfigureAwait(true));

            var row = await SliceRowAsync(app, client, s, s.SeptemberInstanceId).ConfigureAwait(true);
            using var split = await DivideSeptemberAsync(client, s, row).ConfigureAwait(true);
            var text = await split.Content.ReadAsStringAsync().ConfigureAwait(true);

            Assert.True(
                split.StatusCode == (saved ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity), $"{split.StatusCode}: {text}\n{app.ErrorsText}");
            if (!saved)
            {
                Assert.Contains("err.ECR-REQ-0422.permitSplitInvalid", text, StringComparison.Ordinal);
            }

            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            decimal?[] parts = saved ? [5.5m, 7.25m] : [];
            Assert.Equal(
                parts,
                await db.CellPermitParts.AsNoTracking().Where(p => p.DocumentId == s.DocumentId).OrderBy(p => p.PartNo).Select(p => p.ValueNumeric)
                    .ToListAsync().ConfigureAwait(true));
            Assert.Equal([(YearAnchor, saved ? 12.75m : 12m)], await StoredYearAsync(s).ConfigureAwait(true));
            if (!saved)
            {
                return;
            }

            // The report shows the division September has asked for; a cleared number takes its parts along.
            Assert.Equal(
                [$"{await FirstPermitAsync(s).ConfigureAwait(true)}|1|5.5", $"{s.PermitBId}|2|7.25"], await NumbersByPermitAsync(s).ConfigureAwait(true));
            row = await SliceRowAsync(app, client, s, s.SeptemberInstanceId).ConfigureAwait(true);
            using var cleared = await TypeAsync(client, s, row, s.SeptemberInstanceId, YearSeptember, value: null, parts).ConfigureAwait(true);
            Assert.True(
                cleared.StatusCode == HttpStatusCode.OK,
                $"clear: {cleared.StatusCode}: {await cleared.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
            Assert.Equal(0, await YearPartCountAsync(s).ConfigureAwait(true));
        }
        finally
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await YearLayoutCleanup.ResetAsync(db, [s.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>The permit changes on 15 January, the month that keeps the table: January divides the numbers without a month and its own, not those of September.</summary>
    /// <param name="rowMonth">The month of the row.</param>
    /// <param name="toDivide">Typed cells January has to divide.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F05")]
    [InlineData(null, 1)]
    [InlineData(1, 1)]
    [InlineData(9, 0)]
    public async Task January_divides_no_number_of_a_row_of_another_month(int? rowMonth, int toDivide)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            await KeepOnceAYearAsync(s, rowMonth).ConfigureAwait(true);
            using var app = BootWithoutSetting();
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await ChangePermitAsync(client, s, "2099-01-15").ConfigureAwait(true);

            using var check = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/validate", UriKind.Relative),
                new { periodKey = YearAnchor }).ConfigureAwait(true);
            var text = await check.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(check.StatusCode == HttpStatusCode.OK, $"check: {check.StatusCode}: {text}\n{app.ErrorsText}");
            Assert.Equal(
                toDivide,
                JsonDocument.Parse(text).RootElement.GetProperty("messages").EnumerateArray()
                    .Count(m => m.GetProperty("ruleCode").GetString() == "PERMIT-SPLIT"));
            Assert.Equal(toDivide, (await HistoryAsync(app, client, s).ConfigureAwait(true)).GetProperty("cellsNeedingSplit").GetInt32());
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// One number is typed into a cell January keeps: it is refused when two permits share the month of the row, and only then; an approved month of the row
    /// refuses it before that.
    /// </summary>
    /// <param name="rowMonth">The month of the row.</param>
    /// <param name="change">The day the permit changes.</param>
    /// <param name="approved">Whether September is approved.</param>
    /// <param name="expected">The code of the refusal; none - the number is taken.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F05")]
    [InlineData(9, "2099-09-15", false, "ECR-CELL-4225")]
    [InlineData(9, "2099-01-15", false, null)]
    [InlineData(null, "2099-01-15", false, "ECR-CELL-4225")]
    [InlineData(null, "2099-09-15", false, null)]
    [InlineData(9, "2099-09-15", true, "ECR-ACCS-0403")]
    public async Task One_number_is_refused_only_when_two_permits_share_the_month_of_its_row(int? rowMonth, string change, bool approved, string? expected)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            await KeepOnceAYearAsync(s, rowMonth).ConfigureAwait(true);
            using var app = BootWithoutSetting();
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await ChangePermitAsync(client, s, change).ConfigureAwait(true);
            if (approved)
            {
                var (sheetDefId, userId) = await YearSheetAndUserAsync(s).ConfigureAwait(true);
                await SetYearSheetSubmittedAsync(s.DocumentId, sheetDefId, YearSeptember, userId).ConfigureAwait(true);
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                Assert.Equal(1, await db.ApprovalStates.Where(a => a.DocumentId == s.DocumentId)
                    .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, DocumentStatus.Approved)
                        .SetProperty(a => a.ApprovedByUserId, (int?)userId).SetProperty(a => a.ApprovedAt, (DateTime?)DateTime.UtcNow)).ConfigureAwait(true));
            }

            var row = await SliceRowAsync(app, client, s, s.AnchorInstanceId).ConfigureAwait(true);
            using var typed = await TypeAsync(client, s, row, s.AnchorInstanceId, YearAnchor, "15", seenParts: null).ConfigureAwait(true);
            var text = await typed.Content.ReadAsStringAsync().ConfigureAwait(true);

            Assert.True(typed.IsSuccessStatusCode == (expected is null), $"{typed.StatusCode}: {text}\n{app.ErrorsText}");
            if (expected is not null)
            {
                Assert.Contains(expected, text, StringComparison.Ordinal);
            }

            Assert.Equal([(YearAnchor, expected is null ? 15m : 12m)], await StoredYearAsync(s).ConfigureAwait(true));
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A workbook holds the number of a row of another month beside an ordinary cell. The number is set aside with the parts of the month of its row, and the
    /// rest of the workbook is written.
    /// </summary>
    /// <param name="cleared">The number is divided and the cell of the workbook is empty; the person marks it. Else the workbook has one new number.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F05")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_workbook_with_a_number_of_another_month_is_not_refused_as_a_whole(bool cleared)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            await KeepOnceAYearAsync(s, cleared ? 9 : 4).ConfigureAwait(true);
            ColumnDef note;
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                var table = await db.ColumnDefs.Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(true);
                note = new ColumnDef(
                    table, EcrCode.Create($"T{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"), Text("Note"), 60, CellDataType.String);
                db.ColumnDefs.Add(note);
                var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName)).Select(a => a.RoleId)
                    .SingleAsync().ConfigureAwait(true);
                db.RolePermissions.Add(new Domain.Entities.Security.RolePermission(role, "Document.Import"));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = BootWithoutSetting();
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await ChangePermitAsync(client, s, cleared ? "2099-09-15" : "2099-04-15").ConfigureAwait(true);
            if (cleared)
            {
                using var split = await DivideSeptemberAsync(
                    client, s, await SliceRowAsync(app, client, s, s.SeptemberInstanceId).ConfigureAwait(true)).ConfigureAwait(true);
                Assert.True(split.StatusCode == HttpStatusCode.OK, $"{await split.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
            }

            // The division of September in a workbook of January, the number of April in one of September.
            var (instance, period) = cleared ? (s.AnchorInstanceId, YearAnchor) : (s.SeptemberInstanceId, YearSeptember);
            var preview = await PreviewBookAsync(
                app, client, (s.DocumentId, instance, period, s.RowKey), exportedVersion: null,
                [(s.SepColumnCode, cleared ? null : (object)30m), (note.Code, "new")]).ConfigureAwait(true);

            Assert.Equal([note.Code], preview.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("columnCode").GetString()));
            var aside = Assert.Single(preview.GetProperty("splitCells").EnumerateArray());
            var parts = aside.GetProperty("parts").EnumerateArray().ToList();
            Assert.Equal(cleared ? "2099-09-15" : "2099-04-15", parts[1].GetProperty("dayFrom").GetString());
            decimal?[] entered = cleared ? [5.5m, 7.25m] : [null, null];
            Assert.Equal(entered, parts.Select(p => DecimalOf(p.GetProperty("value"))));

            using var applied = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/import/apply", UriKind.Relative),
                new
                {
                    previewToken = preview.GetProperty("previewToken").GetString(),
                    overwriteRows = cleared
                        ? new[]
                        {
                            new
                            {
                                tableCode = aside.GetProperty("tableCode").GetString(), rowKey = s.RowKey, tableInstanceId = instance,
                                columnCode = s.SepColumnCode,
                            },
                        }
                        : null,
                }).ConfigureAwait(true);
            Assert.True(
                applied.StatusCode == HttpStatusCode.OK,
                $"apply: {applied.StatusCode}: {await applied.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");

            await using var after = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal(
                ["new"],
                await after.CellValues.AsNoTracking().Where(c => c.PeriodKeyValue == YearAnchor && c.ColumnDefId == note.Id).Select(c => c.ValueString)
                    .ToListAsync().ConfigureAwait(true));
            Assert.Equal(0, await YearPartCountAsync(s).ConfigureAwait(true));
            if (!cleared)
            {
                Assert.Equal([(YearAnchor, 12m)], await StoredYearAsync(s).ConfigureAwait(true));
            }
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The days of the period and the months of the year are the same for every cell of a request: they are asked for once.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F05")]
    public async Task A_request_with_many_parts_asks_for_its_period_once()
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            await KeepOnceAYearAsync(s, rowMonth: 9).ConfigureAwait(true);
            List<string> columns;
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                var table = await db.ColumnDefs.Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(true);
                columns = await db.ColumnDefs.AsNoTracking()
                        .Where(c => c.TableDefId == table && c.DataType == CellDataType.Decimal && !db.FormulaDefs.Any(f => f.ColumnDefId == c.Id))
                        .OrderBy(c => c.Id).Select(c => c.Code).ToListAsync().ConfigureAwait(true);
            }

            Assert.True(columns.Count > 5, "precondition: a row with many numbers");
            using var plain = BootWithoutSetting();
            var calls = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var app = plain.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            {
                var registered = services.Last(d => d.ServiceType == typeof(IPeriodStore));
                services.Remove(registered);
                services.AddScoped(sp => CountedPeriods.Wrap(
                    (IPeriodStore)(registered.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, registered.ImplementationType!)),
                    calls,
                    sp.GetRequiredService<IHttpContextAccessor>()));
            }));
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await ChangePermitInSeptemberAsync(client, s).ConfigureAwait(true);

            // The first request fills the caches of the application.
            _ = await CallsOfAsync(columns[..1]).ConfigureAwait(true);
            var one = await CallsOfAsync(columns[1..2]).ConfigureAwait(true);
            var many = await CallsOfAsync(columns[2..]).ConfigureAwait(true);

            Assert.Equal(one, many);

            // The second part is left out: no total, so no cell is written and only the request itself is counted.
            async Task<string> CallsOfAsync(List<string> divided)
            {
                var row = await SliceRowAsync(plain, client, s, s.SeptemberInstanceId).ConfigureAwait(true);
                calls.Clear();
                using var split = await client.PutAsJsonAsync(
                    new Uri($"{Base(s.DocumentId)}/splits", UriKind.Relative),
                    new
                    {
                        periodKey = YearSeptember,
                        items = divided.Select(column => new
                        {
                            tableInstanceId = s.SeptemberInstanceId,
                            rowKey = s.RowKey,
                            columnCode = column,
                            baseVersion = row.GetProperty("rowVersion").GetString(),
                            parts = new decimal?[] { 5m, null },
                            expectedParts = new decimal?[] { null, null },
                        }),
                    }).ConfigureAwait(true);
                Assert.True(
                    split.StatusCode == HttpStatusCode.OK,
                    $"{split.StatusCode}: {await split.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{plain.ErrorsText}");
                return string.Join('\n', calls.GroupBy(c => c).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}"));
            }
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The questions about periods that the division of a number asks, by name. <c>DispatchProxy</c> derives a class from this one, so it is public.</summary>
    public class CountedPeriods : DispatchProxy
    {
        private static readonly string[] Counted =
            [nameof(IPeriodStore.FindPeriodBoundsAsync), nameof(IPeriodStore.FindPeriodStatesAsync), nameof(IPeriodStore.FindPeriodKindAsync)];

        private IPeriodStore _inner = null!;
        private System.Collections.Concurrent.ConcurrentQueue<string> _calls = null!;
        private IHttpContextAccessor _request = null!;

        internal static IPeriodStore Wrap(
            IPeriodStore inner, System.Collections.Concurrent.ConcurrentQueue<string> calls, IHttpContextAccessor request)
        {
            var proxy = Create<IPeriodStore, CountedPeriods>();
            var self = (CountedPeriods)(object)proxy;
            (self._inner, self._calls, self._request) = (inner, calls, request);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);

            // The jobs in the background of the application ask too, whenever they get to it.
            if (Counted.Contains(targetMethod.Name)
                && _request.HttpContext?.Request is { Method: "PUT" } request
                && request.Path.Value?.EndsWith("/splits", StringComparison.Ordinal) == true)
            {
                _calls.Enqueue(targetMethod.Name);
            }

            return targetMethod.Invoke(_inner, args);
        }
    }

    /// <summary>September divides the number: 5.5 and 7.25.</summary>
    private static Task<HttpResponseMessage> DivideSeptemberAsync(HttpClient client, YearScenario s, JsonElement row)
        => client.PutAsJsonAsync(
            new Uri($"{Base(s.DocumentId)}/splits", UriKind.Relative),
            new
            {
                periodKey = YearSeptember,
                items = new[]
                {
                    new
                    {
                        tableInstanceId = s.SeptemberInstanceId,
                        rowKey = s.RowKey,
                        columnCode = s.SepColumnCode,
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        parts = new decimal?[] { 5.5m, 7.25m },
                        expectedParts = new decimal?[] { null, null },
                        expected = SeenCell.Of(row, s.SepColumnCode),
                    },
                },
            });

    /// <summary>What the report says about the typed number: permit, part, number.</summary>
    private async Task<List<string>> NumbersByPermitAsync(YearScenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.Database.SqlQuery<string>($"""
                SELECT TOP (10) CONCAT(PermitId, N'|', PartNo, N'|', FORMAT(ValueNumeric, N'0.##', N'en-US')) AS [Value]
                  FROM rpt.v_DocumentNumbersByPermit WHERE DocumentId = {s.DocumentId} AND ColumnCode = {s.SepColumnCode} ORDER BY PartNo
                """).ToListAsync().ConfigureAwait(false);
    }

    /// <summary>The permit in the cell of the row, valid until the change.</summary>
    private async Task<long> FirstPermitAsync(YearScenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var registry = await db.RegistryEntries.Where(e => e.Id == s.PermitBId).Select(e => e.RegistryDefId).SingleAsync().ConfigureAwait(false);
        return await db.RegistryEntries.Where(e => e.RegistryDefId == registry && e.Id != s.PermitBId).Select(e => e.Id).SingleAsync().ConfigureAwait(false);
    }

    private static Task<HttpResponseMessage> TypeAsync(
        HttpClient client, YearScenario s, JsonElement row, long instanceId, int periodKey, string? value, decimal?[]? seenParts)
        => client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = instanceId,
                periodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKey,
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        cells = new[]
                        {
                            new { columnCode = s.SepColumnCode, value = (object?)value, expected = SeenCell.Of(row, s.SepColumnCode), expectedParts = seenParts },
                        },
                    },
                },
            });

    /// <summary>The table of the scenario has no months in its columns: M9 holds 12 and M10 the double of it, both kept in January.</summary>
    private async Task KeepOnceAYearAsync(YearScenario s, int? rowMonth)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tableDefId = await db.ColumnDefs.Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var calculated = await db.ColumnDefs.Where(c => c.TableDefId == tableDefId && c.MonthNumber == 10).Select(c => c.Id)
            .SingleAsync().ConfigureAwait(false);
        var row = await db.TableRows.Where(r => r.PeriodKeyValue == YearAnchor && r.TableInstanceId == s.AnchorInstanceId).Select(r => r.Id)
            .SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TableDef SET LayoutKind = {(int)TableLayoutKind.PerPeriodInstance} WHERE Id = {tableDefId}").ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.ColumnDef SET IsMonthColumn = 0, MonthNumber = NULL WHERE TableDefId = {tableDefId}").ConfigureAwait(false);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.RowDef SET MonthNumber = {rowMonth} WHERE TableDefId = {tableDefId} AND RowKey = {s.RowKey}").ConfigureAwait(false));
        var formula = new FormulaDef(tableDefId, FormulaScope.Column, $"[{s.SepColumnCode}] * 2", ExpressionDialect.Template);
        formula.AssignColumn(calculated);
        db.FormulaDefs.Add(formula);
        db.CellValues.AddRange(
            new CellValue(new CellAddress(new PeriodKey(YearAnchor), row, s.SepColumnId), tableDefId, new CellValueData { ValueNumeric = 12m }),
            new CellValue(
                new CellAddress(new PeriodKey(YearAnchor), row, calculated), tableDefId,
                new CellValueData { ValueNumeric = 24m, IsCalculated = true }));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The application without the setting that keeps month columns once a year in every version.</summary>
    private EcrApiFactory BootWithoutSetting()
    {
        Environment.SetEnvironmentVariable(RoutingFlag, "false");
        try
        {
            return new EcrApiFactory(sql);
        }
        finally
        {
            Environment.SetEnvironmentVariable(RoutingFlag, null);
        }
    }

    /// <summary>The row has permit B from a day.</summary>
    private Task ChangePermitInSeptemberAsync(HttpClient client, YearScenario s) => ChangePermitAsync(client, s, "2099-09-15");

    private async Task ChangePermitAsync(HttpClient client, YearScenario s, string from)
    {
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            Assert.Equal(1, await db.RegistryEntries.Where(e => e.Id == s.PermitBId)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.ValidFrom, (DateOnly?)new DateOnly(2099, 1, 1))).ConfigureAwait(false));
        }

        using var add = await client.PostAsJsonAsync(
            new Uri($"{Base(s.DocumentId)}/rows", UriKind.Relative),
            new
            {
                tableInstanceId = s.AnchorInstanceId,
                rowKey = s.RowKey,
                columnCode = s.PermitColumnCode,
                registryEntryId = s.PermitBId,
                validFrom = from,
            }).ConfigureAwait(false);
        Assert.True(add.StatusCode == HttpStatusCode.OK, $"add: {add.StatusCode}: {await add.Content.ReadAsStringAsync().ConfigureAwait(false)}");
    }
}
