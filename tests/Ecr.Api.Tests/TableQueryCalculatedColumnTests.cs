using System.Globalization;
using Ecr.Application.Documents.TableQuery;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 4: the number of a <c>Calculated</c> column comes from the methodology binding whose predicate
/// (<c>CalculationBinding.MatchJson</c>) matches OTHER columns of the row. A server query on that column alone must still
/// see the number the page shows - also for a reader who may not see the predicate column: the page evaluates the
/// predicate before masking, and the masked column itself stays unavailable. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryCalculatedColumnTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private const int Rows = 6;
    private const string Output = "OUT_TQC";
    private static readonly DateTime Now = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
    private readonly SqlServerFixture sql = database.Sql;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Predicate_bound_number_takes_part_as_the_page_shows_it(bool predicateColumnDenied)
    {
        var (doc, calculated) = await ArrangeAsync().ConfigureAwait(true);
        var (user, denied) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, predicateColumnDenied).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (columns, rows) = await TableQueryApiTests.ClientViewAsync(client, table).ConfigureAwait(true);

        // Control: the page shows the number exactly in the rows whose predicate column matches.
        Assert.Equal(Rows / 2, rows.Count(r => r.Cells.ContainsKey(calculated)));
        Assert.DoesNotContain(columns, c => c.Code == denied.Trim('"'));
        Assert.Equal(predicateColumnDenied ? 4 : 5, columns.Count);

        foreach (var query in new[]
                 {
                     new TableViewQuery([new QueryFilter(calculated, "notEmpty")], [new QuerySort(calculated, "desc")]),
                     new TableViewQuery([new QueryFilter(calculated, "ge", "102")], []),
                     new TableViewQuery([], [new QuerySort(calculated, "asc")]),
                 })
        {
            var expected = TableQueryEngine.Apply(columns, rows, query, "en");
            var actual = await TableQueryApiTests.QueryAsync(client, table, query).ConfigureAwait(true);
            Assert.Equal(expected.Order, actual.RowKeys);
            Assert.Equal(expected.Matched, actual.Matched);
        }

        using var distinct = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{calculated}/distinct").ConfigureAwait(true);
        Assert.Equal(
            TableQueryEngine.Distinct(rows, columns.Single(c => c.Code == calculated)).Select(d => (d.Value, d.Count)),
            distinct.RootElement.GetProperty("values").EnumerateArray()
                .Select(v => (v.GetProperty("value").GetString()!, v.GetProperty("count").GetInt32())));
    }

    /// <summary>
    /// Six rows; the third column (text) holds A in every other row; a Calculated column bound with the predicate «third
    /// column is A»; the current run has the number 100 + i for EVERY row, so without the predicate all six would show.
    /// </summary>
    private async Task<(TestDocument Doc, string Calculated)> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 4, rowCount: Rows).ConfigureAwait(false);
        var predicateColumn = doc.ColumnDefIds[2]; // the one TableRowsPagingApiTests.ReaderAsync denies
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.ColumnDef SET DataType = {(int)CellDataType.String} WHERE Id = {predicateColumn}").ConfigureAwait(false);
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Table query predicate" });
        var methodology = new Methodology(EcrCode.Create($"TQC{tag}"), name);
        db.Methodologies.Add(methodology);
        var column = new ColumnDef(doc.TableDefId, EcrCode.Create($"CALC_{tag}"), name, 50, CellDataType.Calculated);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        db.CalculationBindings.Add(new CalculationBinding(
            doc.TableDefId, column.Id, methodology.Id, Output,
            $$"""{"{{predicateColumn.ToString(CultureInfo.InvariantCulture)}}":"A"}"""));
        var run = new CalculationRun(doc.ProjectId, 202601, triggeredByUserId: null, Now, doc.DocumentId);
        run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        for (var i = 0; i < Rows; i++)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(doc.PeriodKey, doc.RowIds[i], predicateColumn), doc.TableDefId,
                new CellValueData { ValueString = i % 2 == 0 ? "A" : "B" }));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id}, r.PeriodKey, {doc.DocumentId},
                   r.RowKey, {Output}, CAST(100 + (r.Ordinal * 5) % 7 AS decimal(34,16)), {unit}, {doc.TableInstanceId}
              FROM doc.TableRow AS r WHERE r.PeriodKey = {doc.PeriodKey.Value} AND r.TableInstanceId = {doc.TableInstanceId}
            """).ConfigureAwait(false);
        return (doc, column.Code);
    }
}
