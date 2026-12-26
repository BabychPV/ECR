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
}
