// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.SourceParts.cs
using System.Net.Http.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>
    /// A source has not seen the parts of a cell. It takes them away with the number it empties; where the cell was empty already, the parts are the unfinished
    /// work of a person and stay, whether another cell of the row changes or not.
    /// </summary>
    /// <param name="held">What the cell holds beside the part that a person has entered.</param>
    /// <param name="another">Another cell of the row is written with it.</param>
    /// <param name="asBlank">The source writes an explicit blank; otherwise it clears the cell.</param>
    /// <param name="stay">Whether the parts stay.</param>
    /// <remarks>Mutation: give all deletes of the row to <c>ClearPartsOfClearedCellsAsync</c> - the parts are gone when another cell changes.</remarks>
    [Theory]
    [InlineData("nothing", false, false, true)]
    [InlineData("nothing", true, false, true)]
    [InlineData("nothing", true, true, true)]
    [InlineData("blank", true, false, true)]
    [InlineData("blank", true, true, true)]
    [InlineData("number", false, false, false)]
    [InlineData("number", true, false, false)]
    [InlineData("number", true, true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b24-cell-noop")]
    public async Task A_source_takes_the_parts_only_of_a_number_it_empties(string held, bool another, bool asBlank, bool stay)
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using var added = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync().ConfigureAwait(true));
        using var split = await SplitAsync(client, s, null, 7m).ConfigureAwait(true);
        Assert.True(split.IsSuccessStatusCode, await split.Content.ReadAsStringAsync().ConfigureAwait(true));
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var period = s.Document!.PeriodKey.Value;
        if (held != "number")
        {
            await db.CellValues.Where(c => c.PeriodKeyValue == period && c.TableRowId == s.RowId && c.ColumnDefId == s.DataColumnId)
                .ExecuteDeleteAsync().ConfigureAwait(true);
        }

        if (held == "blank")
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(s.Document.PeriodKey, s.RowId, s.DataColumnId), s.Document.TableDefId, new CellValueData { IsEmpty = true }));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var textId = s.Document.ColumnDefIds[0];
        var text = await db.ColumnDefs.Where(c => c.Id == textId).Select(c => c.Code).SingleAsync().ConfigureAwait(true);
        List<PatchCell> cells = [new(s.DataColumnCode, null, IsEmpty: asBlank)];
        if (another)
        {
            cells.Add(new PatchCell(text, "from the source"));
        }

        await using var scope = app.Services.CreateAsyncScope();
        using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(true);
        var outcome = Assert.Single(await scope.ServiceProvider.GetRequiredService<PatchCellsHandler>().HandleManyAsync(
            [
                new PatchCellsRequest(
                    s.TableInstanceId, period, CellChangeOrigins.Integration, [new PatchRow(s.RowKey, await RowVersionAsync(s).ConfigureAwait(true), cells)]),
            ],
            CancellationToken.None).ConfigureAwait(true));

        Assert.True(outcome.Refusal is null, outcome.Refusal?.ToString());
        Assert.Null(await CellAsync(s).ConfigureAwait(true));
        Assert.Equal(stay ? Entered(null, 7m) : [], await StoredPartsAsync(s).ConfigureAwait(true));
    }

    /// <summary>The same rule for a cell that is kept in another month: the source writes from January, the number and its row are of September.</summary>
    /// <param name="held">What the cell of September holds beside the part that a person has entered.</param>
    /// <param name="another">A cell of October is written with it.</param>
    /// <param name="stay">Whether the parts stay.</param>
    /// <remarks>Mutation: give the source all clearings of the request, or look for the held number in the opened month - red.</remarks>
    [Theory]
    [InlineData("nothing", false, true)]
    [InlineData("nothing", true, true)]
    [InlineData("blank", true, true)]
    [InlineData("number", false, false)]
    [InlineData("number", true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "coord-b25-other-month-noop")]
    public async Task A_source_takes_the_parts_of_another_month_only_with_a_number_it_empties(string held, bool another, bool stay)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var september = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == YearSeptember && r.TableInstanceId == s.SeptemberInstanceId)
                .Select(r => new { r.Id }).SingleAsync().ConfigureAwait(true);
            var table = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(true);
            var october = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == table && c.MonthNumber == 10).Select(c => c.Code).SingleAsync().ConfigureAwait(true);
            var address = new CellAddress(new PeriodKey(YearSeptember), september.Id, s.SepColumnId);
            db.CellValues.Add(new CellValue(address, table, new CellValueData { ValueNumeric = 12m }));
            await db.SaveChangesAsync().ConfigureAwait(true);
            await EnterOnePartAsync(app, client, s).ConfigureAwait(true);
            Assert.Equal(2, await PartsAsync().ConfigureAwait(true));
            if (held != "number")
            {
                await db.CellValues.Where(c => c.PeriodKeyValue == YearSeptember && c.TableRowId == september.Id && c.ColumnDefId == s.SepColumnId)
                    .ExecuteDeleteAsync().ConfigureAwait(true);
                db.ChangeTracker.Clear();
            }

            if (held == "blank")
            {
                db.CellValues.Add(new CellValue(address, table, new CellValueData { IsEmpty = true }));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            var version = (await SliceRowAsync(app, client, s, s.AnchorInstanceId).ConfigureAwait(true)).GetProperty("rowVersion").GetString()!;
            List<PatchCell> cells = [new(s.SepColumnCode, null)];
            if (another)
            {
                cells.Add(new PatchCell(october, 3m));
            }

            await using var scope = app.Services.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(true);
            var outcome = Assert.Single(await scope.ServiceProvider.GetRequiredService<PatchCellsHandler>().HandleManyAsync(
                [new PatchCellsRequest(s.AnchorInstanceId, YearAnchor, CellChangeOrigins.Integration, [new PatchRow(s.RowKey, version, cells)])],
                CancellationToken.None).ConfigureAwait(true));

            Assert.True(outcome.Refusal is null, outcome.Refusal?.ToString());
            Assert.Empty(await StoredYearAsync(s).ConfigureAwait(true));
            Assert.Equal(stay ? 2 : 0, await PartsAsync().ConfigureAwait(true));

            Task<int> PartsAsync()
                => db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM doc.CellPermitPart WHERE DocumentId = {s.DocumentId}").SingleAsync();
        }
        finally
        {
            await using var reset = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await YearLayoutCleanup.ResetAsync(reset, [s.TemplateVersionId]).ConfigureAwait(true);
        }
    }

    /// <summary>The second permit from 15 September and one of the two parts of the number of September.</summary>
    private static async Task EnterOnePartAsync(EcrApiFactory app, HttpClient client, YearScenario s)
    {
        using var added = await client.PostAsJsonAsync(new Uri($"{Base(s.DocumentId)}/rows", UriKind.Relative), new
        {
            tableInstanceId = s.AnchorInstanceId,
            rowKey = s.RowKey,
            columnCode = s.PermitColumnCode,
            registryEntryId = s.PermitBId,
            validFrom = "2099-09-15",
        }).ConfigureAwait(false);
        Assert.True(added.IsSuccessStatusCode, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
        var row = await SliceRowAsync(app, client, s, s.AnchorInstanceId).ConfigureAwait(false);
        using var split = await client.PutAsJsonAsync(new Uri($"{Base(s.DocumentId)}/splits", UriKind.Relative), new
        {
            periodKey = YearAnchor,
            items = new[]
            {
                new
                {
                    tableInstanceId = s.AnchorInstanceId,
                    rowKey = s.RowKey,
                    columnCode = s.SepColumnCode,
                    baseVersion = row.GetProperty("rowVersion").GetString(),
                    parts = new decimal?[] { null, 7m },
                    expectedParts = new decimal?[] { null, null },
                    expected = SeenCell.Of(row, s.SepColumnCode),
                },
            },
        }).ConfigureAwait(false);
        Assert.True(split.IsSuccessStatusCode, $"{await split.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }
}
