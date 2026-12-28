using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The list of the documents an edited registry affects costs those documents, not every document of the database. A person waits for it on
/// the page of the registry.
/// </summary>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-registry-affected-list-cost")]
public sealed partial class RegistryImpactCostTests(SqlServerFixture sql, ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    /// <summary>
    /// Pages that may come on top when the unrelated documents become four times as many: deeper indexes, not a longer reading. On a cut-down copy
    /// with 480 tables in a document the looked-up answer took 43 more; reading the index of all tables takes a page for each 180 of them, here 1,000 more. The
    /// smaller database may read that index and the larger one look the document up, so the limit has room for the change between the two.
    /// </summary>
    private const int DeeperIndexes = 200;

    /// <summary>Thousands of rows next to another test run: once more than the usual 30 seconds. What is measured are pages, not time.</summary>
    private const int SetUpSeconds = 300;

    private const int TablesPerSheet = 10;

    private static readonly DateTime RunAt = new(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Unrelated are documents of another template and documents of the same template on another version, half of each, in projects of their
    /// own. Every document has twelve open months of ten tables, a current run in each and results of a methodology. The affected ones
    /// read the registry by a formula of one table and by their methodology.
    /// </summary>
    [Fact]
    public async Task Unrelated_documents_do_not_make_the_list_dearer()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var reads = await builder.BuildAsync(ct: CancellationToken.None);
        var otherTemplate = await builder.BuildAsync(ct: CancellationToken.None);
        var otherVersion = await builder.BuildAsync(ct: CancellationToken.None);
        TestDocument[] all = [reads, otherTemplate, otherVersion];
        foreach (var chain in all)
        {
            await YearOfTablesAsync(builder, chain);
        }

        await MoveToTemplateOfAsync(otherVersion, reads);
        await NameTemplatesAsync();
        var registry = await RegistryReadByAsync(builder, reads);
        try
        {
            await DocumentsAsync(reads, 1, registry.MethodologyVersion);
            var alone = await ListAsync(registry.Id, affected: 1);
            Write("1 affected, 0 unrelated", alone);

            await DocumentsAsync(otherTemplate, 250, registry.OtherMethodologyVersion);
            await DocumentsAsync(otherVersion, 250, registry.OtherMethodologyVersion);
            var few = await ListAsync(registry.Id, affected: 1);
            Write("1 affected, 500 unrelated", few);

            await DocumentsAsync(otherTemplate, 750, registry.OtherMethodologyVersion);
            await DocumentsAsync(otherVersion, 750, registry.OtherMethodologyVersion);
            var many = await ListAsync(registry.Id, affected: 1);
            Write("1 affected, 2,000 unrelated", many);

            await DocumentsAsync(reads, 499, registry.MethodologyVersion);
            Write("500 affected, 2,000 unrelated", await ListAsync(registry.Id, affected: 500));

            Assert.True(few.Sum(s => s.Pages) > 0, "the pages were not seen");
            Assert.Equal(few.Count, many.Count);
            Assert.True(
                many.Sum(s => s.Pages) <= few.Sum(s => s.Pages) + DeeperIndexes,
                $"500 unrelated documents: {few.Sum(s => s.Pages)} pages, 2,000: {many.Sum(s => s.Pages)} pages");
        }
        finally
        {
            foreach (var chain in all)
            {
                await RemoveDocumentsAsync(chain);
            }
        }
    }

    private void Write(string size, IReadOnlyList<Statement> statements)
    {
        output.WriteLine($"## {size}: {statements.Count} commands, {statements.Sum(s => s.Pages)} pages");
        foreach (var (statement, number) in statements.Select((s, i) => (s, i + 1)))
        {
            output.WriteLine($"{number}. {statement.Pages} pages ({statement.Detail}) | {statement.Plan}");
        }
    }

    /// <summary>One command of the list, sent again to see its pages and the plan that was used.</summary>
    private sealed record Statement(long Pages, string Detail, string Plan);

    /// <summary>Asks as the page does, checks the answer and measures every command.</summary>
    private async Task<IReadOnlyList<Statement>> ListAsync(int registryId, int affected)
    {
        var recorder = new Recorder();
        await using (var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(recorder).Options))
        {
            var clock = new TestClock(RunAt.AddDays(60));
            var rows = await new RegistryImpactStore(db, new PeriodStore(db, clock), clock)
                .ListImpactedAsync(registryId, null, int.MaxValue, CancellationToken.None);

            // Twelve months by the methodology and twelve by the formula; the document of the builder has no table instances left.
            Assert.Equal(affected * 24, rows.Count);
            Assert.Equal(affected, rows.Select(r => r.DocumentId).Distinct().Count());
        }

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        var statements = new List<Statement>();
        foreach (var (text, parameters) in recorder.Commands)
        {
            // A text of its own: the plan is made for the documents there are now, not kept from a smaller database.
            var fresh = $"/* {Guid.NewGuid():N} */ {text}";
            messages.Clear();
            await using (var command = connection.CreateCommand())
            {
                command.CommandTimeout = SetUpSeconds;
                command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{fresh};\nSET STATISTICS IO OFF;";
                command.Parameters.AddRange([.. Copies(parameters)]);

                // ExecuteNonQuery: the messages of STATISTICS IO do not reach an asynchronous reader.
                await command.ExecuteNonQueryAsync();
            }

            var reads = messages.SelectMany(m => Reads().Matches(m))
                .GroupBy(m => m.Groups[1].Value)
                .Select(g => (Table: g.Key, Pages: g.Sum(m => long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))))
                .Where(r => r.Pages > 0).OrderByDescending(r => r.Pages).ToList();
            statements.Add(new Statement(
                reads.Sum(r => r.Pages), string.Join(", ", reads.Select(r => $"{r.Table} {r.Pages}")),
                await PlanAsync(connection, fresh, parameters)));
        }

        return statements;
    }

    private static IEnumerable<SqlParameter> Copies(IEnumerable<SqlParameter> parameters)
        => parameters.Select(p => (SqlParameter)((ICloneable)p).Clone());

    /// <summary>The indexes of the plan that was really used, with the way each is read.</summary>
    private static async Task<string> PlanAsync(SqlConnection connection, string text, List<SqlParameter> parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = SetUpSeconds;
        command.CommandText = $"SET STATISTICS XML ON;\n{text};\nSET STATISTICS XML OFF;";
        command.Parameters.AddRange([.. Copies(parameters)]);
        await using var reader = await command.ExecuteReaderAsync();
        var used = new List<string>();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount == 1 && reader.GetValue(0) is string plan && plan.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    used.AddRange(XDocument.Parse(plan).Descendants()
                        .Where(e => e.Name.LocalName == "Object" && e.Parent?.Parent?.Name.LocalName == "RelOp" && e.Attribute("Index") is not null)
                        .Select(e => $"{e.Parent!.Parent!.Attribute("PhysicalOp")?.Value} {e.Attribute("Index")?.Value}"));
                }
            }
        }
        while (await reader.NextResultAsync());
        return string.Join("; ", used);
    }

    private sealed record ReadRegistry(int Id, int MethodologyVersion, int OtherMethodologyVersion);

    /// <summary>A registry edited after every run, read by a formula of the first table and by a methodology; and a methodology that does not read it.</summary>
    private static async Task<ReadRegistry> RegistryReadByAsync(TestDocumentBuilder builder, TestDocument reads)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"RC{tag}"), Text("Registry"), isTemporal: false);
        registry.MarkDataChanged(RunAt.AddDays(30));
        var methodology = new Methodology(EcrCode.Create($"RM_{tag}"), Text("reads"));
        var other = new Methodology(EcrCode.Create($"RO_{tag}"), Text("does not read"));
        db.RegistryDefs.Add(registry);
        db.Methodologies.AddRange(methodology, other);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, RunAt);
        var otherVersion = new MethodologyVersion(other.Id, "1.0", CalculationLevel.Configuration, 1, RunAt);
        var formula = new FormulaDef(reads.TableDefId, FormulaScope.Column, $"REGCOUNT('{registry.Code}')", ExpressionDialect.Template);
        formula.AssignColumn(reads.ColumnDefIds[1]);
        db.MethodologyVersions.AddRange(version, otherVersion);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.AddRange(
            RegistryUse.ForMethodologyFormula(version.Id, "F1", registry.Id, "X"), RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        await db.SaveChangesAsync();
        return new ReadRegistry(registry.Id, version.Id, otherVersion.Id);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Ten tables and twelve open months. The own document of the builder keeps no table instances.</summary>
    private static async Task YearOfTablesAsync(TestDocumentBuilder builder, TestDocument chain)
    {
        await using var db = builder.CreateContext();
        for (var i = 2; i <= TablesPerSheet; i++)
        {
            db.TableDefs.Add(new TableDef(
                chain.SheetDefId, EcrCode.Create($"MORE{i}_{chain.TableDefId}"), Text($"Table {i}"), i,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed));
        }

        await db.SaveChangesAsync();
        for (var month = 1; month <= 12; month++)
        {
            await builder.AddPeriodAsync(chain, new PeriodKey((chain.PeriodKey.Value / 100 * 100) + month));
        }

        await db.Periods.Where(p => p.ProjectId == chain.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Open));
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM doc.TableRow WHERE TableInstanceId IN (SELECT Id FROM doc.TableInstance WHERE DocumentId = {chain.DocumentId});
            DELETE FROM doc.TableInstance WHERE DocumentId = {chain.DocumentId};
            """);
    }

    private async Task MoveToTemplateOfAsync(TestDocument chain, TestDocument template)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE v SET TemplateId = (SELECT t.TemplateId FROM doc.Project AS tp JOIN cfg.TemplateVersion AS t ON t.Id = tp.TemplateVersionId
                                        WHERE tp.Id = {template.ProjectId})
              FROM cfg.TemplateVersion AS v JOIN doc.Project AS p ON p.TemplateVersionId = v.Id
             WHERE p.Id = {chain.ProjectId};
            """);
    }

    /// <summary>As the start of the application does (<c>99-epilogue.sql</c>): the documents of a test name no template.</summary>
    private async Task NameTemplatesAsync()
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE d SET TemplateId = v.TemplateId
              FROM doc.Document AS d
              JOIN doc.Project AS p ON p.Id = d.ProjectId
              JOIN cfg.TemplateVersion AS v ON v.Id = p.TemplateVersionId
             WHERE d.TemplateId IS NULL;
            """);
    }

    /// <summary>Documents of the project, each with every table, a current run and three results in every month.</summary>
    private async Task DocumentsAsync(TestDocument chain, int count, int methodologyVersionId)
    {
        // In portions: the log of the shared test database has a ceiling (TestDatabaseSizeTests).
        const int portion = 100;
        for (var left = count; left > 0; left -= portion)
        {
            await PortionAsync(chain, Math.Min(left, portion), methodologyVersionId);
        }
    }

    private async Task PortionAsync(TestDocument chain, int count, int methodologyVersionId)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        var prefix = $"RC{Guid.NewGuid():N}"[..12];
        var like = prefix + "%";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT({prefix}, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects) AS n
             WHERE d.Id = {chain.DocumentId};

            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT p.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, t.Id, SYSUTCDATETIME(), SYSUTCDATETIME()
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             CROSS JOIN cfg.TableDef AS t
             WHERE d.ProjectId = {chain.ProjectId} AND d.BusinessKey LIKE {like} AND t.SheetDefId = {chain.SheetDefId};

            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT d.ProjectId, p.PeriodKey, d.Id, N'Current', {RunAt}, {RunAt}
              FROM doc.Document AS d
              JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
             WHERE d.ProjectId = {chain.ProjectId} AND d.BusinessKey LIKE {like};

            INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, Kind)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.PeriodKey, r.Id, {methodologyVersionId}, r.DocumentId, NULL, o.Code, 1, u.Id, 0
              FROM calc.CalculationRun AS r
              JOIN doc.Document AS d ON d.Id = r.DocumentId
             CROSS JOIN (VALUES (N'A'), (N'B'), (N'C')) AS o(Code)
             CROSS JOIN (SELECT MIN(Id) AS Id FROM uom.Unit) AS u
             WHERE d.ProjectId = {chain.ProjectId} AND d.BusinessKey LIKE {like};
            CHECKPOINT;
            """);
    }

    /// <summary>The database is shared: so many documents would change what the tests after this one measure.</summary>
    private async Task RemoveDocumentsAsync(TestDocument chain)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(SetUpSeconds);
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @ids TABLE (Id bigint NOT NULL PRIMARY KEY);
            WHILE 1 = 1
            BEGIN
                DELETE FROM @ids;
                INSERT INTO @ids (Id) SELECT TOP (200) Id FROM doc.Document WHERE ProjectId = {chain.ProjectId} AND Id <> {chain.DocumentId};
                IF @@ROWCOUNT = 0 BREAK;
                DELETE x FROM calc.CalculationResult AS x JOIN @ids AS i ON i.Id = x.DocumentId;
                DELETE x FROM calc.CalculationRun AS x JOIN @ids AS i ON i.Id = x.DocumentId;
                DELETE x FROM doc.TableInstance AS x JOIN @ids AS i ON i.Id = x.DocumentId;
                DELETE x FROM doc.Document AS x JOIN @ids AS i ON i.Id = x.Id;
                CHECKPOINT;
            END;
            """);
    }

    [GeneratedRegex(@"Table '(\w+)[^']*'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Reads();

    /// <summary>Records what the store sends.</summary>
    private sealed class Recorder : DbCommandInterceptor
    {
        public List<(string Text, List<SqlParameter> Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, [.. Copies(command.Parameters.Cast<SqlParameter>())]));
            return ValueTask.FromResult(result);
        }
    }
}
