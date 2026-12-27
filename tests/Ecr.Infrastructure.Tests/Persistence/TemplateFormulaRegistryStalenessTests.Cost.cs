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
    private const string NoName = "{}";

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

    /// <summary>
    /// Who approves an out-of-date sheet is told the registries that changed. The formulas of other templates, 16,000 with two registries each, a quarter of
    /// which changed too, are not looked up one by one, whatever the server takes for the size of the tables.
    /// </summary>
    /// <remarks>
    /// On a copy of the schema with as many, the statement before and after its repair: 198 and 261 pages with the real sizes, 22,483 and 186 with one row in
    /// <c>cfg.RegistryDef</c>, 6,709 and 186 with one row in every table. With the real sizes alone the test proves nothing.
    /// </remarks>
    /// <param name="tables">The tables that the server is told to have one row.</param>
    [Theory]
    [InlineData("")]
    [InlineData("cfg.RegistryDef")]
    [InlineData("cfg.RegistryDef cfg.RegistryUse cfg.FormulaDef cfg.TableDef doc.TableInstance calc.CalculationRun")]
    [Trait("Requirement", "perf-changed-registries-of-a-sheet")]
    public async Task Changed_registries_of_a_sheet_are_named_without_a_read_of_the_formulas_of_other_templates(string tables)
    {
        ArgumentNullException.ThrowIfNull(tables);

        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await EditAsync(registry);
        var others = await _builder.BuildAsync();
        var tag = $"FU{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        await using var db = _builder.CreateContext();
        db.Database.SetCommandTimeout(300);
        await db.Database.OpenConnectionAsync();   // the pages are those of this session
        try
        {
            await AddUsesOfOthersAsync(db, others, tag);
            await SizesAsync(db, tables, "UPDATE STATISTICS {0} WITH ROWCOUNT = 1, PAGECOUNT = 1;");
            var store = new ChangedInputStore(db);
            Task<IReadOnlyList<Ecr.Application.Ports.ChangedRegistry>> AskAsync() => store.RegistriesAsync(
                document.DocumentId, document.PeriodKey.Value, methodologyIds: [], resultTableDefIds: [], [document.TableDefId], CancellationToken.None);

            Assert.Equal([registry.Code], (await AskAsync()).Select(r => r.Code));

            var before = await PagesOfSessionAsync(db);
            await AskAsync();
            var pages = await PagesOfSessionAsync(db) - before;

            // For each registry that changed, also by other tests: the range of its uses. Two pages here, 160 uses.
            var changed = await db.RegistryDefs.CountAsync(r => r.DataChangedAt != null);
            Assert.True(
                pages > 0 && pages <= 1_000 + (5 * changed),
                $"{pages} pages, {changed} registries have changed, taken for one row: {(tables.Length == 0 ? "nothing" : tables)}");
        }
        finally
        {
            // The indexes are rebuilt: the server frees the pages of deleted rows later, and another test counts the pages of all formulas.
            await db.Database.ExecuteSqlAsync($"""
                DELETE u FROM cfg.RegistryUse AS u JOIN cfg.RegistryDef AS r ON r.Id = u.RegistryDefId WHERE r.Code LIKE {tag + "[_]%"};
                DELETE FROM cfg.FormulaDef WHERE TableDefId = {others.TableDefId};
                DELETE FROM cfg.RegistryDef WHERE Code LIKE {tag + "[_]%"};
                ALTER INDEX ALL ON cfg.FormulaDef REBUILD;
                ALTER INDEX ALL ON cfg.RegistryUse REBUILD;
                UPDATE STATISTICS cfg.FormulaDef;
                UPDATE STATISTICS cfg.RegistryUse;
                """);
            await SizesAsync(db, tables, "DBCC UPDATEUSAGE (0, '{0}') WITH COUNT_ROWS, NO_INFOMSGS;");
        }
    }

    /// <summary>One statement for each named table; the plans made before are forgotten.</summary>
    private static async Task SizesAsync(EcrDbContext db, string tables, string statement)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandTimeout = 300;
#pragma warning disable CA2100 // Constants of the test.
        command.CommandText = string.Join(
                                  '\n',
                                  tables.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => statement.Replace("{0}", t, StringComparison.Ordinal)))
                              + "\nALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;";
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    private static Task<long> PagesOfSessionAsync(EcrDbContext db)
        => db.Database.SqlQuery<long>($"SELECT logical_reads AS [Value] FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    private static async Task AddUsesOfOthersAsync(EcrDbContext db, Ecr.TestKit.TestDocument others, string tag)
        => await db.Database.ExecuteSqlAsync($"""
            INSERT INTO cfg.RegistryDef (Code, NameL10n, DataChangedAt)
            SELECT CONCAT({tag}, N'_', n.N), {NoName}, CASE WHEN n.N % 4 = 0 THEN SYSUTCDATETIME() END
              FROM (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 1 AS N FROM sys.all_objects) AS n;
            INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Dialect, Expression)
            SELECT TOP (16000) {others.TableDefId}, 0, {others.ColumnDefIds[1]}, 0, N'1'
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            INSERT INTO cfg.RegistryUse (SourceKind, SourceId, RegistryDefId)
            SELECT 0, f.Id, r.Id
              FROM (SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) AS N FROM cfg.FormulaDef WHERE TableDefId = {others.TableDefId}) AS f
              JOIN (SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) - 1 AS N FROM cfg.RegistryDef WHERE Code LIKE {tag + "[_]%"}) AS r
                ON r.N IN (f.N % 200, (f.N + 7) % 200);
            UPDATE STATISTICS cfg.FormulaDef;
            UPDATE STATISTICS cfg.RegistryUse;
            """);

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
