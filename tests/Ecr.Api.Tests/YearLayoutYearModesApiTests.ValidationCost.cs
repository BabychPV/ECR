// tests/Ecr.Api.Tests/YearLayoutYearModesApiTests.ValidationCost.cs
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

#pragma warning disable EF1002 // Constant text of an arrangement, with numbers and a tag of the test itself.

namespace Ecr.Api.Tests;

/// <summary>
/// The findings of a whole year: six sheets with a methodology and formulas each, twelve calculated months, sixty registries. What a month may add.
/// </summary>
public sealed partial class YearLayoutYearModesApiTests
{
    private const int CostSheets = 6;
    private const int CostColumns = 40;
    private const string Edited = "edited";
    private const string RegistriesChanged = "registries changed";

    /// <summary>The same, and the last of the six sheets is approved in January: the usual state for most of the year.</summary>
    private const string OneApproved = "registries changed, a sheet of January approved";

    /// <summary>How fresh the numbers are is asked once for the document and once for a sheet, whether one month is read or twelve.</summary>
    /// <remarks>
    /// Edited: every sheet asks with its own tables. Registries changed: five of the six sheets read old formulas of the sheet before and are refused for
    /// that, so only the first one asks, and only in January. The formulas fill columns of the year, which January keeps: January has no other month to ask
    /// about. February asks once more, about January (F186), and every sheet shows an old number of January; the request of the year has the months already.
    /// A sheet approved in January keeps its numbers, so February asks about that sheet itself, and about no other month (L1). Before the repairs it was a
    /// question for each sheet and month, and one more for each month: 85 and 25.
    /// </remarks>
    /// <param name="state">What happened after the run.</param>
    /// <param name="month">The month that is asked, 0 - January.</param>
    /// <param name="ofMonth">Questions about freshness for that month.</param>
    /// <param name="ofYear">Questions about freshness for the year.</param>
    [Theory]
    [InlineData(Edited, 0, 1 + CostSheets, 1 + CostSheets)]
    [InlineData(Edited, 1, 1 + CostSheets, 1 + CostSheets)]
    [InlineData(RegistriesChanged, 0, 1 + 1, 1 + 1)]
    [InlineData(RegistriesChanged, 1, 1 + 1, 1 + 1)]
    [InlineData(OneApproved, 1, 1 + 1 + 1, 1 + 1 + 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-validation-of-a-year")]
    public Task Freshness_is_asked_as_often_for_twelve_months_as_for_one(string state, int month, int ofMonth, int ofYear)
        => WithCommandsAsync(
            state,
            (one, year) =>
            {
                Assert.Equal((ofMonth, ofYear), (one.Count(AsksFreshness), year.Count(AsksFreshness)));

                // The small question about other months: only of a month that shows numbers of another one. The year has read them all.
                Assert.Equal((month == 0 ? 0 : 1, 0), (one.Count(AsksOtherMonths), year.Count(AsksOtherMonths)));
                return Task.CompletedTask;
            },
            month);

    /// <summary>
    /// Pages of all questions about freshness of one request, of a month and of a year, also when the server takes every table for one page with one row:
    /// what it estimates must not decide how it reads.
    /// </summary>
    /// <remarks>
    /// On a copy of the schema with 32,000 uses of registries by other templates, a month after an edit: 810 pages, 3 of 4 of them for the six sheets, and a
    /// year 8,100. A statement of the year alone read 24,400, also for the one month: each use of each formula was looked up by its key in each month. With
    /// twice the numbers a month has room, and one such lookup of 684 uses (2,000 pages) has none.
    /// Beside the document lie the tables of another template: the search for changes before a move began from all tables of the database and sought the journal
    /// for each of them, so the pages grew with what other tests had left (a year 66,500 to 163,000). And the columns of all templates were copied once for each
    /// sheet, to look up those of the few edited cells: 10,900 pages each time beside 5,100 columns. That plan came only after the tests of other classes, and
    /// neither 4,800 columns of another template nor counted edits brought it here: so the plan is judged as well, not the pages alone.
    /// </remarks>
    /// <param name="state">What happened after the run.</param>
    /// <param name="wrongEstimate">The server is told that the tables are empty.</param>
    /// <param name="asked">The month that is asked, 0 - January.</param>
    [Theory]
    [InlineData(Edited, false, 0)]
    [InlineData(Edited, true, 0)]
    [InlineData(RegistriesChanged, false, 0)]
    [InlineData(RegistriesChanged, true, 0)]
    [InlineData(RegistriesChanged, false, 1)]
    [InlineData(RegistriesChanged, true, 1)]
    [InlineData(OneApproved, false, 1)]
    [InlineData(OneApproved, true, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-validation-of-a-year")]
    public Task Questions_about_freshness_read_few_pages_whatever_the_server_estimates(string state, bool wrongEstimate, int asked)
        => WithCommandsAsync(state, async (month, year) =>
        {
            // Registries changed: January, which keeps the numbers of the year, asks about itself alone; February asks for the state of the two, once. It was
            // that of twelve months, about 170 pages each (F186). A registry that changed adds two pages to each question, not to each month, and the number
            // of its changed records adds none. An approved sheet of January adds the question about that sheet, not one about the other ten months (L1).
            var allowedOfMonth = asked == 0 ? 1_800 : 2_600;
            const long AllowedOfYear = 12_000;
            var other = $"OTHER{Guid.NewGuid():N}"[..20];
            try
            {
                await AddOtherTablesAsync(other).ConfigureAwait(false);
                await EstimatesAsync(wrongEstimate ? "UPDATE STATISTICS {0} WITH ROWCOUNT = 1, PAGECOUNT = 1;" : null).ConfigureAwait(false);
                var (ofMonth, ofYear) = (await PagesAsync(month).ConfigureAwait(false), await PagesAsync(year).ConfigureAwait(false));
                var numbers = $"month {ofMonth.Pages}: {ofMonth.Text}\nyear {ofYear.Pages}: {ofYear.Text}";
                output.WriteLine(numbers);
                if (ofMonth.Pages > allowedOfMonth || ofYear.Pages > AllowedOfYear)
                {
                    Assert.Fail($"{numbers}\n{await DearestPlanAsync(year).ConfigureAwait(false)}");
                }

                await AssertColumnsAreSoughtByKeyAsync(month.Concat(year).Where(AsksFreshness)).ConfigureAwait(false);
            }
            finally
            {
                if (wrongEstimate)
                {
                    await EstimatesAsync("DBCC UPDATEUSAGE (0, '{0}') WITH COUNT_ROWS, NO_INFOMSGS;").ConfigureAwait(false);
                }

                await using var db = sql.CreateContext();
                await db.Database.ExecuteSqlAsync(
                    $"""
                    DELETE c FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS t ON t.Id = c.TableDefId JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                                                     JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId JOIN cfg.Template AS o ON o.Id = v.TemplateId
                     WHERE o.Code = {other};
                    DELETE t FROM cfg.TableDef AS t JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                                                    JOIN cfg.Template AS o ON o.Id = v.TemplateId WHERE o.Code = {other};
                    DELETE s FROM cfg.SheetDef AS s JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId JOIN cfg.Template AS o ON o.Id = v.TemplateId
                     WHERE o.Code = {other};
                    DELETE v FROM cfg.TemplateVersion AS v JOIN cfg.Template AS o ON o.Id = v.TemplateId WHERE o.Code = {other};
                    DELETE FROM cfg.Template WHERE Code = {other};
                    """).ConfigureAwait(false);
            }
        }, asked);

    /// <summary>A template of 600 tables with 4,800 columns that the document does not use.</summary>
    private async Task AddOtherTablesAsync(string code)
    {
        const string Name = """{"en":"Other"}""";
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @id int;
            INSERT INTO cfg.Template (Code, NameL10n, CreatedAt, CreatedByUserId) VALUES ({code}, {Name}, '2026-01-01', 1); SET @id = SCOPE_IDENTITY();
            INSERT INTO cfg.TemplateVersion (TemplateId, Version, Status, CreatedAt, CreatedByUserId, Layout) VALUES (@id, N'1.0.0', 0, '2026-01-01', 1, 0);
            SET @id = SCOPE_IDENTITY();
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) VALUES (@id, N'S', {Name}, 1); SET @id = SCOPE_IDENTITY();
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
            SELECT @id, CONCAT(N'T', n.N), {Name}, n.N, 0, 0 FROM (SELECT TOP (600) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns) AS n;
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
            SELECT t.Id, CONCAT(N'C', n.N), {Name}, n.N, 0 FROM cfg.TableDef AS t CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8)) AS n (N) WHERE t.SheetDefId = @id;
            UPDATE STATISTICS cfg.TableDef; UPDATE STATISTICS cfg.ColumnDef;
            """).ConfigureAwait(false);
    }

    private async Task<(long Pages, string Text)> PagesAsync(List<SqlCommand> commands)
    {
        var questions = commands.Where(c => AsksFreshness(c) || AsksOtherMonths(c) || AsksSubmissions(c)).ToList();
        var (reads, replayed, _) = await PagedOpenLoadKit.LogicalReadsAsync(sql.ConnectionString, questions).ConfigureAwait(false);
        Assert.Equal(questions.Count, replayed);
        return (reads.Values.Sum(), PagedOpenLoadKit.FormatReads(reads));
    }

    /// <summary>What a red test needs to be repaired: the pages of each question, and the plan of the dearest one as it ran, one line for each operation.</summary>
    private async Task<string> DearestPlanAsync(List<SqlCommand> commands)
    {
        var questions = new List<(long Pages, string Text, SqlCommand Command)>();
        foreach (var command in commands.Where(c => AsksFreshness(c) || AsksOtherMonths(c) || AsksSubmissions(c)))
        {
            var (reads, _, _) = await PagedOpenLoadKit.LogicalReadsAsync(sql.ConnectionString, [command]).ConfigureAwait(false);
            questions.Add((reads.Values.Sum(), PagedOpenLoadKit.FormatReads(reads), command));
        }

        var dearest = questions.MaxBy(q => q.Pages);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using (var on = new SqlCommand("SET STATISTICS XML ON", connection))
        {
            await on.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var plan = new List<string>();
        dearest.Command.Connection = connection;
        await using var reader = await dearest.Command.ExecuteReaderAsync().ConfigureAwait(false);
        do
        {
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                if (reader.GetName(0).Contains("Showplan", StringComparison.Ordinal))
                {
                    plan.AddRange(XDocument.Parse(reader.GetString(0)).Descendants().Where(e => e.Name.LocalName == "RelOp").Select(OperationText));
                }
            }
        }
        while (await reader.NextResultAsync().ConfigureAwait(false));

        return string.Join('\n', questions.Select((q, n) => $"#{n} {q.Pages}: {q.Text}").Concat(plan));
    }

    /// <summary>
    /// The columns are sought by their key in every plan of these questions, and the statement binds the server to that (<c>ForceSeek</c>): a seek that the
    /// server chose itself is one that it may give up for a copy of all columns.
    /// </summary>
    private async Task AssertColumnsAreSoughtByKeyAsync(IEnumerable<SqlCommand> questions)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using (var on = new SqlCommand("SET STATISTICS XML ON", connection))
        {
            await on.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var found = 0;
        foreach (var question in questions)
        {
            question.Connection = connection;
            await using var reader = await question.ExecuteReaderAsync().ConfigureAwait(false);
            do
            {
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    if (!reader.GetName(0).Contains("Showplan", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    foreach (var read in XDocument.Parse(reader.GetString(0)).Descendants().Where(e => e.Name.LocalName == "IndexScan"
                                 && e.Elements().Any(o => o.Name.LocalName == "Object" && o.Attribute("Table")?.Value == "[ColumnDef]")))
                    {
                        found++;
                        Assert.True(
                            read.Parent!.Attribute("PhysicalOp")!.Value.EndsWith("Seek", StringComparison.Ordinal)
                            && read.Attribute("ForceSeek")?.Value is ("1" or "true"),
                            OperationText(read.Parent));
                    }
                }
            }
            while (await reader.NextResultAsync().ConfigureAwait(false));
        }

        Assert.True(found > 0, "the plans read the columns");
    }

    private static string OperationText(XElement operation)
    {
        var own = operation.Elements().Where(e => e.Name.LocalName is not ("RunTimeInformation" or "OutputList")).ToList();
        var source = own.Elements().FirstOrDefault(e => e.Name.LocalName == "Object");
        var many = own.Any(e => e.Attribute("ManyToMany")?.Value is "1" or "true") ? " many to many" : string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{new string(' ', operation.Ancestors().Count(e => e.Name.LocalName == "RelOp"))}{operation.Attribute("NodeId")!.Value} {operation.Attribute("PhysicalOp")!.Value} ({operation.Attribute("LogicalOp")!.Value}){many} rows {Counted("ActualRows")} times {Counted("ActualExecutions")} estimated {operation.Attribute("EstimateRows")!.Value} {source?.Attribute("Table")?.Value} {source?.Attribute("Index")?.Value} {source?.Attribute("Alias")?.Value}").TrimEnd();

        double Counted(string counter)
            => operation.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements()
                .Sum(e => double.Parse(e.Attribute(counter)?.Value ?? "0", CultureInfo.InvariantCulture));
    }

    /// <summary>One statement for each table whose size decides the plan; the plans made before are forgotten.</summary>
    private async Task EstimatesAsync(string? statement)
    {
        string[] tables = ["cfg.RegistryUse", "cfg.FormulaDef", "cfg.RegistryDef", "cfg.SheetDef", "calc.CalculationRun", "aud.RowChange", "doc.TableInstance"];
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
#pragma warning disable CA2100 // Constants of the test.
        command.CommandText = string.Join('\n', statement is null ? [] : tables.Select(t => statement.Replace("{0}", t, StringComparison.Ordinal)))
                              + "\nALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;";
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>When the sheets were submitted and whether they are approved.</summary>
    private static bool AsksSubmissions(SqlCommand command) => command.CommandText.Contains("[SubmissionSnapshot]", StringComparison.Ordinal);

    private static bool AsksOtherMonths(SqlCommand command) => command.CommandText.Contains("CASE WHEN changed.Json IS NULL", StringComparison.Ordinal);

    /// <summary>
    /// The project of the document is asked once for the year and once for the right to see each month. The text of a refusal asks whether the person may
    /// recalculate, and it asked the project again for every sheet and month: 73.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-validation-of-a-year")]
    public Task Refused_sheets_do_not_ask_the_project_of_the_document_each()
        => WithCommandsAsync(RegistriesChanged, (_, year) =>
        {
            Assert.InRange(year.Count(AsksProject), 1, 1 + 12 + 1);
            return Task.CompletedTask;
        });

    private static bool AsksFreshness(SqlCommand command) => command.CommandText.Contains(" AS RunOfDocument", StringComparison.Ordinal);

    private static bool AsksProject(SqlCommand command)
        => Regex.IsMatch(command.CommandText, @"^\s*SELECT TOP\(1\) \[d\]\.\[ProjectId\]\s+FROM \[doc\]\.\[Document\]", RegexOptions.CultureInvariant);

    /// <summary>
    /// The commands of the findings of January and of those of the year. The year names as many refused sheets as its months asked one by one: January holds
    /// the numbers of the whole year itself, so it need not be refused as often as the others.
    /// </summary>
    /// <param name="state">What happened after the run.</param>
    /// <param name="check">Gets the commands of the month and those of the year.</param>
    /// <param name="ofMonth">The month whose commands are taken, 0 - January.</param>
    private async Task WithCommandsAsync(string state, Func<List<SqlCommand>, List<SqlCommand>, Task> check, int ofMonth = 0)
    {
        var s = await ArrangeAsync().ConfigureAwait(false);
        try
        {
            await AddSheetsWithRegistriesAsync(s, state).ConfigureAwait(false);
            using var app = CreateApp(RequestCommands.TemplateWindow);
            using var client = await SignInAsync(app, await AddUserAsync(s, Jan, Jan + 11).ConfigureAwait(false)).ConfigureAwait(false);
            var url = $"/api/v1/documents/{s.Doc.DocumentId}/validation?periodKey={Jan}";
            var months = new List<int>();
            for (var month = 0; month < 12; month++)
            {
                months.Add(Refused(await GetJsonAsync(
                    app, client, $"/api/v1/documents/{s.Doc.DocumentId}/validation?periodKey={Jan + month}").ConfigureAwait(false)));
            }

            var year = Refused(await GetJsonAsync(app, client, url + "&year=true").ConfigureAwait(false));
            Assert.All(months, refused => Assert.True(refused > 0, "a sheet is refused"));
            Assert.Equal(months.Sum(), year);

            await check(
                await CommandsAsync(
                    client, $"/api/v1/documents/{s.Doc.DocumentId}/validation?periodKey={Jan + ofMonth}").ConfigureAwait(false),
                await CommandsAsync(client, url + "&year=true").ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            await using (var db = s.Builder.CreateContext())
            {
                var tag = Tag(s);
                await db.Database.ExecuteSqlAsync(
                    $"""
                    UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE DocumentId = {s.Doc.DocumentId};
                    DELETE u FROM cfg.RegistryUse AS u JOIN cfg.RegistryDef AS r ON r.Id = u.RegistryDefId WHERE r.Code LIKE {tag + "[_]%"};
                    UPDATE cfg.RegistryDef SET DataChangedAt = NULL WHERE Code LIKE {tag + "[_]%"};
                    """).ConfigureAwait(false);
            }

            await CleanupAsync(s).ConfigureAwait(false);
        }
    }

    private static int Refused(JsonElement answer)
        => answer.GetProperty("messages").EnumerateArray().Count(m => m.GetProperty("ruleCode").GetString() == "ECR-SUB-4221");

    /// <summary>What the rows of the arrangement that no document owns are found by again.</summary>
    private static string Tag(Scenario s) => string.Create(CultureInfo.InvariantCulture, $"COST{s.Doc.DocumentId}");

    /// <summary>Six more sheets of one table each, every column with a formula that reads the sheet before and three registries; twelve calculated months.</summary>
    private async Task AddSheetsWithRegistriesAsync(Scenario s, string state)
    {
        var tables = new List<int>();
        for (var i = 0; i < CostSheets; i++)
        {
            var table = await s.Builder.AddTableAsync(s.Doc, TableLayoutKind.MonthsInColumns, monthColumns: 12, columnCount: CostColumns, rowCount: 3)
                .ConfigureAwait(false);
            for (var month = 1; month < 12; month++)
            {
                await s.Builder.AddPeriodInstanceAsync(table, new PeriodKey(Jan + month)).ConfigureAwait(false);
            }

            tables.Add(table.TableDefId);
        }

        await using (var db = s.Builder.CreateContext())
        {
            for (var month = 0; month < 12; month++)
            {
                var message = new ValidationMessage(ValidationSeverity.Error, $"COST-{month}", "cost", s.Doc.TableDefId, s.RowKey, null, false);
                db.ValidationResults.Add(new ValidationResult(
                    s.Doc.DocumentId, Jan + month, Now.AddMinutes(5), 1, 0, 0, JsonSerializer.Serialize(new[] { message })));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await using var context = s.Builder.CreateContext();
        context.Database.SetCommandTimeout(300);
#pragma warning disable EF1003 // The parts are numbers and constants of the test, not the input of a user.
        await context.Database.ExecuteSqlRawAsync(string.Create(CultureInfo.InvariantCulture, $"""
            DECLARE @doc bigint = {s.Doc.DocumentId}, @project int = {s.Doc.ProjectId}, @version int = {s.Doc.TemplateVersionId}, @first int = {Jan},
                    @run datetime2 = '{Now:yyyy-MM-dd'T'HH:mm:ss}', @tag nvarchar(20) = N'{Tag(s)}';
            DECLARE @changed datetime2 = {(state == Edited ? "DATEADD(day, -10, @run)" : "DATEADD(hour, 1, @run)")};
            DECLARE @edited int = {(state == Edited ? 1 : 0)}, @approved int = {(state == OneApproved ? CostSheets : 0)};
            """) + Arrangement.Replace("/*tables*/", string.Join(',', tables), StringComparison.Ordinal)).ConfigureAwait(false);
#pragma warning restore EF1003
    }

    private const string Arrangement = """

        SET NOCOUNT ON; SET XACT_ABORT ON;
        DECLARE @name nvarchar(200) = NCHAR(123) + N'"en":"Cost"' + NCHAR(125);
        DECLARE @t TABLE (n int PRIMARY KEY, id int NOT NULL, sheet int NULL);
        INSERT INTO @t (n, id) SELECT ROW_NUMBER() OVER (ORDER BY Id), Id FROM cfg.TableDef WHERE Id IN (/*tables*/);
        INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) SELECT @version, CONCAT(N'COST', n), @name, 100 + n FROM @t;
        UPDATE t SET sheet = s.Id FROM @t AS t JOIN cfg.SheetDef AS s ON s.TemplateVersionId = @version AND s.Code = CONCAT(N'COST', t.n);
        UPDATE d SET SheetDefId = t.sheet FROM cfg.TableDef AS d JOIN @t AS t ON t.id = d.Id;
        INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId) SELECT @doc, sheet FROM @t;
        INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, SubmittedAt, ApprovedAt)
        SELECT @doc, sheet, @first, 2, DATEADD(minute, 2, @run), DATEADD(minute, 3, @run) FROM @t WHERE n = @approved;

        INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Expression)
        SELECT c.TableDefId, 0, c.Id, N'1' FROM cfg.ColumnDef AS c JOIN @t AS t ON t.id = c.TableDefId WHERE c.IsMonthColumn = 0 AND c.Ordinal > 2;
        INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, SortOrder)
        SELECT 0, f.Id, 0, b.id, bc.Id, 1
          FROM cfg.FormulaDef AS f JOIN @t AS t ON t.id = f.TableDefId JOIN cfg.ColumnDef AS c ON c.Id = f.ColumnDefId
          JOIN @t AS b ON b.n = t.n - 1 JOIN cfg.ColumnDef AS bc ON bc.TableDefId = b.id AND bc.Ordinal = c.Ordinal AND bc.IsMonthColumn = 0;

        INSERT INTO cfg.RegistryDef (Code, NameL10n, DataChangedAt)
        SELECT TOP (60) CONCAT(@tag, N'_', ROW_NUMBER() OVER (ORDER BY (SELECT 1))), @name, @changed FROM sys.all_columns;
        INSERT INTO cfg.RegistryUse (SourceKind, SourceId, RegistryDefId)
        SELECT 0, f.Id, r.Id
          FROM (SELECT f0.Id, ROW_NUMBER() OVER (ORDER BY f0.Id) AS n FROM cfg.FormulaDef AS f0 JOIN @t AS t ON t.id = f0.TableDefId) AS f
          JOIN (SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) AS n FROM cfg.RegistryDef WHERE Code LIKE @tag + N'[_]%') AS r
            ON r.n IN (f.n % 60 + 1, (f.n + 7) % 60 + 1, (f.n + 19) % 60 + 1);

        INSERT INTO calc.Methodology (Code, NameL10n) VALUES (@tag, @name);
        DECLARE @m int = SCOPE_IDENTITY();
        INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, PublishedAt, EffectiveFrom, ChangeReason)
        VALUES (@m, N'1.0.0', 1, 1, @run, (SELECT MIN(Id) FROM sec.[User]), @run, '2099-01-01', N'cost');
        DECLARE @mv int = SCOPE_IDENTITY();
        INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
        SELECT c.TableDefId, c.Id, @m, N'OUT', NCHAR(123) + NCHAR(125) FROM cfg.ColumnDef AS c JOIN @t AS t ON t.id = c.TableDefId WHERE c.IsMonthColumn = 0 AND c.Ordinal = 2;

        INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, ModulesProfileJson)
        SELECT @project, @first + v.n, @doc, N'Current', @run, DATEADD(minute, 1, @run), NCHAR(123) + N'"inputsScope":"doc"' + NCHAR(125)
          FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11)) AS v (n);
        INSERT INTO calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
        SELECT NEXT VALUE FOR calc.CalculationResultSeq, r.Id, @mv, r.PeriodKey, @doc, w.RowKey, N'OUT', 1, (SELECT MIN(Id) FROM uom.Unit), i.Id
          FROM calc.CalculationRun AS r
          JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.DocumentId = @doc
          JOIN @t AS t ON t.id = i.TableDefId
          JOIN doc.TableRow AS w ON w.PeriodKey = i.PeriodKey AND w.TableInstanceId = i.Id
         WHERE r.DocumentId = @doc;

        INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
        SELECT DATEADD(second, n.N % 80000, DATEADD(day, -2, @run)), w.PeriodKey, @doc, w.Id, w.RowKey, c.Id, N'1', N'2', 1,
               CASE WHEN n.N % 4 = 0 THEN N'UserEdit' ELSE N'Recalculation' END
          FROM doc.TableInstance AS i
          JOIN @t AS t ON t.id = i.TableDefId
          JOIN doc.TableRow AS w ON w.PeriodKey = i.PeriodKey AND w.TableInstanceId = i.Id
          JOIN cfg.ColumnDef AS c ON c.TableDefId = t.id AND c.IsMonthColumn = 0
         CROSS JOIN (SELECT TOP (3) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns) AS n
         WHERE i.DocumentId = @doc;
        INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
        SELECT DATEADD(hour, 2, @run), w.PeriodKey, @doc, w.Id, w.RowKey, c.Id, N'2', N'3', 1, N'UserEdit'
          FROM doc.TableInstance AS i
          JOIN @t AS t ON t.id = i.TableDefId AND t.n = 1
          JOIN doc.TableRow AS w ON w.PeriodKey = i.PeriodKey AND w.TableInstanceId = i.Id
          JOIN cfg.ColumnDef AS c ON c.TableDefId = t.id AND c.Ordinal = 3
         WHERE i.DocumentId = @doc AND @edited = 1;

        UPDATE STATISTICS cfg.FormulaDef; UPDATE STATISTICS cfg.RegistryDef; UPDATE STATISTICS cfg.RegistryUse; UPDATE STATISTICS doc.TableInstance;
        UPDATE STATISTICS calc.CalculationRun; UPDATE STATISTICS calc.CalculationResult; UPDATE STATISTICS aud.CellChange;
        """;
}
