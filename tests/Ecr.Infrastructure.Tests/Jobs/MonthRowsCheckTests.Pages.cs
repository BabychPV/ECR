using System.Data.Common;
using System.Globalization;
using System.Xml.Linq;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What the question about one table reads (<see cref="RowMonthFillDoubts"/>), taken from the steps of the plans.</summary>
public sealed partial class MonthRowsCheckTests
{
    /// <summary>A step may read a few rows more when the server joins in another order; the documents of others are thousands.</summary>
    private const int OtherOrder = 100;

    /// <summary>An index over 30,000 rows more may get two more levels: that many pages a seek, and no row.</summary>
    private const int MoreLevels = 2;

    private static readonly XNamespace Plan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>The documents of others cost nothing: with one, 3,000 and 30,000 of them the question about one table reads the same rows.</summary>
    /// <remarks>
    /// Rows, seeks and pages are those of the steps. The count of the session is only shown: it also holds the pages a join asks for ahead of its
    /// seeks, and the server decides by its statistics whether to do so. Rolled back: the database is shared.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task Other_documents_do_not_make_the_question_about_a_table_longer()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: 2, rowCount: 12);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202603));
        var foreign = await builder.BuildAsync(periodKey: 202603, columnCount: 2, rowCount: 1);
        var commands = new CommandsOfTheQuestion();
        await using var db = sql.CreateContext(commands);
        await using var transaction = await db.Database.BeginTransactionAsync();
        Assert.Null(await RowMonthFillDoubts.FindAsync(db, doc.TableDefId, RowMonthFillDoubts.DefaultCompareSeconds, CancellationToken.None));
        var question = commands.Seen.ToList();
        Assert.Single(question, c => c.Text.Contains("@copies", StringComparison.Ordinal));

        var one = await ReadAsync(db, transaction, question, "1");
        await AddOthersAsync(db, foreign, 0, 3_000);
        var many = await ReadAsync(db, transaction, question, "3000");

        // The control: the same question, reading whole tables, is recognised.
        var scanning = question
            .Select(c => c with { Text = c.Text.Replace("WITH (FORCESEEK)", "WITH (FORCESCAN)", StringComparison.Ordinal) }).ToList();
        var control = await ReadAsync(db, transaction, scanning, "3000, control");
        await AddOthersAsync(db, foreign, 3_000, 27_000);
        var most = await ReadAsync(db, transaction, question, "30000");

