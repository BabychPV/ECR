// tests/Ecr.Api.Tests/CellSourceYearNumberApiTests.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Ecr.Api.Tests.PiRawDataStand;

namespace Ecr.Api.Tests;

/// <summary>
/// "Where does the number come from" over HTTP for a column all months share, in a table kept once a year. The number was put into January from the copy of
/// May when the table began to be kept so, and only May has an entry. The panel opened in January names who wrote it.
/// </summary>
/// <remarks>Mutation: give the store only the opened month and the one that keeps the number.</remarks>
[Collection("SqlServer")]
public sealed class CellSourceYearNumberApiTests(SqlServerFixture sql)
{
    /// <param name="keptOnce">The table is kept once a year; otherwise each month has a number of its own and May says nothing about January.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F232")]
    public async Task The_panel_opened_in_January_names_the_source_that_wrote_the_number_in_May(bool keptOnce)
    {
        const int may = 202605;
        var s = await ArrangeAsync(sql, columnCount: 3, monthColumns: 1, mappedColumn: 1);
        var copy = await new TestDocumentBuilder(sql.ConnectionString).AddPeriodInstanceAsync(s.Doc, new PeriodKey(may));
        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options))
        {
            await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns));
            var user = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            db.CellValues.Add(new CellValue(
                new CellAddress(s.Doc.PeriodKey, s.Doc.RowIds[0], s.MappedColumnId), s.Doc.TableDefId, new CellValueData { ValueNumeric = 7m }));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc)}, {may}, {s.Doc.DocumentId}, {copy.RowIds[0]}, {s.RowKey}, {s.MappedColumnId},
                        NULL, N'7', {user}, N'Integration', 0, 0)
                """);
        }

        using var app = new EcrApiFactory(sql) { Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = keptOnce ? "true" : "false" } };
        using var client = await SignInAsync(app, await UserAsync(sql, ["Document.View"], [s.Doc.ProjectId]));
        using var response = await client.GetAsync(new Uri(s.CellSourceUrl(), UriKind.Relative));
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");
        using var json = JsonDocument.Parse(body);
        var fold = json.RootElement.GetProperty("sources")[0].GetProperty("fold");
        Assert.Equal(keptOnce ? "Integration" : null, fold.GetProperty("storedOrigin").GetString());
        Assert.Equal(keptOnce ? "7" : null, fold.GetProperty("storedValue").GetString());
    }

    /// <summary>
    /// A copy of a sheet is never kept once a year: each month of it has a number of its own. The panel opened in March names the person who typed the
    /// number of March, whatever the copy has in January, and for the column of a month as well.
    /// </summary>
    /// <param name="column">The shared column, or the one of January.</param>
    /// <param name="inJanuary">The copy has a number of the source in January too.</param>
    /// <remarks>Mutation: ask for the months of the year, or for the one that would keep the number in the original.</remarks>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F232")]
    public async Task The_panel_of_a_sheet_copy_names_who_typed_its_own_number(int column, bool inJanuary)
    {
        const int march = 202603;
        var s = await ArrangeAsync(sql, columnCount: 3, monthColumns: 1, mappedColumn: column);
        var other = await new TestDocumentBuilder(sql.ConnectionString).AddPeriodInstanceAsync(s.Doc, new PeriodKey(march));
        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options))
        {
            await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns));
            (await db.SheetDefs.SingleAsync(d => d.Id == s.Doc.SheetDefId)).SetCopyable(true);
            db.DocumentSheets.Add(new DocumentSheet(s.Doc.DocumentId, s.Doc.SheetDefId));
            await db.SaveChangesAsync();
            var copy = (await new DocumentSheetCopyStore(db).AddCopyAsync(s.Doc.DocumentId, s.Doc.SheetDefId, CancellationToken.None)).SheetCopyId;
            await db.Database.ExecuteSqlAsync($"UPDATE doc.TableInstance SET SheetCopyId = {copy} WHERE DocumentId = {s.Doc.DocumentId}");
            if (inJanuary)
            {
                await NumberAsync(db, s, s.Doc.PeriodKey, s.Doc.RowIds[0], 4m, "Integration");
            }

            await NumberAsync(db, s, new PeriodKey(march), other.RowIds[0], 9m, "UserEdit");
        }

        var (origin, value) = await StoredAsync(s, other.TableInstanceId);

        Assert.Equal(("UserEdit", "9"), (origin, value));
    }

    /// <summary>
    /// The panel opened in the last month of the year. A calculated column has a number in each month, so January says nothing about May; a shared one has
    /// the number of the year, and January, which keeps it, names its source.
    /// </summary>
    /// <remarks>Mutation: ask the last month of the year whether it has the same keeper; it is the opened one, and the answer is always yes.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F232")]
    public async Task The_panel_opened_in_the_last_month_takes_only_the_number_of_the_year_from_another_one(bool calculated)
    {
        const int may = 202605;
        var s = await ArrangeAsync(sql, columnCount: 3, monthColumns: 1, mappedColumn: 1);
        var last = await new TestDocumentBuilder(sql.ConnectionString).AddPeriodInstanceAsync(s.Doc, new PeriodKey(may));
        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options))
        {
            await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns));
            if (calculated)
            {
                await db.ColumnDefs.Where(c => c.Id == s.MappedColumnId)
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.DataType, CellDataType.Calculated));
            }

            await NumberAsync(db, s, s.Doc.PeriodKey, s.Doc.RowIds[0], 7m, "Integration");
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(may), last.RowIds[0], s.MappedColumnId), s.Doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
            await db.SaveChangesAsync();
        }

        var (origin, value) = await StoredAsync(s, last.TableInstanceId);

        Assert.Equal(calculated ? "" : "Integration", origin ?? "");
        Assert.Equal(calculated ? "" : "7", value ?? "");
    }

    /// <summary>A number in the mapped cell of the month, with its entry in the journal.</summary>
    private static async Task NumberAsync(EcrDbContext db, Stand s, PeriodKey month, long row, decimal number, string origin)
    {
        var user = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        db.CellValues.Add(new CellValue(new CellAddress(month, row, s.MappedColumnId), s.Doc.TableDefId, new CellValueData { ValueNumeric = number }));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({new DateTime(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc)}, {month.Value}, {s.Doc.DocumentId}, {row}, {s.RowKey}, {s.MappedColumnId},
                    NULL, {number.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {user}, {origin}, 0, 0)
            """);
    }

    /// <summary>What the panel says about the number in the cell, opened in this instance, where such tables are kept once a year.</summary>
    private async Task<(string? Origin, string? Value)> StoredAsync(Stand s, long instanceId)
    {
        using var app = new EcrApiFactory(sql) { Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = "true" } };
        using var client = await SignInAsync(app, await UserAsync(sql, ["Document.View"], [s.Doc.ProjectId]));
        using var response = await client.GetAsync(new Uri(s.CellSourceUrl(instanceId: instanceId), UriKind.Relative));
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");
        using var json = JsonDocument.Parse(body);
        var fold = json.RootElement.GetProperty("sources")[0].GetProperty("fold");
        return (fold.GetProperty("storedOrigin").GetString(), fold.GetProperty("storedValue").GetString());
    }
}
