using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Edits of a consumer document while the cascade of its source writes the same table instance.</summary>
public sealed partial class SourceDocumentDependentsAcceptanceTests
{
    private const string OwnFormulaColumn = "OWN";

    /// <summary>
    /// Three rounds: the source is edited and, until its new number has arrived in the consumer, a person keeps editing the consumer. So the
    /// edit (PATCH), the formulas after it and the recalculation from the source write one table instance at the same time. Every
    /// request succeeds, no command loses a deadlock (not even one that is repeated), and both formulas end with the last numbers.
    /// </summary>
    /// <remarks>
    /// The lock order itself is proven in <c>CellWriteLockOrderTests</c>, with a mutation; here it is the real paths with their locks
    /// around the write: sheet, period, rows, cells, and last the instance row that a calculated write updates.
    /// With 20 rounds it was green 5 times out of 5 (CI run 51356458001, one busy process per core).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task Edits_formulas_and_the_cascade_of_the_source_write_one_instance_without_a_deadlock()
    {
        const int rounds = 3; // about 12 s each: the recalculation of a consumer waits for further changes of its source
        var s = await ArrangeAsync(consumerInput: true).ConfigureAwait(true);
        var (rowKey, inputCode) = await InputCellAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var watch = new SqlDeadlockWatch("UPDATE doc.TableInstance SET ModifiedAt");

        var entered = 0;
        for (var round = 1; round <= rounds; round++)
        {
            var number = round / 100m;
            var cascade = Task.Run(async () =>
            {
                await PatchAsync(app, client, s, number).ConfigureAwait(false);
                await ExpectConsumerAsync(app, s, number).ConfigureAwait(false);
            });
            do
            {
                await EnterAsync(app, client, s, rowKey, inputCode, ++entered).ConfigureAwait(true);
                await Task.Delay(50).ConfigureAwait(true);
            }
            while (!cascade.IsCompleted);

            await cascade.ConfigureAwait(true);
        }

        await ExpectOwnFormulaAsync(app, s, entered * 2m).ConfigureAwait(true);
        await ExpectConsumerAsync(app, s, rounds / 100m).ConfigureAwait(true);

        Assert.Empty(watch.Victims);

        // Every cascade changed a calculated number, so at least that many instance updates were seen.
        Assert.True(watch.Seen >= rounds, $"{watch.Seen} updates of a table instance in {rounds} rounds, {entered} edits.");
    }

    /// <summary>Row key and code of the consumer's input cell (the second column).</summary>
    private static async Task<(string RowKey, string ColumnCode)> InputCellAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var rowKey = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == PeriodKeyValue && r.Id == s.Consumer.RowIds[0])
            .Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        var inputId = s.Consumer.ColumnDefIds[1];
        return (rowKey, await db.ColumnDefs.AsNoTracking().Where(c => c.Id == inputId).Select(c => c.Code).SingleAsync().ConfigureAwait(false));
    }

    /// <summary>A person enters a number in the consumer: the version of the row, then the edit; both must succeed.</summary>
    private static async Task EnterAsync(EcrApiFactory app, HttpClient client, Scenario s, string rowKey, string inputCode, int value)
    {
        var table = await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Consumer.DocumentId}/tables/{s.Consumer.TableInstanceId}", UriKind.Relative)))
            .ConfigureAwait(false);
        using var parsed = JsonDocument.Parse(table);
        var version = parsed.RootElement.GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == rowKey)
            .GetProperty("rowVersion").GetString();

        await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PatchAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Consumer.DocumentId}/cells", UriKind.Relative),
                    new
                    {
                        tableInstanceId = s.Consumer.TableInstanceId,
                        periodKey = PeriodKeyValue,
                        origin = "UserEdit",
                        rows = new[]
                        {
                            new
                            {
                                rowKey,
                                baseVersion = version,
                                cells = new[] { new { columnCode = inputCode, value = value.ToString(CultureInfo.InvariantCulture) } },
                            },
                        },
                    }))
            .ConfigureAwait(false);
    }

    /// <summary>The consumer's own formula column: twice the number in the second column.</summary>
    private static async Task AddOwnFormulaAsync(EcrDbContext db, TestDocument consumer)
    {
        var inputId = consumer.ColumnDefIds[1];
        var input = await db.ColumnDefs.Where(c => c.Id == inputId).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        var column = new ColumnDef(consumer.TableDefId, EcrCode.Create(OwnFormulaColumn), Name(OwnFormulaColumn), 11, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        db.DocumentSheets.Add(new DocumentSheet(consumer.DocumentId, consumer.SheetDefId));
        await db.SaveChangesAsync().ConfigureAwait(false);
        var formula = new FormulaDef(consumer.TableDefId, FormulaScope.Column, $"[{input}] * 2", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
    }

    private static async Task ExpectOwnFormulaAsync(EcrApiFactory app, Scenario s, decimal expected)
    {
        var until = DateTime.UtcNow + Deadline;
        decimal? seen = null;
        while (DateTime.UtcNow < until)
        {
            await using (var db = s.Builder.CreateContext())
            {
                seen = await (
                        from c in db.CellValues.AsNoTracking()
                        join d in db.ColumnDefs.AsNoTracking() on c.ColumnDefId equals d.Id
                        where c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == s.Consumer.RowIds[0]
                              && d.TableDefId == s.Consumer.TableDefId && d.Code == OwnFormulaColumn
                        select c.ValueNumeric)
                    .FirstOrDefaultAsync().ConfigureAwait(false);
            }

            if (seen == expected)
            {
                return;
            }

            await Task.Delay(250).ConfigureAwait(false);
        }

        Assert.Fail($"Own formula: expected {expected}, is {seen?.ToString(CultureInfo.InvariantCulture) ?? "null"}.\n{app.ErrorsText}");
    }
}