        var shown = string.Join('\n', new[] { one, many, most, control }.Select(r => r.Shown));
        var grown = Grown(one, many).Concat(Grown(one, most)).ToList();
        Assert.True(grown.Count == 0, $"{string.Join('\n', grown)}\n{shown}");
        var recognised = Grown(one, control).Select(g => g[..g.IndexOf(':', StringComparison.Ordinal)]).ToList();
        foreach (var table in new[] { "Document", "TableInstance", "CellFormulaOverride", "FormulaError" })
        {
            Assert.True(recognised.Contains(table), $"{table}: the control is not recognised.\n{shown}");
        }
    }

    /// <summary>The tables of which more is read than with one document of others.</summary>
    private static IEnumerable<string> Grown(Reading one, Reading many)
        => from now in many.Tables
           let before = one.Tables.GetValueOrDefault(now.Key) ?? new Cost(0, 0, 0)
           where now.Value.Rows > before.Rows + OtherOrder
                 || now.Value.Seeks > before.Seeks + OtherOrder
                 || now.Value.Pages > before.Pages + (MoreLevels * now.Value.Seeks)
           select $"{now.Key}: {before} -> {now.Value}";

    /// <summary>Runs the commands with plans made now, once for the steps and once more for the count of the session.</summary>
    private static async Task<Reading> ReadAsync(EcrDbContext db, IDbContextTransaction transaction, List<Asked> question, string state)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        var held = (SqlTransaction)transaction.GetDbTransaction();
        var steps = new List<XElement>();
        await SetAsync("SET STATISTICS XML ON;");
        foreach (var asked in question)
        {
            steps.AddRange(await RunAsync(asked));
        }

        await SetAsync("SET STATISTICS XML OFF;");
        var counted = await SessionPagesAsync(db);
        foreach (var asked in question)
        {
            await RunAsync(asked);
        }

        counted = await SessionPagesAsync(db) - counted;
        var tables = steps
            .Select(s => (Table: TableOf(s), Cost: CostOf(s)))
            .Where(s => s.Table is not null && !s.Table.StartsWith('@'))
            .GroupBy(s => s.Table!, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => new Cost(g.Sum(s => s.Cost.Rows), g.Sum(s => s.Cost.Seeks), g.Sum(s => s.Cost.Pages)),
                StringComparer.Ordinal);
        Assert.True(tables.GetValueOrDefault("Document")?.Rows > 0, "Nothing measured.");
        var shown = steps
            .Where(s => TableOf(s) is { } table && !table.StartsWith('@') && CostOf(s) is { Seeks: > 0 })
            .Select(s => $"  {TableOf(s)} {(string?)s.Attribute("PhysicalOp")}: {CostOf(s)}");
        return new Reading(
            tables, $"[{state}] steps {tables.Values.Sum(t => t.Pages)} pages, session {counted}\n{string.Join('\n', shown)}");

        async Task SetAsync(string text)
        {
            await using var command = new SqlCommand(text, connection, held);
            await command.ExecuteNonQueryAsync();
        }

        async Task<List<XElement>> RunAsync(Asked asked)
        {
            // Another text for every state: the server must not take the plan it made for fewer rows.
            await using var command = new SqlCommand($"-- {state}\n{asked.Text}", connection, held) { CommandTimeout = 300 };
            command.Parameters.AddRange([.. asked.Parameters.Select(p => (SqlParameter)((ICloneable)p).Clone())]);
            var found = new List<XElement>();
            await using var reader = await command.ExecuteReaderAsync();
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetValue(0) is string plan && plan.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    {
                        found.AddRange(XDocument.Parse(plan).Descendants(Plan + "RelOp"));
                    }
                }
            }
            while (await reader.NextResultAsync());
            return found;
        }
    }

    private static string? TableOf(XElement step)
        => step.Elements().SelectMany(e => e.Elements(Plan + "Object")).Select(o => ((string?)o.Attribute("Table"))?.Trim('[', ']')).FirstOrDefault();

    private static Cost CostOf(XElement step)
    {
        var threads = step.Elements(Plan + "RunTimeInformation").Elements(Plan + "RunTimeCountersPerThread").ToList();
        return new Cost(
            threads.Sum(t => (long?)t.Attribute("ActualRowsRead") ?? (long?)t.Attribute("ActualRows") ?? 0),
            threads.Sum(t => Math.Max((long?)t.Attribute("ActualScans") ?? 0, (long?)t.Attribute("ActualExecutions") ?? 0)),
            threads.Sum(t => (long?)t.Attribute("ActualLogicalReads") ?? 0));
    }

    /// <summary>Documents with a copy of the foreign table, a manual number and a formula error each.</summary>
    private static async Task AddOthersAsync(EcrDbContext db, TestDocument foreign, int from, int count)
    {
        await db.Database.ExecuteSqlAsync(
            $"""
             DECLARE @more TABLE (Id bigint PRIMARY KEY);
             INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
             OUTPUT inserted.Id INTO @more
             SELECT d.ProjectId, CONCAT(N'M', {from} + n.Number), d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, {foreign.TemplateId}
               FROM doc.Document AS d
              CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS Number FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
              WHERE d.Id = {foreign.DocumentId};
             INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
             SELECT 202603, NEXT VALUE FOR doc.TableInstanceSeq, m.Id, {foreign.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME() FROM @more AS m;
             INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt)
             SELECT 202603, -m.Id, {foreign.ColumnDefIds[1]}, i.Id, N'measured', 1, SYSUTCDATETIME()
               FROM @more AS m JOIN doc.TableInstance AS i ON i.PeriodKey = 202603 AND i.DocumentId = m.Id;
             INSERT INTO calc.FormulaError (DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, ColumnDefId, FormulaDefId, Kind, ErrorCode, Since)
             SELECT m.Id, 202603, i.Id, {foreign.TableDefId}, -m.Id, N'R', {foreign.ColumnDefIds[1]}, 1, N'Error', N'E', SYSUTCDATETIME()
               FROM @more AS m JOIN doc.TableInstance AS i ON i.PeriodKey = 202603 AND i.DocumentId = m.Id;
             """);
        Assert.Equal(from + count + 1, await db.TableInstances.CountAsync(i => i.TableDefId == foreign.TableDefId));
    }

    private static async Task<long> SessionPagesAsync(EcrDbContext db)
        => await db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    /// <summary>What the steps on one table have read.</summary>
    private sealed record Cost(long Rows, long Seeks, long Pages)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Rows} rows, {Seeks} seeks, {Pages} pages");
    }

    private sealed record Reading(Dictionary<string, Cost> Tables, string Shown);

    private sealed record Asked(string Text, SqlParameter[] Parameters);

    private sealed class CommandsOfTheQuestion : DbCommandInterceptor
    {
        public List<Asked> Seen { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Seen.Add(new Asked(command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
