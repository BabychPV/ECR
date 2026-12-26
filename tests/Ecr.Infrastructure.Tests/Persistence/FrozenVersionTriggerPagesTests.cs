using System.Globalization;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The triggers of a frozen version run inside the publication's transaction for every write into a draft too. What they read is given by
/// the rows of the statement, not by the templates, sheets and formulas other people have in the database.
/// </summary>
/// <remarks>
/// Pages, not time. Own database: its size is the point. Mutation proof: join <c>inserted</c> and <c>deleted</c> with the structure
/// directly - the server scans them once for every formula or version of the database, red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-published-template-structure-trigger")]
public sealed class FrozenVersionTriggerPagesTests(ITestOutputHelper output)
{
    private const string InsertEdges = """
        INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, RowKey, SortOrder)
        SELECT 0, f.Id, 0, f.TableDefId, CONCAT(N'R', n.N), n.N
          FROM dbo.OwnFormula AS f CROSS JOIN (SELECT TOP (20) ROW_NUMBER() OVER (ORDER BY object_id) AS N FROM sys.all_objects) AS n;
        """;

    private const string DeleteEdges = "DELETE FROM cfg.FormulaDependency WHERE FormulaDefId IN (SELECT Id FROM dbo.OwnFormula);";

    private const string MoveTables = "UPDATE cfg.TableDef SET Ordinal = Ordinal + 1 WHERE Id IN (SELECT Id FROM dbo.OwnTable);";

    private const string MoveSheets = "UPDATE cfg.SheetDef SET Ordinal = Ordinal + 1 WHERE Id IN (SELECT Id FROM dbo.OwnSheet);";

    private const string InsertColumns = """
        INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
        SELECT t.Id, CONCAT(N'N', n.N), N'{"en":"c"}', 10 + n.N, 2 FROM dbo.OwnTable AS t CROSS JOIN (VALUES (1), (2), (3), (4)) AS n (N);
        """;

    private const string InsertRows = """
        INSERT INTO cfg.RowDef (TableDefId, RowKey, RowKind, Ordinal, LabelL10n)
        SELECT t.Id, CONCAT(N'N', n.N), 1, 10 + n.N, N'{"en":"r"}' FROM dbo.OwnTable AS t CROSS JOIN (VALUES (1), (2), (3), (4)) AS n (N);
        """;

    private const string InsertFormulas = """
        INSERT INTO cfg.FormulaDef (TableDefId, ColumnDefId, Scope, Dialect, Expression)
        SELECT c.TableDefId, c.Id, 0, 1, N'2' FROM cfg.ColumnDef AS c JOIN dbo.OwnTable AS t ON t.Id = c.TableDefId;
        """;

    private const string OfOwnTables = "TableDefId IN (SELECT Id FROM dbo.OwnTable)";

    /// <summary>What a publication and an edit of the draft write around the formulas: edges, tables, sheets.</summary>
    [Fact]
    public Task A_write_into_a_draft_does_not_read_the_structure_of_other_templates()
        => PagesDoNotGrowAsync(
            ("insert of edges", InsertEdges), ("delete of edges", DeleteEdges), ("update of tables", MoveTables), ("update of sheets", MoveSheets));

    private const string DeleteColumns = $"DELETE FROM cfg.ColumnDef WHERE Code LIKE N'N%' AND {OfOwnTables};";

    /// <summary>A copy of a version and an import write the columns by the thousand.</summary>
    /// <remarks>
    /// Not from 40 versions on: there the server sorts the new rows for each of the six indexes, in a larger table it finds the place of each row
    /// by itself. Without any trigger too, and once only: 24,961 pages with 40 versions, 38,173 with 300, 38,241 with 900, 36,622 with 2,900.
    /// </remarks>
    [Fact]
    public Task Columns_of_a_draft_are_written_without_reading_other_templates()
        => PagesDoNotGrowAsync(
            others: 300, before: null, after: DeleteColumns,
            ("insert of columns", InsertColumns),
            ("update of columns", $"UPDATE cfg.ColumnDef SET Ordinal = Ordinal + 1 WHERE Code LIKE N'N%' AND {OfOwnTables};"));

