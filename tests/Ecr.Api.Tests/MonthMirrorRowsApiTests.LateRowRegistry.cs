// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.LateRowRegistry.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>
    /// A row added after the approval of January gets a number of the year from a formula that reads a registry, and the registry changes.
    /// The number is kept in January and the page of the year shows it, so the late row has to count for the mark
    /// (<c>StaleFormulaRegistries.EditOnly</c>): it is the only cell with a calculated number here, and without it nobody is told.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task A_registry_change_is_shown_for_the_number_of_a_row_added_after_the_approval_of_january()
    {
        const string Formula = "YF";
        var registryId = 0;
        await OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                await ExpectAsync(app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4"))).ConfigureAwait(true);

                // The only calculated cell of the column: the row that was approved has no input.
                var expected = (Period: Jan, Row: "LATER", Value: (decimal?)8m);
                var numbers = await CalculatedAsync(s, Formula).ConfigureAwait(true);
                for (var i = 0; i < 300 && !numbers.Contains(expected); i++)
                {
                    await Task.Delay(200).ConfigureAwait(true);
                    numbers = await CalculatedAsync(s, Formula).ConfigureAwait(true);
                }

                Assert.True(numbers is [var only] && only == expected, $"{string.Join("; ", numbers)}\n{app.ErrorsText}");
                Assert.Contains("LATER", await page.KeysAsync(client).ConfigureAwait(true));

                await using (var db = s.Builder.CreateContext())
                {
                    (await db.RegistryDefs.SingleAsync(r => r.Id == registryId).ConfigureAwait(true)).BumpDataRevision();
                    await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None).ConfigureAwait(true);
                    await new RegistryMonthMarkIntentHandler(db, new SystemClock()).DispatchAsync(
                            JsonSerializer.Serialize(new RecalcIntents.RegistryMonthMarkPayload(registryId), JsonSerializerOptions.Web),
                            CancellationToken.None)
                        .ConfigureAwait(true);
                }

                var status = await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}/calc-status?periodKey={Jan}").ConfigureAwait(true);
                var marked = JsonDocument.Parse(status).RootElement.GetProperty("staleMonths").EnumerateArray()
                    .Select(m => m.GetProperty("periodKey").GetInt32());
                Assert.True(marked.SequenceEqual([Jan]), status);
            },
            beforeStart: async s => registryId = await AddYearFormulaAsync(s, Formula).ConfigureAwait(false)).ConfigureAwait(true);
    }

    /// <summary>A column of the year with [PLAIN] * 2 and a factor that reads a registry and is always 1.</summary>
    /// <returns>Id of the registry.</returns>
    private static async Task<int> AddYearFormulaAsync(Scenario s, string code)
    {
        static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

        await using var db = s.Builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"LR{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        var column = new ColumnDef(s.Doc.TableDefId, EcrCode.Create(code), Name(code), 90, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var formula = new FormulaDef(
            s.Doc.TableDefId, FormulaScope.Column,
            $"[{s.ColumnCodes["PLAIN"]}] * 2 * IFERROR(REGCOUNT('{registry.Code}', 1 = 1) * 0 + 1, 1)", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds["PLAIN"], filterJson: null, periodOffset: null, sortOrder: 0));
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return registry.Id;
    }

    /// <summary>The calculated cells of a column in all months of the document, the empty ones too: the rule counts them all.</summary>
    private static async Task<List<(int Period, string Row, decimal? Value)>> CalculatedAsync(Scenario s, string code)
    {
        await using var db = s.Builder.CreateContext();
        var found = await (
                from cell in db.CellValues.AsNoTracking()
                join column in db.ColumnDefs.AsNoTracking() on cell.ColumnDefId equals column.Id
                join row in db.TableRows.AsNoTracking()
                    on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = row.PeriodKeyValue, R = row.Id }
                where column.TableDefId == s.Doc.TableDefId && column.Code == code && cell.IsCalculated
                select new { cell.PeriodKeyValue, row.RowKeyValue, cell.ValueNumeric })
            .ToListAsync().ConfigureAwait(false);
        return [.. found.Select(f => (f.PeriodKeyValue, f.RowKeyValue, f.ValueNumeric))];
    }
}
