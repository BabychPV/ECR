using System.Data.Common;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// What <see cref="RowMonthAnchors"/> reads when it is asked about many documents: which tables have numbers of the year is a question about the
/// template, so it is asked once, whatever the number of documents.
/// </summary>
[Collection("SqlServer")]
public sealed class RowMonthAnchorsPagesTests(SqlServerFixture sql)
{
    private const int Documents = 100;

    /// <summary>Tables of another template, with 100 formulas and a Rollup each.</summary>
    private const int OtherTables = 100;

    /// <summary>A document costs a few seeks into the tables of the documents, periods and approvals.</summary>
    private const long PagesPerDocument = 40;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-documents-cost")]
    public async Task Many_documents_do_not_ask_again_which_tables_have_numbers_of_the_year()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns);
        var other = await builder.BuildAsync(columnCount: 1, rowCount: 1);
        var commands = new Commands();
        await using var db = sql.CreateContext(commands);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await using var transaction = await db.Database.BeginTransactionAsync(); // Rolled back: the database is shared.
        await FillAsync(db, doc, other.SheetDefId);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        var anchors = new RowMonthAnchors(db, router);
        var all = (await db.Documents.AsNoTracking().Where(d => d.ProjectId == doc.ProjectId).Select(d => d.Id).ToListAsync())
            .ConvertAll(id => new CalculationTarget(id, doc.PeriodKey));

        var one = await AskAsync([new CalculationTarget(doc.DocumentId, doc.PeriodKey)]);
        var many = await AskAsync(all);

        Assert.Equal((1, Documents), (one.Open, many.Open));
        var perDocument = (many.Pages - one.Pages) / (Documents - 1);
        Assert.True(
            many.Commands == one.Commands && perDocument <= PagesPerDocument,
            $"1 document: {one.Commands} commands, {one.Pages} pages; {Documents}: {many.Commands} commands, {many.Pages} pages, "
            + $"{perDocument} for each more\n{string.Join('\n', many.Plan)}");

        async Task<(int Open, int Commands, long Pages, List<string> Plan)> AskAsync(IReadOnlyCollection<CalculationTarget> targets)
        {
            await anchors.WithOpenRowsAsync(targets, sheetDefId: null, CancellationToken.None); // The first call pays for the plan.
            var before = await PagesOfSessionAsync(db);
            commands.Seen.Clear();
            var open = await anchors.WithOpenRowsAsync(targets, sheetDefId: null, CancellationToken.None);
            var asked = commands.Seen.Count;
            var pages = await PagesOfSessionAsync(db) - before;
            return (open.Count, asked, pages, await StepsAsync());
        }
    }

    /// <summary>The steps of the last plan that looks at formulas, as the server estimates them.</summary>
    private async Task<List<string>> StepsAsync()
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var plan = await PlanCache.LatestPlanAsync(sql.ConnectionString, "[cfg].[FormulaDef]");
        return plan is null
            ? ["No plan in the cache."]
            : [.. XDocument.Parse(plan).Descendants(ns + "RelOp").Select(step =>
            {
                var table = step.Elements().SelectMany(e => e.Elements(ns + "Object")).FirstOrDefault();
                return $"{new string(' ', step.Ancestors(ns + "RelOp").Count())}{(string?)step.Attribute("PhysicalOp")} "
                       + $"{(string?)table?.Attribute("Table")} {(string?)table?.Attribute("Index")} rows {(string?)step.Attribute("EstimateRows")} "
                       + $"times {(string?)step.Attribute("EstimateRebinds")}+{(string?)step.Attribute("EstimateRewinds")}";
            })];
    }

    private static async Task<long> PagesOfSessionAsync(EcrDbContext db)
        => (await db.Database
            .SqlQueryRaw<long>("SELECT s.logical_reads AS Value FROM sys.dm_exec_sessions AS s WHERE s.session_id = @@SPID")
            .ToListAsync()).Single();

    /// <summary>More documents of the template, a formula of its row without a column, and many formulas of another template.</summary>
    private static async Task FillAsync(EcrDbContext db, TestDocument doc, int otherSheet)
        => await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE v SET v.Layout = 1 FROM cfg.TemplateVersion AS v WHERE v.Id = @version;
            INSERT INTO cfg.FormulaDef (TableDefId, Scope, RowDefId, Expression)
            SELECT r.TableDefId, 1, r.Id, N'1' FROM cfg.RowDef AS r WHERE r.TableDefId = @table AND r.IsDeleted = 0;

            SELECT TOP (1000) IDENTITY(int, 1, 1) AS n INTO #n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            CREATE TABLE #doc (Id bigint PRIMARY KEY);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO #doc (Id)
            SELECT d.ProjectId, CONCAT(N'PAGES_', d.Id, N'_', n.n), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d JOIN #n AS n ON n.n < @documents WHERE d.Id = @doc;
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT i.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, d.Id, i.TableDefId, i.CreatedAt, i.ModifiedAt
              FROM doc.TableInstance AS i CROSS JOIN #doc AS d WHERE i.DocumentId = @doc;

            CREATE TABLE #t (Id int PRIMARY KEY);
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
            OUTPUT inserted.Id INTO #t (Id)
            SELECT @sheet, CONCAT(N'PAGES', n.n), N'{{"en":"t"}}', 100 + n.n, 0, 0 FROM #n AS n WHERE n.n <= @tables;
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
            SELECT t.Id, CONCAT(N'F', n.n), N'{{"en":"f"}}', n.n, 6 FROM #t AS t JOIN #n AS n ON n.n <= 10;
            INSERT INTO cfg.RowDef (TableDefId, RowKey, LabelL10n, Ordinal, RowKind, CalculationRole, IsDeleted, IsReadOnly)
            SELECT t.Id, CONCAT(N'R', n.n), N'{{"en":"r"}}', n.n, 1, 0, 0, 0 FROM #t AS t JOIN #n AS n ON n.n <= 90;
            INSERT INTO cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Expression)
            SELECT c.TableDefId, 0, c.Id, N'1' FROM cfg.ColumnDef AS c JOIN #t AS t ON t.Id = c.TableDefId;
            INSERT INTO cfg.FormulaDef (TableDefId, Scope, RowDefId, Expression)
            SELECT r.TableDefId, 1, r.Id, N'1' FROM cfg.RowDef AS r JOIN #t AS t ON t.Id = r.TableDefId;
            INSERT INTO cfg.TableRelationDef (Code, SourceTableDefId, TargetTableDefId, RelationKind, MatchJson)
            SELECT CONCAT(N'PAGES', t.Id), CASE WHEN t.Id = x.Low THEN x.High ELSE x.Low END, t.Id, 1, N'{{}}'
              FROM #t AS t CROSS JOIN (SELECT MIN(Id) AS Low, MAX(Id) AS High FROM #t) AS x;
            UPDATE STATISTICS doc.Document; UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS cfg.TableDef; UPDATE STATISTICS cfg.ColumnDef;
            UPDATE STATISTICS cfg.RowDef; UPDATE STATISTICS cfg.FormulaDef; UPDATE STATISTICS cfg.TableRelationDef;
            """,
            new SqlParameter("@version", doc.TemplateVersionId),
            new SqlParameter("@table", doc.TableDefId),
            new SqlParameter("@doc", doc.DocumentId),
            new SqlParameter("@documents", Documents),
            new SqlParameter("@tables", OtherTables),
            new SqlParameter("@sheet", otherSheet));

    private sealed class Commands : DbCommandInterceptor
    {
        public List<string> Seen { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Seen.Add(command.CommandText);
            return new(result);
        }
    }
}
