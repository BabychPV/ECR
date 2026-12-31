using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.DataGen;

/// <summary>
/// F429: the mass recalculation of a year, measured on invented data. <c>--mass-build</c> makes the documents, <c>--mass-run</c> presses
/// "recalculate the project" for all of them and prints what it cost. Both are called by <c>tools/perf/mass-year.ps1</c>, which owns the database and
/// the processes.
/// </summary>
/// <remarks>
/// Structure, documents and numbers are written as <see cref="Program"/> writes them (entities and the bulk loader); what the product derives -
/// published versions, links between methodologies, registries and tables, order of formulas - comes from its own publications over HTTP.
/// </remarks>
internal static class MassYear
{
    private const string UserName = "mass.operator";
    private const string Registry = "MASS_FACTOR";
    private const string Permit = "MASS_PERMIT";
    private const string UnitCode = "kg";

    private static readonly string[] OperatorRoles = ["MASS"];

    private static readonly string[] OperatorPermissions =
    [
        "Template.View", "Template.Edit", "Template.Publish", "Document.View", "Document.ViewAll", "Project.Manage",
        "Period.Configure", "Calculation.View", "Calculation.Edit", "Calculation.Publish", "Calculation.Recalculate", "Security.ManageRoles", "System.ViewHealth",
    ];

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>One kind of document.</summary>
    /// <param name="Name">Letter in the codes.</param>
    /// <param name="Documents">Documents of the kind.</param>
    /// <param name="Templates">Templates they are spread over.</param>
    /// <param name="Tables">Tables of a template.</param>
    /// <param name="Rows">Rows of a table.</param>
    private sealed record Kind(string Name, int Documents, int Templates, int Tables, int Rows);

