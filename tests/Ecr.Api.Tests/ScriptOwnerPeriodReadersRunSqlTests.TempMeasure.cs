// TEMP: never merged.
// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.DocumentsCost.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private static readonly AsyncLocal<bool> CountedRun = new();

    private const string CostTables =
        "doc.Document,doc.TableInstance,doc.TableRow,doc.CellValue,wf.ApprovalState,calc.CalculationRun,calc.CalculationResult,"
        + "cfg.TableDef,cfg.ColumnDef,cfg.RowDef,cfg.FormulaDef,cfg.TableRelationDef,cfg.CalculationBinding,aud.StructureChange";

    private sealed record Statement(string Text, long Pages, long CpuMicroseconds);

    /// <summary>What a step cost, and how many pages more it may read for every further document (<c>PagesPerDocument</c>).</summary>
    private sealed record Cost(
        string Name, int PagesPerDocument, IReadOnlyList<string> Commands, IReadOnlyList<Statement> Statements, long Milliseconds)
    {
        public long Pages => Statements.Sum(s => s.Pages);
    }

    /// <summary>Commands from the client, pages and processor time from an event session of the server.</summary>
    private async Task<Cost> CostOfAsync(string name, int pagesPerDocument, Func<Task> action)
    {
        var session = "ecr_cost_" + Guid.NewGuid().ToString("N");
        await StartWatchingAsync(session);
        var seen = new ConcurrentQueue<string>();
        var clock = new Stopwatch();
        using (var counter = new SqlClientCommandCounter(
                   new CommandTally(),
                   command =>
                   {
                       if (CountedRun.Value)
                       {
                           seen.Enqueue(command.CommandText);
                       }

                       return CountedRun.Value;
                   }))
        {
            CountedRun.Value = true;
            clock.Start();
            await action();
            clock.Stop();
            CountedRun.Value = false;
            counter.AssertObserved();
        }

        return new Cost(name, pagesPerDocument, [.. seen], await StopWatchingAsync(session), clock.ElapsedMilliseconds);
    }

    private async Task StartWatchingAsync(string session)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DECLARE @where nvarchar(100) = CONCAT(N' (WHERE sqlserver.database_id = ', DB_ID(), N')');
            DECLARE @create nvarchar(max) = N'CREATE EVENT SESSION [{session}] ON SERVER ADD EVENT sqlserver.rpc_completed' + @where
                + N', ADD EVENT sqlserver.sql_batch_completed' + @where
                + N' ADD TARGET package0.event_file (SET filename = N''{session}.xel'', max_file_size = 64)'
                + N' WITH (MAX_MEMORY = 16 MB, MAX_DISPATCH_LATENCY = 1 SECONDS)';
            EXEC (@create);
            ALTER EVENT SESSION [{session}] ON SERVER STATE = START;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<Statement>> StopWatchingAsync(string session)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using (var stop = connection.CreateCommand())
        {
            stop.CommandText = $"ALTER EVENT SESSION [{session}] ON SERVER STATE = STOP; DROP EVENT SESSION [{session}] ON SERVER;";
            await stop.ExecuteNonQueryAsync();
        }

        await using var read = connection.CreateCommand();
        read.CommandTimeout = 300;
        read.CommandText = $"""
            SELECT COALESCE(e.x.value('(event/data[@name="statement"]/value)[1]', 'nvarchar(max)'),
                            e.x.value('(event/data[@name="batch_text"]/value)[1]', 'nvarchar(max)'), N''),
                   e.x.value('(event/data[@name="logical_reads"]/value)[1]', 'bigint'),
                   e.x.value('(event/data[@name="cpu_time"]/value)[1]', 'bigint')
              FROM (SELECT CAST(f.event_data AS xml) AS x FROM sys.fn_xe_file_target_read_file(N'{session}*.xel', NULL, NULL, NULL) AS f) AS e
            """;
        var found = new List<Statement>();
        await using var reader = await read.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var text = reader.GetString(0);
            if (!text.Contains("sp_reset_connection", StringComparison.Ordinal) && !text.Contains(session, StringComparison.Ordinal))
            {
                found.Add(new Statement(text, reader.GetInt64(1), reader.GetInt64(2)));
            }
        }

        Assert.NotEmpty(found); // Without events the pages would be 0 and every limit kept.
        return found;
    }

    /// <summary>Copies the document with its tables, values, present runs and results.</summary>
    private static async Task CloneDocumentAsync(World world, int count)
    {
        if (count <= 0)
        {
            return;
        }

        await using var db = world.Builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE #doc (Id bigint PRIMARY KEY);
            CREATE TABLE #instance (Old bigint, PeriodKey int, DocumentId bigint, Id bigint, PRIMARY KEY (PeriodKey, Old, DocumentId));
            CREATE TABLE #row (Old bigint, PeriodKey int, InstanceId bigint, Id bigint, PRIMARY KEY (PeriodKey, Old, InstanceId));
            CREATE TABLE #run (Old bigint, DocumentId bigint, Id bigint, PRIMARY KEY (Old, DocumentId));

            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO #doc (Id)
            SELECT d.ProjectId, CONCAT(N'COST_', d.Id, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                           FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
             WHERE d.Id = @doc;

            INSERT INTO #instance (Old, PeriodKey, DocumentId, Id)
            SELECT i.Id, i.PeriodKey, d.Id, NEXT VALUE FOR doc.TableInstanceSeq
              FROM doc.TableInstance AS i CROSS JOIN #doc AS d WHERE i.DocumentId = @doc;
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT m.PeriodKey, m.Id, m.DocumentId, i.TableDefId, i.CreatedAt, i.ModifiedAt
              FROM #instance AS m JOIN doc.TableInstance AS i ON i.PeriodKey = m.PeriodKey AND i.Id = m.Old;

            INSERT INTO #row (Old, PeriodKey, InstanceId, Id)
            SELECT r.Id, r.PeriodKey, m.Id, NEXT VALUE FOR doc.TableRowSeq
              FROM #instance AS m JOIN doc.TableRow AS r ON r.PeriodKey = m.PeriodKey AND r.TableInstanceId = m.Old;
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
            SELECT m.PeriodKey, m.Id, m.InstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.ModifiedAt
              FROM #row AS m JOIN doc.TableRow AS r ON r.PeriodKey = m.PeriodKey AND r.Id = m.Old;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, IsCalculated, IsEmpty)
            SELECT m.PeriodKey, m.Id, c.ColumnDefId, c.TableDefId, c.ValueNumeric, c.ValueString, c.IsCalculated, c.IsEmpty
              FROM #row AS m JOIN doc.CellValue AS c ON c.PeriodKey = m.PeriodKey AND c.TableRowId = m.Old;

            MERGE calc.CalculationRun AS t
            USING (SELECT r.*, d.Id AS NewDocumentId
                     FROM calc.CalculationRun AS r CROSS JOIN #doc AS d
                    WHERE r.DocumentId = @doc AND r.Status = N'Current') AS s
               ON 1 = 0
             WHEN NOT MATCHED THEN
                  INSERT (ProjectId, DocumentId, PeriodKey, Status, StartedAt, FinishedAt, FullAsOfUtc, InputsAsOfUtc, RegistryAsOfUtc,
                          CellChangeWatermark, InputsCellChangeWatermark, ModulesProfileJson, SourceStateJson, TriggeredByUserId)
                  VALUES (s.ProjectId, s.NewDocumentId, s.PeriodKey, s.Status, s.StartedAt, s.FinishedAt, s.FullAsOfUtc, s.InputsAsOfUtc, s.RegistryAsOfUtc,
                          s.CellChangeWatermark, s.InputsCellChangeWatermark, s.ModulesProfileJson, s.SourceStateJson, s.TriggeredByUserId)
            OUTPUT s.Id, s.NewDocumentId, inserted.Id INTO #run (Old, DocumentId, Id);
            INSERT INTO calc.CalculationResult (PeriodKey, Id, CalculationRunId, DocumentId, Kind, MethodologyVersionId, OutputCode, SourceRowKey,
                                                SubstanceEntryId, TableInstanceId, UnitId, Value)
            SELECT c.PeriodKey, NEXT VALUE FOR calc.CalculationResultSeq, u.Id, u.DocumentId, c.Kind, c.MethodologyVersionId, c.OutputCode, c.SourceRowKey,
                   c.SubstanceEntryId, i.Id, c.UnitId, c.Value
              FROM #run AS u
              JOIN calc.CalculationResult AS c ON c.CalculationRunId = u.Old
              LEFT JOIN #instance AS i ON i.PeriodKey = c.PeriodKey AND i.Old = c.TableInstanceId AND i.DocumentId = u.DocumentId;
            """,
            new SqlParameter("@doc", world.Doc.DocumentId),
            new SqlParameter("@count", count));
    }

    /// <summary>Submits February of the first sheet in every document, or approves it.</summary>
    private static async Task CloseFebruaryAsync(World world, bool approved)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, SubmittedAt, SubmittedByUserId, ApprovedAt, ApprovedByUserId)
            SELECT d.Id, {world.Doc.SheetDefId}, {Period(2)}, CASE WHEN {approved} = CAST(1 AS bit) THEN 2 ELSE 1 END, {Now}, 5,
                   CASE WHEN {approved} = CAST(1 AS bit) THEN {Now} END, CASE WHEN {approved} = CAST(1 AS bit) THEN 6 END
              FROM doc.Document AS d WHERE d.ProjectId = {world.Doc.ProjectId}
            """);
    }

    /// <summary>Tables of another template with 100 formulas each and a Rollup: every question about formulas has to pass them by.</summary>
    private async Task AddOtherFormulasAsync(int tables)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var other = await builder.BuildAsync(periodKey: Period(1), columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await db.Database.ExecuteSqlRawAsync(
            """
            SELECT TOP (@tables) IDENTITY(int, 1, 1) AS n INTO #n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            SELECT TOP (90) IDENTITY(int, 1, 1) AS n INTO #r FROM sys.all_objects;
            CREATE TABLE #t (Id int PRIMARY KEY);
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
            OUTPUT inserted.Id INTO #t (Id)
            SELECT @sheet, CONCAT(N'COST', n.n), N'{{"en":"cost"}}', 100 + n.n, 0, 0 FROM #n AS n;
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
            SELECT t.Id, CONCAT(N'F', r.n), N'{{"en":"f"}}', r.n, 6 FROM #t AS t JOIN #r AS r ON r.n <= 10;
            INSERT INTO cfg.RowDef (TableDefId, RowKey, LabelL10n, Ordinal, RowKind, CalculationRole, IsDeleted, IsReadOnly)
            SELECT t.Id, CONCAT(N'R', r.n), N'{{"en":"r"}}', r.n, 1, 0, 0, 0 FROM #t AS t CROSS JOIN #r AS r;
            INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Expression)
            SELECT c.TableDefId, 0, c.Id, N'1' FROM cfg.ColumnDef AS c JOIN #t AS t ON t.Id = c.TableDefId;
            INSERT INTO cfg.FormulaDef (TableDefId, Scope, RowDefId, Expression)
            SELECT r.TableDefId, 1, r.Id, N'1' FROM cfg.RowDef AS r JOIN #t AS t ON t.Id = r.TableDefId;
            INSERT INTO cfg.TableRelationDef (Code, SourceTableDefId, TargetTableDefId, RelationKind, MatchJson)
            SELECT CONCAT(N'COST', t.Id), CASE WHEN t.Id = x.Low THEN x.High ELSE x.Low END, t.Id, 1, N'{{}}'
              FROM #t AS t CROSS JOIN (SELECT MIN(Id) AS Low, MAX(Id) AS High FROM #t) AS x;
            """,
            new SqlParameter("@tables", tables),
            new SqlParameter("@sheet", other.SheetDefId));
    }

    private static async Task RefreshStatisticsAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await db.Database.ExecuteSqlRawAsync(string.Concat(CostTables.Split(',').Select(t => "UPDATE STATISTICS " + t + ";")));
    }

    private static async Task BindSecondColumnAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var first = await db.CalculationBindings.SingleAsync(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02");
        var second = new ColumnDef(world.Doc.TableDefId, EcrCode.Create("X2_M02"), Name("second"), 120, CellDataType.Calculated);
        second.SetMonth(true, 2);
        db.ColumnDefs.Add(second);
        await db.SaveChangesAsync();
        db.CalculationBindings.Add(new CalculationBinding(world.Doc.TableDefId, second.Id, first.MethodologyId, first.OutputCode, "{}"));
        await db.SaveChangesAsync();
    }

    /// <summary>What the settings save: the binding and the record of its change.</summary>
    private static async Task SwitchSourceAsync(World world, bool isActive, DateTime at)
    {
        await using var db = world.Builder.CreateContext();
        var binding = await db.CalculationBindings
            .Where(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02")
            .OrderBy(b => b.Id)
            .FirstAsync();
        var before = binding.IsActive;
        binding.Update(binding.MatchJson, isActive);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, OldJson, NewJson, ChangedByUserId)
            VALUES ({at}, 0, {"cfg.CalculationBinding"}, {binding.Id}, 1, N'Update',
                    {JsonSerializer.Serialize(new { isActive = before })}, {JsonSerializer.Serialize(new { isActive })}, 1)
            """);
    }


    [Fact]
    public async Task Temp_pages_of_each_statement()
    {
        int[] sizes = [1, 20, 200, 1];
        await AddOtherFormulasAsync(tables: 2);
        var all = new List<(int Run, string Step, Cost Cost)>();
        var run = 0;
        foreach (var documents in sizes)
        {
            var world = await ArrangeReadersAsync();
            await BindSecondColumnAsync(world);
            await CalculateYearAsync(world);
            await CloneDocumentAsync(world, documents - 1);
            await CloseFebruaryAsync(world, approved: false);
            await SwitchSourceAsync(world, isActive: false, Now.AddMinutes(5));
            await RefreshStatisticsAsync(world);
            run++;
            await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(10));
            await press.RefreshRegistryAsync();
            foreach (var step in new[] { "after the switch", "nothing new", "nothing new 2" })
            {
                var cost = await CostOfAsync(step, 20, () => press.RunAsync(world, Period(2)));
                all.Add((run, step, cost));
            }
        }

        foreach (var step in all.GroupBy(x => x.Step))
        {
            output.WriteLine($"## {step.Key}: " + string.Join(" | ", step.Select(x => $"{sizes[x.Run - 1]} documents: {x.Cost.Commands.Count} commands, {x.Cost.Pages} pages")));
            foreach (var statement in step.SelectMany(x => x.Cost.Statements.Select(s => (x.Run, Text: Short(s.Text), s.Pages))).GroupBy(s => s.Text)
                         .OrderByDescending(g => g.Sum(s => s.Pages)).Take(60))
            {
                output.WriteLine(string.Join(" | ", Enumerable.Range(1, sizes.Length).Select(
                    r => $"{statement.Count(s => s.Run == r)}x {statement.Where(s => s.Run == r).Sum(s => s.Pages)}")) + " | " + statement.Key);
            }
        }
    }

    private static string Short(string text)
    {
        var plain = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Replace("exec sp_executesql N'", string.Empty, StringComparison.Ordinal);
        plain = System.Text.RegularExpressions.Regex.Replace(plain.Split("',N'@")[0], @"[0-9]+", "#");
        return plain[..Math.Min(plain.Length, 260)];
    }

    private async Task<World> ArrangeReadersAsync()
    {
        var world = await ArrangeAsync();
        await ReadsAsync(world, "M02", MethodologyReadField.RecordedMarker, otherMonths: false);
        await ReadsAsync(world, "M02", "IN", otherMonths: true);
        await ReadsAsync(world, "Z", MethodologyReadField.RecordedMarker, otherMonths: false);
        await ReadsAsync(world, "Z", "X", otherMonths: true);
        await using var db = world.Builder.CreateContext();
        async Task<int> OfAsync(string output) => await db.CalculationBindings
            .Where(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == output).Select(b => b.MethodologyId).SingleAsync();
        db.MethodologyDependencies.Add(new MethodologyDependency(await OfAsync("Z"), await OfAsync("M02")));
        await db.SaveChangesAsync();
        return world;
    }

    private async Task CalculateYearAsync(World world)
    {
        for (var month = 1; month <= 3; month++)
        {
            await SetInputAsync(world, month, 10m);
        }

        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        for (var i = 0; i < 3; i++)
        {
            await harness.RunAsync(world, periodKey: null);
            await harness.RunPassesAsync(world);
        }
    }
}