    /// <summary>
    /// A discarded draft takes its columns away. The trigger reads no other template. ⚠ The server does: FK_ColumnDef_Cascade has no index, so each
    /// statement reads all columns once, about two pages for each column of the database from some 6,000 columns on.
    /// </summary>
    [Fact]
    public Task Columns_of_a_draft_are_deleted_without_the_trigger_reading_other_templates()
        => PagesDoNotGrowAsync(others: 40, before: InsertColumns, after: null, ("delete of columns", DeleteColumns));

    [Fact]
    public Task Rows_of_a_draft_are_written_without_reading_other_templates()
        => PagesDoNotGrowAsync(
            ("insert of rows", InsertRows),
            ("update of rows", $"UPDATE cfg.RowDef SET Ordinal = Ordinal + 1 WHERE {OfOwnTables};"),
            ("delete of rows", $"DELETE FROM cfg.RowDef WHERE {OfOwnTables};"));

    [Fact]
    public Task Formulas_of_a_draft_are_written_without_reading_other_templates()
        => PagesDoNotGrowAsync(
            ("insert of formulas", InsertFormulas),
            ("update of formulas", $"UPDATE cfg.FormulaDef SET EvaluationOrder = EvaluationOrder + 1 WHERE Expression = N'2' AND {OfOwnTables};"),
            ("delete of formulas", $"DELETE FROM cfg.FormulaDef WHERE Expression = N'2' AND {OfOwnTables};"));

    private Task PagesDoNotGrowAsync(params (string Name, string Text)[] statements)
        => PagesDoNotGrowAsync(others: 40, before: null, after: null, statements);

