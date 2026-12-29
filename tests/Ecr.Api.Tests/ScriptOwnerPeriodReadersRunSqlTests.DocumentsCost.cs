// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.DocumentsCost.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>
/// What a switched binding and the numbers of the year cost with 1 and with many documents: commands, pages, processor time.
/// <para>
/// In CI: 20 documents; checked are the number of commands and how many pages more a document costs. To measure, set
/// <c>ECR_PERF_READERS=1000</c> (documents) and run this one test with <c>--logger "console;verbosity=detailed"</c>: it works in a database of its own with 100,000 formulas, which stays on the server, and prints a table.
/// The login needs the right to create a database and an event session (sysadmin). The test writes its event files (<c>ecr_cost_*.xel</c>) to the log
/// folder of the server and leaves them there.
/// </para>
/// </content>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string CostTables =
        "doc.Document,doc.TableInstance,doc.TableRow,doc.CellValue,wf.ApprovalState,calc.CalculationRun,calc.CalculationResult,"
        + "cfg.TableDef,cfg.ColumnDef,cfg.RowDef,cfg.FormulaDef,cfg.TableRelationDef,cfg.CalculationBinding,aud.StructureChange";

    /// <summary>Commands worth a line of their own: a name and a part of the text.</summary>
    private static readonly (string Name, string Part)[] Known =
    [
        ("results that are gone (F57)", "c.m IS NULL"),
        ("switched columns (F39)", "AS told"),
        ("submitted months of a switch", "AS IsOne"),
        ("tables with numbers of the year (F51, F52)", "[cfg].[TableRelationDef]"),
        ("setup of a run", SetupPart),
    ];

    private const string SetupPart = "AS Setup";

    /// <summary>
    /// The setup of a run: the months of one project, and the tables, bindings and methodologies of one document that has three tables. By seeks it is
    /// about 90 pages. Next to the 250 projects of the other tests it was 14,000 to 30,000: it read the months of every project, for every version again.
    /// </summary>
    private const long PagesOfTheSetup = 500;

    /// <summary>The same with a new plan: to make it the server reads about 2,000 pages of its own tables and statistics.</summary>
    private const long PagesOfTheSetupWithItsPlan = 5_000;

    private sealed record Statement(string Text, long Pages, long CpuMicroseconds);

    /// <summary>What a step cost, and how many pages more it may read for every further document (<c>PagesPerDocument</c>).</summary>
    private sealed record Cost(
        string Name, int PagesPerDocument, IReadOnlyList<string> Commands, IReadOnlyList<Statement> Statements, long Milliseconds)
    {
        public long Pages => Statements.Sum(s => s.Pages);
    }

    /// <summary>The same step reads some pages more or fewer each time: the server takes another plan or refreshes its statistics.</summary>
    /// <remarks>
    /// What it does not see, on purpose: 10 to 20 pages more for a document inside one statement. With 20 documents that is less than the server's own chance; the limit
    /// is about 125 pages a document in a run and 165 in the switch. The usual fault, one more command for a document, is caught by the strict count of the commands.
    /// </remarks>
    private const long PagesOfChance = 2_000;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-documents-cost")]
    public async Task The_commands_of_a_switch_and_of_a_return_do_not_grow_with_the_documents()
    {
        var measured = int.TryParse(Environment.GetEnvironmentVariable("ECR_PERF_READERS"), NumberStyles.None, CultureInfo.InvariantCulture, out var many)
                       && many > 1;
        var tests = this;
        if (measured)
        {
            var own = SqlServerFixture.WithOwnDatabase("_cost" + DateTime.UtcNow.ToString("MMddHHmmss", CultureInfo.InvariantCulture));
            await own.InitializeAsync();
            tests = new ScriptOwnerPeriodReadersRunSqlTests(own, output);
            output.WriteLine($"Database {own.DatabaseName}. It stays on the server; drop it by hand after reading.");
        }

        var documents = measured ? many : 20;
        await tests.AddOtherFormulasAsync(tables: measured ? 1000 : 2); // Before both, so that only the number of documents differs.
        List<Cost> one = [.. await tests.CostsAsync(1), .. await tests.CostsOfAnApprovedSheetAsync(1)];
        List<Cost> all = [.. await tests.CostsAsync(documents), .. await tests.CostsOfAnApprovedSheetAsync(documents)];

        // F151: each measurement leaves a project in the database and the next one reads a little more for it, whatever its own size: one document measured
        // after 200 read more pages than the 200 did. So one document is measured again after the many: the age of the
        // database is not taken for the price of a document.
        List<Cost> oneAgain = [.. await tests.CostsAsync(1), .. await tests.CostsOfAnApprovedSheetAsync(1)];

        Print(1, one);
        Print(documents, all);
        Print(1, oneAgain);
        var setups = one.Concat(all).Concat(oneAgain).SelectMany(c => c.Statements.Where(s => s.Text.Contains(SetupPart, StringComparison.Ordinal))
            .Select(s => (c.Name, s.Pages))).ToList();
        Assert.True(setups.Count >= 12, $"four runs, with 1, with {documents} and with 1 document again, asked for the setup {setups.Count} times");
        Assert.All(setups, s => Assert.True(
            s.Pages <= PagesOfTheSetupWithItsPlan,
            $"{s.Name}: the setup of one document cost {s.Pages} pages, allowed {PagesOfTheSetupWithItsPlan}: it reads what belongs to others"));
        var (cheapest, pages) = setups.MinBy(s => s.Pages);
        Assert.True(
            pages <= PagesOfTheSetup, $"{cheapest}: the setup of one document cost {pages} pages with a kept plan, allowed {PagesOfTheSetup}: {string.Join(", ", setups)}");
        for (var i = 0; i < one.Count; i++)
        {
            Assert.True(
                all[i].Commands.Count <= one[i].Commands.Count,
                $"{one[i].Name}: {one[i].Commands.Count} commands with 1 document, {all[i].Commands.Count} with {documents}\n"
                + string.Join("\n--\n", all[i].Commands));
            var more = PagesOfChance + ((documents - 1L) * one[i].PagesPerDocument);
            // The server may take a cheaper plan before the last measurement only: 40,612 pages with 1 document, 40,556 with 20, 36,834 with 1 again. Then
            // each statement is compared with the dearer of its two measurements of one document. A statement that grows with the documents is dearer than both.
            var grown = GrownPages(all[i], one[i], oneAgain[i]);
            Assert.True(
                all[i].Pages <= oneAgain[i].Pages + more || grown <= more,
                $"{one[i].Name}: {one[i].Pages} pages with 1 document, {all[i].Pages} with {documents}, {oneAgain[i].Pages} with 1 again, "
                + $"by statement {grown} more, allowed {more} more");
        }
    }

    /// <summary>The pages of the statements that cost more than in either of the two others; what became cheaper does not make up for it.</summary>
    private static long GrownPages(Cost many, Cost one, Cost oneAgain)
    {
        var first = ByStatement(one);
        var last = ByStatement(oneAgain);
        return ByStatement(many).Sum(s => Math.Max(0, s.Value - Math.Max(first.GetValueOrDefault(s.Key), last.GetValueOrDefault(s.Key))));

        // The text without the values of its parameters and without other numbers.
        static Dictionary<string, long> ByStatement(Cost cost)
            => cost.Statements
                .GroupBy(s => Regex.Replace(s.Text.Split("',N'@", 2)[0], "[0-9]+", "#"), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Sum(s => s.Pages), StringComparer.Ordinal);
    }

    /// <summary>
    /// What the comparison by statement still sees: a read for every document in one statement, also while another statement became cheaper.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-documents-cost")]
    [InlineData(4_100, 4_100, 100, 57, 57)]    // The plan got cheaper before the last measurement: only the read of the documents counts.
    [InlineData(4_100, 100, 100, 57, 57)]      // It got cheaper before: that hides nothing.
    [InlineData(100, 4_100, 100, 0, 4_000)]    // Dearer than both: that is growth.
    public void Growth_of_a_statement_is_not_hidden_by_another(long first, long many, long last, long read, long expected)
    {
        Assert.Equal(expected, GrownPages(Of(many, 10 + read), Of(first, 10), Of(last, 10)));

        static Cost Of(long plan, long documents) => new(
            "step", 0, [],
            [new("exec sp_executesql N'SELECT 2099 AS Y',N'@p0 bigint',@p0=" + plan, plan, 0), new("SELECT D FROM doc.Document", documents, 0)], 0);
    }

    /// <summary>
    /// The server's own usage report ran in the test database during a measurement and cost 2,235 pages. Counted is what this process sent, whatever
    /// the name of its application (each host has its own) and however old its connection is.
    /// Mutations: no condition on the client in the event session - red, the foreign text is there; a condition on the application name - red, one
    /// of the own texts is missing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-documents-cost")]
    public async Task A_statement_of_another_program_is_not_counted()
    {
        const string first = "SELECT COUNT_BIG(*) AS OwnFirst FROM sys.all_objects";
        const string second = "SELECT COUNT_BIG(*) AS OwnSecond FROM sys.all_objects";
        await using var before = new SqlConnection(sql.ConnectionString); // Open before the measurement starts, like one of the pool.
        await before.OpenAsync();
        await using var host = new SqlConnection(
            new SqlConnectionStringBuilder(sql.ConnectionString) { ApplicationName = "Another host of the test" }.ConnectionString);
        // A client on another machine: a test cannot give itself another process id.
        await using var foreign = new SqlConnection(
            new SqlConnectionStringBuilder(sql.ConnectionString) { WorkstationID = "NOT-THE-TEST", ApplicationName = "Usage report" }.ConnectionString);

        var cost = await CostOfAsync("own statements beside a foreign one", 0, async () =>
        {
            await RunAsync(before, first);
            await RunAsync(foreign, "SELECT COUNT_BIG(*) AS ForeignReport FROM sys.all_columns");
            await RunAsync(host, second);
        });

        Assert.Equal([first, second], cost.Statements.Select(s => s.Text).Order(StringComparer.Ordinal));

        static async Task RunAsync(SqlConnection connection, string text)
        {
            if (connection.State != System.Data.ConnectionState.Open)
            {
                await connection.OpenAsync();
            }

            await using var command = connection.CreateCommand();
            command.CommandText = text;
            await command.ExecuteScalarAsync();
        }
    }

    /// <summary>
    /// The limit of parallel plans of the server is kept for ten minutes and then read again, by whichever command comes next. In a part of the run that
    /// lasts longer that fell between the measurement with one document and the one with twenty: 154 commands and 155.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-documents-cost")]
    public async Task A_setting_of_the_server_read_again_is_not_counted()
    {
        const string own = "SELECT COUNT_BIG(*) AS OwnOnly FROM sys.all_objects";

        var cost = await CostOfAsync("own statement beside the setting", 0, async () =>
        {
            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync();
            Assert.NotNull(await StaleMapQueryHintInterceptor.ReadServerDopAsync(connection, null, CancellationToken.None));
            await using var command = connection.CreateCommand();
            command.CommandText = own;
            await command.ExecuteScalarAsync();
        });

        Assert.Equal([own], cost.Commands);
    }

    /// <summary>The same steps with <paramref name="documents"/> documents of one template, their February submitted.</summary>
    private async Task<List<Cost>> CostsAsync(int documents)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheYear, Library.None);
        await BindSecondColumnAsync(world);
        await CalculateYearAsync(world);
        await CloneDocumentAsync(world, documents - 1);
        await CloseFebruaryAsync(world, approved: false);
        await SwitchSourceAsync(world, isActive: false, Now.AddMinutes(5));
        await RefreshStatisticsAsync(world);

        var costs = new List<Cost>();
        BindingNumbersQuestion question;
        await using (var db = world.Builder.CreateContext())
        {
            question = await db.CalculationBindings.AsNoTracking()
                .Where(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == "M02")
                .OrderBy(b => b.Id)
                .Select(b => new BindingNumbersQuestion(b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, false))
                .FirstAsync();
        }

        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true);
        await press.RefreshRegistryAsync();
        foreach (var turn in new[] { "first", "again" })
        {
            costs.Add(await CostOfAsync($"save of the switch, marks of submitted months, {turn}", 60, async () =>
            {
                await using var db = world.Builder.CreateContext();
                var marked = await new BindingMonthStore(db).NoteSubmittedAsync(question, Now.AddMinutes(6), CancellationToken.None);
                Assert.Equal(documents, marked.Count);
            }));
        }

        string key;
        await using (var db = world.Builder.CreateContext())
        {
            var code = Code("IN", 2);
            key = (await db.ColumnDefs.Where(c => c.TableDefId == world.Doc.TableDefId && c.Code == code).Select(c => c.Id).SingleAsync())
                .ToString(CultureInfo.InvariantCulture);
        }

        var conditions = new ChangedCondition("{}", JsonSerializer.Serialize(new Dictionary<string, string> { [key] = "no such value" }));
        costs.Add(await CostOfAsync("save of another condition, marks of submitted months", 150, async () =>
        {
            await using var db = world.Builder.CreateContext();
            var marked = await new BindingMonthStore(db)
                .NoteSubmittedAsync(question with { Conditions = conditions }, Now.AddMinutes(6), CancellationToken.None);
            Assert.Equal(documents, marked.Count);
        }));

        costs.Add(await CostOfAsync("run of February of one document, after the switch", 20, () => press.RunAsync(world, Period(2))));
        Assert.Contains(costs[^1].Commands, c => c.Contains("AS told", StringComparison.Ordinal));
        costs.Add(await CostOfAsync("run of February of one document, nothing new", 20, () => press.RunAsync(world, Period(2))));

        await AddYearFormulaAsync(world);
        await RefreshStatisticsAsync(world);
        List<CalculationTarget> targets;
        await using (var db = world.Builder.CreateContext())
        {
            targets = (await db.Documents.AsNoTracking().Where(d => d.ProjectId == world.Doc.ProjectId).Select(d => d.Id).ToListAsync())
                .ConvertAll(id => new CalculationTarget(id, Key(1)));
        }

        foreach (var turn in new[] { "first", "again" })
        {
            costs.Add(await CostOfAsync($"numbers of the year of all documents, {turn}", 40, async () =>
            {
                var open = await press.UseAsync(s => s.GetRequiredService<IRowMonthAnchors>().WithOpenRowsAsync(targets, null, CancellationToken.None));
                Assert.Equal(documents, open.Count);
            }));
        }

        costs.Add(await CostOfAsync("return of February of one document", 20, () => press.UseAsync(async s =>
        {
            var database = s.GetRequiredService<EcrDbContext>().Database;
            await database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await database.BeginTransactionAsync();
                await s.GetRequiredService<IUnlockedMonthRecalculation>().MarkAsync(
                    new UnlockedMonths(world.Doc.ProjectId, world.Doc.DocumentId, [Period(2)], new ReturnedSheet(world.Doc.SheetDefId, Now.AddMinutes(1))),
                    CancellationToken.None);
                await transaction.CommitAsync();
            });
            return true;
        })));
        Assert.Contains(costs[^1].Commands, c => c.Contains("[cfg].[TableRelationDef]", StringComparison.Ordinal));
        return costs;
    }

    /// <summary>
    /// A run of February changes a number that an approved sheet of the same month reads. <paramref name="documents"/> documents have such a sheet; the
    /// run is of one.
    /// </summary>
    private async Task<List<Cost>> CostsOfAnApprovedSheetAsync(int documents)
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.PerMonthCopies);
        var (other, source) = await OtherSheetInFebruaryAsync(world, reader: "Sum(Src.Q[period.Month])", dependent: true);
        await CloneDocumentAsync(world, documents - 1);
        await CloseFebruaryAsync(world, approved: true);
        await PublishVersionAsync(world, source, "Q02", $"rows from {other.Code};\noutput Q02: kg = row.V[period.Month] * 6;");
        await RefreshStatisticsAsync(world);

        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(10), running: true);
        await press.RefreshRegistryAsync();
        var changed = await CostOfAsync("run of February beside an approved sheet, its number changes", 20, () => press.RunAsync(world, Period(2)));
        Assert.Contains(changed.Commands, c => c.Contains("INSERT aud.StructureChange", StringComparison.Ordinal));
        Assert.Equal([Period(2)], await MarkedAsync(world));
        return [changed, await CostOfAsync("run of February beside an approved sheet, nothing new", 20, () => press.RunAsync(world, Period(2)))];
    }

    private void Print(int documents, IReadOnlyList<Cost> costs)
    {
        output.WriteLine(string.Empty);
        output.WriteLine($"{documents} document(s)");
        output.WriteLine("commands |      pages |    CPU ms |  clock ms | what");
        foreach (var cost in costs)
        {
            PrintLine(cost.Commands.Count, cost.Statements, cost.Milliseconds.ToString(CultureInfo.InvariantCulture), cost.Name);
            foreach (var (name, part) in Known)
            {
                var found = cost.Statements.Where(s => s.Text.Contains(part, StringComparison.Ordinal)).ToList();
                if (found.Count > 0)
                {
                    PrintLine(found.Count, found, string.Empty, "  of them " + name);
                }
            }

            foreach (var dear in cost.Statements.OrderByDescending(s => s.Pages).Take(3))
            {
                var text = Regex.Replace(dear.Text, @"\s+", " ");
                PrintLine(1, [dear], string.Empty, "  dearest: " + text[..Math.Min(text.Length, 140)]);
            }
        }
    }

    private void PrintLine(int commands, IReadOnlyList<Statement> statements, string milliseconds, string name)
    {
        var cpu = statements.Sum(s => s.CpuMicroseconds) / 1000.0;
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture, $"{commands,8} | {statements.Sum(s => s.Pages),10} | {cpu,9:F1} | {milliseconds,9} | {name}"));
    }

    /// <summary>
    /// Commands from the client, pages and processor time from an event session of the server: only of statements this process sent
    /// (<see cref="StartWatchingAsync"/>).
    /// </summary>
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
                       // The setting of the server is read again every ten minutes, whatever is measured: it belongs to no step.
                       var counted = CountedRun.Value && command.CommandText != StaleMapQueryHintInterceptor.ServerDopSql;
                       if (counted)
                       {
                           seen.Enqueue(command.CommandText);
                       }

                       return counted;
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

    /// <remarks>
    /// The process is named the way the server sees it: by the computer and the process id of this very connection. All pools and hosts of the test
    /// share them; the application name differs between the hosts. A child process of a worker would not be counted; no measured step starts one.
    /// </remarks>
    private async Task StartWatchingAsync(string session)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DECLARE @where nvarchar(1000) = (
                SELECT CONCAT(N' (WHERE sqlserver.database_id = ', DB_ID(), N' AND sqlserver.client_pid = ', me.host_process_id,
                              N' AND sqlserver.client_hostname = N', QUOTENAME(me.host_name, N''''), N')')
                  FROM sys.dm_exec_sessions AS me WHERE me.session_id = @@SPID);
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

    /// <summary>A formula of the row in the table of the documents, so it has numbers of the year.</summary>
    private static async Task AddYearFormulaAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO cfg.FormulaDef (TableDefId, Scope, RowDefId, Expression)
            SELECT TOP (1) r.TableDefId, 1, r.Id, N'1' FROM cfg.RowDef AS r WHERE r.TableDefId = {world.Doc.TableDefId} AND r.IsDeleted = 0 ORDER BY r.Id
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
}
