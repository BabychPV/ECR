// tests/Ecr.Api.Tests/YearLayoutYearModesApiTests.ValidationCost.cs
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    /// <summary>How fresh the numbers are is asked once for the document and once for a sheet, whether one month is read or twelve.</summary>
    /// <remarks>
    /// Edited: every sheet asks with its own tables. Registries changed: five of the six sheets read old formulas of the sheet before and are refused for
    /// that, so only the first one asks. Before the repair it was a question for each sheet and month, and one more for each month: 85 and 25.
    /// </remarks>
    /// <param name="state">What happened after the run.</param>
    /// <param name="questions">Questions about freshness.</param>
    [Theory]
    [InlineData(Edited, 1 + CostSheets)]
    [InlineData(RegistriesChanged, 1 + 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-validation-of-a-year")]
    public Task Freshness_is_asked_as_often_for_twelve_months_as_for_one(string state, int questions)
        => WithCommandsAsync(state, (month, year) =>
        {
            Assert.Equal(questions, month.Count(AsksFreshness));
            Assert.Equal(questions, year.Count(AsksFreshness));
            return Task.CompletedTask;
        });

    /// <summary>
    /// Pages of the one statement that asks all twelve months at once, after sixty registries changed. The formulas of the tables of the document are read
    /// once for a month: 3,200 pages in all on a copy of the schema. Read again for every registry they were 25,500, and one more part of the statement
    /// that does so adds as many, so half of the difference is far above the one and far below the other.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-validation-of-a-year")]
    public Task Changed_registries_do_not_read_the_formulas_of_the_document_again_each()
        => WithCommandsAsync(RegistriesChanged, async (_, year) =>
        {
            const long Allowed = 11_000;
            var ofMonths = year.Where(c => AsksFreshness(c) && c.CommandText.Contains("AS PeriodKey", StringComparison.Ordinal)).Take(1).ToList();
            var (reads, replayed, _) = await PagedOpenLoadKit.LogicalReadsAsync(sql.ConnectionString, ofMonths).ConfigureAwait(false);
            var numbers = PagedOpenLoadKit.FormatReads(reads);
            output.WriteLine(numbers);
            Assert.Equal(1, replayed);
            Assert.True(reads.Values.Sum() <= Allowed, numbers);
        });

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

    /// <summary>The commands of the findings of January and of those of the year; both answers name the same number of refused sheets for a month.</summary>
    private async Task WithCommandsAsync(string state, Func<List<SqlCommand>, List<SqlCommand>, Task> check)
    {
        var s = await ArrangeAsync().ConfigureAwait(false);
        try
        {
            await AddSheetsWithRegistriesAsync(s, state).ConfigureAwait(false);
            using var app = CreateApp(RequestCommands.TemplateWindow);
            using var client = await SignInAsync(app, await AddUserAsync(s, Jan, Jan + 11).ConfigureAwait(false)).ConfigureAwait(false);
            var url = $"/api/v1/documents/{s.Doc.DocumentId}/validation?periodKey={Jan}";
            var month = Refused(await GetJsonAsync(app, client, url).ConfigureAwait(false));
            var year = Refused(await GetJsonAsync(app, client, url + "&year=true").ConfigureAwait(false));
            Assert.True(month > 0, "a sheet is refused");
            Assert.Equal(12 * month, year);

            await check(
                await CommandsAsync(client, url).ConfigureAwait(false),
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
            DECLARE @changed datetime2 = {(state == RegistriesChanged ? "DATEADD(hour, 1, @run)" : "DATEADD(day, -10, @run)")};
            DECLARE @edited int = {(state == Edited ? 1 : 0)};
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
