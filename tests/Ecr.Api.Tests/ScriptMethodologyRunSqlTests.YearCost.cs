// tests/Ecr.Api.Tests/ScriptMethodologyRunSqlTests.YearCost.cs
using System.Collections.Concurrent;
using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F429: the price of a WHOLE year of one document, all its statements together. Each statement had a test of its own and the year still went from
/// seconds to minutes: a statement that compared all bindings with all versions came in, and every month asked it anew.
/// </summary>
/// <remarks>
/// The year runs with the step budget the build ships (<c>src/Ecr.Api/appsettings.json</c>; <c>WorkerSharedDefaultsTests</c> holds the worker to the
/// same value): a test with a budget of its own is green while the product calculates every month as a claim. Judged are statements and pages, never seconds.
/// Mutations: the statement before F422 in <c>ListOutputColumnUnitsAsync</c> - red by its pages; <c>StepBudgetMs</c> 0 in the file - red by the claims.
/// </remarks>
public sealed partial class ScriptMethodologyRunSqlTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F429")]
    public async Task A_year_costs_its_own_months_and_not_the_rest_of_the_database()
    {
        const int Others = 10;
        const int Tables = 2;
        const int BindingsOfATable = 500;
        const int Versions = 12;

        // What one more binding of the same methodologies may add to the year: every statement that lists them reads each once, by a few pages. Many of them stand in
        // one table: the statement before F422 looked at all bindings of the table again for each.
        const int PagesOfABinding = 8;
        var quarter = await PriceOfYearAsync(await ArrangeYearAsync(3));
        var f = await ArrangeYearAsync(12);
        var alone = await PriceOfYearAsync(f);
        await AddOtherDocumentsAsync(f, Others);
        var among = await PriceOfYearAsync(f);
        await AddBindingsAndVersionsAsync(f, Tables, BindingsOfATable, Versions);
        var many = await PriceOfYearAsync(f);

        var report = $"3 months: {quarter}\n12 months: {alone}\nwith {Others} other documents: {among}\n"
            + $"with {Tables * BindingsOfATable} more bindings and {Versions} more versions: {many}";
        output.WriteLine(report);
        Assert.All([quarter, alone, among, many], price => Assert.True(price.Claims == 1, report));

        // Months: at most in line with them.
        Assert.True(alone.Statements <= quarter.Statements * 4 && alone.Pages <= quarter.Pages * 4, report);

        // Other documents, bindings and versions: not one statement more. Pages: an index may have become a level deeper.
        Assert.True(among.Statements == alone.Statements && among.Pages <= alone.Pages * 1.2, report);
        Assert.True(many.Statements == alone.Statements, report);
        Assert.True(many.Pages <= (among.Pages * 1.2) + (Tables * BindingsOfATable * PagesOfABinding), report + "\n" + many.DearestAgainst(among));
    }

    /// <summary>The year calculated anew in full, after a first time that leaves its results and marks as they stay.</summary>
    private async Task<YearPrice> PriceOfYearAsync(Fixture f)
    {
        _ = await PressWholeDocumentAsync(f, YearBudget());
        await using (var db = f.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_updatestats");
        }

        var recorder = new PlanRecorder();
        var kept = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        using var listener = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (MeasuringCommands.Value && command.CommandText is { } text && IsPlainRead(text, command.Parameters.OfType<SqlParameter>()))
            {
                if (kept.AddOrUpdate(text, 1, (_, n) => n + 1) == 1)
                {
                    lock (recorder)
                    {
                        recorder.Commands.Add((text, [.. command.Parameters.OfType<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
                    }
                }
            }

            return false;
        });
        var press = await PressWholeDocumentAsync(f, YearBudget(), measure: true);

        // Read again with the actual plan: the pages of a session hold what the server reads to compile.
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var pages = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var command in recorder.Commands)
        {
            var one = new PlanRecorder();
            one.Commands.Add(command);
            pages[command.Text] = (await PlanStep.ReplayAsync(connection, null, one)).Sum(step => step.Pages) * kept[command.Text];
        }

        Assert.True(kept.Count > 50, $"only {kept.Count} statements were read again: the price says little");
        return new YearPrice(press.Claims, press.Commands.Count, pages);
    }

    /// <summary>One statement that only reads and stands alone: no temporary table, no table parameter, no batch.</summary>
    private static bool IsPlainRead(string text, IEnumerable<SqlParameter> parameters)
    {
        var start = string.Join('\n', text.Split('\n').SkipWhile(line => line.StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(line))).TrimStart();
        return (start.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || start.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
            && !text.Contains('#', StringComparison.Ordinal)
            && !text.Contains(" INTO ", StringComparison.OrdinalIgnoreCase)
            && !text.TrimEnd().TrimEnd(';').Contains(';', StringComparison.Ordinal)
            && parameters.All(p => p.SqlDbType != System.Data.SqlDbType.Structured && p.Direction == System.Data.ParameterDirection.Input);
    }

    /// <summary>Other documents of the project: the same tables, months and entered numbers.</summary>
    private static async Task AddOtherDocumentsAsync(Fixture f, int count)
    {
        await using var db = f.Builder.CreateContext();
        var instances = await db.TableInstances.AsNoTracking().Where(i => i.DocumentId == f.Document.DocumentId).ToListAsync();
        var ids = instances.Select(i => i.Id).ToList();
        var rows = await db.TableRows.AsNoTracking().Where(r => ids.Contains(r.TableInstanceId)).ToListAsync();
        var rowIds = rows.Select(r => r.Id).ToList();
        var cells = await db.CellValues.AsNoTracking()
            .Where(c => rowIds.Contains(c.TableRowId) && f.Document.ColumnDefIds.Contains(c.ColumnDefId))
            .ToListAsync();
        var loader = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        for (var n = 0; n < count; n++)
        {
            var document = new Document(f.Document.ProjectId, string.Create(CultureInfo.InvariantCulture, $"OTHER{n}_{f.Tag}"), 1, Now);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", instances.Count, CancellationToken.None);
            var row = await loader.ReserveIdsAsync("doc.TableRowSeq", rows.Count, CancellationToken.None);
            var instanceOf = instances.Select((i, k) => (i.Id, New: instance + k)).ToDictionary(p => p.Id, p => p.New);
            var rowOf = rows.Select((r, k) => (r.Id, New: row + k)).ToDictionary(p => p.Id, p => p.New);
            db.TableInstances.AddRange(instances.Select(i => new TableInstance(
                new PeriodKey(i.PeriodKeyValue), instanceOf[i.Id], document.Id, i.TableDefId, Now)));
            db.TableRows.AddRange(rows.Select(r => new TableRow(
                new PeriodKey(r.PeriodKeyValue), rowOf[r.Id], instanceOf[r.TableInstanceId], RowKey.Create(r.RowKeyValue), r.Ordinal, Now)));
            db.CellValues.AddRange(cells.Select(c => new CellValue(
                new CellAddress(new PeriodKey(c.PeriodKeyValue), rowOf[c.TableRowId], c.ColumnDefId), c.TableDefId,
                new CellValueData { ValueString = c.ValueString, ValueNumeric = c.ValueNumeric })));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// The methodologies of the document bound in tables of another template, and more published versions of them. The columns are in the unit
    /// of the result: nothing of it changes what the document calculates.
    /// </summary>
    private async Task AddBindingsAndVersionsAsync(Fixture f, int tables, int bindingsOfATable, int versions)
    {
        var elsewhere = await f.Builder.BuildAsync(periodKey: f.Document.PeriodKey.Value, columnCount: 1, rowCount: 1);
        await using var db = f.Builder.CreateContext();
        var bound = await db.CalculationBindings.AsNoTracking()
            .Where(b => b.TableDefId == f.Document.TableDefId)
            .Select(b => new { b.MethodologyId, b.OutputCode })
            .ToListAsync();
        for (var t = 0; t < tables; t++)
        {
            var table = new TableDef(
                elsewhere.SheetDefId, EcrCode.Create(string.Create(CultureInfo.InvariantCulture, $"EX{t}_{f.Tag}")), Name("t"), 10 + t,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            var columns = Enumerable.Range(0, bindingsOfATable).Select(i =>
            {
                var column = new ColumnDef(
                    table.Id, EcrCode.Create(string.Create(CultureInfo.InvariantCulture, $"EX{t}_{i}_{f.Tag}")), Name("c"), i + 1, CellDataType.Calculated);
                column.SetUnit(f.UnitId);
                return column;
            }).ToList();
            db.ColumnDefs.AddRange(columns);
            await db.SaveChangesAsync();
            db.CalculationBindings.AddRange(columns.Select((c, i) => new CalculationBinding(
                table.Id, c.Id, bound[i % bound.Count].MethodologyId, bound[i % bound.Count].OutputCode, "{}")));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        foreach (var (methodology, outputs) in bound.GroupBy(b => b.MethodologyId).Select(g => (g.Key, g.Select(b => b.OutputCode).Distinct().ToList())))
        {
            var text = await db.MethodologyVersions.Where(v => v.MethodologyId == methodology).Select(v => v.ScriptText).FirstAsync();
            for (var v = 0; v < versions; v++)
            {
                // From the year after: published, but none of them is the version of a month of the document.
                var version = new MethodologyVersion(
                    methodology, string.Create(CultureInfo.InvariantCulture, $"{v + 2}.0"), CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
                version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
                version.SetScript(text!, Ecr.Scripting.ScriptCompiler.Hash(text!));
                version.Publish(2, "test", new DateOnly(PressYear + 1, 1, 1).AddDays(v), testsPassed: true, Now);
                db.MethodologyVersions.Add(version);
                await db.SaveChangesAsync();
                db.MethodologyOutputs.AddRange(outputs.Select((code, i) => new MethodologyOutput(version.Id, EcrCode.Create(code), f.UnitId, i + 1)));
                await db.SaveChangesAsync();
            }
        }
    }

    /// <summary>
    /// The budget the build ships: 0 is one month per claim. Any other becomes ten minutes, so that a slow computer does not end a claim of the test.
    /// </summary>
    private static int YearBudget()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "src", "Ecr.Api", "appsettings.json")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var shipped = new ConfigurationBuilder().AddJsonFile(Path.Combine(directory.FullName, "src", "Ecr.Api", "appsettings.json")).Build();
        return int.Parse(shipped[RecalculationJob.StepBudgetMsKey] ?? "0", CultureInfo.InvariantCulture) > 0 ? 600_000 : 0;
    }

    /// <param name="Claims">How often the queue gave the job out.</param>
    /// <param name="Statements">Commands of the job.</param>
    /// <param name="PagesOf">Logical pages of its reads: a statement, all its executions.</param>
    private sealed record YearPrice(int Claims, int Statements, IReadOnlyDictionary<string, long> PagesOf)
    {
        public long Pages => PagesOf.Values.Sum();

        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Claims} claims, {Statements} statements, {Pages} pages");

        public string DearestAgainst(YearPrice before) => string.Join('\n', PagesOf
            .Select(p => (Text: string.Join(' ', p.Key.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), More: p.Value - before.PagesOf.GetValueOrDefault(p.Key)))
            .OrderByDescending(p => p.More)
            .Take(5)
            .Select(p => string.Create(CultureInfo.InvariantCulture, $"+{p.More}: {p.Text[..Math.Min(300, p.Text.Length)]}")));
    }
}
