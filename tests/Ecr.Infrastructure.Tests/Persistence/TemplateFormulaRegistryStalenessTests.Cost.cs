using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>What the marks of template formulas cost when thousands of formulas read registries.</summary>
/// <remarks>
/// Mutation proof: remove the index <c>IX_FormulaDef_Table</c> - every reader reads the texts of the formulas, red.
/// </remarks>
public sealed partial class TemplateFormulaRegistryStalenessTests
{
    private const int ManyFormulas = 4_000;

    /// <summary>The map of a month, the list and the card ask which table a formula belongs to, never for its text.</summary>
    [Fact]
    public async Task Marks_do_not_read_the_texts_of_the_formulas()
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await AddManyFormulasAsync(document, registry);
        await EditAsync(registry);
        var period = document.PeriodKey.Value;
        await using var db = _builder.CreateContext();

        // 4,000 texts of 1,000 characters are at least 1,000 pages; the index of all formulas of the test database is a fraction of it.
        Assert.InRange(await PagesAsync(StaleResultsByIdsQuery.PeriodDocuments(db, period)), 1, 400);
        Assert.InRange(await PagesAsync(StaleResultsByIdsQuery.Documents(db, period, [document.DocumentId])), 1, 400);
        Assert.InRange(await PagesAsync(StaleResultsQuery.Documents(db, period)), 1, 400);
    }

    /// <summary>Pages of <c>cfg.FormulaDef</c> the query reads. The messages of <c>STATISTICS IO</c> come only without a reader.</summary>
    private async Task<int> PagesAsync(IQueryable<StaleDocumentRow> query)
    {
        var messages = new List<string>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The text is the query of the product.
        command.CommandText = "SET LANGUAGE us_english; SET STATISTICS IO ON;\n"
                              + query.ToQueryString().Replace("DECLARE p", "DECLARE @p", StringComparison.Ordinal);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
        Assert.Contains(messages, m => m.Contains("Table 'CalculationRun'", StringComparison.Ordinal));
        return PagesOfFormulas().Matches(string.Join('\n', messages)).Sum(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
    }

    private async Task AddManyFormulasAsync(Ecr.TestKit.TestDocument document, RegistryDef registry)
    {
        await using var db = _builder.CreateContext();
        var expression = $"REGCOUNT('{registry.Code}') + 0" + new string(' ', 1_000);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Dialect, Expression)
            SELECT TOP ({ManyFormulas}) {document.TableDefId}, 0, {document.ColumnDefIds[1]}, 0, {expression}
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            INSERT INTO cfg.RegistryUse (SourceKind, SourceId, RegistryDefId)
            SELECT 0, f.Id, {registry.Id}
              FROM cfg.FormulaDef AS f
             WHERE f.TableDefId = {document.TableDefId}
               AND NOT EXISTS (SELECT 1 FROM cfg.RegistryUse AS u WHERE u.SourceKind = 0 AND u.SourceId = f.Id);
            UPDATE STATISTICS cfg.FormulaDef;
            UPDATE STATISTICS cfg.RegistryUse;
            """);
    }

    [GeneratedRegex(@"Table 'FormulaDef'\. Scan count \d+, logical reads (\d+)")]
    private static partial Regex PagesOfFormulas();
}