    /// <param name="others">Versions of other people at the first measurement; 600 more at the second.</param>
    /// <param name="before">Runs before the statements each time, not counted.</param>
    /// <param name="after">Runs after them each time, not counted.</param>
    /// <param name="statements">What is counted.</param>
    private async Task PagesDoNotGrowAsync(int others, string? before, string? after, params (string Name, string Text)[] statements)
    {
        var database = SqlServerFixture.WithOwnDatabase("_trpages");
        await database.InitializeAsync();
        try
        {
            var draft = await new TestDocumentBuilder(database.ConnectionString).BuildAsync(ct: CancellationToken.None);
            await using var connection = new SqlConnection(database.ConnectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, OwnStructure(draft));
            await ForeignVersionsAsync(connection, draft, count: others);
            var small = await MeasureAsync(connection, before, after, statements);

            await ForeignVersionsAsync(connection, draft, count: 600);
            var large = await MeasureAsync(connection, before, after, statements);

            var report = string.Join("; ", small.Select((s, i) => string.Create(
                CultureInfo.InvariantCulture, $"{s.Name}: {s.Rows} rows, {s.Pages} -> {large[i].Pages} pages")));
            output.WriteLine(report);
            Assert.All(small.Concat(large), m => Assert.True(m.Rows >= 100, report));

            // An index one level deeper is a page more for a seek, never another scan.
            Assert.True(small.Zip(large).All(p => p.Second.Pages <= (p.First.Pages * 3 / 2) + 200), report);
            Assert.True(small.Concat(large).All(m => m.Pages <= 60L * m.Rows), report);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    /// <summary>The draft of a large template: 100 sheets, 500 tables, 100 formulas.</summary>
    private static string OwnStructure(TestDocument draft) => $$"""
        INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal)
        SELECT {{draft.TemplateVersionId}}, CONCAT(N'OWN', n.N), N'{"en":"s"}', 100 + n.N
          FROM (SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY object_id) AS N FROM sys.all_objects) AS n;
        SELECT Id INTO dbo.OwnSheet FROM cfg.SheetDef WHERE TemplateVersionId = {{draft.TemplateVersionId}} AND Code LIKE N'OWN%';
        INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
        SELECT s.Id, CONCAT(N'T', n.N), N'{"en":"t"}', n.N, 0, 0 FROM dbo.OwnSheet AS s CROSS JOIN (VALUES (1), (2), (3), (4), (5)) AS n (N);
        SELECT t.Id INTO dbo.OwnTable FROM cfg.TableDef AS t JOIN dbo.OwnSheet AS s ON s.Id = t.SheetDefId;
        INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
        SELECT TOP (100) Id, N'C1', N'{"en":"c"}', 1, 2 FROM dbo.OwnTable ORDER BY Id;
        INSERT INTO cfg.FormulaDef (TableDefId, ColumnDefId, Scope, Dialect, Expression)
        SELECT c.TableDefId, c.Id, 0, 1, N'1' FROM cfg.ColumnDef AS c JOIN dbo.OwnTable AS t ON t.Id = c.TableDefId;
        SELECT f.Id, f.TableDefId INTO dbo.OwnFormula FROM cfg.FormulaDef AS f JOIN dbo.OwnTable AS t ON t.Id = f.TableDefId;
        """;

    /// <summary>Published versions of other people, each with 4 sheets, 4 tables and 8 formulas.</summary>
    private static async Task ForeignVersionsAsync(SqlConnection connection, TestDocument like, int count)
        => await ExecuteAsync(connection, $$"""
            DECLARE @columns nvarchar(max) = STUFF((
                SELECT N',' + QUOTENAME(name) FROM sys.columns
                 WHERE object_id = OBJECT_ID(N'cfg.TemplateVersion') AND is_identity = 0 AND is_computed = 0 AND system_type_id <> 189
                   AND name <> N'Version'
                   FOR XML PATH(N'')), 1, 1, N'');
            DECLARE @first int = (SELECT MAX(Id) FROM cfg.TemplateVersion), @sheet int = (SELECT MAX(Id) FROM cfg.SheetDef),
                    @table int = (SELECT MAX(Id) FROM cfg.TableDef), @column int = (SELECT MAX(Id) FROM cfg.ColumnDef);
            DECLARE @sql nvarchar(max) = N'INSERT INTO cfg.TemplateVersion (' + @columns + N', Version) SELECT ' + @columns + N', CONCAT(@first, N''.'', n.N)
              FROM cfg.TemplateVersion CROSS JOIN (SELECT TOP ({{count}}) ROW_NUMBER() OVER (ORDER BY object_id) AS N FROM sys.all_objects) AS n WHERE Id = {{like.TemplateVersionId}}';
            EXEC sys.sp_executesql @sql, N'@first int', @first = @first;
            INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal)
            SELECT v.Id, CONCAT(N'S', n.N), N'{"en":"s"}', n.N FROM cfg.TemplateVersion AS v CROSS JOIN (VALUES (1), (2), (3), (4)) AS n (N) WHERE v.Id > @first;
            INSERT INTO cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
            SELECT Id, N'T1', N'{"en":"t"}', 1, 0, 0 FROM cfg.SheetDef WHERE Id > @sheet;
            INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType)
            SELECT t.Id, CONCAT(N'C', n.N), N'{"en":"c"}', n.N, 2 FROM cfg.TableDef AS t CROSS JOIN (VALUES (1), (2)) AS n (N) WHERE t.Id > @table;
            INSERT INTO cfg.FormulaDef (TableDefId, ColumnDefId, Scope, Dialect, Expression)
            SELECT TableDefId, Id, 0, 1, N'1' FROM cfg.ColumnDef WHERE Id > @column;
            UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id > @first;
            """);

    /// <summary>Each statement twice, the second time counts: the first one compiles the trigger for the database as it is now.</summary>
    private static async Task<List<(string Name, int Rows, long Pages)>> MeasureAsync(
        SqlConnection connection, string? before, string? after, (string Name, string Text)[] statements)
    {
        await ExecuteAsync(connection, """
            EXEC sys.sp_recompile N'cfg.FormulaDependency'; EXEC sys.sp_recompile N'cfg.TableDef'; EXEC sys.sp_recompile N'cfg.SheetDef';
            EXEC sys.sp_recompile N'cfg.ColumnDef'; EXEC sys.sp_recompile N'cfg.RowDef'; EXEC sys.sp_recompile N'cfg.FormulaDef';
            """);
        var result = new List<(string, int, long)>();
        foreach (var pass in new[] { 1, 2 })
        {
            if (before is not null)
            {
                await ExecuteAsync(connection, before);
            }

            foreach (var (name, text) in statements)
            {
                var start = await PagesAsync(connection);
                var rows = await ExecuteAsync(connection, text);
                var pages = await PagesAsync(connection) - start;
                if (pass == 2)
                {
                    result.Add((name, rows, pages));
                }
            }

            if (after is not null)
            {
                await ExecuteAsync(connection, after);
            }
        }

        return result;
    }

    private static async Task<long> PagesAsync(SqlConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<int> ExecuteAsync(SqlConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        return await command.ExecuteNonQueryAsync();
    }
}
