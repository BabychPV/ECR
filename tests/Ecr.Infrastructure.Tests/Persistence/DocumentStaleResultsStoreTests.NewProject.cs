using System.Globalization;
using System.Xml.Linq;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-registry-use-complete: the branch of template formulas (<c>StaleFormulaRegistries</c>) in a project newer than the statistics.
/// </summary>
/// <remarks>
/// SQL Server has no rows of such a project in its statistics and estimates one, also with <c>RECOMPILE</c>. Then it takes nested loops, and
/// what is written as one read of the month can be repeated for every document. So the statistics are refreshed BEFORE the project is
/// arranged and kept from being refreshed by themselves until the end of the test. The limit is on rows, not on time.
/// </remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    private const int NewProjectDocuments = 200;

    /// <summary>The tables the branch reads; their statistics are fixed for the time of the test.</summary>
    private static readonly string[] FormulaBranchTables =
    [
        "calc.CalculationRun", "calc.CalculationResult", "doc.Document", "doc.TableInstance",
        "cfg.RegistryUse", "cfg.FormulaDef", "cfg.RegistryDef",
    ];

    /// <summary>The readers of the branch: the map of a month, a page of documents, the query of the whole month under the list.</summary>
    [Theory]
    [InlineData("map")]
    [InlineData("page")]
    [InlineData("month")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task Registries_of_formulas_are_read_once_in_a_project_newer_than_the_statistics(string reader)
    {
        const int Period = 202508;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        await StatisticsAsync("WITH FULLSCAN, NORECOMPUTE");
        try
        {
            var documents = await FormulaMonthAsync(builder, db, Period);
            var capture = new TextCapture("cfg.FormulaDef");
            await using var captured = CapturingContext(capture);
            long[] page = [.. documents.Take(100)];
            var rows = reader switch
            {
                "map" => await StaleResultsByIdsQuery.PeriodDocuments(captured, Period).ToListAsync(),
                "page" => await StaleResultsByIdsQuery.Documents(captured, Period, page).ToListAsync(),
                _ => await StaleResultsQuery.Documents(captured, Period).ToListAsync(),
            };
            var expected = reader == "page" ? page : documents;
            Assert.Equal(expected.Order(), rows.Select(r => r.DocumentId).Where(documents.Contains).Distinct().Order());

            // Everything the branch can read once (it is there up to four times in a statement), and a few rows per document. Repeated for
            // every document, the instances of the month alone are documents x documents.
            var once = await db.RegistryUses.CountAsync() + await db.FormulaDefs.CountAsync()
                       + await db.TableInstances.CountAsync(t => t.PeriodKeyValue == Period)
                       + await db.CalculationRuns.CountAsync(r => r.PeriodKey == Period);
            var limit = (4L * once) + (20L * NewProjectDocuments);
            var command = Assert.Single(capture.Commands);
            var read = await FormulaBranchRowsAsync(command with { Text = command.Text + "\nOPTION (RECOMPILE)" });
            Assert.True(read.Values.All(r => r <= limit), $"limit {limit}: {string.Join(", ", read.Select(r => $"{r.Key} {r.Value}"))}\n{_operators}");
        }
        finally
        {
            await StatisticsAsync(string.Empty);   // without NORECOMPUTE the server refreshes them by itself again
        }
    }

    /// <summary>A new project: every document has a table and its own run without results; a formula reads a changed registry.</summary>
    private static async Task<long[]> FormulaMonthAsync(TestDocumentBuilder builder, EcrDbContext db, int period)
    {
        var chain = await builder.BuildAsync(periodKey: period, ct: CancellationToken.None);
        var version = await VersionAsync(db);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var registry = new RegistryDef(EcrCode.Create($"NP{tag}"), Name("Registry"), isTemporal: false);
        registry.MarkDataChanged(Now.AddHours(1));
        db.RegistryDefs.Add(registry);
        var formula = new FormulaDef(chain.TableDefId, FormulaScope.Column, $"REGCOUNT('NP{tag}')", ExpressionDialect.Template);
        formula.AssignColumn(chain.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync(CancellationToken.None);
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        await db.SaveChangesAsync(CancellationToken.None);

        var documents = new long[NewProjectDocuments];
        for (var i = 0; i < documents.Length; i++)
        {
            documents[i] = await AddDocumentAsync(db, chain, $"NP{tag}-{i}");
            _ = await RunAsync(db, chain, version, Now, [], runDocumentId: documents[i]);
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {period}, NEXT VALUE FOR doc.TableInstanceSeq, CAST(j.value AS bigint), {chain.TableDefId}, {Now}, {Now}
              FROM OPENJSON({System.Text.Json.JsonSerializer.Serialize(documents)}) AS j
            """);
        return documents;
    }

    private async Task StatisticsAsync(string options)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        db.Database.SetCommandTimeout(120);
        var statements = FormulaBranchTables.Select(table => $"UPDATE STATISTICS {table} {options};");
        await db.Database.ExecuteSqlRawAsync(string.Join(Environment.NewLine, statements));
    }

    /// <summary>The reads of the last plan, one line per operator, for the message of a failure: which operator, how often, on what.</summary>
    private string _operators = string.Empty;

    /// <summary>The operators of a plan that read a table: rows and pages read, executions, rows expected.</summary>
    private static string OperatorsText(IEnumerable<XElement> operators)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var lines = new List<string>();
        foreach (var op in operators)
        {
            var source = op.Elements().Elements(ns + "Object").FirstOrDefault();
            if (source is null)
            {
                continue;
            }

            long Sum(string name) => op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                .Sum(t => long.Parse((string?)t.Attribute(name) ?? "0", CultureInfo.InvariantCulture));
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{(string?)op.Attribute("NodeId")} {(string?)op.Attribute("PhysicalOp")} {(string?)source.Attribute("Table")}.{(string?)source.Attribute("Index")} {(string?)source.Attribute("Alias")}: rows {Sum("ActualRowsRead")}, pages {Sum("ActualLogicalReads")}, executions {Sum("ActualExecutions")}, expected {(string?)op.Attribute("EstimateRows")}"));
        }

        return string.Join('\n', lines);
    }

    /// <summary>Rows read from each table of the branch, and rows that came out of all spools.</summary>
    private async Task<Dictionary<string, long>> FormulaBranchRowsAsync(CapturedCommand command)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var operators = XDocument.Parse(await ActualPlanAsync(command)).Descendants(ns + "RelOp").ToList();
        _operators = OperatorsText(operators);
        long Rows(XElement op) => op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
            .Sum(t => long.Parse((string?)t.Attribute("ActualRowsRead") ?? (string?)t.Attribute("ActualRows") ?? "0", CultureInfo.InvariantCulture));

        string[] tables = ["[CalculationRun]", "[TableInstance]", "[RegistryUse]", "[FormulaDef]"];
        var read = tables.ToDictionary(
            t => t,
            t => operators.Where(op => op.Elements().Any(e => e.Elements(ns + "Object").Any(o => (string?)o.Attribute("Table") == t))).Sum(Rows));
        Assert.True(read["[TableInstance]"] > 0, "the plan does not read doc.TableInstance");
        read["spools"] = operators.Where(op => ((string?)op.Attribute("PhysicalOp"))!.EndsWith("Spool", StringComparison.Ordinal)).Sum(Rows);
        return read;
    }
}