    /// <summary>Runs a mode of the measurement.</summary>
    /// <param name="args">Command line.</param>
    /// <returns>Exit code; <c>null</c> - the command line is not for this class.</returns>
    public static async Task<int?> TryRunAsync(string[] args)
    {
        if (!args.Contains("--mass-build") && !args.Contains("--mass-run"))
        {
            return null;
        }

        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var o = new Arguments(args);
        using var http = new Client(new Uri(o.Text("url", "http://localhost:5099")));
        if (args.Contains("--mass-build"))
        {
            await BuildAsync(o, http).ConfigureAwait(false);
            return 0;
        }

        return await MeasureAsync(o, http).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- build

    private static async Task BuildAsync(Arguments o, Client http)
    {
        var documents = o.Number("documents", 150);
        var medium = Math.Max(0, (documents - 1) * o.Number("medium-percent", 30) / 100);
        var spread = o.Number("templates", 5);
        List<Kind> kinds =
        [
            new("L", Math.Min(1, documents), 1, o.Number("large-tables", 60), o.Number("large-rows", 25)),
            new("M", medium, Math.Min(spread, medium), o.Number("medium-tables", 12), o.Number("medium-rows", 15)),
            new("S", documents - 1 - medium, Math.Min(spread, documents - 1 - medium), o.Number("small-tables", 3), o.Number("small-rows", 8)),
        ];

        await OperatorAsync(http, o).ConfigureAwait(false);
        await using var db = Context(o.Connection);
        var unit = await db.Units.Where(u => u.Code == UnitCode).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        await RegistryAsync(db, Registry, 20, months: false, o.Year).ConfigureAwait(false);
        await RegistryAsync(db, Permit, 20, months: true, o.Year).ConfigureAwait(false);

        // Open the whole year, whatever day the measurement runs: the job of the period states closes nothing.
        var policy = new PeriodPolicy(EcrCode.Create("MASS_OPEN"), -800, 800, 900, 900);
        db.Add(policy);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var random = new Random(20261231);
        var loader = new BulkCellLoader(o.Connection, batchSize: 10_000);
        foreach (var kind in kinds.Where(k => k.Documents > 0))
        {
            for (var t = 1; t <= kind.Templates; t++)
            {
                var shape = await TemplateAsync(db, http, kind, t, unit, policy, o).ConfigureAwait(false);
                for (var d = t; d <= kind.Documents; d += kind.Templates)
                {
                    await DocumentAsync(db, loader, shape, $"{kind.Name}-{d:D4}", o.Year, random).ConfigureAwait(false);
                }

                Say($"{kind.Name}{t}: {shape.Tables.Count} tables, {kind.Rows} rows each");
            }
        }

        await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_updatestats").ConfigureAwait(false);
        Say($"{await db.Documents.CountAsync().ConfigureAwait(false)} documents, {await db.CellValues.CountAsync().ConfigureAwait(false)} cells, "
            + $"{await db.CalculationBindings.CountAsync().ConfigureAwait(false)} bindings, {await db.MethodologyVersions.CountAsync().ConfigureAwait(false)} versions");
    }

    /// <summary>The first user has only the rights to pass the system on: a role with the rights of this measurement and a user who has it.</summary>
    private static async Task OperatorAsync(Client http, Arguments o)
    {
        var issued = "Aa1-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        await http.LoginAsync("bootstrap", Secret("ECR_Bootstrap__Password")).ConfigureAwait(false);
        await http.SendAsync(HttpMethod.Post, "/api/v1/auth/change-password", new { currentPassword = Secret("ECR_Bootstrap__Password"), newPassword = issued }).ConfigureAwait(false);
        await http.LoginAsync("bootstrap", issued).ConfigureAwait(false);
        await http.SendAsync(HttpMethod.Post, "/api/v1/roles", new
        {
            code = "MASS",
            nameL10n = new Dictionary<string, string> { ["en"] = "Mass measurement" },
            permissionCodes = OperatorPermissions,
        }).ConfigureAwait(false);
        await http.SendAsync(HttpMethod.Post, "/api/v1/users", new
        {
            userName = UserName, provider = "Local", sid = (string?)null, displayName = "Mass measurement", initialPassword = issued, roleCodes = OperatorRoles,
        }).ConfigureAwait(false);
        await http.LoginAsync(UserName, issued).ConfigureAwait(false);
        await http.SendAsync(HttpMethod.Post, "/api/v1/auth/change-password", new { currentPassword = issued, newPassword = Secret("ECR_MASS_PASSWORD") }).ConfigureAwait(false);
        await http.LoginAsync(UserName, Secret("ECR_MASS_PASSWORD")).ConfigureAwait(false);
    }

    /// <summary>A registry of factors; with months - a row per month that is in force only then, as the limits of a permit are.</summary>
    private static async Task RegistryAsync(EcrDbContext db, string code, int entries, bool months, int year)
    {
        await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var registry = new RegistryDef(EcrCode.Create(code), Name(code), isTemporal: months);
        db.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var factor = new RegistryFieldDef(registry.Id, EcrCode.Create("FACTOR"), Name("factor"), CellDataType.Decimal, 1);
        var key = new RegistryFieldDef(registry.Id, EcrCode.Create("CODE"), Name("code"), CellDataType.String, 2);
        key.Update(Name("code"), 2, isRequired: true);
        db.AddRange(factor, key);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.Add(new RegistryKeyDef(registry.Id, EcrCode.Create("PK"), Name("key"), [key], isPrimary: true, ignoreCase: true, 1, now));
        for (var e = 1; e <= entries; e++)
        {
            for (var m = 1; m <= (months ? 12 : 1); m++)
            {
                var entry = new RegistryEntry(registry.Id, EcrCode.Create(months ? Invariant($"E{e}_{m}") : Invariant($"E{e}")), Name("entry"), 1, now);
                entry.SetOrdinal((e * 12) + m);
                if (months)
                {
                    entry.SetValidity(new DateOnly(year, m, 1), new DateOnly(year, m, DateTime.DaysInMonth(year, m)));
                }

                db.Add(entry);
                await db.SaveChangesAsync().ConfigureAwait(false);
                var number = new RegistryValue(entry.Id, factor.Id);
                number.Set(CellDataType.Decimal, 1m + (e / 100m) + (m / 1000m), null);
                var text = new RegistryValue(entry.Id, key.Id);
                text.Set(CellDataType.String, Invariant($"E{e}"), null);
                db.AddRange(number, text);
            }
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }

    private sealed record TableOf(int Id, string Code, int KindColumn, IReadOnlyList<int> Inputs, int Rows);

    private sealed record Shape(int ProjectId, int SheetId, IReadOnlyList<TableOf> Tables);

    /// <summary>
    /// A template with a methodology per table: it reads both registries and gives four results, two of them in columns. The second half of the tables
    /// also reads the results of the table before.
    /// </summary>
    private static async Task<Shape> TemplateAsync(EcrDbContext db, Client http, Kind kind, int number, int unit, PeriodPolicy policy, Arguments o)
    {
        var now = DateTime.UtcNow;
        var tag = Invariant($"{kind.Name}{number}");
        var template = new Template(EcrCode.Create("MASS_" + tag), Name("Mass " + tag), 1, now);
        db.Add(template);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, now);
        db.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S" + tag), Name("Sheet"), 1);
        db.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var tables = new List<TableOf>();
        var results = new List<(ColumnDef Column, string Output)[]>();
        for (var t = 1; t <= kind.Tables; t++)
        {
            var table = new TableDef(sheet.Id, EcrCode.Create(Invariant($"{tag}_T{t}")), Name(Invariant($"Table {t}")), t, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.Add(table);
            await db.SaveChangesAsync().ConfigureAwait(false);
            for (var r = 1; r <= kind.Rows; r++)
            {
                db.Add(new RowDef(table.Id, RowKey.Create(Invariant($"R{r}")), r, Name(Invariant($"Row {r}")), RowKind.Item));
            }

            ColumnDef Column(string code, int ordinal, CellDataType type)
            {
                var column = new ColumnDef(table.Id, EcrCode.Create(code), Name(code), ordinal, type);
                if (type != CellDataType.String)
                {
                    column.SetUnit(unit);
                }

                db.Add(column);
                return column;
            }

            var what = Column("KIND", 1, CellDataType.String);
            ColumnDef[] inputs = [Column("A", 2, CellDataType.Decimal), Column("B", 3, CellDataType.Decimal), Column("C", 4, CellDataType.Decimal)];
            var sum = Column("SUM", 5, CellDataType.Formula);
            (ColumnDef, string)[] outputs = [(Column("MASS1", 6, CellDataType.Calculated), "O1"), (Column("MASS2", 7, CellDataType.Calculated), "O2")];
            await db.SaveChangesAsync().ConfigureAwait(false);
            var formula = new FormulaDef(table.Id, FormulaScope.Column, "[A] + [B] * [C]", ExpressionDialect.Template);
            formula.AssignColumn(sum.Id);
            formula.SetEvaluationOrder(t);
            db.Add(formula);
            await db.SaveChangesAsync().ConfigureAwait(false);
            tables.Add(new TableOf(table.Id, table.Code, what.Id, [.. inputs.Select(i => i.Id)], kind.Rows));
            results.Add(outputs);
        }

        db.ChangeTracker.Clear();
        for (var t = 0; t < tables.Count; t++)
        {
            var before = t > tables.Count / 2 ? tables[t - 1] : null;
            await MethodologyAsync(http, Invariant($"{tag}_M{t + 1}"), Script(tables[t], before, (t % 20) + 1), results[t], o.Year).ConfigureAwait(false);
        }

        await http.SendAsync(HttpMethod.Post, $"/api/v1/template-versions/{version.Id}/publish", new { reason = "Mass measurement" }).ConfigureAwait(false);

        var project = new Project(
            EcrCode.Create("MASS_P" + tag), Name("Mass " + tag), new DateOnly(o.Year, 1, 1), new DateOnly(o.Year, 12, 31),
            version.Id, PeriodKind.Monthly, policy.Id, "Asia/Aqtau");
        db.Add(project);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(project.TimeZoneId);
        for (var month = 1; month <= 12; month++)
        {
            var period = new Period(
                project.Id, PeriodKey.Create(o.Year, month), (byte)month, new DateOnly(o.Year, month, 1),
                new DateOnly(o.Year, month, DateTime.DaysInMonth(o.Year, month)));
            period.RecomputeBoundaries(policy, zone);
            period.AdvanceTo(PeriodState.Open, now);
            db.Add(period);
        }

        project.Activate(now);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.ChangeTracker.Clear();
        return new Shape(project.Id, sheet.Id, tables);
    }

    private static string Script(TableOf table, TableOf? before, int entry)
    {
        var text = new StringBuilder(Invariant($"rows from {table.Code} where row.KIND == \"gas\";\n"));
        if (before is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"table Before = {before.Code};\n");
        }

        return text
            .Append(CultureInfo.InvariantCulture, $"var f = REGFIELD(REGFIND(\"{Registry}\", \"E{entry}\"), \"FACTOR\");\n")
            .Append(CultureInfo.InvariantCulture, $"var p = REGFIELD(REGFIND(\"{Permit}\", \"E{entry}\"), \"FACTOR\");\n")
            .Append(CultureInfo.InvariantCulture, $"output O1: {UnitCode} = row.A * f + row.B * p;\n")
            .Append(CultureInfo.InvariantCulture, $"output O2: {UnitCode} = row.C * f{(before is null ? string.Empty : " + Sum(Before.MASS1) / 1000")};\n")
            .ToString();
    }

    private static async Task MethodologyAsync(Client http, string code, string text, (ColumnDef Column, string Output)[] results, int year)
    {
        var id = (await http.SendAsync(HttpMethod.Post, "/api/v1/methodologies", new
        {
            code, nameL10n = new Dictionary<string, string> { ["en"] = code }, kind = 0, group = (string?)null,
        }).ConfigureAwait(false)).GetProperty("id").GetInt32();
        var version = (await http.SendAsync(HttpMethod.Post, $"/api/v1/methodologies/{id}/versions", new
        {
            versionNumber = "1.0", copyFromVersionId = (int?)null, level = "Configuration", engine = "Script",
        }).ConfigureAwait(false)).GetProperty("id").GetInt32();
        var saved = await http.SendAsync(HttpMethod.Put, $"/api/v1/methodologies/{id}/versions/{version}/script", new { text }).ConfigureAwait(false);
        if (saved.GetProperty("diagnostics").GetArrayLength() > 0)
        {
            throw new InvalidOperationException($"{code}: {saved.GetProperty("diagnostics")}\n{text}");
        }

        foreach (var (column, output) in results)
        {
            await http.SendAsync(HttpMethod.Put, $"/api/v1/methodologies/{id}/bindings/{column.Id}/{output}", new { matchJson = "{}", isActive = true }).ConfigureAwait(false);
        }

        await http.SendAsync(HttpMethod.Post, $"/api/v1/methodologies/{id}/versions/{version}/publish", new
        {
            changeReason = "Mass measurement", effectiveFrom = Invariant($"{year}-01-01"),
        }).ConfigureAwait(false);
    }

    private static async Task DocumentAsync(EcrDbContext db, BulkCellLoader loader, Shape shape, string key, int year, Random random)
    {
        var now = DateTime.UtcNow;
        var document = new Document(shape.ProjectId, "MASS-" + key, 1, now);
        document.IncludeSheet(shape.SheetId);
        db.Add(document);
        await db.SaveChangesAsync().ConfigureAwait(false);
        for (var month = 1; month <= 12; month++)
        {
            var period = PeriodKey.Create(year, month);
            var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", shape.Tables.Count, CancellationToken.None).ConfigureAwait(false);
            var row = await loader.ReserveIdsAsync("doc.TableRowSeq", shape.Tables.Sum(t => t.Rows), CancellationToken.None).ConfigureAwait(false);
            var cells = new List<CellRecord>();
            foreach (var table in shape.Tables)
            {
                db.Add(new TableInstance(period, instance, document.Id, table.Id, now));
                for (var r = 1; r <= table.Rows; r++)
                {
                    db.Add(new TableRow(period, row, instance, RowKey.Create(Invariant($"R{r}")), r, now));
                    cells.Add(new CellRecord(
                        new CellAddress(period, row, table.KindColumn), table.Id, new CellValueData { ValueString = r % 3 == 0 ? "oil" : "gas" }));
                    cells.AddRange(table.Inputs.Select(column => new CellRecord(
                        new CellAddress(period, row, column), table.Id,
                        new CellValueData { ValueNumeric = Math.Round((decimal)random.NextDouble() * 1000, 4) })));
                    row++;
                }

                instance++;
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            db.ChangeTracker.Clear();
            await loader.LoadAsync(cells, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------- run

    private static async Task<int> MeasureAsync(Arguments o, Client http)
    {
        await http.LoginAsync(UserName, Secret("ECR_MASS_PASSWORD")).ConfigureAwait(false);
        await using var db = Context(o.Connection);
        await using var sql = new SqlConnection(o.Connection);
        await sql.OpenAsync().ConfigureAwait(false);
        await QuietAsync(sql, o.Number("wait-minutes", 120)).ConfigureAwait(false);

        // The store of queries counts what the server drops from its cache too.
        var name = new SqlConnectionStringBuilder(o.Connection).InitialCatalog;
        await ExecuteAsync(sql, $"ALTER DATABASE [{name}] SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL, MAX_STORAGE_SIZE_MB = 2048, WAIT_STATS_CAPTURE_MODE = ON); ALTER DATABASE [{name}] SET QUERY_STORE CLEAR;").ConfigureAwait(false);

        var projects = await db.Projects.Where(p => p.Code.StartsWith("MASS_P")).OrderBy(p => p.Id).Select(p => p.Id).ToListAsync().ConfigureAwait(false);
        var months = 12 * await db.Documents.CountAsync().ConfigureAwait(false);
        var began = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        foreach (var project in projects)
        {
            await http.SendAsync(HttpMethod.Post, $"/api/v1/projects/{project}/recalculate", new { periodKey = (int?)null }).ConfigureAwait(false);
        }

        using var stop = new CancellationTokenSource();
        var memory = PeakOfAsync(o.Text("worker-folder", string.Empty), stop.Token);
        await QuietAsync(sql, o.Number("wait-minutes", 120)).ConfigureAwait(false);
        var wall = clock.Elapsed.TotalSeconds;
        await stop.CancelAsync().ConfigureAwait(false);
        var failed = await ScalarAsync(sql, $"SELECT COUNT(*) FROM itg.JobProgress WHERE JobId LIKE N'IRecalculationJob%' AND [State] <> 'Succeeded' AND CreatedAt >= '{began.AddSeconds(-5):yyyy-MM-ddTHH:mm:ss}'").ConfigureAwait(false);

        await ExecuteAsync(sql, "EXEC sys.sp_query_store_flush_db").ConfigureAwait(false);
        const string Stats = "sys.query_store_runtime_stats AS s JOIN sys.query_store_plan AS p ON p.plan_id = s.plan_id JOIN sys.query_store_query AS q ON q.query_id = p.query_id";
        var totals = await RowsAsync(sql, $"SELECT SUM(s.count_executions), SUM(s.count_executions * s.avg_logical_io_reads), SUM(s.count_executions * s.avg_cpu_time) / 1e6 FROM {Stats}").ConfigureAwait(false);
        var statements = Convert.ToDouble(totals[0][0], CultureInfo.InvariantCulture);
        var label = o.Text("label", "run");
        Say($"== {label}: {months} document-months, {failed} jobs not succeeded");
        Say($"wall {wall:F1} s; SQL CPU {totals[0][2]:F1} s; pages {totals[0][1]:N0}; statements {statements:N0} = {statements / months:F1} per document-month; peak memory of the workers {await memory.ConfigureAwait(false):N0} MB");
        Say($"checksum {await ChecksumAsync(sql).ConfigureAwait(false)}");
        Say("waits, s: " + string.Join(", ", (await RowsAsync(sql, "SELECT TOP (8) w.wait_category_desc, SUM(w.total_query_wait_time_ms) / 1000.0 FROM sys.query_store_wait_stats AS w GROUP BY w.wait_category_desc ORDER BY 2 DESC").ConfigureAwait(false)).Select(r => $"{r[0]} {r[1]:F1}")));
        Say("dearest statements: runs, s, CPU s, pages, text");
        foreach (var r in await RowsAsync(sql, $"""
            SELECT TOP (10) SUM(s.count_executions), SUM(s.count_executions * s.avg_duration) / 1e6, SUM(s.count_executions * s.avg_cpu_time) / 1e6,
                   SUM(s.count_executions * s.avg_logical_io_reads), LEFT(MIN(t.query_sql_text), 4000)
              FROM {Stats} JOIN sys.query_store_query_text AS t ON t.query_text_id = q.query_text_id
             GROUP BY q.query_hash ORDER BY 2 DESC
            """).ConfigureAwait(false))
        {
            var text = string.Join(' ', ((string)r[4]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            Say($"{r[0],9} {r[1],8:F1} {r[2],8:F1} {r[3],14:N0}  {text[..Math.Min(170, text.Length)]}");
        }

        return failed == 0 ? 0 : 2;
    }

    /// <summary>Until no job of the queue waits or runs; jobs of a later time do not count.</summary>
    private static async Task QuietAsync(SqlConnection sql, int minutes)
    {
        var until = DateTime.UtcNow.AddMinutes(minutes);
        for (var calm = 0; calm < 5;)
        {
            var open = await ScalarAsync(sql, "SELECT COUNT(*) FROM itg.JobProgress WHERE [State] = 'Running' OR ([State] = 'Queued' AND (AvailableAt IS NULL OR AvailableAt < DATEADD(minute, 10, SYSUTCDATETIME())))").ConfigureAwait(false);
            calm = open == 0 ? calm + 1 : 0;
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException($"{open} jobs are still open after {minutes} minutes.");
            }

            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    /// <summary>SHA-256 over the present results and the calculated cells, in a fixed order: equal numbers give equal text.</summary>
    private static async Task<string> ChecksumAsync(SqlConnection sql)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long rows = 0;
        foreach (var query in new[]
        {
            """
            SELECT r.DocumentId, r.PeriodKey, v.MethodologyId, r.OutputCode, r.SourceRowKey, r.Value
              FROM calc.CalculationResult AS r JOIN calc.CalculationRun AS c ON c.Id = r.CalculationRunId AND c.[Status] = N'Current'
              JOIN calc.MethodologyVersion AS v ON v.Id = r.MethodologyVersionId
             ORDER BY 1, 2, 3, 4, 5
            """,
            """
            SELECT v.PeriodKey, v.TableRowId, v.ColumnDefId, v.ValueNumeric
              FROM doc.CellValue AS v JOIN cfg.ColumnDef AS c ON c.Id = v.ColumnDefId AND c.ColumnCode = 'SUM' ORDER BY 1, 2, 3
            """,
        })
        {
            foreach (var row in await RowsAsync(sql, query).ConfigureAwait(false))
            {
                rows++;
                hash.AppendData(Encoding.UTF8.GetBytes(string.Join('|', row.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))) + "\n"));
            }
        }

        return $"{Convert.ToHexString(hash.GetHashAndReset())[..16]} over {rows:N0} numbers";
    }

    /// <summary>The largest sum of the working sets of the processes that run from the folder of the worker.</summary>
    private static async Task<double> PeakOfAsync(string folder, CancellationToken stop)
    {
        double peak = 0;
        while (!stop.IsCancellationRequested && folder.Length > 0)
        {
            double now = 0;
            foreach (var process in Process.GetProcessesByName("Ecr.Worker"))
            {
                using (process)
                {
                    try
                    {
                        now += process.MainModule?.FileName.StartsWith(folder, StringComparison.OrdinalIgnoreCase) == true ? process.WorkingSet64 / 1048576.0 : 0;
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        // Ended meanwhile, or somebody else's process: not ours to count.
                    }
                }
            }

            peak = Math.Max(peak, now);
            await Task.Delay(1000, stop).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
        }

        return peak;
    }

    // ---------------------------------------------------------------- small things

    private static async Task<List<object[]>> RowsAsync(SqlConnection sql, string text)
    {
        await using var command = new SqlCommand(text, sql) { CommandTimeout = 600 };
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var rows = new List<object[]>();
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }

        return rows;
    }

    private static async Task<int> ScalarAsync(SqlConnection sql, string text)
        => Convert.ToInt32((await RowsAsync(sql, text).ConfigureAwait(false))[0][0], CultureInfo.InvariantCulture);

    private static async Task ExecuteAsync(SqlConnection sql, string text)
    {
        await using var command = new SqlCommand(text, sql) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static EcrDbContext Context(string connection)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connection, x => x.CommandTimeout(600)).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static string Secret(string variable)
        => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{variable} is not set.");

    private static void Say(string text) => Console.WriteLine(text);

    /// <summary><c>--name value</c> pairs.</summary>
    private sealed class Arguments(string[] args)
    {
        public string Connection => Secret("ECR_ConnectionStrings__Ecr");

        public int Year => Number("year", DateTime.UtcNow.Year);

        public string Text(string name, string otherwise)
        {
            var at = Array.IndexOf(args, "--" + name);
            return at >= 0 && at + 1 < args.Length ? args[at + 1] : otherwise;
        }

        public int Number(string name, int otherwise) => int.Parse(Text(name, otherwise.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
    }

    /// <summary>One signed-in user.</summary>
    private sealed class Client(Uri address) : IDisposable
    {
        private HttpClient _http = New(address);

        /// <summary>Signs in; the cookie of the user before is gone with its client.</summary>
        public async Task LoginAsync(string userName, string password)
        {
            _http.Dispose();
            _http = New(address);
            await SendAsync(HttpMethod.Post, "/api/v1/login/local", new { userName, password }).ConfigureAwait(false);
        }

        public async Task<JsonElement> SendAsync(HttpMethod method, string path, object body)
        {
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body, options: Web) };
            using var response = await _http.SendAsync(request).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"{method} {path}: {(int)response.StatusCode} {text}");
            }

            return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        }

        public void Dispose() => _http.Dispose();

        private static HttpClient New(Uri address)
            => new(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = address, Timeout = TimeSpan.FromMinutes(5) };
    }
}
